using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RobotSimulator.Models;
using RobotSimulator.Services;

namespace RobotSimulator.ViewModels;

/// <summary>主窗口机器人加载与场景生命周期协调器；视口、Tool、工装和示例动作各归属独立功能属性。</summary>
public sealed class MainViewModel : ObservableObject, ISimulatorCoordinator
{
    /// <summary>三维操作接口，保持 ViewModel 与控件分离。</summary>
    private readonly IRobotSceneService _sceneService;

    private RobotModelDefinition _currentRobot;
    private IReadOnlyList<RobotJointState> _jointStates = [];
    private bool _viewerReady;
    private bool _isClosing;
    private bool _closePending;

    /// <summary>接收三个独立资源库，初始化各功能模块并连接机器人及窗口命令。</summary>
    public MainViewModel(
        IReadOnlyList<RobotModelDefinition> robotModels,
        IReadOnlyList<ToolModelDefinition> toolModels,
        IReadOnlyList<WorkModelDefinition> workModels,
        IRobotSceneService sceneService)
    {
        if (robotModels.Count == 0)
        {
            throw new ArgumentException("至少需要一个机器人型号。", nameof(robotModels));
        }

        RobotModels = robotModels;
        _sceneService = sceneService;
        _currentRobot = robotModels[0];
        SelectedRobot = _currentRobot;
        StatusMessage = "正在初始化三维视图…";
        LoadingMessage = "正在准备机器人模型…";

        Viewport = new ViewportControlFeature(_sceneService, this);
        Tool = new ToolAttachmentFeature(toolModels, _sceneService, this);
        Work = new WorkAttachmentFeature(workModels, _sceneService, this);
        ExampleMotion = new ExampleMotionFeature(_sceneService, this);
        RenderTuning = new RenderTuningFeature(_sceneService, this, EnsureRealisticQuality);

        LoadRobotConfiguration();

        ViewerReadyCommand = new AsyncRelayCommand(InitializeSceneAsync);
        SelectRobotCommand = new AsyncRelayCommand<RobotModelDefinition>(SelectRobotAsync);
        ResetCommand = new RelayCommand(Reset);
        ClosingCommand = new RelayCommand<CancelEventArgs>(OnClosing);
        OpenRobotSetupCommand = new RelayCommand(OpenRobotSetup);
    }

    /// <summary>请求视图显示错误，参数为详细内容和标题。</summary>
    public event Action<string, string>? ErrorOccurred;

    /// <summary>加载结束后请求视图继续关闭。</summary>
    public event Action? CloseRequested;

    /// <summary>请求视图打开开发用机器人配置向导对话框。</summary>
    public event Action? RobotSetupRequested;

    /// <summary>三维视口坐标显示、画质档位、视角预设与自转功能。</summary>
    public ViewportControlFeature Viewport { get; }

    /// <summary>末端 Tool 切换、重载、TCP 编辑与保存功能。</summary>
    public ToolAttachmentFeature Tool { get; }

    /// <summary>工装切换、重载、基坐标位姿编辑与保存功能。</summary>
    public WorkAttachmentFeature Work { get; }

    /// <summary>多点示例运动播放、速度平滑参数调优功能。</summary>
    public ExampleMotionFeature ExampleMotion { get; }

    /// <summary>写实机械（PBR）多组光源、表面反射、粗糙度与曝光实时微调功能。</summary>
    public RenderTuningFeature RenderTuning { get; }

    /// <summary>机器人下拉框的数据源，只包含内置固定参数。</summary>
    public IReadOnlyList<RobotModelDefinition> RobotModels { get; }

    /// <summary>机器人下拉框选中项，实际加载通过选择命令触发。</summary>
    public RobotModelDefinition? SelectedRobot
    {
        get => field;
        set => SetProperty(ref field, value);
    }

    /// <summary>内置机器人名称。</summary>
    public string ModelName => _currentRobot.Configuration.ModelName;

