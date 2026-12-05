using System.ComponentModel;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PropertyChanged;
using Robot_Info_Mes.Model;
using RobotSimulator.Models;
using RobotSimulator.ViewModels;
using Roboto_Socket_Library.Model;

namespace Robot_Info_Mes.ViewModel
{
    /// <summary>客户端三维数字仿真模型、工装偏移、二级菜单分组、应用与保存功能对象。</summary>
    [DoNotNotify]
    public sealed partial class SimulationFeature : ObservableObject
    {
        private readonly File_Int_Model _configuration;
        private readonly MonitorFeature _monitor;
        private readonly Action _onRobotModelCommitted;
        private readonly Action<File_Int_Model> _saveConfiguration;
        private int _selectedSectionIndex;

        /// <summary>初始化仿真参数分类清单、工装偏移项、品牌匹配校验及应用/保存命令。</summary>
        public SimulationFeature(
            File_Int_Model configuration,
            MonitorFeature monitor,
            Action onRobotModelCommitted,
            Action<File_Int_Model>? saveConfiguration = null)
        {
            _configuration = configuration;
            _monitor = monitor;
            _onRobotModelCommitted = onRobotModelCommitted;
            _saveConfiguration = saveConfiguration ?? File_Xml_Model.Save_Xml;
            ProtocolMismatchWarning = string.Empty;

            Toggles =
            [
                new("基坐标", () => Config.Show_Base_Axes, v => Config.Show_Base_Axes = v, Config, nameof(DigitalSimulationConfiguration.Show_Base_Axes)),
                new("法兰", () => Config.Show_Flange_Axes, v => Config.Show_Flange_Axes = v, Config, nameof(DigitalSimulationConfiguration.Show_Flange_Axes)),
                new("TCP", () => Config.Show_Tcp_Axes, v => Config.Show_Tcp_Axes = v, Config, nameof(DigitalSimulationConfiguration.Show_Tcp_Axes)),
                new("焊接光", () => Config.Show_Weld_Beam, v => Config.Show_Weld_Beam = v, Config, nameof(DigitalSimulationConfiguration.Show_Weld_Beam)),
                new("焊接痕迹", () => Config.Show_Weld_Trail, v => Config.Show_Weld_Trail = v, Config, nameof(DigitalSimulationConfiguration.Show_Weld_Trail)),
            ];

            WorkOffsetSliders =
            [
                new("X 偏移", "mm", -5000, 5000, 0.1, () => Config.Work_Offset_X, v => Config.Work_Offset_X = v, Config, nameof(DigitalSimulationConfiguration.Work_Offset_X), "{0:F1}"),
                new("Y 偏移", "mm", -5000, 5000, 0.1, () => Config.Work_Offset_Y, v => Config.Work_Offset_Y = v, Config, nameof(DigitalSimulationConfiguration.Work_Offset_Y), "{0:F1}"),
                new("Z 偏移", "mm", -5000, 5000, 0.1, () => Config.Work_Offset_Z, v => Config.Work_Offset_Z = v, Config, nameof(DigitalSimulationConfiguration.Work_Offset_Z), "{0:F1}"),
                new("A 旋转", "°", -180, 180, 0.1, () => Config.Work_Offset_A, v => Config.Work_Offset_A = v, Config, nameof(DigitalSimulationConfiguration.Work_Offset_A), "{0:F1}"),
                new("B 旋转", "°", -180, 180, 0.1, () => Config.Work_Offset_B, v => Config.Work_Offset_B = v, Config, nameof(DigitalSimulationConfiguration.Work_Offset_B), "{0:F1}"),
                new("C 旋转", "°", -180, 180, 0.1, () => Config.Work_Offset_C, v => Config.Work_Offset_C = v, Config, nameof(DigitalSimulationConfiguration.Work_Offset_C), "{0:F1}"),
            ];

            CameraSliders =
            [
                new("自转速度", "°/s", 0, 60, 1, () => Config.Orbit_Speed, v => Config.Orbit_Speed = v, Config, nameof(DigitalSimulationConfiguration.Orbit_Speed)),
                new("起始角度", "°", -180, 180, 1, () => Config.Orbit_Angle, v => Config.Orbit_Angle = v, Config, nameof(DigitalSimulationConfiguration.Orbit_Angle)),
                new("环绕仰角", "°", -85, 85, 0.1, () => Config.Orbit_Elevation, v => Config.Orbit_Elevation = v, Config, nameof(DigitalSimulationConfiguration.Orbit_Elevation), "{0:F1}"),
            ];

            MotionSliders =
            [
                new("动作刷新", "Hz", 5, 60, 5, () => Config.Joint_Apply_Rate, v => Config.Joint_Apply_Rate = v, Config, nameof(DigitalSimulationConfiguration.Joint_Apply_Rate)),
                new("响应频率", "Hz", 0.5, 5.0, 0.1, () => Config.Joint_Response_Frequency, v => Config.Joint_Response_Frequency = v, Config, nameof(DigitalSimulationConfiguration.Joint_Response_Frequency), "{0:F1}"),
                new("最大速度", "°/s", 30, 720, 10, () => Config.Joint_Max_Speed, v => Config.Joint_Max_Speed = v, Config, nameof(DigitalSimulationConfiguration.Joint_Max_Speed)),
                new("最大加速度", "°/s²", 100, 5000, 50, () => Config.Joint_Max_Acceleration, v => Config.Joint_Max_Acceleration = v, Config, nameof(DigitalSimulationConfiguration.Joint_Max_Acceleration)),
            ];

            Sliders = [.. WorkOffsetSliders, .. CameraSliders, .. MotionSliders];

            ApplyCommand = new RelayCommand(ApplySettings);
            ResetWorkOffsetCommand = new RelayCommand(ResetWorkOffset);
            SaveCommand = new RelayCommand(SaveSettings);

            if (Config is INotifyPropertyChanged simNotify)
            {
                simNotify.PropertyChanged += HandleSimulationConfigChanged;
            }
            if (_configuration.Mes_Run_Parameters is INotifyPropertyChanged runNotify)
            {
                runNotify.PropertyChanged += HandleRunParametersChanged;
            }

            RefreshPendingState();
        }

