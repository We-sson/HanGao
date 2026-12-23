using System.Diagnostics;
using Generic_Extension;
using static Roboto_Socket_Library.Model.Roboto_Socket_Model;

namespace Robot_Info_Mes.Model;

/// <summary>单台机器人在 MES 中的运行状态、节拍、产量与累计计时聚合模型。</summary>
[Serializable]
public partial class Mes_Robot_Info_Model : ObservableObject
{
    /// <summary>设备示意图内嵌包资源根路径。</summary>
    private const string ResourceBaseUri = "pack://application:,,,/Robot_Info_Mes;component/Resources/";

    /// <summary>R 边双向成对节拍通道的阶段状态。</summary>
    private enum PairedCycleStage
    {
        /// <summary>双工位均空闲且等待新一轮开始。</summary>
        Idle,
        /// <summary>首工位正在执行首段节拍。</summary>
        FirstRunning,
        /// <summary>首工位已完成并等待次工位启动。</summary>
        FirstDone,
        /// <summary>首工位完成后次工位正在执行末段节拍。</summary>
        SecondRunningAfterFirst,
        /// <summary>次工位正在执行首段节拍。</summary>
        SecondRunning,
        /// <summary>次工位已完成并等待首工位启动。</summary>
        SecondDone,
        /// <summary>次工位完成后首工位正在执行末段节拍。</summary>
        FirstRunningAfterSecond,
        /// <summary>异常中断后等待双工位信号归零恢复。</summary>
        WaitForIdle
    }

    /// <summary>单信号沿触发通道的运行状态、异常锁存与上一帧电平。</summary>
    private struct SingleCycleState
    {
        /// <summary>是否处于在途计时周期。</summary>
        public bool Active;
        /// <summary>是否因中断退出自动模式而锁定，需等待信号回零解锁。</summary>
        public bool Aborted;
        /// <summary>上一帧收到的工位信号电平。</summary>
        public bool LastSignal;
    }

    private PairedCycleStage _abPairedStage, _cdPairedStage;
    private SingleCycleState _workAState, _workBState, _workCState, _workDState;
    private bool _abDisplaySecond, _cdDisplaySecond;
    private string _imageSource = string.Empty;

    /// <summary>创建默认离线的设备模型并启动离线时长计时。</summary>
    public Mes_Robot_Info_Model() => Robot_Offline_Time.Start();

    /// <summary>最近一次机器人上报快照；写入时推进模式计时、工位节拍与节拍外时间。</summary>
    public Robot_Mes_Info_Data_Receive Robot_Info_Data
    {
        get;
        set
        {
            Advance_Robot_Info_Data(value);
            if (SetProperty(ref field, value)) OnPropertyChanged(nameof(Image_Source));
        }
    } = new();

    /// <summary>当前机器人链路状态；切换时同步控制离线计时并在断线时作废在途节拍。</summary>
    [XmlIgnore] public Socket_Robot_Connect_State_Enum Socket_Robot_Connect_State
    {
        get;
        set
        {
            if (!SetProperty(ref field, value)) return;
            if (value == Socket_Robot_Connect_State_Enum.Connected) Robot_Offline_Time.Stop();
            else if (value == Socket_Robot_Connect_State_Enum.Disconnected)
            {
                CancelActiveCycles();
                Robot_Offline_Time.Reset();
            }
        }
    } = Socket_Robot_Connect_State_Enum.Disconnected;

    /// <summary>最近一次收到有效数据的本机时间。</summary>
    [ObservableProperty, XmlIgnore] public partial DateTime Socket_Last_Update_Time { get; set; }

    /// <summary>相邻两次有效报文的到达间隔。</summary>
    [ObservableProperty, XmlIgnore] public partial TimeSpan Socket_Cycle_Time { get; set; }

    /// <summary>本地状态快照最后一次写入 XML 的时间，也是跨日清理的判断基准。</summary>
    [ObservableProperty] public partial DateTime File_Update_Time { get; set; }

