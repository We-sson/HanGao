namespace Roboto_Socket_Library.Model;

/// <summary>通用 Socket 通知委托：传递消息文本并可选附带关联连接。</summary>
public delegate void Socket_T_delegate<T>(T value, Socket? socket = null);

/// <summary>机器人或上位机连接使用的通信协议族。</summary>
public enum Socket_Robot_Protocols_Enum
{
    /// <summary>库卡 KUKA 机器人协议。</summary>
    KUKA,
    /// <summary>ABB 机器人协议。</summary>
    ABB,
    /// <summary>川崎 Kawasaki 机器人协议。</summary>
    川崎,
    /// <summary>发那科 FANUC 机器人协议。</summary>
    FANUC,
    /// <summary>通用标准 Socket 协议。</summary>
    通用
}

/// <summary>底层 TCP 链路的连接状态。</summary>
public enum Socket_Robot_Connect_State_Enum
{
    /// <summary>TCP 链路已连接。</summary>
    Connected,
    /// <summary>TCP 链路已断开。</summary>
    Disconnected
}

/// <summary>面向界面的通信生命周期阶段状态。</summary>
public enum Socket_Robot_Type_Enum
{
    /// <summary>默认初始状态。</summary>
    Default,
    /// <summary>就绪待机状态。</summary>
    Ready,
    /// <summary>通信收发或作业进行中。</summary>
    Working,
    /// <summary>通信异常或协议错误。</summary>
    Error,
    /// <summary>正在建立或恢复连接。</summary>
    Connecting
}

/// <summary>报文功能码枚举，保持成员顺序以兼容线上报文序号。</summary>
public enum Vision_Model_Enum
{
    /// <summary>新建标定报文。</summary>
    Calibration_New,
    /// <summary>标定文本报文。</summary>
    Calibration_Text,
    /// <summary>追加标定数据报文。</summary>
    Calibration_Add,
    /// <summary>查找模板报文。</summary>
    Find_Model,
    /// <summary>视觉初始化参数报文。</summary>
    Vision_Ini_Data,
    /// <summary>手眼标定数据报文。</summary>
    HandEye_Calib_Date,
    /// <summary>视觉建模报文。</summary>
    Vision_Creation_Model,
    /// <summary>MES 综合状态数据报文。</summary>
    Mes_Info_Data,
    /// <summary>MES 服务端发送数据功能码。</summary>
    Mes_Server_Info_Send_Data,
    /// <summary>MES 服务端接收数据功能码。</summary>
    Mes_Server_Info_Rece_Data,
    /// <summary>MES 客户端发送数据功能码。</summary>
    Mes_Client_Info_Send_Data,
    /// <summary>MES 客户端接收数据功能码。</summary>
    Mes_Client_Info_Rece_Data,
    /// <summary>未知功能码。</summary>
    Unknown
}

/// <summary>上报实时状态的机器人品牌枚举。</summary>
public enum Robot_Type_Enum
{
    /// <summary>库卡机器人。</summary>
    [Description("KUKA")] KUKA,
    /// <summary>ABB 机器人。</summary>
    [Description("ABB")] ABB,
    /// <summary>川崎机器人。</summary>
    [Description("川崎")] Kawasaki,
    /// <summary>发那科机器人。</summary>
    [Description("FANUC")] FANUC,
    /// <summary>通用机器人。</summary>
    [Description("通用")] 通用
}

/// <summary>机器人控制器运行模式及看板扩展状态枚举。</summary>
public enum KUKA_Mode_OP_Enum
{
    /// <summary>手动低速示教模式 T1。</summary>
    [Description("#T1")] T1,
    /// <summary>手动全速示教模式 T2。</summary>
    [Description("#T2")] T2,
    /// <summary>自动运行模式 AUT。</summary>
    [Description("#AUT")] AUT,
    /// <summary>外部自动运行模式 EX。</summary>
    [Description("#EX")] EX,
    /// <summary>控制器错误状态。</summary>
    [Description("#Error")] Error,
    /// <summary>看板运行中状态。</summary>
    [Description("#Run")] Run,
    /// <summary>未知运行模式。</summary>
    [Description("#Unknown")] Unknown
}

