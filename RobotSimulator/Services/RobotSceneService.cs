using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Macad.Interaction;
using Macad.Interaction.Panels;

namespace RobotSimulator.Services;

/// <summary>加载进度：Completed/Total 为已处理部件数，Message 为当前部件说明。</summary>
public readonly record struct RobotLoadProgress(int Completed, int Total, string Message)
{
    /// <summary>已完成百分比（0～100）。</summary>
    public double Percent => Total == 0 ? 0 : Completed * 100.0 / Total;
}

/// <summary>Macad（OpenCascade AIS）三维场景服务：管理相机、环绕动画、坐标轴、Tool/Work 与焊接特效。</summary>
public sealed class RobotSceneService(ViewportPanel panel) : IRobotSceneService
{
    /// <summary>核显友好的基础动画帧间隔（20 FPS）。</summary>
    internal const double BaseAnimationIntervalSeconds = 1.0 / 20.0;
    /// <summary>极端慢帧钳位间隔（8 FPS）。</summary>
    internal const double MaxAdaptiveIntervalSeconds = 0.125;
    /// <summary>动画动态占空比倍率。</summary>
    internal const double TargetDutyCycleMultiplier = 2.4;
    /// <summary>构图顶部安全留白比例。</summary>
    internal const double TopFitMargin = 0.07;
    /// <summary>构图底部安全留白比例（避开状态浮层）。</summary>
    internal const double BottomFitMargin = 0.14;
    /// <summary>构图左右安全留白比例。</summary>
    internal const double SideFitMargin = 0.08;
    /// <summary>长焦写实透视垂直视场角（度）。</summary>
    internal const double PerspectiveFovDegrees = 26.0;
    const double MinRedrawCooldown = 0.016, CameraResumeDelay = 2.0, FitMargin = 0.08, PerspectiveFitMarginFactor = 1.06;

    readonly ViewportPanel _panel = panel ?? throw new ArgumentNullException(nameof(panel));
    RobotSceneContent? _content;
    IReadOnlyList<RobotJointState>? _joints;
    V3d_View? _configuredView, _pbrEnvView;
    Graphic3d_RenderTransparentMethod? _savedTransparencyMethod;
    RenderQuality _quality = RenderQuality.High;
    CameraProjectionMode _projection = SimulationDefaults.CameraProjection;
    RealisticRenderParameters _realisticParameters = RealisticRenderParameters.Default;
    bool _eventsBound, _disposed, _orbitActive, _orbitPaused, _pointerHeld, _userAdjusting, _lastReportedAdjusting;
    double _orbitSpeed, _orbitStartAngle, _orbitElevation, _orbitElapsed, _weldElapsed, _cameraScale, _avgRenderSeconds;
    long _lastOrbitFrame, _lastWeldFrame, _lastInteraction, _lastCameraChange, _lastRedrawTimestamp;
    Pnt _orbitCenter = Pnt.Origin, _cameraEye, _cameraCenter;
    CameraViewState? _pendingCameraView, _lastKnownCamera;
    bool _cameraTracked, _hasAppliedCamera, _pendingZoomAll, _pendingOrbitPose, _sceneDirty, _interactiveOrbitDirty;
    Window? _hostWindow;
    (double Ox, double Oy, double Oz, double Ux, double Uy, double Uz)? _pendingEye;

    /// <summary>判断用户当前是否正在鼠标拖拽或触发了自动环绕冷却。</summary>
    public bool IsUserAdjustingView => _pointerHeld || _userAdjusting || (_orbitActive && _orbitPaused);
    /// <summary>视角交互调整状态切换时触发。</summary>
    internal event Action? AdjustingStateChanged;

    /// <summary>获取已映射到原生窗口且可用的三维视图；未就绪时返回 null。</summary>
    static V3d_View? ReadyView
    {
        get
        {
            try
            {
                var view = InteractiveContext.Current?.ViewportController?.V3dView;
                return view?.Window()?.IsMapped() == true ? view : null;
            }
            catch { return null; }
        }
    }

    /// <summary>获取当前 Macad 工作区的交互显示上下文。</summary>
    static AIS_InteractiveContext? AisContext
    {
        get
        {
            try { return InteractiveContext.Current?.WorkspaceController?.AisContext; }
            catch { return null; }
        }
    }

