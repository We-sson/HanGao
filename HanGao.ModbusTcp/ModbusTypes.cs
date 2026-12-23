using System.Net;
using System.Reflection;

namespace HanGao.ModbusTcp;

/// <summary>Modbus TCP 服务端生命周期状态。</summary>
public enum ModbusServerState
{
    /// <summary>服务端未监听端口。</summary>
    Stopped,
    /// <summary>正在启动监听器。</summary>
    Starting,
    /// <summary>正在接受连接并处理请求。</summary>
    Running,
    /// <summary>正在停止监听器并断开连接。</summary>
    Stopping,
    /// <summary>最近一次生命周期操作发生故障。</summary>
    Faulted,
    /// <summary>实例已永久释放，无法再次启动。</summary>
    Disposed,
}

/// <summary>诊断事件严重等级。</summary>
public enum ModbusDiagnosticSeverity
{
    /// <summary>详细跟踪信息。</summary>
    Trace,
    /// <summary>正常生命周期事件信息。</summary>
    Information,
    /// <summary>可恢复异常或被拒绝的请求。</summary>
    Warning,
    /// <summary>服务端生命周期错误。</summary>
    Error,
}

/// <summary>一个逻辑点位在 Modbus 中占用连续寄存器数的数据类型。</summary>
public enum ModbusPointDataType
{
    /// <summary>无符号 16 位整数，占用 1 个寄存器。</summary>
    UInt16,
    /// <summary>无符号 32 位整数，占用 2 个连续寄存器。</summary>
    UInt32,
}

/// <summary>多寄存器数值跨字排列的字序约定。</summary>
public enum ModbusWordOrder
{
    /// <summary>高 16 位在前，即 ABCD 字序。</summary>
    HighWordFirst,
    /// <summary>低 16 位在前，即 CDAB 字序。</summary>
    LowWordFirst,
}

/// <summary>保存在有界内存历史队列中的 Modbus 诊断事件。</summary>
/// <param name="TimestampUtc">事件发生 UTC 时间。</param>
/// <param name="Severity">事件严重等级。</param>
/// <param name="Code">程序可检索的稳定事件代码。</param>
/// <param name="Message">事件中文描述。</param>
/// <param name="Exception">关联异常对象。</param>
public sealed record ModbusDiagnosticEvent(DateTimeOffset TimestampUtc, ModbusDiagnosticSeverity Severity, string Code, string Message, Exception? Exception = null);

/// <summary>最近一次经过校验的客户端请求摘要。</summary>
/// <param name="TimestampUtc">收到请求的 UTC 时间。</param>
/// <param name="UnitIdentifier">请求报文中的站号 Unit ID。</param>
/// <param name="FunctionCode">请求功能码。</param>
/// <param name="StartAddress">请求零基起始地址。</param>
/// <param name="Quantity">请求读取寄存器数量。</param>
/// <param name="Accepted">是否通过只读、站号与范围校验。</param>
public sealed record ModbusRequestInfo(DateTimeOffset TimestampUtc, byte UnitIdentifier, byte FunctionCode, ushort StartAddress, ushort Quantity, bool Accepted);

/// <summary>最近一次成功发布到寄存器的快照摘要。</summary>
/// <param name="PublishedAtUtc">写入底层寄存器缓冲的 UTC 时间。</param>
/// <param name="CapturedAtUtc">业务指标的采集 UTC 时间。</param>
/// <param name="Sequence">单调递增快照流水号。</param>
/// <param name="StartAddress">快照零基起始地址。</param>
/// <param name="RegisterCount">本次写入寄存器总数。</param>
public sealed record ModbusPublishInfo(DateTimeOffset PublishedAtUtc, DateTimeOffset CapturedAtUtc, long Sequence, ushort StartAddress, int RegisterCount);

/// <summary>适合界面轮询绑定与健康检查的服务端瞬时状态快照。</summary>
/// <param name="State">当前生命周期状态。</param>
/// <param name="LocalEndpoint">实际绑定监听端点。</param>
/// <param name="ConnectedClients">当前在线客户端数量。</param>
/// <param name="TotalRequests">累计收到请求总数。</param>
/// <param name="RejectedRequests">累计拒绝请求总数。</param>
/// <param name="PublishedSnapshots">累计发布快照次数。</param>
/// <param name="LastRequest">最近请求摘要。</param>
/// <param name="LastPublish">最近发布摘要。</param>
/// <param name="LastError">最近错误文本。</param>
public sealed record ModbusTcpServerStatus(ModbusServerState State, IPEndPoint? LocalEndpoint, int ConnectedClients, long TotalRequests, long RejectedRequests, long PublishedSnapshots, ModbusRequestInfo? LastRequest, ModbusPublishInfo? LastPublish, string? LastError);

