using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using RobotSimulator.Controls;
using RobotSimulator.Models;
using RobotSimulator.Services;

/// <summary>用真实 WPF 控件检查通信线程、加载期间最新帧和加载失败后的恢复。</summary>
internal static class RobotViewerChecks
{
    public static async Task RunAsync()
    {
        var scene = new RecordingScene { RobotGate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var model = new TestViewerModel(new RobotViewerOptions
        {
            Robot = RobotModelKind.KR_10_R1440_2,
            // 关闭平滑，测试直接检查最新一帧角度。
            JointResponseFrequencyHz = 0,
        });
        var stepAngle = 0.0;
        var stepVelocity = 0.0;
        JointMotion.Step(ref stepAngle, ref stepVelocity, 30, 1.0 / 60, 2.0, 360, 1440, 0.02);
        Check(stepAngle > 0 && stepAngle < 30, "速度控制没有逐步逼近目标。");
        for (var index = 0; index < 180; index++)
            JointMotion.Step(ref stepAngle, ref stepVelocity, 30, 1.0 / 60, 2.0, 360, 1440, 0.02);
        Check(Math.Abs(stepAngle - 30) <= 0.02 && Math.Abs(stepVelocity) <= 0.5,
            "速度控制在 3 秒内没有停在目标。");
        var validAngle = stepAngle;
        JointMotion.Step(ref stepAngle, ref stepVelocity, double.NaN, 1.0 / 60);
        JointMotion.Step(ref stepAngle, ref stepVelocity, double.PositiveInfinity, 1.0 / 60);
        Check(stepAngle == validAngle && double.IsFinite(stepVelocity), "异常目标污染了插值状态。");
        stepAngle = double.NaN;
        stepVelocity = double.NegativeInfinity;
        JointMotion.Step(ref stepAngle, ref stepVelocity, 15, 1.0 / 60);
        Check(stepAngle == 15 && stepVelocity == 0, "有效目标到达后没有恢复非有限插值状态。");

        using (var viewer = new RobotViewer(_ => scene) { Model = model })
        {
            Check(!viewer.ZoomAllCommand.CanExecute(null), "模型加载前不应允许整机视图命令。");
            var load = viewer.LoadAsync();
            Check(ReferenceEquals(load, viewer.LoadAsync()), "自动和公开入口应共用同一次加载。");
            NotifyReady(viewer);
            await WaitUntilAsync(() => scene.RobotLoadCount == 1);
            model.Update(renderQuality: RenderQuality.Balanced);
            await Task.Run(() => model.Joints = [1, -45, 70, 4, 5, 6]);
            await DrainAsync();
            Check(scene.ApplyCount == 0, "完整加载前不应消费关节帧。");
            await Task.Run(() => viewer.SetJoints([12, -55, 80, 14, 15, 16]));
            await DrainAsync();
            scene.RobotGate!.TrySetResult(true);
            await load;
            Check(scene.Angles.SequenceEqual(new double[] { 12, -55, 80, 14, 15, 16 }), "加载完成没有应用最新角度。");
            Check(model.Options.RenderQuality == RenderQuality.Balanced && scene.RobotLoadCount == 1,
                "加载期间切换画质后，应保留最新档位并继续原场景加载。");
            var before = scene.ApplyCount;
            // 多次通信通知到达同一界面帧时，只需要最后一帧。
            await Task.Run(() =>
            {
                for (var index = 0; index < 100; index++) model.Joints = [index, -55, 80, 14, 15, 16];
            });
            await DrainAsync();
            Check(scene.Angles[0] == 99 && scene.ApplyCount > before && scene.ApplyCount - before < 100,
                "后台绑定更新丢失或未合并待处理帧。");
            viewer.Dispose();
            Check(!viewer.ZoomAllCommand.CanExecute(null), "控件释放后不应允许整机视图命令。");
        }

        // 在线替换 Model：已加载控件应释放旧场景、按新参数重建，并保留最近一帧角度。
        var reloadScenes = new List<RecordingScene>();
        using (var viewer = new RobotViewer(_ =>
               {
                   var nextScene = new RecordingScene();
                   reloadScenes.Add(nextScene);
                   return nextScene;
               })
               { Model = new TestViewerModel() })
        {
            var load = viewer.LoadAsync();
            NotifyReady(viewer);
            await load;
            Check(reloadScenes.Count == 1 && reloadScenes[0].RobotLoadCount == 1, "首次加载没有创建场景。");
            viewer.SetJoints([11, -22, 33, 44, 55, 66]);
            await DrainAsync();

            viewer.Model = new TestViewerModel(new RobotViewerOptions
            {
                Robot = RobotModelKind.KR_10_R1440_2,
                OrbitSpeedDegreesPerSecond = 5,
            });
            await WaitUntilAsync(() => reloadScenes.Count == 2 && reloadScenes[1].RobotLoadCount == 1);
            Check(reloadScenes[0].Disposed, "重新加载前没有释放旧场景。");
            Check(reloadScenes[1].Angles.SequenceEqual(new double[] { 11, -22, 33, 44, 55, 66 }),
                "重新加载没有保留最近一帧角度。");
        }

        // 非模型参数变化直接应用到已加载场景，不重建模型。
        var liveModel = new TestViewerModel(new RobotViewerOptions
        {
            ShowWeldBeam = true,
            ShowWeldTrail = true,
            IsWelding = true,
        });
        var liveScene = new RecordingScene();
        using (var viewer = new RobotViewer(_ => liveScene) { Model = liveModel })
        {
            var load = viewer.LoadAsync();
            NotifyReady(viewer);
            await load;
            var robotLoads = liveScene.RobotLoadCount;
            var orbits = liveScene.OrbitCount;
            liveModel.Update(orbitSpeedDegreesPerSecond: 5);
            Check(liveScene.OrbitCount > orbits, "自转参数变化没有实时应用。");
            var visibilities = liveScene.VisibilityCount;
            liveModel.Update(showBaseCoordinates: false);
            Check(liveScene.VisibilityCount > visibilities, "显示开关变化没有实时应用。");
            Check(liveScene.RobotLoadCount == robotLoads, "非模型参数变化不应重建场景。");

            // 仿真开关关闭时无视机器人状态；开启后焊接光跟随通信状态。
            var weldVisibilities = liveScene.WeldVisibilityCount;
            liveModel.Update(showWeldBeam: false);
            Check(liveScene.WeldVisibilityCount > weldVisibilities && !liveScene.WeldBeamVisible,
                "关闭焊接光开关后仍显示焊接光。");
            liveModel.Update(showWeldBeam: true);
            Check(liveScene.WeldBeamVisible, "重新开启焊接光开关后没有显示焊接光。");
            liveModel.Update(showWeldBeam: false, isWelding: false);
            Check(!liveScene.WeldBeamVisible, "机器人焊接状态关闭后仍显示焊接光。");
            liveModel.Update(showWeldBeam: true, isWelding: true);
            Check(liveScene.WeldBeamVisible, "机器人焊接状态开启后没有显示焊接光。");

            // 焊接痕迹独立于焊接光开关，可单独开启或强制关闭，并按固定时间自动消失。
            liveModel.Update(showWeldBeam: false);
            Check(!liveScene.WeldBeamVisible && liveScene.WeldTrailVisible && liveScene.WeldTrailWelding,
                "关闭焊接光开关不应影响焊接痕迹继续根据出光状态记录。");
            liveModel.Update(showWeldTrail: false);
            Check(!liveScene.WeldTrailVisible, "强制关闭焊接痕迹开关未同步到三维场景。");
            liveModel.Update(showWeldBeam: true, showWeldTrail: true);
            Check(liveScene.WeldTrailVisible, "重新开启焊接痕迹开关未同步到三维场景。");

            var toolLoadsBeforeWorkSwitch = liveScene.ToolLoadCount;
            var workLoadsBeforeWorkSwitch = liveScene.WorkLoadCount;
            var robotLoadsBeforeWorkSwitch = liveScene.RobotLoadCount;
            liveModel.CommitAssembly(work: WorkKind.DoubleSpotWelding);
            await WaitUntilAsync(() => liveScene.WorkLoadCount == workLoadsBeforeWorkSwitch + 1);
            Check(liveScene.RobotLoadCount == robotLoadsBeforeWorkSwitch
                  && liveScene.ToolLoadCount == toolLoadsBeforeWorkSwitch,
                "仅切换工装时不应重新加载机器人或工具。");

            var toolLoadsBeforeToolSwitch = liveScene.ToolLoadCount;
            var workLoadsBeforeToolSwitch = liveScene.WorkLoadCount;
            var robotLoadsBeforeToolSwitch = liveScene.RobotLoadCount;
            liveModel.CommitAssembly(tool: ToolKind.RSideOldLaserHead);
            await WaitUntilAsync(() => liveScene.ToolLoadCount == toolLoadsBeforeToolSwitch + 1);
            Check(liveScene.RobotLoadCount == robotLoadsBeforeToolSwitch
                  && liveScene.WorkLoadCount == workLoadsBeforeToolSwitch,
                "仅切换 Tool 时不应重新加载机器人或工装。");

            // 工装偏移修改在提交装配时更新三维位姿且不重读 CAD；切换其他工装后自动保留并应用同一偏移。
            var workLoadsBeforeOffset = liveScene.WorkLoadCount;
            var poseUpdatesBeforeOffset = liveScene.WorkPoseUpdateCount;
            var offsetPose = new PoseConfiguration
            {
                X = 120.5,
                Y = -45.0,
                Z = 18.25,
                A = 15.0,
                B = -3.5,
                C = 2.0,
            };
            liveModel.CommitAssembly(workPose: offsetPose);
            await WaitUntilAsync(() => liveScene.WorkPoseUpdateCount == poseUpdatesBeforeOffset + 1);
            Check(liveScene.WorkLoadCount == workLoadsBeforeOffset
                  && liveScene.LastSetWorkPose is { X: 120.5, Y: -45.0, Z: 18.25, A: 15.0, B: -3.5, C: 2.0 },
                "应用工装偏移应在原地更新位姿而不重读工装 CAD。");

            liveModel.CommitAssembly(work: WorkKind.SurroundWelding);
            await WaitUntilAsync(() => liveScene.WorkLoadCount == workLoadsBeforeOffset + 1);
            Check(liveScene.RobotLoadCount == robotLoadsBeforeToolSwitch
                  && liveScene.ToolLoadCount == toolLoadsBeforeToolSwitch + 1
                  && liveScene.LastLoadedWorkPose is { X: 120.5, Y: -45.0, Z: 18.25, A: 15.0, B: -3.5, C: 2.0 },
                "切换到其他工装后必须自动沿用当前工装偏移。");

            liveModel.CommitAssembly(work: WorkKind.PanelWelding);
            await WaitUntilAsync(() => liveScene.WorkLoadCount == workLoadsBeforeOffset + 2);
            Check(liveScene.RobotLoadCount == robotLoadsBeforeToolSwitch
                  && liveScene.ToolLoadCount == toolLoadsBeforeToolSwitch + 1
                  && liveScene.LastLoadedWorkPose is { X: 120.5, Y: -45.0, Z: 18.25, A: 15.0, B: -3.5, C: 2.0 },
                "切换到面板焊接工装后必须自动沿用当前工装偏移。");

            var poseUpdatesBeforeReset = liveScene.WorkPoseUpdateCount;
            liveModel.CommitAssembly(workPose: new PoseConfiguration());
            await WaitUntilAsync(() => liveScene.WorkPoseUpdateCount == poseUpdatesBeforeReset + 1);
            Check(liveScene.LastSetWorkPose is { X: 0, Y: 0, Z: 0, A: 0, B: 0, C: 0 }
                  && liveScene.WorkLoadCount == workLoadsBeforeOffset + 2,
                "工装偏移归零应用后应恢复零位姿且不重读 CAD。");

            Check(new RobotViewerOptions { Tool = (ToolKind)999 }.Tool == ModelCatalog.FirstTool,
                "RobotViewerOptions 传入未定义 Tool 枚举时未回退到第一项。");
        }

        var partialScene = new RecordingScene();
        using (var viewer = new RobotViewer(_ => partialScene)
               {
                   Model = new TestViewerModel(new RobotViewerOptions { Robot = RobotModelKind.KR_10_R1440_2 })
               })
        {
            viewer.SetJoint(0, 25);
            var load = viewer.LoadAsync();
            NotifyReady(viewer);
            await load;
            Check(partialScene.Angles.SequenceEqual(new double[] { 25, -90, 90, 0, 0, 0 }),
                "加载前只更新一轴不应把其它轴的初始角清零。");
        }

        var boundedModel = new TestViewerModel(new RobotViewerOptions
        {
            Robot = RobotModelKind.KR_10_R1440_2,
            JointResponseFrequencyHz = 0,
        });
        var boundedScene = new RecordingScene();
        using (var viewer = new RobotViewer(_ => boundedScene) { Model = boundedModel })
        {
            viewer.SetJoints([12, -55, 80, 14, 15, 16]);
            viewer.SetJoints([1, double.NaN, 3, 4, 5, 6]);
            viewer.SetJoint(0, double.NegativeInfinity);
            var load = viewer.LoadAsync();
            NotifyReady(viewer);
            await load;
            Check(boundedScene.Angles.SequenceEqual(new double[] { 12, -55, 80, 14, 15, 16 }),
                "模型加载前的异常帧覆盖了完整有效帧。");
            var applied = boundedScene.ApplyCount;
            await Task.Run(() => viewer.SetJoints([1, 2, 3, 4, double.PositiveInfinity, 6]));
            await DrainAsync();
            Check(boundedScene.ApplyCount == applied, "加载后异常帧仍触发了场景更新。");

            var calibration = RobotConfigurationStore.LoadBuiltIn("KR_10_R1440-2");
            var outsideLimits = calibration.Joints.Select(joint => joint.Maximum + 1000).ToArray();
            viewer.SetJoints(outsideLimits);
            await DrainAsync();
            Check(boundedScene.Angles.SequenceEqual(calibration.Joints.Select(joint => joint.Maximum)),
                "直接显示没有限制到机型关节行程。");

            boundedModel.Update(jointResponseFrequencyHz: 2);
            var belowLimits = calibration.Joints.Select(joint => joint.Minimum - 1000).ToArray();
            viewer.SetJoints(belowLimits);
            await DrainAsync();
            double[] targets;
            var targetReader = typeof(RobotViewer).GetMethod("CaptureJointTargetsLocked", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var synchronization = typeof(RobotViewer).GetField("_updateSync", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(viewer)!;
            lock (synchronization) targets = (double[])targetReader.Invoke(viewer, null)!;
            Check(targets.SequenceEqual(calibration.Joints.Select(joint => joint.Minimum)),
                "平滑插值目标没有在计算之前限制到机型行程。");

            boundedModel.Update(jointResponseFrequencyHz: 0);
            viewer.SetJoints([13, -54, 79, 15, 16, 17]);
            await DrainAsync();
            Check(boundedScene.Angles.SequenceEqual(new double[] { 13, -54, 79, 15, 16, 17 }),
                "异常帧或超限目标后无法继续跟随下一帧有效角度。");
        }

        var failedScene = new RecordingScene { FailInitialization = true };
        var recoveredScene = new RecordingScene();
        var attempts = 0;
        using (var viewer = new RobotViewer(_ => attempts++ == 0 ? failedScene : recoveredScene)
               { Model = new TestViewerModel() })
        {
            var load = viewer.LoadAsync();
            NotifyReady(viewer);
            try { await load; throw new InvalidOperationException("预期首次初始化失败。"); }
            catch (InvalidDataException) { }
            Check(failedScene.Disposed, "失败场景没有释放。");
            var corrected = new TestViewerModel();
            viewer.Model = corrected;
            await WaitUntilAsync(() => corrected.StatusMessage == "模型已加载");
            Check(attempts == 2 && recoveredScene.ApplyCount >= 1, "修正 Model 后没有重新加载。");
        }

        var closingScene = new RecordingScene { RobotGate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        using (var viewer = new RobotViewer(_ => closingScene) { Model = new TestViewerModel() })
        {
            var load = viewer.LoadAsync();
            NotifyReady(viewer);
            await WaitUntilAsync(() => closingScene.RobotLoadCount == 1);
            viewer.Dispose();
            closingScene.RobotGate!.TrySetResult(true);
            try { await load; throw new InvalidOperationException("关闭后不应继续装配场景。"); }
            catch (ObjectDisposedException) { }
            Check(closingScene.Disposed && closingScene.ApplyCount == 0, "关闭期间仍访问已释放场景。");
        }

        // 宿主通过 OverlayContent / OverlayDataContext 注入的视口浮层应拿到独立上下文，并在释放后安全退出。
        var hostOverlay = new System.Windows.Controls.Border();
        var fallbackContext = new object();
        var explicitContext = new object();
        using (var overlayViewer = new RobotViewer(_ => new RecordingScene())
               {
                   DataContext = fallbackContext,
                   OverlayContent = hostOverlay,
               })
        {
            Check(ReferenceEquals(hostOverlay.DataContext, fallbackContext),
                "OverlayDataContext 未指定时，视口浮层应回退继承 RobotViewer.DataContext。");
            overlayViewer.OverlayDataContext = explicitContext;
            Check(ReferenceEquals(hostOverlay.DataContext, explicitContext),
                "OverlayDataContext 未同步写入视口注入浮层。");
            Check(overlayViewer.OverlayRootElement is { } overlayRoot
                  && !ReferenceEquals(overlayRoot.DataContext, explicitContext),
                "RobotViewer 内部浮层状态对象应独立于宿主 OverlayDataContext。");
            overlayViewer.Dispose();
            Check(!overlayViewer.ZoomAllCommand.CanExecute(null), "叠加浮层控件释放后不应保留可用命令。");
        }

        // CameraViewState 合法性校验、BlocksViewportInput 附加属性，以及自定义视角加载/保速/采集/重置生命周期。
        var validCamera = new CameraViewState(2000, -1500, 1400, 100, -50, 300, 0, 0, 1, 1450);
        Check(validCamera.IsValid(), "合法正交相机状态应通过校验。");
        Check(!(validCamera with { Scale = 0 }).IsValid(), "Scale <= 0 应被判定无效。");
        Check(!(validCamera with { EyeX = double.NaN }).IsValid(), "NaN 相机坐标应被判定无效。");
        Check(!(validCamera with { EyeX = validCamera.CenterX, EyeY = validCamera.CenterY, EyeZ = validCamera.CenterZ }).IsValid(),
            "重合 Eye/Center 应被判定无效。");
        Check(!(validCamera with { EyeX = 100, EyeY = -50, EyeZ = 1300 }).IsValid(),
            "观察方向与 Up 向量共线应被判定无效。");

        var card = new Border();
        RobotViewer.SetBlocksViewportInput(card, true);
        var mouseDown = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.MouseDownEvent };
        card.RaiseEvent(mouseDown);
        var mouseWheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, 120) { RoutedEvent = UIElement.MouseWheelEvent };
        card.RaiseEvent(mouseWheel);
        Check(mouseDown.Handled && mouseWheel.Handled, "BlocksViewportInput=true 时应拦截 MouseDown 与 MouseWheel 冒泡。");

        RobotViewer.SetBlocksViewportInput(card, false);
        var mouseDownAfter = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.MouseDownEvent };
        card.RaiseEvent(mouseDownAfter);
        var mouseWheelAfter = new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, 120) { RoutedEvent = UIElement.MouseWheelEvent };
        card.RaiseEvent(mouseWheelAfter);
        Check(!mouseDownAfter.Handled && !mouseWheelAfter.Handled, "BlocksViewportInput 复位为 false 后应解除事件拦截。");

        var savedCameraScene = new RecordingScene();
        var savedCameraModel = new TestViewerModel(new RobotViewerOptions
        {
            OrbitSpeedDegreesPerSecond = 8,
            CameraView = validCamera,
        });
        using (var cameraViewer = new RobotViewer(_ => savedCameraScene) { Model = savedCameraModel })
        {
            var cameraLoad = cameraViewer.LoadAsync();
            NotifyReady(cameraViewer);
            await cameraLoad;
            Check(savedCameraScene.CameraViewApplyCount == 1
                  && savedCameraScene.LastCameraView == validCamera
                  && savedCameraScene.OrbitSpeedOnlyCount == 1
                  && savedCameraScene.SetOrbitFullCount == 0,
                "传入已保存 CameraView 时应调用 SetCameraView + SetOrbitSpeed，而不应被默认 SetOrbit 覆盖。");

            savedCameraModel.Update(orbitSpeedDegreesPerSecond: 20);
            Check(savedCameraScene.OrbitSpeedOnlyCount == 2
                  && savedCameraScene.SetOrbitFullCount == 0
                  && savedCameraScene.CameraViewApplyCount == 1,
                "仅修改自转速度时应只调用 SetOrbitSpeed，保持当前相机视角与缩放。");

            var customProbe = validCamera with { Scale = 999 };
            savedCameraScene.LastCameraView = customProbe;
            Check(savedCameraModel.CameraViewReader?.Invoke() == customProbe,
                "Model.CameraViewReader 应读取到已绑定场景的最新相机视角。");

            savedCameraModel.RequestSavedCameraRestore();
            Check(savedCameraScene.CameraViewApplyCount == 2
                  && savedCameraScene.LastCameraView == validCamera,
                "触发 SavedCameraRestoreRequested 时即使 Options.CameraView 未变化也应重新应用自定义视角。");

            savedCameraModel.RequestDefaultCameraReset();
            Check(savedCameraScene.SetOrbitFullCount == 1,
                "触发 DefaultCameraResetRequested 时应重置回默认自适应 SetOrbit 视角。");
        }

        Console.WriteLine("PASS: RobotViewer worker-thread binding, latest-frame loading, single-axis home, retry and closing lifecycle");
    }

