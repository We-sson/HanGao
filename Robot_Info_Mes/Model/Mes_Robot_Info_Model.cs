using Generic_Extension;
using PropertyChanged;
using Roboto_Socket_Library.Model;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Net;
using System.Windows.Threading;
using System.Xml.Serialization;
using static Roboto_Socket_Library.Model.Roboto_Socket_Model;

namespace Robot_Info_Mes.Model
{
    /// <summary>
    /// 单台机器人在 MES 中的运行状态聚合模型。
    /// </summary>
    /// <remarks>
    /// 它既保存可持久化的产量、节拍和累计时长，也持有只在本次进程有效的计时器与通信状态。
    /// 每次写入 <see cref="Robot_Info_Data"/> 时，会依据机器人模式及工位信号推进节拍状态机。
    /// </remarks>
    [Serializable]
    [AddINotifyPropertyChangedInterface]
    public class Mes_Robot_Info_Model
    {


        /// <summary>
        /// 创建默认离线的设备模型并开始离线计时。
        /// </summary>
        public Mes_Robot_Info_Model()
        {
            // 创建模型时默认尚未收到机器人数据，因此立即累计离线时长。
            Robot_Offline_Time.Start();

        }


        private Robot_Mes_Info_Data_Receive _Robot_Info_Data = new();

        /// <summary>
        /// 最近一次机器人上报快照；setter 同时驱动模式计时、工位节拍、产量和节拍外时间统计。
        /// </summary>
        public Robot_Mes_Info_Data_Receive Robot_Info_Data
        {
            get { return _Robot_Info_Data; }
            set
            {
                Advance_Robot_Info_Data(value);
                // 无论是否连接，都保留最后收到/设置的原始快照供界面显示和后续重连使用。
                _Robot_Info_Data = value;
            }
        }

        /// <summary>
        /// 用最新报文推进模式计时、工位节拍、产量和节拍外时间统计，但不替换界面绑定的快照。
        /// 运动报文每帧只有 J1～J6 变化时由通信线程调用，让节拍秒数继续走动而不必整批刷新绑定。
        /// </summary>
        public void Advance_Robot_Info_Data(Robot_Mes_Info_Data_Receive value)
        {
            // 只有通信已确认连接时才把输入当作有效生产事件，避免离线默认值推进状态机。
            if (Socket_Robot_Connect_State != Socket_Robot_Connect_State_Enum.Connected)
                return;

            if (_Robot_Info_Data.Robot_Process_Int != value.Robot_Process_Int)
            {
                CancelActiveCycles();
            }

            UpdateModeTimers(value.Mes_Robot_Mode);

            int abCompleted = 0;
            int cdCompleted = 0;

            // 不同产线的工艺信号定义不同，需选择对应的节拍状态机。
            if (IsPairedCycleProcess(value.Robot_Process_Int))
            {
                // R 边支持 A↔B（A→B 或 B→A）及 C↔D（C→D 或 D→C）双侧顺序与两面间空闲间隔完成一件产品；先累加 AB 增量保证同包完成时序号不冲突。
                Robot_Work_AB_Cycle.Timer_UI = UpdatePairedCycle(value.Mes_Robot_Mode, value.Mes_Work_A_State, value.Mes_Work_B_State, ref _abPairedStage, Robot_Work_A_Cycle, Robot_Work_B_Cycle, ref abCompleted);
                Robot_Work_ABCD_Number += abCompleted;

                Robot_Work_CD_Cycle.Timer_UI = UpdatePairedCycle(value.Mes_Robot_Mode, value.Mes_Work_C_State, value.Mes_Work_D_State, ref _cdPairedStage, Robot_Work_C_Cycle, Robot_Work_D_Cycle, ref cdCompleted);
                Robot_Work_ABCD_Number += cdCompleted;
            }
            else if (IsSingleCycleProcess(value.Robot_Process_Int))
            {
                // 围边、面板、激光及点焊工艺使用单信号上升/下降沿完成周期；AB 路读取 A，CD 路读取 C。
                Robot_Work_AB_Cycle.Timer_UI = Robot_Surrounding_Process_Work_State_Update(value.Mes_Robot_Mode, value.Mes_Work_A_State, ref Robot_Work_A_Cycle_State, Robot_Work_A_Cycle, ref abCompleted, ref Robot_Work_AB_Cycle_Aborted, ref Robot_Work_AB_Last_State);
                Robot_Work_ABCD_Number += abCompleted;

                Robot_Work_CD_Cycle.Timer_UI = Robot_Surrounding_Process_Work_State_Update(value.Mes_Robot_Mode, value.Mes_Work_C_State, ref Robot_Work_C_Cycle_State, Robot_Work_C_Cycle, ref cdCompleted, ref Robot_Work_CD_Cycle_Aborted, ref Robot_Work_CD_Last_State);
                Robot_Work_ABCD_Number += cdCompleted;
            }

            // 两个状态机返回的是“本次上报新完成”的增量；产品总数已在各分支中先累加，这里只累计栈板数。
            Work_Number_Pallets += abCompleted + cdCompleted;
            UpdateTimeOutside();

            // “作业时间”要求自动模式且至少一个生产区域有效；“运行时间”则由初始化后持续累计。
            if (value.Mes_Robot_Mode == KUKA_Mode_OP_Enum.Run && (value.Mes_Work_A_State || value.Mes_Work_B_State || value.Mes_Work_C_State || value.Mes_Work_D_State))
            {
                Robot_Work_Time.Start();
                Robot_Work_All_Time.Start();
            }
            else
            {
                Robot_Work_Time.StopCycle();
                Robot_Work_All_Time.StopCycle();
            }
        }

