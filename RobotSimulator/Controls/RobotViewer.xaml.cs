using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Macad.Interaction.Panels;
using RobotSimulator.Models;
using RobotSimulator.Services;
using UserControl = System.Windows.Controls.UserControl;

namespace RobotSimulator.Controls;

/// <summary>固定机器人、Tool 和工装组合的只读三维显示控件；宿主只需绑定一个 Model。</summary>
public partial class RobotViewer : UserControl, IDisposable
{
    /// <summary>串行化通信线程的角度写入和 UI 线程的取帧。</summary>
    private readonly object _updateSync = new();
    /// <summary>最新待应用角度，避免高频通信时堆积多帧。</summary>
    private readonly double[] _pendingAngles = new double[6];
    /// <summary>加载前哪些轴已收到输入，未收到的轴仍使用各自初始角。</summary>
    private readonly bool[] _pendingAxes = new bool[6];
    /// <summary>场景创建入口，复用场景接口以验证加载失败与通信时序。</summary>
    private readonly Func<ViewportPanel, IRobotSceneService> _sceneFactory;
    /// <summary>通知源的普通引用，通信回调不读取 WPF 依赖属性。</summary>
    private volatile IRobotViewerModel? _boundModel;
    /// <summary>视口浮层状态对象；独立于 ViewportPanel 默认 DataContext，统一在 UI 线程刷新。</summary>
    private readonly SimulationOverlayState _overlayState = new();
    private const double OverlayJointRefreshIntervalSeconds = 0.15;
    private long _lastOverlayRefreshTimestamp;
    /// <summary>进入可视树后开始加载场景。</summary>
    private readonly TaskCompletionSource<bool> _viewerReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>宿主窗口关闭时释放场景，标签页临时卸载时保留场景。</summary>
    private Window? _ownerWindow;
    /// <summary>当前场景服务；释放后置空，阻止继续访问原生视口。</summary>
    private IRobotSceneService? _scene;
    /// <summary>缩放全览命令内部实现；加载状态或释放状态变化时刷新可执行性。</summary>
    private readonly DelegateCommand _zoomAllCommand;
    /// <summary>正在进行的加载任务，公开加载与自动加载共用同一任务。</summary>
    private Task? _loadTask;
    /// <summary>与场景六轴顺序一致的关节状态。</summary>
    private IReadOnlyList<RobotJointState> _joints = [];
    /// <summary>是否有尚未应用到场景的角度。</summary>
    private bool _hasPendingAngles;
    /// <summary>是否已经排入一次 UI 队列，避免同一帧重复排队。</summary>
    private bool _updateQueued;
    /// <summary>视口隐藏期间只记录最新角度，不排界面更新。</summary>
    private bool _updatesSuspended;
    /// <summary>六轴显示平滑器（当前角度与角速度）。</summary>
    private readonly JointMotionSmoother _smoother = new();
    /// <summary>是否已经完成第一次角度应用；首次加载直接贴合目标。</summary>
    private bool _hasAppliedAngles;
    /// <summary>是否正在订阅渲染帧进行平滑。</summary>
    private bool _smoothing;
    /// <summary>上一渲染帧时间；null 表示下一帧只记录时间。</summary>
    private TimeSpan? _lastRenderTime;
    /// <summary>最近一次把角度写入三维场景的渲染时间。</summary>
    private TimeSpan _lastApplyTime;
    /// <summary>到达目标的容差，单位度。</summary>
    public double JointPositionToleranceDegrees { get; set; } = JointMotion.DefaultToleranceDegrees;
    /// <summary>是否已按 Model.Options 完成加载。</summary>
    private bool _loaded;
    /// <summary>是否正在加载，防止重复触发。</summary>
    private bool _loading;
    /// <summary>加载期间收到新参数；当前加载结束后立即重建。</summary>
    private bool _reloadPending;
    /// <summary>当前进行中的加载所用参数，用于识别加载期间参数是否被替换。</summary>
    private RobotViewerOptions? _loadingOptions;
    /// <summary>最近一次已装配到场景中的参数，供增量提交比对哪些部件发生变化。</summary>
    private RobotViewerOptions? _loadedOptions;
    /// <summary>释放标记，阻止加载或更新继续访问已销毁的控件。</summary>
    private bool _disposed;
    /// <summary>是否已执行过首次相机初始化；避免重复改写用户或持久化视角。</summary>
    private bool _cameraInitialized;
    /// <summary>最近一次同步给场景的自定义相机视角快照。</summary>
    private CameraViewState? _appliedCameraView;
    /// <summary>最近一次应用的相机环绕参数；仅这些参数变化时才重置相机。</summary>
    private (double Speed, double Start, double Elevation)? _appliedOrbit;

    // 生命周期与初始化

    /// <summary>创建视口并连接加载和可见性事件。</summary>
    public RobotViewer() : this(view => new RobotSceneService(view)) { }

    /// <summary>以指定场景创建器构造控件，供加载与线程回归测试使用。</summary>
    internal RobotViewer(Func<ViewportPanel, IRobotSceneService> sceneFactory)
    {
        _sceneFactory = sceneFactory;
        _zoomAllCommand = new DelegateCommand(() => _scene?.ZoomAll(), () => _loaded && !_disposed);
        // ViewportPanel 依赖 Macad 全局交互上下文，必须在 XAML 创建视口之前准备好。
        MacadViewportBootstrap.EnsureContext();
        InitializeComponent();
        AttachOverlayDataContext();
        SyncHostOverlay();
        RefreshOverlayState();
        // 面板延后到控件加载完成再挂回，避免宿主窗口首次 Show 期间建原生视口。
        DeferredViewportHost.Defer(this, (Grid)Content, RenderView, () => _disposed);
        Loaded += OnControlLoaded;
        Unloaded += OnControlUnloaded;
        IsVisibleChanged += OnControlVisibilityChanged;
        DataContextChanged += OnControlDataContextChanged;
        RenderView.Loaded += OnViewportLoaded;
        RenderView.Unloaded += OnViewportUnloaded;
        RenderView.IsVisibleChanged += OnViewportVisibilityChanged;
    }