        /// <summary>持久化的数字仿真参数配置对象。</summary>
        public DigitalSimulationConfiguration Config => _configuration.Mes_Digital_Simulation;

        /// <summary>底部三维视口控件绑定的仿真模型实例；仅采集端创建。</summary>
        [ObservableProperty]
        public partial Digital_Simulation? Model { get; private set; }

        /// <summary>当前激活的二级菜单索引：0 模型装配、1 工装偏移、2 画面显示、3 相机环绕、4 关节跟随。</summary>
        public int SelectedSectionIndex
        {
            get => _selectedSectionIndex;
            set => SetProperty(ref _selectedSectionIndex, Math.Clamp(value, 0, 4));
        }

        /// <summary>当三维仿真模型品牌与通讯协议不一致时的提醒文本；一致或通用协议时为空。</summary>
        [ObservableProperty]
        public partial string ProtocolMismatchWarning { get; private set; }

        /// <summary>是否存在通讯协议与仿真机器人品牌冲突提醒，用于在导航栏显示警示圆点。</summary>
        [ObservableProperty]
        public partial bool HasProtocolMismatchWarning { get; private set; }

        /// <summary>是否存在已编辑但尚未点击“应用”或“保存参数”的模型组合或工装偏移变更。</summary>
        [ObservableProperty]
        public partial bool HasPendingModelChanges { get; private set; }

        /// <summary>工装全局 XYZ 平移或 ABC 旋转偏移中是否存在非零项。</summary>
        [ObservableProperty]
        public partial bool HasNonZeroWorkOffset { get; private set; }

        /// <summary>仿真开关设置行（基坐标、法兰、TCP、焊接光、焊接痕迹）。</summary>
        public IReadOnlyList<ToggleSettingField> Toggles { get; }