        /// <summary>按机器人运行模式切换调试与故障累计计时器。</summary>
        private void UpdateModeTimers(KUKA_Mode_OP_Enum mode)
        {
            // 机器人模式决定调试/故障计时；实际作业计时还需结合工位占用信号。
            switch (mode)
            {
                case KUKA_Mode_OP_Enum.T1:
                    Robot_Error_Time.StopCycle();
                    Robot_Error_All_Time.StopCycle();
                    Robot_Debug_Time.Start();
                    Robot_Debug_All_Time.Start();
                    break;
                case KUKA_Mode_OP_Enum.Error:
                    Robot_Debug_Time.StopCycle();
                    Robot_Debug_All_Time.StopCycle();
                    Robot_Error_Time.Start();
                    Robot_Error_All_Time.Start();
                    break;
                default:
                    // 离开 T1 或 Error 时立即采样，其他模式不沿用此前的调试或故障计时。
                    Robot_Debug_Time.StopCycle();
                    Robot_Debug_All_Time.StopCycle();
                    Robot_Error_Time.StopCycle();
                    Robot_Error_All_Time.StopCycle();
                    break;
            }
        }

        /// <summary>统计两轮生产周期之间的节拍外空闲时长，并在新周期开始时写入序号列表。</summary>
        private void UpdateTimeOutside()
        {
            if (Robot_Work_ABCD_Number == 0)
                return;

            bool anyCycleRunning = Robot_Work_A_Cycle.Timer.IsRunning
                || Robot_Work_B_Cycle.Timer.IsRunning
                || Robot_Work_C_Cycle.Timer.IsRunning
                || Robot_Work_D_Cycle.Timer.IsRunning;
            // 成对工艺两面之间的回位等待属于单件内部间隙，不计入两件产品之间的节拍外空闲时长。
            bool anyCycleInProgress = anyCycleRunning
                || IsPairedHalfDone(_abPairedStage)
                || IsPairedHalfDone(_cdPairedStage);

            // 完工的当前报文立即开始空闲计时，不能等下一份报文才开始累计。
            if (!Robot_Time_Outside.Timer.IsRunning && !anyCycleInProgress)
            {
                Robot_Time_Outside.Reset();
                return;
            }

            // 任一新周期开始时结束空闲区间，并按当前累计产量索引保存该段节拍外时间。
            if (Robot_Time_Outside.Timer.IsRunning && anyCycleInProgress)
            {
                Robot_Time_Outside.StopCycle();
                Robot_Time_Outside.Time_Offset = TimeSpan.Zero;
                Robot_Robot_Time_Outside_List.AddDataAt(Robot_Work_ABCD_Number, Math.Round(Robot_Time_Outside.Timer_Sec, 2));
                Robot_Robot_Time_Outside_List_Mean = Math.Round(Robot_Robot_Time_Outside_List.AverageOutNull() ?? 0, 2);
            }
        }




        private Socket_Robot_Connect_State_Enum _Socket_Robot_Connect_State = Socket_Robot_Connect_State_Enum.Disconnected;

        /// <summary>
        /// 当前机器人链路状态；状态切换同时控制离线计时器。
        /// </summary>
        [XmlIgnore]
        public Socket_Robot_Connect_State_Enum Socket_Robot_Connect_State
        {
            get { return _Socket_Robot_Connect_State; }
            set
            {
                if (_Socket_Robot_Connect_State == value) return;
                switch (value)
                {
                    case Socket_Robot_Connect_State_Enum.Connected:
                        // 收到有效连接后冻结离线累计值，界面仍可显示本次离线持续时间。
                        Robot_Offline_Time.Stop();
                        break;
                    case Socket_Robot_Connect_State_Enum.Disconnected:
                        CancelActiveCycles();
                        // Reset 会清零并启动，开始计量这一轮断线持续时间。
                        Robot_Offline_Time.Reset();


                        break;

                }


                _Socket_Robot_Connect_State = value;
            }
        }


