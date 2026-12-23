using System.Windows.Input;
using Generic_Extension;
using HanGao.RobotInfo.Modbus;
using RobotSimulator.Models;
using static Roboto_Socket_Library.Model.Roboto_Socket_Model;
using Application = System.Windows.Application;

namespace Robot_Info_Mes.ViewModel;

/// <summary>客户端采集状态、生产节拍与 OEE 计算、周期存盘、看板快照构建与现场栈板清零功能对象。</summary>
public sealed partial class ProductionFeature : ObservableObject
{
    private readonly File_Int_Model _configuration;
    private readonly SimulationFeature _simulation;
    private readonly MonitorFeature _monitor;
    private readonly HashSet<Socket> _robotSenders = [];
    private readonly double[] _axesBuf = new double[6];
    private readonly DispatcherTimer _saveTimer = new(DispatcherPriority.Normal, Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher);
    private Socket? _lastRobotSender;
    private Robot_Axis_Model? _latestRobotAxes;
    private DateTime? _clientStatisticsDate;
    private bool _invalidAxesReported;

    /// <summary>创建生产与 OEE 状态管理功能对象。</summary>
    public ProductionFeature(File_Int_Model configuration, SimulationFeature simulation, MonitorFeature monitor)
    {
        _configuration = configuration;
        _simulation = simulation;
        _monitor = monitor;
        ClearPalletsCommand = new RelayCommand(ClearPallets);
        if (_configuration.Mes_Run_Parameters is INotifyPropertyChanged n) n.PropertyChanged += HandleRunParametersChanged;
    }

    /// <summary>当月度趋势模型实例因加载发生替换时通知关联配置项重绑监听。</summary>
    public event Action? SeriesModelChanged;

    /// <summary>本机机器人实时状态、节拍、产量和各类累计时长。</summary>
    [ObservableProperty] public partial Mes_Robot_Info_Model Mes_Robot_Info_Model_Data { get; private set; } = new();

    /// <summary>当前设备的 OEE 数值、月度趋势及图表轮播状态。</summary>
    [ObservableProperty] public partial Work_Factor_Seried_Model Work_Factor_Seried { get; private set; } = new();

    /// <summary>仅清空 Client 当前栈板计数；不修改当日产量及历史趋势。</summary>
    public ICommand ClearPalletsCommand { get; }

    /// <summary>从持久化 XML 恢复本机设备状态与本月趋势数据，损坏时回退默认值。</summary>
    public void LoadPersistedData()
    {
        Mes_Robot_Info_Model_Data = File_Xml_Model.Read_Xml_File_Or_Default<Mes_Robot_Info_Model>(_monitor.LogXmlRecovery);
        Work_Factor_Seried = File_Xml_Model.Read_Xml_File_Or_Default<Work_Factor_Seried_Model>(_monitor.LogXmlRecovery);
        SeriesModelChanged?.Invoke();
    }

    /// <summary>将配置中的 OEE 参考目标、轮播时长和保存周期统一同步到运行态模型与图表参考线。</summary>
    public void ApplyStandardAndCycleSettings()
    {
        Mes_Standard_Time_Model s = _configuration.Mes_Standard_Time;
        Work_Factor_Seried.ApplyStandardTargets(s.Work_Availability_Factor_Max, s.Work_Performance_Factor_Max, s.Robot_Work_ABCD_Number_Max, s.Work_Standard_Time, s.Work_Standard_Hours);
        Work_Factor_Seried.KanBan_List_Cycle_View_Time = _configuration.Mes_Run_Parameters.KanBan_List_Cycle_View_Time;
        _saveTimer.Interval = TimeSpan.FromSeconds(Math.Max(1.0, _configuration.Mes_Run_Parameters.File_Save_Cycle_Time));
    }

