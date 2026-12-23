using System.Diagnostics;
using System.Windows.Input;
using Robot_Info_Mes.Services.WifiControl;
using static Roboto_Socket_Library.Model.Roboto_Socket_Model;

namespace Robot_Info_Mes.ViewModel;

/// <summary>机器人通信监听、Client→Server 看板上报循环、Ping 与 Wi-Fi 保活监控及通信参数设置功能对象。</summary>
public sealed class CommunicationFeature : ObservableObject
{
    private readonly File_Int_Model _configuration;
    private readonly ProductionFeature _production;
    private readonly MonitorFeature _monitor;
    private readonly CancellationTokenSource _lifecycleCts = new();
    private readonly SemaphoreSlim _kanbanWakeSignal = new(0, 1);
    private int _uploadLoopStarted, _pingLoopStarted, _selectedSectionIndex;
    private long _kanbanReqStartTs;

    /// <summary>初始化通信运行模型、Wi-Fi 保活模块、设置行视图模型与监听启停/保存命令。</summary>
    public CommunicationFeature(File_Int_Model configuration, Socket_Robot_Info_Parameters_Model robotSocket, ProductionFeature production, MonitorFeature monitor, Action saveGlobalSettings, Action? requestAppShutdown = null)
        : this(configuration, robotSocket, production, monitor, saveGlobalSettings, null, null, requestAppShutdown) { }

    /// <summary>支持注入自定义 Wi-Fi 控制服务与时间参数的内部构造。</summary>
    internal CommunicationFeature(File_Int_Model configuration, Socket_Robot_Info_Parameters_Model robotSocket, ProductionFeature production, MonitorFeature monitor, Action saveGlobalSettings, IWifiControlService? wifiControl, WifiTimingOptions? wifiTiming = null, Action? requestAppShutdown = null)
    {
        (_configuration, RobotSocket, _production, _monitor) = (configuration, robotSocket, production, monitor);
        Wifi = new WifiReconnectFeature(configuration, wifiControl ?? new WindowsWifiControlService(), monitor.AddLog, saveGlobalSettings, WakeKanbanLoop, wifiTiming, requestAppShutdown);
        Mes_Run_Parameters_Model rp = RunParameters;
        WeldState = ToggleSettingField.Bind(rp, nameof(rp.Mes_Weld_Display_Enabled), "焊接开关", "控制收到机器人焊接信号时是否显示三维焊接光与焊接痕迹；关闭后忽略上报的焊接信号显示");
        SaveCycleField = SliderSettingField.Bind(rp, nameof(rp.File_Save_Cycle_Time), "保存时间", "秒", 0.1, 10, 0.1, "{0:F1}");
        KanbanUpdateField = SliderSettingField.Bind(rp, nameof(rp.Sever_Cycle_Update_Time), "看板更新", "秒", 0.1, 10, 0.1, "{0:F1}");
        ConnectTimeoutField = SliderSettingField.Bind(rp, nameof(rp.Mes_Server_Connect_Time), "连接超时", "秒", 0.5, 10, 0.5, "{0:F1}");
        KanbanTimeoutField = SliderSettingField.Bind(rp, nameof(rp.Mes_Server_Info_Rece_Time), "看板超时", "秒", 0.1, 10, 0.1, "{0:F1}");
        ToggleServerCommand = new RelayCommand(ToggleRobotServer);
        SaveCommand = new RelayCommand(saveGlobalSettings);
    }

    /// <summary>持久化的通信与运行周期配置参数。</summary>
    public Mes_Run_Parameters_Model RunParameters => _configuration.Mes_Run_Parameters;
    /// <summary>本机机器人侧监听器、本地 IP 与服务器运行状态。</summary>
    public Socket_Robot_Info_Parameters_Model RobotSocket { get; }
    /// <summary>Client 连接 Server 所需的 Socket 客户端及发送状态。</summary>
    public Socket_Mes_Info_Parameters_Model KanbanClient { get; } = new();
    /// <summary>采集端 Wi-Fi 强关联检测、Ping 联动防抖与阶梯恢复功能对象。</summary>
    public WifiReconnectFeature Wifi { get; }

    /// <summary>通信设置左侧二级分类菜单当前选中索引（0 机器人通信 / 1 看板连接 / 2 Wi-Fi 保活）。</summary>
    public int SelectedSectionIndex
    {
        get => _selectedSectionIndex;
        set
        {
            int clamped = Math.Clamp(value, 0, 2);
            if (SetProperty(ref _selectedSectionIndex, clamped) && clamped == 2) Wifi.RefreshWirelessDiscovery();
        }
    }