        /// <summary>
        /// 最近一次收到有效数据的本机时间，用于计算通信周期及 Server 端超时判断。
        /// </summary>
        [XmlIgnore]
        public DateTime Socket_Last_Update_Time { set; get; } = new DateTime();



        /// <summary>
        /// 相邻两次有效报文的到达间隔；仅代表本次运行，不从 XML 恢复。
        /// </summary>
        [XmlIgnore]
        public TimeSpan Socket_Cycle_Time { set; get; } = new TimeSpan();



        /// <summary>
        /// 本地状态快照最后一次写入 XML 的时间，也是跨日清理的判断基准。
        /// </summary>
        public DateTime File_Update_Time { set; get; } = new DateTime();

        private const string ResourceBaseUri = "pack://application:,,,/Robot_Info_Mes;component/Resources/";
        private string _Image_Source = string.Empty;

        /// <summary>R 边工艺支持 A↔B 与 C↔D 双向成对信号（两面之间允许空闲间隔）完成一件产品。</summary>
        public static bool IsPairedCycleProcess(Robot_Process_Int_Enum process)
            => process is Robot_Process_Int_Enum.R_Side_7 or Robot_Process_Int_Enum.R_Side_8 or Robot_Process_Int_Enum.R_Side_9;

        /// <summary>其余已支持工艺用单个电平的上升/下降沿完成一件产品。</summary>
        public static bool IsSingleCycleProcess(Robot_Process_Int_Enum process)
            => process is Robot_Process_Int_Enum.Panel_Surround_7 or Robot_Process_Int_Enum.Panel_Surround_8
                or Robot_Process_Int_Enum.Panel_Surround_9 or Robot_Process_Int_Enum.Panel_Welding_1
                or Robot_Process_Int_Enum.Panel_Welding_2 or Robot_Process_Int_Enum.LaserCutting_1
                or Robot_Process_Int_Enum.Spot_Surround_1 or Robot_Process_Int_Enum.Spot_Surround_2
                or Robot_Process_Int_Enum.Spot_Sink_8 or Robot_Process_Int_Enum.Spot_Sink_9;

        /// <summary>
        /// 根据生产工艺返回设备示意图资源路径，供 OEE 设备卡背景绑定。
        /// </summary>
        [XmlIgnore]
        public string Image_Source
        {
            get
            {
                // 工艺枚举是稳定的设备身份，因此可直接映射到随程序发布的资源图片；未知工艺沿用上次图片。
                _Image_Source = Robot_Info_Data.Robot_Process_Int switch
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
                    _ => _Image_Source
                };
                return _Image_Source;
            }
            set { _Image_Source = value; }
        }


        /// <summary>
        /// A 区当前周期计时器；仅为运行期状态，不单独持久化。
        /// </summary>
        [XmlIgnore]

        public Time_Model Robot_Work_A_Cycle = new();
        /// <summary>
        /// B 区当前周期计时器；仅为运行期状态，不单独持久化。
        /// </summary>
        [XmlIgnore]

        public Time_Model Robot_Work_B_Cycle = new();
        /// <summary>
        /// C 区当前周期计时器；仅为运行期状态，不单独持久化。
        /// </summary>
        [XmlIgnore]
        public Time_Model Robot_Work_C_Cycle = new();
        /// <summary>
        /// D 区当前周期计时器；仅为运行期状态，不单独持久化。
        /// </summary>
        [XmlIgnore]
        public Time_Model Robot_Work_D_Cycle = new();
        /// <summary>
        /// AB 路合成节拍；R 边工艺为 A+B，总体工艺则为 A 单周期。
        /// </summary>

        public Time_Model Robot_Work_AB_Cycle { set; get; } = new();
        /// <summary>
        /// CD 路合成节拍；R 边工艺为 C+D，总体工艺则为 C 单周期。
        /// </summary>

        public Time_Model Robot_Work_CD_Cycle { set; get; } = new();



        /// <summary>
        /// 两个有效生产周期之间没有工位作业的间隔时间。
        /// </summary>
        public Time_Model Robot_Time_Outside { set; get; } = new();


        /// <summary>
        /// 按产品序号保存的历史节拍，空值表示该索引尚无采样。
        /// </summary>
        public ObservableCollection<double?> Robot_Work_ABCD_Cycle_List { set; get; } = new();

        /// <summary>
        /// 按产品序号保存的节拍外时间，用于趋势图第六条曲线。
        /// </summary>
        public ObservableCollection<double?> Robot_Robot_Time_Outside_List { set; get; } = new();





        