    /// <summary>根据生产工艺返回设备示意图资源 URI。</summary>
    [XmlIgnore] public string Image_Source
    {
        get => _imageSource = Robot_Info_Data.Robot_Process_Int switch
        {
            Robot_Process_Int_Enum.R_Side_7 => ResourceBaseUri + "7线R边.png",
            Robot_Process_Int_Enum.R_Side_8 => ResourceBaseUri + "8线R边.png",
            Robot_Process_Int_Enum.R_Side_9 => ResourceBaseUri + "9线R边.png",
            Robot_Process_Int_Enum.Panel_Surround_7 => ResourceBaseUri + "7线围边.png",
            Robot_Process_Int_Enum.Panel_Surround_8 => ResourceBaseUri + "8线围边.png",
            Robot_Process_Int_Enum.Panel_Surround_9 => ResourceBaseUri + "9线围边.png",
            Robot_Process_Int_Enum.Panel_Welding_1 => ResourceBaseUri + "1楼面板.png",
            Robot_Process_Int_Enum.Panel_Welding_2 => ResourceBaseUri + "2楼面板.jpg",
            Robot_Process_Int_Enum.LaserCutting_1 => ResourceBaseUri + "光华拉伸激光切割_1.jpg",
            Robot_Process_Int_Enum.Spot_Surround_1 => ResourceBaseUri + "光华点焊围边焊接_1.jpg",
            Robot_Process_Int_Enum.Spot_Sink_8 => ResourceBaseUri + "8线激光点焊.jpg",
            Robot_Process_Int_Enum.Spot_Sink_9 => ResourceBaseUri + "9线激光点焊.jpg",
            _ => _imageSource,
        };
        set => SetProperty(ref _imageSource, value);
    }

    /// <summary>A 区运行期当前周期计时器。</summary>
    [XmlIgnore] public Time_Model Robot_Work_A_Cycle = new();

    /// <summary>B 区运行期当前周期计时器。</summary>
    [XmlIgnore] public Time_Model Robot_Work_B_Cycle = new();

    /// <summary>C 区运行期当前周期计时器。</summary>
    [XmlIgnore] public Time_Model Robot_Work_C_Cycle = new();

    /// <summary>D 区运行期当前周期计时器。</summary>
    [XmlIgnore] public Time_Model Robot_Work_D_Cycle = new();

    /// <summary>AB 路合成节拍计时器。</summary>
    [ObservableProperty] public partial Time_Model Robot_Work_AB_Cycle { get; set; } = new();

    /// <summary>CD 路合成节拍计时器。</summary>
    [ObservableProperty] public partial Time_Model Robot_Work_CD_Cycle { get; set; } = new();

    /// <summary>两轮生产周期之间的节拍外空闲间隔计时器。</summary>
    [ObservableProperty] public partial Time_Model Robot_Time_Outside { get; set; } = new();

    /// <summary>按产品序号保存的单件历史节拍秒数集合。</summary>
    [ObservableProperty] public partial ObservableCollection<double?> Robot_Work_ABCD_Cycle_List { get; set; } = [];

    /// <summary>按产品序号保存的节拍外间隔秒数集合。</summary>
    [ObservableProperty] public partial ObservableCollection<double?> Robot_Robot_Time_Outside_List { get; set; } = [];

    /// <summary>当日历史节拍均值。</summary>
    [ObservableProperty] public partial double Robot_Work_ABCD_Cycle_Mean { get; set; }

    /// <summary>当日节拍外间隔均值。</summary>
    [ObservableProperty] public partial double Robot_Robot_Time_Outside_List_Mean { get; set; }

    /// <summary>当日累计完成产品数。</summary>
    [ObservableProperty] public partial int Robot_Work_ABCD_Number { get; set; }

    /// <summary>班次内独立可清零的栈板计数。</summary>
    [ObservableProperty] public partial int Work_Number_Pallets { get; set; }

    /// <summary>当前通信中断持续时长。</summary>
    [ObservableProperty] public partial Time_Model Robot_Offline_Time { get; set; } = new();

