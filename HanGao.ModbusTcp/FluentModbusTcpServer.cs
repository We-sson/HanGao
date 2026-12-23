using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using FluentModbus;

namespace HanGao.ModbusTcp;

/// <summary>基于 FluentModbus 的只读 Modbus TCP 服务端，固定开放 FC03 保持寄存器读取并拒绝 FC04 与一切写操作。</summary>
public sealed class FluentModbusTcpServer : IModbusTcpServer
{
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly object _serverGate = new();
    private readonly ConcurrentQueue<ModbusDiagnosticEvent> _diagnostics = new();
    private ModbusTcpServer? _server;
    private ModbusTcpServerOptions? _options;
    private IPEndPoint? _endpoint;
    private ModbusRequestInfo? _lastRequest;
    private ModbusPublishInfo? _lastPublish;
    private string? _lastError;
    private int _state = (int)ModbusServerState.Stopped, _disposed, _diagnosticCount;
    private long _totalRequests, _rejectedRequests, _publishedSnapshots;

    /// <summary>生命周期切换、请求被拒绝或启动停止异常时触发。</summary>
    public event EventHandler<ModbusDiagnosticEvent>? DiagnosticEmitted;

    /// <summary>获取当前只读服务端状态与收发计数快照。</summary>
    public ModbusTcpServerStatus GetStatus()
    {
        int connections = 0;
        IPEndPoint? ep;
        lock (_serverGate)
        {
            ep = _endpoint;
            if (_server is not null) lock (_server.Lock) connections = _server.ConnectionCount;
        }
        return new ModbusTcpServerStatus((ModbusServerState)Volatile.Read(ref _state), ep, connections, Interlocked.Read(ref _totalRequests), Interlocked.Read(ref _rejectedRequests), Interlocked.Read(ref _publishedSnapshots), Volatile.Read(ref _lastRequest), Volatile.Read(ref _lastPublish), Volatile.Read(ref _lastError));
    }

    /// <summary>获取最近保留的有界内存诊断事件。</summary>
    public IReadOnlyList<ModbusDiagnosticEvent> GetRecentDiagnostics() => _diagnostics.ToArray();