/// <summary>与序列化和 UI 解耦的无状态点位定义记录。</summary>
/// <param name="Order">全局唯一的逻辑点位编号与排列顺序。</param>
/// <param name="DataType">点位数据类型。</param>
/// <param name="DisplayName">展示名称。</param>
/// <param name="Unit">工程单位。</param>
/// <param name="Comment">点位备注。</param>
/// <param name="Enabled">是否参与连续寄存器布局。</param>
public sealed record ModbusPointDefinition(int Order, ModbusPointDataType DataType, string DisplayName, string Unit, string Comment, bool Enabled = true);

/// <summary>完成自动地址排位后的单个运行时点位布局信息。</summary>
/// <param name="Order">逻辑点位顺序编号。</param>
/// <param name="DataType">点位数据类型。</param>
/// <param name="DisplayName">展示名称。</param>
/// <param name="Unit">工程单位。</param>
/// <param name="Comment">点位备注。</param>
/// <param name="RelativeAddress">相对于块起点的偏移字数。</param>
/// <param name="ProtocolAddress">Modbus PDU 中的零基协议地址。</param>
/// <param name="ReferenceAddress">六位保持寄存器参考地址（400001 起）。</param>
/// <param name="RegisterCount">占用的 16 位寄存器字数。</param>
public sealed record ModbusRegisterPointLayout(int Order, ModbusPointDataType DataType, string DisplayName, string Unit, string Comment, int RelativeAddress, ushort ProtocolAddress, int ReferenceAddress, int RegisterCount);

/// <summary>只读 Modbus TCP 服务端的不可变启动配置参数。</summary>
public sealed record ModbusTcpServerOptions
{
    /// <summary>本机绑定的监听 IP 地址，默认为全部网卡。</summary>
    public IPAddress BindAddress { get; init; } = IPAddress.Any;
    /// <summary>TCP 监听端口，默认为 502。</summary>
    public int Port { get; init; } = 502;
    /// <summary>允许访问的站号；0 表示接受任意 Unit ID。</summary>
    public byte AcceptedUnitIdentifier { get; init; } = 1;
    /// <summary>从协议地址 0 开始允许读取的最大寄存器数量。</summary>
    public int RegisterCount { get; init; } = 4096;
    /// <summary>最大并发 TCP 客户端连接数。</summary>
    public int MaxConnections { get; init; } = 64;
    /// <summary>客户端无活动时的空闲断连超时。</summary>
    public TimeSpan ConnectionTimeout { get; init; } = TimeSpan.FromMinutes(2);
    /// <summary>内存中保留的诊断事件队列容量上限。</summary>
    public int DiagnosticHistoryCapacity { get; init; } = 500;

    /// <summary>在绑定端口前统一验证所有启动参数范围。</summary>
    internal void Validate()
    {
        ArgumentNullException.ThrowIfNull(BindAddress);
        CheckRange(Port is <= IPEndPoint.MinPort or > IPEndPoint.MaxPort, nameof(Port), Port, "端口必须在 1～65535 之间。");
        CheckRange(RegisterCount is < 1 or > 65536, nameof(RegisterCount), RegisterCount, "寄存器数量必须在 1～65536 之间。");
        CheckRange(MaxConnections is < 0 or > 10_000, nameof(MaxConnections), MaxConnections, "最大连接数必须在 0～10000 之间。");
        CheckRange(ConnectionTimeout <= TimeSpan.Zero || ConnectionTimeout > TimeSpan.FromDays(1), nameof(ConnectionTimeout), ConnectionTimeout, "连接超时必须大于零且不能超过一天。");
        CheckRange(DiagnosticHistoryCapacity is < 1 or > 100_000, nameof(DiagnosticHistoryCapacity), DiagnosticHistoryCapacity, "诊断记录容量必须在 1～100000 之间。");
    }

    /// <summary>条件不合法时抛出统一的参数越界异常。</summary>
    private static void CheckRange(bool invalid, string paramName, object value, string msg)
    {
        if (invalid) throw new ArgumentOutOfRangeException(paramName, value, msg);
    }
}

