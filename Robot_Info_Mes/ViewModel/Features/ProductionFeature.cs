using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Net.Sockets;
using System.Windows.Input;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Generic_Extension;
using HanGao.RobotInfo.Modbus;
using PropertyChanged;
using Robot_Info_Mes.Model;
using RobotSimulator.Models;
using Roboto_Socket_Library.Model;
using static Roboto_Socket_Library.Model.Roboto_Socket_Model;
using Application = System.Windows.Application;

namespace Robot_Info_Mes.ViewModel
{
    /// <summary>客户端采集状态、生产节拍与 OEE 计算、周期存盘、看板快照构建与现场栈板清零功能对象。</summary>
    [DoNotNotify]
    public sealed partial class ProductionFeature : ObservableObject
    {
        private readonly File_Int_Model _configuration;
        private readonly SimulationFeature _simulation;
        private readonly MonitorFeature _monitor;
        private readonly HashSet<Socket> _robotSenders = [];
        private readonly double[] _robotAxesBuffer = new double[6];

        // 周期计算统计指标与落盘 XML 的 UI 调度定时器（由视图层模型持有，避免数据模型持有 UI 定时器）。
        private readonly DispatcherTimer _periodicSaveTimer = new(
            DispatcherPriority.Normal,
            Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher);

        private Socket? _lastRobotSender;
        private Robot_Axis_Model? _latestRobotAxes;
        private DateTime? _clientStatisticsDate;
        private bool _invalidAxesReported;

        /// <summary>创建生产与 OEE 状态管理功能对象。</summary>
        public ProductionFeature(
            File_Int_Model configuration,
            SimulationFeature simulation,
            MonitorFeature monitor)
        {
            _configuration = configuration;
            _simulation = simulation;
            _monitor = monitor;
            Mes_Robot_Info_Model_Data = new();
            Work_Factor_Seried = new();
            ClearPalletsCommand = new RelayCommand(ClearPallets);
            if (_configuration.Mes_Run_Parameters is INotifyPropertyChanged runNotify)
            {
                runNotify.PropertyChanged += HandleRunParametersChanged;
            }
        }

        /// <summary>当月度趋势模型实例因加载发生替换时通知关联配置项重绑监听。</summary>
        public event Action? SeriesModelChanged;

        /// <summary>本机机器人实时状态、节拍、产量和各类累计时长。</summary>
        [ObservableProperty]
        public partial Mes_Robot_Info_Model Mes_Robot_Info_Model_Data { get; private set; }


        /// <summary>当前设备的 OEE 数值、月度趋势及图表轮播状态。</summary>
        [ObservableProperty]
        public partial Work_Factor_Seried_Model Work_Factor_Seried { get; private set; }

        /// <summary>仅清空 Client 当前栈板计数；不修改当日产量及历史趋势。</summary>
        public ICommand ClearPalletsCommand { get; }

        /// <summary>从持久化 XML 恢复本机设备状态与本月趋势数据，损坏时回退默认值。</summary>
        public void LoadPersistedData()
        {
            Mes_Robot_Info_Model_Data =
                File_Xml_Model.Read_Xml_File_Or_Default<Mes_Robot_Info_Model>(_monitor.LogXmlRecovery);
            Work_Factor_Seried =
                File_Xml_Model.Read_Xml_File_Or_Default<Work_Factor_Seried_Model>(_monitor.LogXmlRecovery);
            SeriesModelChanged?.Invoke();
        }

        /// <summary>将配置中的 OEE 参考目标、轮播时长和保存周期统一同步到运行态模型与图表参考线。</summary>
        public void ApplyStandardAndCycleSettings()
        {
            var standard = _configuration.Mes_Standard_Time;
            Work_Factor_Seried.ApplyStandardTargets(
                standard.Work_Availability_Factor_Max,
                standard.Work_Performance_Factor_Max,
                standard.Robot_Work_ABCD_Number_Max,
                standard.Work_Standard_Time,
                standard.Work_Standard_Hours);
            Work_Factor_Seried.KanBan_List_Cycle_View_Time = _configuration.Mes_Run_Parameters.KanBan_List_Cycle_View_Time;
            _periodicSaveTimer.Interval =
                TimeSpan.FromSeconds(Math.Max(1.0, _configuration.Mes_Run_Parameters.File_Save_Cycle_Time));
        }