    /// <summary>控件进入可视树后关联宿主窗口关闭事件并同步视口可见性。</summary>
    private void OnControlLoaded(object sender, RoutedEventArgs e)
    {
        AttachOwnerWindow();
        UpdateViewportVisibility();
    }

    /// <summary>控件从可视树卸载时折叠内部视口与浮层。</summary>
    private void OnControlUnloaded(object sender, RoutedEventArgs e) => UpdateViewportVisibility();

    /// <summary>控件自身可见性改变时同步折叠或恢复三维视口。</summary>
    private void OnControlVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e) => UpdateViewportVisibility();

    /// <summary>根据控件加载与可见状态切换内部 ViewportPanel 显隐并更新浮层。</summary>
    private void UpdateViewportVisibility()
    {
        if (_disposed) return;
        // 切走标签页时 TabControl 仅移除可视树不改 Visibility，显式折叠视口和浮层以免浮窗滞留在其他页面上。
        var targetVisibility = IsLoaded && IsVisible ? Visibility.Visible : Visibility.Collapsed;
        if (RenderView.Visibility != targetVisibility) RenderView.Visibility = targetVisibility;
        RefreshOverlayState();
    }

    /// <summary>订阅宿主窗口 Closing/Closed，使控件随窗口退出彻底释放原生视口。</summary>
    private void AttachOwnerWindow()
    {
        var window = Window.GetWindow(this);
        if (window is not null && _ownerWindow != window)
        {
            if (_ownerWindow is not null) _ownerWindow.Closed -= OnOwnerClosed;
            _ownerWindow = window;
            _ownerWindow.Closed += OnOwnerClosed;
        }
    }

    /// <summary>内部 ViewportPanel 就绪时通知首帧加载流程并解除暂停标志。</summary>
    private void OnViewportLoaded(object sender, RoutedEventArgs e)
    {
        AttachOwnerWindow();

        OnViewerReady();
        SetUpdatesSuspended(!RenderView.IsVisible);
    }

    /// <summary>ViewportPanel 暂时从标签页移除时暂停关节平滑以节省渲染开销。</summary>
    private void OnViewportUnloaded(object sender, RoutedEventArgs e) => SetUpdatesSuspended(true);

    /// <summary>视口可见性变化时重设画质并在恢复可见后补全挂起的关节帧。</summary>
    private void OnViewportVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (Model?.Options is { } options) ApplyRenderQuality(options.RenderQuality);
        SetUpdatesSuspended(!RenderView.IsVisible);
        RefreshOverlayState();
    }

    /// <summary>宿主窗口关闭时主动触发控件及场景释放。</summary>
    private void OnOwnerClosed(object? sender, EventArgs e) => Dispose();

    /// <summary>暂停或恢复视口隐藏期间的关节插值刷新，恢复时立即补算最新目标。</summary>
    private void SetUpdatesSuspended(bool suspended)
    {
        lock (_updateSync)
        {
            if (_updatesSuspended == suspended) return;
            _updatesSuspended = suspended;
            if (suspended && _smoothing) _hasPendingAngles = true;
        }

        if (suspended)
            StopSmoothing();
        else
            ApplyPendingAngles();
    }

    // 宿主绑定

    /// <summary>宿主数据；设置后自动加载模型并跟随 Joints/StatusMessage 变化。</summary>
    public static readonly DependencyProperty ModelProperty = DependencyProperty.Register(
        nameof(Model), typeof(IRobotViewerModel), typeof(RobotViewer),
        new PropertyMetadata(null, OnModelPropertyChanged));

    /// <summary>三维控件所需的全部宿主数据。</summary>
    public IRobotViewerModel? Model
    {
        get => (IRobotViewerModel?)GetValue(ModelProperty);
        set => SetValue(ModelProperty, value);
    }

    /// <summary>宿主注入的三维视口内悬浮 HUD 内容，由底层 AirspaceOverlay 透明承载。</summary>
    public static readonly DependencyProperty OverlayContentProperty = DependencyProperty.Register(
        nameof(OverlayContent), typeof(object), typeof(RobotViewer),
        new PropertyMetadata(null, OnOverlayContentChanged));

    /// <summary>三维视口内额外展示的宿主交互浮层。</summary>
    public object? OverlayContent
    {
        get => GetValue(OverlayContentProperty);
        set => SetValue(OverlayContentProperty, value);
    }

    /// <summary>为视口内悬浮 HUD 显式提供的数据上下文；未设置时回退到控件自身的 DataContext。</summary>
    public static readonly DependencyProperty OverlayDataContextProperty = DependencyProperty.Register(
        nameof(OverlayDataContext), typeof(object), typeof(RobotViewer),
        new PropertyMetadata(null, OnOverlayDataContextChanged));

    /// <summary>标记视口内浮层元素阻止鼠标按下与滚轮冒泡到三维视口，同时保留内部按钮点击。</summary>
    public static readonly DependencyProperty BlocksViewportInputProperty = DependencyProperty.RegisterAttached(
        "BlocksViewportInput",
        typeof(bool),
        typeof(RobotViewer),
        new PropertyMetadata(false, OnBlocksViewportInputChanged));

    private static readonly MouseButtonEventHandler BlockMouseDownHandler = (_, e) => e.Handled = true;
    private static readonly MouseWheelEventHandler BlockMouseWheelHandler = (_, e) => e.Handled = true;

    /// <summary>读取元素是否阻止三维视口鼠标手势穿透。</summary>
    public static bool GetBlocksViewportInput(DependencyObject element)
        => (bool)element.GetValue(BlocksViewportInputProperty);

    /// <summary>设置元素是否阻止三维视口鼠标手势穿透。</summary>
    public static void SetBlocksViewportInput(DependencyObject element, bool value)
        => element.SetValue(BlocksViewportInputProperty, value);

    private static void OnBlocksViewportInputChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not UIElement element) return;
        element.RemoveHandler(UIElement.MouseDownEvent, BlockMouseDownHandler);
        element.RemoveHandler(UIElement.MouseWheelEvent, BlockMouseWheelHandler);
        if (e.NewValue is true)
        {
            element.AddHandler(UIElement.MouseDownEvent, BlockMouseDownHandler);
            element.AddHandler(UIElement.MouseWheelEvent, BlockMouseWheelHandler);
        }
    }

    /// <summary>宿主浮层的数据上下文。</summary>
    public object? OverlayDataContext
    {
        get => GetValue(OverlayDataContextProperty);
        set => SetValue(OverlayDataContextProperty, value);
    }

    // 公开操作与内部测试只读视图

    /// <summary>保持当前观察方向，将完整模型居中并适配窗口；仅加载完成后可用。</summary>
    public ICommand ZoomAllCommand => _zoomAllCommand;

    /// <summary>暴露只读关节状态供宿主集成测试检查，不再依赖私有字段反射。</summary>
    internal IReadOnlyList<RobotJointState> ActiveJoints => _joints;

    /// <summary>暴露最近一次装配完成的选项快照供测试断言。</summary>
    internal RobotViewerOptions? LoadedOptions => _loadedOptions;

    /// <summary>暴露当前场景服务供视口与通信回归测试检查。</summary>
    internal IRobotSceneService? ActiveScene => _scene;

    /// <summary>当前视口是否正处于用户操作视角导致的浮层淡出状态。</summary>
    internal bool IsOverlayAdjusting => _overlayState.IsAdjusting;

    /// <summary>视口内部透明浮层根元素，供宿主集成测试验证动态内容绑定。</summary>
    internal FrameworkElement? OverlayRootElement => RenderView.OverlayContent as FrameworkElement;

    /// <summary>保持当前观察方向，将完整模型居中并适配窗口。</summary>
    public void ZoomAll() => _scene?.ZoomAll();

    /// <summary>读取当前三维相机的观察位置、焦点、上方向与缩放尺度；未就绪时返回 null。</summary>
    public CameraViewState? CaptureCameraView() => _scene?.CaptureCameraView();

    /// <summary>按 Model.Options 加载固定组合；只能在 UI 线程调用一次。</summary>
    public Task LoadAsync()
    {
        if (!Dispatcher.CheckAccess()) throw new InvalidOperationException("LoadAsync 必须在 UI 线程调用。");
        if (_disposed) throw new ObjectDisposedException(nameof(RobotViewer));
        if (_loaded) throw new InvalidOperationException("控件已经加载，不能重复调用 LoadAsync。");
        if (_loading) return _loadTask!;
        var options = Model?.Options ?? throw new InvalidOperationException("必须设置 Model.Options。");
        _loading = true;
        _loadingOptions = options;
        return _loadTask = LoadSceneAsync(options);
    }

    /// <summary>一次完整加载成功后应用最新角度；失败时清理场景并允许再次尝试。</summary>
    private async Task LoadSceneAsync(RobotViewerOptions options)
    {
        SetStatus("正在加载三维模型…");
        try
        {
            await _viewerReady.Task;
            ObjectDisposedException.ThrowIf(_disposed, this);
            var scene = _sceneFactory(RenderView);
            _scene = scene;
            if (scene is RobotSceneService liveScene) liveScene.AdjustingStateChanged += OnSceneAdjustingStateChanged;
            scene.InitializeViewport();
            var liveOptions = Model?.Options ?? options;
            ApplyRenderQuality(liveOptions.RenderQuality);

            await LoadRobotPartAsync(scene, options.Robot, clearAxesBeforeLoad: false);
            await LoadToolPartAsync(scene, options);
            await LoadWorkPartAsync(scene, options);

            liveOptions = Model?.Options ?? options;
            ApplyDisplayOptionsToScene(scene, liveOptions);

            // 初始加载直接定位到配置的环绕起始角；仅对未收到输入的轴填入初始角。
            FinalizeLoadedJoints(markLoaded: true);
            _loadedOptions = options;

            SetStatus("模型已加载");
        }
        catch (Exception exception)
        {
            _loaded = false;
            _loadedOptions = null;
            _joints = [];
            _zoomAllCommand.RaiseCanExecuteChanged();
            if (_scene is RobotSceneService failedLiveScene)
                failedLiveScene.AdjustingStateChanged -= OnSceneAdjustingStateChanged;
            _scene?.Dispose();
            _scene = null;
            if (!_disposed) SetStatus($"三维模型加载失败：{exception.Message}");
            throw;
        }
        finally
        {
            _loading = false;
            _loadingOptions = null;
            if (_reloadPending)
            {
                _reloadPending = false;
                StartLoadIfReady();
            }
        }
    }

    /// <summary>按提交后的参数增量更新变化部件（机器人/Tool/工装或位姿），避免无谓销毁并重建整个视口场景。</summary>
    private async Task ApplyAssemblyChangesAsync(RobotViewerOptions target)
    {
        if (_disposed || !_loaded || _scene is not { } scene)
        {
            StartLoadIfReady();
            return;
        }

        var previous = _loadedOptions ?? _loadingOptions ?? target;
        if (previous.HasSameAssembly(target))
        {
            ApplyLiveOptions(Model?.Options ?? target);
            return;
        }

        _loading = true;
        _loadingOptions = target;
        SetStatus("正在加载三维模型…");
        try
        {
            var robotChanged = previous.Robot != target.Robot;
            if (robotChanged)
            {
                await LoadRobotPartAsync(scene, target.Robot, clearAxesBeforeLoad: true);
            }

            if (previous.Tool != target.Tool)
            {
                await LoadToolPartAsync(scene, target);
            }
            else if (!RobotViewerOptions.ArePosesEqual(previous.ToolTcp, target.ToolTcp) && target.ToolTcp is not null)
            {
                scene.SetToolTcp(target.ToolTcp);
            }

            if (previous.Work != target.Work)
            {
                await LoadWorkPartAsync(scene, target);
            }
            else if (!RobotViewerOptions.ArePosesEqual(previous.WorkPose, target.WorkPose))
            {
                var pose = target.WorkPose ?? WorkConfigurationStore.LoadBuiltIn(ModelCatalog.GetId(target.Work)).Pose;
                scene.SetWorkPose(pose);
            }

            if (robotChanged)
            {
                FinalizeLoadedJoints(markLoaded: false);
            }

            _loadedOptions = target;
            ApplyDisplayOptionsToScene(scene, Model?.Options ?? target);
            RefreshOverlayState();
            SetStatus("模型已加载");
        }
        catch (Exception exception)
        {
            ResetForReload();
            if (!_disposed) SetStatus($"三维模型加载失败：{exception.Message}");
        }
        finally
        {
            _loading = false;
            _loadingOptions = null;
            if (_reloadPending)
            {
                _reloadPending = false;
                StartLoadIfReady();
            }
        }
    }

    /// <summary>加载内置机器人七轴部件并在场景中初始化六轴状态。</summary>
    private async Task LoadRobotPartAsync(IRobotSceneService scene, RobotModelKind robotKind, bool clearAxesBeforeLoad)
    {
        if (clearAxesBeforeLoad)
        {
            lock (_updateSync) Array.Clear(_pendingAxes, 0, _pendingAxes.Length);
        }

        var robotId = ModelCatalog.GetId(robotKind);
        var robot = RobotConfigurationStore.LoadBuiltIn(robotId);
        await scene.LoadRobotAsync(robot, robotId);
        ObjectDisposedException.ThrowIf(_disposed, this);
        _joints = robot.Joints.Select((joint, index) => new RobotJointState(index, joint)).ToArray();
        // 先用初始角完成机器人装配，避免加载 Tool/工装期间显示散开的 STEP 零件。
        scene.ApplyAll(_joints);
    }

    /// <summary>加载内置末端工具模型并在指定时应用 TCP 偏移。</summary>
    private async Task LoadToolPartAsync(IRobotSceneService scene, RobotViewerOptions options)
    {
        var toolId = ModelCatalog.ResolveToolId(options.Tool);
        var tool = ToolConfigurationStore.LoadBuiltIn(toolId);
        await scene.LoadToolAsync(toolId, tool);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (options.ToolTcp is not null) scene.SetToolTcp(options.ToolTcp);
    }

    /// <summary>加载内置工装模型并在指定时应用相对基坐标系的安装位姿。</summary>
    private async Task LoadWorkPartAsync(IRobotSceneService scene, RobotViewerOptions options)
    {
        var workId = ModelCatalog.GetId(options.Work);
        var work = WorkConfigurationStore.LoadBuiltIn(workId);
        var effectiveWork = options.WorkPose is null
            ? work
            : new WorkConfiguration
            {
                WorkName = work.WorkName,
                ModelFile = work.ModelFile,
                Pose = options.WorkPose,
            };
        await scene.LoadWorkAsync(workId, effectiveWork);
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    /// <summary>用初始角填补未收到外部输入的关节，并直接贴合到三维场景。</summary>
    private void FinalizeLoadedJoints(bool markLoaded)
    {
        var home = _joints.Select(joint => joint.HomeAngle).ToArray();
        double[] angles;
        lock (_updateSync)
        {
            for (var index = 0; index < home.Length; index++)
                if (!_pendingAxes[index]) _pendingAngles[index] = home[index];
            _hasPendingAngles = false;
            if (markLoaded)
            {
                _loaded = true;
                _zoomAllCommand.RaiseCanExecuteChanged();
            }
            angles = CaptureJointTargetsLocked();
        }
        _smoother.Snap(angles);
        _hasAppliedAngles = true;
        StopSmoothing();
        ApplyAngles(_smoother.Angles);
    }

    /// <summary>同步相机视角、自转速度、参考坐标轴显隐和焊接光状态到三维场景。</summary>
    private void ApplyDisplayOptionsToScene(IRobotSceneService scene, RobotViewerOptions liveOptions)
    {
        scene.SetCameraProjection(liveOptions.CameraProjection);

        var savedCamera = liveOptions.CameraView is { } candidate && candidate.IsValid() ? candidate : null;
        var orbit = (liveOptions.OrbitSpeedDegreesPerSecond, liveOptions.OrbitStartAngleDegrees, liveOptions.OrbitElevationDegrees);

        if (!_cameraInitialized)
        {
            if (savedCamera is not null)
            {
                scene.SetCameraView(savedCamera);
                scene.SetOrbitSpeed(orbit.OrbitSpeedDegreesPerSecond);
            }
            else
            {
                scene.SetOrbit(orbit.OrbitSpeedDegreesPerSecond, orbit.OrbitStartAngleDegrees, orbit.OrbitElevationDegrees);
            }

            _appliedCameraView = savedCamera;
            _appliedOrbit = orbit;
            _cameraInitialized = true;
        }
        else if (savedCamera != _appliedCameraView)
        {
            if (savedCamera is not null)
                scene.SetCameraView(savedCamera);
            else
                scene.SetOrbit(orbit.OrbitSpeedDegreesPerSecond, orbit.OrbitStartAngleDegrees, orbit.OrbitElevationDegrees);

            _appliedCameraView = savedCamera;
            _appliedOrbit = orbit;
        }
        else if (_appliedOrbit != orbit)
        {
            if (savedCamera is not null
                || (_appliedOrbit is { } previous
                    && previous.Start == orbit.OrbitStartAngleDegrees
                    && previous.Elevation == orbit.OrbitElevationDegrees))
            {
                scene.SetOrbitSpeed(orbit.OrbitSpeedDegreesPerSecond);
            }
            else
            {
                scene.SetOrbit(orbit.OrbitSpeedDegreesPerSecond, orbit.OrbitStartAngleDegrees, orbit.OrbitElevationDegrees);
            }

            _appliedOrbit = orbit;
        }

        scene.SetCoordinateVisibility(
            liveOptions.ShowBaseCoordinates,
            liveOptions.ShowFlangeCoordinates,
            liveOptions.ShowTcpCoordinates);
        scene.SetWeldBeamVisible(liveOptions.ShowWeldBeam);
        scene.SetWeldTrailState(liveOptions.ShowWeldTrail, liveOptions.IsWelding);
    }

    /// <summary>响应宿主请求重置为默认等轴测自适应视角，保持当前自转速度设置。</summary>
    private void OnDefaultCameraResetRequested(object? sender, EventArgs e)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (ReferenceEquals(sender, _boundModel)) OnDefaultCameraResetRequested(sender, e);
            }));
            return;
        }

        if (_disposed || !ReferenceEquals(sender, _boundModel) || !_loaded || _scene is not { } scene) return;

        var liveOptions = Model?.Options;
        var orbit = (
            liveOptions?.OrbitSpeedDegreesPerSecond ?? 0.0,
            liveOptions?.OrbitStartAngleDegrees ?? SimulationDefaults.OrbitStartAngleDegrees,
            liveOptions?.OrbitElevationDegrees ?? SimulationDefaults.OrbitElevationDegrees);
        scene.SetOrbit(orbit.Item1, orbit.Item2, orbit.Item3);
        _appliedCameraView = null;
        _appliedOrbit = orbit;
        _cameraInitialized = true;
        RefreshOverlayState();
    }

    /// <summary>响应宿主请求将三维视口重新恢复到当前已设置的自定义视角，即便用户此前已手动拖拽或缩放过画面。</summary>
    private void OnSavedCameraRestoreRequested(object? sender, EventArgs e)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (ReferenceEquals(sender, _boundModel)) OnSavedCameraRestoreRequested(sender, e);
            }));
            return;
        }

        if (_disposed || !ReferenceEquals(sender, _boundModel) || !_loaded || _scene is not { } scene) return;

        var savedCamera = Model?.Options?.CameraView;
        if (savedCamera is not { } candidate || !candidate.IsValid()) return;

        scene.SetCameraView(candidate);
        scene.SetOrbitSpeed(Model?.Options?.OrbitSpeedDegreesPerSecond ?? 0.0);
        _appliedCameraView = candidate;
        _cameraInitialized = true;
        RefreshOverlayState();
    }

    /// <summary>从通信线程推送六根轴的有限角度，单位度；有任一轴异常时保留上一帧。</summary>
    public void SetJoints(IReadOnlyList<double> degrees)
    {
        if (degrees is null || degrees.Count < 6) throw new ArgumentException("需要 J1～J6 六个角度。", nameof(degrees));
        Span<double> angles = stackalloc double[6];
        for (var index = 0; index < angles.Length; index++)
        {
            var angle = degrees[index];
            if (!double.IsFinite(angle)) return;
            angles[index] = angle;
        }
        lock (_updateSync)
        {
            if (_disposed) return;
            angles.CopyTo(_pendingAngles);
            Array.Fill(_pendingAxes, true);
            ScheduleApply();
        }
    }

    /// <summary>只更新一个关节，其余轴保持最近一次的值；可在通信线程调用。</summary>
    public void SetJoint(int axis, double degrees)
    {
        if (axis is < 0 or > 5) throw new ArgumentOutOfRangeException(nameof(axis));
        if (!double.IsFinite(degrees)) return;
        lock (_updateSync)
        {
            if (_disposed) return;
            _pendingAngles[axis] = degrees;
            _pendingAxes[axis] = true;
            ScheduleApply();
        }
    }

    /// <summary>释放场景和原生视口；必须在 UI 线程调用。</summary>
    public void Dispose()
    {
        if (_disposed) return;
        lock (_updateSync) _disposed = true;
        _zoomAllCommand.RaiseCanExecuteChanged();
        StopSmoothing();
        _viewerReady.TrySetCanceled();
        Loaded -= OnControlLoaded;
        Unloaded -= OnControlUnloaded;
        IsVisibleChanged -= OnControlVisibilityChanged;
        DataContextChanged -= OnControlDataContextChanged;
        RenderView.Loaded -= OnViewportLoaded;
        RenderView.Unloaded -= OnViewportUnloaded;
        RenderView.IsVisibleChanged -= OnViewportVisibilityChanged;
        if (_ownerWindow is not null) _ownerWindow.Closed -= OnOwnerClosed;
        _ownerWindow = null;
        _overlayState.HostOverlayContent = null;
        UnsubscribeModel(Model);
        if (!ReferenceEquals(_boundModel, Model)) UnsubscribeModel(_boundModel);
        _boundModel = null;
        if (_scene is RobotSceneService liveScene) liveScene.AdjustingStateChanged -= OnSceneAdjustingStateChanged;
        _scene?.Dispose();
        _scene = null;
    }

    // 模型绑定回调

    /// <summary>Model 变化时切换事件订阅，并立即应用已有的关节和搭配。</summary>
    private static void OnModelPropertyChanged(DependencyObject dependencyObject, DependencyPropertyChangedEventArgs eventArgs)
    {
        var viewer = (RobotViewer)dependencyObject;
        viewer.UnsubscribeModel(eventArgs.OldValue as IRobotViewerModel);
        viewer._boundModel = eventArgs.NewValue as IRobotViewerModel;
        if (eventArgs.NewValue is IRobotViewerModel newModel)
        {
            newModel.PropertyChanged += viewer.OnModelPropertyChanged;
            newModel.AssemblyCommitRequested += viewer.OnAssemblyCommitRequested;
            newModel.DefaultCameraResetRequested += viewer.OnDefaultCameraResetRequested;
            newModel.SavedCameraRestoreRequested += viewer.OnSavedCameraRestoreRequested;
            newModel.CameraViewReader = viewer.CaptureCameraView;
            viewer.ApplyBoundJoints(newModel.Joints);
            viewer.StartLoadIfReady();
        }
        viewer.QueueOverlayRefresh();
    }

    /// <summary>解除视图控件在宿主模型上的属性变更、装配提交与视角采集委托绑定。</summary>
    private void UnsubscribeModel(IRobotViewerModel? model)
    {
        if (model is null) return;
        model.PropertyChanged -= OnModelPropertyChanged;
        model.AssemblyCommitRequested -= OnAssemblyCommitRequested;
        model.DefaultCameraResetRequested -= OnDefaultCameraResetRequested;
        model.SavedCameraRestoreRequested -= OnSavedCameraRestoreRequested;
        if (model.CameraViewReader == CaptureCameraView)
        {
            model.CameraViewReader = null;
        }
    }

    /// <summary>响应宿主提交的装配更改事件，在 UI 线程触发增量模型刷新。</summary>
    private void OnAssemblyCommitRequested(object? sender, RobotViewerOptions target)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (ReferenceEquals(sender, _boundModel)) OnAssemblyCommitRequested(sender, target);
            }));
            return;
        }

        if (_disposed || !ReferenceEquals(sender, _boundModel)) return;
        if (_loading)
        {
            _reloadPending = true;
            return;
        }

        if (!_loaded || _scene is null)
        {
            StartLoadIfReady();
            return;
        }

        _loadTask = ApplyAssemblyChangesAsync(target);
    }

    /// <summary>Model 的 Joints 更新时推送角度；Options 变化时重新尝试加载。</summary>
    private void OnModelPropertyChanged(object? sender, PropertyChangedEventArgs eventArgs)
    {
        if (sender is not IRobotViewerModel model || !ReferenceEquals(model, _boundModel)) return;
        if (eventArgs.PropertyName == nameof(IRobotViewerModel.Joints)) ApplyBoundJoints(model.Joints);
        else if (eventArgs.PropertyName == nameof(IRobotViewerModel.StatusMessage)) QueueOverlayRefresh();
        else if (eventArgs.PropertyName == nameof(IRobotViewerModel.Options))
        {
            // Options 涉及 WPF 控件与原生视口，只在界面线程处理。
            if (Dispatcher.CheckAccess()) ApplyLiveOptions(model.Options);
            else Dispatcher.BeginInvoke(new Action(() =>
            {
                if (ReferenceEquals(model, _boundModel)) ApplyLiveOptions(model.Options);
            }));
        }
    }

    /// <summary>实时应用画质、相机自转、坐标箭头和焊接光显示。</summary>
    private void ApplyLiveOptions(RobotViewerOptions? options)
    {
        if (_disposed || options is null) return;
        ApplyRenderQuality(options.RenderQuality);
        if (!_loaded || _scene is null)
        {
            // 加载完成时会读取最新的显示设置，只有装配相关参数变化才需要再加载。
            if (_loadingOptions is { } loading && loading.HasSameAssembly(options)) return;
            StartLoadIfReady();
            return;
        }
        ApplyDisplayOptionsToScene(_scene, options);
        RefreshOverlayState();
    }

    /// <summary>切换画质会重建渲染缓冲区，隐藏时推迟到视口再次可见。</summary>
    private void ApplyRenderQuality(RenderQuality quality)
    {
        if (_disposed || !RenderView.IsVisible) return;
        _scene?.SetRenderQuality(quality);
    }

    /// <summary>保存绑定角度；场景加载完成后由 LoadAsync 统一应用。</summary>
    private void ApplyBoundJoints(IReadOnlyList<double>? joints)
    {
        if (joints is null || joints.Count < 6) return;
        SetJoints(joints);
    }

    // 加载流程

    /// <summary>渲染器和 Model.Options 都就绪时开始加载；已加载时先释放旧场景再按新参数重建。</summary>
    private void StartLoadIfReady()
    {
        if (_disposed || Model?.Options is null) return;
        if (!_viewerReady.Task.IsCompletedSuccessfully) return;
        if (_loading)
        {
            // 只有参数对象被替换才需要在本次加载结束后重建；渲染器就绪通知不算。
            if (!ReferenceEquals(Model?.Options, _loadingOptions)) _reloadPending = true;
            return;
        }
        if (_loaded) ResetForReload();
        _ = LoadCoreAsync();
    }

    /// <summary>释放当前场景并回到未加载状态；保留最近一帧角度，重载后继续使用。</summary>
    private void ResetForReload()
    {
        StopSmoothing();
        if (_scene is RobotSceneService liveScene) liveScene.AdjustingStateChanged -= OnSceneAdjustingStateChanged;
        _scene?.Dispose();
        _scene = null;
        _joints = [];
        _loadedOptions = null;
        _cameraInitialized = false;
        _appliedCameraView = null;
        _appliedOrbit = null;
        lock (_updateSync)
        {
            _loaded = false;
            _hasPendingAngles = false;
            _updateQueued = false;
            _hasAppliedAngles = false;
        }
        _zoomAllCommand.RaiseCanExecuteChanged();
        RefreshOverlayState();
    }

    /// <summary>依赖属性触发的加载；异常只写入 StatusMessage，不向 UI 线程抛出。</summary>
    private async Task LoadCoreAsync()
    {
        try
        {
            await LoadAsync();
        }
        catch
        {
            // LoadAsync 已经记录了失败原因。
        }
    }

    /// <summary>首次进入可视树时加载场景；标签页返回时继续使用原场景。</summary>
    private void OnViewerReady()
    {
        if (_viewerReady.TrySetResult(true)) StartLoadIfReady();
    }

    // 关节更新

    /// <summary>合并高频调用：已有排队时只更新待应用角度，不再重复排队。</summary>
    private void ScheduleApply()
    {
        lock (_updateSync)
        {
            _hasPendingAngles = true;
            if (_disposed || !_loaded || _updatesSuspended || _updateQueued) return;
            _updateQueued = true;
        }
        // 仿真应用只是显示，排到后台优先级，让通信回执、输入和渲染先走。
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(ApplyPendingAngles));
    }

    /// <summary>在 UI 线程取最新一帧角度；首次直接贴合，之后按渲染帧平滑逼近。</summary>
    private void ApplyPendingAngles()
    {
        lock (_updateSync)
        {
            _updateQueued = false;
            if (_disposed || !_loaded || _updatesSuspended || !_hasPendingAngles) return;
            _hasPendingAngles = false;
        }

        // 首次应用或关闭平滑时直接贴合，避免加载瞬间从零位滑入。
        var options = Model?.Options;
        if (!_hasAppliedAngles
            || options is null
            || options.JointResponseFrequencyHz <= 0
            || options.JointMaxSpeedDegreesPerSecond <= 0)
        {
            double[] angles;
            lock (_updateSync) angles = CaptureJointTargetsLocked();
            _smoother.Snap(angles);
            _hasAppliedAngles = true;
            ApplyAngles(_smoother.Angles);
            return;
        }

        StartSmoothing();
    }

    /// <summary>开始按 WPF 渲染帧逼近最新目标；已有循环时不重复订阅。</summary>
    private void StartSmoothing()
    {
        if (_smoothing || _disposed || _updatesSuspended) return;
        _smoothing = true;
        _lastRenderTime = null;
        _lastApplyTime = TimeSpan.Zero;
        CompositionTarget.Rendering += OnSmoothingFrame;
    }

    /// <summary>停止渲染帧订阅，避免静止时持续更新场景。</summary>
    private void StopSmoothing()
    {
        if (!_smoothing) return;
        _smoothing = false;
        _lastRenderTime = null;
        CompositionTarget.Rendering -= OnSmoothingFrame;
    }

    /// <summary>每个渲染帧把显示角度向最新目标逼近；到达后停止。</summary>
    private void OnSmoothingFrame(object? sender, EventArgs e)
    {
        if (_disposed || _scene is null || _joints.Count != 6)
        {
            StopSmoothing();
            return;
        }
        if (e is not RenderingEventArgs renderArgs) return;
        if (_lastRenderTime is null)
        {
            _lastRenderTime = renderArgs.RenderingTime;
            return;
        }

        var deltaSeconds = (renderArgs.RenderingTime - _lastRenderTime.Value).TotalSeconds;
        _lastRenderTime = renderArgs.RenderingTime;
        if (deltaSeconds <= 0) return;
        // 窗口卡顿或断线恢复时限制单帧步长，避免一帧跳很远。
        deltaSeconds = Math.Min(deltaSeconds, JointMotionSmoother.MaxFrameDeltaSeconds);

        double[] target;
        lock (_updateSync) target = CaptureJointTargetsLocked();

        var options = Model?.Options;
        var settled = _smoother.Step(
            target,
            _joints,
            deltaSeconds,
            options?.JointResponseFrequencyHz ?? 0,
            options?.JointMaxSpeedDegreesPerSecond ?? 0,
            options?.JointMaxAccelerationDegreesPerSecondSquared ?? 1e-3,
            JointPositionToleranceDegrees);

        // 插值每帧都算，但三维位置按 JointApplyRateHz 限速写入：
        // 减少视口刷新次数，给节拍等界面绑定留出时间。
        var applyRate = options?.JointApplyRateHz ?? 0;
        var applyDue = applyRate <= 0
            || (renderArgs.RenderingTime - _lastApplyTime).TotalSeconds >= 1.0 / applyRate;
        if (applyDue || settled)
        {
            _lastApplyTime = renderArgs.RenderingTime;
            ApplyAngles(_smoother.Angles);
        }
        if (settled) StopSmoothing();
    }

    /// <summary>持锁读取目标，并在插值前限制到当前选中机型的关节行程。</summary>
    private double[] CaptureJointTargetsLocked()
    {
        var angles = (double[])_pendingAngles.Clone();
        for (var index = 0; index < angles.Length; index++)
            angles[index] = Math.Clamp(angles[index], _joints[index].Minimum, _joints[index].Maximum);
        return angles;
    }

    /// <summary>把角度写入关节状态并批量更新场景；加载完成前调用会被忽略。</summary>
    private void ApplyAngles(double[] angles)
    {
        if (_disposed || _scene is null || _joints.Count != 6) return;
        for (var index = 0; index < _joints.Count; index++)
            _joints[index].Angle = angles[index];
        _scene.ApplyAll(_joints);
        RefreshOverlayState(throttled: true);
    }

    // 状态回写

    /// <summary>把加载状态写回 Model，供宿主界面绑定。</summary>
    private void SetStatus(string message)
    {
        if (Model is not null) Model.StatusMessage = message;
        RefreshOverlayState();
    }

    /// <summary>将底部状态浮层的数据上下文绑定到独立的状态对象，避免被 ViewportPanel 默认上下文覆盖。</summary>
    private void AttachOverlayDataContext()
    {
        if (RenderView.OverlayContent is FrameworkElement overlay)
        {
            overlay.DataContext = _overlayState;
        }
    }

    private static void OnOverlayContentChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => ((RobotViewer)d).SyncHostOverlay();

    private static void OnOverlayDataContextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => ((RobotViewer)d).SyncHostOverlay();

    private void OnControlDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        => SyncHostOverlay();

    /// <summary>将宿主注入的浮层内容及其 DataContext 同步到独立于 ViewportPanel 的浮层状态。</summary>
    private void SyncHostOverlay()
    {
        if (_disposed) return;
        var content = OverlayContent;
        if (content is FrameworkElement hostElement)
        {
            hostElement.DataContext = OverlayDataContext ?? DataContext;
        }
        _overlayState.HostOverlayContent = content;
    }

    /// <summary>场景相机交互状态改变时触发浮层摘要刷新。</summary>
    private void OnSceneAdjustingStateChanged() => QueueOverlayRefresh();

    /// <summary>确保在 UI 线程安全刷新底部状态与关节角度浮层。</summary>
    private void QueueOverlayRefresh()
    {
        if (_disposed) return;
        if (Dispatcher.CheckAccess()) RefreshOverlayState();
        else Dispatcher.BeginInvoke(new Action(() => RefreshOverlayState()));
    }

    /// <summary>按可选节流间隔汇总当前状态文本、焊接/自转摘要和六轴角度写入浮层。</summary>
    private void RefreshOverlayState(bool throttled = false)
    {
        if (_disposed) return;
        var now = Stopwatch.GetTimestamp();
        if (throttled
            && _lastOverlayRefreshTimestamp != 0
            && (now - _lastOverlayRefreshTimestamp) / (double)Stopwatch.Frequency < OverlayJointRefreshIntervalSeconds)
        {
            return;
        }
        _lastOverlayRefreshTimestamp = now;

        var model = _boundModel ?? Model;
        var status = model?.StatusMessage ?? string.Empty;
        var options = model?.Options;
        var adjusting = _scene?.IsUserAdjustingView == true;
        var viewportVisible = IsLoaded && IsVisible && RenderView.Visibility == Visibility.Visible;

        var weldAndOrbit = string.Empty;
        if (options is not null)
        {
            var weldText = options.ShowWeldBeam ? "焊接光：开启" : "焊接光：待机";
            var orbitText = options.OrbitSpeedDegreesPerSecond == 0
                ? "自转：已关闭"
                : adjusting
                    ? $"自转：操作暂歇 ({options.OrbitSpeedDegreesPerSecond:0.#}°/s)"
                    : $"自转：{options.OrbitSpeedDegreesPerSecond:0.#}°/s";
            weldAndOrbit = $"{weldText}  ·  {orbitText}";
        }

        var jointSummary = string.Empty;
        if (_loaded && _joints.Count == 6)
        {
            jointSummary = string.Join("  ", _joints.Select(joint => $"{joint.Name} {joint.Angle,6:F1}°"));
        }
        else if (model?.Joints is { Count: >= 6 } rawJoints)
        {
            jointSummary = $"J1 {rawJoints[0],6:F1}°  J2 {rawJoints[1],6:F1}°  J3 {rawJoints[2],6:F1}°  J4 {rawJoints[3],6:F1}°  J5 {rawJoints[4],6:F1}°  J6 {rawJoints[5],6:F1}°";
        }

        _overlayState.Update(status, weldAndOrbit, jointSummary, _loaded, adjusting, viewportVisible);
    }

    /// <summary>轻量化同步命令实现，供库内控件暴露 <see cref="ICommand"/> 而无需引入外部 MVVM 包。</summary>
    private sealed class DelegateCommand(Action execute, Func<bool>? canExecute = null) : ICommand
    {
        public event EventHandler? CanExecuteChanged;

        public bool CanExecute(object? parameter) => canExecute?.Invoke() ?? true;

        public void Execute(object? parameter) => execute();

        public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>三维视口内浮层条绑定的单一状态视图模型，消除控件内部多层局部依赖属性。</summary>
    private sealed class SimulationOverlayState : INotifyPropertyChanged
    {
        /// <summary>属性变更通知事件。</summary>
        public event PropertyChangedEventHandler? PropertyChanged;

        /// <summary>浮层左侧加载与提示状态文本。</summary>
        public string StatusMessage
        {
            get;
            private set => SetField(ref field, value);
        } = string.Empty;

        /// <summary>焊接光与相机自转组合摘要文本。</summary>
        public string WeldAndOrbitSummary
        {
            get;
            private set => SetField(ref field, value);
        } = string.Empty;

        /// <summary>六轴当前实时角度摘要文本。</summary>
        public string JointAnglesSummary
        {
            get;
            private set => SetField(ref field, value);
        } = string.Empty;

        /// <summary>是否显示加载状态提示条。</summary>
        public bool HasStatus
        {
            get;
            private set => SetField(ref field, value);
        }

        /// <summary>是否显示焊接光与自转状态摘要。</summary>
        public bool HasWeldAndOrbit
        {
            get;
            private set => SetField(ref field, value);
        }

        /// <summary>是否显示六轴角度实时读数条。</summary>
        public bool HasJointAngles
        {
            get;
            private set => SetField(ref field, value);
        }

        /// <summary>当前模型是否已完成加载。</summary>
        public bool IsLoaded
        {
            get;
            private set => SetField(ref field, value);
        }

        /// <summary>相机是否处于交互调整中，用于显示提示角标。</summary>
        public bool IsAdjusting
        {
            get;
            private set => SetField(ref field, value);
        }

        /// <summary>视口宿主控件当前是否处于可见区域内。</summary>
        public bool IsViewportVisible
        {
            get;
            private set => SetField(ref field, value);
        }

        /// <summary>宿主注入的三维视口内悬浮 HUD 内容。</summary>
        public object? HostOverlayContent
        {
            get;
            set => SetField(ref field, value);
        }

        /// <summary>一次性更新浮层展示的全部状态字段与可见性。</summary>
        public void Update(
            string statusMessage,
            string weldAndOrbitSummary,
            string jointAnglesSummary,
            bool isLoaded,
            bool isAdjusting,
            bool isViewportVisible)
        {
            StatusMessage = statusMessage;
            WeldAndOrbitSummary = weldAndOrbitSummary;
            JointAnglesSummary = jointAnglesSummary;
            HasStatus = !string.IsNullOrWhiteSpace(statusMessage);
            HasWeldAndOrbit = !string.IsNullOrWhiteSpace(weldAndOrbitSummary);
            HasJointAngles = !string.IsNullOrWhiteSpace(jointAnglesSummary);
            IsLoaded = isLoaded;
            IsAdjusting = isAdjusting;
            IsViewportVisible = isViewportVisible;
        }

        private bool SetField<T>(ref T storage, T value, [CallerMemberName] string? propertyName = null)
        {
            if (EqualityComparer<T>.Default.Equals(storage, value)) return false;
            storage = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
            return true;
        }
    }
}