/// <summary>用于一次原子发布到只读寄存器的不可变寄存器数据块。</summary>
public sealed class ModbusRegisterSnapshot
{
    private readonly ushort[] _registers;

    /// <summary>复制调用方寄存器数组创建不可变快照并校验地址空间。</summary>
    public ModbusRegisterSnapshot(ushort startAddress, ReadOnlySpan<ushort> registers, long sequence, DateTimeOffset? capturedAtUtc = null)
    {
        if (registers.IsEmpty) throw new ArgumentException("寄存器快照至少必须包含一个寄存器。", nameof(registers));
        if (startAddress + registers.Length > 65536) throw new ArgumentOutOfRangeException(nameof(registers), "寄存器快照超出了 Modbus 0～65535 地址空间。");
        (StartAddress, Sequence, CapturedAtUtc, _registers) = (startAddress, sequence, capturedAtUtc ?? DateTimeOffset.UtcNow, registers.ToArray());
    }

    /// <summary>Modbus PDU 零基起始地址。</summary>
    public ushort StartAddress { get; }
    /// <summary>业务层递增快照流水号。</summary>
    public long Sequence { get; }
    /// <summary>业务数据采集 UTC 时间。</summary>
    public DateTimeOffset CapturedAtUtc { get; }
    /// <summary>只读连续 16 位寄存器内容视图。</summary>
    public ReadOnlyMemory<ushort> Registers => _registers;
}

/// <summary>具备完整生命周期与原子快照发布能力的只读 Modbus TCP 服务端抽象。</summary>
public interface IModbusTcpServer : IAsyncDisposable
{
    /// <summary>状态切换、请求被拒绝或发生生命周期异常时触发。</summary>
    event EventHandler<ModbusDiagnosticEvent>? DiagnosticEmitted;
    /// <summary>获取当前服务端不可变状态副本。</summary>
    ModbusTcpServerStatus GetStatus();
    /// <summary>获取按时间从旧到新排列的有界诊断记录。</summary>
    IReadOnlyList<ModbusDiagnosticEvent> GetRecentDiagnostics();
    /// <summary>使用指定配置启动监听；相同配置重复启动保持幂等。</summary>
    Task StartAsync(ModbusTcpServerOptions options, CancellationToken cancellationToken = default);
    /// <summary>停止监听并断开全部活动客户端连接。</summary>
    Task StopAsync(CancellationToken cancellationToken = default);
    /// <summary>在底层协议同步锁内原子发布一组寄存器快照。</summary>
    void Publish(ModbusRegisterSnapshot snapshot);
}

/// <summary>在强类型快照属性上声明默认 Modbus 点位契约的特性。</summary>
[AttributeUsage(AttributeTargets.Property, AllowMultiple = false, Inherited = true)]
public sealed class ModbusPointAttribute : Attribute
{
    /// <summary>声明点位在连续块中的唯一顺序及数据类型。</summary>
    public ModbusPointAttribute(int order, ModbusPointDataType dataType)
    {
        if (order < 0) throw new ArgumentOutOfRangeException(nameof(order), order, "点位顺序不能为负数。");
        if (!Enum.IsDefined(dataType)) throw new ArgumentOutOfRangeException(nameof(dataType), dataType, "未知的 Modbus 点位数据类型。");
        (Order, DataType) = (order, dataType);
    }

    /// <summary>全局唯一点位编号与排列顺序。</summary>
    public int Order { get; }
    /// <summary>占用的寄存器数据类型。</summary>
    public ModbusPointDataType DataType { get; }
    /// <summary>界面与点表显示的中文名称。</summary>
    public string DisplayName { get; init; } = string.Empty;
    /// <summary>点位工程单位。</summary>
    public string Unit { get; init; } = string.Empty;
    /// <summary>点位备注说明。</summary>
    public string Comment { get; init; } = string.Empty;
}

/// <summary>从标注了 <see cref="ModbusPointAttribute"/> 的快照类型反射读取默认点位定义与当前属性值。</summary>
public static class ModbusPointCatalog
{
    /// <summary>读取泛型快照类型的公开点位定义集合。</summary>
    public static IReadOnlyList<ModbusPointDefinition> FromType<TSnapshot>() => FromType(typeof(TSnapshot));