    /// <summary>校验配置并启动 Modbus TCP 监听，同配置重复调用直接返回。</summary>
    public async Task StartAsync(ModbusTcpServerOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        ThrowIfDisposed();
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            if ((ModbusServerState)Volatile.Read(ref _state) == ModbusServerState.Running)
            {
                if (options == _options) return;
                throw new InvalidOperationException("Modbus TCP 服务端已使用另一组参数运行；请先停止再重新启动。");
            }
            SetState(ModbusServerState.Starting, "SERVER_STARTING", "Modbus TCP 服务端正在启动。");
            var endpoint = new IPEndPoint(options.BindAddress, options.Port);
            var server = new ModbusTcpServer(isAsynchronous: true) { ConnectionTimeout = options.ConnectionTimeout, MaxConnections = options.MaxConnections };
            if (options.AcceptedUnitIdentifier != 0) server.AddUnit(options.AcceptedUnitIdentifier);
            server.RequestValidator = (unitId, func, addr, qty) => ValidateRequest(options, unitId, func, addr, qty);
            try
            {
                lock (_serverGate)
                {
                    server.Start(endpoint);
                    (_server, _options, _endpoint) = (server, options, endpoint);
                }
                Volatile.Write(ref _lastError, null);
                SetState(ModbusServerState.Running, "SERVER_STARTED", $"Modbus TCP 服务端已监听 {endpoint}。");
            }
            catch (Exception ex)
            {
                server.Dispose();
                Volatile.Write(ref _lastError, ex.Message);
                SetState(ModbusServerState.Faulted, "SERVER_START_FAILED", $"Modbus TCP 服务端无法在 {endpoint} 启动：{ex.Message}", ex);
                throw;
            }
        }
        finally { _lifecycleGate.Release(); }
    }

    /// <summary>停止监听并断开所有已连接的 Modbus 客户端。</summary>
    public Task StopAsync(CancellationToken cancellationToken = default) => StopCoreAsync(cancellationToken, disposing: false);

    /// <summary>在底层协议同步锁内将不可变寄存器快照以大端字节序发布到保持寄存器区。</summary>
    public void Publish(ModbusRegisterSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ThrowIfDisposed();
        lock (_serverGate)
        {
            if (_server is null || _options is null || (ModbusServerState)Volatile.Read(ref _state) != ModbusServerState.Running)
                throw new InvalidOperationException("Modbus TCP 服务端尚未运行，不能发布寄存器快照。");
            int endExclusive = snapshot.StartAddress + snapshot.Registers.Length;
            if (endExclusive > _options.RegisterCount)
                throw new ArgumentOutOfRangeException(nameof(snapshot), $"快照结束地址 {endExclusive - 1} 超出配置的可读范围 0～{_options.RegisterCount - 1}。");
            lock (_server.Lock)
            {
                Span<byte> dest = _server.GetHoldingRegisterBuffer(_options.AcceptedUnitIdentifier).Slice(snapshot.StartAddress * sizeof(ushort), snapshot.Registers.Length * sizeof(ushort));
                ReadOnlySpan<ushort> src = snapshot.Registers.Span;
                for (int i = 0; i < src.Length; i++)
                    BinaryPrimitives.WriteUInt16BigEndian(dest.Slice(i * sizeof(ushort), sizeof(ushort)), src[i]);
            }
            Interlocked.Increment(ref _publishedSnapshots);
            Volatile.Write(ref _lastPublish, new ModbusPublishInfo(DateTimeOffset.UtcNow, snapshot.CapturedAtUtc, snapshot.Sequence, snapshot.StartAddress, snapshot.Registers.Length));
        }
    }

    /// <summary>幂等停止服务并永久释放监听器及锁资源。</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await StopCoreAsync(CancellationToken.None, disposing: true).ConfigureAwait(false);
        Volatile.Write(ref _state, (int)ModbusServerState.Disposed);
        EmitDiagnostic(ModbusDiagnosticSeverity.Information, "SERVER_DISPOSED", "Modbus TCP 服务端已释放。");
        _lifecycleGate.Dispose();
    }

    /// <summary>在生命周期信号量保护下停止并销毁底层服务端对象。</summary>
    private async Task StopCoreAsync(CancellationToken cancellationToken, bool disposing)
    {
        if (!disposing) ThrowIfDisposed();
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if ((ModbusServerState)Volatile.Read(ref _state) is ModbusServerState.Stopped or ModbusServerState.Disposed) return;
            SetState(ModbusServerState.Stopping, "SERVER_STOPPING", "Modbus TCP 服务端正在停止。");
            Exception? stopError = null;
            lock (_serverGate)
            {
                ModbusTcpServer? server = _server;
                (_server, _options, _endpoint) = (null, null, null);
                if (server is not null)
                {
                    try { server.Stop(); }
                    catch (Exception ex) { stopError = ex; }
                    finally { server.Dispose(); }
                }
            }
            if (stopError is not null)
            {
                Volatile.Write(ref _lastError, stopError.Message);
                SetState(ModbusServerState.Faulted, "SERVER_STOP_FAILED", $"Modbus TCP 服务端停止时发生错误：{stopError.Message}", stopError);
                throw stopError;
            }
            SetState(ModbusServerState.Stopped, "SERVER_STOPPED", "Modbus TCP 服务端已停止。");
        }
        finally { _lifecycleGate.Release(); }
    }

    /// <summary>校验站号、FC03 只读功能码与地址界限并记录最近一次请求指标。</summary>
    private ModbusExceptionCode ValidateRequest(ModbusTcpServerOptions options, byte unitId, ModbusFunctionCode functionCode, ushort startAddress, ushort quantity)
    {
        bool okFunc = functionCode == ModbusFunctionCode.ReadHoldingRegisters;
        bool accepted = (options.AcceptedUnitIdentifier == 0 || unitId == options.AcceptedUnitIdentifier) && okFunc && quantity > 0 && (uint)startAddress + quantity <= options.RegisterCount;
        Interlocked.Increment(ref _totalRequests);
        Volatile.Write(ref _lastRequest, new ModbusRequestInfo(DateTimeOffset.UtcNow, unitId, (byte)functionCode, startAddress, quantity, accepted));
        if (accepted) return ModbusExceptionCode.OK;
        Interlocked.Increment(ref _rejectedRequests);
        ModbusExceptionCode error = !okFunc ? ModbusExceptionCode.IllegalFunction : ModbusExceptionCode.IllegalDataAddress;
        EmitDiagnostic(ModbusDiagnosticSeverity.Warning, "REQUEST_REJECTED", $"拒绝请求：Unit={unitId}，功能码={(byte)functionCode}，地址={startAddress}，数量={quantity}，异常码={(byte)error}。");
        return error;
    }

    /// <summary>原子更新服务端状态枚举并写入诊断队列。</summary>
    private void SetState(ModbusServerState state, string code, string message, Exception? exception = null)
    {
        Volatile.Write(ref _state, (int)state);
        EmitDiagnostic(exception is null ? ModbusDiagnosticSeverity.Information : ModbusDiagnosticSeverity.Error, code, message, exception);
    }

    /// <summary>写入有界诊断环形队列并逐一隔离派发诊断事件。</summary>
    private void EmitDiagnostic(ModbusDiagnosticSeverity severity, string code, string message, Exception? exception = null)
    {
        var ev = new ModbusDiagnosticEvent(DateTimeOffset.UtcNow, severity, code, message, exception);
        _diagnostics.Enqueue(ev);
        int count = Interlocked.Increment(ref _diagnosticCount), capacity = _options?.DiagnosticHistoryCapacity ?? 500;
        while (count > capacity && _diagnostics.TryDequeue(out _))
            count = Interlocked.Decrement(ref _diagnosticCount);
        if (DiagnosticEmitted is not { } handlers) return;
        foreach (EventHandler<ModbusDiagnosticEvent> handler in handlers.GetInvocationList())
            try { handler(this, ev); } catch { }
    }

    /// <summary>当实例已被释放时抛出 <see cref="ObjectDisposedException"/>。</summary>
    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
}