    /// <summary>恢复持久化的累计/今日时长偏移量并启动周期统计、自动存盘及趋势轮播。</summary>
    public void StartTimersAndPersistence()
    {
        Work_Factor_Seried.Mes_Date_Int();
        Mes_Robot_Info_Model r = Mes_Robot_Info_Model_Data;
        foreach (Time_Model t in new[] { r.Robot_Debug_All_Time, r.Robot_Error_All_Time, r.Robot_Run_All_Time, r.Robot_Work_All_Time, r.Robot_Error_Time, r.Robot_Debug_Time, r.Robot_Work_Time, r.Robot_Run_Time, r.Robot_Time_Outside }) t.Time_Offset = t.Timer_UI;
        r.Socket_Cycle_Time = TimeSpan.Zero;
        r.Robot_Run_Time.Start();
        r.Robot_Run_All_Time.Start();
        r.Robot_Offline_Time.Reset();
        Work_Factor_Seried.RebindSeriesValues(r.Robot_Robot_Time_Outside_List);
        Work_Factor_Seried.SetTimeOutsideMean(r.Robot_Robot_Time_Outside_List_Mean);
        ApplyStandardAndCycleSettings();
        _saveTimer.Tick += OnPeriodicSaveTick;
        _saveTimer.Start();
        Work_Factor_Seried.Mes_Data_View_Int();
        _monitor.AddLog("已读取本机设备信息文件！" + File_Xml_Model.GetXml_Path<File_Int_Model>(Get_Xml_File_Enum.File_Path));
        _monitor.AddLog("已经初始化软件！" + File_Xml_Model.GetXml_Path<Mes_Robot_Info_Model>(Get_Xml_File_Enum.File_Path));
    }

    /// <summary>停止客户端周期统计与存盘定时器。</summary>
    public void Stop()
    {
        if (_configuration.Mes_Run_Parameters is INotifyPropertyChanged n) n.PropertyChanged -= HandleRunParametersChanged;
        _saveTimer.Stop();
    }

    /// <summary>按“焊接开关”与连接态同步三维焊接有效状态。</summary>
    public void SyncWeldDisplayState()
    {
        lock (Work_Factor_Seried.Sync)
        {
            if (!_configuration.Mes_Run_Parameters.Mes_Weld_Display_Enabled)
            {
                _simulation.SetWeldActive(false);
                return;
            }
            if (Mes_Robot_Info_Model_Data.Socket_Robot_Connect_State == Socket_Robot_Connect_State_Enum.Connected) _simulation.SetWeldActive(Mes_Robot_Info_Model_Data.Robot_Info_Data.Mes_Weld_State);
        }
    }

    /// <summary>在更换仿真机器人型号前清空上一次缓存的关节姿态。</summary>
    public void ClearLatestAxes() => _latestRobotAxes = null;

    /// <summary>停止所有监听后清除在途连接来源并将客户端标记为断开。</summary>
    public void DisconnectAllSenders()
    {
        lock (Work_Factor_Seried.Sync)
        {
            _robotSenders.Clear();
            _lastRobotSender = null;
            SetRobotDisconnected();
        }
    }

    /// <summary>处理 Client 监听器收到的一帧机器人状态并生成机器人侧应答。</summary>
    public Robot_Mes_Info_Data_Send ReceiveRobotFrame(Robot_Mes_Info_Data_Receive receive, Socket? socket)
    {
        lock (Work_Factor_Seried.Sync)
        {
            var reply = new Robot_Mes_Info_Data_Send { Socket_Polling_Time = (int)(_configuration.Mes_Run_Parameters.File_Save_Cycle_Time * 1000) };
            if (SocketListenerUtility.IsClosedSocket(socket)) return reply;
            if (receive.Robot_Axis is { } axes && !axes.HasCompleteFiniteAxes())
            {
                if (ReferenceEquals(_lastRobotSender, socket)) CancelRobotCycle();
                if (!_invalidAxesReported) _monitor.AddLog("机器人角度报文被拒绝：需要完整且有效的 J1～J6，三维保留最近有效姿态。");
                _invalidAxesReported = true;
                return reply;
            }
            _invalidAxesReported = false;
            if (socket is not null)
            {
                _robotSenders.Add(socket);
                if (_lastRobotSender is not null && !ReferenceEquals(_lastRobotSender, socket))
                {
                    CancelRobotCycle();
                    Mes_Robot_Info_Model_Data.Socket_Last_Update_Time = default;
                }
                _lastRobotSender = socket;
            }
            ApplyRobotData(receive);
            reply.IsStatus = true;
            return reply;
        }
    }

    /// <summary>直接把已解析的机器人报文应用到 Client 模型。</summary>
    public void SetRobotInfoData(Robot_Mes_Info_Data_Receive data) => ReceiveRobotFrame(data, null);

    /// <summary>机器人侧通信错误回调：当最后一个活动连接断开时标记离线并记录原因。</summary>
    public void HandleRobotError(string log, Socket? socket)
    {
        lock (Work_Factor_Seried.Sync)
        {
            if (socket is not null) _robotSenders.Remove(socket);
            if (socket is null || ReferenceEquals(_lastRobotSender, socket))
            {
                CancelRobotCycle();
                _lastRobotSender = null;
            }
            if (_robotSenders.Count == 0) SetRobotDisconnected();
        }
        _monitor.AddLog(log);
    }

