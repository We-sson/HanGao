using System.Windows.Input;
using RobotSimulator.Models;

namespace Robot_Info_Mes.ViewModel;

/// <summary>客户端三维数字仿真模型、工装偏移、二级菜单分组、应用与保存功能对象。</summary>
public sealed partial class SimulationFeature : ObservableObject
{
    private readonly File_Int_Model _configuration;
    private readonly MonitorFeature _monitor;
    private readonly Action _onRobotModelCommitted;
    private readonly Action<File_Int_Model> _saveConfiguration;
    private readonly RelayCommand _restoreSavedCameraViewCommand;
    private CameraViewState? _persistedCameraView;

    /// <summary>初始化仿真参数分类清单、工装偏移项、品牌匹配校验及应用/保存命令。</summary>
    public SimulationFeature(File_Int_Model configuration, MonitorFeature monitor, Action onRobotModelCommitted, Action<File_Int_Model>? saveConfiguration = null)
    {
        (_configuration, _monitor, _onRobotModelCommitted, _saveConfiguration) = (configuration, monitor, onRobotModelCommitted, saveConfiguration ?? File_Xml_Model.Save_Xml);
        Toggles = [ToggleSettingField.Bind(Config, nameof(Config.Show_Base_Axes), "基坐标"), ToggleSettingField.Bind(Config, nameof(Config.Show_Flange_Axes), "法兰"), ToggleSettingField.Bind(Config, nameof(Config.Show_Tcp_Axes), "TCP"), ToggleSettingField.Bind(Config, nameof(Config.Show_Weld_Beam), "焊接光"), ToggleSettingField.Bind(Config, nameof(Config.Show_Weld_Trail), "焊接痕迹")];
        WorkOffsetSliders =
        [
            SliderSettingField.Bind(Config, nameof(Config.Work_Offset_X), "X 偏移", "mm", -5000, 5000, 0.1, "{0:F1}"),
            SliderSettingField.Bind(Config, nameof(Config.Work_Offset_Y), "Y 偏移", "mm", -5000, 5000, 0.1, "{0:F1}"),
            SliderSettingField.Bind(Config, nameof(Config.Work_Offset_Z), "Z 偏移", "mm", -5000, 5000, 0.1, "{0:F1}"),
            SliderSettingField.Bind(Config, nameof(Config.Work_Offset_A), "A 旋转", "°", -180, 180, 0.1, "{0:F1}"),
            SliderSettingField.Bind(Config, nameof(Config.Work_Offset_B), "B 旋转", "°", -180, 180, 0.1, "{0:F1}"),
            SliderSettingField.Bind(Config, nameof(Config.Work_Offset_C), "C 旋转", "°", -180, 180, 0.1, "{0:F1}"),
        ];
        CameraToggles = [ToggleSettingField.Bind(Config, nameof(Config.Use_Perspective_Camera), "长焦透视")];
        CameraSliders = [SliderSettingField.Bind(Config, nameof(Config.Orbit_Speed), "自转速度", "°/s", 0, 60, 1)];
        MotionSliders =
        [
            SliderSettingField.Bind(Config, nameof(Config.Joint_Apply_Rate), "动作刷新", "Hz", 5, 60, 5),
            SliderSettingField.Bind(Config, nameof(Config.Joint_Response_Frequency), "响应频率", "Hz", 0.5, 5.0, 0.1, "{0:F1}"),
            SliderSettingField.Bind(Config, nameof(Config.Joint_Max_Speed), "最大速度", "°/s", 30, 720, 10),
            SliderSettingField.Bind(Config, nameof(Config.Joint_Max_Acceleration), "最大加速度", "°/s²", 100, 5000, 50),
        ];
        Sliders = [.. WorkOffsetSliders, .. CameraSliders, .. MotionSliders];
        _persistedCameraView = Config.Camera_View?.ToState();
        ApplyCommand = new RelayCommand(ApplySettings);
        ResetWorkOffsetCommand = new RelayCommand(ResetWorkOffset);
        SaveCommand = new RelayCommand(SaveSettings);
        CaptureCurrentCameraViewCommand = new RelayCommand(CaptureCurrentCameraView);
        _restoreSavedCameraViewCommand = new RelayCommand(RestoreSavedCameraView, () => HasSavedCameraView);
        ResetCameraViewCommand = new RelayCommand(ResetCameraView);
        Config.PropertyChanged += OnConfigPropertyChanged;
        if (_configuration.Mes_Run_Parameters is INotifyPropertyChanged runNotify) runNotify.PropertyChanged += OnRunParamsPropertyChanged;
        RefreshPendingState();
        RefreshSavedCameraState();
    }