        /// <summary>
        /// 节拍集合中平均数
        /// </summary>
        public double Robot_Work_ABCD_Cycle_Mean { set; get; } = 0;



        /// <summary>
        /// 节拍外时间平均数
        /// </summary>
        public double Robot_Robot_Time_Outside_List_Mean { set; get; } = 0;





        // 四个状态位记录对应区域在当前产品周期中是否已经被激活过。
        private bool Robot_Work_A_Cycle_State = false;

        private bool Robot_Work_C_Cycle_State = false;


        // 两条 R 边通道分别跟踪双向成对周期（A↔B、C↔D，允许两面之间存在空闲间隔）以及异常后等待空闲阶段。
        private enum PairedCycleStage
        {
            Idle,
            FirstRunning,
            FirstDone,
            SecondRunningAfterFirst,
            SecondRunning,
            SecondDone,
            FirstRunningAfterSecond,
            WaitForIdle
        }
        private PairedCycleStage _abPairedStage;
        private PairedCycleStage _cdPairedStage;

        // 单工位周期若中途退出 Run，会锁定到 MES 信号回落，防止恢复后误计为完整产品。
        private bool Robot_Work_AB_Cycle_Aborted = false;
        private bool Robot_Work_CD_Cycle_Aborted = false;

        // 保存上一次 MES 电平，用于可靠识别 false→true 开始沿和 true→false 完成沿。
        private bool Robot_Work_AB_Last_State = false;
        private bool Robot_Work_CD_Last_State = false;

        /// <summary>
        /// 当日累计完成产品数，供 OEE 性能稼动率和历史曲线使用。
        /// </summary>
        public int Robot_Work_ABCD_Number { set; get; } = 0;



        /// <summary>
        /// 操作班次内的栈板计数；可由界面独立清零，不影响当日产量。
        /// </summary>
        public int Work_Number_Pallets { set; get; } = 0;




        /// <summary>
        /// 当前一次通信中断已经持续的时间。
        /// </summary>
        [XmlIgnore]
        public Time_Model Robot_Offline_Time { set; get; } = new();


        /// <summary>
        /// 机器人当天故障模式累计时间。
        /// </summary>

        public Time_Model Robot_Error_Time { set; get; } = new();


        /// <summary>
        /// 机器人当天手动调试模式累计时间。
        /// </summary>

        public Time_Model Robot_Debug_Time { set; get; } = new();


        /// <summary>
        /// 机器人当天在自动模式且工位信号有效的实际作业时间。
        /// </summary>

        public Time_Model Robot_Work_Time { set; get; } = new();
        /// <summary>
        /// 软件当天运行时间；初始化后持续计时，作为可用率分母。
        /// </summary>

        public Time_Model Robot_Run_Time { set; get; } = new();

        /// <summary>
        /// 跨日累计的实际作业时间，重启后通过 Time_Offset 接续。
        /// </summary>
        public Time_Model Robot_Work_All_Time { set; get; } = new();

        /// <summary>
        /// 跨日累计的软件运行时间。
        /// </summary>
        public Time_Model Robot_Run_All_Time { set; get; } = new();



        /// <summary>
        /// 跨日累计的手动调试时间。
        /// </summary>
        public Time_Model Robot_Debug_All_Time { set; get; } = new();


        /// <summary>
        /// 跨日累计的故障时间。
        /// </summary>
        public Time_Model Robot_Error_All_Time { set; get; } = new();


        /// <summary>判断成对节拍通道是否处于首面已完成、等待另一面开始的中间间隙阶段。</summary>
        private static bool IsPairedHalfDone(PairedCycleStage stage)
            => stage is PairedCycleStage.FirstDone or PairedCycleStage.SecondDone;

        /// <summary>判断成对节拍通道当前是否持有尚未完工的在途周期。</summary>
        private static bool IsPairedInProgress(PairedCycleStage stage)
            => stage is not (PairedCycleStage.Idle or PairedCycleStage.WaitForIdle);

        /// <summary>记录已完工成对产品的合成节拍并刷新均值与完成计数。</summary>
        private void RecordCompletedPairedCycle(Time_Model first, Time_Model second, ref int completed)
        {
            Robot_Work_ABCD_Cycle_List.AddDataAt(
                Robot_Work_ABCD_Number + 1,
                (first.Timer_UI + second.Timer_UI).TotalSeconds);
            Robot_Work_ABCD_Cycle_Mean = Math.Round(Robot_Work_ABCD_Cycle_List.AverageOutNull() ?? 0, 2);
            completed++;
        }