/// <summary>产线机器人工艺工位标识枚举。</summary>
public enum Robot_Process_Int_Enum
{
    /// <summary>7 线激光 R 边。</summary>
    [Description("7线激光R边")] R_Side_7,
    /// <summary>8 线激光 R 边。</summary>
    [Description("8线激光R边")] R_Side_8,
    /// <summary>9 线激光 R 边。</summary>
    [Description("9线激光R边")] R_Side_9,
    /// <summary>7 线激光围边。</summary>
    [Description("7线激光围边")] Panel_Surround_7,
    /// <summary>8 线激光围边。</summary>
    [Description("8线激光围边")] Panel_Surround_8,
    /// <summary>9 线激光围边。</summary>
    [Description("9线激光围边")] Panel_Surround_9,
    /// <summary>1 楼激光面板。</summary>
    [Description("1楼激光面板")] Panel_Welding_1,
    /// <summary>2 楼激光面板。</summary>
    [Description("2楼激光面板")] Panel_Welding_2,
    /// <summary>光华拉伸切割。</summary>
    [Description("光华拉伸切割")] LaserCutting_1,
    /// <summary>光华点焊围边。</summary>
    [Description("光华点焊围边")] Spot_Surround_1,
    /// <summary>光华激光围边。</summary>
    [Description("光华激光围边")] Spot_Surround_2,
    /// <summary>8 线激光点焊。</summary>
    [Description("8线激光点焊")] Spot_Sink_8,
    /// <summary>9 线激光点焊。</summary>
    [Description("9线激光点焊")] Spot_Sink_9
}

/// <summary>MES 机器人通信与看板数据交换使用的嵌套 DTO 容器，保持历史序列化与调用路径兼容。</summary>
public partial class Roboto_Socket_Model
{
    /// <summary>机器人六轴实时角度模型，通过位掩码区分显式赋值 0 度与缺失属性。</summary>
    [Serializable]
    [XmlType("Robot_Axis")]
    public class Robot_Axis_Model
    {
        private readonly double[] _axes = new double[6];
        private byte _presentAxes;

        /// <summary>创建供 XML 反序列化或逐轴赋值的空轴角模型。</summary>
        public Robot_Axis_Model() { }

        /// <summary>创建源轴角对象的深拷贝。</summary>
        public Robot_Axis_Model(Robot_Axis_Model source)
        {
            Array.Copy(source._axes, _axes, 6);
            _presentAxes = source._presentAxes;
        }

        /// <summary>写入指定轴角度并置位该轴存在掩码。</summary>
        internal void SetAxis(int index, double value)
        {
            _axes[index] = value;
            _presentAxes |= (byte)(1 << index);
        }

        /// <summary>1 轴关节角度（度）。</summary>
        [XmlAttribute] public double J1 { get => _axes[0]; set => SetAxis(0, value); }

        /// <summary>2 轴关节角度（度）。</summary>
        [XmlAttribute] public double J2 { get => _axes[1]; set => SetAxis(1, value); }

        /// <summary>3 轴关节角度（度）。</summary>
        [XmlAttribute] public double J3 { get => _axes[2]; set => SetAxis(2, value); }

        /// <summary>4 轴关节角度（度）。</summary>
        [XmlAttribute] public double J4 { get => _axes[3]; set => SetAxis(3, value); }

        /// <summary>5 轴关节角度（度）。</summary>
        [XmlAttribute] public double J5 { get => _axes[4]; set => SetAxis(4, value); }

        /// <summary>6 轴关节角度（度）。</summary>
        [XmlAttribute] public double J6 { get => _axes[5]; set => SetAxis(5, value); }

        /// <summary>校验 6 个轴均已被显式提供且均为有限实数。</summary>
        public bool HasCompleteFiniteAxes() => _presentAxes == 0b111111 && Array.TrueForAll(_axes, double.IsFinite);
    }

