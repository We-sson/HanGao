using System.Collections.ObjectModel;
using System.Net;
using System.Xml.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;
using HanGao.ModbusTcp;

namespace HanGao.RobotInfo.Modbus;

/// <summary>Robot_Info_Mes 的 Modbus TCP 本地 XML 配置，基于块起点、唯一 Order 与数据类型自动排位。</summary>
[Serializable]
public sealed partial class RobotInfoModbusConfiguration : ObservableObject
{
    private static readonly (int Order, ModbusPointDataType DataType, string Name, string Unit, string Comment, Func<RobotInfoModbusRegisterData, ulong> Reader)[] BuiltInSpecs =
    [
        (0, ModbusPointDataType.UInt32, "当天运行时间", "分钟", "属性默认值，后续接入当天运行统计", static d => d.DailyRunMinutes),
        (1, ModbusPointDataType.UInt32, "累计运行时间", "秒", "属性默认值，后续接入持久化累计运行时间", static d => d.TotalRunSeconds),
        (2, ModbusPointDataType.UInt32, "停机时间", "分钟", "属性默认值，后续按 SCADA 停机口径统计", static d => d.DowntimeMinutes),
        (3, ModbusPointDataType.UInt32, "单次停机时间", "分钟", "属性默认值，后续接入当前停机区间", static d => d.CurrentDowntimeMinutes),
        (4, ModbusPointDataType.UInt16, "状态信息", string.Empty, "属性默认值：0运行、1故障、2待机", static d => d.StatusCode),
        (5, ModbusPointDataType.UInt32, "当天产量", "件", "属性默认值，后续接入当天设备产量", static d => d.DailyProduction),
        (6, ModbusPointDataType.UInt32, "累计产量", "件", "属性默认值，业务累计产量字段尚未建立", static d => d.TotalProduction),
        (7, ModbusPointDataType.UInt32, "上电时间", "分钟", "属性默认值，后续接入设备真实上电时间", static d => d.PowerOnMinutes),
    ];
    private static readonly Dictionary<int, Func<RobotInfoModbusRegisterData, ulong>> ReaderByOrder = BuiltInSpecs.ToDictionary(static s => s.Order, static s => s.Reader);

    /// <summary>是否随软件启动自动启用 Modbus TCP 服务端。</summary>
    [ObservableProperty] public partial bool Enabled { get; set; }
    /// <summary>TCP 监听端口号（默认 502）。</summary>
    [ObservableProperty] public partial int Port { get; set; } = 502;
    /// <summary>允许 SCADA 读取的站号 Unit ID。</summary>
    [ObservableProperty] public partial byte UnitIdentifier { get; set; } = 1;
    /// <summary>第一个点位的 SCADA 六位保持寄存器起点地址（400001～465536）。</summary>
    [ObservableProperty] public partial int StartReferenceAddress { get; set; } = 400001;
    /// <summary>寄存器刷新发布周期（毫秒）。</summary>
    [ObservableProperty] public partial int PublishIntervalMilliseconds { get; set; } = 1000;
    /// <summary>允许的最大并发 SCADA 连接数。</summary>
    [ObservableProperty] public partial int MaxConnections { get; set; } = 64;
    /// <summary>空闲连接超时时间（秒）。</summary>
    [ObservableProperty] public partial int ConnectionTimeoutSeconds { get; set; } = 120;
    /// <summary>UInt32 跨越两个寄存器时的字序约定。</summary>
    [ObservableProperty] public partial ModbusWordOrder WordOrder { get; set; } = ModbusWordOrder.LowWordFirst;

    /// <summary>按 Order 顺序保存的点位配置清单。</summary>
    [ObservableProperty, XmlArray("RegisterPoints"), XmlArrayItem("Point")]
    public partial ObservableCollection<ModbusRegisterPointConfiguration> RegisterPoints { get; set; } = [];

    /// <summary>配置文件磁盘路径，仅供界面展示。</summary>
    [ObservableProperty, XmlIgnore] public partial string ConfigurationFilePath { get; set; } = string.Empty;
    /// <summary>最近一次布局校验摘要文本。</summary>
    [ObservableProperty, XmlIgnore] public partial string LayoutValidationMessage { get; set; } = "尚未校验";
    /// <summary>已启用点位共占用的 16 位寄存器总字数。</summary>
    [ObservableProperty, XmlIgnore] public partial int RuntimeRegisterCount { get; set; }

    /// <summary>生成包含 8 个内置点位并完成地址排位的默认配置。</summary>
    public static RobotInfoModbusConfiguration CreateDefault()
    {
        var cfg = new RobotInfoModbusConfiguration();
        foreach (var s in BuiltInSpecs)
            cfg.RegisterPoints.Add(new ModbusRegisterPointConfiguration { Order = s.Order, Enabled = true, DataType = s.DataType, DisplayName = s.Name, Unit = s.Unit, Comment = s.Comment, IsBuiltIn = true });
        cfg.RecalculateLayout();
        return cfg;
    }