    /// <summary>校验并执行跨日/跨月统计数据滚转。</summary>
    internal void EnsureStatisticsDate(DateTime now)
    {
        DateTime prev = _clientStatisticsDate ?? Mes_Robot_Info_Model_Data.File_Update_Time.Date;
        _clientStatisticsDate = now.Date;
        if (prev == now.Date) return;
        if (prev.Year != now.Year || prev.Month != now.Month)
        {
            Work_Factor_Seried.Mes_Date_Int();
            Work_Factor_Seried.Mes_Data_Clear();
        }
        Mes_Robot_Info_Model_Data.Check_Day_Int_Time(now);
    }

    /// <summary>创建与可变运行模型解耦的看板上报快照。</summary>
    internal Mes_Server_Info_Data_Receive CreateKanbanSnapshot()
    {
        lock (Work_Factor_Seried.Sync)
        {
            EnsureStatisticsDate(DateTime.Now);
            Mes_Robot_Info_Model r = Mes_Robot_Info_Model_Data;
            Work_Factor_Seried_Model w = Work_Factor_Seried;
            Mes_Standard_Time_Model s = _configuration.Mes_Standard_Time;
            return new Mes_Server_Info_Data_Receive
            {
                Vision_Model = Vision_Model_Enum.Mes_Server_Info_Send_Data, Socket_Update_Time = DateTime.Now,
                Robot_Mes_Info_Data = new Robot_Mes_Info_Data_Receive(r.Robot_Info_Data) { Robot_Axis = _latestRobotAxes is null ? null : new Robot_Axis_Model(_latestRobotAxes) },
                Mes_Server_Date = new Mes_Server_Date_Model
                {
                    Robot_Debug_All_Time = r.Robot_Debug_All_Time.Timer_UI, Robot_Error_All_Time = r.Robot_Error_All_Time.Timer_UI,
                    Robot_Run_All_Time = r.Robot_Run_All_Time.Timer_UI, Robot_Work_All_Time = r.Robot_Work_All_Time.Timer_UI,
                    Robot_Debug_Time = r.Robot_Debug_Time.Timer_UI, Robot_Error_Time = r.Robot_Error_Time.Timer_UI,
                    Robot_Run_Time = r.Robot_Run_Time.Timer_UI, Robot_Work_Time = r.Robot_Work_Time.Timer_UI,
                    Work_Cycle_Load_Factor = w.Work_Cycle_Load_Factor.Value ?? 0, Work_Availability_Factor = w.Work_Availability_Factor.Value ?? 0,
                    Work_Performance_Factor = w.Work_Performance_Factor.Value ?? 0, Robot_Work_AB_Cycle = r.Robot_Work_AB_Cycle.Timer_UI,
                    Robot_Work_CD_Cycle = r.Robot_Work_CD_Cycle.Timer_UI, Robot_Work_ABCD_Cycle_Mean = r.Robot_Work_ABCD_Cycle_Mean,
                    Robot_Work_ABCD_Number = r.Robot_Work_ABCD_Number, Work_Number_Pallets = r.Work_Number_Pallets,
                    Robot_Time_Outside = r.Robot_Time_Outside.Timer_UI, Robot_Robot_Time_Outside_List_Mean = r.Robot_Robot_Time_Outside_List_Mean,
                    Robot_Work_ABCD_Number_Max = s.Robot_Work_ABCD_Number_Max, Work_Availability_Factor_Max = s.Work_Availability_Factor_Max,
                    Work_Performance_Factor_Max = s.Work_Performance_Factor_Max, Robot_Work_Time_Max = s.Work_Standard_Hours, Work_Standard_Time = s.Work_Standard_Time,
                    Robot_Work_ABCD_Number_List = [.. w.Robot_Work_ABCD_Number_List], Work_Availability_Factor_List = [.. w.Work_Availability_Factor_List],
                    Work_Performance_Factor_List = [.. w.Work_Performance_Factor_List], Robot_Work_Time_List = [.. w.Robot_Work_Time_List],
                    Robot_Work_ABCD_Cycle_Mean_List = [.. w.Robot_Work_ABCD_Cycle_Mean_List], Robot_Work_ABCD_Cycle_List = [.. r.Robot_Work_ABCD_Cycle_List],
                    Robot_Robot_Time_Outside_List = [.. r.Robot_Robot_Time_Outside_List],
                },
            };
        }
    }

