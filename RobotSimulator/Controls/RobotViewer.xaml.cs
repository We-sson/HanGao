using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Macad.Interaction.Panels;
using UserControl = System.Windows.Controls.UserControl;

namespace RobotSimulator.Controls;

/// <summary>固定机器人、Tool 和工装组合的只读三维显示控件；宿主只需绑定一个 Model。</summary>
public partial class RobotViewer : UserControl, IDisposable
{
    /// <summary>浮层六轴角度刷新节流间隔（秒）。</summary>
    private const double OverlayJointRefreshIntervalSeconds = 0.15;
    /// <summary>拦截浮层鼠标按下冒泡至三维视口的共享处理器。</summary>
    private static readonly MouseButtonEventHandler BlockMouseDownHandler = (_, e) => e.Handled = true;
    /// <summary>拦截浮层滚轮缩放冒泡至三维视口的共享处理器。</summary>
    private static readonly MouseWheelEventHandler BlockMouseWheelHandler = (_, e) => e.Handled = true;

    /// <summary>宿主数据；设置后自动加载模型并跟随 Joints/StatusMessage 变化。</summary>
    public static readonly DependencyProperty ModelProperty = DependencyProperty.Register(nameof(Model), typeof(IRobotViewerModel), typeof(RobotViewer), new PropertyMetadata(null, OnModelPropertyChanged));
    /// <summary>宿主注入的三维视口内悬浮 HUD 内容，由底层 AirspaceOverlay 透明承载。</summary>
    public static readonly DependencyProperty OverlayContentProperty = DependencyProperty.Register(nameof(OverlayContent), typeof(object), typeof(RobotViewer), new PropertyMetadata(null, OnOverlayPropertyChanged));
    /// <summary>为视口内悬浮 HUD 显式提供的数据上下文；未设置时回退到控件自身的 DataContext。</summary>
    public static readonly DependencyProperty OverlayDataContextProperty = DependencyProperty.Register(nameof(OverlayDataContext), typeof(object), typeof(RobotViewer), new PropertyMetadata(null, OnOverlayPropertyChanged));
    /// <summary>标记视口内浮层元素阻止鼠标按下与滚轮冒泡到三维视口，同时保留内部按钮点击。</summary>
    public static readonly DependencyProperty BlocksViewportInputProperty = DependencyProperty.RegisterAttached("BlocksViewportInput", typeof(bool), typeof(RobotViewer), new PropertyMetadata(false, OnBlocksViewportInputChanged));

    /// <summary>串行化通信线程的角度写入和 UI 线程的取帧。</summary>
    private readonly object _updateSync = new();
    private readonly double[] _pendingAngles = new double[6];
    private readonly bool[] _pendingAxes = new bool[6];
    private readonly Func<ViewportPanel, IRobotSceneService> _sceneFactory;
    private readonly SimulationOverlayState _overlayState = new();
    private readonly TaskCompletionSource<bool> _viewerReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly DelegateCommand _zoomAllCommand;
    private readonly JointMotionSmoother _smoother = new();

    private volatile IRobotViewerModel? _boundModel;
    private long _lastOverlayRefreshTimestamp;
    private Window? _ownerWindow;
    private IRobotSceneService? _scene;
    private Task? _loadTask;
    private IReadOnlyList<RobotJointState> _joints = [];
    private bool _hasPendingAngles, _updateQueued, _updatesSuspended, _hasAppliedAngles, _smoothing;
    private TimeSpan? _lastRenderTime;
    private TimeSpan _lastApplyTime;
    private bool _loaded, _loading, _reloadPending, _disposed, _cameraInitialized;
    private RobotViewerOptions? _loadingOptions, _loadedOptions;
    private CameraViewState? _appliedCameraView;
    private (double Speed, double Start, double Elevation)? _appliedOrbit;

    /// <summary>创建视口并连接加载和可见性事件。</summary>
    public RobotViewer() : this(view => new RobotSceneService(view)) { }