        /// <summary>工装全局偏移设置行（X/Y/Z 毫米平移与 A/B/C 度旋转）。</summary>
        public IReadOnlyList<SliderSettingField> WorkOffsetSliders { get; }

        /// <summary>相机环绕设置行（自转速度、起始角度、环绕仰角）。</summary>
        public IReadOnlyList<SliderSettingField> CameraSliders { get; }

        /// <summary>关节跟随设置行（动作刷新、响应频率、最大速度、最大加速度）。</summary>
        public IReadOnlyList<SliderSettingField> MotionSliders { get; }

        /// <summary>全部数值滑块设置行集合。</summary>
        public IReadOnlyList<SliderSettingField> Sliders { get; }

        /// <summary>仅立即向三维模型应用装配组合与工装偏移，不保存到本地配置文件。</summary>
        public ICommand ApplyCommand { get; }

        /// <summary>将内存中的工装偏移清零（需配合应用或保存才更新模型/落盘）。</summary>
        public ICommand ResetWorkOffsetCommand { get; }

        /// <summary>保存全部仿真参数到本地配置，并同步应用任何待生效的模型与工装偏移变更。</summary>
        public ICommand SaveCommand { get; }

        /// <summary>创建三维仿真模型并执行首次协议匹配检查。</summary>
        public void Initialize()
        {
            if (Model is not null)
            {
                Model.PropertyChanged -= HandleSimulationModelChanged;
            }

            var model = new Digital_Simulation(Config);
            model.PropertyChanged += HandleSimulationModelChanged;
            Model = model;
            RefreshProtocolMismatchWarning(logWarning: true);
            RefreshPendingState();
        }

        /// <summary>解除三维仿真对配置变更事件的订阅。</summary>
        public void Detach()
        {
            if (Model is not null)
            {
                Model.PropertyChanged -= HandleSimulationModelChanged;
                Model.Detach();
            }
        }

        /// <summary>同步来自机器人的 $OUT[1] 焊接光实时开关状态。</summary>
        public void SetWeldActive(bool active)
        {
            if (Model is not null)
                Model.WeldActive = active;
        }

        /// <summary>向三维控件推送最新完整六轴目标角度。</summary>
        public void SetJoints(IReadOnlyList<double> degrees) => Model?.SetJoints(degrees);

