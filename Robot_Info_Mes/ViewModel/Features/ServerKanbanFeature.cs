using System.Net;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Robot_Info_Mes.Model;
using Roboto_Socket_Library.Model;
using static Roboto_Socket_Library.Model.Roboto_Socket_Model;
using Application = System.Windows.Application;
using ListBox = System.Windows.Controls.ListBox;

namespace Robot_Info_Mes.ViewModel
{
    /// <summary>Server 看板汇总端监听、多设备快照合并、在线排前排序、离线判定与整页轮播功能对象。</summary>
    public sealed class ServerKanbanFeature : ObservableObject
    {
        private readonly File_Int_Model _configuration;
        private readonly Socket_Robot_Info_Parameters_Model _socketParameters;
        private readonly MonitorFeature _monitor;
        private readonly Action<string, Socket?> _connectLogHandler;

        // Server 端离线检查与文件保存解耦，避免保存周期被误当成通讯超时。
        private readonly DispatcherTimer _healthTimer = new();
        private readonly DispatcherTimer _saveTimer = new(
            DispatcherPriority.Normal,
            Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher);

        private DispatcherTimer? _scrollTimer;
        private ICommand? _autoScrollCommand;

        private Mes_Server_Info_Data _boardData = new();
        private Mes_Server_Info_List_Model _selectedBoard = new();
        private int _currentScrollIndex;

        /// <summary>初始化看板功能对象及其列表自动滚动命令。</summary>
        public ServerKanbanFeature(
            File_Int_Model configuration,
            Socket_Robot_Info_Parameters_Model socketParameters,
            MonitorFeature monitor,
            Action<string, Socket?> connectLogHandler)
        {
            _configuration = configuration;
            _socketParameters = socketParameters;
            _monitor = monitor;
            _connectLogHandler = connectLogHandler;
        }

        /// <summary>Server 端所有设备的月度汇总快照。</summary>
        public Mes_Server_Info_Data BoardData
        {
            get => _boardData;
            private set => SetProperty(ref _boardData, value);
        }

        /// <summary>Server 列表当前选中的设备项，供界面查看或扩展详情。</summary>
        public Mes_Server_Info_List_Model SelectedBoard
        {
            get => _selectedBoard;
            set => SetProperty(ref _selectedBoard, value);
        }

        /// <summary>Server 总设备列表自动滚动时的当前零基索引。</summary>
        public int CurrentScrollIndex
        {
            get => _currentScrollIndex;
            set => SetProperty(ref _currentScrollIndex, value);
        }

        /// <summary>在 Server 设备列表加载后启动整页自动滚动的命令。</summary>
        public ICommand StartAutoScrollCommand =>
            _autoScrollCommand ??= new RelayCommand<RoutedEventArgs>(StartAutoScroll);

        /// <summary>启动看板角色：开启上报端口监听、恢复月度汇总、启动离线健康检查与图表轮播。</summary>
        public void Start()
        {
            // 看板端接收内部 XML 消息，统一沿用 Socket 库中的 KUKA/XML 帧入口。
            _configuration.Mes_Run_Parameters.Socket_Robot_Model = Socket_Robot_Protocols_Enum.KUKA;

            SocketListenerUtility.StartListeners(
                _socketParameters,
                _configuration.Mes_Run_Parameters.Sever_Mes_Info_Port,
                "看板",
                _configuration.Mes_Run_Parameters.Socket_Robot_Model,
                _connectLogHandler,
                _monitor.AddLog,
                listener =>
                {
                    listener.Mes_Server_Info_Data_Delegate = ReceiveBoardSnapshot;
                    listener.Socket_ErrorInfo_delegate = HandleConnectionError;
                });

            // 存在时恢复本月最后快照，不存在时持久化层创建预置工艺列表。
            BoardData = File_Xml_Model.Read_Xml_File_Or_Default<Mes_Server_Info_Data>(_monitor.LogXmlRecovery);
            RemoveDuplicateBoards();

            foreach (Mes_Server_Info_List_Model item in BoardData.Mes_Server_Model_List)
            {
                item.Work_Factor_Seried.Mes_Date_Int();
            }

            _saveTimer.Interval = TimeSpan.FromSeconds(_configuration.Mes_Run_Parameters.File_Save_Cycle_Time);
            _saveTimer.Tick += OnSaveTimerTick;
            _saveTimer.Start();

            // 每秒独立检查最后一次有效上报；至少容忍 15 秒或三个上报周期，避免单包延迟造成闪断。
            _healthTimer.Interval = TimeSpan.FromSeconds(1);
            _healthTimer.Tick += (_, _) => UpdateOfflineBoards(DateTime.Now);
            _healthTimer.Start();

            // 把全局轮播周期应用到 Server 的每台设备图表。
            foreach (var item in BoardData.Mes_Server_Model_List)
            {
                item.Work_Factor_Seried.KanBan_List_Cycle_View_Time = _configuration.Mes_Run_Parameters.KanBan_List_Cycle_View_Time;
                item.Work_Factor_Seried.Mes_Data_View_Int();
            }
        }