    /// <summary>机器人周期上传给 MES 采集端的实时生产与运动状态报文。</summary>
    [Serializable]
    [XmlType("Robot_Receive")]
    public partial class Robot_Mes_Info_Data_Receive : ObservableObject
    {
        /// <summary>创建默认机器人状态报文。</summary>
        public Robot_Mes_Info_Data_Receive() { }

        /// <summary>从既有状态报文复制创建独立副本。</summary>
        public Robot_Mes_Info_Data_Receive(Robot_Mes_Info_Data_Receive source) => CopyFrom(source);

        /// <summary>从源快照深拷贝全部状态字段与可选六轴角度。</summary>
        internal void CopyFrom(Robot_Mes_Info_Data_Receive source)
        {
            Robot_Type = source.Robot_Type;
            Vision_Model = source.Vision_Model;
            Mes_Programs_Name = source.Mes_Programs_Name;
            Mes_Robot_Mode = source.Mes_Robot_Mode;
            Robot_Process_Int = source.Robot_Process_Int;
            Mes_Work_A_State = source.Mes_Work_A_State;
            Mes_Work_B_State = source.Mes_Work_B_State;
            Mes_Work_C_State = source.Mes_Work_C_State;
            Mes_Work_D_State = source.Mes_Work_D_State;
            Mes_Weld_State = source.Mes_Weld_State;
            Robot_Axis = source.Robot_Axis is null ? null : new Robot_Axis_Model(source.Robot_Axis);
        }

        /// <summary>机器人品牌类型。</summary>
        [ObservableProperty, XmlAttribute] public partial Robot_Type_Enum Robot_Type { get; set; }

        /// <summary>报文功能码。</summary>
        [ObservableProperty, XmlAttribute] public partial Vision_Model_Enum Vision_Model { get; set; } = Vision_Model_Enum.Unknown;

        /// <summary>机器人当前执行的程序名称。</summary>
        [ObservableProperty] public partial string Mes_Programs_Name { get; set; } = string.Empty;

        /// <summary>机器人控制器当前运行模式。</summary>
        [ObservableProperty] public partial KUKA_Mode_OP_Enum Mes_Robot_Mode { get; set; } = KUKA_Mode_OP_Enum.Unknown;

        /// <summary>A 工位作业信号。</summary>
        [ObservableProperty] public partial bool Mes_Work_A_State { get; set; }

        /// <summary>B 工位作业信号。</summary>
        [ObservableProperty] public partial bool Mes_Work_B_State { get; set; }

        /// <summary>C 工位作业信号。</summary>
        [ObservableProperty] public partial bool Mes_Work_C_State { get; set; }

        /// <summary>D 工位作业信号。</summary>
        [ObservableProperty] public partial bool Mes_Work_D_State { get; set; }

        /// <summary>激光/起弧焊接信号状态。</summary>
        [ObservableProperty] public partial bool Mes_Weld_State { get; set; }

        /// <summary>当前产线机器人工艺工位标识。</summary>
        [ObservableProperty] public partial Robot_Process_Int_Enum Robot_Process_Int { get; set; } = Robot_Process_Int_Enum.R_Side_7;

        /// <summary>可选六轴实时关节角度。</summary>
        [ObservableProperty] public partial Robot_Axis_Model? Robot_Axis { get; set; }
    }

    /// <summary>MES 采集端返回给机器人的状态确认应答。</summary>
    [Serializable]
    [XmlType("Robot_Send")]
    public class Robot_Mes_Info_Data_Send
    {
        /// <summary>建议机器人下一次轮询等待时间（毫秒）。</summary>
        public int Socket_Polling_Time { get; set; } = 5000;

        /// <summary>报文是否已成功受理。</summary>
        [XmlAttribute] public bool IsStatus { get; set; }
    }