    /// <summary>初始化三维视口、绑定鼠标转盘控制及渲染帧回调。</summary>
    public void InitializeViewport()
    {
        MacadViewportBootstrap.EnsureContext();
        var context = InteractiveContext.Current;
        var workspace = context.WorkspaceController ?? throw new InvalidOperationException("Macad 工作区尚未就绪。");
        _panel.MouseControl = new RobotViewportMouseControl(OnPointerInteraction, OrbitByPointer) { ViewportController = context.ViewportController };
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

    /// <summary>在后台解析机器人七个部件的 CAD 缓存，并在 UI 线程替换当前机器人场景。</summary>
    public async Task LoadRobotAsync(RobotConfiguration configuration, string modelId, IProgress<RobotLoadProgress>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        InitializeViewport();
        var parts = await Task.Run(() => RobotSceneContent.LoadParts(configuration, modelId, progress));
        ObjectDisposedException.ThrowIf(_disposed, this);
        Attach(RobotSceneContent.Create(AisContext ?? throw new InvalidOperationException("Macad 交互上下文尚未就绪。"), parts, configuration, UsesRealisticMechanical(_quality)));
    }

    /// <summary>在后台加载工具 CAD 模型并替换当前末端工具与 TCP 偏移。</summary>
    public Task LoadToolAsync(string toolId, ToolConfiguration configuration, IProgress<RobotLoadProgress>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return LoadAttachmentAsync("Tool", configuration.ToolName, () => ModelResources.OpenTool(toolId, configuration.ModelFile), (owner, part) => owner.ReplaceTool(part, configuration.Tcp), progress);
    }

    /// <summary>在后台加载工装 CAD 模型并应用相对于机器人基坐标的安装位姿。</summary>
    public Task LoadWorkAsync(string workId, WorkConfiguration configuration, IProgress<RobotLoadProgress>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return LoadAttachmentAsync("Work", configuration.WorkName, () => ModelResources.OpenWork(workId, configuration.ModelFile), (owner, part) => owner.ReplaceWork(part, configuration.Pose), progress);
    }

    /// <summary>批量更新全部关节角度并标记场景需要重绘。</summary>
    public void ApplyAll(IEnumerable<RobotJointState> joints)
    {
        ArgumentNullException.ThrowIfNull(joints);
        _joints = joints as IReadOnlyList<RobotJointState> ?? joints.ToList();
        _content?.SetJoints(_joints);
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
    public void SetCoordinateVisibility(bool showBaseAxes, bool showFlangeAxes, bool showTcpAxes) => UpdateContent(c => c.SetCoordinateVisibility(showBaseAxes, showFlangeAxes, showTcpAxes));
    /// <summary>控制末端焊接光束的显示或隐藏。</summary>
    public void SetWeldBeamVisible(bool visible) => UpdateContent(c => c.SetWeldBeamVisible(visible), resetWeldTimer: true);
    /// <summary>同步激光焦点 3D 立体焊道开关与实时出光状态。</summary>
    public void SetWeldTrailState(bool show, bool welding) => UpdateContent(c => c.SetWeldTrailState(show, welding), resetWeldTimer: true);
    /// <summary>清空当前 3D 焊接痕迹。</summary>
    public void ClearWeldTrail() => UpdateContent(static c => c.ClearWeldTrail(), resetWeldTimer: true);
    /// <summary>更新工具 TCP 相对于法兰的位姿矩阵并刷新视图。</summary>
    public void SetToolTcp(PoseConfiguration pose) => UpdateContent(c => c.SetToolTcp(pose));
    /// <summary>更新工装相对于机器人基坐标系的安装位姿并刷新视图。</summary>
    public void SetWorkPose(PoseConfiguration pose) => UpdateContent(c => c.SetWorkPose(pose));

    /// <summary>切换标准观察视角并停止自动环绕。</summary>
    public void SetView(RobotView view)
    {
        _orbitSpeed = 0;
        _orbitActive = false;
        _orbitPaused = false;
        _orbitElapsed = 0;
        ClearPendingCamera();
        var (ox, oy, oz, ux, uy, uz) = view switch { RobotView.Front => (0.0, -1.0, 0.0, 0.0, 0.0, 1.0), RobotView.Top => (0.0, 0.0, 1.0, 0.0, 1.0, 0.0), _ => (1.0, -1.0, 1.0, 0.0, 0.0, 1.0) };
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
        var back = new Vec(camera.Center(), camera.Eye());
        ApplyCameraPose(view, back.Magnitude() > 1e-9 ? back.ToDir().ToVec() : new Vec(1, -1, 1).ToDir().ToVec(), camera.Up());
    }

    /// <summary>设置相机自动环绕速度、起始方位角及固定仰角。</summary>
    public void SetOrbit(double speedDegreesPerSecond, double startAngleDegrees, double elevationDegrees)
    {
        if (!double.IsFinite(speedDegreesPerSecond) || !double.IsFinite(startAngleDegrees) || !double.IsFinite(elevationDegrees))
            throw new ArgumentException("相机环绕参数必须为有限数值。");
        _orbitSpeed = speedDegreesPerSecond;
        _orbitStartAngle = startAngleDegrees;
        _orbitElevation = elevationDegrees;
        ResetOrbitInteractionState();
        _pendingCameraView = null;
        _orbitActive = speedDegreesPerSecond != 0;
        ApplyOrbitPose();
        NotifyAdjustingStateIfChanged();
    }

    /// <summary>读取当前三维相机的位置、焦点、上方向与正交缩放尺度；视口未就绪时回退最近一次已确认位姿。</summary>
    public CameraViewState? CaptureCameraView() => ReadyView is { } view && _hasAppliedCamera && ReadCameraState(view) is { } current ? current : _lastKnownCamera;

    /// <summary>恢复已保存的三维相机位置与缩放尺度；视口未映射时暂存并在首帧应用。</summary>
    public void SetCameraView(CameraViewState viewState)
    {
        ArgumentNullException.ThrowIfNull(viewState);
        if (!viewState.IsValid()) throw new ArgumentException("自定义相机视角参数无效。", nameof(viewState));
        ResetOrbitInteractionState();
        ClearPendingCamera();
        if (ReadyView is not { } view)
        {
            _pendingCameraView = viewState;
            _lastKnownCamera = viewState;
            return;
        }
        ApplyCameraViewCore(view, viewState);
        NotifyAdjustingStateIfChanged();
    }

    /// <summary>只更新相机自动环绕速度，不重置当前视角位置与缩放。</summary>
    public void SetOrbitSpeed(double speedDegreesPerSecond)
    {
        if (!double.IsFinite(speedDegreesPerSecond)) throw new ArgumentException("相机自转速度必须为有限数值。", nameof(speedDegreesPerSecond));
        _orbitSpeed = speedDegreesPerSecond;
        ResetOrbitInteractionState();
        _orbitActive = speedDegreesPerSecond != 0;
        NotifyAdjustingStateIfChanged();
    }

    /// <summary>切换多重采样、灯光着色、物理材质及超采样画质并重绘视口。</summary>
    public void SetRenderQuality(RenderQuality quality)
    {
        _quality = quality;
        _content?.SetRealisticAppearance(UsesRealisticMechanical(quality));
        if (ReadyView is not { } view) return;
        ApplyQuality(view, quality);
        view.Redraw();
    }

    /// <summary>实时更新写实机械（PBR）档位的多组棚拍光源、表面反射、粗糙度与曝光微调参数。</summary>
    public void SetRealisticParameters(RealisticRenderParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        _realisticParameters = parameters.Clamp();
        RealisticRenderStyle.ApplyShaderParameters(_realisticParameters);
        if (ReadyView is not { } view || !UsesRealisticMechanical(_quality)) return;
        var renderParams = view.ChangeRenderingParams();
        renderParams.Exposure = _realisticParameters.Exposure;
        renderParams.WhitePoint = _realisticParameters.WhitePoint;
        var viewer = view.Viewer();
        if (RealisticRenderStyle.UpdateLights(viewer, _realisticParameters))
        {
            viewer.UpdateLights();
            foreach (var v in CollectViews(viewer, view)) v.UpdateLights();
        }
        else ApplyLighting(viewer, view, _quality, _realisticParameters);
        MarkCleanAndRedraw(view);
    }

    /// <summary>在正交与 26° 长焦透视投影之间无损切换，保持当前观察方向、焦点与画面覆盖比例不变。</summary>
    public void SetCameraProjection(CameraProjectionMode projection)
    {
        if (_projection == projection) return;
        _projection = projection;
        if (ReadyView is not { } view) return;
        var camera = view.Camera();
        var aspect = ResolveViewportAspect(view);
        var scale = camera.IsOrthographic() ? camera.Scale() : ComputeEquivalentOrthoScale(camera.Distance(), aspect, camera.FOVy());
        ApplyProjectionToCamera(camera, aspect, scale, _projection);
        view.SetCamera(camera);
        view.ZFitAll();
        UpdateCoordinateScale();
        MarkCleanAndRedraw(view);
        RememberCamera(view);
    }

    /// <summary>将正交尺度换算为 26° 长焦透视相机在焦点平面保持等高构图所需的视距。</summary>
    internal static double ComputePerspectiveDistance(double orthoScale, double aspect = 1.0, double fovDegrees = PerspectiveFovDegrees)
    {
        double safeAspect = double.IsFinite(aspect) && aspect > 1e-4 ? aspect : 1.0, safeScale = double.IsFinite(orthoScale) && orthoScale > 1e-6 ? orthoScale : 1000.0;
        var viewHeight = safeAspect >= 1.0 ? safeScale : safeScale / safeAspect;
        return viewHeight / (2.0 * Math.Tan(Math.Clamp(fovDegrees, 5.0, 120.0) * 0.5 * Math.PI / 180.0));
    }

    /// <summary>将透视相机视距反算回等价正交尺度，保证 CameraViewState 持久化往返无损。</summary>
    internal static double ComputeEquivalentOrthoScale(double perspectiveDistance, double aspect = 1.0, double fovDegrees = PerspectiveFovDegrees)
    {
        double safeAspect = double.IsFinite(aspect) && aspect > 1e-4 ? aspect : 1.0, safeDist = double.IsFinite(perspectiveDistance) && perspectiveDistance > 1e-6 ? perspectiveDistance : 1000.0;
        var viewHeight = 2.0 * safeDist * Math.Tan(Math.Clamp(fovDegrees, 5.0, 120.0) * 0.5 * Math.PI / 180.0);
        return safeAspect >= 1.0 ? viewHeight : viewHeight * safeAspect;
    }

    /// <summary>根据近期单帧渲染耗时计算自适应动画刷新间隔。</summary>
    internal static double ComputeAdaptiveFrameInterval(double averageRenderSeconds) =>
        !double.IsFinite(averageRenderSeconds) || averageRenderSeconds <= 0.0 ? BaseAnimationIntervalSeconds : Math.Clamp(averageRenderSeconds * TargetDutyCycleMultiplier, BaseAnimationIntervalSeconds, MaxAdaptiveIntervalSeconds);

    /// <summary>响应鼠标左键转盘拖拽，按 Z-up 约束绕模型中心旋转相机并合并到渲染帧重绘，避免阻塞关节动作。</summary>
    internal void OrbitByPointer(double yawDegrees, double pitchDegrees)
    {
        if (ReadyView is { } view) ApplyCameraOrbit(view, yawDegrees, pitchDegrees, measureRenderTime: false, deferRedraw: true);
    }

    /// <summary>绕 <paramref name="pivot"/> 执行 Z-up 转盘旋转（±89° 俯仰限位 + 世界 Z 轴偏航 + 消除滚转）。</summary>
    internal static (Pnt Eye, Pnt Center, Dir Up) OrbitCameraAroundPivot(Pnt eye, Pnt center, Dir currentUp, Pnt pivot, double yawDegrees, double pitchDegrees)
    {
        const double maxElevRad = 89.0 * Math.PI / 180.0;
        if (!double.IsFinite(yawDegrees) || !double.IsFinite(pitchDegrees)) return (eye, center, currentUp);
        var backVec = new Vec(center, eye);
        if (backVec.Magnitude() <= 1e-9) return (eye, center, currentUp);

        var backDir = backVec.ToDir();
        var viewDir = backDir.Reversed();
        var rightDir = Math.Sqrt(viewDir.Y * viewDir.Y + viewDir.X * viewDir.X) > 1e-6
            ? new Dir(viewDir.Y, -viewDir.X, 0)
            : viewDir.ToVec().Crossed(currentUp.ToVec()) is var c && c.Magnitude() > 1e-6 ? c.ToDir() : Dir.DX;

        double elev = Math.Atan2(backDir.Z, Math.Sqrt(backDir.X * backDir.X + backDir.Y * backDir.Y)), pitchRad = pitchDegrees * Math.PI / 180.0;
        var appliedPitch = pitchRad < 0 ? (elev >= maxElevRad ? 0.0 : elev - Math.Min(elev - pitchRad, maxElevRad))
            : pitchRad > 0 ? (elev <= -maxElevRad ? 0.0 : elev - Math.Max(elev - pitchRad, -maxElevRad)) : 0.0;

        Pnt nextEye = eye, nextCenter = center;
        var nextUp = currentUp;
        if (Math.Abs(appliedPitch) > 1e-12) ApplyTransform(new Trsf(new Ax1(pivot, rightDir), appliedPitch), ref nextEye, ref nextCenter, ref nextUp);
        var yawRad = yawDegrees * Math.PI / 180.0;
        if (Math.Abs(yawRad) > 1e-12) ApplyTransform(new Trsf(new Ax1(pivot, Dir.DZ), yawRad), ref nextEye, ref nextCenter, ref nextUp);

        var nextViewVec = new Vec(nextEye, nextCenter);
        if (nextViewVec.Magnitude() <= 1e-9) return (eye, center, currentUp);
        var nextViewDir = nextViewVec.ToDir();
        if (Math.Sqrt(nextViewDir.Y * nextViewDir.Y + nextViewDir.X * nextViewDir.X) > 1e-4)
        {
            var upVec = new Vec(nextViewDir.Y, -nextViewDir.X, 0).Crossed(nextViewDir.ToVec());
            if (upVec.Magnitude() > 1e-9) nextUp = upVec.ToDir();
        }
        else nextUp = OrthogonalizeUp(nextEye, nextCenter, nextUp.ToVec());
        return (nextEye, nextCenter, nextUp);
    }

    /// <summary>按给定观察方向与屏幕宽高比对全部部件角点做正交构图并预留底部浮层留白。</summary>
    internal static (Pnt Eye, Pnt Center, Dir Up, double Scale, Pnt OrbitPivot) ComputeOrthographicFraming(IReadOnlyList<Pnt> corners, Vec unitOffsetDirection, Dir desiredUp, double aspect, double topMargin = TopFitMargin, double bottomMargin = BottomFitMargin, double sideMargin = SideFitMargin)
    {
        if (corners.Count == 0) return (new Pnt(1000, -1000, 1000), Pnt.Origin, new Dir(0, 0, 1), 2000.0, Pnt.Origin);
        var backDir = unitOffsetDirection.Magnitude() > 1e-9 ? unitOffsetDirection.ToDir().ToVec() : new Vec(1, -1, 1).ToDir().ToVec();
        var viewDir = backDir.Reversed();
        var rightRaw = viewDir.Crossed(desiredUp.ToVec());
        if (rightRaw.Magnitude() <= 1e-6) rightRaw = viewDir.Crossed(Math.Abs(viewDir.Z) < 0.9 ? new Vec(0, 0, 1) : new Vec(0, 1, 0));
        Vec right = rightRaw.ToDir().ToVec(), screenUp = right.Crossed(viewDir).ToDir().ToVec();

        var projBounds = new Bounds3D();
        var worldBounds = new Bounds3D();
        foreach (var c in corners)
        {
            var v = new Vec(c.X, c.Y, c.Z);
            projBounds.Expand(v.Dot(right), v.Dot(screenUp), v.Dot(backDir));
            worldBounds.Expand(c);
        }

        double width = Math.Max(1.0, projBounds.MaxX - projBounds.MinX), height = Math.Max(1.0, projBounds.MaxY - projBounds.MinY), depth = Math.Max(1.0, projBounds.MaxZ - projBounds.MinZ);
        double safeAspect = double.IsFinite(aspect) && aspect > 1e-4 ? aspect : 1.0;
        double viewHeight = Math.Max(10.0, Math.Max(height / Math.Max(0.1, 1.0 - topMargin - bottomMargin), width / Math.Max(0.1, 1.0 - 2.0 * sideMargin) / safeAspect));
        var scale = safeAspect >= 1.0 ? viewHeight : viewHeight * safeAspect;
        var centerVec = right.Multiplied((projBounds.MinX + projBounds.MaxX) * 0.5).Added(screenUp.Multiplied((projBounds.MinY + projBounds.MaxY) * 0.5 - (bottomMargin - topMargin) * 0.5 * viewHeight)).Added(backDir.Multiplied((projBounds.MinZ + projBounds.MaxZ) * 0.5));
        var center = new Pnt(centerVec.X, centerVec.Y, centerVec.Z);
        return (center.Translated(backDir.Multiplied(Math.Max(100.0, Math.Max(depth, Math.Max(width, height)) * 1.5))), center, screenUp.ToDir(), scale, worldBounds.Center);
    }

    /// <summary>判断指定渲染画质档位是否启用高清三点棚拍灯光与逐像素 Phong 着色。</summary>
    internal static bool UsesStudioLighting(RenderQuality quality) => quality is RenderQuality.High or RenderQuality.Ultra;
    /// <summary>判断指定渲染画质档位是否启用写实机械 PBR 材质、棚拍 IBL 与实时阴影。</summary>
    internal static bool UsesRealisticMechanical(RenderQuality quality) => quality == RenderQuality.Realistic;

    /// <summary>构造高清/极致档的工业 CAD 三点跟随棚拍灯光。</summary>
    internal static Graphic3d_CLight[] CreateStudioLights()
    {
        var ambient = new Graphic3d_CLight(Graphic3d_TypeOfLightSource.Ambient);
        ambient.SetName(new TCollection_AsciiString("studio_ambient"));
        ambient.SetColor(new Quantity_Color(0.58, 0.60, 0.63, Quantity_TypeOfColor.RGB));
        return [ambient, Headlight("studio_key", new Dir(0.52, -0.40, -0.76), 1.00, 0.99, 0.96), Headlight("studio_fill", new Dir(-0.76, 0.08, -0.64), 0.45, 0.48, 0.54), Headlight("studio_rim", new Dir(-0.46, -0.64, 0.61), 0.54, 0.57, 0.62)];
    }

    /// <summary>构造随镜头转动的高清档平行光。</summary>
    static Graphic3d_CLight Headlight(string name, Dir direction, double r, double g, double b)
    {
        var light = new Graphic3d_CLight(Graphic3d_TypeOfLightSource.Directional);
        light.SetName(new TCollection_AsciiString(name));
        light.SetHeadlight(true);
        light.SetDirection(direction);
        light.SetColor(new Quantity_Color(r, g, b, Quantity_TypeOfColor.RGB));
        return light;
    }

    /// <summary>视口重新显示时重置相机配置状态并请求重新适配模型。</summary>
    void OnPanelVisibilityChanged(object sender, DependencyPropertyChangedEventArgs args) { if (_panel.IsVisible) ResetViewportTracking(); }
    /// <summary>面板重载后清除旧视图缓存并请求重新适配视口。</summary>
    void OnPanelLoaded(object sender, RoutedEventArgs args) => ResetViewportTracking();

    /// <summary>复位视图配置与相机跟踪状态。</summary>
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

    /// <summary>Tool 与 Work 共用的异步读取与场景挂接模板。</summary>
    async Task LoadAttachmentAsync(string partLabel, string displayName, Func<Stream> openStream, Action<RobotSceneContent, CadModelPart> applyAttachment, IProgress<RobotLoadProgress>? progress)
    {
        InitializeViewport();
        var owner = _content ?? throw new InvalidOperationException("请先加载机器人。");
        progress?.Report(new RobotLoadProgress(0, 1, $"正在读取 {partLabel}：{displayName}"));
        var part = await Task.Run(() =>
        {
            using var source = openStream();
            return CadModelPart.Load(partLabel, source);
        });
        if (_disposed || !ReferenceEquals(owner, _content)) throw new ObjectDisposedException(nameof(RobotSceneService));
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
        previous?.Dispose();
        if (_pendingCameraView is null) ZoomAll();
    }

    /// <summary>执行场景对象更新、可选重置焊接计时并请求重绘。</summary>
    void UpdateContent(Action<RobotSceneContent> action, bool resetWeldTimer = false)
    {
        if (_content is not null) action(_content);
        if (resetWeldTimer) ResetWeldTimerIfIdle();
        RequestRedraw();
    }

    /// <summary>复位自动环绕与用户交互冷却状态。</summary>
    void ResetOrbitInteractionState()
    {
        _orbitElapsed = 0;
        _lastOrbitFrame = 0;
        _orbitPaused = false;
        _userAdjusting = false;
    }

    /// <summary>若焊花与焊道均已静止则重置特效计时器。</summary>
    void ResetWeldTimerIfIdle()
    {
        if (_content is not null && (_content.IsWeldVisible || _content.IsWeldTrailAnimating)) return;
        _lastWeldFrame = 0;
        _weldElapsed = 0;
    }

    /// <summary>清除全部待应用的延迟相机请求。</summary>
    void ClearPendingCamera()
    {
        _pendingCameraView = null;
        _pendingEye = null;
        _pendingOrbitPose = false;
        _pendingZoomAll = false;
    }

    /// <summary>清理脏标记、立即重绘并记录时间戳。</summary>
    void MarkCleanAndRedraw(V3d_View view)
    {
        _sceneDirty = false;
        _interactiveOrbitDirty = false;
        view.Redraw();
        _lastRedrawTimestamp = Stopwatch.GetTimestamp();
    }

    /// <summary>将指定正交或透视投影参数无损写入相机对象。</summary>
    static void ApplyProjectionToCamera(Graphic3d_Camera camera, double aspect, double equivalentOrthoScale, CameraProjectionMode projection)
    {
        if (projection == CameraProjectionMode.Perspective)
        {
            var center = camera.Center();
            var backVec = new Vec(center, camera.Eye());
            var backUnit = backVec.Magnitude() > 1e-9 ? backVec.ToDir().ToVec() : new Vec(1, -1, 1).ToDir().ToVec();
            camera.SetProjectionType(Graphic3d_Camera.Projection.Perspective);
            camera.SetFOVy(PerspectiveFovDegrees);
            camera.SetEyeAndCenter(center.Translated(backUnit.Multiplied(ComputePerspectiveDistance(equivalentOrthoScale, aspect))), center);
            return;
        }
        camera.SetProjectionType(Graphic3d_Camera.Projection.Orthographic);
        camera.SetScale(equivalentOrthoScale);
    }

    /// <summary>对相机眼点、焦点和上方向统一施加刚体变换。</summary>
    static void ApplyTransform(Trsf trsf, ref Pnt eye, ref Pnt center, ref Dir up)
    {
        eye = eye.Transformed(trsf);
        center = center.Transformed(trsf);
        up = up.Transformed(trsf);
    }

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
    static bool IsAnyMouseButtonPressed() => Mouse.LeftButton == MouseButtonState.Pressed || Mouse.RightButton == MouseButtonState.Pressed || Mouse.MiddleButton == MouseButtonState.Pressed;

    /// <summary>比对相机位姿兜底检测非鼠标控制路径导致的视角变化。</summary>
    bool DetectUserCameraChange(V3d_View view)
    {
        if (!_cameraTracked)
        {
            RememberCamera(view);
            return false;
        }
        var camera = view.Camera();
        var now = Stopwatch.GetTimestamp();
        if (!SamePoint(camera.Eye(), _cameraEye) || !SamePoint(camera.Center(), _cameraCenter) || Math.Abs(camera.Scale() - _cameraScale) > Math.Max(1e-9, Math.Abs(_cameraScale) * 1e-9))
        {
            _userAdjusting = true;
            _lastCameraChange = now;
            _hasAppliedCamera = true;
            RememberCamera(view);
            return true;
        }
        if (_userAdjusting && (now - _lastCameraChange) / (double)Stopwatch.Frequency > CameraResumeDelay) _userAdjusting = false;
        return false;
    }

    /// <summary>同步最新跟踪的相机位姿基准。</summary>
    void TrackCamera(V3d_View view)
    {
        var camera = view.Camera();
        _cameraEye = camera.Eye();
        _cameraCenter = camera.Center();
        _cameraScale = camera.Scale();
        _cameraTracked = true;
    }

    /// <summary>记录当前相机位姿以供重建视口后恢复。</summary>
    void RememberCamera(V3d_View view)
    {
        TrackCamera(view);
        if (_hasAppliedCamera && ReadCameraState(view) is { } state) _lastKnownCamera = state;
    }

    /// <summary>从 OCCT 相机读取并校验完整位姿与等价正交缩放快照。</summary>
    static CameraViewState? ReadCameraState(V3d_View view)
    {
        var cam = view.Camera();
        Pnt eye = cam.Eye(), center = cam.Center();
        var up = cam.OrthogonalizedUp();
        var scale = cam.IsOrthographic() ? cam.Scale() : ComputeEquivalentOrthoScale(cam.Distance(), ResolveViewportAspect(view), cam.FOVy());
        var state = new CameraViewState(eye.X, eye.Y, eye.Z, center.X, center.Y, center.Z, up.X, up.Y, up.Z, scale);
        return state.IsValid() ? state : null;
    }

    /// <summary>在浮点容差内比较两个三维坐标点是否重合。</summary>
    static bool SamePoint(Pnt a, Pnt b) => Math.Abs(a.X - b.X) <= 1e-6 && Math.Abs(a.Y - b.Y) <= 1e-6 && Math.Abs(a.Z - b.Z) <= 1e-6;

    /// <summary>判断宿主窗口是否已最小化。</summary>
    bool IsHostWindowMinimized() => (_hostWindow ??= Window.GetWindow(_panel)) is { WindowState: WindowState.Minimized };

    /// <summary>执行一次实测耗时的三维视口重绘并更新指数滑动渲染时间。</summary>
    void RedrawViewMeasured(V3d_View view)
    {
        _sceneDirty = false;
        _interactiveOrbitDirty = false;
        var start = Stopwatch.GetTimestamp();
        view.Redraw();
        var end = Stopwatch.GetTimestamp();
        _lastRedrawTimestamp = end;
        var elapsed = (end - start) / (double)Stopwatch.Frequency;
        if (double.IsFinite(elapsed) && elapsed > 0.0 && elapsed < 1.0) _avgRenderSeconds = _avgRenderSeconds <= 0.0 ? elapsed : _avgRenderSeconds * 0.75 + elapsed * 0.25;
    }

    /// <summary>每渲染帧推进视图初始化、相机交互检测、自动环绕与自适应节流重绘。</summary>
    void OnRendering(object? sender, EventArgs args)
    {
        if (_disposed || !_panel.IsVisible || IsHostWindowMinimized() || ReadyView is not { } view) return;
        if (!ReferenceEquals(view, _configuredView))
        {
            ApplyViewSettings(view);
            _configuredView = view;
            if (_pendingCameraView is { } pendingCam)
            {
                _pendingCameraView = null;
                _pendingZoomAll = false;
                ApplyCameraViewCore(view, pendingCam);
            }
            else if (_pendingEye is { } eye)
            {
                _pendingEye = null;
                _pendingZoomAll = false;
                ApplyEyeDirectionCore(view, eye.Ox, eye.Oy, eye.Oz, eye.Ux, eye.Uy, eye.Uz);
            }
            else if (_pendingOrbitPose) ApplyOrbitPose();
            else if (_lastKnownCamera is { } restored)
            {
                _pendingZoomAll = false;
                ApplyCameraViewCore(view, restored);
            }
            else if (_pendingZoomAll) ZoomAll();
        }

        if (_pointerHeld && !IsAnyMouseButtonPressed())
        {
            _pointerHeld = false;
            _lastInteraction = _lastCameraChange = Stopwatch.GetTimestamp();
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
        var redrawInterval = _interactiveOrbitDirty
            ? (_avgRenderSeconds > 0.012 ? Math.Min(_avgRenderSeconds * 0.35, MaxAdaptiveIntervalSeconds) : 0.0)
            : frameInterval;
        if (_sceneDirty && (Stopwatch.GetTimestamp() - _lastRedrawTimestamp) / (double)Stopwatch.Frequency >= redrawInterval) RedrawViewMeasured(view);
        NotifyAdjustingStateIfChanged();
    }

    /// <summary>初始化视图画质档位、渐变背景与当前相机投影模式。</summary>
    void ApplyViewSettings(V3d_View view)
    {
        view.SetImmediateUpdate(false);
        ApplyQuality(view, _quality);
        var camera = view.Camera();
        camera.SetProjectionType(_projection == CameraProjectionMode.Perspective ? Graphic3d_Camera.Projection.Perspective : Graphic3d_Camera.Projection.Orthographic);
        if (_projection == CameraProjectionMode.Perspective) camera.SetFOVy(PerspectiveFovDegrees);
        view.SetCamera(camera);
        view.Redraw();
        TrackCamera(view);
    }

    /// <summary>按观察方向向量设置相机；视图尚未映射时暂存并在首帧应用。</summary>
    void ApplyEyeDirection(double ox, double oy, double oz, double ux, double uy, double uz)
    {
        if (ReadyView is not { } view)
        {
            _pendingEye = (ox, oy, oz, ux, uy, uz);
            _pendingOrbitPose = false;
            _pendingZoomAll = false;
            return;
        }
        ApplyEyeDirectionCore(view, ox, oy, oz, ux, uy, uz);
    }

    /// <summary>归一化观察向量并定位相机。</summary>
    void ApplyEyeDirectionCore(V3d_View view, double ox, double oy, double oz, double ux, double uy, double uz)
    {
        var length = Math.Sqrt(ox * ox + oy * oy + oz * oz);
        if (length > 1e-12) ApplyCameraPose(view, new Vec(ox / length, oy / length, oz / length), new Dir(ux, uy, uz));
    }

    /// <summary>根据起始方位角与固定仰角计算初始环绕相机位置。</summary>
    void ApplyOrbitPose()
    {
        if (ReadyView is not { } view)
        {
            _pendingOrbitPose = true;
            _pendingEye = null;
            _pendingZoomAll = false;
            return;
        }
        _pendingOrbitPose = false;
        _pendingZoomAll = false;
        double az = _orbitStartAngle * Math.PI / 180.0, el = Math.Clamp(_orbitElevation, -85.0, 85.0) * Math.PI / 180.0;
        ApplyCameraPose(view, new Vec(Math.Cos(el) * Math.Cos(az), Math.Cos(el) * Math.Sin(az), Math.Sin(el)), new Dir(0, 0, 1));
    }

    /// <summary>按给定单位观测方向与上方向定位相机并逐部件投影适配视口。</summary>
    void ApplyCameraPose(V3d_View view, Vec unitOffsetDirection, Dir up)
    {
        FitCameraToModel(view, unitOffsetDirection, up);
        UpdateCoordinateScale();
        MarkCleanAndRedraw(view);
        _hasAppliedCamera = true;
        RememberCamera(view);
    }

    /// <summary>将持久化相机坐标、焦点、正交化上方向与缩放尺度写入当前投影模式相机。</summary>
    void ApplyCameraViewCore(V3d_View view, CameraViewState viewState)
    {
        Pnt eye = new(viewState.EyeX, viewState.EyeY, viewState.EyeZ), center = new(viewState.CenterX, viewState.CenterY, viewState.CenterZ);
        var orthoUp = OrthogonalizeUp(eye, center, new Vec(viewState.UpX, viewState.UpY, viewState.UpZ));
        var camera = view.Camera();
        camera.SetEyeAndCenter(eye, center);
        camera.SetUp(orthoUp);
        ApplyProjectionToCamera(camera, ResolveViewportAspect(view), viewState.Scale, _projection);
        view.SetCamera(camera);
        view.ZFitAll();
        _orbitCenter = ComputeModelOrbitPivot();
        UpdateCoordinateScale();
        MarkCleanAndRedraw(view);
        _hasAppliedCamera = true;
        RememberCamera(view);
    }

    /// <summary>将上方向投影到垂直于视线方向的正交平面并归一化。</summary>
    static Dir OrthogonalizeUp(Pnt eye, Pnt center, Vec rawUp)
    {
        var viewVec = new Vec(eye, center);
        if (viewVec.Magnitude() <= 1e-9) return new Dir(0, 0, 1);
        var viewUnit = viewVec.ToDir().ToVec();
        var projected = rawUp.Subtracted(viewUnit.Multiplied(rawUp.Dot(viewUnit)));
        if (projected.Magnitude() > 1e-9) return projected.ToDir();
        var right = viewUnit.Crossed(Math.Abs(viewUnit.Z) < 0.9 ? new Vec(0, 0, 1) : new Vec(0, 1, 0));
        return right.Magnitude() > 1e-9 ? right.Crossed(viewUnit).ToDir() : new Dir(0, 0, 1);
    }

    /// <summary>计算当前装配体包围盒几何中心，用作转盘环绕与自定义视角的旋转基准点。</summary>
    Pnt ComputeModelOrbitPivot()
    {
        var corners = _content?.GetModelCorners();
        if (corners is not { Count: > 0 }) return Pnt.Origin;
        var bounds = new Bounds3D();
        foreach (var c in corners) bounds.Expand(c);
        return bounds.Center;
    }

    /// <summary>基于真实部件包围盒角点做紧致构图；无部件时回退到默认边距 FitAll。</summary>
    void FitCameraToModel(V3d_View view, Vec unitOffsetDirection, Dir up)
    {
        var aspect = ResolveViewportAspect(view);
        var corners = _content?.GetModelCorners();
        var camera = view.Camera();
        if (corners is { Count: > 0 })
        {
            var (eye, center, screenUp, scale, pivot) = ComputeOrthographicFraming(corners, unitOffsetDirection, up, aspect);
            camera.SetEyeAndCenter(eye, center);
            camera.SetUp(screenUp);
            ApplyProjectionToCamera(camera, aspect, _projection == CameraProjectionMode.Perspective ? scale * PerspectiveFitMarginFactor : scale, _projection);
            view.SetCamera(camera);
            view.ZFitAll();
            _orbitCenter = pivot;
            return;
        }
        var back = unitOffsetDirection.Magnitude() > 1e-9 ? unitOffsetDirection.ToDir().ToVec() : new Vec(1, -1, 1).ToDir().ToVec();
        camera.SetProjectionType(_projection == CameraProjectionMode.Perspective ? Graphic3d_Camera.Projection.Perspective : Graphic3d_Camera.Projection.Orthographic);
        if (_projection == CameraProjectionMode.Perspective) camera.SetFOVy(PerspectiveFovDegrees);
        camera.SetEyeAndCenter(Pnt.Origin.Translated(back.Multiplied(2000.0)), Pnt.Origin);
        camera.SetUp(up);
        view.SetCamera(camera);
        view.FitAll(FitMargin, false);
        view.ZFitAll();
        _orbitCenter = Pnt.Origin;
    }

    /// <summary>解析当前视口宽高比，优先取原生窗口比例。</summary>
    static double ResolveViewportAspect(V3d_View view)
    {
        if (view.Window()?.Ratio() is { } ratio && double.IsFinite(ratio) && ratio > 1e-4) return ratio;
        var camAspect = view.Camera().Aspect();
        return double.IsFinite(camAspect) && camAspect > 1e-4 ? camAspect : 1.0;
    }

    /// <summary>按自适应占空比节拍推进电弧闪烁、飞溅火星及焊道余温退火动画。</summary>
    void TickWeldEffect(double frameInterval)
    {
        if (_content is null || (!_content.IsWeldVisible && !_content.IsWeldTrailAnimating))
        {
            ResetWeldTimerIfIdle();
            return;
        }
        var now = Stopwatch.GetTimestamp();
        if (_lastWeldFrame == 0)
        {
            _lastWeldFrame = now;
            return;
        }
        _weldElapsed += Math.Clamp((now - _lastWeldFrame) / (double)Stopwatch.Frequency, 0.0, 0.15);
        _lastWeldFrame = now;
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
            _lastInteraction = _lastOrbitFrame = now;
            _orbitElapsed = 0;
            return;
        }
        if (_orbitPaused)
        {
            if ((now - _lastInteraction) / (double)Stopwatch.Frequency < CameraResumeDelay)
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
        _orbitElapsed += Math.Clamp((now - _lastOrbitFrame) / (double)Stopwatch.Frequency, 0.0, 0.15);
        _lastOrbitFrame = now;
        if (_orbitElapsed < frameInterval || (_lastRedrawTimestamp != 0 && (now - _lastRedrawTimestamp) / (double)Stopwatch.Frequency < Math.Max(MinRedrawCooldown, frameInterval * 0.85))) return;
        var degrees = _orbitSpeed * _orbitElapsed;
        _orbitElapsed = 0;
        if (!double.IsFinite(degrees) || Math.Abs(degrees) <= 1e-9) return;
        var cam = view.Camera();
        double dx = cam.Eye().X - cam.Center().X, dy = cam.Eye().Y - cam.Center().Y, dz = cam.Eye().Z - cam.Center().Z;
        if (dx * dx + dy * dy > Math.Max(1e-6, dz * dz * 1e-4)) ApplyCameraOrbit(view, degrees, 0.0, measureRenderTime: true);
    }

    /// <summary>绕 <see cref="_orbitCenter"/> 旋转相机并刷新像素比例、重绘与冷却时间戳。</summary>
    void ApplyCameraOrbit(V3d_View view, double yawDegrees, double pitchDegrees, bool measureRenderTime, bool deferRedraw = false)
    {
        var camera = view.Camera();
        var (nextEye, nextCenter, nextUp) = OrbitCameraAroundPivot(camera.Eye(), camera.Center(), camera.Up(), _orbitCenter, yawDegrees, pitchDegrees);
        camera.SetEyeAndCenter(nextEye, nextCenter);
        camera.SetUp(nextUp);
        view.SetCamera(camera);
        if (!camera.IsOrthographic()) view.ZFitAll();
        UpdateCoordinateScale();
        if (deferRedraw)
        {
            _sceneDirty = true;
            _interactiveOrbitDirty = true;
        }
        else if (measureRenderTime) RedrawViewMeasured(view);
        else MarkCleanAndRedraw(view);
        RememberCamera(view);
    }

    /// <summary>根据当前视口像素尺寸等比缩放三组坐标轴箭头。</summary>
    void UpdateCoordinateScale()
    {
        if (_content is not { } content || InteractiveContext.Current?.ViewportController?.PixelSize is not { } pixelSize || !double.IsFinite(pixelSize) || pixelSize <= 0) return;
        content.UpdateCoordinateScale(pixelSize);
    }

    /// <summary>在面板可见时通知工作区失效重绘。</summary>
    void RequestRedraw() { if (_panel.IsVisible) InteractiveContext.Current?.WorkspaceController?.Invalidate(); }

    /// <summary>切换多重采样、渲染分辨率倍率、着色模型、IBL 棚拍环境与背景渐变。</summary>
    void ApplyQuality(V3d_View view, RenderQuality quality)
    {
        var parameters = view.ChangeRenderingParams();
        parameters.NbMsaaSamples = quality switch { RenderQuality.Performance => 2, RenderQuality.Ultra => 8, _ => 4 };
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
            view.SetShadingModel(UsesStudioLighting(quality) ? Graphic3d_TypeOfShadingModel.Phong : Graphic3d_TypeOfShadingModel.Gouraud);
        }

        view.SetBgGradientColors(RealisticRenderStyle.CreateCadBackgroundTop(), RealisticRenderStyle.CreateCadBackgroundBottom(), Aspect_GradientFillMethod.Vertical, false);
        ApplyLighting(view.Viewer(), view, quality, _realisticParameters);
    }

    /// <summary>按画质档位切换视口灯光并同步到全部视图。</summary>
    static void ApplyLighting(V3d_Viewer viewer, V3d_View? view, RenderQuality quality, RealisticRenderParameters? realisticParameters = null)
    {
        var views = CollectViews(viewer, view);
        ClearLights(viewer, views);
        var customLights = UsesRealisticMechanical(quality) ? RealisticRenderStyle.CreateLights(realisticParameters) : UsesStudioLighting(quality) ? CreateStudioLights() : null;
        if (customLights is not null)
        {
            foreach (var light in customLights)
            {
                viewer.AddLight(light);
                viewer.SetLightOn(light);
                foreach (var v in views) v.SetLightOn(light);
            }
        }
        else
        {
            viewer.SetDefaultLights();
            viewer.SetLightOn();
            foreach (var v in views) v.SetLightOn();
        }
        viewer.UpdateLights();
        foreach (var v in views) v.UpdateLights();
    }

    /// <summary>收集查看器已定义的全部视图以及当前显式传入的视图。</summary>
    static List<V3d_View> CollectViews(V3d_Viewer viewer, V3d_View? view)
    {
        var views = new List<V3d_View>();
        for (viewer.InitDefinedViews(); viewer.MoreDefinedViews(); viewer.NextDefinedViews()) views.Add(viewer.DefinedView());
        if (view is not null && !views.Contains(view)) views.Add(view);
        return views;
    }

    /// <summary>移除查看器已定义与初始激活的全部光源，并关闭各视图残留的非全局光源。</summary>
    static void ClearLights(V3d_Viewer viewer, IReadOnlyList<V3d_View> views)
    {
        var lights = new List<Graphic3d_CLight>();
        for (viewer.InitDefinedLights(); viewer.MoreDefinedLights(); viewer.NextDefinedLights()) lights.Add(viewer.DefinedLight());
        for (viewer.InitActiveLights(); viewer.MoreActiveLights(); viewer.NextActiveLights()) lights.Add(viewer.ActiveLight());
        foreach (var light in lights)
        {
            viewer.SetLightOff(light);
            viewer.DelLight(light);
        }
        foreach (var v in views)
        {
            var active = new List<Graphic3d_CLight>();
            for (v.InitActiveLights(); v.MoreActiveLights(); v.NextActiveLights()) active.Add(v.ActiveLight());
            foreach (var light in active) if (!viewer.IsGlobalLight(light)) v.SetLightOff(light);
        }
    }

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