        /// <summary>停止看板保存、健康检查及列表自动滚动定时器。</summary>
        public void Stop()
        {
            _saveTimer.Stop();
            _healthTimer.Stop();
            _scrollTimer?.Stop();
        }

        /// <summary>接收一个 Client 的完整 MES 快照，按工艺编号更新设备项并把在线设备排到前部。</summary>
        public Mes_Server_Info_Data_Send ReceiveBoardSnapshot(Mes_Server_Info_Data_Receive _Receive, Socket? _Socket)
        {
            var dispatcher = SocketListenerUtility.AppDispatcher
                ?? throw new InvalidOperationException("看板调度器已关闭。");
            DateTime receivedAt = DateTime.Now;
            var endpoint = _Socket?.RemoteEndPoint as IPEndPoint;

            // 首包也要完整应用后再确认。查找、建卡和排序在同一个 UI 调度器回调中完成。
            dispatcher.Invoke(() =>
            {
                if (SocketListenerUtility.IsClosedSocket(_Socket)) throw new ObjectDisposedException(nameof(_Socket));
                var items = BoardData.Mes_Server_Model_List;
                var process = _Receive.Robot_Mes_Info_Data.Robot_Process_Int;
                var item = items.FirstOrDefault(board =>
                    board.Mes_Robot_Info_Model_Data.Robot_Info_Data.Robot_Process_Int == process);
                bool isNew = item is null;
                item ??= new Mes_Server_Info_List_Model();
                ApplySnapshot(item, _Receive, endpoint, receivedAt);
                if (isNew)
                {
                    item.Work_Factor_Seried.KanBan_List_Cycle_View_Time =
                        _configuration.Mes_Run_Parameters.KanBan_List_Cycle_View_Time;
                    item.Work_Factor_Seried.Mes_Data_View_Int();
                    items.Add(item);
                }
                MoveOnlineBoardsToFront();
            });

            return new Mes_Server_Info_Data_Send();
        }

        /// <summary>恢复旧快照时，同一工艺保留最近更新的完整卡片。</summary>
        internal void RemoveDuplicateBoards()
        {
            var items = BoardData.Mes_Server_Model_List;
            foreach (var group in items.GroupBy(item => item.Mes_Robot_Info_Model_Data.Robot_Info_Data.Robot_Process_Int).ToArray())
            {
                var newest = group.OrderByDescending(item => item.Mes_Robot_Info_Model_Data.File_Update_Time).First();
                foreach (var duplicate in group.Where(item => !ReferenceEquals(item, newest)))
                {
                    duplicate.Mes_Robot_Info_Model_Data.Robot_Offline_Time.Stop();
                    items.Remove(duplicate);
                }
            }
        }

        /// <summary>在 UI 线程检查设备离线宽限时间，并重排状态变化后的看板。</summary>
        internal void UpdateOfflineBoards(DateTime now, IPEndPoint? endpoint = null)
        {
            double timeoutSeconds = GetOfflineTimeoutSeconds();
            bool changed = false;
            foreach (var item in BoardData.Mes_Server_Model_List)
            {
                if (endpoint is not null && !endpoint.Equals(item.Connetc_Mes_IP)) continue;
                var robot = item.Mes_Robot_Info_Model_Data;
                if (robot.Socket_Robot_Connect_State == Socket_Robot_Connect_State_Enum.Connected
                    && (now - robot.Socket_Last_Update_Time).TotalSeconds > timeoutSeconds)
                {
                    robot.Socket_Robot_Connect_State = Socket_Robot_Connect_State_Enum.Disconnected;
                    changed = true;
                }
            }
            if (changed) MoveOnlineBoardsToFront();
        }