    /// <summary>当日故障时长。</summary>
    [ObservableProperty] public partial Time_Model Robot_Error_Time { get; set; } = new();

    /// <summary>当日调试时长。</summary>
    [ObservableProperty] public partial Time_Model Robot_Debug_Time { get; set; } = new();

    /// <summary>当日有效作业时长。</summary>
    [ObservableProperty] public partial Time_Model Robot_Work_Time { get; set; } = new();

    /// <summary>当日软件累计运行时长。</summary>
    [ObservableProperty] public partial Time_Model Robot_Run_Time { get; set; } = new();

    /// <summary>历史累计有效作业时长。</summary>
    [ObservableProperty] public partial Time_Model Robot_Work_All_Time { get; set; } = new();

    /// <summary>历史累计运行时长。</summary>
    [ObservableProperty] public partial Time_Model Robot_Run_All_Time { get; set; } = new();

    /// <summary>历史累计调试时长。</summary>
    [ObservableProperty] public partial Time_Model Robot_Debug_All_Time { get; set; } = new();

    /// <summary>历史累计故障时长。</summary>
    [ObservableProperty] public partial Time_Model Robot_Error_All_Time { get; set; } = new();

    /// <summary>判断是否为支持 A↔B / C↔D 双向成对周期的 R 边工艺。</summary>
    public static bool IsPairedCycleProcess(Robot_Process_Int_Enum process)
        => process is Robot_Process_Int_Enum.R_Side_7 or Robot_Process_Int_Enum.R_Side_8 or Robot_Process_Int_Enum.R_Side_9;

    /// <summary>判断是否为 A/B 与 C/D 四路各自独立单信号触发周期的围边工艺。</summary>
    public static bool IsSurroundCycleProcess(Robot_Process_Int_Enum process)
        => process is Robot_Process_Int_Enum.Panel_Surround_7 or Robot_Process_Int_Enum.Panel_Surround_8 or Robot_Process_Int_Enum.Panel_Surround_9
            or Robot_Process_Int_Enum.Spot_Surround_1 or Robot_Process_Int_Enum.Spot_Surround_2;

    /// <summary>判断是否为单个电平沿触发周期的围边、面板、激光及点焊工艺。</summary>
    public static bool IsSingleCycleProcess(Robot_Process_Int_Enum process) => Enum.IsDefined(process) && !IsPairedCycleProcess(process);