    /// <summary>采集当前设备运行统计并映射到只读 Modbus TCP 寄存器。</summary>
    internal RobotInfoModbusRegisterData CreateLiveModbusRegisterData()
    {
        Mes_Robot_Info_Model r = Mes_Robot_Info_Model_Data;
        bool offline = r.Socket_Robot_Connect_State == Socket_Robot_Connect_State_Enum.Disconnected;
        double currDown = offline ? r.Robot_Offline_Time.Timer_Minute : r.Robot_Info_Data.Mes_Robot_Mode switch { KUKA_Mode_OP_Enum.Error => r.Robot_Error_Time.Timer_Minute, KUKA_Mode_OP_Enum.T1 => r.Robot_Debug_Time.Timer_Minute, _ => 0 };
        ushort status = offline ? (ushort)2 : r.Robot_Info_Data.Mes_Robot_Mode switch { KUKA_Mode_OP_Enum.Error => (ushort)1, KUKA_Mode_OP_Enum.Run => (ushort)0, _ => (ushort)2 };
        uint dailyProd = (uint)Math.Max(0, r.Robot_Work_ABCD_Number), dailyRun = ClampUInt(r.Robot_Run_Time.Timer_Minute);
        return new RobotInfoModbusRegisterData
        {
            DailyRunMinutes = dailyRun, TotalRunSeconds = ClampUInt(r.Robot_Run_All_Time.Timer_Sec),
            DowntimeMinutes = ClampUInt(r.Robot_Error_Time.Timer_Minute + r.Robot_Debug_Time.Timer_Minute),
            CurrentDowntimeMinutes = ClampUInt(currDown), StatusCode = status, DailyProduction = dailyProd, TotalProduction = dailyProd, PowerOnMinutes = dailyRun,
        };
    }

    /// <summary>将非负有限数值四舍五入并截断到无符号整型范围。</summary>
    private static uint ClampUInt(double value) => (uint)Math.Clamp(Math.Round(value), 0d, uint.MaxValue);

    /// <summary>按配置周期计算 OEE 并原子写盘两个本地 XML 快照。</summary>
    private void OnPeriodicSaveTick(object? sender, EventArgs e)
    {
        try
        {
            DateTime now = DateTime.Now;
            byte[] robotBytes, seriesBytes;
            lock (Work_Factor_Seried.Sync)
            {
                EnsureStatisticsDate(now);
                Mes_Robot_Info_Model r = Mes_Robot_Info_Model_Data;
                Work_Factor_Seried_Model w = Work_Factor_Seried;
                r.File_Update_Time = now;
                w.Work_Availability_Factor.Value = w.Get_Work_Availability_Factor(r.Robot_Work_Time.Timer_Millisecond, r.Robot_Run_Time.Timer_Millisecond);
                w.Work_Performance_Factor.Value = w.Get_Work_Performance_Factor(_configuration.Mes_Standard_Time.Work_Standard_Time, r.Robot_Work_ABCD_Number, r.Robot_Work_Time.Timer_Sec);
                w.Robot_Work_ABCD_Number_List.AddDataAt(now.Day - 1, r.Robot_Work_ABCD_Number);
                w.Work_Availability_Factor_List.AddDataAt(now.Day - 1, w.Work_Availability_Factor.Value);
                w.Work_Performance_Factor_List.AddDataAt(now.Day - 1, w.Work_Performance_Factor.Value);
                w.Robot_Work_Time_List.AddDataAt(now.Day - 1, r.Robot_Work_Time.Timer_Hours);
                w.Robot_Work_ABCD_Cycle_Mean_List.AddDataAt(now.Day - 1, r.Robot_Work_ABCD_Cycle_Mean);
                w.Mes_Data_View_List_Series[5].Values = r.Robot_Robot_Time_Outside_List;
                robotBytes = File_Xml_Model.Serialize_Xml(r);
                seriesBytes = File_Xml_Model.Serialize_Xml(w);
            }
            File_Xml_Model.Write_Xml_Bytes<Mes_Robot_Info_Model>(robotBytes);
            File_Xml_Model.Write_Xml_Bytes<Work_Factor_Seried_Model>(seriesBytes);
            _monitor.AddLog($"信息文件定时已到：{_configuration.Mes_Run_Parameters.File_Save_Cycle_Time}s，进行文件保存！");
        }
        catch (Exception ex) { _monitor.AddLog("信息文件定时保存失败！原因：" + ex.Message); }
    }