        /// <summary>恢复持久化的累计/今日时长偏移量并启动 Client 周期统计、自动存盘及趋势轮播。</summary>
        public void StartTimersAndPersistence()
        {
            Work_Factor_Seried.Mes_Date_Int();

            // XML 只恢复 Timer_UI；把它转成 offset 后，新 Stopwatch 才能从保存点继续累计。
            Time_Model[] persistedTimers =
            [
                Mes_Robot_Info_Model_Data.Robot_Debug_All_Time,
                Mes_Robot_Info_Model_Data.Robot_Error_All_Time,
                Mes_Robot_Info_Model_Data.Robot_Run_All_Time,
                Mes_Robot_Info_Model_Data.Robot_Work_All_Time,
                Mes_Robot_Info_Model_Data.Robot_Error_Time,
                Mes_Robot_Info_Model_Data.Robot_Debug_Time,
                Mes_Robot_Info_Model_Data.Robot_Work_Time,
                Mes_Robot_Info_Model_Data.Robot_Run_Time,
                Mes_Robot_Info_Model_Data.Robot_Time_Outside,
            ];
            foreach (Time_Model timer in persistedTimers)
            {
                timer.Time_Offset = timer.Timer_UI;
            }

            // 通讯周期是实时指标，不从上次运行恢复；首帧到达前保持 0。
            Mes_Robot_Info_Model_Data.Socket_Cycle_Time = TimeSpan.Zero;

            // 软件启动即进入“运行时长”；离线计时从零重启，直到收到第一份有效机器人数据。
            Mes_Robot_Info_Model_Data.Robot_Run_Time.Start();
            Mes_Robot_Info_Model_Data.Robot_Run_All_Time.Start();
            Mes_Robot_Info_Model_Data.Robot_Offline_Time.Reset();

            // 第六条曲线的数据属于机器人状态模型，构造图表后需把运行时集合重新接回 Series。
            Work_Factor_Seried.RebindSeriesValues(Mes_Robot_Info_Model_Data.Robot_Robot_Time_Outside_List);
            Work_Factor_Seried.SetTimeOutsideMean(Mes_Robot_Info_Model_Data.Robot_Robot_Time_Outside_List_Mean);

            // 把持久化工艺目标同时写入显示属性和对应水平参考线。
            ApplyStandardAndCycleSettings();

            // 按配置周期计算指标并保存两个独立 XML 快照。
            _periodicSaveTimer.Tick += OnPeriodicSaveTick;
            _periodicSaveTimer.Start();

            // 读取真实停留秒数后再启动轮播，避免默认 0 秒产生无效切换。
            Work_Factor_Seried.KanBan_List_Cycle_View_Time = _configuration.Mes_Run_Parameters.KanBan_List_Cycle_View_Time;
            Work_Factor_Seried.Mes_Data_View_Int();
            _monitor.AddLog("已读取本机设备信息文件！" + File_Xml_Model.GetXml_Path<File_Int_Model>(Get_Xml_File_Enum.File_Path));
            _monitor.AddLog("已经初始化软件！" + File_Xml_Model.GetXml_Path<Mes_Robot_Info_Model>(Get_Xml_File_Enum.File_Path));
        }

        /// <summary>停止客户端周期统计与存盘定时器。</summary>
        public void Stop()
        {
            if (_configuration.Mes_Run_Parameters is INotifyPropertyChanged runNotify)
            {
                runNotify.PropertyChanged -= HandleRunParametersChanged;
            }

            _periodicSaveTimer.Stop();
        }