    /// <summary>持久化的数字仿真参数配置对象。</summary>
    public DigitalSimulationConfiguration Config => _configuration.Mes_Digital_Simulation;
    /// <summary>底部三维视口控件绑定的仿真模型实例。</summary>
    [ObservableProperty] public partial Digital_Simulation? Model { get; private set; }
    /// <summary>当前激活的二级菜单索引（0..4）。</summary>
    public int SelectedSectionIndex { get; set => SetProperty(ref field, Math.Clamp(value, 0, 4)); }
    /// <summary>当前是否已设置有效的自定义三维视角。</summary>
    [ObservableProperty] public partial bool HasSavedCameraView { get; private set; }
    /// <summary>当前内存视角与已保存配置相比是否有未保存改动。</summary>
    [ObservableProperty] public partial bool HasUnsavedCameraViewChanges { get; private set; }
    /// <summary>导航栏相机视角状态圆点可见标记。</summary>
    [ObservableProperty] public partial bool HasCameraViewIndicator { get; private set; }
    /// <summary>相机视角状态指示键（Unsaved / Saved / Default）。</summary>
    public string CameraStatusState => HasUnsavedCameraViewChanges ? "Unsaved" : HasSavedCameraView ? "Saved" : "Default";
    /// <summary>相机视角状态卡片标题文本。</summary>
    [ObservableProperty] public partial string SavedCameraStatusText { get; private set; } = string.Empty;
    /// <summary>相机视角状态卡片详情文本。</summary>
    [ObservableProperty] public partial string SavedCameraDetailText { get; private set; } = string.Empty;
    /// <summary>仿真模型品牌与通讯协议冲突提醒文本。</summary>
    [ObservableProperty] public partial string ProtocolMismatchWarning { get; private set; } = string.Empty;
    /// <summary>是否存在通讯协议与仿真机器人品牌冲突。</summary>
    [ObservableProperty] public partial bool HasProtocolMismatchWarning { get; private set; }
    /// <summary>是否存在尚未应用或保存的模型组合/工装偏移改动。</summary>
    [ObservableProperty] public partial bool HasPendingModelChanges { get; private set; }
    /// <summary>工装偏移量中是否存在非零项。</summary>
    [ObservableProperty] public partial bool HasNonZeroWorkOffset { get; private set; }
    /// <summary>画面显示开关集合。</summary>
    public IReadOnlyList<ToggleSettingField> Toggles { get; }
    /// <summary>工装偏移滑块集合。</summary>
    public IReadOnlyList<SliderSettingField> WorkOffsetSliders { get; }
    /// <summary>相机投影开关集合。</summary>
    public IReadOnlyList<ToggleSettingField> CameraToggles { get; }
    /// <summary>相机速度滑块集合。</summary>
    public IReadOnlyList<SliderSettingField> CameraSliders { get; }
    /// <summary>关节跟随参数滑块集合。</summary>
    public IReadOnlyList<SliderSettingField> MotionSliders { get; }
    /// <summary>全部数值滑块集合。</summary>
    public IReadOnlyList<SliderSettingField> Sliders { get; }
    /// <summary>立即向三维模型应用装配组合与工装偏移（不落盘）。</summary>
    public ICommand ApplyCommand { get; }
    /// <summary>清零内存工装偏移量。</summary>
    public ICommand ResetWorkOffsetCommand { get; }
    /// <summary>保存全部仿真参数并提交待生效的模型改动。</summary>
    public ICommand SaveCommand { get; }
    /// <summary>采集当前三维视角位置与缩放数据到内存配置。</summary>
    public ICommand CaptureCurrentCameraViewCommand { get; }
    /// <summary>将三维视口恢复到当前已设置的自定义视角。</summary>
    public ICommand RestoreSavedCameraViewCommand => _restoreSavedCameraViewCommand;
    /// <summary>切回默认自动适配视角并清零自定义视角缓存。</summary>
    public ICommand ResetCameraViewCommand { get; }