        /// <summary>仅在通讯协议与当前三维仿真模型所属品牌不一致时返回提醒文本，不自动更改所选模型。</summary>
        public string? GetProtocolMismatchWarning()
        {
            Socket_Robot_Protocols_Enum protocol = _configuration.Mes_Run_Parameters.Socket_Robot_Model;
            if (protocol == Socket_Robot_Protocols_Enum.通用)
            {
                return null;
            }

            RobotModelKind model = Config.Robot_Model;
            string modelBrand = RobotModelCatalog.GetBrand(model);
            if (string.Equals(modelBrand, GetProtocolBrand(protocol), StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return $"提示：当前通讯协议为 {protocol}，但三维仿真模型 {model} 属于 {modelBrand} 品牌，请检查通信设置或仿真设置是否选择错误。";
        }

        /// <summary>将线上通讯协议枚举映射为机器人配置中声明的标准品牌名称。</summary>
        private static string GetProtocolBrand(Socket_Robot_Protocols_Enum protocol) => protocol switch
        {
            Socket_Robot_Protocols_Enum.川崎 => "Kawasaki",
            _ => protocol.ToString(),
        };

        /// <summary>更新品牌冲突提醒文本，并在要求时写入一次运行日志。</summary>
        public void RefreshProtocolMismatchWarning(bool logWarning)
        {
            ProtocolMismatchWarning = GetProtocolMismatchWarning() ?? string.Empty;
            HasProtocolMismatchWarning = ProtocolMismatchWarning.Length > 0;
            if (logWarning && HasProtocolMismatchWarning)
            {
                _monitor.AddLog(ProtocolMismatchWarning);
            }
        }

        /// <summary>按当前配置更新三维模型装配与工装偏移，但不写入本地 XML 配置文件。</summary>
        private void ApplySettings()
        {
            try
            {
                RefreshProtocolMismatchWarning(logWarning: true);
                if (CommitPendingModelChanges())
                {
                    _monitor.AddLog("仿真模型与工装偏移已应用（未保存到本地配置）。");
                }
                else
                {
                    _monitor.AddLog("当前三维模型与工装偏移无待应用变更（未保存到本地配置）。");
                }
            }
            catch (Exception exception)
            {
                _monitor.AddLog("应用仿真模型与工装偏移失败！原因：" + exception.Message);
            }
        }

        /// <summary>将内存中全部工装偏移量归零，等待用户点击“应用”或“保存参数”。</summary>
        private void ResetWorkOffset()
        {
            Config.Work_Offset_X = 0;
            Config.Work_Offset_Y = 0;
            Config.Work_Offset_Z = 0;
            Config.Work_Offset_A = 0;
            Config.Work_Offset_B = 0;
            Config.Work_Offset_C = 0;
            RefreshPendingState();
        }

        /// <summary>持久化整份配置到本地，并按需增量提交模型组合或工装偏移。</summary>
        private void SaveSettings()
        {
            try
            {
                // 先持久化整份配置，保证全部参数在下次启动时完整恢复。
                _saveConfiguration(_configuration);
                RefreshProtocolMismatchWarning(logWarning: true);

                if (CommitPendingModelChanges())
                {
                    _monitor.AddLog("仿真模型、工装偏移与全部参数已保存并生效。");
                }
                else
                {
                    _monitor.AddLog("仿真参数已全部保存并生效。");
                }
            }
            catch (Exception exception)
            {
                _monitor.AddLog("保存仿真参数失败！原因：" + exception.Message);
            }
        }

        /// <summary>将待生效的模型切换与工装偏移统一提交给三维仿真模型。</summary>
        private bool CommitPendingModelChanges()
        {
            if (Model is not { } current)
            {
                RefreshPendingState();
                return false;
            }

            if (current.LoadOptions.HasSameAssembly(Config.ToViewerOptions(current.WeldActive)))
            {
                RefreshPendingState();
                return false;
            }

            if (current.LoadOptions.Robot != Config.Robot_Model)
            {
                _onRobotModelCommitted();
            }

            bool committed = current.CommitAssembly();
            RefreshPendingState();
            return committed;
        }

        /// <summary>同步待应用状态与工装非零偏移标记。</summary>
        private void RefreshPendingState()
        {
            HasNonZeroWorkOffset = Config.Work_Offset_X != 0
                || Config.Work_Offset_Y != 0
                || Config.Work_Offset_Z != 0
                || Config.Work_Offset_A != 0
                || Config.Work_Offset_B != 0
                || Config.Work_Offset_C != 0;

            HasPendingModelChanges = Model is { } model
                && !model.LoadOptions.HasSameAssembly(Config.ToViewerOptions(model.WeldActive));
        }

        /// <summary>仿真模型切换或偏移变化时实时刷新警告与待应用状态。</summary>
        private void HandleSimulationConfigChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (string.IsNullOrEmpty(e.PropertyName)
                || e.PropertyName == nameof(DigitalSimulationConfiguration.Robot_Model))
            {
                RefreshProtocolMismatchWarning(logWarning: false);
            }

            RefreshPendingState();
        }

        /// <summary>三维仿真模型已加载快照变化时刷新待应用角标。</summary>
        private void HandleSimulationModelChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (string.IsNullOrEmpty(e.PropertyName)
                || e.PropertyName == nameof(Digital_Simulation.LoadOptions)
                || e.PropertyName == nameof(Digital_Simulation.Options))
            {
                RefreshPendingState();
            }
        }

        /// <summary>通讯协议切换时实时刷新与仿真模型品牌的一致性警告提示。</summary>
        private void HandleRunParametersChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (string.IsNullOrEmpty(e.PropertyName)
                || e.PropertyName == nameof(Mes_Run_Parameters_Model.Socket_Robot_Model))
            {
                RefreshProtocolMismatchWarning(logWarning: false);
            }
        }
    }
}