    /// <summary>读取指定快照类型的公开点位定义，并校验 CLR 属性类型与 Order 唯一性。</summary>
    public static IReadOnlyList<ModbusPointDefinition> FromType(Type snapshotType)
    {
        ArgumentNullException.ThrowIfNull(snapshotType);
        List<ModbusPointDefinition> definitions = [];
        HashSet<int> orders = [];
        foreach (PropertyInfo prop in snapshotType.GetProperties(BindingFlags.Instance | BindingFlags.Public))
        {
            if (prop.GetCustomAttribute<ModbusPointAttribute>(true) is not { } attr) continue;
            Type expected = attr.DataType == ModbusPointDataType.UInt16 ? typeof(ushort) : typeof(uint);
            if (prop.PropertyType != expected) throw new InvalidOperationException($"属性 {snapshotType.Name}.{prop.Name} 的 CLR 类型是 {prop.PropertyType.Name}，但 {attr.DataType} 要求使用 {expected.Name}。");
            if (!orders.Add(attr.Order)) throw new InvalidOperationException($"点位顺序 {attr.Order} 重复。");
            definitions.Add(new ModbusPointDefinition(attr.Order, attr.DataType, string.IsNullOrWhiteSpace(attr.DisplayName) ? prop.Name : attr.DisplayName, attr.Unit, attr.Comment));
        }
        return definitions.Count == 0 ? throw new InvalidOperationException($"类型 {snapshotType.FullName} 没有声明任何 ModbusPointAttribute。") : [.. definitions.OrderBy(static d => d.Order)];
    }

    /// <summary>按唯一 Order 读取快照实例各带特性属性的当前无符号整数值。</summary>
    public static IReadOnlyDictionary<int, ulong> ReadValues<TSnapshot>(TSnapshot snapshot) where TSnapshot : class
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        Type type = snapshot.GetType();
        _ = FromType(type);
        Dictionary<int, ulong> values = [];
        foreach (PropertyInfo prop in type.GetProperties(BindingFlags.Instance | BindingFlags.Public))
            if (prop.GetCustomAttribute<ModbusPointAttribute>(true) is { } attr)
                values.Add(attr.Order, prop.GetValue(snapshot) switch { ushort u16 => u16, uint u32 => u32, _ => throw new InvalidOperationException($"属性 {type.Name}.{prop.Name} 没有可读取的 UInt16/UInt32 值。") });
        return values;
    }
}

/// <summary>在六位保持寄存器参考地址（400001～465536）与 PDU 零基协议地址间换算。</summary>
public static class ModbusHoldingAddressConverter
{
    /// <summary>六位保持寄存器参考地址起点（400001）。</summary>
    public const int ReferenceBase = 400001;

    /// <summary>将六位保持寄存器参考地址转换为零基 PDU 协议地址。</summary>
    public static ushort ToProtocolAddress(int referenceAddress)
        => referenceAddress is >= ReferenceBase and <= ReferenceBase + ushort.MaxValue
            ? checked((ushort)(referenceAddress - ReferenceBase))
            : throw new ArgumentOutOfRangeException(nameof(referenceAddress), referenceAddress, "保持寄存器起点必须使用 400001～465536 六位地址。");

    /// <summary>将零基 PDU 协议地址转换为六位保持寄存器参考地址。</summary>
    public static int ToReferenceAddress(ushort protocolAddress) => ReferenceBase + protocolAddress;
}

/// <summary>从唯一起点开始的连续保持寄存器自动排位结果。</summary>
/// <param name="startReferenceAddress">块起点六位参考地址。</param>
/// <param name="startProtocolAddress">块起点零基 PDU 地址。</param>
/// <param name="registerCount">连续占用的 16 位寄存器总字数。</param>
/// <param name="points">按顺序紧密排列的已启用点位集合。</param>
public sealed class ModbusRegisterLayout(int startReferenceAddress, ushort startProtocolAddress, int registerCount, IReadOnlyList<ModbusRegisterPointLayout> points)
{
    /// <summary>块起点六位参考地址。</summary>
    public int StartReferenceAddress { get; } = startReferenceAddress;
    /// <summary>块起点零基 PDU 地址。</summary>
    public ushort StartProtocolAddress { get; } = startProtocolAddress;
    /// <summary>连续占用的 16 位寄存器总字数。</summary>
    public int RegisterCount { get; } = registerCount;
    /// <summary>按顺序紧密排列的已启用点位集合。</summary>
    public IReadOnlyList<ModbusRegisterPointLayout> Points { get; } = points;
}