    /// <summary>创建三维仿真模型并执行首次协议匹配检查。</summary>
    public void Initialize()
    {
        if (Model is not null) Model.PropertyChanged -= OnModelPropertyChanged;
        var model = new Digital_Simulation(Config);
        model.PropertyChanged += OnModelPropertyChanged;
        Model = model;
        RefreshProtocolMismatchWarning(true);
        RefreshPendingState();
    }

    /// <summary>解除三维仿真模型事件订阅。</summary>
    public void Detach()
    {
        if (Model is null) return;
        Model.PropertyChanged -= OnModelPropertyChanged;
        Model.Detach();
    }

    /// <summary>同步受“焊接开关”门控后的实时焊接有效状态。</summary>
    public void SetWeldActive(bool active) { if (Model is not null) Model.WeldActive = active; }

    /// <summary>推送最新六轴目标角度到三维控件。</summary>
    public void SetJoints(IReadOnlyList<double> degrees) => Model?.SetJoints(degrees);

    /// <summary>校验通讯协议与当前三维仿真模型所属品牌是否一致，冲突时返回提醒文本。</summary>
    public string? GetProtocolMismatchWarning()
    {
        Socket_Robot_Protocols_Enum protocol = _configuration.Mes_Run_Parameters.Socket_Robot_Model;
        if (protocol == Socket_Robot_Protocols_Enum.通用) return null;
        RobotModelKind model = Config.Robot_Model;
        string modelBrand = RobotModelCatalog.GetBrand(model), protoBrand = protocol == Socket_Robot_Protocols_Enum.川崎 ? "Kawasaki" : protocol.ToString();
        return string.Equals(modelBrand, protoBrand, StringComparison.OrdinalIgnoreCase) ? null
            : $"提示：当前通讯协议为 {protocol}，但三维仿真模型 {model} 属于 {modelBrand} 品牌，请检查通信设置或仿真设置是否选择错误。";
    }

    /// <summary>刷新品牌冲突提醒并在需要时写入日志。</summary>
    public void RefreshProtocolMismatchWarning(bool logWarning)
    {
        ProtocolMismatchWarning = GetProtocolMismatchWarning() ?? string.Empty;
        HasProtocolMismatchWarning = ProtocolMismatchWarning.Length > 0;
        if (logWarning && HasProtocolMismatchWarning) _monitor.AddLog(ProtocolMismatchWarning);
    }

    /// <summary>应用当前装配与工装偏移到视口而不写入磁盘。</summary>
    private void ApplySettings() => RunLogged("应用仿真模型与工装偏移失败！原因：", () =>
    {
        RefreshProtocolMismatchWarning(true);
        _monitor.AddLog(CommitPendingModelChanges() ? "仿真模型与工装偏移已应用（未保存到本地配置）。" : "当前三维模型与工装偏移无待应用变更（未保存到本地配置）。");
    });

    /// <summary>将内存中全部工装偏移量清零。</summary>
    private void ResetWorkOffset()
    {
        Config.Work_Offset_X = Config.Work_Offset_Y = Config.Work_Offset_Z = Config.Work_Offset_A = Config.Work_Offset_B = Config.Work_Offset_C = 0;
        RefreshPendingState();
    }

    /// <summary>保存全部配置并同步提交模型或工装偏移变更。</summary>
    private void SaveSettings() => RunLogged("保存仿真参数失败！原因：", () =>
    {
        _saveConfiguration(_configuration);
        _persistedCameraView = Config.Camera_View?.ToState();
        RefreshSavedCameraState();
        RefreshProtocolMismatchWarning(true);
        _monitor.AddLog(CommitPendingModelChanges() ? "仿真模型、工装偏移与全部参数已保存并生效。" : "仿真参数已全部保存并生效。");
    });

    /// <summary>提交装配与工装偏移改动到三维视口模型。</summary>
    private bool CommitPendingModelChanges()
    {
        if (Model is not { } current || current.LoadOptions.HasSameAssembly(Config.ToViewerOptions(current.WeldActive)))
        {
            RefreshPendingState();
            return false;
        }
        if (current.LoadOptions.Robot != Config.Robot_Model) _onRobotModelCommitted();
        bool committed = current.CommitAssembly();
        RefreshPendingState();
        return committed;
    }