        /// <summary>Server 端连接错误回调：记录异常，并在超过离线宽限期时更新对应设备在线状态。</summary>
        public void HandleConnectionError(string _log, Socket? _Socket)
        {
            IPEndPoint? remoteEndPoint = null;
            try
            {
                remoteEndPoint = _Socket?.RemoteEndPoint as IPEndPoint;
            }
            catch
            {
                // Socket 可能已被底层关闭；健康检查仍会根据最后成功上报时间完成离线判定。
            }

            if (remoteEndPoint != null)
            {
                SocketListenerUtility.InvokeOnUi(() => UpdateOfflineBoards(DateTime.Now, remoteEndPoint));
            }

            _monitor.AddLog(_log);
        }

        /// <summary>在看板 ListBox 装载完成后启动定时滚动，逐台将设备卡片带入视口。</summary>
        private void StartAutoScroll(RoutedEventArgs? args)
        {
            ListBox? listBox = args?.Source as ListBox;
            try
            {
                if (listBox is null) return;
                var items = BoardData.Mes_Server_Model_List;
                if (items.Count > 0)
                {
                    CurrentScrollIndex = Math.Clamp(CurrentScrollIndex, 0, items.Count - 1);
                    listBox.ScrollIntoView(items[CurrentScrollIndex]);
                    listBox.SelectedIndex = CurrentScrollIndex;
                }

                // DispatcherTimer 保证 ScrollIntoView 和 SelectedIndex 均在 UI 线程执行。
                _scrollTimer?.Stop();
                _scrollTimer = new DispatcherTimer
                {
                    Interval = TimeSpan.FromSeconds(Math.Max(1.0, _configuration.Mes_Run_Parameters.KanBan_ALLList_Cycle_View_Time))
                };
                _scrollTimer.Tick += (_, _) =>
                {
                    CurrentScrollIndex++;
                    if (BoardData.Mes_Server_Model_List.Count == 0) return;
                    if (CurrentScrollIndex > BoardData.Mes_Server_Model_List.Count - 1)
                    {
                        CurrentScrollIndex = 0;
                    }

                    listBox.ScrollIntoView(BoardData.Mes_Server_Model_List[CurrentScrollIndex]);
                    listBox.SelectedIndex = CurrentScrollIndex;
                };
                _scrollTimer.Start();
            }
            catch (Exception exception)
            {
                _monitor.AddLog(exception.Message);
            }
        }

        /// <summary>按配置周期维护看板月切数据并原子保存全体设备快照。</summary>
        private void OnSaveTimerTick(object? sender, EventArgs e)
        {
            try
            {
                DateTime now = DateTime.Now;

                // 月份变化时保留设备身份和集合结构，但清空所有上月日数据。
                if (BoardData.File_Update_Time.Year != now.Year
                    || BoardData.File_Update_Time.Month != now.Month)
                {
                    foreach (Mes_Server_Info_List_Model item in BoardData.Mes_Server_Model_List)
                    {
                        lock (item.Work_Factor_Seried.Sync)
                        {
                            item.Work_Factor_Seried.Mes_Date_Int();
                            item.Work_Factor_Seried.Mes_Data_Clear();
                        }
                    }
                }

                // 更新时间后整体原子保存，保证重启时能恢复一致的多设备快照。
                BoardData.File_Update_Time = now;
                File_Xml_Model.Save_Xml(BoardData);
                _monitor.AddLog("信息文件定时已到：" + _configuration.Mes_Run_Parameters.File_Save_Cycle_Time + "s，进行文件保存！");
            }
            catch (Exception exception)
            {
                // 保存失败不能让定时器异常终止整个进程；记录后等待下一周期重试。
                _monitor.AddLog("看板信息文件定时保存失败！原因：" + exception.Message);
            }
        }

        /// <summary>保持在线和离线各组原有顺序，把在线设备移到列表前部。</summary>
        private void MoveOnlineBoardsToFront()
        {
            var items = BoardData.Mes_Server_Model_List;
            int onlineIndex = 0;
            for (int index = 0; index < items.Count; index++)
            {
                if (items[index].Mes_Robot_Info_Model_Data.Socket_Robot_Connect_State != Socket_Robot_Connect_State_Enum.Connected)
                    continue;
                if (index != onlineIndex) items.Move(index, onlineIndex);
                onlineIndex++;
            }
        }