    /// <summary>模拟渲染器就绪通知，其余加载与通知逻辑均使用真实控件代码。</summary>
    private static void NotifyReady(RobotViewer viewer) => typeof(RobotViewer)
        .GetMethod("OnViewerReady", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(viewer, null);

    private static async Task DrainAsync() => await Dispatcher.CurrentDispatcher.InvokeAsync(
        () => { }, DispatcherPriority.ApplicationIdle);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("等待控件状态超时。");
            await Task.Delay(5);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    /// <summary>轻量化测试用视口模型，实现库合约以隔离 Demo/MES 宿主 ViewModel。</summary>
    private sealed class TestViewerModel : IRobotViewerModel
    {
        private RobotViewerOptions _options;
        private IReadOnlyList<double> _joints = [];
        private string _statusMessage = string.Empty;

        public TestViewerModel(RobotViewerOptions? options = null)
        {
            _options = options ?? new RobotViewerOptions();
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        public event EventHandler<RobotViewerOptions>? AssemblyCommitRequested;
        public event EventHandler? DefaultCameraResetRequested;
        public event EventHandler? SavedCameraRestoreRequested;

        public Func<CameraViewState?>? CameraViewReader { get; set; }

        public void RequestDefaultCameraReset() => DefaultCameraResetRequested?.Invoke(this, EventArgs.Empty);

        public void RequestSavedCameraRestore() => SavedCameraRestoreRequested?.Invoke(this, EventArgs.Empty);

        public RobotViewerOptions Options
        {
            get => _options;
            set
            {
                if (ReferenceEquals(_options, value)) return;
                _options = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Options)));
            }
        }