        /// <summary>按当前“焊接开关”配置与连接态同步三维焊接有效状态；关闭时立即关闭显示，开启且在线时按最新上报信号同步。</summary>
        public void SyncWeldDisplayState()
        {
            lock (Work_Factor_Seried.Sync)
            {
                bool enabled = _configuration.Mes_Run_Parameters.Mes_Weld_Display_Enabled;
                if (!enabled)
                {
                    _simulation.SetWeldActive(false);
                    return;
                }

                if (Mes_Robot_Info_Model_Data.Socket_Robot_Connect_State == Socket_Robot_Connect_State_Enum.Connected)
                {
                    _simulation.SetWeldActive(Mes_Robot_Info_Model_Data.Robot_Info_Data.Mes_Weld_State);
                }
            }
        }

        /// <summary>在更换仿真机器人型号前清空上一次缓存的关节姿态。</summary>
        public void ClearLatestAxes() => _latestRobotAxes = null;

        /// <summary>停止所有监听后，清除所有在途连接来源并把客户端标记为断开。</summary>
        public void DisconnectAllSenders()
        {
            lock (Work_Factor_Seried.Sync)
            {
                _robotSenders.Clear();
                _lastRobotSender = null;
                SetRobotDisconnected();
            }
        }

        /// <summary>处理 Client 监听器收到的一帧机器人状态，并生成机器人侧应答。</summary>
        public Robot_Mes_Info_Data_Send ReceiveRobotFrame(Robot_Mes_Info_Data_Receive _Receive, Socket? _socket)
        {
            // 来源状态、计件和定时日切都由同一把锁串行处理。
            lock (Work_Factor_Seried.Sync)
            {
                var reply = new Robot_Mes_Info_Data_Send
                {
                    Socket_Polling_Time = (int)(_configuration.Mes_Run_Parameters.File_Save_Cycle_Time * 1000)
                };
                if (SocketListenerUtility.IsClosedSocket(_socket)) return reply;
                if (_Receive.Robot_Axis is { } axes && !axes.HasCompleteFiniteAxes())
                {
                    if (ReferenceEquals(_lastRobotSender, _socket))
                    {
                        CancelRobotCycle();
                    }
                    if (!_invalidAxesReported)
                    {
                        _monitor.AddLog("机器人角度报文被拒绝：需要完整且有效的 J1～J6，三维保留最近有效姿态。");
                    }
                    _invalidAxesReported = true;
                    return reply;
                }
                _invalidAxesReported = false;

                if (_socket is not null)
                {
                    _robotSenders.Add(_socket);
                    if (_lastRobotSender is not null && !ReferenceEquals(_lastRobotSender, _socket))
                    {
                        CancelRobotCycle();
                        Mes_Robot_Info_Model_Data.Socket_Last_Update_Time = default;
                    }
                    _lastRobotSender = _socket;
                }

                ApplyRobotData(_Receive);
                reply.IsStatus = true;
                return reply;
            }
        }

        /// <summary>直接把已解析的机器人报文应用到 Client 模型，并刷新节拍负荷率。</summary>
        public void SetRobotInfoData(Robot_Mes_Info_Data_Receive _Data) => ReceiveRobotFrame(_Data, null);

        /// <summary>机器人侧通信错误回调：当最后一个活动连接断开时将 Client 标记离线并记录原因。</summary>
        public void HandleRobotError(string _log, Socket? _Socket)
        {
            lock (Work_Factor_Seried.Sync)
            {
                if (_Socket is not null) _robotSenders.Remove(_Socket);
                if (_Socket is null || ReferenceEquals(_lastRobotSender, _Socket))
                {
                    CancelRobotCycle();
                    _lastRobotSender = null;
                }
                if (_robotSenders.Count == 0)
                {
                    SetRobotDisconnected();
                }
            }

            _monitor.AddLog(_log);
        }

