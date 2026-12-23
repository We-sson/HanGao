using RobotSimulator.Controls;
using RobotSimulator.Models;

namespace Robot_Info_Mes.ViewModel;

/// <summary>三维模型控件的运行时视图模型适配器。</summary>
public sealed partial class Digital_Simulation : ObservableObject, IRobotViewerModel
{
    private readonly DigitalSimulationConfiguration _simulation;
    private readonly object _jointSync = new();
    private RobotViewerOptions _loadOptions;
    private double[] _joints = [];
    private double[] _homeJoints;
    private bool _weldActive = true;

    /// <summary>将配置转换为三维控件参数并缓存初始复位角。</summary>
    public Digital_Simulation(DigitalSimulationConfiguration simulation)
    {
        _simulation = simulation;
        Options = simulation.ToViewerOptions(_weldActive);
        _loadOptions = Options;
        StatusMessage = "正在加载三维模型…";
        _homeJoints = LoadHomeJoints(simulation.Robot_Model);
        if (simulation is INotifyPropertyChanged notify)
            notify.PropertyChanged += OnSimulationChanged;
    }

    /// <summary>最近一次已提交给控件加载的模型组合。</summary>
    public RobotViewerOptions LoadOptions => _loadOptions;

    /// <summary>配置中是否存在尚未提交给三维控件的装配更改。</summary>
    public bool HasPendingAssemblyChange => !_loadOptions.HasSameAssembly(Options);

    /// <summary>提交装配切换时触发，通知已挂载控件执行增量更新。</summary>
    public event EventHandler<RobotViewerOptions>? AssemblyCommitRequested;

    /// <summary>读取当前相机观察位置与缩放尺度的委托。</summary>
    public Func<CameraViewState?>? CameraViewReader { get; set; }

    /// <summary>请求三维控件恢复默认自适应居中视角事件。</summary>
    public event EventHandler? DefaultCameraResetRequested;

    /// <summary>请求三维控件恢复到当前已设置的自定义视角事件。</summary>
    public event EventHandler? SavedCameraRestoreRequested;

    /// <summary>采集当前三维视口相机位姿与缩放快照。</summary>
    public CameraViewState? CaptureCameraView() => CameraViewReader?.Invoke();

    /// <summary>通知三维控件恢复默认自适应视角。</summary>
    public void RequestDefaultCameraReset() => DefaultCameraResetRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>通知三维控件恢复到当前自定义视角。</summary>
    public void RequestSavedCameraRestore() => SavedCameraRestoreRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>三维视口实时配置选项快照。</summary>
    [ObservableProperty] public partial RobotViewerOptions Options { get; private set; } = null!;

    /// <summary>经通信“焊接开关”门控后的实时焊接有效状态。</summary>
    public bool WeldActive
    {
        get => _weldActive;
        set
        {
            if (SetProperty(ref _weldActive, value))
                Options = _simulation.ToViewerOptions(value);
        }
    }

    /// <summary>提交当前装配搭配并触发增量刷新；无装配变化时返回 false。</summary>
    public bool CommitAssembly()
    {
        RobotViewerOptions target = _simulation.ToViewerOptions(WeldActive);
        Options = target;
        if (_loadOptions.HasSameAssembly(target))
            return false;
        if (_loadOptions.Robot != target.Robot)
            _homeJoints = LoadHomeJoints(target.Robot);
        _loadOptions = target;
        OnPropertyChanged(nameof(LoadOptions));
        AssemblyCommitRequested?.Invoke(this, target);
        return true;
    }

    /// <summary>解除对配置变更事件的订阅。</summary>
    public void Detach()
    {
        if (_simulation is INotifyPropertyChanged notify)
            notify.PropertyChanged -= OnSimulationChanged;
    }

    /// <summary>当前有效 J1～J6 目标关节角度（度）。</summary>
    public double[] Joints { get => _joints; set => SetJoints(value); }

    IReadOnlyList<double>? IRobotViewerModel.Joints => Joints;

    /// <summary>从任意线程推送完整的有限六轴目标角度。</summary>
    public void SetJoints(IReadOnlyList<double> degrees)
    {
        if (degrees is null || degrees.Count < 6)
            return;
        double[] angles = [degrees[0], degrees[1], degrees[2], degrees[3], degrees[4], degrees[5]];
        if (Array.TrueForAll(angles, double.IsFinite))
            Publish(angles);
    }

    /// <summary>将关节角重置为当前机器人的初始位姿。</summary>
    public void ResetJointsToHome() => Publish((double[])_homeJoints.Clone());

    /// <summary>模型加载状态提示文本。</summary>
    [ObservableProperty] public partial string StatusMessage { get; set; } = string.Empty;

    /// <summary>配置属性变化时刷新控件参数快照。</summary>
    private void OnSimulationChanged(object? sender, PropertyChangedEventArgs e) => Options = _simulation.ToViewerOptions(WeldActive);

    /// <summary>比较并发布变化的关节数组。</summary>
    private void Publish(double[] joints)
    {
        bool changed;
        lock (_jointSync)
        {
            changed = _joints.Length != 6 || !_joints.AsSpan().SequenceEqual(joints);
            if (changed)
                _joints = joints;
        }
        if (changed)
            OnPropertyChanged(nameof(Joints));
    }

    /// <summary>加载内置机器人初始关节角。</summary>
    private static double[] LoadHomeJoints(RobotModelKind model)
    {
        try { return [.. RobotConfigurationStore.LoadBuiltIn(ModelCatalog.GetId(model)).Joints.Select(static j => j.HomeAngle)]; }
        catch { return [0, 0, 0, 0, 0, 0]; }
    }
}