    /// <summary>窗口标题，不包含可编辑的机器人配置入口。</summary>
    public string WindowTitle => $"{ModelName} · 机器人运动仿真";

    /// <summary>六轴运行状态集合，外部只能读取集合。</summary>
    public IReadOnlyList<JointViewModel> Joints
    {
        get => field;
        private set => SetProperty(ref field, value);
    } = [];

    /// <summary>底部操作状态文字。</summary>
    public string StatusMessage
    {
        get => field;
        set => SetProperty(ref field, value);
    } = string.Empty;

    /// <summary>当前后台读取步骤。</summary>
    public string LoadingMessage
    {
        get => field;
        set => SetProperty(ref field, value);
    } = string.Empty;

    /// <summary>当前读取阶段的进度，取值 0～100。</summary>
    public double LoadProgress
    {
        get => field;
        set => SetProperty(ref field, value);
    }

    /// <summary>加载机器人、Tool 或工装时为 true，统一禁止重复操作。</summary>
    public bool IsBusy
    {
        get => field;
        private set
        {
            if (SetProperty(ref field, value))
            {
                NotifyAvailability();
            }
        }
    }

    /// <summary>机器人已加载；附件加载失败时仍可操作机器人或重新选择附件。</summary>
    public bool IsLoaded
    {
        get => field;
        private set
        {
            if (SetProperty(ref field, value))
            {
                NotifyAvailability();
            }
        }
    }

    /// <summary>加载期间显示浮层和进度，重新载入附件时也有反馈。</summary>
    public bool ShowLoadingOverlay => IsBusy;

    /// <summary>渲染器已就绪且不处于加载和关闭流程时允许选择机器人。</summary>
    public bool CanSelectRobot => _viewerReady && !IsBusy && !_closePending && !_isClosing;

    /// <summary>当前允许控制关节、复位或播放动作。</summary>
    public bool CanOperate => IsLoaded && CanSelectRobot;

    /// <summary>是否在界面显示开发阶段机器人配置向导入口。</summary>
    public bool IsDeveloperToolsAvailable =>
#if DEBUG
        true;
#else
        false;
#endif

    /// <summary>渲染器就绪后启动第一次加载。</summary>
    public IAsyncRelayCommand ViewerReadyCommand { get; }

    /// <summary>选择机器人，只更换机器人参数与六轴，保留当前 Tool 与工装配置。</summary>
    public IAsyncRelayCommand<RobotModelDefinition> SelectRobotCommand { get; }

    /// <summary>将六轴恢复到内置初始角度。</summary>
    public IRelayCommand ResetCommand { get; }

    /// <summary>接收窗口关闭事件参数，协调原生资源安全释放。</summary>
    public IRelayCommand<CancelEventArgs> ClosingCommand { get; }

    /// <summary>打开开发用机器人配置向导前先暂停示例动作。</summary>
    public IRelayCommand OpenRobotSetupCommand { get; }

    bool ISimulatorCoordinator.IsViewerReady => _viewerReady;

    bool ISimulatorCoordinator.IsClosing => _isClosing;

    IReadOnlyList<RobotJointState> ISimulatorCoordinator.JointStates => _jointStates;

    Task ISimulatorCoordinator.RunBusyAsync(Func<Task> loadAndAssign, Action postUpdate)
        => RunBusyAsync(loadAndAssign, postUpdate);

    IProgress<RobotLoadProgress> ISimulatorCoordinator.CreateProgress() => CreateProgress();

    void ISimulatorCoordinator.SetStatusMessage(string message) => StatusMessage = message;

    void ISimulatorCoordinator.ReportError(Exception exception, string title) => ReportError(exception, title);

    void ISimulatorCoordinator.SyncCoordinateVisibility() => Viewport.ApplyCoordinateVisibility();