    /// <summary>使用最新报文推进模式计时、工位节拍、产量与节拍外时间统计。</summary>
    public void Advance_Robot_Info_Data(Robot_Mes_Info_Data_Receive value)
    {
        if (Socket_Robot_Connect_State != Socket_Robot_Connect_State_Enum.Connected) return;
        if (Robot_Info_Data.Robot_Process_Int != value.Robot_Process_Int) CancelActiveCycles();
        TogglePair(Robot_Debug_Time, Robot_Debug_All_Time, value.Mes_Robot_Mode == KUKA_Mode_OP_Enum.T1);
        TogglePair(Robot_Error_Time, Robot_Error_All_Time, value.Mes_Robot_Mode == KUKA_Mode_OP_Enum.Error);
        int abDone = 0, cdDone = 0;
        if (IsPairedCycleProcess(value.Robot_Process_Int))
        {
            Robot_Work_AB_Cycle.Timer_UI = UpdatePairedCycle(value.Mes_Robot_Mode, value.Mes_Work_A_State, value.Mes_Work_B_State, ref _abPairedStage, Robot_Work_A_Cycle, Robot_Work_B_Cycle, ref abDone);
            Robot_Work_ABCD_Number += abDone;
            Robot_Work_CD_Cycle.Timer_UI = UpdatePairedCycle(value.Mes_Robot_Mode, value.Mes_Work_C_State, value.Mes_Work_D_State, ref _cdPairedStage, Robot_Work_C_Cycle, Robot_Work_D_Cycle, ref cdDone);
            Robot_Work_ABCD_Number += cdDone;
        }
        else if (IsSurroundCycleProcess(value.Robot_Process_Int))
        {
            Robot_Work_AB_Cycle.Timer_UI = UpdateSurroundChannel(value.Mes_Robot_Mode, value.Mes_Work_A_State, value.Mes_Work_B_State, ref _workAState, ref _workBState, Robot_Work_A_Cycle, Robot_Work_B_Cycle, ref _abDisplaySecond, ref abDone);
            Robot_Work_CD_Cycle.Timer_UI = UpdateSurroundChannel(value.Mes_Robot_Mode, value.Mes_Work_C_State, value.Mes_Work_D_State, ref _workCState, ref _workDState, Robot_Work_C_Cycle, Robot_Work_D_Cycle, ref _cdDisplaySecond, ref cdDone);
        }
        else if (IsSingleCycleProcess(value.Robot_Process_Int))
        {
            Robot_Work_AB_Cycle.Timer_UI = Robot_Surrounding_Process_Work_State_Update(value.Mes_Robot_Mode, value.Mes_Work_A_State, ref _workAState.Active, Robot_Work_A_Cycle, ref abDone, ref _workAState.Aborted, ref _workAState.LastSignal);
            Robot_Work_ABCD_Number += abDone;
            Robot_Work_CD_Cycle.Timer_UI = Robot_Surrounding_Process_Work_State_Update(value.Mes_Robot_Mode, value.Mes_Work_C_State, ref _workCState.Active, Robot_Work_C_Cycle, ref cdDone, ref _workCState.Aborted, ref _workCState.LastSignal);
            Robot_Work_ABCD_Number += cdDone;
        }
        Work_Number_Pallets += abDone + cdDone;
        UpdateTimeOutside();
        TogglePair(Robot_Work_Time, Robot_Work_All_Time, value.Mes_Robot_Mode == KUKA_Mode_OP_Enum.Run && (value.Mes_Work_A_State || value.Mes_Work_B_State || value.Mes_Work_C_State || value.Mes_Work_D_State));
    }

    /// <summary>推进围边、面板等单信号沿触发节拍状态机。</summary>
    public TimeSpan Robot_Surrounding_Process_Work_State_Update(KUKA_Mode_OP_Enum mode, bool workState, ref bool cycleActive, Time_Model cycleTimer, ref int completed, ref bool aborted, ref bool lastMes)
    {
        if (cycleActive && mode != KUKA_Mode_OP_Enum.Run)
        {
            cycleTimer.Stop();
            cycleActive = false;
            aborted = true;
        }
        else if (cycleActive && !workState && lastMes)
        {
            cycleTimer.StopCycle();
            RecordCycleSample(cycleTimer.Timer_Sec, ref completed);
            cycleActive = false;
        }
        else if (!cycleActive)
        {
            if (aborted && !workState) aborted = false;
            if (!aborted && mode == KUKA_Mode_OP_Enum.Run && workState && !lastMes)
            {
                cycleTimer.Reset();
                cycleActive = true;
            }
        }
        lastMes = workState;
        return cycleTimer.LiveElapsed;
    }

    /// <summary>推进围边工艺同区两路独立单信号（A/B 或 C/D）状态机并返回当前区节拍显示。</summary>
    private TimeSpan UpdateSurroundChannel(KUKA_Mode_OP_Enum mode, bool firstSignal, bool secondSignal, ref SingleCycleState firstState, ref SingleCycleState secondState, Time_Model firstTimer, Time_Model secondTimer, ref bool displaySecond, ref int completed)
    {
        bool firstWasActive = firstState.Active, secondWasActive = secondState.Active;
        int firstDone = 0, secondDone = 0;
        TimeSpan firstElapsed = Robot_Surrounding_Process_Work_State_Update(mode, firstSignal, ref firstState.Active, firstTimer, ref firstDone, ref firstState.Aborted, ref firstState.LastSignal);
        Robot_Work_ABCD_Number += firstDone;
        TimeSpan secondElapsed = Robot_Surrounding_Process_Work_State_Update(mode, secondSignal, ref secondState.Active, secondTimer, ref secondDone, ref secondState.Aborted, ref secondState.LastSignal);
        Robot_Work_ABCD_Number += secondDone;
        completed += firstDone + secondDone;
        if (firstState.Active && !secondState.Active) displaySecond = false;
        else if (secondState.Active && !firstState.Active) displaySecond = true;
        else if (firstState.Active && secondState.Active)
        {
            if (!secondWasActive) displaySecond = true;
            else if (!firstWasActive) displaySecond = false;
        }
        else if (secondDone > 0) displaySecond = true;
        else if (firstDone > 0) displaySecond = false;
        return displaySecond ? secondElapsed : firstElapsed;
    }

