using System.ComponentModel;
using System.Xml.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;
using RobotSimulator.Services;

namespace RobotSimulator.Models
{
    /// <summary>
    /// 数字仿真模型的固定搭配；随宿主配置保存，软件启动时据此初始化三维控件。
    /// </summary>
    [Serializable]
    public partial class DigitalSimulationConfiguration : ObservableObject
    {
        /// <summary>初始化具有默认装配与视口参数的配置实例。</summary>
        public DigitalSimulationConfiguration()
        {
            Robot_Model = SimulationDefaults.Robot;
            Tool_Model = ModelCatalog.FirstTool;
            Work_Model = SimulationDefaults.Work;
            Show_Base_Axes = SimulationDefaults.ShowBaseCoordinates;
            Show_Flange_Axes = SimulationDefaults.ShowFlangeCoordinates;
            Show_Tcp_Axes = SimulationDefaults.ShowTcpCoordinates;
            Show_Weld_Beam = true;
            Orbit_Speed = SimulationDefaults.OrbitSpeedDegreesPerSecond;
            Orbit_Angle = SimulationDefaults.OrbitStartAngleDegrees;
            Orbit_Elevation = SimulationDefaults.OrbitElevationDegrees;
            Joint_Response_Frequency = JointMotion.DefaultResponseFrequencyHz;
            Joint_Max_Speed = JointMotion.DefaultMaxSpeedDegreesPerSecond;
            Joint_Max_Acceleration = JointMotion.DefaultMaxAccelerationDegreesPerSecondSquared;
            Joint_Apply_Rate = JointMotion.DefaultApplyRateHz;
        }

        /// <summary>机器人型号，对应控件内的枚举。</summary>
        [ObservableProperty]
        public partial RobotModelKind Robot_Model { get; set; }

        /// <summary>Tool 型号；未配置或枚举值无效时默认使用第一项。</summary>
        [XmlIgnore]
        public ToolKind Tool_Model
        {
            get => field;
            set => SetProperty(ref field, ModelCatalog.NormalizeTool(value));
        } = ModelCatalog.FirstTool;

        /// <summary>Tool 型号 XML 序列化代理；读取不到或枚举名称错误时默认使用第一项。</summary>
        [XmlElement("Tool_Model")]
        [EditorBrowsable(EditorBrowsableState.Never)]
        public string Tool_Model_Xml
        {
            get => Tool_Model.ToString();
            set => Tool_Model = ModelCatalog.ParseToolOrFirst(value);
        }

        /// <summary>工装型号；未配置时使用第一个。</summary>
        [ObservableProperty]
        public partial WorkKind Work_Model { get; set; }

        /// <summary>MES 画质默认为高清档；极致档只在独立窗口使用，这里统一落到高清档。</summary>
        public RenderQuality Render_Quality
        {
            get => field;
            set => SetProperty(ref field, value == RenderQuality.Ultra ? RenderQuality.Performance : value);
        } = SimulationDefaults.RenderQuality;

        /// <summary>是否显示机器人基坐标箭头。</summary>
        [ObservableProperty]
        public partial bool Show_Base_Axes { get; set; }

        /// <summary>是否显示法兰坐标箭头。</summary>
        [ObservableProperty]
        public partial bool Show_Flange_Axes { get; set; }

        /// <summary>是否显示 TCP 坐标箭头。</summary>
        [ObservableProperty]
        public partial bool Show_Tcp_Axes { get; set; }

        /// <summary>焊接光显示总开关；开启后跟随机器人 $OUT[1] 状态，关闭时始终不显示。</summary>
        [ObservableProperty]
        public partial bool Show_Weld_Beam { get; set; }

        /// <summary>相机环绕速度，度/秒；0 表示不旋转，默认加载完成后缓慢旋转。</summary>
        [ObservableProperty]
        public partial double Orbit_Speed { get; set; }

        /// <summary>相机环绕起始方位角，单位度；-45 对应标准等轴测方向。</summary>
        [ObservableProperty]
        public partial double Orbit_Angle { get; set; }

        /// <summary>相机环绕仰角，单位度；默认值对应标准等轴测方向。</summary>
        [ObservableProperty]
        public partial double Orbit_Elevation { get; set; }

        /// <summary>关节跟随响应频率，单位 Hz；通过 RobotViewerOptions 传给控件。</summary>
        [ObservableProperty]
        public partial double Joint_Response_Frequency { get; set; }

        /// <summary>关节跟随最大显示速度，单位度/秒；通过 RobotViewerOptions 传给控件。</summary>
        [ObservableProperty]
        public partial double Joint_Max_Speed { get; set; }

        /// <summary>关节跟随最大显示加速度，单位度/秒²；通过 RobotViewerOptions 传给控件。</summary>
        [ObservableProperty]
        public partial double Joint_Max_Acceleration { get; set; }

        /// <summary>三维关节位置刷新频率，单位 Hz；降低可减轻现场低配电脑的 UI 压力。</summary>
        [ObservableProperty]
        public partial double Joint_Apply_Rate { get; set; }

        /// <summary>映射为三维视口消费的不可变参数快照。</summary>
        public RobotViewerOptions ToViewerOptions(bool weldActive = true) => new()
        {
            Robot = Robot_Model,
            Tool = Tool_Model,
            Work = Work_Model,
            RenderQuality = Render_Quality,
            ShowBaseCoordinates = Show_Base_Axes,
            ShowFlangeCoordinates = Show_Flange_Axes,
            ShowTcpCoordinates = Show_Tcp_Axes,
            ShowWeldBeam = Show_Weld_Beam && weldActive,
            OrbitSpeedDegreesPerSecond = Orbit_Speed,
            OrbitStartAngleDegrees = Orbit_Angle,
            OrbitElevationDegrees = Orbit_Elevation,
            JointResponseFrequencyHz = Joint_Response_Frequency,
            JointMaxSpeedDegreesPerSecond = Joint_Max_Speed,
            JointMaxAccelerationDegreesPerSecondSquared = Joint_Max_Acceleration,
            JointApplyRateHz = Joint_Apply_Rate,
        };
    }
}
