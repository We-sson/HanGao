using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HanGao.ModbusTcp;

namespace HanGao.RobotInfo.Modbus;

/// <summary>Robot_Info_Mes 的 Modbus TCP 设置、服务端生命周期与 SCADA 状态监控功能对象。</summary>
public sealed partial class RobotModbusFeature : ObservableObject, IAsyncDisposable
{
    private readonly string _configurationPath;
    private readonly Func<RobotInfoModbusConfiguration> _loadConfiguration;
    private readonly Action<RobotInfoModbusConfiguration> _saveConfiguration;
    private readonly Func<IReadOnlyList<string>> _discoverLocalAddresses;
    private readonly Action<string, MessageBoxImage> _log;
    private readonly Func<RobotInfoModbusRegisterData>? _readLiveData;
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private readonly DispatcherTimer _uiStatusTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private RobotInfoModbusServerHost? _serverHost;
    private bool _initialized, _disposed;

    /// <summary>创建功能实例并初始化操作命令；实际读取配置在 <see cref="Initialize"/> 执行。</summary>
    public RobotModbusFeature(string configurationPath, Func<RobotInfoModbusConfiguration> loadConfiguration, Action<RobotInfoModbusConfiguration> saveConfiguration, Func<IReadOnlyList<string>> discoverLocalAddresses, Action<string, MessageBoxImage> log, Func<RobotInfoModbusRegisterData>? readLiveData = null)
    {
        (_configurationPath, _loadConfiguration, _saveConfiguration, _discoverLocalAddresses, _log, _readLiveData) = (configurationPath, loadConfiguration, saveConfiguration, discoverLocalAddresses, log, readLiveData);
        SaveAndRestartModbusServerCommand = new AsyncRelayCommand(SaveAndRestartAsync);
        ToggleModbusServerCommand = new AsyncRelayCommand(ToggleAsync);
        RefreshModbusLayoutCommand = new RelayCommand(RefreshLayoutPreview);
        AddModbusUInt16PointCommand = new RelayCommand(() => AddCustomPoint(ModbusPointDataType.UInt16));
        AddModbusUInt32PointCommand = new RelayCommand(() => AddCustomPoint(ModbusPointDataType.UInt32));
        DeleteModbusPointCommand = new RelayCommand(DeleteSelectedPoint);
    }