    /// <summary>从强类型实时业务快照对象读取全部内置 Order 对应的寄存器数值。</summary>
    internal static IReadOnlyDictionary<int, ulong> ReadBuiltInValues(RobotInfoModbusRegisterData data) => BuiltInSpecs.ToDictionary(static s => s.Order, s => s.Reader(data));

    /// <summary>尝试根据点位 Order 从实时数据中读取值，未命中时回退默认值。</summary>
    internal static bool TryReadBuiltInValue(RobotInfoModbusRegisterData data, int order, out ulong value)
    {
        if (ReaderByOrder.TryGetValue(order, out var reader))
        {
            value = reader(data);
            return true;
        }
        value = 0;
        return false;
    }

    /// <summary>严格校验服务参数、内置点位完整性及 Order 唯一性后计算运行时布局。</summary>
    public ModbusRegisterLayout ValidateAndCreateLayout()
    {
        if (Port is <= IPEndPoint.MinPort or > IPEndPoint.MaxPort) throw new InvalidOperationException("Modbus TCP 端口必须在 1～65535 之间。");
        if (PublishIntervalMilliseconds is < 100 or > 60_000) throw new InvalidOperationException("寄存器刷新周期必须在 100～60000 毫秒之间。");
        if (MaxConnections is < 1 or > 10_000) throw new InvalidOperationException("最大连接数必须在 1～10000 之间。");
        if (ConnectionTimeoutSeconds is < 1 or > 86_400) throw new InvalidOperationException("连接超时必须在 1～86400 秒之间。");
        if (!Enum.IsDefined(WordOrder)) throw new InvalidOperationException("配置中的 UInt32 字顺序无效。");
        if (RegisterPoints is null || RegisterPoints.Count == 0) throw new InvalidOperationException("Modbus 点位表不能为空。");
        foreach (int order in ReaderByOrder.Keys)
        {
            int count = RegisterPoints.Count(p => p.Order == order);
            if (count == 0) throw new InvalidOperationException($"Modbus 点位表缺少内置 Order {order}。");
            if (count > 1) throw new InvalidOperationException($"Modbus 点位表中的 Order {order} 重复。");
        }
        foreach (var point in RegisterPoints) point.IsBuiltIn = ReaderByOrder.ContainsKey(point.Order);
        return RecalculateLayout();
    }

    /// <summary>重算全部点位地址占用、界面格式文本与有效连续寄存器布局。</summary>
    public ModbusRegisterLayout RecalculateLayout()
    {
        var defaults = ReadBuiltInValues(new RobotInfoModbusRegisterData());
        foreach (var p in RegisterPoints)
        {
            ulong val = defaults.GetValueOrDefault(p.Order);
            ulong max = p.DataType switch { ModbusPointDataType.UInt16 => ushort.MaxValue, ModbusPointDataType.UInt32 => uint.MaxValue, _ => throw new InvalidOperationException($"顺序 {p.Order} 的数据类型 {p.DataType} 不受支持。") };
            if (val > max) throw new InvalidOperationException($"顺序 {p.Order} 的属性值 {val} 超出 {p.DataType} 范围。");
            p.ReferenceAddress = p.ProtocolAddress = 0;
            p.RegisterCount = ModbusRegisterLayoutBuilder.GetRegisterCount(p.DataType);
            p.FormatText = p.DataType == ModbusPointDataType.UInt32 ? "UDec32" : "UDec16";
            p.AddressText = p.Enabled ? "待计算" : "已禁用";
            p.CurrentValueText = val.ToString();
        }
        ModbusRegisterLayout layout = ModbusRegisterLayoutBuilder.Build(StartReferenceAddress, RegisterPoints.Select(static p => p.ToDefinition()));
        var byOrder = RegisterPoints.ToDictionary(static p => p.Order);
        foreach (ModbusRegisterPointLayout rp in layout.Points)
        {
            var p = byOrder[rp.Order];
            p.ReferenceAddress = rp.ReferenceAddress;
            p.ProtocolAddress = rp.ProtocolAddress;
            p.RegisterCount = rp.RegisterCount;
            p.AddressText = rp.ReferenceAddress.ToString();
        }
        RuntimeRegisterCount = layout.RegisterCount;
        LayoutValidationMessage = $"配置有效：{layout.Points.Count} 个点位，占用 {layout.RegisterCount} 个寄存器";
        return layout;
    }

    /// <summary>转换当前配置表为协议层点位定义集合。</summary>
    public IReadOnlyList<ModbusPointDefinition> CreateDefinitions() => RegisterPoints.Select(static p => p.ToDefinition()).ToArray();
}