        /// <summary>计算看板判定单台 Client 离线前的超时秒数（至少 15 秒或三倍上传周期）。</summary>
        private double GetOfflineTimeoutSeconds()
        {
            double uploadCycleSeconds = _configuration.Mes_Run_Parameters.Sever_Cycle_Update_Time;
            if (double.IsNaN(uploadCycleSeconds)
                || double.IsInfinity(uploadCycleSeconds)
                || uploadCycleSeconds <= 0)
            {
                return 15;
            }

            return Math.Max(15, uploadCycleSeconds * 3);
        }

        /// <summary>将一个 Client 快照完整复制到对应 Server 设备项，并重接 LiveCharts 数据源。</summary>
        private static void ApplySnapshot(
            Mes_Server_Info_List_Model _Server,
            Mes_Server_Info_Data_Receive _Receive,
            IPEndPoint? endpoint,
            DateTime receivedAt)
        {
            // 图表集合的替换与 LiveCharts 测量、月度清理共用一把锁。
            lock (_Server.Work_Factor_Seried.Sync)
            {
                // 端点不进入 XML，只用于当前进程把后续 Socket 断开事件关联回设备。
                _Server.Connetc_Mes_IP = endpoint;

                Mes_Robot_Info_Model _Robot_Data = _Server.Mes_Robot_Info_Model_Data;
                Mes_Server_Date_Model _Server_Date = _Receive.Mes_Server_Date;

                // 首次上报或恢复在线时没有本轮的上一包。
                DateTime previous = _Robot_Data.Socket_Last_Update_Time;
                _Robot_Data.Socket_Cycle_Time = _Robot_Data.Socket_Robot_Connect_State == Socket_Robot_Connect_State_Enum.Connected
                    && previous != default && receivedAt >= previous ? receivedAt - previous : TimeSpan.Zero;
                _Robot_Data.Socket_Last_Update_Time = receivedAt;
                _Robot_Data.File_Update_Time = receivedAt;

                // 复制机器人原始状态字段，供设备身份、程序名、模式和区域状态绑定显示。
                _Robot_Data.Robot_Info_Data.Robot_Type = _Receive.Robot_Mes_Info_Data.Robot_Type;
                _Robot_Data.Robot_Info_Data.Vision_Model = _Receive.Robot_Mes_Info_Data.Vision_Model;
                _Robot_Data.Robot_Info_Data.Mes_Programs_Name = _Receive.Robot_Mes_Info_Data.Mes_Programs_Name;
                _Robot_Data.Robot_Info_Data.Mes_Robot_Mode = _Receive.Robot_Mes_Info_Data.Mes_Robot_Mode;
                _Robot_Data.Robot_Info_Data.Robot_Process_Int = _Receive.Robot_Mes_Info_Data.Robot_Process_Int;
                _Robot_Data.Robot_Info_Data.Mes_Work_A_State = _Receive.Robot_Mes_Info_Data.Mes_Work_A_State;
                _Robot_Data.Robot_Info_Data.Mes_Work_B_State = _Receive.Robot_Mes_Info_Data.Mes_Work_B_State;
                _Robot_Data.Robot_Info_Data.Mes_Work_C_State = _Receive.Robot_Mes_Info_Data.Mes_Work_C_State;
                _Robot_Data.Robot_Info_Data.Mes_Work_D_State = _Receive.Robot_Mes_Info_Data.Mes_Work_D_State;
                _Robot_Data.Robot_Info_Data.Mes_Weld_State = _Receive.Robot_Mes_Info_Data.Mes_Weld_State;

                // 按来源快照复制有效六轴，保留各设备自己的关节数据。
                _Robot_Data.Robot_Info_Data.Robot_Axis =
                    _Receive.Robot_Mes_Info_Data.Robot_Axis is null
                        ? null
                        : new Robot_Axis_Model(_Receive.Robot_Mes_Info_Data.Robot_Axis);

                // 复制当前节拍、产量及节拍外统计。
                _Robot_Data.Robot_Work_AB_Cycle.Timer_UI = _Server_Date.Robot_Work_AB_Cycle;
                _Robot_Data.Robot_Work_CD_Cycle.Timer_UI = _Server_Date.Robot_Work_CD_Cycle;
                _Robot_Data.Robot_Work_ABCD_Number = _Server_Date.Robot_Work_ABCD_Number;
                _Robot_Data.Work_Number_Pallets = _Server_Date.Work_Number_Pallets;
                _Robot_Data.Robot_Work_ABCD_Cycle_Mean = _Server_Date.Robot_Work_ABCD_Cycle_Mean;
                _Robot_Data.Robot_Time_Outside.Timer_UI = _Server_Date.Robot_Time_Outside;
                _Robot_Data.Robot_Robot_Time_Outside_List_Mean = _Server_Date.Robot_Robot_Time_Outside_List_Mean;

                // 复制今日四类时长以及跨日累计时长。
                _Robot_Data.Robot_Work_Time.Timer_UI = _Server_Date.Robot_Work_Time;
                _Robot_Data.Robot_Debug_Time.Timer_UI = _Server_Date.Robot_Debug_Time;
                _Robot_Data.Robot_Error_Time.Timer_UI = _Server_Date.Robot_Error_Time;
                _Robot_Data.Robot_Run_Time.Timer_UI = _Server_Date.Robot_Run_Time;

                _Robot_Data.Robot_Work_All_Time.Timer_UI = _Server_Date.Robot_Work_All_Time;
                _Robot_Data.Robot_Debug_All_Time.Timer_UI = _Server_Date.Robot_Debug_All_Time;
                _Robot_Data.Robot_Error_All_Time.Timer_UI = _Server_Date.Robot_Error_All_Time;
                _Robot_Data.Robot_Run_All_Time.Timer_UI = _Server_Date.Robot_Run_All_Time;

                // 替换样本集合引用，使后续持久化使用 Client 提供的完整序列。
                _Robot_Data.Robot_Work_ABCD_Cycle_List = _Server_Date.Robot_Work_ABCD_Cycle_List;
                _Robot_Data.Robot_Robot_Time_Outside_List = _Server_Date.Robot_Robot_Time_Outside_List;

                // 更新当前仪表值以及五条按日、两条逐件趋势数据。
                _Server.Work_Factor_Seried.Work_Cycle_Load_Factor.Value = _Server_Date.Work_Cycle_Load_Factor;
                _Server.Work_Factor_Seried.Work_Availability_Factor.Value = _Server_Date.Work_Availability_Factor;
                _Server.Work_Factor_Seried.Work_Performance_Factor.Value = _Server_Date.Work_Performance_Factor;

                _Server.Work_Factor_Seried.Robot_Work_ABCD_Number_List = _Server_Date.Robot_Work_ABCD_Number_List;
                _Server.Work_Factor_Seried.Work_Availability_Factor_List = _Server_Date.Work_Availability_Factor_List;
                _Server.Work_Factor_Seried.Work_Performance_Factor_List = _Server_Date.Work_Performance_Factor_List;
                _Server.Work_Factor_Seried.Robot_Work_Time_List = _Server_Date.Robot_Work_Time_List;
                _Server.Work_Factor_Seried.Robot_Work_ABCD_Cycle_Mean_List = _Server_Date.Robot_Work_ABCD_Cycle_Mean_List;
                _Server.Work_Factor_Seried.Robot_Work_ABCD_Cycle_List = _Server_Date.Robot_Work_ABCD_Cycle_List;
                _Server.Work_Factor_Seried.Robot_Robot_Time_Outside_List = _Server_Date.Robot_Robot_Time_Outside_List;
                // 同步 Client 工艺目标，保证 Server 合格线与现场配置一致。
                _Server.Work_Factor_Seried.Mes_Data_View_Max_Add(_Receive);

                // Series 是运行期对象，不随 XML/报文恢复；必须把六个 Values 重新指向刚替换的集合。
                _Server.Work_Factor_Seried.RebindSeriesValues();
                _Server.Work_Factor_Seried.SetTimeOutsideMean(_Server_Date.Robot_Robot_Time_Outside_List_Mean);

                // 所有字段应用完后再置在线，避免界面提前显示尚未完成的半份快照。
                _Robot_Data.Socket_Robot_Connect_State = Socket_Robot_Connect_State_Enum.Connected;
            }
        }
    }
}