    /// <summary>作废在途产品并冻结生产状态计时器。</summary>
    internal void CancelActiveCycles()
    {
        CancelChannel(ref _abPairedStage, ref _workAState, ref _workBState, ref _abDisplaySecond, Robot_Work_A_Cycle, Robot_Work_B_Cycle, Robot_Work_AB_Cycle);
        CancelChannel(ref _cdPairedStage, ref _workCState, ref _workDState, ref _cdDisplaySecond, Robot_Work_C_Cycle, Robot_Work_D_Cycle, Robot_Work_CD_Cycle);
        foreach (Time_Model t in new[] { Robot_Work_Time, Robot_Work_All_Time, Robot_Error_Time, Robot_Error_All_Time, Robot_Debug_Time, Robot_Debug_All_Time, Robot_Time_Outside }) t.StopCycle();
    }

    /// <summary>按当前系统时间检查并执行日切统计清零。</summary>
    public void Check_Day_Int_Time() => Check_Day_Int_Time(DateTime.Now);

    /// <summary>按指定时间对比文件更新日并在跨日时清零当日计时、产量与节拍列表。</summary>
    public void Check_Day_Int_Time(DateTime now)
    {
        if (File_Update_Time.Date == now.Date) return;
        foreach (Time_Model t in new[] { Robot_Error_Time, Robot_Debug_Time, Robot_Work_Time, Robot_Run_Time, Robot_Time_Outside }) t.ResetDaily();
        Robot_Work_ABCD_Number = Work_Number_Pallets = 0;
        Robot_Work_ABCD_Cycle_Mean = Robot_Robot_Time_Outside_List_Mean = 0;
        Robot_Work_ABCD_Cycle_List.Clear();
        Robot_Robot_Time_Outside_List.Clear();
    }

    /// <summary>成对启动或冻结当日与历史累计计时器。</summary>
    private static void TogglePair(Time_Model daily, Time_Model allTime, bool active)
    {
        if (active)
        {
            daily.Start();
            allTime.Start();
        }
        else
        {
            daily.StopCycle();
            allTime.StopCycle();
        }
    }

    /// <summary>统计两轮生产周期之间的节拍外空闲间隔。</summary>
    private void UpdateTimeOutside()
    {
        if (Robot_Work_ABCD_Number == 0) return;
        bool inProgress = Robot_Work_A_Cycle.Timer.IsRunning || Robot_Work_B_Cycle.Timer.IsRunning || Robot_Work_C_Cycle.Timer.IsRunning || Robot_Work_D_Cycle.Timer.IsRunning
            || _abPairedStage is PairedCycleStage.FirstDone or PairedCycleStage.SecondDone
            || _cdPairedStage is PairedCycleStage.FirstDone or PairedCycleStage.SecondDone;
        if (!Robot_Time_Outside.Timer.IsRunning && !inProgress)
        {
            Robot_Time_Outside.Reset();
            return;
        }
        if (!Robot_Time_Outside.Timer.IsRunning || !inProgress) return;
        Robot_Time_Outside.StopCycle();
        Robot_Time_Outside.Time_Offset = TimeSpan.Zero;
        Robot_Robot_Time_Outside_List.AddDataAt(Robot_Work_ABCD_Number, Math.Round(Robot_Time_Outside.Timer_Sec, 2));
        Robot_Robot_Time_Outside_List_Mean = Math.Round(Robot_Robot_Time_Outside_List.AverageOutNull() ?? 0, 2);
    }