    /// <summary>三维焊接效果显示开关行。</summary>
    public ToggleSettingField WeldState { get; }
    /// <summary>本地统计与 XML 保存周期配置行。</summary>
    public SliderSettingField SaveCycleField { get; }
    /// <summary>看板上报周期配置行。</summary>
    public SliderSettingField KanbanUpdateField { get; }
    /// <summary>看板 TCP 连接超时配置行。</summary>
    public SliderSettingField ConnectTimeoutField { get; }
    /// <summary>看板确认超时配置行。</summary>
    public SliderSettingField KanbanTimeoutField { get; }
    /// <summary>启停本机机器人监听服务的命令。</summary>
    public ICommand ToggleServerCommand { get; }
    /// <summary>保存全局通信参数到磁盘的命令。</summary>
    public ICommand SaveCommand { get; }

    /// <summary>在 Client 本机所有可用 IPv4 地址上启动机器人监听。</summary>
    public void StartRobotListeners() => SocketListenerUtility.StartListeners(RobotSocket, RunParameters.Sever_Socket_Port, "机器人", RunParameters.Socket_Robot_Model, HandleConnectLog, _monitor.AddLog, l =>
    {
        l.Robot_Info_Model_Data_Delegate = _production.ReceiveRobotFrame;
        l.Socket_ErrorInfo_delegate = _production.HandleRobotError;
        l.Socket_Receive_Meg = _monitor.QueueReceive;
        l.Socket_Send_Meg = _monitor.QueueSend;
    });

    /// <summary>停止看板上报、Ping 监控、机器人监听服务及正在等待的 Wi-Fi 恢复流程。</summary>
    public void Stop()
    {
        Wifi.Stop();
        try { RobotSocket.Server_List_End(); } catch { }
        try { _lifecycleCts.Cancel(); } catch { }
    }

    /// <summary>注册看板客户端回调并启动统一的 Ping/Wi-Fi 监控和业务上报循环。</summary>
    public void StartKanbanSync()
    {
        Socket_Receive c = KanbanClient.Socket_Client;
        c.Mes_Receive_Info_Data_Delegate = HandleKanbanResponse;
        c.Socket_ErrorInfo_delegate = HandleKanbanError;
        c.Socket_ConnectInfo_delegate = HandleConnectLog;
        c.Socket_Receive_Meg = _monitor.QueueReceive;
        c.Socket_Send_Meg = _monitor.QueueSend;
        StartPingMonitor();
        StartKanbanUploadLoop();
    }

    /// <summary>通用连接日志回调。</summary>
    public void HandleConnectLog(string log, Socket? socket)
    {
        if (log.StartsWith("Error:", StringComparison.Ordinal)) KanbanClient.Last_Communication_Error = log;
        _monitor.AddLog(log);
    }

    /// <summary>处理看板服务端回执并计算往返时延。</summary>
    public void HandleKanbanResponse(Mes_Server_Info_Data_Send receive)
    {
        long started = Interlocked.Read(ref _kanbanReqStartTs);
        KanbanClient.Last_Response_Time = DateTime.Now;
        KanbanClient.Last_Response_Milliseconds = started == 0 ? null : Math.Round(Stopwatch.GetElapsedTime(started).TotalMilliseconds, 1);
        KanbanClient.Last_Communication_Error = string.Empty;
        KanbanClient.Socket_Client_Type_State = Socket_Robot_Type_Enum.Ready;
        _monitor.AddLog($"上传看板信息更新时间：{receive.Socket_Update_Time}，业务往返：{KanbanClient.Last_Response_Milliseconds:0.0}ms");
    }

    /// <summary>看板链路异常回调：切换错误态、关闭失效连接并提前唤醒 Ping 检测。</summary>
    public void HandleKanbanError(string log, Socket? socket)
    {
        KanbanClient.Socket_Client_Type_State = Socket_Robot_Type_Enum.Error;
        KanbanClient.Last_Communication_Error = log;
        try
        {
            KanbanClient.Socket_Client.DisconnectClient();
            Wifi.NotifyKanbanFailure();
            _monitor.AddLog(log);
        }
        catch (Exception ex) { _monitor.AddLog(log + ex.Message); }
    }

    /// <summary>启停本机全部机器人监听器并同步设备离线状态。</summary>
    private void ToggleRobotServer()
    {
        try
        {
            if (RobotSocket.Sever_IsRuning)
            {
                StartRobotListeners();
                _monitor.AddLog("开启所有IP服务器连接：" + RunParameters.Sever_Socket_Port);
            }
            else
            {
                RobotSocket.Server_List_End();
                _production.DisconnectAllSenders();
                _monitor.AddLog("停止所有IP服务器连接!");
            }
        }
        catch (Exception ex)
        {
            RobotSocket.Sever_IsRuning = false;
            _monitor.AddLog("开启服务器接受失败！原因：" + ex.Message);
        }
    }