/// <summary>根据起点与点位顺序自动计算无重叠连续寄存器地址布局。</summary>
public static class ModbusRegisterLayoutBuilder
{
    /// <summary>校验顺序唯一性与地址上限后生成连续寄存器布局。</summary>
    public static ModbusRegisterLayout Build(int startReferenceAddress, IEnumerable<ModbusPointDefinition> definitions)
    {
        ArgumentNullException.ThrowIfNull(definitions);
        ushort startProtocol = ModbusHoldingAddressConverter.ToProtocolAddress(startReferenceAddress);
        ModbusPointDefinition[] all = definitions.ToArray();
        HashSet<int> orders = [];
        foreach (ModbusPointDefinition d in all)
        {
            if (d.Order < 0) throw new InvalidOperationException("点位顺序不能为负数。");
            _ = GetRegisterCount(d.DataType);
            if (!orders.Add(d.Order)) throw new InvalidOperationException($"点位顺序 {d.Order} 重复；Order 必须全局唯一。");
        }
        ModbusPointDefinition[] enabled = [.. all.Where(static d => d.Enabled).OrderBy(static d => d.Order)];
        if (enabled.Length == 0) throw new InvalidOperationException("至少需要启用一个 Modbus 点位。");
        List<ModbusRegisterPointLayout> points = new(enabled.Length);
        int rel = 0;
        foreach (ModbusPointDefinition d in enabled)
        {
            int count = GetRegisterCount(d.DataType), proto = startProtocol + rel;
            if (proto + count > ushort.MaxValue + 1) throw new InvalidOperationException($"顺序 {d.Order} 的点位超出了 Modbus 0～65535 地址空间。");
            ushort protoAddr = checked((ushort)proto);
            points.Add(new ModbusRegisterPointLayout(d.Order, d.DataType, d.DisplayName, d.Unit, d.Comment, rel, protoAddr, ModbusHoldingAddressConverter.ToReferenceAddress(protoAddr), count));
            rel += count;
        }
        return new ModbusRegisterLayout(startReferenceAddress, startProtocol, rel, points.AsReadOnly());
    }

    /// <summary>获取指定数据类型占用的 16 位寄存器字数。</summary>
    public static int GetRegisterCount(ModbusPointDataType dataType) => dataType switch
    {
        ModbusPointDataType.UInt16 => 1,
        ModbusPointDataType.UInt32 => 2,
        _ => throw new ArgumentOutOfRangeException(nameof(dataType), dataType, "未知的点位数据类型。")
    };
}

/// <summary>将排位后的连续寄存器布局与业务数值表编码为原子快照。</summary>
public static class ModbusRegisterLayoutEncoder
{
    /// <summary>按布局顺序编码所有点位到 16 位寄存器数组并封装为不可变快照。</summary>
    public static ModbusRegisterSnapshot CreateSnapshot(ModbusRegisterLayout layout, IReadOnlyDictionary<int, ulong> values, long sequence, ModbusWordOrder wordOrder = ModbusWordOrder.HighWordFirst, DateTimeOffset? capturedAtUtc = null)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(values);
        ushort[] regs = new ushort[layout.RegisterCount];
        foreach (ModbusRegisterPointLayout p in layout.Points)
        {
            if (!values.TryGetValue(p.Order, out ulong value)) throw new KeyNotFoundException($"没有为顺序 {p.Order} 的点位提供发布值。");
            if (p.DataType == ModbusPointDataType.UInt16)
            {
                if (value > ushort.MaxValue) throw new OverflowException($"顺序 {p.Order} 的值 {value} 超出 UInt16 范围。");
                ModbusRegisterCodec.WriteUInt16(regs, p.RelativeAddress, (ushort)value);
            }
            else if (p.DataType == ModbusPointDataType.UInt32)
            {
                if (value > uint.MaxValue) throw new OverflowException($"顺序 {p.Order} 的值 {value} 超出 UInt32 范围。");
                ModbusRegisterCodec.WriteUInt32(regs, p.RelativeAddress, (uint)value, wordOrder);
            }
            else throw new ArgumentOutOfRangeException(nameof(p.DataType), p.DataType, "未知的点位数据类型。");
        }
        return new ModbusRegisterSnapshot(layout.StartProtocolAddress, regs, sequence, capturedAtUtc);
    }
}

