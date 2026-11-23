using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Robot_Info_Mes.Model;
using Roboto_Socket_Library;
using Roboto_Socket_Library.Model;
using static Roboto_Socket_Library.Model.Roboto_Socket_Model;

namespace Robot_Info_Mes.ViewModel
{
    /// <summary>机器人通信监听、Client→Server 看板上报循环、Ping 可达性监控与通信参数设置功能对象。</summary>
    public sealed class CommunicationFeature : ObservableObject
    {
        private readonly File_Int_Model _configuration;
        private readonly ProductionFeature _production;
        private readonly MonitorFeature _monitor;
        private readonly Action _saveGlobalSettings;

        // 看板上报与 Ping 监控各自只允许启动一个后台循环。
        private int _kanbanUploadLoopStarted;
        private int _kanbanPingLoopStarted;
        private long _kanbanRequestStartedTimestamp;

        /// <summary>初始化通信运行模型、设置行视图模型与监听启停/保存命令。</summary>
        public CommunicationFeature(
            File_Int_Model configuration,
            Socket_Robot_Info_Parameters_Model robotSocket,
            ProductionFeature production,
            MonitorFeature monitor,
            Action saveGlobalSettings)
        {
            _configuration = configuration;
            RobotSocket = robotSocket;
            _production = production;
            _monitor = monitor;
            _saveGlobalSettings = saveGlobalSettings;

            WeldState = new ToggleSettingField(
                "焊接开关",
                () => _production.Mes_Robot_Info_Model_Data.Robot_Info_Data.Mes_Weld_State,
                setter: null,
                isReadOnly: true,
                toolTip: "只读：机器人通信程序 $OUT[1] 的激光输出状态");
            _production.WeldStateChanged += RefreshWeldState;

            SaveCycleField = new SliderSettingField(
                "保存时间", "秒", 0.1, 10, 0.1,
                () => RunParameters.File_Save_Cycle_Time,
                v => RunParameters.File_Save_Cycle_Time = v,
                RunParameters, nameof(Mes_Run_Parameters_Model.File_Save_Cycle_Time), "{0:F1}", 80);

            KanbanUpdateField = new SliderSettingField(
                "看板更新", "秒", 0.1, 10, 0.1,
                () => RunParameters.Sever_Cycle_Update_Time,
                v => RunParameters.Sever_Cycle_Update_Time = v,
                RunParameters, nameof(Mes_Run_Parameters_Model.Sever_Cycle_Update_Time), "{0:F1}", 80);

            ConnectTimeoutField = new SliderSettingField(
                "连接超时", "秒", 0.5, 10, 0.5,
                () => RunParameters.Mes_Server_Connect_Time,
                v => RunParameters.Mes_Server_Connect_Time = v,
                RunParameters, nameof(Mes_Run_Parameters_Model.Mes_Server_Connect_Time), "{0:F1}", 80);

            KanbanTimeoutField = new SliderSettingField(
                "看板超时", "秒", 0.1, 10, 0.1,
                () => RunParameters.Mes_Server_Info_Rece_Time,
                v => RunParameters.Mes_Server_Info_Rece_Time = v,
                RunParameters, nameof(Mes_Run_Parameters_Model.Mes_Server_Info_Rece_Time), "{0:F1}", 80);

            ToggleServerCommand = new RelayCommand(ToggleRobotServer);
            SaveCommand = new RelayCommand(_saveGlobalSettings);
        }

        /// <summary>持久化的通信与运行周期配置参数。</summary>
        public Mes_Run_Parameters_Model RunParameters => _configuration.Mes_Run_Parameters;

        /// <summary>本机机器人侧监听器、本地 IP 与服务器运行状态。</summary>
        public Socket_Robot_Info_Parameters_Model RobotSocket { get; }

        /// <summary>Client 连接 Server 所需的 Socket 客户端及发送状态。</summary>
        public Socket_Mes_Info_Parameters_Model KanbanClient { get; } = new();

        /// <summary>只读显示机器人 $OUT[1] 的焊接输出状态行。</summary>
        public ToggleSettingField WeldState { get; }

        /// <summary>本地统计及 XML 快照保存周期配置行。</summary>
        public SliderSettingField SaveCycleField { get; }

        /// <summary>Client 连续向 Server 上报完整快照的周期配置行。</summary>
        public SliderSettingField KanbanUpdateField { get; }

        /// <summary>建立看板 TCP 连接允许等待的超时配置行。</summary>
        public SliderSettingField ConnectTimeoutField { get; }

        /// <summary>单次上报等待 Server 确认消息的超时配置行。</summary>
        public SliderSettingField KanbanTimeoutField { get; }

        /// <summary>切换本机机器人监听服务开启或停止的命令。</summary>
        public ICommand ToggleServerCommand { get; }