    /// <summary>以指定场景创建器构造控件，供加载与线程回归测试使用。</summary>
    internal RobotViewer(Func<ViewportPanel, IRobotSceneService> sceneFactory)
    {
        _sceneFactory = sceneFactory;
        _zoomAllCommand = new DelegateCommand(() => _scene?.ZoomAll(), () => _loaded && !_disposed);
        MacadViewportBootstrap.EnsureContext();
        InitializeComponent();
        if (RenderView.OverlayContent is FrameworkElement overlay) overlay.DataContext = _overlayState;
        SyncHostOverlay();
        RefreshOverlayState();
        DeferredViewportHost.Defer(this, (Grid)Content, RenderView, () => _disposed);
        Loaded += OnControlLoaded;
        Unloaded += OnControlUnloaded;
        IsVisibleChanged += OnControlVisibilityChanged;
        DataContextChanged += OnControlDataContextChanged;
        RenderView.Loaded += OnViewportLoaded;
        RenderView.Unloaded += OnViewportUnloaded;
        RenderView.IsVisibleChanged += OnViewportVisibilityChanged;
    }

    /// <summary>到达目标的容差，单位度。</summary>
    public double JointPositionToleranceDegrees { get; set; } = JointMotion.DefaultToleranceDegrees;
    /// <summary>三维控件所需的全部宿主数据。</summary>
    public IRobotViewerModel? Model { get => (IRobotViewerModel?)GetValue(ModelProperty); set => SetValue(ModelProperty, value); }
    /// <summary>三维视口内额外展示的宿主交互浮层。</summary>
    public object? OverlayContent { get => GetValue(OverlayContentProperty); set => SetValue(OverlayContentProperty, value); }
    /// <summary>宿主浮层的数据上下文。</summary>
    public object? OverlayDataContext { get => GetValue(OverlayDataContextProperty); set => SetValue(OverlayDataContextProperty, value); }
    /// <summary>保持当前观察方向，将完整模型居中并适配窗口；仅加载完成后可用。</summary>
    public ICommand ZoomAllCommand => _zoomAllCommand;
    /// <summary>暴露只读关节状态供宿主集成测试检查。</summary>
    internal IReadOnlyList<RobotJointState> ActiveJoints => _joints;
    /// <summary>暴露最近一次装配完成的选项快照供测试断言。</summary>
    internal RobotViewerOptions? LoadedOptions => _loadedOptions;
    /// <summary>暴露当前场景服务供视口与通信回归测试检查。</summary>
    internal IRobotSceneService? ActiveScene => _scene;
    /// <summary>当前视口是否正处于用户操作视角导致的浮层淡出状态。</summary>
    internal bool IsOverlayAdjusting => _overlayState.IsAdjusting;
    /// <summary>视口内部透明浮层根元素，供宿主集成测试验证动态内容绑定。</summary>
    internal FrameworkElement? OverlayRootElement => RenderView.OverlayContent as FrameworkElement;

    /// <summary>读取元素是否阻止三维视口鼠标手势穿透。</summary>
    public static bool GetBlocksViewportInput(DependencyObject element) => (bool)element.GetValue(BlocksViewportInputProperty);
    /// <summary>设置元素是否阻止三维视口鼠标手势穿透。</summary>
    public static void SetBlocksViewportInput(DependencyObject element, bool value) => element.SetValue(BlocksViewportInputProperty, value);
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