        /// <summary>收包与定时保存共用日切标记，零点后先清昨日再记新产品。</summary>
        internal void EnsureStatisticsDate(DateTime now)
        {
            var previousDate = _clientStatisticsDate ?? Mes_Robot_Info_Model_Data.File_Update_Time.Date;
            if (previousDate == now.Date)
            {
                _clientStatisticsDate = now.Date;
                return;
            }
            if (previousDate.Year != now.Year || previousDate.Month != now.Month)
            {
                Work_Factor_Seried.Mes_Date_Int();
                Work_Factor_Seried.Mes_Data_Clear();
            }
            Mes_Robot_Info_Model_Data.Check_Day_Int_Time(now);
            _clientStatisticsDate = now.Date;
        }

        /// <summary>创建一份与当前可变模型解耦的 Client 上报快照。</summary>
        internal Mes_Server_Info_Data_Receive CreateKanbanSnapshot()
        {
            // 集合复制期间与采集线程、保存定时器使用同一把锁，避免枚举到正在修改的集合。
            lock (Work_Factor_Seried.Sync)
            {
                EnsureStatisticsDate(DateTime.Now);

                // 标量直接复制，集合创建新实例，避免 Socket 序列化枚举时源集合被定时器改写。
                return new Mes_Server_Info_Data_Receive()
                {
                    Vision_Model = Vision_Model_Enum.Mes_Server_Info_Send_Data,
                    Socket_Update_Time = DateTime.Now,
                    Robot_Mes_Info_Data = new Robot_Mes_Info_Data_Receive(Mes_Robot_Info_Model_Data.Robot_Info_Data)
                    {
                        Robot_Axis = _latestRobotAxes is null ? null : new Robot_Axis_Model(_latestRobotAxes)
                    },
                    Mes_Server_Date = new Mes_Server_Date_Model()
                    {
                        Robot_Debug_All_Time = Mes_Robot_Info_Model_Data.Robot_Debug_All_Time.Timer_UI,
                        Robot_Error_All_Time = Mes_Robot_Info_Model_Data.Robot_Error_All_Time.Timer_UI,
                        Robot_Run_All_Time = Mes_Robot_Info_Model_Data.Robot_Run_All_Time.Timer_UI,
                        Robot_Work_All_Time = Mes_Robot_Info_Model_Data.Robot_Work_All_Time.Timer_UI,

                        Robot_Debug_Time = Mes_Robot_Info_Model_Data.Robot_Debug_Time.Timer_UI,
                        Robot_Error_Time = Mes_Robot_Info_Model_Data.Robot_Error_Time.Timer_UI,
                        Robot_Run_Time = Mes_Robot_Info_Model_Data.Robot_Run_Time.Timer_UI,
                        Robot_Work_Time = Mes_Robot_Info_Model_Data.Robot_Work_Time.Timer_UI,

                        Work_Cycle_Load_Factor = Work_Factor_Seried.Work_Cycle_Load_Factor.Value ?? 0,
                        Work_Availability_Factor = Work_Factor_Seried.Work_Availability_Factor.Value ?? 0,
                        Work_Performance_Factor = Work_Factor_Seried.Work_Performance_Factor.Value ?? 0,

                        Robot_Work_AB_Cycle = Mes_Robot_Info_Model_Data.Robot_Work_AB_Cycle.Timer_UI,
                        Robot_Work_CD_Cycle = Mes_Robot_Info_Model_Data.Robot_Work_CD_Cycle.Timer_UI,
                        Robot_Work_ABCD_Cycle_Mean = Mes_Robot_Info_Model_Data.Robot_Work_ABCD_Cycle_Mean,
                        Robot_Work_ABCD_Number = Mes_Robot_Info_Model_Data.Robot_Work_ABCD_Number,
                        Work_Number_Pallets = Mes_Robot_Info_Model_Data.Work_Number_Pallets,
                        Robot_Time_Outside = Mes_Robot_Info_Model_Data.Robot_Time_Outside.Timer_UI,
                        Robot_Robot_Time_Outside_List_Mean = Mes_Robot_Info_Model_Data.Robot_Robot_Time_Outside_List_Mean,

                        Robot_Work_ABCD_Number_Max = _configuration.Mes_Standard_Time.Robot_Work_ABCD_Number_Max,
                        Work_Availability_Factor_Max = _configuration.Mes_Standard_Time.Work_Availability_Factor_Max,
                        Work_Performance_Factor_Max = _configuration.Mes_Standard_Time.Work_Performance_Factor_Max,
                        Robot_Work_Time_Max = _configuration.Mes_Standard_Time.Work_Standard_Hours,
                        Work_Standard_Time = _configuration.Mes_Standard_Time.Work_Standard_Time,

                        Robot_Work_ABCD_Number_List = new ObservableCollection<double?>(Work_Factor_Seried.Robot_Work_ABCD_Number_List),
                        Work_Availability_Factor_List = new ObservableCollection<double?>(Work_Factor_Seried.Work_Availability_Factor_List),
                        Work_Performance_Factor_List = new ObservableCollection<double?>(Work_Factor_Seried.Work_Performance_Factor_List),
                        Robot_Work_Time_List = new ObservableCollection<double?>(Work_Factor_Seried.Robot_Work_Time_List),
                        Robot_Work_ABCD_Cycle_Mean_List = new ObservableCollection<double?>(Work_Factor_Seried.Robot_Work_ABCD_Cycle_Mean_List),
                        Robot_Work_ABCD_Cycle_List = new ObservableCollection<double?>(Mes_Robot_Info_Model_Data.Robot_Work_ABCD_Cycle_List),
                        Robot_Robot_Time_Outside_List = new ObservableCollection<double?>(Mes_Robot_Info_Model_Data.Robot_Robot_Time_Outside_List),
                    }
                };
            }
        }