        /// <summary>将配置参数写入磁盘并同步运行态目标的命令。</summary>
        public ICommand SaveCommand { get; }

        /// <summary>刷新只读焊接输出开关显示状态。</summary>
        public void RefreshWeldState() => WeldState.Refresh();

        /// <summary>在 Client 本机的所有可用 IPv4 地址上创建机器人监听器并绑定回调。</summary>
        public void StartRobotListeners()
        {
            SocketListenerUtility.StartListeners(
                RobotSocket,
                RunParameters.Sever_Socket_Port,
                "机器人",
                RunParameters.Socket_Robot_Model,
                HandleConnectLog,
                _monitor.AddLog,
                listener =>
                {
                    listener.Robot_Info_Model_Data_Delegate = _production.ReceiveRobotFrame;
                    listener.Socket_ErrorInfo_delegate = _production.HandleRobotError;
                    listener.Socket_Receive_Meg = _monitor.QueueReceive;
                    listener.Socket_Send_Meg = _monitor.QueueSend;
                });
        }

        /// <summary>注册看板客户端回调并启动 ICMP Ping 检测和业务上报循环。</summary>
        public void StartKanbanSync()
        {
            KanbanClient.Socket_Client.Mes_Receive_Info_Data_Delegate = HandleKanbanResponse;
            KanbanClient.Socket_Client.Socket_ErrorInfo_delegate = HandleKanbanError;
            KanbanClient.Socket_Client.Socket_ConnectInfo_delegate = HandleConnectLog;
            KanbanClient.Socket_Client.Socket_Receive_Meg = _monitor.QueueReceive;
            KanbanClient.Socket_Client.Socket_Send_Meg = _monitor.QueueSend;

            StartPingMonitor();
            StartKanbanUploadLoop();
        }

        /// <summary>通用连接状态回调；连接建立信息只进入日志，不改写具体业务状态。</summary>
        public void HandleConnectLog(string _log, Socket? _Socket)
        {
            if (_log.StartsWith("Error:", StringComparison.Ordinal))
            {
                KanbanClient.Last_Communication_Error = _log;
            }

            _monitor.AddLog(_log);
        }

        /// <summary>处理 Server 对 Client 上报的确认消息，并记录业务往返耗时。</summary>
        public void HandleKanbanResponse(Mes_Server_Info_Data_Send _Receive)
        {
            long requestStarted = Interlocked.Read(ref _kanbanRequestStartedTimestamp);
            KanbanClient.Last_Response_Time = DateTime.Now;
            KanbanClient.Last_Response_Milliseconds = requestStarted == 0
                ? null
                : Math.Round(Stopwatch.GetElapsedTime(requestStarted).TotalMilliseconds, 1);
            KanbanClient.Last_Communication_Error = string.Empty;

            // Working→Ready 同步反映在客户端页顶栏，表示本轮数据已被 Server 接收并解析。
            KanbanClient.Socket_Client_Type_State = Socket_Robot_Type_Enum.Ready;

            _monitor.AddLog(
                $"上传看板信息更新时间：{_Receive.Socket_Update_Time}，业务往返：{KanbanClient.Last_Response_Milliseconds:0.0}ms");
        }

        /// <summary>Client→Server 通信错误回调：切换为错误状态、断开旧 Socket，等待后台循环重连。</summary>
        public void HandleKanbanError(string _log, Socket? _Socket)
        {
            KanbanClient.Socket_Client_Type_State = Socket_Robot_Type_Enum.Error;
            KanbanClient.Last_Communication_Error = _log;

            try
            {
                // 清理失效连接后，StartKanbanUploadLoop 下一轮会重新调用 Connect。
                KanbanClient.Socket_Client.DisconnectClient();
                _monitor.AddLog(_log);
            }
            catch (Exception exception)
            {
                _monitor.AddLog(_log + exception.Message);
            }
        }

