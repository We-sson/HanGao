using System.ComponentModel;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Robot_Info_Mes.Model;
using RobotSimulator.Models;
using RobotSimulator.ViewModels;
using Roboto_Socket_Library.Model;

namespace Robot_Info_Mes.ViewModel
{
    /// <summary>客户端三维数字仿真模型、协议一致性检测、坐标/平滑参数设置及保存功能对象。</summary>
    public sealed class SimulationFeature : ObservableObject
    {
        private readonly File_Int_Model _configuration;
        private readonly MonitorFeature _monitor;
        private readonly Action _onRobotModelCommitted;
        private Digital_Simulation? _model;
        private string _protocolMismatchWarning = string.Empty;

        /// <summary>初始化仿真参数配置项集合、品牌匹配校验及保存命令。</summary>
        public SimulationFeature(
            File_Int_Model configuration,
            MonitorFeature monitor,
            Action onRobotModelCommitted)
        {
            _configuration = configuration;
            _monitor = monitor;
            _onRobotModelCommitted = onRobotModelCommitted;

            Toggles =
            [
                new("基坐标", () => Config.Show_Base_Axes, v => Config.Show_Base_Axes = v, Config, nameof(DigitalSimulationConfiguration.Show_Base_Axes)),
                new("法兰", () => Config.Show_Flange_Axes, v => Config.Show_Flange_Axes = v, Config, nameof(DigitalSimulationConfiguration.Show_Flange_Axes)),
                new("TCP", () => Config.Show_Tcp_Axes, v => Config.Show_Tcp_Axes = v, Config, nameof(DigitalSimulationConfiguration.Show_Tcp_Axes)),
                new("焊接光", () => Config.Show_Weld_Beam, v => Config.Show_Weld_Beam = v, Config, nameof(DigitalSimulationConfiguration.Show_Weld_Beam)),
            ];

            Sliders =
            [
                new("自转速度", "°/s", 0, 60, 1, () => Config.Orbit_Speed, v => Config.Orbit_Speed = v, Config, nameof(DigitalSimulationConfiguration.Orbit_Speed)),
                new("动作刷新", "Hz", 5, 60, 5, () => Config.Joint_Apply_Rate, v => Config.Joint_Apply_Rate = v, Config, nameof(DigitalSimulationConfiguration.Joint_Apply_Rate)),
                new("起始角度", "°", -180, 180, 1, () => Config.Orbit_Angle, v => Config.Orbit_Angle = v, Config, nameof(DigitalSimulationConfiguration.Orbit_Angle)),
                new("环绕仰角", "°", -85, 85, 0.1, () => Config.Orbit_Elevation, v => Config.Orbit_Elevation = v, Config, nameof(DigitalSimulationConfiguration.Orbit_Elevation), "{0:F1}"),
                new("响应频率", "Hz", 0.5, 5.0, 0.1, () => Config.Joint_Response_Frequency, v => Config.Joint_Response_Frequency = v, Config, nameof(DigitalSimulationConfiguration.Joint_Response_Frequency), "{0:F1}"),
                new("最大速度", "°/s", 30, 720, 10, () => Config.Joint_Max_Speed, v => Config.Joint_Max_Speed = v, Config, nameof(DigitalSimulationConfiguration.Joint_Max_Speed)),
                new("最大加速度", "°/s²", 100, 5000, 50, () => Config.Joint_Max_Acceleration, v => Config.Joint_Max_Acceleration = v, Config, nameof(DigitalSimulationConfiguration.Joint_Max_Acceleration)),
            ];

            SaveCommand = new RelayCommand(SaveSettings);

            if (Config is INotifyPropertyChanged simNotify)
            {
                simNotify.PropertyChanged += HandleSimulationConfigChanged;
            }
            if (_configuration.Mes_Run_Parameters is INotifyPropertyChanged runNotify)
            {
                runNotify.PropertyChanged += HandleRunParametersChanged;
            }
        }

        /// <summary>持久化的数字仿真参数配置对象。</summary>
        public DigitalSimulationConfiguration Config => _configuration.Mes_Digital_Simulation;

        /// <summary>底部三维视口控件绑定的仿真模型实例；仅采集端创建。</summary>
        public Digital_Simulation? Model
        {
            get => _model;
            private set => SetProperty(ref _model, value);
        }

        /// <summary>当三维仿真模型品牌与通讯协议不一致时的提醒文本；一致或通用协议时为空。</summary>
        public string ProtocolMismatchWarning
        {
            get => _protocolMismatchWarning;
            private set => SetProperty(ref _protocolMismatchWarning, value);
        }

        /// <summary>仿真开关设置行（基坐标、法兰、TCP、焊接光）。</summary>
        public IReadOnlyList<ToggleSettingField> Toggles { get; }

        /// <summary>仿真数值设置行（自转、动作刷新、姿态角及关节平滑参数）。</summary>
        public IReadOnlyList<SliderSettingField> Sliders { get; }

        /// <summary>保存仿真配置并按需要增量切换三维装配的命令。</summary>
        public ICommand SaveCommand { get; }

        /// <summary>创建三维仿真模型并执行首次协议匹配检查。</summary>
        public void Initialize()
        {
            Model = new Digital_Simulation(Config);
            RefreshProtocolMismatchWarning(logWarning: true);
        }

        /// <summary>解除三维仿真对配置变更事件的订阅。</summary>
        public void Detach() => Model?.Detach();

        /// <summary>同步来自机器人的 $OUT[1] 焊接光实时开关状态。</summary>
        public void SetWeldActive(bool active)
        {
            if (Model is not null)
            {
                Model.WeldActive = active;
            }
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
            if (logWarning && ProtocolMismatchWarning.Length > 0)
            {
                _monitor.AddLog(ProtocolMismatchWarning);
            }
        }

        /// <summary>持久化整份配置，若模型组合有变动则通知三维视图增量切换装配。</summary>
        private void SaveSettings()
        {
            try
            {
                // 先持久化整份配置，保证下次启动仍使用当前仿真参数。
                File_Xml_Model.Save_Xml(_configuration);
                RefreshProtocolMismatchWarning(logWarning: true);

                // 只有机器人/Tool/工装切换才增量提交给三维控件；自转、显示和跟随参数已在编辑时实时生效。
                if (Model is { } current && current.HasPendingAssemblyChange)
                {
                    if (current.LoadOptions.Robot != Config.Robot_Model)
                    {
                        _onRobotModelCommitted();
                    }
                    current.CommitAssembly();
                    _monitor.AddLog("仿真模型已保存并切换；其它参数已实时生效。");
                }
                else
                {
                    _monitor.AddLog("仿真参数已保存并生效。");
                }
            }
            catch (Exception exception)
            {
                _monitor.AddLog("保存仿真参数失败！原因：" + exception.Message);
            }
        }

        /// <summary>仿真模型切换时实时刷新协议一致性警告提示。</summary>
        private void HandleSimulationConfigChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (string.IsNullOrEmpty(e.PropertyName)
                || e.PropertyName == nameof(DigitalSimulationConfiguration.Robot_Model))
            {
                RefreshProtocolMismatchWarning(logWarning: false);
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