        /// <summary>按 A→B 或 B→A（以及 C→D / D→C，允许两面之间存在空闲间隔）确认一个 R 边产品。</summary>
        private TimeSpan UpdatePairedCycle(
            KUKA_Mode_OP_Enum mode, bool firstActive, bool secondActive, ref PairedCycleStage stage,
            Time_Model first, Time_Model second, ref int completed)
        {
            bool idle = !firstActive && !secondActive;
            bool inFirst = mode == KUKA_Mode_OP_Enum.Run && firstActive && !secondActive;
            bool inSecond = mode == KUKA_Mode_OP_Enum.Run && !firstActive && secondActive;

            switch (stage)
            {
                case PairedCycleStage.Idle when idle:
                case PairedCycleStage.FirstRunning when inFirst:
                case PairedCycleStage.SecondRunningAfterFirst when inSecond:
                case PairedCycleStage.SecondRunning when inSecond:
                case PairedCycleStage.FirstRunningAfterSecond when inFirst:
                case PairedCycleStage.FirstDone when idle && mode != KUKA_Mode_OP_Enum.Error:
                case PairedCycleStage.SecondDone when idle && mode != KUKA_Mode_OP_Enum.Error:
                    break;
                case PairedCycleStage.Idle when inFirst:
                case PairedCycleStage.FirstDone when inFirst:
                    second.Timer_UI = TimeSpan.Zero;
                    first.Reset();
                    stage = PairedCycleStage.FirstRunning;
                    break;
                case PairedCycleStage.Idle when inSecond:
                case PairedCycleStage.SecondDone when inSecond:
                    first.Timer_UI = TimeSpan.Zero;
                    second.Reset();
                    stage = PairedCycleStage.SecondRunning;
                    break;
                case PairedCycleStage.FirstRunning when idle && mode == KUKA_Mode_OP_Enum.Run:
                    first.StopCycle();
                    stage = PairedCycleStage.FirstDone;
                    break;
                case PairedCycleStage.SecondRunning when idle && mode == KUKA_Mode_OP_Enum.Run:
                    second.StopCycle();
                    stage = PairedCycleStage.SecondDone;
                    break;
                case PairedCycleStage.FirstRunning when inSecond:
                case PairedCycleStage.FirstDone when inSecond:
                    first.StopCycle();
                    second.Reset();
                    stage = PairedCycleStage.SecondRunningAfterFirst;
                    break;
                case PairedCycleStage.SecondRunning when inFirst:
                case PairedCycleStage.SecondDone when inFirst:
                    second.StopCycle();
                    first.Reset();
                    stage = PairedCycleStage.FirstRunningAfterSecond;
                    break;
                case PairedCycleStage.SecondRunningAfterFirst when idle && mode == KUKA_Mode_OP_Enum.Run:
                    second.StopCycle();
                    RecordCompletedPairedCycle(first, second, ref completed);
                    stage = PairedCycleStage.Idle;
                    break;
                case PairedCycleStage.FirstRunningAfterSecond when idle && mode == KUKA_Mode_OP_Enum.Run:
                    first.StopCycle();
                    RecordCompletedPairedCycle(first, second, ref completed);
                    stage = PairedCycleStage.Idle;
                    break;
                default:
                    // 异常报文（双侧同时有效、作业中切换 T1/Error、半件等待期间发生 Error、A-B-A/B-A-B 回跳等）丢弃在途节拍，等待两区空闲后接收下一件。
                    if (IsPairedInProgress(stage))
                        ClearCycleTimers(first, second);
                    stage = idle ? PairedCycleStage.Idle : PairedCycleStage.WaitForIdle;
                    break;
            }

            return first.LiveElapsed + second.LiveElapsed;
        }

        /// <summary>清除被作废产品的两段显示值，并保持计时停止。</summary>
        private static void ClearCycleTimers(Time_Model first, Time_Model second)
        {
            first.Stop();
            second.Stop();
            first.Timer_UI = TimeSpan.Zero;
            second.Timer_UI = TimeSpan.Zero;
        }

        /// <summary>作废在途产品并冻结生产状态时长，避免报文中断期间继续累计。</summary>
        internal void CancelActiveCycles()
        {
            CancelActiveCycle(ref _abPairedStage, ref Robot_Work_A_Cycle_State, ref Robot_Work_AB_Cycle_Aborted,
                Robot_Work_A_Cycle, Robot_Work_B_Cycle, Robot_Work_AB_Cycle);
            CancelActiveCycle(ref _cdPairedStage, ref Robot_Work_C_Cycle_State, ref Robot_Work_CD_Cycle_Aborted,
                Robot_Work_C_Cycle, Robot_Work_D_Cycle, Robot_Work_CD_Cycle);
            Robot_Work_Time.StopCycle();
            Robot_Work_All_Time.StopCycle();
            Robot_Error_Time.StopCycle();
            Robot_Error_All_Time.StopCycle();
            Robot_Debug_Time.StopCycle();
            Robot_Debug_All_Time.StopCycle();
            Robot_Time_Outside.StopCycle();
        }