        /// <summary>启停本机全部 IPv4 地址上的机器人监听器，并同步在线状态。</summary>
        private void ToggleRobotServer()
        {
            try
            {
                // Sever_IsRuning 与按钮状态双向绑定，进入命令时已经是用户期望的新状态。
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
            catch (Exception exception)
            {
                RobotSocket.Sever_IsRuning = false;
                _monitor.AddLog("开启服务器接受失败！原因：" + exception.Message);
            }
        }

        /// <summary>启动 Client→Server 的长驻上报循环；每轮等待业务回执，失败后按 1～5 秒退避重连。</summary>
        private void StartKanbanUploadLoop()
        {
            if (Interlocked.Exchange(ref _kanbanUploadLoopStarted, 1) != 0)
            {
                return;
            }

            // 网络等待和重连不能占用 UI 线程，因此使用后台任务承载整个生命周期。
            _ = Task.Run(async () =>
            {
                int consecutiveFailures = 0;
                while (true)
                {
                    try
                    {
                        Socket_Receive client = KanbanClient.Socket_Client;
                        if (!client.IsClientConnected)
                        {
                            client.DisconnectClient();
                            KanbanClient.Socket_Client_Type_State = Socket_Robot_Type_Enum.Connecting;

                            int connectTimeout = SocketListenerUtility.SecondsToMilliseconds(
                                RunParameters.Mes_Server_Connect_Time,
                                3000);
                            bool connected = client.Connect(
                                RunParameters.Sever_Mes_Info_IP,
                                RunParameters.Sever_Mes_Info_Port,
                                connectTimeout);

                            if (!connected)
                            {
                                KanbanClient.Socket_Client_Type_State = Socket_Robot_Type_Enum.Error;
                                consecutiveFailures++;
                                await Task.Delay(GetReconnectDelayMilliseconds(consecutiveFailures)).ConfigureAwait(false);
                                continue;
                            }
                        }

                        // 发送与接收在同一后台循环顺序完成，无需另一个无限期等待的 ManualResetEvent。
                        Mes_Server_Info_Data_Receive send = _production.CreateKanbanSnapshot();
                        KanbanClient.Socket_Client_Type_State = Socket_Robot_Type_Enum.Working;
                        Interlocked.Exchange(ref _kanbanRequestStartedTimestamp, Stopwatch.GetTimestamp());

                        bool succeeded = client.TrySend_Val(
                            Socket_Robot_Protocols_Enum.KUKA,
                            Vision_Model_Enum.Mes_Server_Info_Rece_Data,
                            send,
                            SocketListenerUtility.SecondsToMilliseconds(
                                RunParameters.Mes_Server_Info_Rece_Time,
                                5000));

                        if (!succeeded)
                        {
                            client.DisconnectClient();
                            consecutiveFailures++;
                            await Task.Delay(GetReconnectDelayMilliseconds(consecutiveFailures)).ConfigureAwait(false);
                            continue;
                        }

                        consecutiveFailures = 0;
                        await Task.Delay(SocketListenerUtility.SecondsToMilliseconds(
                            RunParameters.Sever_Cycle_Update_Time,
                            2000)).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        HandleKanbanError(
                            $"Error:KANBAN_LOOP,阶段=上报循环，原因：{ex.Message}",
                            KanbanClient.Socket_Client.Socket_Client);
                        consecutiveFailures++;
                        await Task.Delay(GetReconnectDelayMilliseconds(consecutiveFailures)).ConfigureAwait(false);
                    }
                }
            });
        }

        /// <summary>每两秒检测一次看板主机的 ICMP 可达性；该结果不参与 TCP/业务状态判定。</summary>
        private void StartPingMonitor()
        {
            if (Interlocked.Exchange(ref _kanbanPingLoopStarted, 1) != 0)
            {
                return;
            }

            _ = Task.Run(async () =>
            {
                while (true)
                {
                    bool reachable = false;
                    string displayText = "不可达";
                    string target = RunParameters.Sever_Mes_Info_IP;

                    try
                    {
                        using Ping ping = new();
                        PingReply reply = await ping.SendPingAsync(target, 1000).ConfigureAwait(false);
                        reachable = reply.Status == IPStatus.Success;
                        displayText = reachable
                            ? $"{reply.RoundtripTime} ms"
                            : reply.Status == IPStatus.TimedOut ? "超时" : "不可达";
                    }
                    catch
                    {
                        // ICMP 可能被防火墙禁用；只更新独立 Ping 指标，不改变看板业务通讯状态。
                    }

                    UpdatePingState(reachable, displayText);
                    await Task.Delay(2000).ConfigureAwait(false);
                }
            });
        }

        /// <summary>回到 UI 线程刷新看板主机 ICMP 可达状态与延迟文案。</summary>
        private void UpdatePingState(bool reachable, string displayText)
        {
            // Ping 结果在后台线程产生，统一回到 UI 线程写绑定属性。
            SocketListenerUtility.InvokeOnUi(() =>
            {
                KanbanClient.Ping_Is_Reachable = reachable;
                KanbanClient.Ping_Latency_Text = displayText;
                KanbanClient.Ping_Last_Update_Time = DateTime.Now;
            });
        }

        /// <summary>按连续失败次数计算看板重连退避间隔（1s → 2s → 4s → 5s）。</summary>
        private static int GetReconnectDelayMilliseconds(int consecutiveFailures) => consecutiveFailures switch
        {
            <= 1 => 1000,
            2 => 2000,
            3 => 4000,
            _ => 5000
        };
    }
}