    /// <summary>启动长驻后台看板定时上报循环。</summary>
    private void StartKanbanUploadLoop()
    {
        if (Interlocked.Exchange(ref _uploadLoopStarted, 1) != 0) return;
        CancellationToken token = _lifecycleCts.Token;
        _ = Task.Run(async () =>
        {
            int fails = 0;
            while (!token.IsCancellationRequested)
            {
                try
                {
                    Socket_Receive client = KanbanClient.Socket_Client;
                    if (!client.IsClientConnected)
                    {
                        client.DisconnectClient();
                        KanbanClient.Socket_Client_Type_State = Socket_Robot_Type_Enum.Connecting;
                        int connectMs = SocketListenerUtility.SecondsToMilliseconds(RunParameters.Mes_Server_Connect_Time, 3000);
                        if (!client.Connect(RunParameters.Sever_Mes_Info_IP, RunParameters.Sever_Mes_Info_Port, connectMs))
                        {
                            KanbanClient.Socket_Client_Type_State = Socket_Robot_Type_Enum.Error;
                            await BackoffKanbanFailureAsync(++fails, token).ConfigureAwait(false);
                            continue;
                        }
                    }
                    Mes_Server_Info_Data_Receive send = _production.CreateKanbanSnapshot();
                    KanbanClient.Socket_Client_Type_State = Socket_Robot_Type_Enum.Working;
                    Interlocked.Exchange(ref _kanbanReqStartTs, Stopwatch.GetTimestamp());
                    int receMs = SocketListenerUtility.SecondsToMilliseconds(RunParameters.Mes_Server_Info_Rece_Time, 5000);
                    if (!client.TrySend_Val(Socket_Robot_Protocols_Enum.KUKA, Vision_Model_Enum.Mes_Server_Info_Rece_Data, send, receMs))
                    {
                        client.DisconnectClient();
                        await BackoffKanbanFailureAsync(++fails, token).ConfigureAwait(false);
                        continue;
                    }
                    fails = 0;
                    int nextMs = SocketListenerUtility.SecondsToMilliseconds(RunParameters.Sever_Cycle_Update_Time, 2000);
                    _ = await _kanbanWakeSignal.WaitAsync(Math.Max(100, nextMs), token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    HandleKanbanError($"Error:KANBAN_LOOP,阶段=上报循环，原因：{ex.Message}", KanbanClient.Socket_Client.Socket_Client);
                    await BackoffKanbanFailureAsync(++fails, token).ConfigureAwait(false);
                }
            }
        }, CancellationToken.None);
    }

    /// <summary>上报失败后唤醒 Wi-Fi 探测并按 1→2→4→5 秒退避等待下一轮重连。</summary>
    private Task BackoffKanbanFailureAsync(int failures, CancellationToken token)
    {
        Wifi.NotifyKanbanFailure();
        int delayMs = failures switch { <= 1 => 1000, 2 => 2000, 3 => 4000, _ => 5000 };
        return _kanbanWakeSignal.WaitAsync(delayMs, token);
    }

    /// <summary>启动每 2 秒执行一次的统一 ICMP Ping 与 Wi-Fi 状态检测循环。</summary>
    private void StartPingMonitor()
    {
        if (Interlocked.Exchange(ref _pingLoopStarted, 1) != 0) return;
        CancellationToken token = _lifecycleCts.Token;
        _ = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await Wifi.RunUnifiedPingCycleAsync(RunParameters.Sever_Mes_Info_IP, IsKanbanTcpHealthy, r => SocketListenerUtility.InvokeOnUi(() =>
                    {
                        KanbanClient.Ping_Is_Reachable = r.IsReachable;
                        KanbanClient.Ping_Latency_Text = r.DisplayText;
                        KanbanClient.Ping_Last_Update_Time = DateTime.Now;
                    }), token).ConfigureAwait(false);
                    await Wifi.WaitForNextPingSlotAsync(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    _monitor.AddLog($"Ping/Wi-Fi 巡检周期异常：{ex.Message}");
                    try { await Task.Delay(2000, token).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
                }
            }
        }, CancellationToken.None);
    }

    /// <summary>判断看板业务 TCP 链路近期是否正常收发。</summary>
    private bool IsKanbanTcpHealthy()
    {
        if (KanbanClient.Socket_Client_Type_State is not (Socket_Robot_Type_Enum.Ready or Socket_Robot_Type_Enum.Working) || KanbanClient.Last_Response_Time is not { } last) return false;
        double cycle = RunParameters.Sever_Cycle_Update_Time, grace = double.IsFinite(cycle) && cycle > 0 ? Math.Max(15.0, cycle * 3.0) : 15.0;
        return (DateTime.Now - last).TotalSeconds <= grace;
    }

    /// <summary>Wi-Fi 恢复成功后立即唤醒等待重连的看板上报循环。</summary>
    private void WakeKanbanLoop() { try { _kanbanWakeSignal.Release(); } catch (SemaphoreFullException) { } }
}
