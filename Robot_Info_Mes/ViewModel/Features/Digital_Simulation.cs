using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using PropertyChanged;
using Robot_Info_Mes.Model;
using RobotSimulator.Controls;
using RobotSimulator.Models;

namespace Robot_Info_Mes.ViewModel
{
    /// <summary>三维模型控件的全部状态；宿主主 VM 只暴露这一个属性。</summary>
    [DoNotNotify]
    public sealed class Digital_Simulation : ObservableObject, IRobotViewerModel
    {
        private readonly DigitalSimulationConfiguration _simulation;
        private RobotViewerOptions _loadOptions;
        private double[] _joints = [];
        private double[] _homeJoints;
        private bool _weldActive = true;
        /// <summary>串行化最新目标与数组比较，通信线程和界面线程不会互相覆盖。</summary>
        private readonly object _jointSync = new();

        /// <summary>把固定搭配转换为控件参数，并缓存复位用的初始角。</summary>
        public Digital_Simulation(DigitalSimulationConfiguration simulation)
        {
            _simulation = simulation;
            Options = simulation.ToViewerOptions(_weldActive);
            _loadOptions = Options;
            StatusMessage = "正在加载三维模型…";
            _homeJoints = LoadHomeJoints(simulation.Robot_Model);
            // 配置变化即时通知控件；模型类变化由宿主保存时通过 CommitAssembly 增量同步。
            if (simulation is INotifyPropertyChanged notify)
            {
                notify.PropertyChanged += OnSimulationChanged;
            }
        }

        /// <summary>最近一次已提交给控件加载的模型组合；实时选择变化时不改写它，供宿主判断是否有待保存的装配切换。</summary>
        public RobotViewerOptions LoadOptions => _loadOptions;

        /// <summary>配置中已修改机器人、Tool 或工装且尚未提交给三维控件。</summary>
        public bool HasPendingAssemblyChange => !_loadOptions.HasSameAssembly(Options);

        /// <summary>提交装配切换时触发，通知已挂载控件执行增量更新而无需替换整个 Model。</summary>
        public event EventHandler<RobotViewerOptions>? AssemblyCommitRequested;

        /// <summary>由已挂载三维控件注入，用于读取当前相机观察位置与缩放尺度。</summary>
        public Func<CameraViewState?>? CameraViewReader { get; set; }

        /// <summary>请求三维控件放弃自定义视角并恢复默认自适应居中视角。</summary>
        public event EventHandler? DefaultCameraResetRequested;

        /// <summary>请求三维控件重新恢复到当前已设置的自定义视角。</summary>
        public event EventHandler? SavedCameraRestoreRequested;

        /// <summary>采集当前三维视口相机位姿与缩放快照；视口未就绪时返回 null。</summary>
        public CameraViewState? CaptureCameraView() => CameraViewReader?.Invoke();

        /// <summary>通知已挂载三维控件恢复默认自适应等轴测视角。</summary>
        public void RequestDefaultCameraReset() => DefaultCameraResetRequested?.Invoke(this, EventArgs.Empty);

        /// <summary>通知已挂载三维控件将画面重新恢复到当前已设置的自定义视角。</summary>
        public void RequestSavedCameraRestore() => SavedCameraRestoreRequested?.Invoke(this, EventArgs.Empty);

        /// <summary>固定机器人、Tool 和工装组合。</summary>
        public RobotViewerOptions Options
        {
            get => field;
            private set => SetProperty(ref field, value);
        } = null!;

        /// <summary>经通信“焊接开关”门控后的实时焊接有效状态；未收到报文前受“焊接开关”控制，收到后仅在“焊接开关”开启且机器人上报焊接信号为 true 时激活。</summary>
        public bool WeldActive
        {
            get => _weldActive;
            set
            {
                if (!SetProperty(ref _weldActive, value)) return;
                Options = _simulation.ToViewerOptions(value);
            }
        }

        /// <summary>提交当前装配搭配并通知视口按变化项增量刷新；无装配变化时返回 false。</summary>
        public bool CommitAssembly()
        {
            var target = _simulation.ToViewerOptions(WeldActive);
            Options = target;
            if (_loadOptions.HasSameAssembly(target))
            {
                return false;
            }

            if (_loadOptions.Robot != target.Robot)
            {
                _homeJoints = LoadHomeJoints(target.Robot);
            }

            _loadOptions = target;
            OnPropertyChanged(nameof(LoadOptions));
            AssemblyCommitRequested?.Invoke(this, target);
            return true;
        }

        /// <summary>解除配置订阅；宿主替换模型前调用，避免旧对象继续响应。</summary>
        public void Detach()
        {
            if (_simulation is INotifyPropertyChanged notify)
            {
                notify.PropertyChanged -= OnSimulationChanged;
            }
        }

        /// <summary>配置变化时刷新参数快照；控件直接读取 Options，不再逐项转发。</summary>
        private void OnSimulationChanged(object? sender, PropertyChangedEventArgs e)
        {
            Options = _simulation.ToViewerOptions(WeldActive);
        }

        /// <summary>J1～J6 角度；通信层赋值新数组后自动推送到控件。</summary>
        public double[] Joints
        {
            get => _joints;
            set => SetJoints(value);
        }

        IReadOnlyList<double>? IRobotViewerModel.Joints => Joints;

        /// <summary>从任意线程推送完整的有限 J1～J6，异常帧不会覆盖待显示的有效角度。</summary>
        public void SetJoints(IReadOnlyList<double> degrees)
        {
            if (degrees is null || degrees.Count < 6) return;
            double[] angles = [degrees[0], degrees[1], degrees[2], degrees[3], degrees[4], degrees[5]];
            if (Array.TrueForAll(angles, double.IsFinite)) Publish(angles);
        }

        /// <summary>没有关节报文时回到所选机器人的初始位；可从任意线程调用。</summary>
        public void ResetJointsToHome() => Publish((double[])_homeJoints.Clone());

        /// <summary>
        /// 更新最新有限关节目标并在变化时直接通知绑定方；<see cref="RobotViewer"/> 已会在
        /// 后台优先级上节流/合并，无需在此再排队一次 Dispatcher，通信线程也不阻塞在 UI 上。
        /// </summary>
        private void Publish(double[] joints)
        {
            bool changed;
            lock (_jointSync)
            {
                changed = _joints.Length != 6
                    || _joints[0] != joints[0] || _joints[1] != joints[1]
                    || _joints[2] != joints[2] || _joints[3] != joints[3]
                    || _joints[4] != joints[4] || _joints[5] != joints[5];
                if (changed)
                {
                    _joints = joints;
                }
            }

            if (changed)
            {
                OnPropertyChanged(nameof(Joints));
            }
        }

        /// <summary>读取内嵌机器人配置的初始角；模型异常由控件加载流程统一提示。</summary>
        private static double[] LoadHomeJoints(RobotModelKind model)
        {
            try
            {
                return RobotConfigurationStore.LoadBuiltIn(ModelCatalog.GetId(model))
                    .Joints.Select(joint => joint.HomeAngle)
                    .ToArray();
            }
            catch
            {
                return [0, 0, 0, 0, 0, 0];
            }
        }

        /// <summary>加载状态文本，由控件更新。</summary>
        public string StatusMessage
        {
            get => field;
            set => SetProperty(ref field, value);
        } = string.Empty;
    }
}