        /// <summary>采集当前设备运行统计并映射到只读 Modbus TCP 寄存器。</summary>
        internal RobotInfoModbusRegisterData CreateLiveModbusRegisterData()
        {
            double downtimeMinutes = Mes_Robot_Info_Model_Data.Robot_Error_Time.Timer_Minute
                + Mes_Robot_Info_Model_Data.Robot_Debug_Time.Timer_Minute;
            double currentDowntimeMinutes = Mes_Robot_Info_Model_Data.Socket_Robot_Connect_State == Socket_Robot_Connect_State_Enum.Disconnected
                ? Mes_Robot_Info_Model_Data.Robot_Offline_Time.Timer_Minute
                : Mes_Robot_Info_Model_Data.Robot_Info_Data.Mes_Robot_Mode switch
                {
                    KUKA_Mode_OP_Enum.Error => Mes_Robot_Info_Model_Data.Robot_Error_Time.Timer_Minute,
                    KUKA_Mode_OP_Enum.T1 => Mes_Robot_Info_Model_Data.Robot_Debug_Time.Timer_Minute,
                    _ => 0,
                };
            ushort statusCode = Mes_Robot_Info_Model_Data.Socket_Robot_Connect_State == Socket_Robot_Connect_State_Enum.Disconnected
                ? (ushort)2
                : Mes_Robot_Info_Model_Data.Robot_Info_Data.Mes_Robot_Mode switch
                {
                    KUKA_Mode_OP_Enum.Error => (ushort)1,
                    KUKA_Mode_OP_Enum.Run => (ushort)0,
                    _ => (ushort)2,
                };
            uint dailyProduction = (uint)Math.Max(0, Mes_Robot_Info_Model_Data.Robot_Work_ABCD_Number);
            uint dailyRunMinutes = (uint)Math.Clamp(Math.Round(Mes_Robot_Info_Model_Data.Robot_Run_Time.Timer_Minute), 0d, uint.MaxValue);

            return new RobotInfoModbusRegisterData
            {
                DailyRunMinutes = dailyRunMinutes,
                TotalRunSeconds = (uint)Math.Clamp(Math.Round(Mes_Robot_Info_Model_Data.Robot_Run_All_Time.Timer_Sec), 0d, uint.MaxValue),
                DowntimeMinutes = (uint)Math.Clamp(Math.Round(downtimeMinutes), 0d, uint.MaxValue),
                CurrentDowntimeMinutes = (uint)Math.Clamp(Math.Round(currentDowntimeMinutes), 0d, uint.MaxValue),
                StatusCode = statusCode,
                DailyProduction = dailyProduction,
                TotalProduction = dailyProduction,
                PowerOnMinutes = dailyRunMinutes,
            };
        }