    /// <summary>看板采集端周期上报给汇总服务器的完整业务快照。</summary>
    [Serializable]
    public class Mes_Server_Info_Data_Receive
    {
        /// <summary>构造默认看板上传快照。</summary>
        public Mes_Server_Info_Data_Receive() { }

        /// <summary>基于现有快照生成新上报包并刷新生成时间戳。</summary>
        public Mes_Server_Info_Data_Receive(Mes_Server_Info_Data_Receive source)
        {
            Socket_Update_Time = DateTime.Now;
            Robot_Mes_Info_Data = source.Robot_Mes_Info_Data;
            Mes_Server_Date = source.Mes_Server_Date;
        }

        /// <summary>客户端生成快照时间戳。</summary>
        public DateTime Socket_Update_Time { get; set; }

        /// <summary>报文功能码（固定沿用历史发送端枚举值）。</summary>
        [XmlAttribute] public Vision_Model_Enum Vision_Model { get; set; } = Vision_Model_Enum.Mes_Server_Info_Send_Data;

        /// <summary>当前机器人实时状态快照。</summary>
        public Robot_Mes_Info_Data_Receive Robot_Mes_Info_Data { get; set; } = new();

        /// <summary>生产统计、节拍、OEE 与趋势数据模型。</summary>
        public Mes_Server_Date_Model Mes_Server_Date { get; set; } = new();
    }

    /// <summary>看板服务器处理上传快照后返回给采集端的确认回执。</summary>
    [Serializable]
    public class Mes_Server_Info_Data_Send
    {
        /// <summary>创建回执并记录服务器当前时间。</summary>
        public Mes_Server_Info_Data_Send() => Socket_Update_Time = DateTime.Now;

        /// <summary>服务器生成回执时间戳。</summary>
        public DateTime Socket_Update_Time { get; set; }

        /// <summary>看板回执功能码。</summary>
        [XmlAttribute] public Vision_Model_Enum Vision_Model { get; set; } = Vision_Model_Enum.Mes_Server_Info_Rece_Data;
    }
}

/// <summary>Socket 通信端口、超时、保存周期及看板轮播等持久化配置模型。</summary>
[Serializable]
public partial class Mes_Run_Parameters_Model : ObservableObject
{
    /// <summary>与机器人通信采用的厂商协议族。</summary>
    [ObservableProperty] public partial Socket_Robot_Protocols_Enum Socket_Robot_Model { get; set; } = Socket_Robot_Protocols_Enum.KUKA;

    /// <summary>是否在收到焊接信号时显示三维焊接效果。</summary>
    [ObservableProperty] public partial bool Mes_Weld_Display_Enabled { get; set; } = true;

    /// <summary>本机机器人通信监听端口。</summary>
    [ObservableProperty] public partial string Sever_Socket_Port { get; set; } = "6000";

    /// <summary>远程看板服务器 IP 地址。</summary>
    [ObservableProperty] public partial string Sever_Mes_Info_IP { get; set; } = "10.30.128.101";

    /// <summary>远程看板服务器 TCP 端口。</summary>
    [ObservableProperty] public partial string Sever_Mes_Info_Port { get; set; } = "6005";

    /// <summary>建立看板 TCP 连接超时时间（秒）。</summary>
    [ObservableProperty] public partial double Mes_Server_Connect_Time { get; set; } = 3;

    /// <summary>客户端上报看板快照间隔周期（秒）。</summary>
    [ObservableProperty] public partial double Sever_Cycle_Update_Time { get; set; } = 5;

    /// <summary>等待看板服务器回执超时时间（秒）。</summary>
    [ObservableProperty] public partial double Mes_Server_Info_Rece_Time { get; set; } = 15;

    /// <summary>运行数据定期保存周期（秒）。</summary>
    [ObservableProperty] public partial double File_Save_Cycle_Time { get; set; } = 30;

    /// <summary>看板单个指标卡片切换停留周期（秒）。</summary>
    [ObservableProperty] public partial double KanBan_List_Cycle_View_Time { get; set; } = 5;

