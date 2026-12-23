using System.Net;
using System.Windows.Threading;
using HanGao.ModbusTcp;

namespace HanGao.RobotInfo.Modbus;

/// <summary>托管只读 Modbus TCP 服务端并按配置周期自动发布最新业务寄存器快照。</summary>
public sealed class RobotInfoModbusServerHost : IAsyncDisposable
{
    private readonly IModbusTcpServer _server;
    private readonly Func<RobotInfoModbusRegisterData>? _readLiveData;
    private readonly DispatcherTimer _publishTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
    private readonly SemaphoreSlim _gate = new(1, 1);
    private ModbusRegisterLayout? _layout;
    private (int Order, ModbusPointDataType DataType, ulong DefaultVal, ModbusRegisterPointConfiguration Ui)[]? _runtimePoints;
    private ModbusWordOrder _wordOrder = ModbusWordOrder.HighWordFirst;
    private long _sequence;
    private int _started, _disposed;

    /// <summary>使用默认协议实现创建托管实例。</summary>
    public RobotInfoModbusServerHost() : this(new FluentModbusTcpServer(), null) { }

    /// <summary>使用默认协议实现与实时业务数据读取委托创建托管实例。</summary>
    public RobotInfoModbusServerHost(Func<RobotInfoModbusRegisterData> readLiveData) : this(new FluentModbusTcpServer(), readLiveData) => ArgumentNullException.ThrowIfNull(readLiveData);

    /// <summary>使用指定底层服务端实现创建托管实例（便于测试注入）。</summary>
    internal RobotInfoModbusServerHost(IModbusTcpServer server, Func<RobotInfoModbusRegisterData>? readLiveData = null)
    {
        _server = server ?? throw new ArgumentNullException(nameof(server));
        _readLiveData = readLiveData;
        _publishTimer.Tick += OnPublishTick;
    }

    /// <summary>周期性发布寄存器失败时触发的事件。</summary>
    public event Action<Exception>? PublishFailed;
    /// <summary>最近一次发布失败错误摘要；发布成功后自动清零。</summary>
    public string? LastPublishError { get; private set; }

    /// <summary>按当前 XML 配置校验布局、启动监听器并立即发布首帧数据。</summary>
    public async Task StartAsync(RobotInfoModbusConfiguration configuration, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ThrowIfDisposed();
        await _gate.WaitAsync(cancellationToken);
        try
        {
            ThrowIfDisposed();
            if (Volatile.Read(ref _started) != 0) return;
            ModbusRegisterLayout layout = configuration.ValidateAndCreateLayout();
            var defaults = RobotInfoModbusConfiguration.ReadBuiltInValues(new RobotInfoModbusRegisterData());
            _layout = layout;
            _runtimePoints = configuration.RegisterPoints.Where(static p => p.Enabled).Select(p => (p.Order, p.DataType, defaults.GetValueOrDefault(p.Order), p)).ToArray();
            _wordOrder = configuration.WordOrder;
            _publishTimer.Interval = TimeSpan.FromMilliseconds(configuration.PublishIntervalMilliseconds);
            await _server.StartAsync(new ModbusTcpServerOptions { BindAddress = IPAddress.Any, Port = configuration.Port, AcceptedUnitIdentifier = configuration.UnitIdentifier, RegisterCount = checked(layout.StartProtocolAddress + layout.RegisterCount), MaxConnections = configuration.MaxConnections, ConnectionTimeout = TimeSpan.FromSeconds(configuration.ConnectionTimeoutSeconds), DiagnosticHistoryCapacity = 500 }, cancellationToken);
            Interlocked.Exchange(ref _sequence, 0);
            Volatile.Write(ref _started, 1);
            PublishNow();
            _publishTimer.Start();
        }
        catch
        {
            Volatile.Write(ref _started, 0);
            (_layout, _runtimePoints) = (null, null);
            await _server.StopAsync(CancellationToken.None);
            throw;
        }
        finally { _gate.Release(); }
    }

    /// <summary>读取实时业务数据（无委托时回退默认值）并原子发布到服务端保持寄存器。</summary>
    public void PublishNow()
    {
        ThrowIfDisposed();
        if (Volatile.Read(ref _started) == 0 || _runtimePoints is null || _layout is null) throw new InvalidOperationException("Modbus TCP 服务端尚未启动。");
        RobotInfoModbusRegisterData? live = _readLiveData?.Invoke();
        Dictionary<int, ulong> values = new(_runtimePoints.Length);
        foreach (var (order, dataType, fallback, ui) in _runtimePoints)
        {
            ulong val = live is not null && RobotInfoModbusConfiguration.TryReadBuiltInValue(live, order, out ulong lv) ? lv : fallback;
            ulong max = dataType switch { ModbusPointDataType.UInt16 => ushort.MaxValue, ModbusPointDataType.UInt32 => uint.MaxValue, _ => throw new InvalidOperationException($"顺序 {order} 使用了不支持的数据类型 {dataType}。") };
            if (val > max) throw new OverflowException($"顺序 {order} 的当前值 {val} 超出 {dataType} 范围。");
            values[order] = val;
            ui.CurrentValueText = val.ToString();
        }
        _server.Publish(ModbusRegisterLayoutEncoder.CreateSnapshot(_layout, values, Interlocked.Increment(ref _sequence), _wordOrder, DateTimeOffset.UtcNow));
        LastPublishError = null;
    }

    /// <summary>获取底层服务瞬时状态快照。</summary>
    public ModbusTcpServerStatus GetStatus() => _server.GetStatus();
    /// <summary>获取最近的有界内存诊断记录。</summary>
    public IReadOnlyList<ModbusDiagnosticEvent> GetRecentDiagnostics() => _server.GetRecentDiagnostics();

    /// <summary>停止周期发布及服务端监听连接。</summary>
    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (Interlocked.Exchange(ref _started, 0) == 0) return;
            _publishTimer.Stop();
            await _server.StopAsync(cancellationToken);
            (_layout, _runtimePoints) = (null, null);
        }
        finally { _gate.Release(); }
    }

    /// <summary>永久停止服务并释放定时器和底层服务端资源。</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _publishTimer.Stop();
        _publishTimer.Tick -= OnPublishTick;
        Volatile.Write(ref _started, 0);
        await _server.DisposeAsync();
        (_layout, _runtimePoints) = (null, null);
        _gate.Dispose();
    }

    /// <summary>定时刷新寄存器快照并在异常时隔离通知日志订阅者。</summary>
    private void OnPublishTick(object? sender, EventArgs e)
    {
        try { PublishNow(); }
        catch (Exception ex)
        {
            LastPublishError = ex.Message;
            if (PublishFailed is { } handlers)
                foreach (Action<Exception> handler in handlers.GetInvocationList())
                    try { handler(ex); } catch { }
        }
    }

    /// <summary>当实例已释放时抛出 <see cref="ObjectDisposedException"/>。</summary>
    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
}