/// <summary>可在表格中编辑并与 XML 往返序列化的单个 Modbus 点位配置项。</summary>
[Serializable]
public sealed partial class ModbusRegisterPointConfiguration : ObservableObject
{
    /// <summary>全局唯一点位顺序编号。</summary>
    [ObservableProperty] public partial int Order { get; set; }
    /// <summary>是否启用参与保持寄存器块映射。</summary>
    [ObservableProperty] public partial bool Enabled { get; set; } = true;
    /// <summary>点位占用的寄存器数据类型。</summary>
    [ObservableProperty] public partial ModbusPointDataType DataType { get; set; } = ModbusPointDataType.UInt16;
    /// <summary>点表显示名称。</summary>
    [ObservableProperty] public partial string DisplayName { get; set; } = string.Empty;
    /// <summary>点位工程单位。</summary>
    [ObservableProperty] public partial string Unit { get; set; } = string.Empty;
    /// <summary>点位说明备注。</summary>
    [ObservableProperty] public partial string Comment { get; set; } = string.Empty;
    /// <summary>是否为内置业务点位（禁止删除，只允许禁用）。</summary>
    [ObservableProperty, XmlIgnore] public partial bool IsBuiltIn { get; set; }
    /// <summary>计算所得 SCADA 六位参考地址。</summary>
    [ObservableProperty, XmlIgnore] public partial int ReferenceAddress { get; set; }
    /// <summary>计算所得 PDU 零基协议地址。</summary>
    [ObservableProperty, XmlIgnore] public partial ushort ProtocolAddress { get; set; }
    /// <summary>占用寄存器字数。</summary>
    [ObservableProperty, XmlIgnore] public partial int RegisterCount { get; set; }
    /// <summary>界面展示用自动地址文本。</summary>
    [ObservableProperty, XmlIgnore] public partial string AddressText { get; set; } = "待计算";
    /// <summary>界面展示用数据类型简称（UDec16 / UDec32）。</summary>
    [ObservableProperty, XmlIgnore] public partial string FormatText { get; set; } = "UDec16";
    /// <summary>最近一次发布的实时数值文本。</summary>
    [ObservableProperty, XmlIgnore] public partial string CurrentValueText { get; set; } = "—";

    /// <summary>转换为无状态协议层点位定义。</summary>
    internal ModbusPointDefinition ToDefinition() => new(Order, DataType, DisplayName?.Trim() ?? string.Empty, Unit?.Trim() ?? string.Empty, Comment?.Trim() ?? string.Empty, Enabled);
}

/// <summary>MES 向 SCADA 暴露的实时设备运行统计寄存器快照结构。</summary>
public sealed class RobotInfoModbusRegisterData
{
    /// <summary>当天运行累计分钟数。</summary>
    [ModbusPoint(0, ModbusPointDataType.UInt32, DisplayName = "当天运行时间", Unit = "分钟", Comment = "属性默认值，后续接入当天运行统计")]
    public uint DailyRunMinutes { get; init; } = 1_200;
    /// <summary>历史累计运行总秒数。</summary>
    [ModbusPoint(1, ModbusPointDataType.UInt32, DisplayName = "累计运行时间", Unit = "秒", Comment = "属性默认值，后续接入持久化累计运行时间")]
    public uint TotalRunSeconds { get; init; } = 31_536_000;
    /// <summary>当天故障与调试停机分钟数。</summary>
    [ModbusPoint(2, ModbusPointDataType.UInt32, DisplayName = "停机时间", Unit = "分钟", Comment = "属性默认值，后续按 SCADA 停机口径统计")]
    public uint DowntimeMinutes { get; init; } = 3_000;
    /// <summary>当前单次离线、故障或调试持续分钟数。</summary>
    [ModbusPoint(3, ModbusPointDataType.UInt32, DisplayName = "单次停机时间", Unit = "分钟", Comment = "属性默认值，后续接入当前停机区间")]
    public uint CurrentDowntimeMinutes { get; init; } = 40;
    /// <summary>设备状态码（0=运行、1=故障、2=待机）。</summary>
    [ModbusPoint(4, ModbusPointDataType.UInt16, DisplayName = "状态信息", Comment = "属性默认值：0运行、1故障、2待机")]
    public ushort StatusCode { get; init; }
    /// <summary>当天完成产品数量（件）。</summary>
    [ModbusPoint(5, ModbusPointDataType.UInt32, DisplayName = "当天产量", Unit = "件", Comment = "属性默认值，后续接入当天设备产量")]
    public uint DailyProduction { get; init; } = 350;
    /// <summary>历史累计产品总产量（件）。</summary>
    [ModbusPoint(6, ModbusPointDataType.UInt32, DisplayName = "累计产量", Unit = "件", Comment = "属性默认值，业务累计产量字段尚未建立")]
    public uint TotalProduction { get; init; } = 127_750;
    /// <summary>设备上电累计分钟数。</summary>
    [ModbusPoint(7, ModbusPointDataType.UInt32, DisplayName = "上电时间", Unit = "分钟", Comment = "属性默认值，后续接入设备真实上电时间")]
    public uint PowerOnMinutes { get; init; } = 60;
}