    /// <summary>看板整体设备列表滚动周期（秒）。</summary>
    [ObservableProperty] public partial double KanBan_ALLList_Cycle_View_Time { get; set; } = 25;
}

/// <summary>采集端连接汇总看板的 Socket 客户端及链路诊断展示模型。</summary>
public partial class Socket_Mes_Info_Parameters_Model : ObservableObject
{
    /// <summary>主动连接看板服务器的 TCP 通信实例。</summary>
    [ObservableProperty] public partial Socket_Receive Socket_Client { get; set; } = new();

    /// <summary>看板客户端是否处于运行流程中。</summary>
    [ObservableProperty] public partial bool Client_IsRuning { get; set; }

    /// <summary>最近接收报文的格式化显示对象。</summary>
    [ObservableProperty] public partial Socket_Data_Converts Receive_information { get; set; } = new();

    /// <summary>最近发送报文的格式化显示对象。</summary>
    [ObservableProperty] public partial Socket_Data_Converts Send_information { get; set; } = new();

    /// <summary>当前通信阶段状态。</summary>
    [ObservableProperty] public partial Socket_Robot_Type_Enum Socket_Client_Type_State { get; set; } = Socket_Robot_Type_Enum.Default;

    /// <summary>最近一次 ICMP Ping 可达性结果。</summary>
    [ObservableProperty] public partial bool? Ping_Is_Reachable { get; set; }

    /// <summary>界面展示的 Ping 延迟或失败文本。</summary>
    [ObservableProperty] public partial string Ping_Latency_Text { get; set; } = "检测中";

    /// <summary>最近一次 Ping 检测时间。</summary>
    [ObservableProperty] public partial DateTime? Ping_Last_Update_Time { get; set; }

    /// <summary>最近一次收到看板业务回执时间。</summary>
    [ObservableProperty] public partial DateTime? Last_Response_Time { get; set; }

    /// <summary>最近一次看板请求往返耗时（毫秒）。</summary>
    [ObservableProperty] public partial double? Last_Response_Milliseconds { get; set; }

    /// <summary>最近一次通信错误摘要。</summary>
    [ObservableProperty] public partial string Last_Communication_Error { get; set; } = string.Empty;
}

/// <summary>本机机器人通信监听器集合与监听展示状态模型。</summary>
public partial class Socket_Robot_Info_Parameters_Model : ObservableObject
{
    /// <summary>本机可用 IPv4 地址下拉选项集合。</summary>
    [ObservableProperty] public partial ObservableCollection<string> Local_IP_UI { get; set; } = new();

    /// <summary>已启动的监听器实例列表。</summary>
    [ObservableProperty] public partial List<Socket_Receive> Receive_List { get; set; } = new();

    /// <summary>本机监听服务当前是否处于运行状态。</summary>
    [ObservableProperty] public partial bool Sever_IsRuning { get; set; }

    /// <summary>最近接收原始报文格式化状态。</summary>
    [ObservableProperty] public partial Socket_Data_Converts Receive_information { get; set; } = new();

    /// <summary>最近发送原始报文格式化状态。</summary>
    [ObservableProperty] public partial Socket_Data_Converts Send_information { get; set; } = new();

    /// <summary>机器人监听服务阶段状态。</summary>
    [ObservableProperty] public partial Socket_Robot_Type_Enum Socket_Robot_Type_State { get; set; } = Socket_Robot_Type_Enum.Default;

    /// <summary>停止全部监听器实例并清空可用地址列表。</summary>
    public void Server_List_End()
    {
        foreach (Socket_Receive listener in Receive_List)
            listener.Sever_End();
        Sever_IsRuning = false;
        Receive_List.Clear();
        Local_IP_UI.Clear();
    }
}