    /// <summary>从通信线程推送六根轴的有限角度，单位度；有任一轴异常时保留上一帧。</summary>
    public void SetJoints(IReadOnlyList<double> degrees)
    {
        if (degrees is null || degrees.Count < 6) throw new ArgumentException("需要 J1～J6 六个角度。", nameof(degrees));
        Span<double> angles = stackalloc double[6];
        for (var i = 0; i < angles.Length; i++)
        {
            if (!double.IsFinite(degrees[i])) return;
            angles[i] = degrees[i];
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
        DisposeScene();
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
    /// <summary>宿主窗口关闭时主动触发控件及场景释放。</summary>
    private void OnOwnerClosed(object? sender, EventArgs e) => Dispose();
    /// <summary>ViewportPanel 暂时从标签页移除时暂停关节平滑。</summary>
    private void OnViewportUnloaded(object sender, RoutedEventArgs e) => SetUpdatesSuspended(true);
    /// <summary>控件自身 DataContext 变更时同步回退给宿主浮层。</summary>
    private void OnControlDataContextChanged(object sender, DependencyPropertyChangedEventArgs e) => SyncHostOverlay();
    /// <summary>场景相机交互状态改变时触发浮层摘要刷新。</summary>
    private void OnSceneAdjustingStateChanged() => QueueOverlayRefresh();
    /// <summary>首次进入可视树时加载场景；标签页返回时继续使用原场景。</summary>
    private void OnViewerReady() { if (_viewerReady.TrySetResult(true)) StartLoadIfReady(); }

    /// <summary>根据控件加载与可见状态切换内部 ViewportPanel 显隐并更新浮层。</summary>
    private void UpdateViewportVisibility()
    {
        if (_disposed) return;
        var target = IsLoaded && IsVisible ? Visibility.Visible : Visibility.Collapsed;
        if (RenderView.Visibility != target) RenderView.Visibility = target;
        RefreshOverlayState();
    }

    /// <summary>订阅宿主窗口 Closed，使控件随窗口退出彻底释放原生视口。</summary>
    private void AttachOwnerWindow()
    {
        var window = Window.GetWindow(this);
        if (window is null || _ownerWindow == window) return;
        if (_ownerWindow is not null) _ownerWindow.Closed -= OnOwnerClosed;
        _ownerWindow = window;
        _ownerWindow.Closed += OnOwnerClosed;
    }

    /// <summary>内部 ViewportPanel 就绪时通知首帧加载流程并解除暂停标志。</summary>
    private void OnViewportLoaded(object sender, RoutedEventArgs e)
    {
        AttachOwnerWindow();
        OnViewerReady();
        SetUpdatesSuspended(!RenderView.IsVisible);
    }

    /// <summary>视口可见性变化时重设画质并在恢复可见后补全挂起的关节帧。</summary>
    private void OnViewportVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (Model?.Options is { } options) ApplyRenderQuality(options.RenderQuality);
        SetUpdatesSuspended(!RenderView.IsVisible);
        RefreshOverlayState();
    }

    /// <summary>暂停或恢复视口隐藏期间的关节插值刷新，恢复时立即补算最新目标。</summary>
    private void SetUpdatesSuspended(bool suspended)
    {
        lock (_updateSync)
        {
            if (_updatesSuspended == suspended) return;
            _updatesSuspended = suspended;
            if (suspended && _smoothing) _hasPendingAngles = true;
        }
        if (suspended) StopSmoothing();
        else ApplyPendingAngles();
    }

    /// <summary>在 BlocksViewportInput 附加属性变更时挂接或解除鼠标按下与滚轮冒泡拦截。</summary>
    private static void OnBlocksViewportInputChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not UIElement element) return;
        element.RemoveHandler(UIElement.MouseDownEvent, BlockMouseDownHandler);
        element.RemoveHandler(UIElement.MouseWheelEvent, BlockMouseWheelHandler);
        if (e.NewValue is not true) return;
        element.AddHandler(UIElement.MouseDownEvent, BlockMouseDownHandler);
        element.AddHandler(UIElement.MouseWheelEvent, BlockMouseWheelHandler);
    }

    /// <summary>宿主注入浮层内容或其独立数据上下文变更时同步内部承载状态。</summary>
    private static void OnOverlayPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((RobotViewer)d).SyncHostOverlay();

    /// <summary>解除交互事件并销毁当前场景实例。</summary>
    private void DisposeScene()
    {
        if (_scene is RobotSceneService liveScene) liveScene.AdjustingStateChanged -= OnSceneAdjustingStateChanged;
        _scene?.Dispose();
        _scene = null;
    }

    /// <summary>收尾当前加载状态并触发排队的重载请求。</summary>
    private void FinishLoading()
    {
        _loading = false;
        _loadingOptions = null;
        if (!_reloadPending) return;
        _reloadPending = false;
        StartLoadIfReady();
    }

    /// <summary>若调用来自后台线程则校验绑定模型一致后派发回 UI 线程执行。</summary>
    private bool DispatchIfBound(object? sender, Action action)
    {
        if (!ReferenceEquals(sender, _boundModel)) return false;
        if (Dispatcher.CheckAccess()) return true;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (ReferenceEquals(sender, _boundModel)) action();
        }));
        return false;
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
            ApplyRenderQuality((Model?.Options ?? options).RenderQuality);
            await LoadRobotPartAsync(scene, options.Robot, clearAxesBeforeLoad: false);
            await LoadToolPartAsync(scene, options);
            await LoadWorkPartAsync(scene, options);
            ApplyDisplayOptionsToScene(scene, Model?.Options ?? options);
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
            DisposeScene();
            if (!_disposed) SetStatus($"三维模型加载失败：{exception.Message}");
            throw;
        }
        finally { FinishLoading(); }
    }

    /// <summary>按提交后的参数增量更新变化部件，避免无谓销毁并重建整个视口场景。</summary>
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
            if (robotChanged) await LoadRobotPartAsync(scene, target.Robot, clearAxesBeforeLoad: true);
            if (previous.Tool != target.Tool) await LoadToolPartAsync(scene, target);
            else if (!RobotViewerOptions.ArePosesEqual(previous.ToolTcp, target.ToolTcp) && target.ToolTcp is not null) scene.SetToolTcp(target.ToolTcp);
            if (previous.Work != target.Work) await LoadWorkPartAsync(scene, target);
            else if (!RobotViewerOptions.ArePosesEqual(previous.WorkPose, target.WorkPose)) scene.SetWorkPose(target.WorkPose ?? WorkConfigurationStore.LoadBuiltIn(ModelCatalog.GetId(target.Work)).Pose);
            if (robotChanged) FinalizeLoadedJoints(markLoaded: false);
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
        finally { FinishLoading(); }
    }

    /// <summary>加载内置机器人七轴部件并在场景中初始化六轴状态。</summary>
    private async Task LoadRobotPartAsync(IRobotSceneService scene, RobotModelKind robotKind, bool clearAxesBeforeLoad)
    {
        if (clearAxesBeforeLoad) lock (_updateSync) Array.Clear(_pendingAxes, 0, _pendingAxes.Length);
        var robotId = ModelCatalog.GetId(robotKind);
        var robot = RobotConfigurationStore.LoadBuiltIn(robotId);
        await scene.LoadRobotAsync(robot, robotId);
        ObjectDisposedException.ThrowIf(_disposed, this);
        _joints = robot.Joints.Select((joint, index) => new RobotJointState(index, joint)).ToArray();
        scene.ApplyAll(_joints);
    }

    /// <summary>加载内置末端工具模型并在指定时应用 TCP 偏移。</summary>
    private async Task LoadToolPartAsync(IRobotSceneService scene, RobotViewerOptions options)
    {
        var toolId = ModelCatalog.ResolveToolId(options.Tool);
        await scene.LoadToolAsync(toolId, ToolConfigurationStore.LoadBuiltIn(toolId));
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (options.ToolTcp is not null) scene.SetToolTcp(options.ToolTcp);
    }

    /// <summary>加载内置工装模型并在指定时应用相对基坐标系的安装位姿。</summary>
    private async Task LoadWorkPartAsync(IRobotSceneService scene, RobotViewerOptions options)
    {
        var workId = ModelCatalog.GetId(options.Work);
        var work = WorkConfigurationStore.LoadBuiltIn(workId);
        var effectiveWork = options.WorkPose is null ? work : new WorkConfiguration { WorkName = work.WorkName, ModelFile = work.ModelFile, Pose = options.WorkPose };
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
            for (var i = 0; i < home.Length; i++) if (!_pendingAxes[i]) _pendingAngles[i] = home[i];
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

        if (!_cameraInitialized || savedCamera != _appliedCameraView)
        {
            if (savedCamera is not null)
            {
                scene.SetCameraView(savedCamera);
                if (!_cameraInitialized) scene.SetOrbitSpeed(orbit.OrbitSpeedDegreesPerSecond);
            }
            else scene.SetOrbit(orbit.OrbitSpeedDegreesPerSecond, orbit.OrbitStartAngleDegrees, orbit.OrbitElevationDegrees);
            _appliedCameraView = savedCamera;
            _appliedOrbit = orbit;
            _cameraInitialized = true;
        }
        else if (_appliedOrbit != orbit)
        {
            if (savedCamera is not null || (_appliedOrbit is { } prev && prev.Start == orbit.OrbitStartAngleDegrees && prev.Elevation == orbit.OrbitElevationDegrees))
                scene.SetOrbitSpeed(orbit.OrbitSpeedDegreesPerSecond);
            else scene.SetOrbit(orbit.OrbitSpeedDegreesPerSecond, orbit.OrbitStartAngleDegrees, orbit.OrbitElevationDegrees);
            _appliedOrbit = orbit;
        }

        scene.SetCoordinateVisibility(liveOptions.ShowBaseCoordinates, liveOptions.ShowFlangeCoordinates, liveOptions.ShowTcpCoordinates);
        scene.SetWeldBeamVisible(liveOptions.ShowWeldBeam);
        scene.SetWeldTrailState(liveOptions.ShowWeldTrail, liveOptions.IsWelding);
    }

    /// <summary>响应宿主请求重置为默认等轴测自适应视角，保持当前自转速度设置。</summary>
    private void OnDefaultCameraResetRequested(object? sender, EventArgs e)
    {
        if (!DispatchIfBound(sender, () => OnDefaultCameraResetRequested(sender, e)) || _disposed || !_loaded || _scene is not { } scene) return;
        var opt = Model?.Options;
        var orbit = (opt?.OrbitSpeedDegreesPerSecond ?? 0.0, opt?.OrbitStartAngleDegrees ?? SimulationDefaults.OrbitStartAngleDegrees, opt?.OrbitElevationDegrees ?? SimulationDefaults.OrbitElevationDegrees);
        scene.SetOrbit(orbit.Item1, orbit.Item2, orbit.Item3);
        _appliedCameraView = null;
        _appliedOrbit = orbit;
        _cameraInitialized = true;
        RefreshOverlayState();
    }

    /// <summary>响应宿主请求将三维视口重新恢复到当前已设置的自定义视角。</summary>
    private void OnSavedCameraRestoreRequested(object? sender, EventArgs e)
    {
        if (!DispatchIfBound(sender, () => OnSavedCameraRestoreRequested(sender, e)) || _disposed || !_loaded || _scene is not { } scene) return;
        if (Model?.Options?.CameraView is not { } candidate || !candidate.IsValid()) return;
        scene.SetCameraView(candidate);
        scene.SetOrbitSpeed(Model?.Options?.OrbitSpeedDegreesPerSecond ?? 0.0);
        _appliedCameraView = candidate;
        _cameraInitialized = true;
        RefreshOverlayState();
    }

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

    /// <summary>解除视图控件在宿主模型上的事件与委托绑定。</summary>
    private void UnsubscribeModel(IRobotViewerModel? model)
    {
        if (model is null) return;
        model.PropertyChanged -= OnModelPropertyChanged;
        model.AssemblyCommitRequested -= OnAssemblyCommitRequested;
        model.DefaultCameraResetRequested -= OnDefaultCameraResetRequested;
        model.SavedCameraRestoreRequested -= OnSavedCameraRestoreRequested;
        if (model.CameraViewReader == CaptureCameraView) model.CameraViewReader = null;
    }

    /// <summary>响应宿主提交的装配更改事件，在 UI 线程触发增量模型刷新。</summary>
    private void OnAssemblyCommitRequested(object? sender, RobotViewerOptions target)
    {
        if (!DispatchIfBound(sender, () => OnAssemblyCommitRequested(sender, target)) || _disposed) return;
        if (_loading)
        {
            _reloadPending = true;
            return;
        }
        if (!_loaded || _scene is null) StartLoadIfReady();
        else _loadTask = ApplyAssemblyChangesAsync(target);
    }

    /// <summary>Model 的 Joints 更新时推送角度；Options 变化时重新尝试加载。</summary>
    private void OnModelPropertyChanged(object? sender, PropertyChangedEventArgs eventArgs)
    {
        if (sender is not IRobotViewerModel model || !ReferenceEquals(model, _boundModel)) return;
        if (eventArgs.PropertyName == nameof(IRobotViewerModel.Joints)) ApplyBoundJoints(model.Joints);
        else if (eventArgs.PropertyName == nameof(IRobotViewerModel.StatusMessage)) QueueOverlayRefresh();
        else if (eventArgs.PropertyName == nameof(IRobotViewerModel.Options) && DispatchIfBound(model, () => ApplyLiveOptions(model.Options))) ApplyLiveOptions(model.Options);
    }

    /// <summary>实时应用画质、相机自转、坐标箭头和焊接光显示。</summary>
    private void ApplyLiveOptions(RobotViewerOptions? options)
    {
        if (_disposed || options is null) return;
        ApplyRenderQuality(options.RenderQuality);
        if (!_loaded || _scene is null)
        {
            if (_loadingOptions is { } loading && loading.HasSameAssembly(options)) return;
            StartLoadIfReady();
            return;
        }
        ApplyDisplayOptionsToScene(_scene, options);
        RefreshOverlayState();
    }

    /// <summary>切换画质会重建渲染缓冲区，隐藏时推迟到视口再次可见。</summary>
    private void ApplyRenderQuality(RenderQuality quality) { if (!_disposed && RenderView.IsVisible) _scene?.SetRenderQuality(quality); }
    /// <summary>保存绑定角度；场景加载完成后由 LoadAsync 统一应用。</summary>
    private void ApplyBoundJoints(IReadOnlyList<double>? joints) { if (joints is { Count: >= 6 }) SetJoints(joints); }

    /// <summary>渲染器和 Model.Options 都就绪时开始加载；已加载时先释放旧场景再按新参数重建。</summary>
    private void StartLoadIfReady()
    {
        if (_disposed || Model?.Options is null || !_viewerReady.Task.IsCompletedSuccessfully) return;
        if (_loading)
        {
            if (!ReferenceEquals(Model?.Options, _loadingOptions)) _reloadPending = true;
            return;
        }
        if (_loaded) ResetForReload();
        _ = LoadCoreAsync();
    }

    /// <summary>释放当前场景并回到未加载状态；保留最近一帧角度供重载继续使用。</summary>
    private void ResetForReload()
    {
        StopSmoothing();
        DisposeScene();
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

    /// <summary>依赖属性触发的加载；异常已写入 StatusMessage，不向 UI 线程抛出。</summary>
    private async Task LoadCoreAsync()
    {
        try { await LoadAsync(); }
        catch { /* LoadAsync 已经记录了失败原因。 */ }
    }

    /// <summary>合并高频调用：已有排队时只更新待应用角度，不再重复排队。</summary>
    private void ScheduleApply()
    {
        lock (_updateSync)
        {
            _hasPendingAngles = true;
            if (_disposed || !_loaded || _updatesSuspended || _updateQueued) return;
            _updateQueued = true;
        }
        Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(ApplyPendingAngles));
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
        var options = Model?.Options;
        if (!_hasAppliedAngles || options is null || options.JointResponseFrequencyHz <= 0 || options.JointMaxSpeedDegreesPerSecond <= 0)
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

        double[] target;
        lock (_updateSync) target = CaptureJointTargetsLocked();
        var options = Model?.Options;
        var settled = _smoother.Step(target, _joints, Math.Min(deltaSeconds, JointMotionSmoother.MaxFrameDeltaSeconds), options?.JointResponseFrequencyHz ?? 0, options?.JointMaxSpeedDegreesPerSecond ?? 0, options?.JointMaxAccelerationDegreesPerSecondSquared ?? 1e-3, JointPositionToleranceDegrees);
        var applyRate = options?.JointApplyRateHz ?? 0;
        if (applyRate <= 0 || (renderArgs.RenderingTime - _lastApplyTime).TotalSeconds >= 1.0 / applyRate || settled)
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
        for (var i = 0; i < angles.Length; i++) angles[i] = Math.Clamp(angles[i], _joints[i].Minimum, _joints[i].Maximum);
        return angles;
    }

    /// <summary>把角度写入关节状态并批量更新场景。</summary>
    private void ApplyAngles(double[] angles)
    {
        if (_disposed || _scene is null || _joints.Count != 6) return;
        for (var i = 0; i < _joints.Count; i++) _joints[i].Angle = angles[i];
        _scene.ApplyAll(_joints);
        RefreshOverlayState(throttled: true);
    }

    /// <summary>把加载状态写回 Model，供宿主界面绑定。</summary>
    private void SetStatus(string message)
    {
        if (Model is not null) Model.StatusMessage = message;
        RefreshOverlayState();
    }

    /// <summary>将宿主注入的浮层内容及其 DataContext 同步到独立于 ViewportPanel 的浮层状态。</summary>
    private void SyncHostOverlay()
    {
        if (_disposed) return;
        var content = OverlayContent;
        if (content is FrameworkElement hostElement) hostElement.DataContext = OverlayDataContext ?? DataContext;
        _overlayState.HostOverlayContent = content;
    }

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
        if (throttled && _lastOverlayRefreshTimestamp != 0 && (now - _lastOverlayRefreshTimestamp) / (double)Stopwatch.Frequency < OverlayJointRefreshIntervalSeconds) return;
        _lastOverlayRefreshTimestamp = now;

        var model = _boundModel ?? Model;
        var options = model?.Options;
        var adjusting = _scene?.IsUserAdjustingView == true;
        var weldAndOrbit = options is null ? string.Empty : $"{(options.ShowWeldBeam ? "焊接光：开启" : "焊接光：待机")}  ·  {(options.OrbitSpeedDegreesPerSecond == 0 ? "自转：已关闭" : adjusting ? $"自转：操作暂歇 ({options.OrbitSpeedDegreesPerSecond:0.#}°/s)" : $"自转：{options.OrbitSpeedDegreesPerSecond:0.#}°/s")}";
        var jointSummary = _loaded && _joints.Count == 6
            ? string.Join("  ", _joints.Select(j => $"{j.Name} {j.Angle,6:F1}°"))
            : model?.Joints is { Count: >= 6 } rj ? $"J1 {rj[0],6:F1}°  J2 {rj[1],6:F1}°  J3 {rj[2],6:F1}°  J4 {rj[3],6:F1}°  J5 {rj[4],6:F1}°  J6 {rj[5],6:F1}°" : string.Empty;
        _overlayState.Update(model?.StatusMessage ?? string.Empty, weldAndOrbit, jointSummary, _loaded, adjusting, IsLoaded && IsVisible && RenderView.Visibility == Visibility.Visible);
    }

    /// <summary>轻量化同步命令实现，供库内控件暴露 <see cref="ICommand"/>。</summary>
    private sealed class DelegateCommand(Action execute, Func<bool>? canExecute = null) : ICommand
    {
        /// <summary>可执行状态变化事件。</summary>
        public event EventHandler? CanExecuteChanged;
        /// <summary>判断命令当前是否可执行。</summary>
        public bool CanExecute(object? parameter) => canExecute?.Invoke() ?? true;
        /// <summary>执行命令关联动作。</summary>
        public void Execute(object? parameter) => execute();
        /// <summary>通知界面重新查询命令可执行状态。</summary>
        public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>三维视口内浮层条绑定的单一状态视图模型。</summary>
    private sealed class SimulationOverlayState : INotifyPropertyChanged
    {
        /// <summary>属性变更通知事件。</summary>
        public event PropertyChangedEventHandler? PropertyChanged;
        /// <summary>浮层左侧加载与提示状态文本。</summary>
        public string StatusMessage { get; private set => SetField(ref field, value); } = string.Empty;
        /// <summary>焊接光与相机自转组合摘要文本。</summary>
        public string WeldAndOrbitSummary { get; private set => SetField(ref field, value); } = string.Empty;
        /// <summary>六轴当前实时角度摘要文本。</summary>
        public string JointAnglesSummary { get; private set => SetField(ref field, value); } = string.Empty;
        /// <summary>是否显示加载状态提示条。</summary>
        public bool HasStatus { get; private set => SetField(ref field, value); }
        /// <summary>是否显示焊接光与自转状态摘要。</summary>
        public bool HasWeldAndOrbit { get; private set => SetField(ref field, value); }
        /// <summary>是否显示六轴角度实时读数条。</summary>
        public bool HasJointAngles { get; private set => SetField(ref field, value); }
        /// <summary>当前模型是否已完成加载。</summary>
        public bool IsLoaded { get; private set => SetField(ref field, value); }
        /// <summary>相机是否处于交互调整中，用于淡出浮层。</summary>
        public bool IsAdjusting { get; private set => SetField(ref field, value); }
        /// <summary>视口宿主控件当前是否处于可见区域内。</summary>
        public bool IsViewportVisible { get; private set => SetField(ref field, value); }
        /// <summary>宿主注入的三维视口内悬浮 HUD 内容。</summary>
        public object? HostOverlayContent { get; set => SetField(ref field, value); }

        /// <summary>一次性更新浮层展示的全部状态字段与可见性。</summary>
        public void Update(string statusMessage, string weldAndOrbitSummary, string jointAnglesSummary, bool isLoaded, bool isAdjusting, bool isViewportVisible)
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

        /// <summary>在字段值发生变化时更新并触发属性通知。</summary>
        private bool SetField<T>(ref T storage, T value, [CallerMemberName] string? propertyName = null)
        {
            if (EqualityComparer<T>.Default.Equals(storage, value)) return false;
            storage = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
            return true;
        }
    }
}