        /// <summary>只作废当前通道的在途周期，已完成产品及其历史保持可查询。</summary>
        private static void CancelActiveCycle(
            ref PairedCycleStage stage, ref bool singleActive, ref bool singleAborted,
            Time_Model first, Time_Model second, Time_Model total)
        {
            bool pairedActive = IsPairedInProgress(stage);
            if (!pairedActive && !singleActive) return;

            if (pairedActive) stage = PairedCycleStage.WaitForIdle;
            if (singleActive)
            {
                singleActive = false;
                singleAborted = true;
            }
            ClearCycleTimers(first, second);
            total.Timer_UI = TimeSpan.Zero;
        }

        /// <summary>
        /// 推进围边/面板等“单个 MES 信号完成一件产品”的沿触发节拍状态机。
        /// </summary>
        /// <remarks>
        /// 当前实现只使用第一路状态和第一只计时器；第二路参数为与成对状态机保持统一调用形态而保留。
        /// 离开 Run 会将本周期标为中断，必须等信号回落后才能开始下一周期。
        /// </remarks>
        /// <param name="KUKA_Mode_OP">当前机器人模式。</param>
        /// <param name="_Mes_Work_A_State">用于计件的 MES 工位电平。</param>
        /// <param name="_Robot_Work_A_Cycle_State">当前周期是否正在进行。</param>
        /// <param name="_Robot_Work_A_Cycle">本路节拍计时器。</param>
        /// <param name="_Robot_Work_AB_Number">本次调用产生的产品增量。</param>
        /// <param name="aborted">周期是否因退出 Run 而中断。</param>
        /// <param name="lastMes">上一次 MES 电平。</param>
        /// <returns>当前第一路周期计时。</returns>
        public TimeSpan Robot_Surrounding_Process_Work_State_Update(
          KUKA_Mode_OP_Enum KUKA_Mode_OP,
          bool _Mes_Work_A_State,
          ref bool _Robot_Work_A_Cycle_State,
          Time_Model _Robot_Work_A_Cycle,
          ref int _Robot_Work_AB_Number,
          ref bool aborted,       // 中断标记
          ref bool lastMes        // 上一次 MES 状态
      )
        {
            // 已进入周期：等待正常下降沿完成，或因退出自动模式将该周期作废。
            if (_Robot_Work_A_Cycle_State)
            {
                if (KUKA_Mode_OP != KUKA_Mode_OP_Enum.Run)
                {
                    // 中途退出 Run：停止计时并锁定，不计入产量及平均节拍。
                    _Robot_Work_A_Cycle.Stop();
                    _Robot_Work_A_Cycle_State = false;
                    aborted = true;
                }
                else if (!_Mes_Work_A_State && lastMes) // MES true→false
                {
                    // 正常下降沿表示工艺完成；保存本次节拍并产生一个产量增量。
                    _Robot_Work_A_Cycle.StopCycle();
                    Robot_Work_ABCD_Cycle_List.AddDataAt(Robot_Work_ABCD_Number+1, _Robot_Work_A_Cycle.Timer_Sec);
                    Robot_Work_ABCD_Cycle_Mean = Math.Round(Robot_Work_ABCD_Cycle_List.AverageOutNull() ?? 0,2);

                    _Robot_Work_AB_Number++;
                    _Robot_Work_A_Cycle_State = false;
                }
            }
            else // 空闲：先处理上次中断解锁，再识别新周期的上升沿。
            {
                // 被中断后必须等现场信号真正回零，避免仍为高电平时把剩余过程当成新产品。
                if (aborted && !_Mes_Work_A_State)
                    aborted = false;

                // 自动模式下的 false→true 才能开始新周期。
                if (!aborted && KUKA_Mode_OP == KUKA_Mode_OP_Enum.Run && _Mes_Work_A_State && !lastMes)
                {
                    _Robot_Work_A_Cycle.Reset();
                    _Robot_Work_A_Cycle_State = true;
                }
            }

            // 保存本次电平，供下次调用进行边沿判断。
            lastMes = _Mes_Work_A_State;

            return _Robot_Work_A_Cycle.LiveElapsed;
        }



        /// <summary>
        /// 若文件记录日与当前日不同，清空“当日”计时、产量和采样列表；累计计时不受影响。
        /// </summary>
        public void Check_Day_Int_Time() => Check_Day_Int_Time(DateTime.Now);

