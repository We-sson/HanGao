using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Macad.Interaction;
using Macad.Interaction.Panels;
using Macad.Occt;
using RobotSimulator.Models;

namespace RobotSimulator.Services;

/// <summary>加载进度：Completed/Total 为已处理部件数，Message 为当前部件说明。</summary>
public readonly record struct RobotLoadProgress(int Completed, int Total, string Message)
{
    public double Percent => Total == 0 ? 0 : Completed * 100.0 / Total;
}

/// <summary>
/// Macad（OpenCascade AIS）渲染栈的三维场景服务：相机、环绕动画、坐标轴、Tool/Work、焊接光。
/// 一个实例对应一个 <see cref="ViewportPanel"/>，Tab 切换后视口窗口会重建，
/// 因此不缓存 <c>V3d_View</c>，每次从 <see cref="InteractiveContext.Current"/> 现取。
/// </summary>
public sealed class RobotSceneService : IRobotSceneService
{
    // 统一按现场核显友好的 20 FPS 展示节拍 + 动态占空比上限（单帧耗时的 2.4 倍，下限 8 FPS），防止低配核显 GPU 顶满 100%。
    internal const double BaseAnimationIntervalSeconds = 1.0 / 20.0;
    internal const double MaxAdaptiveIntervalSeconds = 0.125;
    internal const double TargetDutyCycleMultiplier = 2.4;
    const double MinRedrawCooldown = 0.016;
    const double CameraResumeDelay = 2.0;
    const double FitMargin = 0.08;
    internal const double TopFitMargin = 0.07;
    internal const double BottomFitMargin = 0.14;
    internal const double SideFitMargin = 0.08;
    internal const double PerspectiveFovDegrees = 26.0;
    const double PerspectiveFitMarginFactor = 1.06;

    readonly ViewportPanel _panel;
    RobotSceneContent? _content;
    IReadOnlyList<RobotJointState>? _joints;
    V3d_View? _configuredView;
    V3d_View? _pbrEnvView;
    Graphic3d_RenderTransparentMethod? _savedTransparencyMethod;
    RenderQuality _quality = RenderQuality.High;
    CameraProjectionMode _projection = SimulationDefaults.CameraProjection;
    RealisticRenderParameters _realisticParameters = RealisticRenderParameters.Default;
    bool _eventsBound;
    bool _disposed;

    bool _orbitActive;
    bool _orbitPaused;
    bool _pointerHeld;
    bool _userAdjusting;
    bool _lastReportedAdjusting;
    double _orbitSpeed;
    double _orbitStartAngle;
    double _orbitElevation;
    double _orbitElapsed;
    long _lastOrbitFrame;
    double _weldElapsed;
    long _lastWeldFrame;
    long _lastInteraction;
    Pnt _orbitCenter = Pnt.Origin;

    bool _cameraTracked;
    Pnt _cameraEye;
    Pnt _cameraCenter;
    double _cameraScale;
    long _lastCameraChange;
    CameraViewState? _pendingCameraView;
    CameraViewState? _lastKnownCamera;
    bool _hasAppliedCamera;

    bool _pendingZoomAll;
    bool _pendingOrbitPose;
    bool _sceneDirty;
    long _lastRedrawTimestamp;
    double _avgRenderSeconds;
    Window? _hostWindow;
    (double Ox, double Oy, double Oz, double Ux, double Uy, double Uz)? _pendingEye;

    /// <summary>创建绑定指定视口面板的场景服务实例。</summary>
    public RobotSceneService(ViewportPanel panel)
    {
        _panel = panel ?? throw new ArgumentNullException(nameof(panel));
    }

    /// <summary>判断用户当前是否正在鼠标拖拽或触发了自动环绕冷却。</summary>
    public bool IsUserAdjustingView => _pointerHeld || _userAdjusting || (_orbitActive && _orbitPaused);

    internal event Action? AdjustingStateChanged;