/// <summary>看板传输快照内包含的生产节拍、OEE、累计时长及月度趋势集合 DTO。</summary>
[Serializable]
public class Mes_Server_Date_Model
{
    /// <summary>A/B 工位组合最近作业节拍。</summary>
    public TimeSpan Robot_Work_AB_Cycle { get; set; }
    /// <summary>C/D 工位组合最近作业节拍。</summary>
    public TimeSpan Robot_Work_CD_Cycle { get; set; }
    /// <summary>通信周期耗时。</summary>
    public TimeSpan Socket_Cycle_Time { get; set; }
    /// <summary>实时节拍负荷比例。</summary>
    public double Work_Cycle_Load_Factor { get; set; }
    /// <summary>OEE 时间稼动率。</summary>
    public double Work_Availability_Factor { get; set; }
    /// <summary>OEE 性能稼动率。</summary>
    public double Work_Performance_Factor { get; set; }
    /// <summary>当日故障累计时间。</summary>
    public TimeSpan Robot_Error_Time { get; set; }
    /// <summary>当日调试累计时间。</summary>
    public TimeSpan Robot_Debug_Time { get; set; }
    /// <summary>当日作业累计时间。</summary>
    public TimeSpan Robot_Work_Time { get; set; }
    /// <summary>当日软件运行累计时间。</summary>
    public TimeSpan Robot_Run_Time { get; set; }
    /// <summary>跨日累计作业时间。</summary>
    public TimeSpan Robot_Work_All_Time { get; set; }
    /// <summary>跨日累计运行时间。</summary>
    public TimeSpan Robot_Run_All_Time { get; set; }
    /// <summary>跨日累计调试时间。</summary>
    public TimeSpan Robot_Debug_All_Time { get; set; }
    /// <summary>跨日累计故障时间。</summary>
    public TimeSpan Robot_Error_All_Time { get; set; }
    /// <summary>当日完成产品总数。</summary>
    public int Robot_Work_ABCD_Number { get; set; }
    /// <summary>当前班次栈板计数。</summary>
    public int Work_Number_Pallets { get; set; }
    /// <summary>每日目标产量上限。</summary>
    public int Robot_Work_ABCD_Number_Max { get; set; }
    /// <summary>工艺标准节拍（秒）。</summary>
    public double Work_Standard_Time { get; set; }
    /// <summary>当日已完成产品平均节拍（秒）。</summary>
    public double Robot_Work_ABCD_Cycle_Mean { get; set; }
    /// <summary>每日计划作业时长参考上限（小时）。</summary>
    public double Robot_Work_Time_Max { get; set; }
    /// <summary>时间稼动率目标百分比。</summary>
    public int Work_Availability_Factor_Max { get; set; }
    /// <summary>性能稼动率目标百分比。</summary>
    public int Work_Performance_Factor_Max { get; set; }
    /// <summary>节拍外时间均值（秒）。</summary>
    public double Robot_Robot_Time_Outside_List_Mean { get; set; }
    /// <summary>当前或最近一次节拍外等待时长。</summary>
    public TimeSpan Robot_Time_Outside { get; set; }
    /// <summary>当月每日产量序列。</summary>
    public ObservableCollection<double?> Robot_Work_ABCD_Number_List { get; set; } = new();
    /// <summary>当月每日时间稼动率序列。</summary>
    public ObservableCollection<double?> Work_Availability_Factor_List { get; set; } = new();
    /// <summary>当月每日性能稼动率序列。</summary>
    public ObservableCollection<double?> Work_Performance_Factor_List { get; set; } = new();
    /// <summary>当月每日作业时长序列。</summary>
    public ObservableCollection<double?> Robot_Work_Time_List { get; set; } = new();
    /// <summary>当月每日平均节拍序列。</summary>
    public ObservableCollection<double?> Robot_Work_ABCD_Cycle_Mean_List { get; set; } = new();
    /// <summary>当日逐件节拍序列。</summary>
    public ObservableCollection<double?> Robot_Work_ABCD_Cycle_List { get; set; } = new();
    /// <summary>当日逐件节拍外时间序列。</summary>
    public ObservableCollection<double?> Robot_Robot_Time_Outside_List { get; set; } = new();
}