    /// <summary>清空当前客户端栈板计数。</summary>
    private void ClearPallets()
    {
        try
        {
            if (_configuration.Window_Startup_Type != Window_Startup_Type_Enum.Client) return;
            Mes_Robot_Info_Model_Data.Work_Number_Pallets = 0;
            _monitor.AddLog("栈板数量已清零！");
        }
        catch (Exception ex) { _monitor.AddLog("清零栈板数量失败！原因：" + ex.Message); }
    }

    /// <summary>在来源锁内应用有效机器人报文、推进状态机并推送六轴姿态。</summary>
    private void ApplyRobotData(Robot_Mes_Info_Data_Receive data)
    {
        DateTime now = DateTime.Now;
        EnsureStatisticsDate(now);
        Mes_Robot_Info_Model r = Mes_Robot_Info_Model_Data;
        TimeSpan nextCycle = r.Socket_Last_Update_Time == default ? TimeSpan.Zero : now - r.Socket_Last_Update_Time;
        if (nextCycle == TimeSpan.Zero || Math.Abs((nextCycle - r.Socket_Cycle_Time).TotalMilliseconds) >= 1.0) r.Socket_Cycle_Time = nextCycle;
        r.Socket_Last_Update_Time = now;
        r.Socket_Robot_Connect_State = Socket_Robot_Connect_State_Enum.Connected;
        Robot_Mes_Info_Data_Receive cur = r.Robot_Info_Data;
        bool infoChanged = cur.Mes_Robot_Mode != data.Mes_Robot_Mode || cur.Mes_Work_A_State != data.Mes_Work_A_State || cur.Mes_Work_B_State != data.Mes_Work_B_State
            || cur.Mes_Work_C_State != data.Mes_Work_C_State || cur.Mes_Work_D_State != data.Mes_Work_D_State || cur.Mes_Weld_State != data.Mes_Weld_State
            || cur.Robot_Process_Int != data.Robot_Process_Int || cur.Robot_Type != data.Robot_Type || cur.Vision_Model != data.Vision_Model
            || !string.Equals(cur.Mes_Programs_Name, data.Mes_Programs_Name, StringComparison.Ordinal);
        if (infoChanged) r.Robot_Info_Data = new Robot_Mes_Info_Data_Receive(data) { Robot_Axis = data.Robot_Axis is not null ? new Robot_Axis_Model(data.Robot_Axis) : _latestRobotAxes is null ? null : new Robot_Axis_Model(_latestRobotAxes) };
        else r.Advance_Robot_Info_Data(data);
        _simulation.SetWeldActive(_configuration.Mes_Run_Parameters.Mes_Weld_Display_Enabled && data.Mes_Weld_State);
        if (data.Robot_Axis is { } ax)
        {
            _latestRobotAxes = new Robot_Axis_Model(ax);
            if (_simulation.Model is not null)
            {
                (_axesBuf[0], _axesBuf[1], _axesBuf[2], _axesBuf[3], _axesBuf[4], _axesBuf[5]) = (ax.J1, ax.J2, ax.J3, ax.J4, ax.J5, ax.J6);
                _simulation.SetJoints(_axesBuf);
            }
        }
        double load = Work_Factor_Seried.Get_Work_Cycle_Load_Factor(data.Robot_Process_Int, ref r.Robot_Work_A_Cycle, ref r.Robot_Work_B_Cycle, ref r.Robot_Work_C_Cycle, ref r.Robot_Work_D_Cycle, _configuration.Mes_Standard_Time.Work_Standard_Time);
        if (Work_Factor_Seried.Work_Cycle_Load_Factor.Value != load) Work_Factor_Seried.Work_Cycle_Load_Factor.Value = load;
    }

    /// <summary>中断并清零进行中的节拍计时与周期负荷。</summary>
    private void CancelRobotCycle()
    {
        Mes_Robot_Info_Model_Data.CancelActiveCycles();
        Work_Factor_Seried.Work_Cycle_Load_Factor.Value = 0;
    }

    /// <summary>在机器人断开时清除在途节拍与激光显示再置离线态（由视口检查反射调用）。</summary>
    private void SetRobotDisconnected()
    {
        CancelRobotCycle();
        Mes_Robot_Info_Model_Data.Socket_Last_Update_Time = default;
        _simulation.SetWeldActive(false);
        Mes_Robot_Info_Model_Data.Socket_Robot_Connect_State = Socket_Robot_Connect_State_Enum.Disconnected;
    }

    /// <summary>通信设置中的焊接开关变更时即时同步三维焊接显示状态。</summary>
    private void HandleRunParametersChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == nameof(Mes_Run_Parameters_Model.Mes_Weld_Display_Enabled)) SyncWeldDisplayState();
    }
}