    /// <summary>推进 R 边 A↔B 或 C↔D 双向成对周期状态机。</summary>
    private TimeSpan UpdatePairedCycle(KUKA_Mode_OP_Enum mode, bool firstActive, bool secondActive, ref PairedCycleStage stage, Time_Model first, Time_Model second, ref int completed)
    {
        bool idle = !firstActive && !secondActive, run = mode == KUKA_Mode_OP_Enum.Run;
        bool inFirst = run && firstActive && !secondActive, inSecond = run && !firstActive && secondActive;
        stage = stage switch
        {
            PairedCycleStage.Idle when idle => PairedCycleStage.Idle,
            PairedCycleStage.FirstRunning when inFirst => PairedCycleStage.FirstRunning,
            PairedCycleStage.SecondRunningAfterFirst when inSecond => PairedCycleStage.SecondRunningAfterFirst,
            PairedCycleStage.SecondRunning when inSecond => PairedCycleStage.SecondRunning,
            PairedCycleStage.FirstRunningAfterSecond when inFirst => PairedCycleStage.FirstRunningAfterSecond,
            PairedCycleStage.FirstDone when idle && mode != KUKA_Mode_OP_Enum.Error => PairedCycleStage.FirstDone,
            PairedCycleStage.SecondDone when idle && mode != KUKA_Mode_OP_Enum.Error => PairedCycleStage.SecondDone,
            PairedCycleStage.Idle or PairedCycleStage.FirstDone when inFirst => BeginFirstLeg(second, first, PairedCycleStage.FirstRunning),
            PairedCycleStage.Idle or PairedCycleStage.SecondDone when inSecond => BeginFirstLeg(first, second, PairedCycleStage.SecondRunning),
            PairedCycleStage.FirstRunning when idle && run => StopToStage(first, PairedCycleStage.FirstDone),
            PairedCycleStage.SecondRunning when idle && run => StopToStage(second, PairedCycleStage.SecondDone),
            PairedCycleStage.FirstRunning or PairedCycleStage.FirstDone when inSecond => HandoffLeg(first, second, PairedCycleStage.SecondRunningAfterFirst),
            PairedCycleStage.SecondRunning or PairedCycleStage.SecondDone when inFirst => HandoffLeg(second, first, PairedCycleStage.FirstRunningAfterSecond),
            PairedCycleStage.SecondRunningAfterFirst when idle && run => CompletePairedLeg(second, first, ref completed),
            PairedCycleStage.FirstRunningAfterSecond when idle && run => CompletePairedLeg(first, second, ref completed),
            _ => ResetUnexpectedStage(stage, first, second, idle),
        };
        return first.LiveElapsed + second.LiveElapsed;
    }

    /// <summary>清零对侧显示并开启首段节拍计时。</summary>
    private static PairedCycleStage BeginFirstLeg(Time_Model other, Time_Model start, PairedCycleStage next)
    {
        other.Timer_UI = TimeSpan.Zero;
        start.Reset();
        return next;
    }

    /// <summary>冻结单段计时并切换到指定完成等待阶段。</summary>
    private static PairedCycleStage StopToStage(Time_Model timer, PairedCycleStage next)
    {
        timer.StopCycle();
        return next;
    }

    /// <summary>冻结前段计时并切换启动后段工位计时。</summary>
    private static PairedCycleStage HandoffLeg(Time_Model prev, Time_Model nextTimer, PairedCycleStage next)
    {
        prev.StopCycle();
        nextTimer.Reset();
        return next;
    }

    /// <summary>结束成对第二工位计时并记录两段之和为单件节拍。</summary>
    private PairedCycleStage CompletePairedLeg(Time_Model active, Time_Model other, ref int completed)
    {
        active.StopCycle();
        RecordCycleSample((other.Timer_UI + active.Timer_UI).TotalSeconds, ref completed);
        return PairedCycleStage.Idle;
    }