    /// <summary>切换机器人时重新创建六轴状态，固定参数仍取自内置配置。</summary>
    private void LoadRobotConfiguration()
    {
        var joints = _currentRobot.Configuration.Joints
            .Select((joint, index) => new JointViewModel(index, joint))
            .ToArray();
        _jointStates = joints.Select(joint => joint.State).ToArray();
        Joints = joints;
        BindJointEvents();
        OnPropertyChanged(nameof(ModelName));
        OnPropertyChanged(nameof(WindowTitle));
    }

    /// <summary>控件首次就绪后初始化视口并加载首个机器人、Tool 与工装。</summary>
    private async Task InitializeSceneAsync()
    {
        if (_viewerReady || _isClosing)
        {
            return;
        }

        try
        {
            _sceneService.InitializeViewport();
            _viewerReady = true;
            Viewport.ApplyRenderQualityIfReady();
            Viewport.ApplyCameraProjectionIfReady();
            RenderTuning.ApplyParametersIfReady();
            NotifyAvailability();
            await LoadSceneAsync();
        }
        catch (Exception exception)
        {
            ReportError(exception, "三维视图初始化失败");
        }
    }

    /// <summary>首次安装全部选择项，后续只替换机器人；加载失败保留当前场景与参数。</summary>
    private async Task LoadSceneAsync(RobotModelDefinition? target = null)
    {
        if (IsBusy || _isClosing || !_viewerReady)
        {
            return;
        }

        ExampleMotion.Stop();
        IsBusy = true;
        target ??= _currentRobot;
        var installAttachments = !IsLoaded;
        var robotReady = IsLoaded;
        try
        {
            await _sceneService.LoadRobotAsync(target.Configuration, target.Id, CreateProgress());
            UnbindJointEvents();
            _currentRobot = target;
            SelectedRobot = target;
            LoadRobotConfiguration();
            robotReady = true;
            _sceneService.ApplyAll(_jointStates);

            var installationFailed = false;
            if (installAttachments)
            {
                Tool.ResetStatus();
                Work.ResetStatus();
                var toolOk = await Tool.InitializeInSceneAsync();
                var workOk = await Work.InitializeInSceneAsync();
                installationFailed = !toolOk || !workOk;
            }

            if (!installationFailed)
            {
                StatusMessage = installAttachments
                    ? "机器人及所选 Tool、工装已加载；工装固定于机器人基坐标。"
                    : "机器人已切换，Tool 与工装复用现有模型，相机视角保持不变。";
            }

            // 首次安装完成后即使部分附件加载失败，只要机器人主体就绪也统一对准等轴测并启动相机环绕。
            if (installAttachments)
            {
                _sceneService.SetView(RobotView.Isometric);
                Viewport.ApplyOrbit();
            }
        }
        catch (Exception exception)
        {
            SelectedRobot = _currentRobot;
            ReportError(exception, "模型载入失败");
        }
        finally
        {
            IsLoaded = robotReady;
            IsBusy = false;
            Tool.ApplyPose();
            Work.ApplyPose();
            Viewport.ApplyCoordinateVisibility();
            CompletePendingClose();
        }
    }

    /// <summary>响应机器人选择变化，工具与工装选择和位姿保持不变。</summary>
    private async Task SelectRobotAsync(RobotModelDefinition? selected)
    {
        if (selected is null || selected.Id == _currentRobot.Id || !_viewerReady || _isClosing)
        {
            return;
        }

        if (IsBusy)
        {
            SelectedRobot = _currentRobot;
            return;
        }

        await LoadSceneAsync(selected);
    }

    /// <summary>包裹异步附件装配流程，统一暂停示例动画、管理忙碌态并处理延迟关闭。</summary>
    private async Task RunBusyAsync(Func<Task> loadAndAssign, Action postUpdate)
    {
        ExampleMotion.Stop();
        IsBusy = true;
        try
        {
            await loadAndAssign();
        }
        finally
        {
            IsBusy = false;
            postUpdate();
            CompletePendingClose();
        }
    }

