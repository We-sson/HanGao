using System.IO;
using System.Reflection;
using System.Windows.Threading;
using RobotSimulator.Controls;
using RobotSimulator.Models;
using RobotSimulator.Services;
using RobotSimulator.ViewModels;


/// <summary>用真实 WPF 控件检查通信线程、加载期间最新帧和加载失败后的恢复。</summary>
internal static class RobotViewerChecks
{
    public static async Task RunAsync()
    {
        var scene = new RecordingScene { RobotGate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var simulationConfig = new DigitalSimulationConfiguration
        {
            Robot_Model = RobotModelKind.KR_10_R1440_2,
            // 关闭平滑，测试直接检查最新一帧角度。
            Joint_Response_Frequency = 0,
        };
        var model = new Digital_Simulation(simulationConfig);
        model.SetJoints([1, 2, 3, 4, 5, 6]);
        Check(model.Joints.SequenceEqual(new double[] { 1, 2, 3, 4, 5, 6 }), "SetJoints 没有保存 J1～J6。");
        model.SetJoints([double.NaN, 2, 3, 4, 5, 6]);
        model.Joints = [1, 2, 3, double.PositiveInfinity, 5, 6];
        model.Joints = [1, 2, 3, 4, 5];
        Check(model.Joints.SequenceEqual(new double[] { 1, 2, 3, 4, 5, 6 }), "异常或不完整六轴帧覆盖了有效模型角度。");
        model.ResetJointsToHome();
        Check(model.Joints.SequenceEqual(new double[] { 0, -90, 90, 0, 0, 0 }), "ResetJointsToHome 没有回到内置初始角。");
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
            simulationConfig.Render_Quality = RenderQuality.Balanced;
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
        var reloadScenes = new System.Collections.Generic.List<RecordingScene>();
        using (var viewer = new RobotViewer(_ =>
               {
                   var scene = new RecordingScene();
                   reloadScenes.Add(scene);
                   return scene;
               })
               { Model = new Digital_Simulation(new DigitalSimulationConfiguration()) })
        {
            var load = viewer.LoadAsync();
            NotifyReady(viewer);
            await load;
            Check(reloadScenes.Count == 1 && reloadScenes[0].RobotLoadCount == 1, "首次加载没有创建场景。");
            viewer.SetJoints([11, -22, 33, 44, 55, 66]);
            await DrainAsync();

            viewer.Model = new Digital_Simulation(new DigitalSimulationConfiguration
            {
                Robot_Model = RobotModelKind.KR_10_R1440_2,
                Orbit_Speed = 5
            });
            await WaitUntilAsync(() => reloadScenes.Count == 2 && reloadScenes[1].RobotLoadCount == 1);
            Check(reloadScenes[0].Disposed, "重新加载前没有释放旧场景。");
            Check(reloadScenes[1].Angles.SequenceEqual(new double[] { 11, -22, 33, 44, 55, 66 }),
                "重新加载没有保留最近一帧角度。");
        }

        // 非模型参数变化直接应用到已加载场景，不重建模型。
        var liveConfig = new DigitalSimulationConfiguration();
        var liveScene = new RecordingScene();
        using (var viewer = new RobotViewer(_ => liveScene) { Model = new Digital_Simulation(liveConfig) })
        {
            var load = viewer.LoadAsync();
            NotifyReady(viewer);
            await load;
            var robotLoads = liveScene.RobotLoadCount;
            var orbits = liveScene.OrbitCount;
            liveConfig.Orbit_Speed = 5;
            Check(liveScene.OrbitCount > orbits, "自转参数变化没有实时应用。");
            var visibilities = liveScene.VisibilityCount;
            liveConfig.Show_Base_Axes = false;
            Check(liveScene.VisibilityCount > visibilities, "显示开关变化没有实时应用。");
            Check(liveScene.RobotLoadCount == robotLoads, "非模型参数变化不应重建场景。");
            // 仿真开关关闭时无视机器人状态；开启后焊接光跟随通信状态。
            var weldVisibilities = liveScene.WeldVisibilityCount;
            liveConfig.Show_Weld_Beam = false;
            Check(liveScene.WeldVisibilityCount > weldVisibilities && !liveScene.WeldBeamVisible,
                "关闭焊接光开关后仍显示焊接光。");
            liveConfig.Show_Weld_Beam = true;
            Check(liveScene.WeldBeamVisible, "重新开启焊接光开关后没有显示焊接光。");
            var digitalModel = (Digital_Simulation)viewer.Model!;
            digitalModel.WeldActive = false;
            Check(!liveScene.WeldBeamVisible, "机器人焊接状态关闭后仍显示焊接光。");
            digitalModel.WeldActive = true;
            Check(liveScene.WeldBeamVisible, "机器人焊接状态开启后没有显示焊接光。");

            // 焊接痕迹独立于焊接光开关，可单独开启或强制关闭，并按固定时间自动消失。
            liveConfig.Show_Weld_Beam = false;
            Check(!liveScene.WeldBeamVisible && liveScene.WeldTrailVisible && liveScene.WeldTrailWelding,
                "关闭焊接光开关不应影响焊接痕迹继续根据出光状态记录。");
            liveConfig.Show_Weld_Trail = false;
            Check(!liveScene.WeldTrailVisible, "强制关闭焊接痕迹开关未同步到三维场景。");
            liveConfig.Show_Weld_Trail = true;
            liveConfig.Show_Weld_Beam = true;
            Check(liveScene.WeldTrailVisible, "重新开启焊接痕迹开关未同步到三维场景。");
            // 机器人选择变化只更新实时参数，加载快照保持原值，宿主据此判断保存时是否重建。
            var loadedRobot = viewer.Model is Digital_Simulation digital ? digital.LoadOptions.Robot : default;
            liveConfig.Robot_Model = RobotModelKind.KR_10_R1440_2;
            var current = (Digital_Simulation)viewer.Model!;
            Check(current.LoadOptions.Robot == loadedRobot && current.Options.Robot == liveConfig.Robot_Model
                  && current.HasPendingAssemblyChange,
                "机器人选择变化没有保留加载快照。");
            liveConfig.Robot_Model = loadedRobot;
            var toolLoadsBeforeWorkSwitch = liveScene.ToolLoadCount;
            var workLoadsBeforeWorkSwitch = liveScene.WorkLoadCount;
            var robotLoadsBeforeWorkSwitch = liveScene.RobotLoadCount;
            liveConfig.Work_Model = WorkKind.DoubleSpotWelding;
            Check(current.CommitAssembly(), "切换工装时 CommitAssembly 应该返回 true。");
            await WaitUntilAsync(() => liveScene.WorkLoadCount == workLoadsBeforeWorkSwitch + 1);
            Check(liveScene.RobotLoadCount == robotLoadsBeforeWorkSwitch
                  && liveScene.ToolLoadCount == toolLoadsBeforeWorkSwitch,
                "仅切换工装时不应重新加载机器人或工具。");

            var toolLoadsBeforeToolSwitch = liveScene.ToolLoadCount;
            var workLoadsBeforeToolSwitch = liveScene.WorkLoadCount;
            var robotLoadsBeforeToolSwitch = liveScene.RobotLoadCount;
            liveConfig.Tool_Model = ToolKind.RSideOldLaserHead;
            Check(current.CommitAssembly(), "切换 Tool 时 CommitAssembly 应该返回 true。");
            await WaitUntilAsync(() => liveScene.ToolLoadCount == toolLoadsBeforeToolSwitch + 1);
            Check(liveScene.RobotLoadCount == robotLoadsBeforeToolSwitch
                  && liveScene.WorkLoadCount == workLoadsBeforeToolSwitch,
                "仅切换 Tool 时不应重新加载机器人或工装。");

            // 工装偏移修改仅在 CommitAssembly 时更新三维位姿，且不重读 CAD；切换其他工装后自动保留并应用同一偏移。
            var workLoadsBeforeOffset = liveScene.WorkLoadCount;
            var poseUpdatesBeforeOffset = liveScene.WorkPoseUpdateCount;
            liveConfig.Work_Offset_X = 120.5;
            liveConfig.Work_Offset_Y = -45.0;
            liveConfig.Work_Offset_Z = 18.25;
            liveConfig.Work_Offset_A = 15.0;
            liveConfig.Work_Offset_B = -3.5;
            liveConfig.Work_Offset_C = 2.0;
            Check(current.HasPendingAssemblyChange, "修改工装偏移后 HasPendingAssemblyChange 应为 true。");
            Check(liveScene.WorkPoseUpdateCount == poseUpdatesBeforeOffset && liveScene.WorkLoadCount == workLoadsBeforeOffset,
                "未点击应用前不应更新工装三维位姿或重载模型。");
            Check(current.CommitAssembly(), "应用工装偏移时 CommitAssembly 应返回 true。");
            await WaitUntilAsync(() => liveScene.WorkPoseUpdateCount == poseUpdatesBeforeOffset + 1);
            Check(liveScene.WorkLoadCount == workLoadsBeforeOffset
                  && liveScene.LastSetWorkPose is { X: 120.5, Y: -45.0, Z: 18.25, A: 15.0, B: -3.5, C: 2.0 },
                "应用工装偏移应在原地更新位姿而不重读工装 CAD。");

            liveConfig.Work_Model = WorkKind.SurroundWelding;
            Check(current.CommitAssembly(), "切换到围边焊接工装时 CommitAssembly 应返回 true。");
            await WaitUntilAsync(() => liveScene.WorkLoadCount == workLoadsBeforeOffset + 1);
            Check(liveScene.RobotLoadCount == robotLoadsBeforeToolSwitch
                  && liveScene.ToolLoadCount == toolLoadsBeforeToolSwitch + 1
                  && liveScene.LastLoadedWorkPose is { X: 120.5, Y: -45.0, Z: 18.25, A: 15.0, B: -3.5, C: 2.0 },
                "切换到其他工装后必须自动沿用当前工装偏移。");

            liveConfig.Work_Model = WorkKind.PanelWelding;
            Check(current.CommitAssembly(), "切换到面板焊接工装时 CommitAssembly 应返回 true。");
            await WaitUntilAsync(() => liveScene.WorkLoadCount == workLoadsBeforeOffset + 2);
            Check(liveScene.RobotLoadCount == robotLoadsBeforeToolSwitch
                  && liveScene.ToolLoadCount == toolLoadsBeforeToolSwitch + 1
                  && liveScene.LastLoadedWorkPose is { X: 120.5, Y: -45.0, Z: 18.25, A: 15.0, B: -3.5, C: 2.0 },
                "切换到面板焊接工装后必须自动沿用当前工装偏移。");

            var poseUpdatesBeforeReset = liveScene.WorkPoseUpdateCount;
            liveConfig.Work_Offset_X = 0;
            liveConfig.Work_Offset_Y = 0;
            liveConfig.Work_Offset_Z = 0;
            liveConfig.Work_Offset_A = 0;
            liveConfig.Work_Offset_B = 0;
            liveConfig.Work_Offset_C = 0;
            Check(current.CommitAssembly(), "归零工装偏移后 CommitAssembly 应返回 true。");
            await WaitUntilAsync(() => liveScene.WorkPoseUpdateCount == poseUpdatesBeforeReset + 1);
            Check(liveScene.LastSetWorkPose is { X: 0, Y: 0, Z: 0, A: 0, B: 0, C: 0 }
                  && liveScene.WorkLoadCount == workLoadsBeforeOffset + 2,
                "工装偏移归零应用后应恢复零位姿且不重读 CAD。");

            Check(new RobotViewerOptions { Tool = (ToolKind)999 }.Tool == ModelCatalog.FirstTool,
                "RobotViewerOptions 传入未定义 Tool 枚举时未回退到第一项。");
            liveConfig.Tool_Model = (ToolKind)999;
            Check(liveConfig.Tool_Model == ModelCatalog.FirstTool,
                "DigitalSimulationConfiguration 写入未定义 Tool 枚举时未回退到第一项。");
        }

        var partialScene = new RecordingScene();
        using (var viewer = new RobotViewer(_ => partialScene) { Model = new Digital_Simulation(
                   new DigitalSimulationConfiguration { Robot_Model = RobotModelKind.KR_10_R1440_2 }) })
        {
            viewer.SetJoint(0, 25);
            var load = viewer.LoadAsync();
            NotifyReady(viewer);
            await load;
            Check(partialScene.Angles.SequenceEqual(new double[] { 25, -90, 90, 0, 0, 0 }),
                "加载前只更新一轴不应把其它轴的初始角清零。");
        }

        var boundedConfig = new DigitalSimulationConfiguration
        {
            Robot_Model = RobotModelKind.KR_10_R1440_2,
            Joint_Response_Frequency = 0,
        };
        var boundedModel = new Digital_Simulation(boundedConfig);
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

            boundedConfig.Joint_Response_Frequency = 2;
            var belowLimits = calibration.Joints.Select(joint => joint.Minimum - 1000).ToArray();
            viewer.SetJoints(belowLimits);
            await DrainAsync();
            double[] targets;
            var targetReader = typeof(RobotViewer).GetMethod("CaptureJointTargetsLocked", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var synchronization = typeof(RobotViewer).GetField("_updateSync", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(viewer)!;
            lock (synchronization) targets = (double[])targetReader.Invoke(viewer, null)!;
            Check(targets.SequenceEqual(calibration.Joints.Select(joint => joint.Minimum)),
                "平滑插值目标没有在计算之前限制到机型行程。");

            boundedConfig.Joint_Response_Frequency = 0;
            viewer.SetJoints([13, -54, 79, 15, 16, 17]);
            await DrainAsync();
            Check(boundedScene.Angles.SequenceEqual(new double[] { 13, -54, 79, 15, 16, 17 }),
                "异常帧或超限目标后无法继续跟随下一帧有效角度。");
        }

        var failedScene = new RecordingScene { FailInitialization = true };
        var recoveredScene = new RecordingScene();
        var attempts = 0;
        using (var viewer = new RobotViewer(_ => attempts++ == 0 ? failedScene : recoveredScene)
               { Model = new Digital_Simulation(new DigitalSimulationConfiguration()) })
        {
            var load = viewer.LoadAsync();
            NotifyReady(viewer);
            try { await load; throw new InvalidOperationException("预期首次初始化失败。"); }
            catch (InvalidDataException) { }
            Check(failedScene.Disposed, "失败场景没有释放。");
            var corrected = new Digital_Simulation(new DigitalSimulationConfiguration());
            viewer.Model = corrected;
            await WaitUntilAsync(() => corrected.StatusMessage == "模型已加载");
            Check(attempts == 2 && recoveredScene.ApplyCount >= 1, "修正 Model 后没有重新加载。");
        }

        var closingScene = new RecordingScene { RobotGate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        using (var viewer = new RobotViewer(_ => closingScene) { Model = new Digital_Simulation(new DigitalSimulationConfiguration()) })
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
        public void ApplyAll(IEnumerable<JointViewModel> joints)
        {
            ObjectDisposedException.ThrowIf(Disposed, this);
            Angles = joints.Select(joint => joint.Angle).ToArray();
            ApplyCount++;
        }
        public void ApplyJoint(JointViewModel joint) { }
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
        public void SetOrbit(double speedDegreesPerSecond, double startAngleDegrees, double elevationDegrees) => OrbitCount++;
        public RenderQuality Quality { get; private set; }
        public void SetRenderQuality(RenderQuality quality) => Quality = quality;
        public void Dispose() => Disposed = true;
    }
}