        /// <summary>按配置周期计算 OEE 并原子写盘两个本地 XML 快照。</summary>
        private void OnPeriodicSaveTick(object? sender, EventArgs e)
        {
            try
            {
                DateTime now = DateTime.Now;
                byte[] robotXmlBytes;
                byte[] seriesXmlBytes;

                // 采集线程会写图表集合；计算与内存序列化在同一锁内完成，磁盘 WriteThrough 写入放到锁外，避免阻塞最高优先级通信线程。
                lock (Work_Factor_Seried.Sync)
                {
                    EnsureStatisticsDate(now);
                    Mes_Robot_Info_Model_Data.File_Update_Time = now;

                    // 时间稼动率采用毫秒比值，以保留短时间运行阶段的精度。
                    Work_Factor_Seried.Work_Availability_Factor.Value = Work_Factor_Seried.Get_Work_Availability_Factor(
                        Mes_Robot_Info_Model_Data.Robot_Work_Time.Timer_Millisecond,
                        Mes_Robot_Info_Model_Data.Robot_Run_Time.Timer_Millisecond);

                    // 性能稼动率采用标准秒/件、完成件数和实际作业秒数。
                    Work_Factor_Seried.Work_Performance_Factor.Value = Work_Factor_Seried.Get_Work_Performance_Factor(
                        _configuration.Mes_Standard_Time.Work_Standard_Time,
                        Mes_Robot_Info_Model_Data.Robot_Work_ABCD_Number,
                        Mes_Robot_Info_Model_Data.Robot_Work_Time.Timer_Sec);

                    // 当天日期映射为零基索引；AddDataAt 会按需补齐尚不存在的日期槽位。
                    Work_Factor_Seried.Robot_Work_ABCD_Number_List.AddDataAt(now.Day - 1, Mes_Robot_Info_Model_Data.Robot_Work_ABCD_Number);
                    Work_Factor_Seried.Work_Availability_Factor_List.AddDataAt(now.Day - 1, Work_Factor_Seried.Work_Availability_Factor.Value);
                    Work_Factor_Seried.Work_Performance_Factor_List.AddDataAt(now.Day - 1, Work_Factor_Seried.Work_Performance_Factor.Value);
                    Work_Factor_Seried.Robot_Work_Time_List.AddDataAt(now.Day - 1, Mes_Robot_Info_Model_Data.Robot_Work_Time.Timer_Hours);
                    Work_Factor_Seried.Robot_Work_ABCD_Cycle_Mean_List.AddDataAt(now.Day - 1, Mes_Robot_Info_Model_Data.Robot_Work_ABCD_Cycle_Mean);

                    // 节拍外序列可能由状态模型替换，保存前再次确保图表持有当前集合。
                    Work_Factor_Seried.Mes_Data_View_List_Series[5].Values = Mes_Robot_Info_Model_Data.Robot_Robot_Time_Outside_List;

                    // 分开保存实时/计时状态与月度趋势，避免任一模型职责混杂。
                    robotXmlBytes = File_Xml_Model.Serialize_Xml(Mes_Robot_Info_Model_Data);
                    seriesXmlBytes = File_Xml_Model.Serialize_Xml(Work_Factor_Seried);
                }

                File_Xml_Model.Write_Xml_Bytes<Mes_Robot_Info_Model>(robotXmlBytes);
                File_Xml_Model.Write_Xml_Bytes<Work_Factor_Seried_Model>(seriesXmlBytes);

                _monitor.AddLog("信息文件定时已到：" + _configuration.Mes_Run_Parameters.File_Save_Cycle_Time + "s，进行文件保存！");
            }
            catch (Exception exception)
            {
                // 保存失败不能让定时器异常终止整个进程；记录后等待下一周期重试。
                _monitor.AddLog("信息文件定时保存失败！原因：" + exception.Message);
            }
        }