        public IReadOnlyList<double> Joints
        {
            get => _joints;
            set
            {
                _joints = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Joints)));
            }
        }

        public string StatusMessage
        {
            get => _statusMessage;
            set
            {
                if (_statusMessage == value) return;
                _statusMessage = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StatusMessage)));
            }
        }

        public void Update(
            RobotModelKind? robot = null,
            ToolKind? tool = null,
            WorkKind? work = null,
            RenderQuality? renderQuality = null,
            PoseConfiguration? toolTcp = null,
            PoseConfiguration? workPose = null,
            bool? showBaseCoordinates = null,
            bool? showFlangeCoordinates = null,
            bool? showTcpCoordinates = null,
            bool? showWeldBeam = null,
            bool? showWeldTrail = null,
            bool? isWelding = null,
            double? orbitSpeedDegreesPerSecond = null,
            CameraViewState? cameraView = null,
            double? jointResponseFrequencyHz = null)
        {
            Options = BuildOptions(
                robot, tool, work, renderQuality, toolTcp, workPose,
                showBaseCoordinates, showFlangeCoordinates, showTcpCoordinates,
                showWeldBeam, showWeldTrail, isWelding,
                orbitSpeedDegreesPerSecond, cameraView, jointResponseFrequencyHz);
        }

        public void CommitAssembly(
            RobotModelKind? robot = null,
            ToolKind? tool = null,
            WorkKind? work = null,
            PoseConfiguration? toolTcp = null,
            PoseConfiguration? workPose = null)
        {
            var next = BuildOptions(robot: robot, tool: tool, work: work, toolTcp: toolTcp, workPose: workPose);
            Options = next;
            AssemblyCommitRequested?.Invoke(this, next);
        }

        private RobotViewerOptions BuildOptions(
            RobotModelKind? robot = null,
            ToolKind? tool = null,
            WorkKind? work = null,
            RenderQuality? renderQuality = null,
            PoseConfiguration? toolTcp = null,
            PoseConfiguration? workPose = null,
            bool? showBaseCoordinates = null,
            bool? showFlangeCoordinates = null,
            bool? showTcpCoordinates = null,
            bool? showWeldBeam = null,
            bool? showWeldTrail = null,
            bool? isWelding = null,
            double? orbitSpeedDegreesPerSecond = null,
            CameraViewState? cameraView = null,
            double? jointResponseFrequencyHz = null) => new()
        {
            Robot = robot ?? _options.Robot,
            Tool = tool ?? _options.Tool,
            Work = work ?? _options.Work,
            RenderQuality = renderQuality ?? _options.RenderQuality,
            ToolTcp = toolTcp ?? _options.ToolTcp,
            WorkPose = workPose ?? _options.WorkPose,
            ShowBaseCoordinates = showBaseCoordinates ?? _options.ShowBaseCoordinates,
            ShowFlangeCoordinates = showFlangeCoordinates ?? _options.ShowFlangeCoordinates,
            ShowTcpCoordinates = showTcpCoordinates ?? _options.ShowTcpCoordinates,
            ShowWeldBeam = showWeldBeam ?? _options.ShowWeldBeam,
            ShowWeldTrail = showWeldTrail ?? _options.ShowWeldTrail,
            IsWelding = isWelding ?? _options.IsWelding,
            OrbitSpeedDegreesPerSecond = orbitSpeedDegreesPerSecond ?? _options.OrbitSpeedDegreesPerSecond,
            OrbitStartAngleDegrees = _options.OrbitStartAngleDegrees,
            OrbitElevationDegrees = _options.OrbitElevationDegrees,
            CameraView = cameraView ?? _options.CameraView,
            JointResponseFrequencyHz = jointResponseFrequencyHz ?? _options.JointResponseFrequencyHz,
            JointMaxSpeedDegreesPerSecond = _options.JointMaxSpeedDegreesPerSecond,
            JointMaxAccelerationDegreesPerSecondSquared = _options.JointMaxAccelerationDegreesPerSecondSquared,
            JointApplyRateHz = _options.JointApplyRateHz,
        };
    }

    /// <summary>记录真实控件的调用；加载门用于稳定复现通信先于模型准备完成的情况。</summary>
    private sealed class RecordingScene : IRobotSceneService
    {
        public TaskCompletionSource<bool>? RobotGate { get; init; }
        public bool FailInitialization { get; init; }
        public int RobotLoadCount { get; private set; }
        public int ToolLoadCount { get; private set; }
        public int WorkLoadCount { get; private set; }
        public int WorkPoseUpdateCount { get; private set; }
        public PoseConfiguration? LastLoadedWorkPose { get; private set; }
        public PoseConfiguration? LastSetWorkPose { get; private set; }
        public int ApplyCount { get; private set; }
        public int ZoomAllCount { get; private set; }
        public int OrbitCount { get; private set; }
        public int SetOrbitFullCount { get; private set; }
        public int OrbitSpeedOnlyCount { get; private set; }
        public int CameraViewApplyCount { get; private set; }
        public CameraViewState? LastCameraView { get; set; }
        public int VisibilityCount { get; private set; }
        public int WeldVisibilityCount { get; private set; }
        public bool WeldBeamVisible { get; private set; } = true;
        public bool WeldTrailVisible { get; private set; } = true;
        public bool WeldTrailWelding { get; private set; }
        public int WeldTrailClearCount { get; private set; }
        public double[] Angles { get; private set; } = [];
        public bool Disposed { get; private set; }
        public bool IsUserAdjustingView => false;
        public void InitializeViewport() { if (FailInitialization) throw new InvalidDataException("初始化失败用例"); }
        public async Task LoadRobotAsync(RobotConfiguration configuration, string modelId, IProgress<RobotLoadProgress>? progress = null)
        {
            RobotLoadCount++;
            if (RobotGate is not null) await RobotGate.Task;
        }
        public Task LoadToolAsync(string toolId, ToolConfiguration configuration, IProgress<RobotLoadProgress>? progress = null)
        {
            ToolLoadCount++;
            return Task.CompletedTask;
        }
        public Task LoadWorkAsync(string workId, WorkConfiguration configuration, IProgress<RobotLoadProgress>? progress = null)
        {
            WorkLoadCount++;
            LastLoadedWorkPose = configuration.Pose;
            return Task.CompletedTask;
        }
        public void ApplyAll(IEnumerable<RobotJointState> joints)
        {
            ObjectDisposedException.ThrowIf(Disposed, this);
            Angles = joints.Select(joint => joint.Angle).ToArray();
            ApplyCount++;
        }
        public void ApplyJoint(RobotJointState joint) { }
        public void SetCoordinateVisibility(bool showBase, bool showFlange, bool showTcp) => VisibilityCount++;
        public void SetWeldBeamVisible(bool show)
        {
            WeldVisibilityCount++;
            WeldBeamVisible = show;
        }
        public void SetWeldTrailState(bool show, bool welding)
        {
            WeldTrailVisible = show;
            WeldTrailWelding = welding;
        }
        public void ClearWeldTrail() => WeldTrailClearCount++;
        public void SetToolTcp(PoseConfiguration pose) { }
        public void SetWorkPose(PoseConfiguration pose)
        {
            WorkPoseUpdateCount++;
            LastSetWorkPose = pose;
        }
        public void SetView(RobotView view) { }
        public void ZoomAll() => ZoomAllCount++;
        public void SetOrbit(double speedDegreesPerSecond, double startAngleDegrees, double elevationDegrees)
        {
            OrbitCount++;
            SetOrbitFullCount++;
        }
        public CameraViewState? CaptureCameraView() => LastCameraView;
        public void SetCameraView(CameraViewState viewState)
        {
            CameraViewApplyCount++;
            LastCameraView = viewState;
        }
        public void SetOrbitSpeed(double speedDegreesPerSecond)
        {
            OrbitCount++;
            OrbitSpeedOnlyCount++;
        }
        public RenderQuality Quality { get; private set; }
        public void SetRenderQuality(RenderQuality quality) => Quality = quality;
        public void SetRealisticParameters(RealisticRenderParameters parameters) { }
        public CameraProjectionMode LastCameraProjection { get; private set; } = SimulationDefaults.CameraProjection;
        public void SetCameraProjection(CameraProjectionMode projection) => LastCameraProjection = projection;
        public void Dispose() => Disposed = true;
    }
}