        /// <summary>
        /// 使用指定时间执行日切判断；测试可传入固定时间，运行时传入本机当前时间。
        /// </summary>
        public void Check_Day_Int_Time(DateTime now)
        {
            // 必须比较完整日期：跨月后可能出现“几号相同”的情况，只比 Day 会漏掉清空。
            if (File_Update_Time.Date != now.Date)
            {
                Robot_Error_Time.ResetDaily();
                Robot_Debug_Time.ResetDaily();
                Robot_Work_Time.ResetDaily();
                Robot_Run_Time.ResetDaily();
                Robot_Time_Outside.ResetDaily();
                Robot_Work_ABCD_Number = 0;
                Robot_Work_ABCD_Cycle_Mean = 0;
                Robot_Robot_Time_Outside_List_Mean = 0;
                Work_Number_Pallets = 0;
                Robot_Work_ABCD_Cycle_List.Clear();
                Robot_Robot_Time_Outside_List.Clear();

            }






        }

    }

    /// <summary>
    /// Server 端按月持久化的总快照，包含所有已知工艺设备及最后保存时间。
    /// </summary>
    [Serializable]
    [AddINotifyPropertyChangedInterface]
    public class Mes_Server_Info_Data
    {
        /// <summary>
        /// 创建空的 Server 设备汇总快照。
        /// </summary>
        public Mes_Server_Info_Data()
        {

        }

        /// <summary>
        /// Server 汇总文件最后一次保存时间，用于识别跨月并清空新月趋势。
        /// </summary>
        public DateTime File_Update_Time { set; get; } = new DateTime();



        /// <summary>
        /// 看板设备列表；每个工艺编号对应一个状态与趋势容器。
        /// </summary>
        public ObservableCollection<Mes_Server_Info_List_Model> Mes_Server_Model_List { set; get; } = new ObservableCollection<Mes_Server_Info_List_Model>();



    }


    /// <summary>
    /// 看板中的单个设备项目，把连接端点、实时设备数据和图表数据组合到同一 DataContext。
    /// </summary>
    [Serializable]
    [AddINotifyPropertyChangedInterface]
    public class Mes_Server_Info_List_Model
    {
        /// <summary>
        /// 创建包含默认设备状态和默认图表模型的看板项目。
        /// </summary>
        public Mes_Server_Info_List_Model()
        {

        }
        /// <summary>
        /// 最近一次上报该设备的远端地址，用于 Socket 断开时反查并标记对应设备离线。
        /// </summary>
        [XmlIgnore]
        public IPEndPoint? Connetc_Mes_IP { set; get; } = null;

        /// <summary>
        /// 单台机器人的实时状态、节拍、产量及计时数据。
        /// </summary>
        public Mes_Robot_Info_Model Mes_Robot_Info_Model_Data { set; get; } = new();

        /// <summary>
        /// 与该设备对应的 OEE 指标、月度序列和图表显示状态。
        /// </summary>
        public Work_Factor_Seried_Model Work_Factor_Seried { set; get; } = new Work_Factor_Seried_Model();



    }



    /// <summary>
    /// 可暂停、可持久化当前显示值的计时模型。
    /// </summary>
    /// <remarks>
    /// <see cref="Stopwatch"/> 提供单调计时，<see cref="DispatcherTimer"/> 仅负责把结果约每 250 ms 投影到 UI 属性。
    /// 从 XML 恢复后，调用方把已保存的 <see cref="Timer_UI"/> 放入 <see cref="Time_Offset"/> 再继续计时。
    /// </remarks>
    [Serializable]
    [AddINotifyPropertyChangedInterface]
    public class Time_Model
    {
        /// <summary>
        /// 创建停止状态的计时器并注册 UI 刷新回调。
        /// </summary>
        public Time_Model()
        {
            // UI 刷新频率和实际计时精度分离；DispatcherTimer 延迟不会丢失 Stopwatch 已累计的时间。
            Time_Update.Interval = new TimeSpan(0, 0, 0, 0, UpdateInterval);

            Time_Update.Tick += (s, e) =>
            {
                // 恢复值与本次进程的经过时间相加，形成连续的显示/持久化值。
                var elapsed = Time_Offset + Timer.Elapsed;
                // 定时刷新可合并小变化，周期结束和复位的显式赋值仍必须精确。
                if (Math.Abs((elapsed - Timer_UI).TotalMilliseconds) >= 100)
                    Timer_UI = elapsed;
            };
            Stop();
        }

        // UI 刷新间隔（毫秒）；界面只显示到秒，250ms 足够且能减少 UI 线程刷新压力。
        private const int UpdateInterval = 250;

        /// <summary>
        /// 本轮开始/复位时的墙上时钟，仅供诊断，不参与耗时计算。
        /// </summary>
        [XmlIgnore, DoNotNotify]
        public DateTime LastTime { set; get; }

        /// <summary>
        /// 负责精确累计本轮经过时间的单调计时器。
        /// </summary>
        [XmlIgnore]
        public Stopwatch Timer { set; get; } = new();

        // DispatcherTimer 在 UI 线程更新绑定属性，避免后台线程直接触碰 WPF 绑定目标。
        private DispatcherTimer Time_Update { get; } = new(
            DispatcherPriority.Normal,
            System.Windows.Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher);

        internal TimeSpan LiveElapsed => Timer.IsRunning ? Time_Offset + Timer.Elapsed : Timer_UI;


        private TimeSpan _Timer_UI = TimeSpan.Zero;

        /// <summary>
        /// 对外显示并持久化的总时长；赋值时同步计算各常用单位，供 XAML 和 OEE 公式直接绑定。
        /// </summary>
        public TimeSpan Timer_UI
        {
            get { return _Timer_UI; }
            set
            {
                if (value == _Timer_UI) return;

                Timer_Sec = value.TotalSeconds;
                Timer_Millisecond = value.TotalMilliseconds;
                Timer_Minute = value.TotalMinutes;
                Timer_Hours = value.TotalHours;

                _Timer_UI = value;
            }
        }

        /// <summary>
        /// 从文件恢复的历史时长偏移；当前 Stopwatch 的经过时间会在刷新时叠加到它上面。
        /// </summary>
        [XmlIgnore]
        public TimeSpan Time_Offset { set; get; } = TimeSpan.Zero;
        /// <summary>总秒数的便捷投影，仅供运行期计算和显示。</summary>
        [XmlIgnore]
        public double Timer_Sec { set; get; }
        /// <summary>总毫秒数的便捷投影。</summary>
        [XmlIgnore]
        public double Timer_Millisecond { set; get; }
        /// <summary>总分钟数的便捷投影。</summary>
        [XmlIgnore]
        public double Timer_Minute { set; get; }
        /// <summary>总小时数的便捷投影。</summary>
        [XmlIgnore]
        public double Timer_Hours { set; get; }

        /// <summary>
        /// 统一在 Dispatcher 上以低优先级启停 UI 刷新定时器，避免高频通信线程阻塞在界面线程上。
        /// </summary>
        private void SetUiTimerEnabled(bool enabled)
        {
            Dispatcher dispatcher = Time_Update.Dispatcher;
            if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            {
                return;
            }

            if (dispatcher.CheckAccess())
            {
                Time_Update.IsEnabled = enabled;
            }
            else
            {
                dispatcher.BeginInvoke(
                    DispatcherPriority.Normal,
                    new Action(() =>
                    {
                        if (!dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
                        {
                            Time_Update.IsEnabled = enabled;
                        }
                    }));
            }
        }

        /// <summary>启动计时器并同步开启关联的 UI 显示刷新定时器。</summary>
        public void Start()
        {
            if (Timer.IsRunning)
            {
                return;
            }

            Timer.Start();
            SetUiTimerEnabled(true);

            LastTime = DateTime.Now;
        }

        /// <summary>
        /// 暂停实际计时和 UI 刷新；当前 <see cref="Timer_UI"/> 保持最后一次值。
        /// </summary>
        public void Stop()
        {
            if (!Timer.IsRunning && !Time_Update.IsEnabled)
            {
                return;
            }

            Timer.Stop();
            SetUiTimerEnabled(false);

        }

        /// <summary>冻结实际的周期耗时，避免节拍记录漏掉最后一次界面刷新后的时间。</summary>
        internal void StopCycle()
        {
            var wasRunning = Timer.IsRunning;
            Stop();
            if (wasRunning)
                Timer_UI = Time_Offset + Timer.Elapsed;
        }



        /// <summary>
        /// 清零本轮 Stopwatch 和显示值后立即重新启动，适合从某个状态边沿开始新计时区间。
        /// </summary>
        /// <remarks>该方法不是“清零并保持停止”；需要保持停止时应在调用后再次执行 <see cref="Stop"/>。</remarks>
        public void Reset()
        {
            Timer.Restart();
            SetUiTimerEnabled(true);

            Timer_UI = TimeSpan.Zero;

            LastTime = DateTime.Now;


        }

        /// <summary>
        /// 清零“当日”累计并保持原来的运行状态；跨日累计计时器不能调用。
        /// </summary>
        public void ResetDaily()
        {
            bool wasRunning = Timer.IsRunning;

            // 先停止，避免 Stopwatch.Reset 后 UI 定时器仍把旧偏移量写回 Timer_UI。
            Timer.Stop();
            Timer.Reset();
            SetUiTimerEnabled(false);
            Time_Offset = TimeSpan.Zero;
            Timer_UI = TimeSpan.Zero;
            LastTime = DateTime.Now;

            if (wasRunning)
            {
                Timer.Start();
                SetUiTimerEnabled(true);
            }
        }


    }






}