        /// <summary>清空当前客户端栈板计数；看板视图中不修改远端现场计数。</summary>
        private void ClearPallets()
        {
            try
            {
                // Server 展示的是远端快照，不能在本机直接重置 Client 的现场计数。
                if (_configuration.Window_Startup_Type != Window_Startup_Type_Enum.Client) return;

                Mes_Robot_Info_Model_Data.Work_Number_Pallets = 0;
                _monitor.AddLog("栈板数量已清零！");
            }
            catch (Exception exception)
            {
                _monitor.AddLog("清零栈板数量失败！原因：" + exception.Message);
            }
        }

        /// <summary>有效报文在来源锁内更新，缺省轴组时保留上一份有效角度。</summary>
        private void ApplyRobotData(Robot_Mes_Info_Data_Receive _Data)
        {
            // 先用旧时间戳计算报文间隔，再记录本次到达时间。
            DateTime now = DateTime.Now;
            EnsureStatisticsDate(now);
            TimeSpan nextCycleTime = Mes_Robot_Info_Model_Data.Socket_Last_Update_Time == default
                ? TimeSpan.Zero
                : now - Mes_Robot_Info_Model_Data.Socket_Last_Update_Time;
            if (nextCycleTime == TimeSpan.Zero
                || Math.Abs((nextCycleTime - Mes_Robot_Info_Model_Data.Socket_Cycle_Time).TotalMilliseconds) >= 1.0)
            {
                Mes_Robot_Info_Model_Data.Socket_Cycle_Time = nextCycleTime;
            }

            Mes_Robot_Info_Model_Data.Socket_Last_Update_Time = now;

            // 先置在线，使 Robot_Info_Data setter 接受该报文并推进生产状态机。
            Mes_Robot_Info_Model_Data.Socket_Robot_Connect_State = Socket_Robot_Connect_State_Enum.Connected;

            // J1～J6 每帧都在变，界面快照只在信号/显示字段变化时替换，否则运动时每帧替换
            // Robot_Info_Data 会触发整批绑定刷新；但节拍状态机必须逐包推进，否则"生产节拍"
            // 秒数要等到下一个信号沿才刷新，看起来冻结一个周期。
            Robot_Mes_Info_Data_Receive _Current = Mes_Robot_Info_Model_Data.Robot_Info_Data;
            bool _Info_Changed = _Current.Mes_Robot_Mode != _Data.Mes_Robot_Mode
                || _Current.Mes_Work_A_State != _Data.Mes_Work_A_State
                || _Current.Mes_Work_B_State != _Data.Mes_Work_B_State
                || _Current.Mes_Work_C_State != _Data.Mes_Work_C_State
                || _Current.Mes_Work_D_State != _Data.Mes_Work_D_State
                || _Current.Mes_Weld_State != _Data.Mes_Weld_State
                || _Current.Robot_Process_Int != _Data.Robot_Process_Int
                || _Current.Robot_Type != _Data.Robot_Type
                || _Current.Vision_Model != _Data.Vision_Model
                || !string.Equals(_Current.Mes_Programs_Name, _Data.Mes_Programs_Name, StringComparison.Ordinal);

            // 唯一调用方 ReceiveRobotFrame 已持有 Sync，这里不再重复加锁。
            if (_Info_Changed)
            {
                // 使用复制构造创建独立快照，避免 Socket 解析层复用对象时改写界面模型。
                Mes_Robot_Info_Model_Data.Robot_Info_Data = new Robot_Mes_Info_Data_Receive(_Data)
                {
                    Robot_Axis = _Data.Robot_Axis is not null
                        ? new Robot_Axis_Model(_Data.Robot_Axis)
                        : _latestRobotAxes is null ? null : new Robot_Axis_Model(_latestRobotAxes)
                };
            }
            else
            {
                // 只有 J1～J6 变化的运动报文：不替换界面快照，但仍推进节拍/时间状态机。
                Mes_Robot_Info_Model_Data.Advance_Robot_Info_Data(_Data);
            }

            // 仅在通信设置“焊接开关”开启时按机器人上报的焊接信号驱动三维焊接光与 3D 焊接痕迹；关闭时忽略焊接信号显示。
            _simulation.SetWeldActive(_configuration.Mes_Run_Parameters.Mes_Weld_Display_Enabled && _Data.Mes_Weld_State);

            // 没有轴组的状态报文照常推进计件，三维保持最近一次有效姿态；复用缓冲区以消除每帧临时数组分配。
            if (_Data.Robot_Axis is not null)
            {
                _latestRobotAxes = new Robot_Axis_Model(_Data.Robot_Axis);
                if (_simulation.Model is not null)
                {
                    _robotAxesBuffer[0] = _Data.Robot_Axis.J1;
                    _robotAxesBuffer[1] = _Data.Robot_Axis.J2;
                    _robotAxesBuffer[2] = _Data.Robot_Axis.J3;
                    _robotAxesBuffer[3] = _Data.Robot_Axis.J4;
                    _robotAxesBuffer[4] = _Data.Robot_Axis.J5;
                    _robotAxesBuffer[5] = _Data.Robot_Axis.J6;
                    _simulation.SetJoints(_robotAxesBuffer);
                }
            }

            // 节拍更新计时器后，再依据当前活动路径计算实时负荷仪表值。
            double nextLoadFactor = Work_Factor_Seried.Get_Work_Cycle_Load_Factor(
                _Data.Robot_Process_Int,
                ref Mes_Robot_Info_Model_Data.Robot_Work_A_Cycle,
                ref Mes_Robot_Info_Model_Data.Robot_Work_B_Cycle,
                ref Mes_Robot_Info_Model_Data.Robot_Work_C_Cycle,
                ref Mes_Robot_Info_Model_Data.Robot_Work_D_Cycle,
                _configuration.Mes_Standard_Time.Work_Standard_Time);
            if (Work_Factor_Seried.Work_Cycle_Load_Factor.Value != nextLoadFactor)
            {
                Work_Factor_Seried.Work_Cycle_Load_Factor.Value = nextLoadFactor;
            }
        }

        /// <summary>中断并清除进行中的机器人节拍计时与当前周期负荷。</summary>
        private void CancelRobotCycle()
        {
            Mes_Robot_Info_Model_Data.CancelActiveCycles();
            Work_Factor_Seried.Work_Cycle_Load_Factor.Value = 0;
        }

        /// <summary>在机器人断开时清除在途节拍、最后更新时间与焊接激光显示，再复位连接态。</summary>
        private void SetRobotDisconnected()
        {
            CancelRobotCycle();
            Mes_Robot_Info_Model_Data.Socket_Last_Update_Time = default;
            _simulation.SetWeldActive(false);
            // 所有字段复位后再置离线，避免监听连接态的 UI 或测试读到尚未关闭的焊接光。
            Mes_Robot_Info_Model_Data.Socket_Robot_Connect_State = Socket_Robot_Connect_State_Enum.Disconnected;
        }

        /// <summary>通信设置中的“焊接开关”变更时即时同步三维焊接显示状态。</summary>
        private void HandleRunParametersChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (string.IsNullOrEmpty(e.PropertyName)
                || e.PropertyName == nameof(Mes_Run_Parameters_Model.Mes_Weld_Display_Enabled))
            {
                SyncWeldDisplayState();
            }
        }
    }
}