    /// <summary>与全局配置同目录的 Modbus TCP 独立配置对象。</summary>
    [ObservableProperty] public partial RobotInfoModbusConfiguration ModbusTcpConfiguration { get; private set; } = RobotInfoModbusConfiguration.CreateDefault();
    /// <summary>点表数据类型下拉选项列表。</summary>
    public IReadOnlyList<ModbusPointDataType> ModbusPointDataTypeOptions { get; } = Enum.GetValues<ModbusPointDataType>();
    /// <summary>UInt32 字序下拉选项列表。</summary>
    public IReadOnlyList<ModbusWordOrder> ModbusWordOrderOptions { get; } = Enum.GetValues<ModbusWordOrder>();
    /// <summary>寄存器点表当前选中行。</summary>
    [ObservableProperty] public partial ModbusRegisterPointConfiguration? SelectedModbusRegisterPoint { get; set; }
    /// <summary>底层协议服务端瞬时状态。</summary>
    public ModbusTcpServerStatus? ModbusTcpStatus => _serverHost?.GetStatus();
    /// <summary>服务端运行状态中文显示文案。</summary>
    [ObservableProperty] public partial string ModbusServerStateText { get; private set; } = "未启动";
    /// <summary>顶栏状态胶囊使用的 Modbus 汇总状态键（Connected / Running / Stopped）。</summary>
    public string ModbusCapsuleState => ModbusScadaIsConnected ? "Connected" : ModbusServerIsRunning ? "Running" : "Stopped";
    /// <summary>顶栏状态胶囊展示的 Modbus 状态文案。</summary>
    public string ModbusCapsuleText => ModbusScadaIsConnected ? "SCADA 已连" : ModbusServerIsRunning ? "SCADA 待连" : $"Modbus {ModbusServerStateText}";
    /// <summary>主界面展示的当前连接/推荐监听端点文本。</summary>
    [ObservableProperty] public partial string ModbusEndpointText { get; private set; } = "—";
    /// <summary>可供 SCADA 访问的本机 IPv4 地址集合。</summary>
    public ObservableCollection<string> ModbusListeningIpAddresses { get; } = [];
    /// <summary>全部本机监听地址工具提示正文。</summary>
    [ObservableProperty] public partial string ModbusListeningAddressesToolTip { get; private set; } = "尚未枚举本机 IPv4 地址";
    /// <summary>SCADA 客户端连接状态标题。</summary>
    [ObservableProperty] public partial string ModbusScadaStateText { get; private set; } = "等待连接";
    /// <summary>SCADA 连接数及最近请求摘要信息。</summary>
    [ObservableProperty] public partial string ModbusScadaDetailText { get; private set; } = "0 个连接";
    /// <summary>最近一次服务端或发布错误文本。</summary>
    [ObservableProperty] public partial string ModbusLastErrorText { get; private set; } = "无";
    /// <summary>Modbus TCP 服务端是否正在运行。</summary>
    [ObservableProperty] public partial bool ModbusServerIsRunning { get; private set; }
    /// <summary>是否存在已连接的 SCADA 客户端。</summary>
    [ObservableProperty] public partial bool ModbusScadaIsConnected { get; private set; }
    /// <summary>保存配置并重建启动 Modbus TCP 服务端命令。</summary>
    public IAsyncRelayCommand SaveAndRestartModbusServerCommand { get; }
    /// <summary>切换开启或停止 Modbus TCP 服务端命令。</summary>
    public IAsyncRelayCommand ToggleModbusServerCommand { get; }
    /// <summary>重算并预览寄存器排位命令。</summary>
    public IRelayCommand RefreshModbusLayoutCommand { get; }
    /// <summary>新增 UInt16 自定义点位命令。</summary>
    public IRelayCommand AddModbusUInt16PointCommand { get; }
    /// <summary>新增 UInt32 自定义点位命令。</summary>
    public IRelayCommand AddModbusUInt32PointCommand { get; }
    /// <summary>删除自定义点位或禁用内置点位命令。</summary>
    public IRelayCommand DeleteModbusPointCommand { get; }