    /// <summary>获取已映射到原生窗口且可用的三维视图；未就绪时返回 null。</summary>
    static V3d_View? ReadyView
    {
        get
        {
            try
            {
                var view = InteractiveContext.Current?.ViewportController?.V3dView;
                if (view is null) return null;
                var window = view.Window();
                return window is not null && window.IsMapped() ? view : null;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }

    /// <summary>获取当前 Macad 工作区的交互显示上下文。</summary>
    static AIS_InteractiveContext? AisContext
    {
        get
        {
            try
            {
                return InteractiveContext.Current?.WorkspaceController?.AisContext;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }

    /// <summary>初始化三维视口、绑定鼠标转盘控制及渲染帧回调。</summary>
    public void InitializeViewport()
    {
        MacadViewportBootstrap.EnsureContext();
        var context = InteractiveContext.Current;
        var workspace = context.WorkspaceController
            ?? throw new InvalidOperationException("Macad 工作区尚未就绪。");

        // 只读仿真视口使用项目约定的手势：左键绕模型中心 Z-up 转盘旋转、右键平移、滚轮缩放，不启用 Macad 的框选/选择。
        _panel.MouseControl = new RobotViewportMouseControl(OnPointerInteraction, OrbitByPointer)
        {
            ViewportController = context.ViewportController,
        };

        ApplyLighting(workspace.V3dViewer, ReadyView, _quality, _realisticParameters);
        workspace.AisContext.SetAutoActivateSelection(false);

        if (!_eventsBound)
        {
            _panel.IsVisibleChanged += OnPanelVisibilityChanged;
            _panel.Loaded += OnPanelLoaded;
            CompositionTarget.Rendering += OnRendering;
            _eventsBound = true;
        }
    }

    /// <summary>视口重新显示时重置相机配置状态并请求重新适配模型。</summary>
    void OnPanelVisibilityChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (_panel.IsVisible) ResetViewportTracking();
    }

    /// <summary>面板重载后清除旧视图缓存并请求重新适配视口。</summary>
    void OnPanelLoaded(object sender, RoutedEventArgs args) => ResetViewportTracking();

    /// <summary>复位视图配置与相机跟踪状态，在面板可见或加载完成时复用。</summary>
    void ResetViewportTracking()
    {
        _configuredView = null;
        _pbrEnvView = null;
        _hostWindow = null;
        _avgRenderSeconds = 0;
        _pendingZoomAll = true;
        _cameraTracked = false;
        _userAdjusting = false;
    }

    /// <summary>在后台解析机器人七个部件的 CAD 缓存，并在 UI 线程替换当前机器人场景。</summary>
    public async Task LoadRobotAsync(
        RobotConfiguration configuration,
        string modelId,
        IProgress<RobotLoadProgress>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        InitializeViewport();

        var parts = await Task.Run(() => RobotSceneContent.LoadParts(configuration, modelId, progress));
        ObjectDisposedException.ThrowIf(_disposed, this);

        var context = AisContext ?? throw new InvalidOperationException("Macad 交互上下文尚未就绪。");
        Attach(RobotSceneContent.Create(context, parts, configuration, UsesRealisticMechanical(_quality)));
    }

    /// <summary>在后台加载工具 CAD 模型并替换当前末端工具与 TCP 偏移。</summary>
    public Task LoadToolAsync(
        string toolId,
        ToolConfiguration configuration,
        IProgress<RobotLoadProgress>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return LoadAttachmentAsync(
            "Tool",
            configuration.ToolName,
            () => ModelResources.OpenTool(toolId, configuration.ModelFile),
            (owner, part) =>
            {
                owner.ReplaceTool(part);
                owner.SetToolTcp(configuration.Tcp);
            },
            progress);
    }

    /// <summary>在后台加载工装 CAD 模型并应用相对于机器人基坐标的安装位姿。</summary>
    public Task LoadWorkAsync(
        string workId,
        WorkConfiguration configuration,
        IProgress<RobotLoadProgress>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return LoadAttachmentAsync(
            "Work",
            configuration.WorkName,
            () => ModelResources.OpenWork(workId, configuration.ModelFile),
            (owner, part) =>
            {
                owner.ReplaceWork(part);
                owner.SetWorkPose(configuration.Pose);
            },
            progress);
    }

    /// <summary>Tool 与 Work 共用的异步读取与场景挂接模板，保持实例版本校验逻辑一致。</summary>
    async Task LoadAttachmentAsync(
        string partLabel,
        string displayName,
        Func<Stream> openStream,
        Action<RobotSceneContent, CadModelPart> applyAttachment,
        IProgress<RobotLoadProgress>? progress)
    {
        InitializeViewport();

        var owner = _content ?? throw new InvalidOperationException("请先加载机器人。");
        progress?.Report(new RobotLoadProgress(0, 1, $"正在读取 {partLabel}：{displayName}"));

        var part = await Task.Run(() =>
        {
            using var source = openStream();
            return CadModelPart.Load(partLabel, source);
        });

        if (_disposed || !ReferenceEquals(owner, _content))
            throw new ObjectDisposedException(nameof(RobotSceneService));

        applyAttachment(owner, part);
        if (_pendingCameraView is null) ZoomAll();
        progress?.Report(new RobotLoadProgress(1, 1, part.LoadMessage));
    }

    /// <summary>挂载新机器人场景并移交已有附件后释放旧场景。</summary>
    void Attach(RobotSceneContent content)
    {
        InitializeViewport();
        var previous = _content;
        if (ReferenceEquals(previous, content)) return;

        previous?.AdoptAttachmentsTo(content);
        _content = content;
        if (previous is not null) previous.Dispose();
        if (_pendingCameraView is null) ZoomAll();
    }

    /// <summary>批量更新全部关节角度并标记场景需要重绘。</summary>
    public void ApplyAll(IEnumerable<RobotJointState> joints)
    {
        ArgumentNullException.ThrowIfNull(joints);
        _joints = joints as IReadOnlyList<RobotJointState> ?? joints.ToList();
        _content?.SetJoints(_joints);
        // 合并到渲染节拍统一刷新，避免与 TickOrbit 同帧重复触发两遍三维重绘而拖慢上位机 UI 绑定。
        _sceneDirty = true;
    }

    /// <summary>单轴调节后触发运动链重算并请求视口重绘。</summary>
    public void ApplyJoint(RobotJointState joint)
    {
        ArgumentNullException.ThrowIfNull(joint);
        if (_content is null || _joints is null) return;
        _content.SetJoints(_joints);
        _sceneDirty = true;
    }

    /// <summary>控制底座、法兰与 TCP 三组参考坐标轴的显隐状态。</summary>
    public void SetCoordinateVisibility(bool showBaseAxes, bool showFlangeAxes, bool showTcpAxes)
    {
        _content?.SetCoordinateVisibility(showBaseAxes, showFlangeAxes, showTcpAxes);
        RequestRedraw();
    }

    /// <summary>控制末端焊接光束的显示或隐藏。</summary>
    public void SetWeldBeamVisible(bool visible)
    {
        _content?.SetWeldBeamVisible(visible);
        if (!visible && (_content is null || !_content.IsWeldTrailAnimating))
        {
            _lastWeldFrame = 0;
            _weldElapsed = 0;
        }
        RequestRedraw();
    }

    /// <summary>同步激光焦点 3D 立体焊道开关与实时出光状态。</summary>
    public void SetWeldTrailState(bool show, bool welding)
    {
        _content?.SetWeldTrailState(show, welding);
        if (_content is null || (!_content.IsWeldVisible && !_content.IsWeldTrailAnimating))
        {
            _lastWeldFrame = 0;
            _weldElapsed = 0;
        }
        RequestRedraw();
    }

    /// <summary>清空当前 3D 焊接痕迹。</summary>
    public void ClearWeldTrail()
    {
        _content?.ClearWeldTrail();
        if (_content is null || (!_content.IsWeldVisible && !_content.IsWeldTrailAnimating))
        {
            _lastWeldFrame = 0;
            _weldElapsed = 0;
        }
        RequestRedraw();
    }

    /// <summary>更新工具 TCP 相对于法兰的位姿矩阵并刷新视图。</summary>
    public void SetToolTcp(PoseConfiguration pose)
    {
        _content?.SetToolTcp(pose);
        RequestRedraw();
    }

    /// <summary>更新工装相对于机器人基坐标系的安装位姿并刷新视图。</summary>
    public void SetWorkPose(PoseConfiguration pose)
    {
        _content?.SetWorkPose(pose);
        RequestRedraw();
    }

    /// <summary>切换标准观察视角并停止自动环绕。</summary>
    public void SetView(RobotView view)
    {
        _orbitSpeed = 0;
        _orbitActive = false;
        _orbitPaused = false;
        _orbitElapsed = 0;
        _pendingOrbitPose = false;
        _pendingCameraView = null;

        var (ox, oy, oz, ux, uy, uz) = view switch
        {
            RobotView.Front => (0.0, -1.0, 0.0, 0.0, 0.0, 1.0),
            RobotView.Top => (0.0, 0.0, 1.0, 0.0, 1.0, 0.0),
            _ => (1.0, -1.0, 1.0, 0.0, 0.0, 1.0),
        };
        ApplyEyeDirection(ox, oy, oz, ux, uy, uz);
        NotifyAdjustingStateIfChanged();
    }

    /// <summary>将当前模型各部件投影居中并预留底部浮层留白后适配到视口窗口。</summary>
    public void ZoomAll()
    {
        _pendingZoomAll = true;
        if (ReadyView is not { } view) return;
        _pendingZoomAll = false;
        var camera = view.Camera();
        var backVec = new Vec(camera.Center(), camera.Eye());
        var unitBack = backVec.Magnitude() > 1e-9
            ? backVec.ToDir().ToVec()
            : new Vec(1, -1, 1).ToDir().ToVec();
        FitCameraToModel(view, unitBack, camera.Up());
        UpdateCoordinateScale();
        view.Redraw();
        _hasAppliedCamera = true;
        RememberCamera(view);
    }

    /// <summary>设置相机自动环绕速度、起始方位角及固定仰角。</summary>
    public void SetOrbit(double speedDegreesPerSecond, double startAngleDegrees, double elevationDegrees)
    {
        if (!double.IsFinite(speedDegreesPerSecond)
            || !double.IsFinite(startAngleDegrees)
            || !double.IsFinite(elevationDegrees))
            throw new ArgumentException("相机环绕参数必须为有限数值。");

        _orbitSpeed = speedDegreesPerSecond;
        _orbitStartAngle = startAngleDegrees;
        _orbitElevation = elevationDegrees;
        _orbitElapsed = 0;
        _lastOrbitFrame = 0;
        _orbitPaused = false;
        _userAdjusting = false;
        _pendingCameraView = null;
        _orbitActive = speedDegreesPerSecond != 0;
        ApplyOrbitPose();
        NotifyAdjustingStateIfChanged();
    }

    /// <summary>读取当前三维相机的位置、焦点、上方向与正交缩放尺度；视口未就绪时回退最近一次已确认位姿。</summary>
    public CameraViewState? CaptureCameraView()
    {
        if (ReadyView is { } view && _hasAppliedCamera && ReadCameraState(view) is { } current)
            return current;

        return _lastKnownCamera;
    }

    /// <summary>恢复已保存的三维相机位置与缩放尺度；视口未映射时暂存并在首帧应用。</summary>
    public void SetCameraView(CameraViewState viewState)
    {
        ArgumentNullException.ThrowIfNull(viewState);
        if (!viewState.IsValid())
            throw new ArgumentException("自定义相机视角参数无效。", nameof(viewState));

        _orbitElapsed = 0;
        _lastOrbitFrame = 0;
        _orbitPaused = false;
        _userAdjusting = false;

        if (ReadyView is not { } view)
        {
            _pendingCameraView = viewState;
            _pendingEye = null;
            _pendingOrbitPose = false;
            _pendingZoomAll = false;
            _lastKnownCamera = viewState;
            return;
        }

        _pendingCameraView = null;
        _pendingEye = null;
        _pendingOrbitPose = false;
        _pendingZoomAll = false;
        ApplyCameraViewCore(view, viewState);
        NotifyAdjustingStateIfChanged();
    }

    /// <summary>只更新相机自动环绕速度，不重置当前视角位置与缩放。</summary>
    public void SetOrbitSpeed(double speedDegreesPerSecond)
    {
        if (!double.IsFinite(speedDegreesPerSecond))
            throw new ArgumentException("相机自转速度必须为有限数值。", nameof(speedDegreesPerSecond));

        _orbitSpeed = speedDegreesPerSecond;
        _orbitElapsed = 0;
        _lastOrbitFrame = 0;
        _orbitPaused = false;
        _userAdjusting = false;
        _orbitActive = speedDegreesPerSecond != 0;
        NotifyAdjustingStateIfChanged();
    }

    /// <summary>切换多重采样、灯光着色、物理材质及超采样画质并重绘视口。</summary>
    public void SetRenderQuality(RenderQuality quality)
    {
        _quality = quality;
        _content?.SetRealisticAppearance(UsesRealisticMechanical(quality));
        var view = ReadyView;
        if (view is null) return;
        ApplyQuality(view, quality);
        view.Redraw();
    }

    /// <summary>实时更新写实机械（PBR）档位的多组棚拍光源、表面反射、粗糙度与曝光微调参数，无需重载模型。</summary>
    public void SetRealisticParameters(RealisticRenderParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        _realisticParameters = parameters.Clamp();
        RealisticRenderStyle.ApplyShaderParameters(_realisticParameters);

        var view = ReadyView;
        if (view is null || !UsesRealisticMechanical(_quality)) return;

        var renderParams = view.ChangeRenderingParams();
        renderParams.Exposure = _realisticParameters.Exposure;
        renderParams.WhitePoint = _realisticParameters.WhitePoint;

        var viewer = view.Viewer();
        if (RealisticRenderStyle.UpdateLights(viewer, _realisticParameters))
        {
            viewer.UpdateLights();
            foreach (var targetView in CollectViews(viewer, view))
            {
                targetView.UpdateLights();
            }
        }
        else
        {
            ApplyLighting(viewer, view, _quality, _realisticParameters);
        }

        _sceneDirty = false;
        view.Redraw();
        _lastRedrawTimestamp = Stopwatch.GetTimestamp();
    }

    /// <summary>在正交与 26° 长焦透视投影之间无损切换，保持当前观察方向、焦点与画面覆盖比例不变。</summary>
    public void SetCameraProjection(CameraProjectionMode projection)
    {
        if (_projection == projection) return;
        _projection = projection;

        var view = ReadyView;
        if (view is null) return;

        var camera = view.Camera();
        var aspect = ResolveViewportAspect(view);
        var equivalentScale = camera.IsOrthographic()
            ? camera.Scale()
            : ComputeEquivalentOrthoScale(camera.Distance(), aspect, camera.FOVy());

        ApplyProjectionToCamera(camera, aspect, equivalentScale, _projection);
        view.SetCamera(camera);
        view.ZFitAll();
        UpdateCoordinateScale();
        _sceneDirty = false;
        view.Redraw();
        _lastRedrawTimestamp = Stopwatch.GetTimestamp();
        RememberCamera(view);
    }

    /// <summary>将正交尺度换算为 26° 长焦透视相机在焦点平面保持等高构图所需的视距。</summary>
    internal static double ComputePerspectiveDistance(
        double orthoScale,
        double aspect = 1.0,
        double fovDegrees = PerspectiveFovDegrees)
    {
        var safeAspect = double.IsFinite(aspect) && aspect > 1e-4 ? aspect : 1.0;
        var safeScale = double.IsFinite(orthoScale) && orthoScale > 1e-6 ? orthoScale : 1000.0;
        var viewHeight = safeAspect >= 1.0 ? safeScale : safeScale / safeAspect;
        var halfFovRad = Math.Clamp(fovDegrees, 5.0, 120.0) * 0.5 * Math.PI / 180.0;
        return viewHeight / (2.0 * Math.Tan(halfFovRad));
    }

    /// <summary>将透视相机视距反算回等价正交尺度，保证 CameraViewState 持久化往返无损。</summary>
    internal static double ComputeEquivalentOrthoScale(
        double perspectiveDistance,
        double aspect = 1.0,
        double fovDegrees = PerspectiveFovDegrees)
    {
        var safeAspect = double.IsFinite(aspect) && aspect > 1e-4 ? aspect : 1.0;
        var safeDistance = double.IsFinite(perspectiveDistance) && perspectiveDistance > 1e-6 ? perspectiveDistance : 1000.0;
        var halfFovRad = Math.Clamp(fovDegrees, 5.0, 120.0) * 0.5 * Math.PI / 180.0;
        var viewHeight = 2.0 * safeDistance * Math.Tan(halfFovRad);
        return safeAspect >= 1.0 ? viewHeight : viewHeight * safeAspect;
    }

    static void ApplyProjectionToCamera(
        Graphic3d_Camera camera,
        double aspect,
        double equivalentOrthoScale,
        CameraProjectionMode projection)
    {
        if (projection == CameraProjectionMode.Perspective)
        {
            var center = camera.Center();
            var backVec = new Vec(center, camera.Eye());
            var backUnit = backVec.Magnitude() > 1e-9
                ? backVec.ToDir().ToVec()
                : new Vec(1, -1, 1).ToDir().ToVec();
            var distance = ComputePerspectiveDistance(equivalentOrthoScale, aspect);
            camera.SetProjectionType(Graphic3d_Camera.Projection.Perspective);
            camera.SetFOVy(PerspectiveFovDegrees);
            camera.SetEyeAndCenter(center.Translated(backUnit.Multiplied(distance)), center);
            return;
        }

        camera.SetProjectionType(Graphic3d_Camera.Projection.Orthographic);
        camera.SetScale(equivalentOrthoScale);
    }

    // ── 内部：原生鼠标操作检测 ─────────────────────────────────────────

    /// <summary>记录鼠标按下/释放交互并暂停自动环绕。</summary>
    void OnPointerInteraction(bool pointerHeld)
    {
        var now = Stopwatch.GetTimestamp();
        _pointerHeld = pointerHeld;
        _orbitPaused = true;
        _orbitElapsed = 0;
        _lastInteraction = now;
        _lastOrbitFrame = now;
        _userAdjusting = true;
        _lastCameraChange = now;
        NotifyAdjustingStateIfChanged();
    }

    /// <summary>仅当视角交互状态变化时才通知外层浮层刷新。</summary>
    void NotifyAdjustingStateIfChanged()
    {
        var current = IsUserAdjustingView;
        if (current == _lastReportedAdjusting) return;
        _lastReportedAdjusting = current;
        AdjustingStateChanged?.Invoke();
    }

    /// <summary>检测当前是否仍有任意鼠标键处于按下状态。</summary>
    static bool IsAnyMouseButtonPressed()
        => Mouse.LeftButton == MouseButtonState.Pressed
           || Mouse.RightButton == MouseButtonState.Pressed
           || Mouse.MiddleButton == MouseButtonState.Pressed;

    /// <summary>
    /// 在按键交互之外继续比对相机状态，兜底覆盖非鼠标控制路径导致的视角变化。
    /// </summary>
    bool DetectUserCameraChange(V3d_View view)
    {
        if (!_cameraTracked)
        {
            RememberCamera(view);
            return false;
        }

        var camera = view.Camera();
        var now = Stopwatch.GetTimestamp();
        if (!SamePoint(camera.Eye(), _cameraEye)
            || !SamePoint(camera.Center(), _cameraCenter)
            || Math.Abs(camera.Scale() - _cameraScale) > Math.Max(1e-9, Math.Abs(_cameraScale) * 1e-9))
        {
            _userAdjusting = true;
            _lastCameraChange = now;
            _hasAppliedCamera = true;
            RememberCamera(view);
            return true;
        }

        if (_userAdjusting
            && (now - _lastCameraChange) / (double)Stopwatch.Frequency > CameraResumeDelay)
            _userAdjusting = false;
        return false;
    }

    /// <summary>同步最新跟踪的相机位姿基准，供内部检测用户拖拽使用，不改写已保存的重构视角。</summary>
    void TrackCamera(V3d_View view)
    {
        var camera = view.Camera();
        _cameraEye = camera.Eye();
        _cameraCenter = camera.Center();
        _cameraScale = camera.Scale();
        _cameraTracked = true;
    }

    /// <summary>记录当前相机位姿，用于识别后续外部相机变化并在重建视口后保持视角。</summary>
    void RememberCamera(V3d_View view)
    {
        TrackCamera(view);
        if (_hasAppliedCamera && ReadCameraState(view) is { } state)
            _lastKnownCamera = state;
    }

    /// <summary>从 OCCT 相机读取并校验完整位姿与等价正交缩放快照；未构成有效视锥时返回 null。</summary>
    static CameraViewState? ReadCameraState(V3d_View view)
    {
        var camera = view.Camera();
        var eye = camera.Eye();
        var center = camera.Center();
        var up = camera.OrthogonalizedUp();
        var scale = camera.IsOrthographic()
            ? camera.Scale()
            : ComputeEquivalentOrthoScale(camera.Distance(), ResolveViewportAspect(view), camera.FOVy());
        var state = new CameraViewState(
            eye.X, eye.Y, eye.Z,
            center.X, center.Y, center.Z,
            up.X, up.Y, up.Z,
            scale);
        return state.IsValid() ? state : null;
    }

    /// <summary>在浮点容差内比较两个三维坐标点是否重合。</summary>
    static bool SamePoint(Pnt a, Pnt b)
        => Math.Abs(a.X - b.X) <= 1e-6
           && Math.Abs(a.Y - b.Y) <= 1e-6
           && Math.Abs(a.Z - b.Z) <= 1e-6;

    // ── 视口/相机 ─────────────────────────────────────────────────────

    /// <summary>根据近期单帧渲染耗时计算自适应动画刷新间隔，使自动环绕与焊花动画的 GPU 占空比稳定控制在安全余量内。</summary>
    internal static double ComputeAdaptiveFrameInterval(double averageRenderSeconds)
    {
        if (!double.IsFinite(averageRenderSeconds) || averageRenderSeconds <= 0.0)
            return BaseAnimationIntervalSeconds;

        return Math.Clamp(
            averageRenderSeconds * TargetDutyCycleMultiplier,
            BaseAnimationIntervalSeconds,
            MaxAdaptiveIntervalSeconds);
    }

    /// <summary>判断宿主窗口是否已最小化；最小化期间暂停所有自动环绕、焊花与视口重绘以实现零 GPU 占用。</summary>
    bool IsHostWindowMinimized()
    {
        _hostWindow ??= Window.GetWindow(_panel);
        return _hostWindow is { WindowState: WindowState.Minimized };
    }

    /// <summary>执行一次实测耗时的三维视口重绘并更新指数滑动渲染时间，为现场核显动态占空比节流提供依据。</summary>
    void RedrawViewMeasured(V3d_View view)
    {
        var start = Stopwatch.GetTimestamp();
        view.Redraw();
        var end = Stopwatch.GetTimestamp();
        _lastRedrawTimestamp = end;

        var elapsed = (end - start) / (double)Stopwatch.Frequency;
        if (double.IsFinite(elapsed) && elapsed > 0.0 && elapsed < 1.0)
        {
            _avgRenderSeconds = _avgRenderSeconds <= 0.0
                ? elapsed
                : _avgRenderSeconds * 0.75 + elapsed * 0.25;
        }
    }

    /// <summary>每渲染帧推进视图初始化、相机交互检测、自动环绕与按占空比自适应节流的重绘。</summary>
    void OnRendering(object? sender, EventArgs args)
    {
        if (_disposed || !_panel.IsVisible || IsHostWindowMinimized()) return;

        var view = ReadyView;
        if (view is null) return;

        if (!ReferenceEquals(view, _configuredView))
        {
            ApplyViewSettings(view);
            _configuredView = view;
            if (_pendingCameraView is { } pendingCamera)
            {
                _pendingCameraView = null;
                _pendingZoomAll = false;
                ApplyCameraViewCore(view, pendingCamera);
            }
            else if (_pendingEye is { } eye)
            {
                _pendingEye = null;
                _pendingZoomAll = false;
                ApplyEyeDirectionCore(view, eye.Ox, eye.Oy, eye.Oz, eye.Ux, eye.Uy, eye.Uz);
            }
            else if (_pendingOrbitPose)
            {
                ApplyOrbitPose();
            }
            else if (_lastKnownCamera is { } restoredCamera)
            {
                _pendingZoomAll = false;
                ApplyCameraViewCore(view, restoredCamera);
            }
            else if (_pendingZoomAll)
            {
                ZoomAll();
            }
        }

        if (_pointerHeld && !IsAnyMouseButtonPressed())
        {
            _pointerHeld = false;
            var releaseNow = Stopwatch.GetTimestamp();
            _lastInteraction = releaseNow;
            _lastCameraChange = releaseNow;
        }

        if (DetectUserCameraChange(view))
        {
            _orbitPaused = true;
            _orbitElapsed = 0;
            _lastInteraction = Stopwatch.GetTimestamp();
            UpdateCoordinateScale();
            RequestRedraw();
        }

        var frameInterval = ComputeAdaptiveFrameInterval(_avgRenderSeconds);
        TickWeldEffect(frameInterval);
        TickOrbit(view, frameInterval);
        if (_sceneDirty)
        {
            var now = Stopwatch.GetTimestamp();
            if ((now - _lastRedrawTimestamp) / (double)Stopwatch.Frequency >= frameInterval)
            {
                _sceneDirty = false;
                RedrawViewMeasured(view);
            }
        }
        NotifyAdjustingStateIfChanged();
    }

    /// <summary>初始化视图画质档位、对应渐变背景与当前相机投影模式。</summary>
    void ApplyViewSettings(V3d_View view)
    {
        view.SetImmediateUpdate(false);
        ApplyQuality(view, _quality);

        var camera = view.Camera();
        if (_projection == CameraProjectionMode.Perspective)
        {
            camera.SetProjectionType(Graphic3d_Camera.Projection.Perspective);
            camera.SetFOVy(PerspectiveFovDegrees);
        }
        else
        {
            camera.SetProjectionType(Graphic3d_Camera.Projection.Orthographic);
        }
        view.SetCamera(camera);
        view.Redraw();
        TrackCamera(view);
    }

    /// <summary>按观察方向向量设置相机；视图尚未映射时暂存并在首帧应用。</summary>
    void ApplyEyeDirection(double ox, double oy, double oz, double ux, double uy, double uz)
    {
        var view = ReadyView;
        if (view is null)
        {
            _pendingEye = (ox, oy, oz, ux, uy, uz);
            _pendingOrbitPose = false;
            _pendingZoomAll = false;
            return;
        }
        ApplyEyeDirectionCore(view, ox, oy, oz, ux, uy, uz);
    }

    /// <summary>归一化观察向量并定位正交相机。</summary>
    void ApplyEyeDirectionCore(V3d_View view, double ox, double oy, double oz, double ux, double uy, double uz)
    {
        var length = Math.Sqrt(ox * ox + oy * oy + oz * oz);
        if (length <= 1e-12) return;

        ApplyCameraPose(view, new Vec(ox / length, oy / length, oz / length), new Dir(ux, uy, uz));
    }

    /// <summary>根据起始方位角与固定仰角计算初始环绕相机位置。</summary>
    void ApplyOrbitPose()
    {
        var view = ReadyView;
        if (view is null)
        {
            _pendingOrbitPose = true;
            _pendingEye = null;
            _pendingZoomAll = false;
            return;
        }
        _pendingOrbitPose = false;
        _pendingZoomAll = false;

        var azimuth = _orbitStartAngle * Math.PI / 180.0;
        var elevation = Math.Clamp(_orbitElevation, -85.0, 85.0) * Math.PI / 180.0;
        var direction = new Vec(
            Math.Cos(elevation) * Math.Cos(azimuth),
            Math.Cos(elevation) * Math.Sin(azimuth),
            Math.Sin(elevation));
        ApplyCameraPose(view, direction, new Dir(0, 0, 1));
    }

    /// <summary>按给定单位观测方向与上方向定位正交相机并逐部件投影适配视口。</summary>
    void ApplyCameraPose(V3d_View view, Vec unitOffsetDirection, Dir up)
    {
        FitCameraToModel(view, unitOffsetDirection, up);
        UpdateCoordinateScale();
        _sceneDirty = false;
        view.Redraw();
        _lastRedrawTimestamp = Stopwatch.GetTimestamp();
        _hasAppliedCamera = true;
        RememberCamera(view);
    }

    /// <summary>将持久化相机坐标、焦点、正交化上方向与缩放尺度写入当前投影模式相机并刷新像素比例。</summary>
    void ApplyCameraViewCore(V3d_View view, CameraViewState viewState)
    {
        var eye = new Pnt(viewState.EyeX, viewState.EyeY, viewState.EyeZ);
        var center = new Pnt(viewState.CenterX, viewState.CenterY, viewState.CenterZ);
        var orthogonalUp = OrthogonalizeUp(eye, center, new Vec(viewState.UpX, viewState.UpY, viewState.UpZ));
        var camera = view.Camera();
        if (_projection == CameraProjectionMode.Perspective)
        {
            var backVec = new Vec(center, eye);
            var backUnit = backVec.Magnitude() > 1e-9
                ? backVec.ToDir().ToVec()
                : new Vec(1, -1, 1).ToDir().ToVec();
            var distance = ComputePerspectiveDistance(viewState.Scale, ResolveViewportAspect(view));
            camera.SetProjectionType(Graphic3d_Camera.Projection.Perspective);
            camera.SetFOVy(PerspectiveFovDegrees);
            camera.SetEyeAndCenter(center.Translated(backUnit.Multiplied(distance)), center);
            camera.SetUp(orthogonalUp);
        }
        else
        {
            camera.SetProjectionType(Graphic3d_Camera.Projection.Orthographic);
            camera.SetEyeAndCenter(eye, center);
            camera.SetUp(orthogonalUp);
            camera.SetScale(viewState.Scale);
        }
        view.SetCamera(camera);
        view.ZFitAll();
        _orbitCenter = ComputeModelOrbitPivot();
        UpdateCoordinateScale();
        _sceneDirty = false;
        view.Redraw();
        _lastRedrawTimestamp = Stopwatch.GetTimestamp();
        _hasAppliedCamera = true;
        RememberCamera(view);
    }

    /// <summary>将上方向投影到垂直于视线方向的正交平面并归一化，避免 OCCT 直接写入非正交 Up 导致视口偏移。</summary>
    static Dir OrthogonalizeUp(Pnt eye, Pnt center, Vec rawUp)
    {
        var viewVec = new Vec(eye, center);
        if (viewVec.Magnitude() <= 1e-9) return new Dir(0, 0, 1);

        var viewUnit = viewVec.ToDir().ToVec();
        var dot = rawUp.Dot(viewUnit);
        var projected = new Vec(
            rawUp.X - dot * viewUnit.X,
            rawUp.Y - dot * viewUnit.Y,
            rawUp.Z - dot * viewUnit.Z);
        if (projected.Magnitude() > 1e-9) return projected.ToDir();

        var fallback = Math.Abs(viewUnit.Z) < 0.9 ? new Vec(0, 0, 1) : new Vec(0, 1, 0);
        var right = viewUnit.Crossed(fallback);
        return right.Magnitude() > 1e-9 ? right.Crossed(viewUnit).ToDir() : new Dir(0, 0, 1);
    }

    /// <summary>计算当前装配体包围盒几何中心，用作转盘环绕与自定义视角的旋转基准点。</summary>
    Pnt ComputeModelOrbitPivot()
    {
        var corners = _content?.GetModelCorners();
        if (corners is not { Count: > 0 }) return Pnt.Origin;

        var minX = double.PositiveInfinity;
        var maxX = double.NegativeInfinity;
        var minY = double.PositiveInfinity;
        var maxY = double.NegativeInfinity;
        var minZ = double.PositiveInfinity;
        var maxZ = double.NegativeInfinity;
        for (var i = 0; i < corners.Count; i++)
        {
            var corner = corners[i];
            if (corner.X < minX) minX = corner.X;
            if (corner.X > maxX) maxX = corner.X;
            if (corner.Y < minY) minY = corner.Y;
            if (corner.Y > maxY) maxY = corner.Y;
            if (corner.Z < minZ) minZ = corner.Z;
            if (corner.Z > maxZ) maxZ = corner.Z;
        }
        return new Pnt((minX + maxX) * 0.5, (minY + maxY) * 0.5, (minZ + maxZ) * 0.5);
    }

    /// <summary>基于真实部件包围盒角点做紧致构图（支持正交与 26° 长焦透视）；无部件时回退到默认边距 FitAll。</summary>
    void FitCameraToModel(V3d_View view, Vec unitOffsetDirection, Dir up)
    {
        var aspect = ResolveViewportAspect(view);
        var corners = _content?.GetModelCorners();
        if (corners is { Count: > 0 })
        {
            var (eye, center, screenUp, scale, orbitPivot) = ComputeOrthographicFraming(
                corners,
                unitOffsetDirection,
                up,
                aspect);
            var camera = view.Camera();
            if (_projection == CameraProjectionMode.Perspective)
            {
                var backUnit = new Vec(center, eye).ToDir().ToVec();
                var distance = ComputePerspectiveDistance(scale * PerspectiveFitMarginFactor, aspect);
                camera.SetProjectionType(Graphic3d_Camera.Projection.Perspective);
                camera.SetFOVy(PerspectiveFovDegrees);
                camera.SetEyeAndCenter(center.Translated(backUnit.Multiplied(distance)), center);
                camera.SetUp(screenUp);
            }
            else
            {
                camera.SetProjectionType(Graphic3d_Camera.Projection.Orthographic);
                camera.SetEyeAndCenter(eye, center);
                camera.SetUp(screenUp);
                camera.SetScale(scale);
            }
            view.SetCamera(camera);
            view.ZFitAll();
            _orbitCenter = orbitPivot;
            return;
        }

        var fallbackCamera = view.Camera();
        var fallbackBack = unitOffsetDirection.Magnitude() > 1e-9
            ? unitOffsetDirection.ToDir().ToVec()
            : new Vec(1, -1, 1).ToDir().ToVec();
        if (_projection == CameraProjectionMode.Perspective)
        {
            fallbackCamera.SetProjectionType(Graphic3d_Camera.Projection.Perspective);
            fallbackCamera.SetFOVy(PerspectiveFovDegrees);
        }
        else
        {
            fallbackCamera.SetProjectionType(Graphic3d_Camera.Projection.Orthographic);
        }
        fallbackCamera.SetEyeAndCenter(Pnt.Origin.Translated(fallbackBack.Multiplied(2000.0)), Pnt.Origin);
        fallbackCamera.SetUp(up);
        view.SetCamera(fallbackCamera);
        view.FitAll(FitMargin, false);
        view.ZFitAll();
        _orbitCenter = Pnt.Origin;
    }

    /// <summary>解析当前视口宽高比，优先取原生窗口比例，缺失时回退相机比例。</summary>
    static double ResolveViewportAspect(V3d_View view)
    {
        if (view.Window() is { } window)
        {
            var windowRatio = window.Ratio();
            if (double.IsFinite(windowRatio) && windowRatio > 1e-4) return windowRatio;
        }

        var cameraAspect = view.Camera().Aspect();
        return double.IsFinite(cameraAspect) && cameraAspect > 1e-4 ? cameraAspect : 1.0;
    }

    /// <summary>
    /// 按给定观察方向与屏幕宽高比，对全部真实部件顶点做正交投影构图，
    /// 并通过不对称上下边距把模型整体向上抬升以避开底部状态浮层。
    /// </summary>
    internal static (Pnt Eye, Pnt Center, Dir Up, double Scale, Pnt OrbitPivot) ComputeOrthographicFraming(
        IReadOnlyList<Pnt> corners,
        Vec unitOffsetDirection,
        Dir desiredUp,
        double aspect,
        double topMargin = TopFitMargin,
        double bottomMargin = BottomFitMargin,
        double sideMargin = SideFitMargin)
    {
        if (corners.Count == 0)
            return (new Pnt(1000, -1000, 1000), Pnt.Origin, new Dir(0, 0, 1), 2000.0, Pnt.Origin);

        var backDir = unitOffsetDirection.Magnitude() > 1e-9
            ? unitOffsetDirection.ToDir().ToVec()
            : new Vec(1, -1, 1).ToDir().ToVec();
        var viewDir = backDir.Reversed();

        var rightRaw = viewDir.Crossed(desiredUp.ToVec());
        if (rightRaw.Magnitude() <= 1e-6)
        {
            var fallbackUp = Math.Abs(viewDir.Z) < 0.9 ? new Vec(0, 0, 1) : new Vec(0, 1, 0);
            rightRaw = viewDir.Crossed(fallbackUp);
        }
        var right = rightRaw.ToDir().ToVec();
        var screenUp = right.Crossed(viewDir).ToDir().ToVec();

        var minU = double.PositiveInfinity;
        var maxU = double.NegativeInfinity;
        var minV = double.PositiveInfinity;
        var maxV = double.NegativeInfinity;
        var minD = double.PositiveInfinity;
        var maxD = double.NegativeInfinity;
        var minX = double.PositiveInfinity;
        var maxX = double.NegativeInfinity;
        var minY = double.PositiveInfinity;
        var maxY = double.NegativeInfinity;
        var minZ = double.PositiveInfinity;
        var maxZ = double.NegativeInfinity;

        for (var i = 0; i < corners.Count; i++)
        {
            var corner = corners[i];
            var vec = new Vec(corner.X, corner.Y, corner.Z);
            var u = vec.Dot(right);
            var v = vec.Dot(screenUp);
            var d = vec.Dot(backDir);

            if (u < minU) minU = u;
            if (u > maxU) maxU = u;
            if (v < minV) minV = v;
            if (v > maxV) maxV = v;
            if (d < minD) minD = d;
            if (d > maxD) maxD = d;

            if (corner.X < minX) minX = corner.X;
            if (corner.X > maxX) maxX = corner.X;
            if (corner.Y < minY) minY = corner.Y;
            if (corner.Y > maxY) maxY = corner.Y;
            if (corner.Z < minZ) minZ = corner.Z;
            if (corner.Z > maxZ) maxZ = corner.Z;
        }

        var width = Math.Max(1.0, maxU - minU);
        var height = Math.Max(1.0, maxV - minV);
        var depth = Math.Max(1.0, maxD - minD);
        var uMid = (minU + maxU) * 0.5;
        var vMid = (minV + maxV) * 0.5;
        var dMid = (minD + maxD) * 0.5;

        var usableW = Math.Max(0.1, 1.0 - 2.0 * sideMargin);
        var usableH = Math.Max(0.1, 1.0 - topMargin - bottomMargin);
        var safeAspect = double.IsFinite(aspect) && aspect > 1e-4 ? aspect : 1.0;

        var viewHeight = Math.Max(10.0, Math.Max(height / usableH, (width / usableW) / safeAspect));
        var scale = safeAspect >= 1.0 ? viewHeight : viewHeight * safeAspect;

        // 相机中心沿屏幕上方向下微移，使模型整体上移，留出底部状态浮层安全区间。
        var verticalShift = (bottomMargin - topMargin) * 0.5 * viewHeight;
        var centerVec = right.Multiplied(uMid)
            .Added(screenUp.Multiplied(vMid - verticalShift))
            .Added(backDir.Multiplied(dMid));
        var center = new Pnt(centerVec.X, centerVec.Y, centerVec.Z);

        var eyeDistance = Math.Max(100.0, Math.Max(depth, Math.Max(width, height)) * 1.5);
        var eye = center.Translated(backDir.Multiplied(eyeDistance));
        var orbitPivot = new Pnt((minX + maxX) * 0.5, (minY + maxY) * 0.5, (minZ + maxZ) * 0.5);

        return (eye, center, screenUp.ToDir(), scale, orbitPivot);
    }

    /// <summary>按自适应占空比节拍推进电弧闪烁、飞溅火星及焊道余温退火动画，休眠时零重绘开销。</summary>
    void TickWeldEffect(double frameInterval)
    {
        if (_content is null || (!_content.IsWeldVisible && !_content.IsWeldTrailAnimating))
        {
            _lastWeldFrame = 0;
            _weldElapsed = 0;
            return;
        }

        var now = Stopwatch.GetTimestamp();
        if (_lastWeldFrame == 0)
        {
            _lastWeldFrame = now;
            return;
        }

        var delta = (now - _lastWeldFrame) / (double)Stopwatch.Frequency;
        _lastWeldFrame = now;
        _weldElapsed += Math.Clamp(delta, 0.0, 0.15);
        if (_weldElapsed < frameInterval) return;

        var changed = _content.AdvanceWeldEffect(_weldElapsed);
        _weldElapsed = 0;
        if (changed) _sceneDirty = true;
    }

    /// <summary>按自适应占空比节拍推进相机绕模型中心的自动旋转，在用户操作后延时恢复。</summary>
    void TickOrbit(V3d_View view, double frameInterval)
    {
        if (!_orbitActive || _orbitSpeed == 0) return;

        var now = Stopwatch.GetTimestamp();
        if (_pointerHeld)
        {
            _lastInteraction = now;
            _lastOrbitFrame = now;
            _orbitElapsed = 0;
            return;
        }
        if (_orbitPaused)
        {
            var idle = (now - _lastInteraction) / (double)Stopwatch.Frequency;
            if (idle < CameraResumeDelay)
            {
                _lastOrbitFrame = now;
                return;
            }
            _orbitPaused = false;
            _lastOrbitFrame = now;
            _orbitElapsed = 0;
            return;
        }

        if (_lastOrbitFrame == 0)
        {
            _lastOrbitFrame = now;
            return;
        }

        var delta = (now - _lastOrbitFrame) / (double)Stopwatch.Frequency;
        _lastOrbitFrame = now;
        _orbitElapsed += Math.Clamp(delta, 0.0, 0.15);
        if (_orbitElapsed < frameInterval) return;
        if (_lastRedrawTimestamp != 0
            && (now - _lastRedrawTimestamp) / (double)Stopwatch.Frequency < Math.Max(MinRedrawCooldown, frameInterval * 0.85))
            return;

        var degrees = _orbitSpeed * _orbitElapsed;
        _orbitElapsed = 0;
        if (!double.IsFinite(degrees) || Math.Abs(degrees) <= 1e-9) return;

        var camera = view.Camera();
        var center = camera.Center();
        var eye = camera.Eye();
        var dx = eye.X - center.X;
        var dy = eye.Y - center.Y;
        var dz = eye.Z - center.Z;
        if (dx * dx + dy * dy <= Math.Max(1e-6, dz * dz * 1e-4)) return;

        ApplyCameraOrbit(view, degrees, 0.0, measureRenderTime: true);
    }

    /// <summary>响应鼠标左键转盘拖拽，按 Z-up 约束绕模型中心即时旋转相机。</summary>
    internal void OrbitByPointer(double yawDegrees, double pitchDegrees)
    {
        var view = ReadyView;
        if (view is null) return;
        ApplyCameraOrbit(view, yawDegrees, pitchDegrees, measureRenderTime: false);
    }

    /// <summary>绕 <see cref="_orbitCenter"/> 旋转相机并刷新像素比例、重绘与冷却时间戳，供鼠标拖拽和自动环绕共用。</summary>
    void ApplyCameraOrbit(V3d_View view, double yawDegrees, double pitchDegrees, bool measureRenderTime)
    {
        var camera = view.Camera();
        var (nextEye, nextCenter, nextUp) = OrbitCameraAroundPivot(
            camera.Eye(),
            camera.Center(),
            camera.Up(),
            _orbitCenter,
            yawDegrees,
            pitchDegrees);

        camera.SetEyeAndCenter(nextEye, nextCenter);
        camera.SetUp(nextUp);
        view.SetCamera(camera);
        if (!camera.IsOrthographic())
            view.ZFitAll();
        UpdateCoordinateScale();
        _sceneDirty = false;
        if (measureRenderTime)
        {
            RedrawViewMeasured(view);
        }
        else
        {
            view.Redraw();
            _lastRedrawTimestamp = Stopwatch.GetTimestamp();
        }
        RememberCamera(view);
    }

    /// <summary>
    /// 绕 <paramref name="pivot"/> 执行 Z-up 转盘旋转（先沿水平右轴俯仰并限制仰角在 ±89°，再绕世界 Z 轴偏航，最后消除滚转）。
    /// </summary>
    internal static (Pnt Eye, Pnt Center, Dir Up) OrbitCameraAroundPivot(
        Pnt eye,
        Pnt center,
        Dir currentUp,
        Pnt pivot,
        double yawDegrees,
        double pitchDegrees)
    {
        const double maxElevationRadians = 89.0 * Math.PI / 180.0;
        if (!double.IsFinite(yawDegrees) || !double.IsFinite(pitchDegrees))
            return (eye, center, currentUp);

        var backVec = new Vec(center, eye);
        if (backVec.Magnitude() <= 1e-9)
            return (eye, center, currentUp);

        var backDir = backVec.ToDir();
        var viewDir = backDir.Reversed();

        // 从视角方向与世界 +Z 计算水平屏幕右轴；正顶/正底视角的水平分量为零，改用 viewDir × currentUp。
        Dir rightDir;
        var rx = viewDir.Y;
        var ry = -viewDir.X;
        if (Math.Sqrt(rx * rx + ry * ry) > 1e-6)
        {
            rightDir = new Dir(rx, ry, 0);
        }
        else
        {
            var crossVec = viewDir.ToVec().Crossed(currentUp.ToVec());
            rightDir = crossVec.Magnitude() > 1e-6 ? crossVec.ToDir() : Dir.DX;
        }

        var elevation = Math.Atan2(backDir.Z, Math.Sqrt(backDir.X * backDir.X + backDir.Y * backDir.Y));
        var pitchRad = pitchDegrees * Math.PI / 180.0;
        double appliedPitchRad;
        if (pitchRad < 0)
            appliedPitchRad = elevation >= maxElevationRadians ? 0.0 : elevation - Math.Min(elevation - pitchRad, maxElevationRadians);
        else if (pitchRad > 0)
            appliedPitchRad = elevation <= -maxElevationRadians ? 0.0 : elevation - Math.Max(elevation - pitchRad, -maxElevationRadians);
        else
            appliedPitchRad = 0.0;

        var nextEye = eye;
        var nextCenter = center;
        var nextUp = currentUp;

        if (Math.Abs(appliedPitchRad) > 1e-12)
        {
            var pitchTrsf = new Trsf(new Ax1(pivot, rightDir), appliedPitchRad);
            nextEye = nextEye.Transformed(pitchTrsf);
            nextCenter = nextCenter.Transformed(pitchTrsf);
            nextUp = nextUp.Transformed(pitchTrsf);
        }

        var yawRad = yawDegrees * Math.PI / 180.0;
        if (Math.Abs(yawRad) > 1e-12)
        {
            var yawTrsf = new Trsf(new Ax1(pivot, Dir.DZ), yawRad);
            nextEye = nextEye.Transformed(yawTrsf);
            nextCenter = nextCenter.Transformed(yawTrsf);
            nextUp = nextUp.Transformed(yawTrsf);
        }

        var nextViewVec = new Vec(nextEye, nextCenter);
        if (nextViewVec.Magnitude() <= 1e-9)
            return (eye, center, currentUp);

        var nextViewDir = nextViewVec.ToDir();
        if (Math.Sqrt(nextViewDir.Y * nextViewDir.Y + nextViewDir.X * nextViewDir.X) > 1e-4)
        {
            var horizRight = new Vec(nextViewDir.Y, -nextViewDir.X, 0);
            var upVec = horizRight.Crossed(nextViewDir.ToVec());
            nextUp = upVec.Magnitude() > 1e-9 ? upVec.ToDir() : nextUp;
        }
        else
        {
            var nextUpVec = nextUp.ToVec();
            var viewUnit = nextViewDir.ToVec();
            var dot = nextUpVec.Dot(viewUnit);
            var ortho = new Vec(
                nextUpVec.X - dot * viewUnit.X,
                nextUpVec.Y - dot * viewUnit.Y,
                nextUpVec.Z - dot * viewUnit.Z);
            if (ortho.Magnitude() > 1e-9)
                nextUp = ortho.ToDir();
        }

        return (nextEye, nextCenter, nextUp);
    }

    // ── 坐标轴/像素尺寸 ────────────────────────────────────────────────

    /// <summary>根据当前视口像素尺寸等比缩放三组坐标轴箭头。</summary>
    void UpdateCoordinateScale()
    {
        var content = _content;
        if (content is null) return;
        var controller = InteractiveContext.Current?.ViewportController;
        if (controller is null) return;
        var pixelSize = controller.PixelSize;
        if (!double.IsFinite(pixelSize) || pixelSize <= 0) return;
        content.UpdateCoordinateScale(pixelSize);
    }

    /// <summary>在面板可见时通知工作区失效重绘。</summary>
    void RequestRedraw()
    {
        if (_panel.IsVisible) InteractiveContext.Current?.WorkspaceController?.Invalidate();
    }

    /// <summary>
    /// 画质档同时决定多重采样数、渲染分辨率倍率、材质着色与灯光方案：
    /// 性能/均衡沿用 OCCT 默认双灯以降低低配显卡开销；高清与极致启用三点跟随棚拍灯光与逐像素 Phong 着色；
    /// 写实机械启用 PBR 物理材质、3D 喷砂磨砂微颗粒着色器、程序化工业棚拍 IBL、4096 锁定视锥柔化方向阴影与 Filmic 色调映射。
    /// </summary>
    void ApplyQuality(V3d_View view, RenderQuality quality)
    {
        var parameters = view.ChangeRenderingParams();
        parameters.NbMsaaSamples = MsaaSamples(quality);
        parameters.RenderResolutionScale = quality == RenderQuality.Ultra ? 1.5f : 1.0f;

        if (UsesRealisticMechanical(quality))
        {
            _savedTransparencyMethod ??= parameters.TransparencyMethod;
            parameters.TransparencyMethod = Graphic3d_RenderTransparentMethod.BLEND_OIT;
            RealisticRenderStyle.ApplyShaderParameters(_realisticParameters);
            parameters.ToneMappingMethod = Graphic3d_ToneMappingMethod.Filmic;
            parameters.Exposure = _realisticParameters.Exposure;
            parameters.WhitePoint = _realisticParameters.WhitePoint;
            parameters.IsShadowEnabled = true;
            parameters.ShadowMapResolution = RealisticRenderStyle.ShadowMapResolution;
            parameters.ShadowMapBias = RealisticRenderStyle.ShadowMapBias;
            parameters.PbrEnvPow2Size = RealisticRenderStyle.PbrEnvPow2Size;
            parameters.PbrEnvBakingDiffNbSamples = RealisticRenderStyle.PbrEnvBakingDiffNbSamples;
            parameters.PbrEnvBakingSpecNbSamples = RealisticRenderStyle.PbrEnvBakingSpecNbSamples;

            view.SetShadingModel(Graphic3d_TypeOfShadingModel.Pbr);
            if (!ReferenceEquals(_pbrEnvView, view) || !view.IsImageBasedLighting())
            {
                view.SetBackgroundCubeMap(RealisticRenderStyle.CreateStudioCubeMap(), true, false);
                _pbrEnvView = view;
            }
        }
        else
        {
            if (_savedTransparencyMethod is { } savedMethod)
            {
                parameters.TransparencyMethod = savedMethod;
                _savedTransparencyMethod = null;
            }
            parameters.ToneMappingMethod = Graphic3d_ToneMappingMethod.Disabled;
            parameters.Exposure = 0.0f;
            parameters.WhitePoint = 1.0f;
            parameters.IsShadowEnabled = false;

            if (ReferenceEquals(_pbrEnvView, view) || view.IsImageBasedLighting())
            {
                view.ClearPBREnvironment(false);
                view.SetImageBasedLighting(false, false);
            }
            if (ReferenceEquals(_pbrEnvView, view)) _pbrEnvView = null;

            view.SetShadingModel(UsesStudioLighting(quality)
                ? Graphic3d_TypeOfShadingModel.Phong
                : Graphic3d_TypeOfShadingModel.Gouraud);
        }

        // 所有画质档位共用同一套浅蓝灰垂直渐变背景；写实档紧随 SetBackgroundCubeMap 后切回渐变且不插入 Redraw，兼顾 IBL 烘焙与零闪屏。
        view.SetBgGradientColors(
            RealisticRenderStyle.CreateCadBackgroundTop(),
            RealisticRenderStyle.CreateCadBackgroundBottom(),
            Aspect_GradientFillMethod.Vertical,
            false);

        ApplyLighting(view.Viewer(), view, quality, _realisticParameters);
    }

    /// <summary>判断指定渲染画质档位是否启用高清三点棚拍灯光与逐像素 Phong 着色。</summary>
    internal static bool UsesStudioLighting(RenderQuality quality)
        => quality is RenderQuality.High or RenderQuality.Ultra;

    /// <summary>判断指定渲染画质档位是否启用写实机械 PBR 材质、棚拍 IBL 与实时阴影。</summary>
    internal static bool UsesRealisticMechanical(RenderQuality quality)
        => quality == RenderQuality.Realistic;

    /// <summary>按画质档位切换视口灯光并同步到全部视图，避免重复切换或重建视口时残留旧光源。</summary>
    static void ApplyLighting(
        V3d_Viewer viewer,
        V3d_View? view,
        RenderQuality quality,
        RealisticRenderParameters? realisticParameters = null)
    {
        var views = CollectViews(viewer, view);
        ClearLights(viewer, views);

        Graphic3d_CLight[]? customLights = quality switch
        {
            _ when UsesRealisticMechanical(quality) => RealisticRenderStyle.CreateLights(realisticParameters),
            _ when UsesStudioLighting(quality) => CreateStudioLights(),
            _ => null,
        };

        if (customLights is not null)
        {
            foreach (var light in customLights)
            {
                viewer.AddLight(light);
                viewer.SetLightOn(light);
                foreach (var targetView in views)
                {
                    targetView.SetLightOn(light);
                }
            }
        }
        else
        {
            viewer.SetDefaultLights();
            viewer.SetLightOn();
            foreach (var targetView in views)
            {
                targetView.SetLightOn();
            }
        }

        viewer.UpdateLights();
        foreach (var targetView in views)
        {
            targetView.UpdateLights();
        }
    }

    /// <summary>收集查看器已定义的全部视图以及当前显式传入的视图。</summary>
    static List<V3d_View> CollectViews(V3d_Viewer viewer, V3d_View? view)
    {
        var views = new List<V3d_View>();
        for (viewer.InitDefinedViews(); viewer.MoreDefinedViews(); viewer.NextDefinedViews())
        {
            views.Add(viewer.DefinedView());
        }

        if (view is not null && !views.Contains(view))
        {
            views.Add(view);
        }

        return views;
    }

    /// <summary>先从查看器逐盏解绑并删除已定义与初始激活光源，再清理各视图残留的非全局光源引用。</summary>
    static void ClearLights(V3d_Viewer viewer, IReadOnlyList<V3d_View> views)
    {
        var viewerLights = new List<Graphic3d_CLight>();
        for (viewer.InitDefinedLights(); viewer.MoreDefinedLights(); viewer.NextDefinedLights())
        {
            viewerLights.Add(viewer.DefinedLight());
        }

        foreach (var light in viewerLights)
        {
            viewer.SetLightOff(light);
            viewer.DelLight(light);
        }

        // Macad 宿主初始化时部分默认光源只挂在 ActiveLights 而未进入 DefinedLights，需补充摘除。
        viewerLights.Clear();
        for (viewer.InitActiveLights(); viewer.MoreActiveLights(); viewer.NextActiveLights())
        {
            viewerLights.Add(viewer.ActiveLight());
        }

        foreach (var light in viewerLights)
        {
            viewer.SetLightOff(light);
            viewer.DelLight(light);
        }

        foreach (var targetView in views)
        {
            var active = new List<Graphic3d_CLight>();
            for (targetView.InitActiveLights(); targetView.MoreActiveLights(); targetView.NextActiveLights())
            {
                active.Add(targetView.ActiveLight());
            }

            foreach (var light in active)
            {
                if (!viewer.IsGlobalLight(light))
                {
                    targetView.SetLightOff(light);
                }
            }
        }
    }

    /// <summary>
    /// 构造高清/极致档的工业 CAD 三点跟随棚拍灯光（柔和天光环境 + 左上前主光 + 右前冷补光 + 右上后轮廓光）。
    /// OCCT 非 PBR 的 Phong 着色器直接读取光源线性 RGB（PackedColor）而不乘 Intensity，因此各灯强度直接以线性 RGB 写入。
    /// </summary>
    internal static Graphic3d_CLight[] CreateStudioLights()
    {
        var ambient = new Graphic3d_CLight(Graphic3d_TypeOfLightSource.Ambient);
        ambient.SetName(new TCollection_AsciiString("studio_ambient"));
        ambient.SetColor(new Quantity_Color(0.58, 0.60, 0.63, Quantity_TypeOfColor.RGB));

        var key = new Graphic3d_CLight(Graphic3d_TypeOfLightSource.Directional);
        key.SetName(new TCollection_AsciiString("studio_key"));
        key.SetHeadlight(true);
        key.SetDirection(new Dir(0.52, -0.40, -0.76));
        key.SetColor(new Quantity_Color(1.00, 0.99, 0.96, Quantity_TypeOfColor.RGB));

        var fill = new Graphic3d_CLight(Graphic3d_TypeOfLightSource.Directional);
        fill.SetName(new TCollection_AsciiString("studio_fill"));
        fill.SetHeadlight(true);
        fill.SetDirection(new Dir(-0.76, 0.08, -0.64));
        fill.SetColor(new Quantity_Color(0.45, 0.48, 0.54, Quantity_TypeOfColor.RGB));

        var rim = new Graphic3d_CLight(Graphic3d_TypeOfLightSource.Directional);
        rim.SetName(new TCollection_AsciiString("studio_rim"));
        rim.SetHeadlight(true);
        rim.SetDirection(new Dir(-0.46, -0.64, 0.61));
        rim.SetColor(new Quantity_Color(0.54, 0.57, 0.62, Quantity_TypeOfColor.RGB));

        return [ambient, key, fill, rim];
    }

    /// <summary>将渲染画质枚举映射为 OpenGL 多重采样数；现场常用档统一使用核显无损压缩友好的 4× MSAA。</summary>
    static int MsaaSamples(RenderQuality quality) => quality switch
    {
        RenderQuality.Performance => 2,
        RenderQuality.Balanced => 4,
        RenderQuality.High => 4,
        RenderQuality.Ultra => 8,
        RenderQuality.Realistic => 4,
        _ => 4,
    };

    /// <summary>解除渲染与面板事件并释放当前机器人场景资源。</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_eventsBound)
        {
            _panel.IsVisibleChanged -= OnPanelVisibilityChanged;
            _panel.Loaded -= OnPanelLoaded;
            CompositionTarget.Rendering -= OnRendering;
            _eventsBound = false;
        }

        _content?.Dispose();
        _content = null;
        _joints = null;
        _configuredView = null;
        _pbrEnvView = null;
        _hostWindow = null;
        AdjustingStateChanged = null;
    }
}