/// <summary>无分配 16/32/64 位整数与 Modbus 连续寄存器序列之间的字序编解码工具。</summary>
public static class ModbusRegisterCodec
{
    /// <summary>写入单个无符号 16 位寄存器。</summary>
    public static void WriteUInt16(Span<ushort> destination, int address, ushort value) => WriteWords(destination, address, value, 1, ModbusWordOrder.HighWordFirst);
    /// <summary>读取单个无符号 16 位寄存器。</summary>
    public static ushort ReadUInt16(ReadOnlySpan<ushort> source, int address) => (ushort)ReadWords(source, address, 1, ModbusWordOrder.HighWordFirst);
    /// <summary>按指定字序写入无符号 32 位整数到两个连续寄存器。</summary>
    public static void WriteUInt32(Span<ushort> destination, int address, uint value, ModbusWordOrder wordOrder = ModbusWordOrder.HighWordFirst) => WriteWords(destination, address, value, 2, wordOrder);
    /// <summary>按指定字序从两个连续寄存器读取无符号 32 位整数。</summary>
    public static uint ReadUInt32(ReadOnlySpan<ushort> source, int address, ModbusWordOrder wordOrder = ModbusWordOrder.HighWordFirst) => (uint)ReadWords(source, address, 2, wordOrder);
    /// <summary>按指定字序写入有符号 32 位整数到两个连续寄存器。</summary>
    public static void WriteInt32(Span<ushort> destination, int address, int value, ModbusWordOrder wordOrder = ModbusWordOrder.HighWordFirst) => WriteWords(destination, address, unchecked((uint)value), 2, wordOrder);
    /// <summary>按指定字序从两个连续寄存器读取有符号 32 位整数。</summary>
    public static int ReadInt32(ReadOnlySpan<ushort> source, int address, ModbusWordOrder wordOrder = ModbusWordOrder.HighWordFirst) => unchecked((int)ReadUInt32(source, address, wordOrder));
    /// <summary>按指定字序写入无符号 64 位整数到四个连续寄存器。</summary>
    public static void WriteUInt64(Span<ushort> destination, int address, ulong value, ModbusWordOrder wordOrder = ModbusWordOrder.HighWordFirst) => WriteWords(destination, address, value, 4, wordOrder);
    /// <summary>按指定字序从四个连续寄存器读取无符号 64 位整数。</summary>
    public static ulong ReadUInt64(ReadOnlySpan<ushort> source, int address, ModbusWordOrder wordOrder = ModbusWordOrder.HighWordFirst) => ReadWords(source, address, 4, wordOrder);

    /// <summary>按字数与字序统一写入 1/2/4 个连续 16 位寄存器。</summary>
    private static void WriteWords(Span<ushort> destination, int address, ulong value, int wordCount, ModbusWordOrder wordOrder)
    {
        EnsureRangeAndOrder(destination.Length, address, wordCount, wordOrder);
        Span<ushort> words = stackalloc ushort[4];
        for (int i = 0; i < wordCount; i++)
            words[wordCount - 1 - i] = (ushort)(value >> (i * 16));
        if (wordOrder == ModbusWordOrder.LowWordFirst) words[..wordCount].Reverse();
        words[..wordCount].CopyTo(destination[address..]);
    }

    /// <summary>按字数与字序统一从 1/2/4 个连续 16 位寄存器组装无符号整数。</summary>
    private static ulong ReadWords(ReadOnlySpan<ushort> source, int address, int wordCount, ModbusWordOrder wordOrder)
    {
        EnsureRangeAndOrder(source.Length, address, wordCount, wordOrder);
        Span<ushort> words = stackalloc ushort[4];
        source.Slice(address, wordCount).CopyTo(words);
        if (wordOrder == ModbusWordOrder.LowWordFirst) words[..wordCount].Reverse();
        ulong result = 0;
        for (int i = 0; i < wordCount; i++)
            result = (result << 16) | words[i];
        return result;
    }

    /// <summary>校验读写缓冲区边界及字序枚举合法性。</summary>
    private static void EnsureRangeAndOrder(int bufferLength, int address, int wordCount, ModbusWordOrder wordOrder)
    {
        if (address < 0 || address > bufferLength - wordCount) throw new ArgumentOutOfRangeException(nameof(address), address, $"该数值需要 {wordCount} 个寄存器，但缓冲区长度只有 {bufferLength}。");
        if (!Enum.IsDefined(wordOrder)) throw new ArgumentOutOfRangeException(nameof(wordOrder), wordOrder, "未知的 Modbus 字顺序。");
    }
}