    /// <summary>加载并校验本地 XML 配置，挂载变更监听并启动状态刷新定时器。</summary>
    public void Initialize()
    {
        if (_initialized) return;
        string? loadError = null;
        try
        {
            RobotInfoModbusConfiguration loaded = _loadConfiguration();
            loaded.ConfigurationFilePath = _configurationPath;
            _ = loaded.ValidateAndCreateLayout();
            ModbusTcpConfiguration = loaded;
        }
        catch (Exception ex)
        {
            RobotInfoModbusConfiguration fallback = RobotInfoModbusConfiguration.CreateDefault();
            fallback.ConfigurationFilePath = _configurationPath;
            ModbusTcpConfiguration = fallback;
            ModbusLastErrorText = loadError = $"Modbus 配置读取或校验失败，已使用默认值。文件：{_configurationPath}；原因：{ex.Message}";
        }
        ModbusTcpConfiguration.RegisterPoints.CollectionChanged += OnPointsChanged;
        ModbusTcpConfiguration.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(RobotInfoModbusConfiguration.StartReferenceAddress)) RefreshLayoutPreview();
        };
        foreach (var p in ModbusTcpConfiguration.RegisterPoints) AttachPoint(p);
        RefreshLayoutPreview();
        RefreshListeningAddresses();
        if (loadError is not null)
        {
            ModbusTcpConfiguration.LayoutValidationMessage = "本地配置无效，当前使用默认值；保存后将写入当前结构";
            _log(loadError, MessageBoxImage.Error);
        }
        _uiStatusTimer.Tick += (_, _) => RefreshUiStatus();
        _uiStatusTimer.Start();
        _initialized = true;
    }

    /// <summary>若配置启用自动启动则安全启动服务端；失败仅记日志不抛异常。</summary>
    public async Task StartIfEnabledAsync()
    {
        if (ModbusTcpConfiguration.Enabled) await RunOpAsync(StartAsync, "Modbus TCP 服务端自动启动失败：");
        else RefreshUiStatus();
    }

    /// <summary>按当前配置启动 FC03 只读服务端并立即发布寄存器数据。</summary>
    public Task StartAsync() => WithGateAsync(async () =>
    {
        if (!ModbusTcpConfiguration.Enabled)
        {
            ModbusServerStateText = "已禁用";
            NotifyCapsuleProperties();
            return;
        }
        _ = ModbusTcpConfiguration.RecalculateLayout();
        await (_serverHost ??= CreateHost()).StartAsync(ModbusTcpConfiguration);
        RefreshListeningAddresses();
        RefreshUiStatus();
        _log($"Modbus TCP 服务端已监听全部本机 IPv4，端口 {ModbusTcpConfiguration.Port}，Unit={ModbusTcpConfiguration.UnitIdentifier}，FC03，起点={ModbusTcpConfiguration.StartReferenceAddress}。", MessageBoxImage.None);
    });

    /// <summary>停止 Modbus TCP 监听并刷新状态文案。</summary>
    public Task StopAsync() => WithGateAsync(async () =>
    {
        if (_serverHost is not null) await _serverHost.StopAsync();
        RefreshListeningAddresses();
        RefreshUiStatus();
        _log("Modbus TCP 服务端已停止。", MessageBoxImage.None);
    });

    /// <summary>停止状态轮询并释放服务端宿主及信号量资源。</summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _uiStatusTimer.Stop();
        await WithGateAsync(async () =>
        {
            if (_serverHost is null) return;
            await _serverHost.DisposeAsync();
            _serverHost = null;
        });
        _operationGate.Dispose();
        RefreshUiStatus();
    }

    /// <summary>在操作互斥门保护下顺序执行异步生命周期动作。</summary>
    private async Task WithGateAsync(Func<Task> action)
    {
        await _operationGate.WaitAsync();
        try { await action(); }
        finally { _operationGate.Release(); }
    }

    /// <summary>执行异步启动操作并将失败异常记录到错误文本与宿主日志。</summary>
    private async Task RunOpAsync(Func<Task> op, string errorPrefix)
    {
        try { await op(); }
        catch (Exception ex)
        {
            FailOp(errorPrefix, ex);
            RefreshUiStatus();
        }
    }

    /// <summary>记录错误状态与异常日志。</summary>
    private void FailOp(string prefix, Exception ex)
    {
        ModbusLastErrorText = ex.Message;
        _log(prefix + ex.Message, MessageBoxImage.Error);
    }

    /// <summary>点位集合增删时同步维护属性通知订阅并重新计算地址预览。</summary>
    private void OnPointsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems is not null) foreach (INotifyPropertyChanged n in e.OldItems.OfType<INotifyPropertyChanged>()) n.PropertyChanged -= OnPointPropertyChanged;
        if (e.NewItems is not null) foreach (ModbusRegisterPointConfiguration p in e.NewItems.OfType<ModbusRegisterPointConfiguration>()) AttachPoint(p);
        RefreshLayoutPreview();
    }

    /// <summary>为单个点位配置项挂载去重的属性变更监听。</summary>
    private void AttachPoint(ModbusRegisterPointConfiguration p)
    {
        p.PropertyChanged -= OnPointPropertyChanged;
        p.PropertyChanged += OnPointPropertyChanged;
    }

    /// <summary>点位顺序、启用开关或数据类型变更时触发重算自动地址。</summary>
    private void OnPointPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ModbusRegisterPointConfiguration.Order) or nameof(ModbusRegisterPointConfiguration.Enabled) or nameof(ModbusRegisterPointConfiguration.DataType)) RefreshLayoutPreview();
    }

    /// <summary>重新计算界面点表自动地址；校验失败时在提示栏显示错误。</summary>
    private void RefreshLayoutPreview()
    {
        try { ModbusTcpConfiguration.RecalculateLayout(); }
        catch (Exception ex)
        {
            foreach (var p in ModbusTcpConfiguration.RegisterPoints)
            {
                p.ReferenceAddress = p.ProtocolAddress = 0;
                p.AddressText = p.Enabled ? "配置错误" : "已禁用";
            }
            ModbusTcpConfiguration.LayoutValidationMessage = "配置无效：" + ex.Message;
            ModbusTcpConfiguration.RuntimeRegisterCount = 0;
        }
    }

    /// <summary>向配置表追加下一个可用 Order 的自定义点位。</summary>
    private void AddCustomPoint(ModbusPointDataType dataType)
    {
        int order = ModbusTcpConfiguration.RegisterPoints.Count == 0 ? 0 : ModbusTcpConfiguration.RegisterPoints.Max(static p => p.Order) + 1;
        var point = new ModbusRegisterPointConfiguration { Order = order, Enabled = true, DataType = dataType, DisplayName = "自定义点位", Comment = "XML 自定义点位；未接入业务时默认发布 0" };
        ModbusTcpConfiguration.RegisterPoints.Add(point);
        SelectedModbusRegisterPoint = point;
        _log($"已增加 {dataType} 点位，唯一顺序为 {order}，地址由程序自动排位。", MessageBoxImage.None);
    }

    /// <summary>删除选中自定义点位；内置点位则设为禁用。</summary>
    private void DeleteSelectedPoint()
    {
        if (SelectedModbusRegisterPoint is not { } p)
        {
            _log("请先在 Modbus 点位表选择一行。", MessageBoxImage.Warning);
            return;
        }
        if (p.IsBuiltIn)
        {
            p.Enabled = false;
            _log($"内置点位 {p.DisplayName} 已改为禁用；保存并重启服务后生效。", MessageBoxImage.None);
            return;
        }
        ModbusTcpConfiguration.RegisterPoints.Remove(p);
        SelectedModbusRegisterPoint = null;
        _log($"已删除顺序 {p.Order} 的自定义 Modbus 点位。", MessageBoxImage.None);
    }

    /// <summary>校验配置、保存 XML 并按最新参数重启服务端。</summary>
    private async Task SaveAndRestartAsync()
    {
        try
        {
            _ = ModbusTcpConfiguration.ValidateAndCreateLayout();
            _saveConfiguration(ModbusTcpConfiguration);
            await WithGateAsync(async () =>
            {
                if (_serverHost is not null) await _serverHost.StopAsync();
                if (ModbusTcpConfiguration.Enabled) await (_serverHost ??= CreateHost()).StartAsync(ModbusTcpConfiguration);
            });
            RefreshUiStatus();
            _log("Modbus TCP 服务端配置已保存并重新加载：" + ModbusTcpConfiguration.ConfigurationFilePath, MessageBoxImage.None);
        }
        catch (Exception ex)
        {
            ModbusTcpConfiguration.LayoutValidationMessage = "保存/重启失败：" + ex.Message;
            FailOp("保存或重启 Modbus TCP 服务端失败：", ex);
        }
    }

    /// <summary>切换服务启停开关状态。</summary>
    private Task ToggleAsync()
    {
        ModbusTcpConfiguration.Enabled = !ModbusTcpConfiguration.Enabled;
        return ModbusTcpConfiguration.Enabled ? RunOpAsync(StartAsync, "启动 Modbus TCP 服务端失败：") : StopAsync();
    }

    /// <summary>创建挂载实时数据采集委托与发布异常通知的服务端宿主。</summary>
    private RobotInfoModbusServerHost CreateHost()
    {
        var host = _readLiveData is not null ? new RobotInfoModbusServerHost(_readLiveData) : new RobotInfoModbusServerHost();
        host.PublishFailed += ex => FailOp("Modbus TCP 服务端寄存器发布失败：", ex);
        return host;
    }

    /// <summary>刷新本机可供 SCADA 访问的 IPv4 地址集合，非回环地址优先排序。</summary>
    private void RefreshListeningAddresses()
    {
        IReadOnlyList<string> discovered;
        try { discovered = _discoverLocalAddresses(); }
        catch (Exception ex)
        {
            discovered = [IPAddress.Loopback.ToString()];
            ModbusListeningAddressesToolTip = "本机 IPv4 枚举失败，当前仅显示回环地址。原因：" + ex.Message;
        }
        string[] normalized = [.. discovered.Where(static t => IPAddress.TryParse(t, out IPAddress? addr) && addr.AddressFamily == AddressFamily.InterNetwork).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(static t => t == IPAddress.Loopback.ToString() ? 1 : 0).ThenBy(static t => t, StringComparer.OrdinalIgnoreCase)];
        if (normalized.Length == 0) normalized = [IPAddress.Loopback.ToString()];
        ModbusListeningIpAddresses.Clear();
        foreach (string a in normalized) ModbusListeningIpAddresses.Add(a);
    }

    /// <summary>读取当前活跃连接与监听端点状态并刷新 UI 文本与提示。</summary>
    private void RefreshUiStatus()
    {
        ModbusTcpServerStatus? st = _serverHost?.GetStatus();
        int port = st?.LocalEndpoint?.Port ?? ModbusTcpConfiguration.Port;
        IReadOnlyList<TcpConnectionInformation> active = [];
        if (st?.ConnectedClients > 0)
            try { active = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections().Where(c => c.State == TcpState.Established && c.LocalEndPoint.Port == port && c.LocalEndPoint.Address.AddressFamily == AddressFamily.InterNetwork).OrderBy(static c => c.LocalEndPoint.Address.ToString(), StringComparer.Ordinal).ThenBy(static c => c.RemoteEndPoint.Address.ToString(), StringComparer.Ordinal).ThenBy(static c => c.RemoteEndPoint.Port).ToArray(); }
            catch { }
        string[] localActive = [.. active.Select(static c => c.LocalEndPoint.Address.ToString()).Distinct(StringComparer.OrdinalIgnoreCase)];
        string primary = localActive.FirstOrDefault() ?? ModbusListeningIpAddresses.FirstOrDefault(static a => a != IPAddress.Loopback.ToString()) ?? ModbusListeningIpAddresses.FirstOrDefault() ?? IPAddress.Loopback.ToString();
        ModbusEndpointText = localActive.Length > 1 ? $"{primary}:{port} +{localActive.Length - 1}" : $"{primary}:{port}";
        ModbusListeningAddressesToolTip = (st?.State == ModbusServerState.Running ? "服务端正在监听全部本机 IPv4：" : "服务端启动后监听全部本机 IPv4：") + Environment.NewLine + string.Join(Environment.NewLine, ModbusListeningIpAddresses.Select(a => $"{a}:{port}")) + (localActive.Length > 0 ? Environment.NewLine + "当前连接使用：" + string.Join(", ", localActive.Select(a => $"{a}:{port}")) : string.Empty);
        ModbusServerIsRunning = st?.State == ModbusServerState.Running;
        ModbusScadaIsConnected = st?.ConnectedClients > 0;
        if (st is null)
        {
            ModbusServerStateText = ModbusTcpConfiguration.Enabled ? "未启动" : "已禁用";
            ModbusScadaStateText = "等待连接";
            ModbusScadaDetailText = "0 个连接";
            NotifyCapsuleProperties();
            return;
        }
        ModbusServerStateText = !ModbusTcpConfiguration.Enabled && st.State == ModbusServerState.Stopped ? "已禁用"
            : st.State switch { ModbusServerState.Starting => "启动中", ModbusServerState.Running => "运行中", ModbusServerState.Stopping => "停止中", ModbusServerState.Stopped => "已停止", ModbusServerState.Faulted => "故障", ModbusServerState.Disposed => "已释放", _ => st.State.ToString() };
        ModbusScadaStateText = ModbusScadaIsConnected ? $"已连接 {st.ConnectedClients}" : "等待连接";
        ModbusScadaDetailText = (st.LastRequest is null ? $"{st.ConnectedClients} 个连接 · 尚无读取" : $"{st.ConnectedClients} 个连接 · {st.LastRequest.TimestampUtc.ToLocalTime():HH:mm:ss} FC{st.LastRequest.FunctionCode:D2} PDU {st.LastRequest.StartAddress}") + (active.Count > 0 ? Environment.NewLine + "客户端：" + string.Join(", ", active.Select(static c => c.RemoteEndPoint.ToString()).Distinct(StringComparer.OrdinalIgnoreCase)) : string.Empty);
        ModbusLastErrorText = st.LastError ?? _serverHost?.LastPublishError ?? "无";
        NotifyCapsuleProperties();
    }

    /// <summary>同步通知顶栏胶囊联动属性更新。</summary>
    private void NotifyCapsuleProperties()
    {
        OnPropertyChanged(nameof(ModbusCapsuleState));
        OnPropertyChanged(nameof(ModbusCapsuleText));
    }
}