    /// <summary>在异常切态或中途停机时复位未完工节拍计时器。</summary>
    private static PairedCycleStage ResetUnexpectedStage(PairedCycleStage current, Time_Model first, Time_Model second, bool idle)
    {
        if (current is not (PairedCycleStage.Idle or PairedCycleStage.WaitForIdle)) ClearCycleTimers(first, second);
        return idle ? PairedCycleStage.Idle : PairedCycleStage.WaitForIdle;
    }

    /// <summary>记录已完工单件节拍秒数并刷新平均值与件数。</summary>
    private void RecordCycleSample(double seconds, ref int completed)
    {
        Robot_Work_ABCD_Cycle_List.AddDataAt(Robot_Work_ABCD_Number + 1, seconds);
        Robot_Work_ABCD_Cycle_Mean = Math.Round(Robot_Work_ABCD_Cycle_List.AverageOutNull() ?? 0, 2);
        completed++;
    }

    /// <summary>清除被作废产品的两段计时与显示值。</summary>
    private static void ClearCycleTimers(Time_Model first, Time_Model second)
    {
        first.Stop();
        second.Stop();
        first.Timer_UI = second.Timer_UI = TimeSpan.Zero;
    }

    /// <summary>作废单条工艺通道在途周期并清零显示节拍。</summary>
    private static void CancelChannel(ref PairedCycleStage stage, ref SingleCycleState firstState, ref SingleCycleState secondState, ref bool displaySecond, Time_Model first, Time_Model second, Time_Model total)
    {
        bool pairedActive = stage is not (PairedCycleStage.Idle or PairedCycleStage.WaitForIdle);
        if (!pairedActive && !firstState.Active && !secondState.Active) return;
        if (pairedActive) stage = PairedCycleStage.WaitForIdle;
        AbortSingleState(ref firstState);
        AbortSingleState(ref secondState);
        displaySecond = false;
        ClearCycleTimers(first, second);
        total.Timer_UI = TimeSpan.Zero;
    }

    /// <summary>若单信号通道处于在途计时态，则清除运行标志并置中断锁定。</summary>
    private static void AbortSingleState(ref SingleCycleState state)
    {
        if (!state.Active) return;
        state.Active = false;
        state.Aborted = true;
    }
}

/// <summary>Server 端按月持久化的多设备总快照。</summary>
[Serializable]
public partial class Mes_Server_Info_Data : ObservableObject
{
    /// <summary>Server 汇总文件最后一次保存时间。</summary>
    [ObservableProperty] public partial DateTime File_Update_Time { get; set; }

    /// <summary>看板各工艺设备状态与趋势项目列表。</summary>
    [ObservableProperty] public partial ObservableCollection<Mes_Server_Info_List_Model> Mes_Server_Model_List { get; set; } = [];
}

/// <summary>看板中的单个设备项目。</summary>
[Serializable]
public partial class Mes_Server_Info_List_Model : ObservableObject
{
    /// <summary>最近一次上报该设备的远端端点。</summary>
    [ObservableProperty, XmlIgnore] public partial IPEndPoint? Connetc_Mes_IP { get; set; }

    /// <summary>单台机器人实时状态、节拍与计时数据。</summary>
    [ObservableProperty] public partial Mes_Robot_Info_Model Mes_Robot_Info_Model_Data { get; set; } = new();

    /// <summary>对应设备的 OEE 指标与趋势图数据模型。</summary>
    [ObservableProperty] public partial Work_Factor_Seried_Model Work_Factor_Seried { get; set; } = new();
}

/// <summary>基于 Stopwatch 与低频 DispatcherTimer 投影的可暂停持久化计时器。</summary>
[Serializable]
public partial class Time_Model : ObservableObject
{
    private readonly DispatcherTimer _uiTimer = new(DispatcherPriority.Normal, System.Windows.Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher);