    /// <summary>采集当前三维视口相机参数写入内存配置。</summary>
    private void CaptureCurrentCameraView() => RunLogged("获取当前三维视角失败！原因：", () =>
    {
        if (Model?.CaptureCameraView() is not { } captured || !captured.IsValid())
        {
            _monitor.AddLog("当前三维视口尚未就绪，请先切到三维仿真页等待模型加载后再获取视角。");
            return;
        }
        Config.Camera_View = SavedCameraViewConfiguration.FromState(captured);
        RefreshSavedCameraState();
        _monitor.AddLog("已获取当前三维视角数据（点击右下角“保存参数”写入本地配置）。");
    });

    /// <summary>将三维视口定位到已设置的自定义视角。</summary>
    private void RestoreSavedCameraView() => RunLogged("恢复已设视角失败！原因：", () =>
    {
        if (Config.Camera_View?.ToState() is null) return;
        Model?.RequestSavedCameraRestore();
        _monitor.AddLog("已恢复到当前设置的自定义视角。");
    });

    /// <summary>清空内存自定义视角并切回自动适配默认视角。</summary>
    private void ResetCameraView() => RunLogged("重置默认视角失败！原因：", () =>
    {
        Config.Camera_View = null;
        Model?.RequestDefaultCameraReset();
        RefreshSavedCameraState();
        _monitor.AddLog("已切换为自动适配默认视角（点击右下角“保存参数”写入本地配置）。");
    });

    /// <summary>执行仿真操作并在异常时记录统一错误日志。</summary>
    private void RunLogged(string failPrefix, Action action)
    {
        try { action(); }
        catch (Exception ex) { _monitor.AddLog(failPrefix + ex.Message); }
    }

    /// <summary>刷新待应用变更与工装非零标记。</summary>
    private void RefreshPendingState()
    {
        HasNonZeroWorkOffset = Config.Work_Offset_X != 0 || Config.Work_Offset_Y != 0 || Config.Work_Offset_Z != 0 || Config.Work_Offset_A != 0 || Config.Work_Offset_B != 0 || Config.Work_Offset_C != 0;
        HasPendingModelChanges = Model is { } m && !m.LoadOptions.HasSameAssembly(Config.ToViewerOptions(m.WeldActive));
    }

    /// <summary>同步自定义视角状态提示与命令可执行状态。</summary>
    private void RefreshSavedCameraState()
    {
        CameraViewState? cur = Config.Camera_View?.ToState();
        HasSavedCameraView = cur is not null;
        HasUnsavedCameraViewChanges = cur != _persistedCameraView;
        HasCameraViewIndicator = HasSavedCameraView || HasUnsavedCameraViewChanges;
        OnPropertyChanged(nameof(CameraStatusState));
        SavedCameraStatusText = cur is not null
            ? (HasUnsavedCameraViewChanges ? "已获取当前视角（未保存，点击“保存参数”写入配置）" : "已保存自定义视角（重启后自动保持）")
            : (HasUnsavedCameraViewChanges ? "已切换为自动适配默认视角（未保存，点击“保存参数”写入配置）" : "当前使用自动适配默认视角");
        SavedCameraDetailText = cur is not null
            ? $"缩放尺度 {cur.Scale:F0}  ·  焦点 ({cur.CenterX:F0}, {cur.CenterY:F0}, {cur.CenterZ:F0})"
            : "可在三维画布中拖拽旋转、右键平移、滚轮缩放后点击“获取当前视角”";
        _restoreSavedCameraViewCommand.NotifyCanExecuteChanged();
    }

    /// <summary>响应仿真配置属性变化以刷新冲突警告与状态。</summary>
    private void OnConfigPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == nameof(Config.Robot_Model)) RefreshProtocolMismatchWarning(false);
        if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == nameof(Config.Camera_View)) RefreshSavedCameraState();
        RefreshPendingState();
    }

    /// <summary>响应三维视口已加载快照变更以刷新待应用标记。</summary>
    private void OnModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName is nameof(Digital_Simulation.LoadOptions) or nameof(Digital_Simulation.Options)) RefreshPendingState();
    }

    /// <summary>响应通讯协议变更以刷新品牌一致性提示。</summary>
    private void OnRunParamsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == nameof(Mes_Run_Parameters_Model.Socket_Robot_Model)) RefreshProtocolMismatchWarning(false);
    }
}
