using System.ComponentModel;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PropertyChanged;
using Robot_Info_Mes.Model;
using RobotSimulator.Models;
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
        private readonly RelayCommand _restoreSavedCameraViewCommand;
        private CameraViewState? _persistedCameraView;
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

            CameraToggles =
            [
                new("长焦透视", () => Config.Use_Perspective_Camera, v => Config.Use_Perspective_Camera = v, Config, nameof(DigitalSimulationConfiguration.Use_Perspective_Camera)),
            ];

            CameraSliders =
            [
                new("自转速度", "°/s", 0, 60, 1, () => Config.Orbit_Speed, v => Config.Orbit_Speed = v, Config, nameof(DigitalSimulationConfiguration.Orbit_Speed)),
            ];

            MotionSliders =
            [
                new("动作刷新", "Hz", 5, 60, 5, () => Config.Joint_Apply_Rate, v => Config.Joint_Apply_Rate = v, Config, nameof(DigitalSimulationConfiguration.Joint_Apply_Rate)),
                new("响应频率", "Hz", 0.5, 5.0, 0.1, () => Config.Joint_Response_Frequency, v => Config.Joint_Response_Frequency = v, Config, nameof(DigitalSimulationConfiguration.Joint_Response_Frequency), "{0:F1}"),
                new("最大速度", "°/s", 30, 720, 10, () => Config.Joint_Max_Speed, v => Config.Joint_Max_Speed = v, Config, nameof(DigitalSimulationConfiguration.Joint_Max_Speed)),
                new("最大加速度", "°/s²", 100, 5000, 50, () => Config.Joint_Max_Acceleration, v => Config.Joint_Max_Acceleration = v, Config, nameof(DigitalSimulationConfiguration.Joint_Max_Acceleration)),
            ];

            Sliders = [.. WorkOffsetSliders, .. CameraSliders, .. MotionSliders];

            _persistedCameraView = Config.Camera_View?.ToState();

            ApplyCommand = new RelayCommand(ApplySettings);
            ResetWorkOffsetCommand = new RelayCommand(ResetWorkOffset);
            SaveCommand = new RelayCommand(SaveSettings);
            CaptureCurrentCameraViewCommand = new RelayCommand(CaptureCurrentCameraView);
            _restoreSavedCameraViewCommand = new RelayCommand(RestoreSavedCameraView, () => HasSavedCameraView);
            ResetCameraViewCommand = new RelayCommand(ResetCameraView);

            SavedCameraStatusText = string.Empty;
            SavedCameraDetailText = string.Empty;

            if (Config is INotifyPropertyChanged simNotify)
            {
                simNotify.PropertyChanged += HandleSimulationConfigChanged;
            }
            if (_configuration.Mes_Run_Parameters is INotifyPropertyChanged runNotify)
            {
                runNotify.PropertyChanged += HandleRunParametersChanged;
            }

            RefreshPendingState();
            RefreshSavedCameraState();
        }

        /// <summary>持久化的数字仿真参数配置对象。</summary>
        public DigitalSimulationConfiguration Config => _configuration.Mes_Digital_Simulation;

        /// <summary>底部三维视口控件绑定的仿真模型实例；仅采集端创建。</summary>
        [ObservableProperty]
        public partial Digital_Simulation? Model { get; private set; }

        /// <summary>当前激活的二级菜单索引：0 模型装配、1 工装偏移、2 画面显示、3 相机视角、4 关节跟随。</summary>
        public int SelectedSectionIndex
        {
            get => _selectedSectionIndex;
            set => SetProperty(ref _selectedSectionIndex, Math.Clamp(value, 0, 4));
        }

        /// <summary>当前配置是否已设置有效的自定义三维视角位置与缩放。</summary>
        [ObservableProperty]
        public partial bool HasSavedCameraView { get; private set; }

        /// <summary>内存中的自定义视角设置与本地已保存配置相比是否存在未保存更改。</summary>
        [ObservableProperty]
        public partial bool HasUnsavedCameraViewChanges { get; private set; }

        /// <summary>左侧导航栏是否显示相机视角状态提示圆点（已设自定义视角或存在未保存视角更改）。</summary>
        [ObservableProperty]
        public partial bool HasCameraViewIndicator { get; private set; }

        /// <summary>相机视角状态卡片标题文本。</summary>
        [ObservableProperty]
        public partial string SavedCameraStatusText { get; private set; }

        /// <summary>相机视角状态卡片详情或操作提示文本。</summary>
        [ObservableProperty]
        public partial string SavedCameraDetailText { get; private set; }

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

        /// <summary>相机视角开关行（26° 长焦透视投影开关）。</summary>
        public IReadOnlyList<ToggleSettingField> CameraToggles { get; }

        /// <summary>相机视角设置行（自转速度）。</summary>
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

        /// <summary>采集当前三维视角位置与缩放数据到内存配置（点击“保存参数”才持久化落盘）。</summary>
        public ICommand CaptureCurrentCameraViewCommand { get; }

        /// <summary>将三维视口立即恢复到当前已获取或已保存的自定义视角，不修改本地配置。</summary>
        public ICommand RestoreSavedCameraViewCommand => _restoreSavedCameraViewCommand;

        /// <summary>在内存中切回自动适配默认视角并刷新视口（点击“保存参数”才持久化落盘）。</summary>
        public ICommand ResetCameraViewCommand { get; }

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

        /// <summary>同步经通信“焊接开关”门控后的实时焊接有效状态（共同控制三维焊接光与 3D 焊接痕迹）。</summary>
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
                _persistedCameraView = Config.Camera_View?.ToState();
                RefreshSavedCameraState();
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

        /// <summary>采集当前三维视口相机位置与缩放数据写入内存配置，不立即落盘。</summary>
        private void CaptureCurrentCameraView()
        {
            try
            {
                if (Model?.CaptureCameraView() is not { } captured || !captured.IsValid())
                {
                    _monitor.AddLog("当前三维视口尚未就绪，请先切到三维仿真页等待模型加载后再获取视角。");
                    return;
                }

                Config.Camera_View = SavedCameraViewConfiguration.FromState(captured);
                RefreshSavedCameraState();
                _monitor.AddLog("已获取当前三维视角数据（点击右下角“保存参数”写入本地配置）。");
            }
            catch (Exception exception)
            {
                _monitor.AddLog("获取当前三维视角失败！原因：" + exception.Message);
            }
        }

        /// <summary>将三维视口重新定位到当前已获取或已保存的自定义视角，不改动配置也不落盘。</summary>
        private void RestoreSavedCameraView()
        {
            try
            {
                if (Config.Camera_View?.ToState() is null)
                {
                    return;
                }

                Model?.RequestSavedCameraRestore();
                _monitor.AddLog("已恢复到当前设置的自定义视角。");
            }
            catch (Exception exception)
            {
                _monitor.AddLog("恢复已设视角失败！原因：" + exception.Message);
            }
        }

        /// <summary>在内存中清空自定义三维视角并通知视口切回默认自动适配视角，不立即落盘。</summary>
        private void ResetCameraView()
        {
            try
            {
                Config.Camera_View = null;
                Model?.RequestDefaultCameraReset();
                RefreshSavedCameraState();
                _monitor.AddLog("已切换为自动适配默认视角（点击右下角“保存参数”写入本地配置）。");
            }
            catch (Exception exception)
            {
                _monitor.AddLog("重置默认视角失败！原因：" + exception.Message);
            }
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

        /// <summary>同步界面显示的自定义视角采集/保存状态、焦点与缩放摘要及按钮可执行性。</summary>
        private void RefreshSavedCameraState()
        {
            CameraViewState? current = Config.Camera_View?.ToState();
            HasSavedCameraView = current is not null;
            HasUnsavedCameraViewChanges = current != _persistedCameraView;
            HasCameraViewIndicator = HasSavedCameraView || HasUnsavedCameraViewChanges;

            if (current is not null)
            {
                SavedCameraStatusText = HasUnsavedCameraViewChanges
                    ? "已获取当前视角（未保存，点击“保存参数”写入配置）"
                    : "已保存自定义视角（重启后自动保持）";
                SavedCameraDetailText = $"缩放尺度 {current.Scale:F0}  ·  焦点 ({current.CenterX:F0}, {current.CenterY:F0}, {current.CenterZ:F0})";
            }
            else
            {
                SavedCameraStatusText = HasUnsavedCameraViewChanges
                    ? "已切换为自动适配默认视角（未保存，点击“保存参数”写入配置）"
                    : "当前使用自动适配默认视角";
                SavedCameraDetailText = "可在三维画布中拖拽旋转、右键平移、滚轮缩放后点击“获取当前视角”";
            }

            _restoreSavedCameraViewCommand.NotifyCanExecuteChanged();
        }

        /// <summary>仿真模型切换或偏移变化时实时刷新警告、视角状态与待应用状态。</summary>
        private void HandleSimulationConfigChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (string.IsNullOrEmpty(e.PropertyName)
                || e.PropertyName == nameof(DigitalSimulationConfiguration.Robot_Model))
            {
                RefreshProtocolMismatchWarning(logWarning: false);
            }

            if (string.IsNullOrEmpty(e.PropertyName)
                || e.PropertyName == nameof(DigitalSimulationConfiguration.Camera_View))
            {
                RefreshSavedCameraState();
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