    /// <summary>创建停止态计时器并绑定 250ms UI 投影周期。</summary>
    public Time_Model()
    {
        _uiTimer.Interval = TimeSpan.FromMilliseconds(250);
        _uiTimer.Tick += (_, _) =>
        {
            TimeSpan elapsed = Time_Offset + Timer.Elapsed;
            if (Math.Abs((elapsed - Timer_UI).TotalMilliseconds) >= 100) Timer_UI = elapsed;
        };
        Stop();
    }

    /// <summary>最近启动或复位时的墙上时钟（不参与时长计算）。</summary>
    [XmlIgnore] public DateTime LastTime { get; set; }

    /// <summary>精确累计本轮经过时间的单调计时器。</summary>
    [XmlIgnore] public Stopwatch Timer { get; set; } = new();

    /// <summary>含历史恢复偏移的实时精确耗时。</summary>
    internal TimeSpan LiveElapsed => Timer.IsRunning ? Time_Offset + Timer.Elapsed : Timer_UI;

    /// <summary>对外显示与持久化的总时长，赋值时同步投影各常用时间单位。</summary>
    public TimeSpan Timer_UI
    {
        get;
        set
        {
            if (!SetProperty(ref field, value)) return;
            Timer_Sec = value.TotalSeconds;
            Timer_Millisecond = value.TotalMilliseconds;
            Timer_Minute = value.TotalMinutes;
            Timer_Hours = value.TotalHours;
        }
    } = TimeSpan.Zero;

    /// <summary>从持久化恢复的历史偏移时长。</summary>
    [ObservableProperty, XmlIgnore] public partial TimeSpan Time_Offset { get; set; } = TimeSpan.Zero;

    /// <summary>总秒数投影。</summary>
    [ObservableProperty, XmlIgnore] public partial double Timer_Sec { get; set; }

    /// <summary>总毫秒数投影。</summary>
    [ObservableProperty, XmlIgnore] public partial double Timer_Millisecond { get; set; }

    /// <summary>总分钟数投影。</summary>
    [ObservableProperty, XmlIgnore] public partial double Timer_Minute { get; set; }

    /// <summary>总小时数投影。</summary>
    [ObservableProperty, XmlIgnore] public partial double Timer_Hours { get; set; }

    /// <summary>启动计时器与 UI 定时投影。</summary>
    public void Start()
    {
        if (Timer.IsRunning) return;
        Timer.Start();
        SetUiTimer(true);
        LastTime = DateTime.Now;
    }

    /// <summary>暂停计时与 UI 投影，保留当前展示值。</summary>
    public void Stop()
    {
        if (!Timer.IsRunning && !_uiTimer.IsEnabled) return;
        Timer.Stop();
        SetUiTimer(false);
    }

    /// <summary>冻结当前周期精确耗时到显示属性。</summary>
    internal void StopCycle()
    {
        bool wasRunning = Timer.IsRunning;
        Stop();
        if (wasRunning) Timer_UI = Time_Offset + Timer.Elapsed;
    }

    /// <summary>清零本轮耗时与显示并立即重新启动计时。</summary>
    public void Reset()
    {
        Timer.Restart();
        SetUiTimer(true);
        Timer_UI = TimeSpan.Zero;
        LastTime = DateTime.Now;
    }

    /// <summary>清零当日累计耗时并保持原运行状态。</summary>
    public void ResetDaily()
    {
        bool wasRunning = Timer.IsRunning;
        if (wasRunning) Timer.Restart();
        else Timer.Reset();
        SetUiTimer(wasRunning);
        Time_Offset = Timer_UI = TimeSpan.Zero;
        LastTime = DateTime.Now;
    }

    /// <summary>在关联 Dispatcher 上安全启停 UI 定时刷新。</summary>
    private void SetUiTimer(bool enabled)
    {
        Dispatcher d = _uiTimer.Dispatcher;
        if (d.HasShutdownStarted || d.HasShutdownFinished) return;
        if (d.CheckAccess()) _uiTimer.IsEnabled = enabled;
        else d.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
        {
            if (!d.HasShutdownStarted && !d.HasShutdownFinished) _uiTimer.IsEnabled = enabled;
        }));
    }
}