    /// <summary>在 UI 线程创建进度对象，后台回调自动回到界面线程更新属性。</summary>
    private IProgress<RobotLoadProgress> CreateProgress() => new Progress<RobotLoadProgress>(state =>
    {
        LoadProgress = state.Percent;
        LoadingMessage = state.Message;
        StatusMessage = state.Message;
        AppLog.Write(state.Message);
    });

    /// <summary>统一通知选择、运动和附件编辑控件的可用状态。</summary>
    private void NotifyAvailability()
    {
        OnPropertyChanged(nameof(CanSelectRobot));
        OnPropertyChanged(nameof(CanOperate));
        OnPropertyChanged(nameof(ShowLoadingOverlay));
        Tool.NotifyAvailability();
        Work.NotifyAvailability();
    }

    /// <summary>后台读取完成后继续处理此前延迟的关闭请求。</summary>
    private void CompletePendingClose()
    {
        if (_closePending)
        {
            CloseRequested?.Invoke();
        }
    }

    /// <summary>响应单个关节角度变化；批量更新期间由调用方统一刷新，避免重复绘制。</summary>
    private void Joint_StateChanged(object? sender, EventArgs e)
    {
        if (sender is JointViewModel joint && CanOperate)
        {
            _sceneService.ApplyJoint(joint.State);
            StatusMessage = $"{joint.ControllerAxis}（{joint.Name}）= {joint.Angle:F1}°";
        }
    }

    /// <summary>停止示例动作，将全部关节恢复到配置的初始角度后统一刷新场景。</summary>
    private void Reset()
    {
        if (!CanOperate)
        {
            return;
        }

        ExampleMotion.Stop();
        _sceneService.ClearWeldTrail();
        foreach (var joint in Joints)
        {
            if (!joint.State.Angle.Equals(joint.HomeAngle))
            {
                joint.State.Angle = joint.HomeAngle;
                joint.NotifyAngleChanged();
            }
        }
        _sceneService.ApplyAll(_jointStates);
        StatusMessage = "机器人已回到配置初始位。";
    }

    /// <summary>在演示端微调写实光影参数时自动切到写实机械档，保证用户拖动滑块立即看到画面变化。</summary>
    private void EnsureRealisticQuality()
    {
        if (Viewport.RenderQuality != RenderQuality.Realistic)
        {
            Viewport.RenderQuality = RenderQuality.Realistic;
        }
    }

    /// <summary>打开机器人配置向导前停止正在播放的示例动作。</summary>
    private void OpenRobotSetup()
    {
        ExampleMotion.Stop();
        RobotSetupRequested?.Invoke();
    }

    /// <summary>处理关闭请求：加载中先取消本次关闭；空闲时停止动画、解除事件并释放场景。</summary>
    private void OnClosing(CancelEventArgs? e)
    {
        if (e is null)
        {
            return;
        }

        if (IsBusy)
        {
            e.Cancel = true;
            _closePending = true;
            ExampleMotion.Stop();
            NotifyAvailability();
            StatusMessage = "正在完成后台模型读取，随后安全关闭…";
            return;
        }

        _isClosing = true;
        ExampleMotion.Stop();
        UnbindJointEvents();
        _sceneService.Dispose();
    }

    /// <summary>订阅当前六轴的变化通知，让滑块和校准表的修改同步到模型。</summary>
    private void BindJointEvents()
    {
        foreach (var joint in Joints)
        {
            joint.StateChanged += Joint_StateChanged;
        }
    }

    /// <summary>切换、重载或关闭前解除旧六轴事件，避免旧对象继续触发场景更新。</summary>
    private void UnbindJointEvents()
    {
        foreach (var joint in Joints)
        {
            joint.StateChanged -= Joint_StateChanged;
        }
    }

    /// <summary>状态栏显示简短原因，日志保留完整异常，并请求视图弹出错误提示。</summary>
    private void ReportError(Exception exception, string title)
    {
        StatusMessage = $"{title}：{exception.Message}";
        AppLog.Write($"{title}：{exception}");
        ErrorOccurred?.Invoke(exception.ToString(), title);
    }
}
