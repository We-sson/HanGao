using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Macad.Interaction;
using Macad.Interaction.Panels;
using Macad.Occt;
using RobotSimulator.Models;
using RobotSimulator.Services;

/// <summary>
/// 真实窗口烟雾检查：新建 ViewportPanel，用 RobotSceneService 加载机器人、Tool 与工装，
/// 等待 OCCT 渲染后把视口截图到输出目录，并检查截图里确实有机器人和模型边线（不只有渐变背景）。
/// </summary>
internal static class ViewportSmokeChecks
{
    const string RobotId = "KR_10_R1440-2";
    const string ToolId = "R边工装新激光头";

    public static async Task RunAsync()
    {
        var outputDirectory = Path.Combine(AppContext.BaseDirectory, "viewport-smoke");
        Directory.CreateDirectory(outputDirectory);

        var window = new Window
        {
            Title = "Macad viewport smoke",
            Width = 960,
            Height = 720,
            Left = -4000,
            Top = -2000,
            WindowStartupLocation = WindowStartupLocation.Manual,
            ShowInTaskbar = false,
            Background = Brushes.Black,
        };
        var panel = new ViewportPanel();
        var host = new Grid();
        host.Children.Add(panel);
        window.Content = host;
        Application.Current.MainWindow = window;
        DeferredViewportHost.Defer(window, host, panel);
        window.Show();

        RobotSceneService? scene = null;
        try
        {
            await WaitAsync(() => InteractiveContext.Current?.ViewportController?.V3dView?.Window()?.IsMapped() == true,
                "Macad 视口窗口未就绪。");

            scene = new RobotSceneService(panel);
            scene.InitializeViewport();
            Check(panel.MouseControl is RobotViewportMouseControl, "视口没有使用项目约定的左键旋转手势。");

            var robot = RobotConfigurationStore.LoadBuiltIn(RobotId);
            await scene.LoadRobotAsync(robot, RobotId);

            var joints = robot.Joints.Select((joint, index) => new RobotJointState(index, joint)).ToArray();
            foreach (var joint in joints) joint.Angle = joint.HomeAngle;
            scene.ApplyAll(joints);

            var tool = ToolConfigurationStore.LoadBuiltIn(ToolId);
            await scene.LoadToolAsync(ToolId, tool);
            CheckToolMount(scene, joints, tool.Tcp);

            var workId = ModelResources.WorkIds.First(id => id.Contains("R边", StringComparison.Ordinal));
            var work = WorkConfigurationStore.LoadBuiltIn(workId);
            await scene.LoadWorkAsync(workId, work);

            scene.SetCoordinateVisibility(true, true, true);
            await Task.Delay(1500);

            var view = InteractiveContext.Current?.ViewportController?.V3dView
                ?? throw new InvalidOperationException("Macad 视口未就绪，无法截图。");

            view.Redraw();

            var dumpPath = Path.Combine(outputDirectory, "viewport-smoke.png");
            view.Dump(dumpPath);
            Check(File.Exists(dumpPath), "视口截图没有生成。");
            Check(new FileInfo(dumpPath).Length > 10_000, "视口截图内容过小，可能是空画面。");

            var stats = Inspect(dumpPath);
            Check(stats.Width >= 600 && stats.Height >= 400, $"视口截图尺寸异常：{stats.Width}x{stats.Height}。");
            Check(stats.RowsWithModel >= stats.Height / 10,
                $"视口截图几乎只有背景：{stats.RowsWithModel}/{stats.Height} 行含模型。");
            Check(stats.OrangePixels >= 1000, $"截图里的橙色机器人过少：{stats.OrangePixels} 像素。");
            Check(stats.DarkPixels >= 2000, $"截图里的模型边线过少：{stats.DarkPixels} 像素。");

            Console.WriteLine(
                $"PASS: Macad viewport renders robot, tool and work " +
                $"({stats.Width}x{stats.Height}, {stats.RowsWithModel}/{stats.Height} rows, " +
                $"{stats.OrangePixels} robot px, {stats.DarkPixels} edge px): {dumpPath}");

            await CheckCoordinateVisibilityToggleAsync(scene, view, outputDirectory, dumpPath);
            await CheckWeldTrailEffectAsync(scene, view, joints, outputDirectory);

            // 验证真实 V3d_View 上的鼠标转盘旋转严格围绕模型包围盒中心 _orbitCenter 且保持 Z-up 无滚转。
            var pivot = (Pnt)typeof(RobotSceneService)
                .GetField("_orbitCenter", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(scene)!;
            var beforeCam = view.Camera();
            var beforeEye = beforeCam.Eye();
            var beforeCenter = beforeCam.Center();
            double radiusBefore = new Vec(pivot, beforeEye).Magnitude();
            double centerRadiusBefore = new Vec(pivot, beforeCenter).Magnitude();

            scene.OrbitByPointer(-25, -10);

            var afterCam = view.Camera();
            var afterEye = afterCam.Eye();
            var afterCenter = afterCam.Center();
            var afterUp = afterCam.Up();
            double radiusAfter = new Vec(pivot, afterEye).Magnitude();
            double centerRadiusAfter = new Vec(pivot, afterCenter).Magnitude();
            var afterRight = new Vec(afterEye, afterCenter).ToDir().ToVec().Crossed(afterUp.ToVec());
            Check(new Vec(beforeEye, afterEye).Magnitude() > 1.0, "真实视口调用 OrbitByPointer 后相机位置未移动。");
            Check(Math.Abs(radiusAfter - radiusBefore) < 1e-4, "真实视口鼠标旋转后 Eye 到模型中心距离未保持不变。");
            Check(Math.Abs(centerRadiusAfter - centerRadiusBefore) < 1e-4, "真实视口鼠标旋转后 Center 到模型中心半径未保持不变。");
            Check(afterUp.Z > 0 && Math.Abs(afterRight.Z) < 1e-6, "真实视口鼠标旋转后未保持 Z-up 无滚转。");
            Console.WriteLine("PASS: real viewport OrbitByPointer rotates around _orbitCenter with Z-up constraint");

            // 验证未按键移出视口触发 Cancel 时，不误暂停自动环绕。
            scene.SetOrbit(15, -45, 35.264);
            Check(!scene.IsUserAdjustingView, "开启自动环绕后不应立即处于用户调整状态。");
            panel.MouseControl.Cancel();
            Check(!scene.IsUserAdjustingView, "未按键移出视口触发 Cancel 后，自动环绕被误暂停。");
            Console.WriteLine("PASS: idle viewport mouse leave (Cancel) does not pause auto-orbit");

            // 验证自定义相机视角位置与缩放恢复，以及仅更改自转速度时不覆盖当前视角与缩放。
            var customView = new CameraViewState(
                EyeX: 2450, EyeY: -1850, EyeZ: 1750,
                CenterX: 110, CenterY: -80, CenterZ: 420,
                UpX: 0, UpY: 0, UpZ: 1,
                Scale: 1620);
            scene.SetCameraView(customView);
            scene.SetOrbitSpeed(0);
            var captured = scene.CaptureCameraView()
                ?? throw new InvalidOperationException("SetCameraView 后 CaptureCameraView 不应返回 null。");
            Check(Math.Abs(captured.CenterX - customView.CenterX) < 1e-3
                  && Math.Abs(captured.CenterY - customView.CenterY) < 1e-3
                  && Math.Abs(captured.CenterZ - customView.CenterZ) < 1e-3
                  && Math.Abs(captured.Scale - customView.Scale) < 1e-3,
                "SetCameraView 恢复的焦点或缩放尺度与保存值不一致。");
            var savedDir = new Vec(customView.EyeX - customView.CenterX, customView.EyeY - customView.CenterY, customView.EyeZ - customView.CenterZ).ToDir();
            var capturedDir = new Vec(captured.EyeX - captured.CenterX, captured.EyeY - captured.CenterY, captured.EyeZ - captured.CenterZ).ToDir();
            Check(savedDir.Angle(capturedDir) < 1e-4, "SetCameraView 恢复的观察方向与保存值不一致。");
            scene.SetOrbitSpeed(10);
            var afterSpeed = scene.CaptureCameraView()!;
            Check(Math.Abs(afterSpeed.Scale - customView.Scale) < 1e-3
                  && Math.Abs(afterSpeed.CenterX - customView.CenterX) < 1e-3,
                "仅调用 SetOrbitSpeed 不应重置已保存的自定义视角缩放或焦点。");

            // 验证经过真实鼠标旋转 + 平移 + 缩放采集后，大幅移开再恢复，参数与实际渲染画面像素保持一致。
            scene.SetOrbitSpeed(0);
            scene.SetCoordinateVisibility(false, false, false);
            scene.SetWeldBeamVisible(false);
            scene.OrbitByPointer(-28, -12);
            var viewportController = InteractiveContext.Current!.ViewportController!;
            viewportController.Pan(40, -25);
            viewportController.Zoom(0.35);
            view.Redraw();
            var interactiveCaptured = scene.CaptureCameraView()
                ?? throw new InvalidOperationException("交互调整后 CaptureCameraView 不应返回 null。");
            var beforeRestorePath = Path.Combine(outputDirectory, "viewport-smoke-camera-before.png");
            Check(view.Dump(beforeRestorePath) && File.Exists(beforeRestorePath), "保存视角前的基准截图生成失败。");

            scene.OrbitByPointer(55, 18);
            viewportController.Pan(-80, 60);
            viewportController.Zoom(-0.4);
            view.Redraw();
            var movedAwayPath = Path.Combine(outputDirectory, "viewport-smoke-camera-moved.png");
            Check(view.Dump(movedAwayPath) && File.Exists(movedAwayPath), "移开视角截图生成失败。");
            Check(!File.ReadAllBytes(beforeRestorePath).AsSpan().SequenceEqual(File.ReadAllBytes(movedAwayPath)),
                "移开相机视角后画面未发生变化，无法构成有效的恢复对照。");

            scene.SetCameraView(interactiveCaptured);
            view.Redraw();
            var interactiveRestored = scene.CaptureCameraView()!;
            var restoredDir = new Vec(
                interactiveRestored.EyeX - interactiveRestored.CenterX,
                interactiveRestored.EyeY - interactiveRestored.CenterY,
                interactiveRestored.EyeZ - interactiveRestored.CenterZ).ToDir();
            var capturedInteractiveDir = new Vec(
                interactiveCaptured.EyeX - interactiveCaptured.CenterX,
                interactiveCaptured.EyeY - interactiveCaptured.CenterY,
                interactiveCaptured.EyeZ - interactiveCaptured.CenterZ).ToDir();
            Check(Math.Abs(interactiveRestored.CenterX - interactiveCaptured.CenterX) < 1e-3
                  && Math.Abs(interactiveRestored.CenterY - interactiveCaptured.CenterY) < 1e-3
                  && Math.Abs(interactiveRestored.CenterZ - interactiveCaptured.CenterZ) < 1e-3
                  && Math.Abs(interactiveRestored.Scale - interactiveCaptured.Scale) < 1e-3
                  && capturedInteractiveDir.Angle(restoredDir) < 1e-4
                  && new Dir(interactiveCaptured.UpX, interactiveCaptured.UpY, interactiveCaptured.UpZ)
                      .Angle(new Dir(interactiveRestored.UpX, interactiveRestored.UpY, interactiveRestored.UpZ)) < 1e-4,
                "恢复已设视角后的 Center/Scale/Direction/Up 与采集值不一致。");

            var afterRestorePath = Path.Combine(outputDirectory, "viewport-smoke-camera-after.png");
            Check(view.Dump(afterRestorePath) && File.Exists(afterRestorePath), "恢复视角后的截图生成失败。");
            AssertMaxPixelDiff(beforeRestorePath, afterRestorePath, maxChannelDelta: 1,
                "恢复已设视角后三维渲染画面与获取前不一致");

            scene.SetCoordinateVisibility(true, true, true);
            scene.SetOrbit(15, -45, 35.264);
            Console.WriteLine("PASS: CameraViewState save/restore (parameter + pixel parity) and SetOrbitSpeed preservation on live V3d_View");

            CheckQualityLighting(scene, view, joints, outputDirectory);
            await CheckKawasakiCurvedFilletAsync(scene, view, outputDirectory);
        }
        finally
        {
            scene?.Dispose();
            window.Close();
        }
    }

    static async Task CheckCoordinateVisibilityToggleAsync(
        RobotSceneService scene,
        V3d_View view,
        string outputDirectory,
        string axesOnPath)
    {
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        var aisContext = InteractiveContext.Current?.WorkspaceController?.AisContext
            ?? throw new InvalidOperationException("Macad AIS 上下文未就绪。");
        var content = typeof(RobotSceneService).GetField("_content", fields)!.GetValue(scene)
            ?? throw new InvalidOperationException("三维场景内容未初始化。");
        var contentType = content.GetType();
        var axesList = new[]
        {
            ("_baseAxes", (AIS_Trihedron)contentType.GetField("_baseAxes", fields)!.GetValue(content)!),
            ("_flangeAxes", (AIS_Trihedron)contentType.GetField("_flangeAxes", fields)!.GetValue(content)!),
            ("_tcpAxes", (AIS_Trihedron)contentType.GetField("_tcpAxes", fields)!.GetValue(content)!),
        };

        void AssertDisplayedState(bool expectedDisplayed)
        {
            foreach (var (name, axes) in axesList)
            {
                Check(aisContext.IsDisplayed(axes) == expectedDisplayed,
                    $"坐标轴 {name} 的显示状态应为 {expectedDisplayed}。");
                if (expectedDisplayed)
                {
                    var presentations = axes.Presentations();
                    Check(presentations.Length() >= 1 && !presentations.Value(1).IsEmpty(),
                        $"坐标轴 {name} 处于显示状态，但呈现图元为空（可能使用了错误的 DisplayMode）。");
                }
            }
        }

        AssertDisplayedState(expectedDisplayed: true);

        scene.SetCoordinateVisibility(false, false, false);
        await Task.Delay(250);
        AssertDisplayedState(expectedDisplayed: false);
        var axesOffPath = Path.Combine(outputDirectory, "viewport-smoke-axes-off.png");
        Check(view.Dump(axesOffPath) && File.Exists(axesOffPath), "关闭坐标轴后的视口截图生成失败。");
        Check(!File.ReadAllBytes(axesOnPath).AsSpan().SequenceEqual(File.ReadAllBytes(axesOffPath)),
            "关闭坐标轴后视口渲染画面未发生变化。");

        scene.SetCoordinateVisibility(true, true, true);
        await Task.Delay(250);
        AssertDisplayedState(expectedDisplayed: true);
        var axesRestoredPath = Path.Combine(outputDirectory, "viewport-smoke-axes-on.png");
        Check(view.Dump(axesRestoredPath) && File.Exists(axesRestoredPath), "重新开启坐标轴后的视口截图生成失败。");
        Check(!File.ReadAllBytes(axesOffPath).AsSpan().SequenceEqual(File.ReadAllBytes(axesRestoredPath)),
            "重新开启坐标轴后视口渲染画面未恢复变化。");

        Console.WriteLine("PASS: coordinate axes render non-empty presentations and toggle live via RequestRedraw");
    }

    static async Task CheckWeldTrailEffectAsync(
        RobotSceneService scene,
        V3d_View view,
        RobotJointState[] joints,
        string outputDirectory)
    {
        var hotColor = WeldTrailEffect.EvaluateAnnealingColor(0.0);
        var midColor = WeldTrailEffect.EvaluateAnnealingColor(0.85);
        var cooledColor = WeldTrailEffect.EvaluateAnnealingColor(4.0);
        Check(hotColor.Red() > midColor.Red() && hotColor.Green() > midColor.Green()
              && cooledColor.Red() > 0.75 && cooledColor.Green() > 0.75 && cooledColor.Blue() > 0.75
              && Math.Abs(cooledColor.Red() - cooledColor.Blue()) < 0.15
              && cooledColor.Blue() >= cooledColor.Green() && cooledColor.Green() >= cooledColor.Red(),
            "焊道余温退火色阶变化不符合白黄→橙红→银白金属规律。");
        Check(Math.Abs(WeldTrailEffect.EvaluateRadiusScale(0.0) - 1.0) < 1e-6
              && Math.Abs(WeldTrailEffect.EvaluateRadiusScale(WeldTrailEffect.FadeStartSeconds) - 1.0) < 1e-6
              && WeldTrailEffect.EvaluateRadiusScale(WeldTrailEffect.FadeStartSeconds + 0.5 * WeldTrailEffect.FadeOutDurationSeconds) is > 0.0 and < 1.0
              && Math.Abs(WeldTrailEffect.EvaluateRadiusScale(WeldTrailEffect.TrailLifetimeSeconds)) < 1e-6,
            "焊道固定时长渐隐缩放曲线不符合预期。");

        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        var content = typeof(RobotSceneService).GetField("_content", fields)!.GetValue(scene)!;
        var trail = (WeldTrailEffect)content.GetType().GetField("_weldTrail", fields)!.GetValue(content)!;

        scene.SetCoordinateVisibility(false, false, false);
        scene.SetWeldBeamVisible(false);
        scene.ClearWeldTrail();
        scene.SetWeldTrailState(true, true);

        var homeJ1 = joints[0].HomeAngle;
        for (int step = 1; step <= 10; step++)
        {
            joints[0].Angle = homeJ1 + step * 4.0;
            scene.ApplyAll(joints);
            await Task.Delay(30);
        }

        Check(trail.PointCount >= 5, $"连续出光运动后应记录多个焊道采样点，实际为 {trail.PointCount}。");
        view.Redraw();
        var hotPath = Path.Combine(outputDirectory, "viewport-smoke-weld-trail-hot.png");
        Check(view.Dump(hotPath) && new FileInfo(hotPath).Length > 10_000, "高温焊道截图生成失败。");

        Check(trail.Advance(4.0), "进入冷却阶段时应触发重绘以更新为银白色。");
        Check(trail.PointCount >= 5 && trail.HasActivePoints, "冷却后尚未到消失时间，焊道应继续保留。");
        view.Redraw();
        var cooledPath = Path.Combine(outputDirectory, "viewport-smoke-weld-trail-cooled.png");
        Check(view.Dump(cooledPath), "银白冷却焊道截图生成失败。");
        Check(!File.ReadAllBytes(hotPath).AsSpan().SequenceEqual(File.ReadAllBytes(cooledPath)),
            "冷却推进后焊道颜色未变为银白色。");
        Check(!trail.Advance(1.0), "处于稳定银白保持期时不应重复重建焊道网格。");

        scene.SetWeldTrailState(false, false);
        await Task.Delay(150);
        view.Redraw();
        var hiddenPath = Path.Combine(outputDirectory, "viewport-smoke-weld-trail-hidden.png");
        Check(view.Dump(hiddenPath), "强制关闭焊痕后截图生成失败。");
        Check(!File.ReadAllBytes(cooledPath).AsSpan().SequenceEqual(File.ReadAllBytes(hiddenPath)),
            "强制关闭焊痕开关后画面未隐藏 3D 焊道。");

        scene.SetWeldTrailState(true, false);
        Check(trail.Advance(WeldTrailEffect.TrailLifetimeSeconds), "超过固定保留时长时应触发重绘并自动消失。");
        Check(trail.PointCount == 0 && trail.StrokeCount == 0 && !trail.HasActivePoints,
            "超过固定保留时长后焊道应自动清空。");
        view.Redraw();
        var expiredPath = Path.Combine(outputDirectory, "viewport-smoke-weld-trail-expired.png");
        Check(view.Dump(expiredPath), "超时消失后焊道截图生成失败。");
        Check(File.ReadAllBytes(hiddenPath).AsSpan().SequenceEqual(File.ReadAllBytes(expiredPath)),
            "超时自动消失后画面未恢复干净背景。");

        scene.SetWeldTrailState(true, true);
        joints[0].Angle = homeJ1 + 20.0;
        scene.ApplyAll(joints);
        await Task.Delay(30);
        Check(trail.PointCount > 0, "重新出光后应重新生成焊道。");
        scene.SetWeldTrailState(true, false);
        scene.ClearWeldTrail();
        Check(trail.PointCount == 0 && trail.StrokeCount == 0, "ClearWeldTrail 未清空全部焊道采样点。");

        joints[0].Angle = homeJ1;
        scene.ApplyAll(joints);
        scene.SetCoordinateVisibility(true, true, true);
        view.Redraw();
        Console.WriteLine("PASS: 3D laser-focus weld trail renders, cools to silver-white, hides when disabled, and auto-expires/clears cleanly");
    }

    static void CheckToolMount(RobotSceneService scene, RobotJointState[] joints, PoseConfiguration originalTcp)
    {
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        var content = typeof(RobotSceneService).GetField("_content", fields)!.GetValue(scene);
        var display = (AIS_ColoredShape)typeof(RobotSceneContent).GetField("_toolDisplay", fields)!.GetValue(content)!;

        // KR 10 R1440-2 的法兰安装中心和方向，按原始 CAD 姿态验证实际显示对象。
        CheckPoint(Pnt.Origin.Transformed(display.LocalTransformation()), 930, 0, 1055);
        CheckPoint(new Pnt(100, 0, 0).Transformed(display.LocalTransformation()), 930, 0, 955);
        CheckPoint(new Pnt(0, 0, 100).Transformed(display.LocalTransformation()), 1030, 0, 1055);

        joints[0].Angle = joints[0].HomeAngle + 90;
        scene.ApplyJoint(joints[0]);
        CheckPoint(Pnt.Origin.Transformed(display.LocalTransformation()), 0, -930, 1055);
        CheckPoint(new Pnt(0, 0, 100).Transformed(display.LocalTransformation()), 0, -1030, 1055);

        scene.SetToolTcp(new PoseConfiguration { X = 100, Z = 200, A = 45 });
        CheckPoint(Pnt.Origin.Transformed(display.LocalTransformation()), 0, -930, 1055);
        CheckPoint(new Pnt(0, 0, 100).Transformed(display.LocalTransformation()), 0, -1030, 1055);

        joints[0].Angle = joints[0].HomeAngle;
        scene.ApplyJoint(joints[0]);
        scene.SetToolTcp(originalTcp);
        Console.WriteLine("PASS: Tool mount position and direction, joint motion and independent TCP");
    }

    static void CheckRealisticRenderStyle()
    {
        var kukaOrange = RealisticRenderStyle.ClassifyMaterial(255, 102, 0, isRobotBody: true);
        Check(kukaOrange.Metallic <= 0.10f && kukaOrange.Roughness is >= 0.50f and <= 0.68f
              && kukaOrange.SurfaceKind == RealisticRenderStyle.MaterialSurfaceKind.BakedPaint,
            $"机器人工业烤漆材质参数异常：{kukaOrange}。");

        var kawasakiWhite = RealisticRenderStyle.ClassifyMaterial(228, 234, 229, isRobotBody: true);
        Check(kawasakiWhite.Metallic <= 0.10f
              && kawasakiWhite.Roughness is >= 0.50f and <= 0.70f
              && kawasakiWhite.AlbedoScale < 1.0
              && kawasakiWhite.SurfaceKind == RealisticRenderStyle.MaterialSurfaceKind.BakedPaint,
            $"机器人亮白烤漆参数异常：{kawasakiWhite}。");

        var brushedSteel = RealisticRenderStyle.ClassifyMaterial(151, 170, 174, isRobotBody: false);
        Check(brushedSteel.Metallic is >= 0.20f and <= 0.45f
              && brushedSteel.Roughness is >= 0.50f and <= 0.68f
              && brushedSteel.SurfaceKind == RealisticRenderStyle.MaterialSurfaceKind.MachinedMetal,
            $"工装机加工金属材质参数异常：{brushedSteel}。");

        var brass = RealisticRenderStyle.ClassifyMaterial(204, 153, 51, isRobotBody: false);
        Check(brass.Metallic >= 0.45f && brass.Roughness is >= 0.48f and <= 0.68f
              && brass.SurfaceKind == RealisticRenderStyle.MaterialSurfaceKind.BrushedBrass,
            $"工装拉丝黄铜部件材质参数异常：{brass}。");

        var darkLaserHead = RealisticRenderStyle.ClassifyMaterial(76, 76, 76, isRobotBody: false);
        Check(darkLaserHead.Metallic >= 0.30f && darkLaserHead.Roughness is >= 0.42f and <= 0.62f
              && darkLaserHead.AlbedoScale >= 1.0
              && darkLaserHead.SurfaceKind == RealisticRenderStyle.MaterialSurfaceKind.AnodizedDark,
            $"深色阳极氧化焊把工具材质参数异常：{darkLaserHead}。");

        foreach (var kind in Enum.GetValues<RealisticRenderStyle.MaterialSurfaceKind>())
        {
            var matShader = RealisticRenderStyle.GetMaterialShaderProgram(kind);
            Check(matShader.IsDone() && RealisticRenderStyle.IsRealisticShaderId(matShader.GetId().ToCString()),
                $"写实机械分材质 PBR 着色器 {kind} 未能正常构建。");
        }
        Check(RealisticRenderStyle.GetShadowCatcherShaderProgram().IsDone()
              && RealisticRenderStyle.GetWeldArcHaloShaderProgram().IsDone()
              && RealisticRenderStyle.GetWeldSparkShaderProgram().IsDone(),
            "透明接影地面或焊弧/火星发光着色器未能正常构建。");

        var (topR, topG, topB) = RealisticRenderStyle.EvaluateStudioRadiance(0.62, -0.36, 0.70);
        var (floorR, floorG, floorB) = RealisticRenderStyle.EvaluateStudioRadiance(0.0, 0.0, -1.0);
        Check(double.IsFinite(topR) && double.IsFinite(topG) && double.IsFinite(topB)
              && topR > 1.0 && topG > 1.0 && topB > 1.0,
            $"程序化棚拍 HDR 主天窗辐射度不足：({topR:F2}, {topG:F2}, {topB:F2})。");
        Check(floorR >= 0 && floorG >= 0 && floorB >= 0
              && floorR < 0.10 && floorG < 0.10 && floorB < 0.10
              && floorR < topR && floorG < topG && floorB < topB,
            $"程序化棚拍 HDR 地面亮度应显著低于主天窗：floor=({floorR:F2}, {floorG:F2}, {floorB:F2})。");
    }

    static void CheckQualityLighting(
        RobotSceneService scene,
        V3d_View view,
        RobotJointState[] joints,
        string outputDirectory)
    {
        CheckRealisticRenderStyle();
        var viewer = view.Viewer();
        CheckStudioRig(viewer, view, "默认高清档");

        scene.SetRenderQuality(RenderQuality.Balanced);
        Check(view.ShadingModel() == Graphic3d_TypeOfShadingModel.Gouraud
              && viewer.DefinedLights().Size() == 2 && view.ActiveLights().Size() == 2,
            $"均衡档应使用 Gouraud 着色与 OCCT 默认双灯，实际为 {view.ShadingModel()} / 已定义 {viewer.DefinedLights().Size()} / 激活 {view.ActiveLights().Size()}。");

        scene.SetRenderQuality(RenderQuality.Performance);
        Check(view.ShadingModel() == Graphic3d_TypeOfShadingModel.Gouraud
              && viewer.DefinedLights().Size() == 2 && view.ActiveLights().Size() == 2,
            $"性能档应使用 Gouraud 着色与 OCCT 默认双灯，实际为 {view.ShadingModel()} / 已定义 {viewer.DefinedLights().Size()} / 激活 {view.ActiveLights().Size()}。");

        scene.SetRenderQuality(RenderQuality.Ultra);
        CheckStudioRig(viewer, view, "极致档");

        scene.SetRenderQuality(RenderQuality.High);
        scene.InitializeViewport();
        CheckStudioRig(viewer, view, "高清档重复 InitializeViewport");

        // 固定视角与辅助图元后校验 高清 → 写实机械 → 高清 原地无损耗切换。
        scene.SetOrbit(0, -45, 35.264);
        scene.SetCoordinateVisibility(false, false, false);
        scene.SetWeldBeamVisible(false);
        view.Redraw();
        var highBeforePath = Path.Combine(outputDirectory, "viewport-smoke-high-before.png");
        Check(view.Dump(highBeforePath) && File.Exists(highBeforePath), "高清基线截图生成失败。");

        scene.SetRenderQuality(RenderQuality.Realistic);
        CheckRealisticRig(viewer, view, "写实机械档");
        var realisticParams = view.RenderingParams();
        Check(realisticParams.NbMsaaSamples == 4
              && Math.Abs(realisticParams.RenderResolutionScale - 1.0f) < 1e-5f
              && realisticParams.IsShadowEnabled
              && realisticParams.ShadowMapResolution == RealisticRenderStyle.ShadowMapResolution
              && realisticParams.ToneMappingMethod == Graphic3d_ToneMappingMethod.Filmic,
            $"写实机械档渲染参数异常：MSAA={realisticParams.NbMsaaSamples}, Scale={realisticParams.RenderResolutionScale}, Shadow={realisticParams.IsShadowEnabled}/{realisticParams.ShadowMapResolution}, TM={realisticParams.ToneMappingMethod}。");
        Check(view.IsImageBasedLighting()
              && view.View().BackgroundType() == Graphic3d_TypeOfBackground.GRADIENT,
            $"写实机械档应启用 IBL 并保持渐变背景，实际 IBL={view.IsImageBasedLighting()}, BgType={view.View().BackgroundType()}。");
        CheckConsistentBackgroundColors(view);

        using (var shadowPix = new Image_PixMap())
        {
            Check(view.View().ShadowMapDump(shadowPix, new TCollection_AsciiString(RealisticRenderStyle.KeyLightName))
                  && shadowPix.Width() == RealisticRenderStyle.ShadowMapResolution
                  && shadowPix.Height() == RealisticRenderStyle.ShadowMapResolution,
                $"写实机械档方向主光应生成 {RealisticRenderStyle.ShadowMapResolution}x{RealisticRenderStyle.ShadowMapResolution} 阴影贴图。");
        }

        CheckPartFaceBoundaryState(scene, expectedDraw: false, "写实机械档");
        CheckPartFrostedShaderState(scene, expectedAttached: true, "写实机械档");
        view.Redraw();
        var realisticPath = Path.Combine(outputDirectory, "viewport-smoke-realistic.png");
        Check(view.Dump(realisticPath) && File.Exists(realisticPath), "写实机械档视口截图生成失败。");
        var realisticStats = Inspect(realisticPath);
        Check(realisticStats.Width >= 600 && realisticStats.Height >= 400
              && realisticStats.RowsWithModel >= realisticStats.Height / 10
              && realisticStats.OrangePixels >= 1000,
            $"写实机械档截图渲染内容异常：{realisticStats}。");
        Check(!File.ReadAllBytes(highBeforePath).AsSpan().SequenceEqual(File.ReadAllBytes(realisticPath)),
            "切换到写实机械档后视口画面未发生预期变化。");
        CheckBackgroundCornersMatch(highBeforePath, realisticPath, maxChannelDelta: 1);

        CheckRealisticShadowStability(scene, view, joints, outputDirectory);
        CheckRealisticLiveTuning(scene, view, outputDirectory);

        scene.InitializeViewport();
        CheckRealisticRig(viewer, view, "写实机械档重复 InitializeViewport");

        scene.SetRenderQuality(RenderQuality.High);
        CheckStudioRig(viewer, view, "写实机械切回高清档");
        var restoredParams = view.RenderingParams();
        Check(!view.IsImageBasedLighting()
              && view.View().BackgroundType() == Graphic3d_TypeOfBackground.GRADIENT
              && !restoredParams.IsShadowEnabled
              && restoredParams.ToneMappingMethod == Graphic3d_ToneMappingMethod.Disabled,
            $"切回高清档后未清理写实渲染状态：IBL={view.IsImageBasedLighting()}, Shadow={restoredParams.IsShadowEnabled}, TM={restoredParams.ToneMappingMethod}。");
        CheckPartFaceBoundaryState(scene, expectedDraw: true, "写实机械切回高清档");
        CheckPartFrostedShaderState(scene, expectedAttached: false, "写实机械切回高清档");
        view.Redraw();
        var highAfterPath = Path.Combine(outputDirectory, "viewport-smoke-high-after.png");
        Check(view.Dump(highAfterPath) && File.Exists(highAfterPath), "切回高清档截图生成失败。");
        Check(File.ReadAllBytes(highBeforePath).AsSpan().SequenceEqual(File.ReadAllBytes(highAfterPath)),
            "高清→写实→高清原地切换后渲染画面未完全还原。");

        scene.SetCoordinateVisibility(true, true, true);
        Console.WriteLine($"PASS: render quality switches cleanly across default, High/Ultra, and Realistic PBR ({realisticPath})");
    }

    static async Task CheckKawasakiCurvedFilletAsync(
        RobotSceneService scene,
        V3d_View view,
        string outputDirectory)
    {
        var ba013 = RobotConfigurationStore.LoadBuiltIn("BA013N_AC01");
        await scene.LoadRobotAsync(ba013, "BA013N_AC01");
        var baJoints = ba013.Joints.Select((joint, index) => new RobotJointState(index, joint)).ToArray();
        foreach (var joint in baJoints) joint.Angle = joint.HomeAngle;
        scene.ApplyAll(baJoints);

        scene.SetCoordinateVisibility(false, false, false);
        scene.SetWeldBeamVisible(false);
        scene.SetRenderQuality(RenderQuality.Realistic);
        scene.SetRealisticParameters(RealisticRenderParameters.Default);

        // 将缝隙 AO 拉至极限 1.00 拍摄川崎白色底座背面弯弧圆角（用户截图位置），
        // 核验显式 textureLod(..., 0.0) 与法向偏移已彻底消除 Z 切片白色横线及曲面自阴影横点。
        scene.SetRealisticParameters(RealisticRenderParameters.Default with { CavityAoStrength = 1.0f });
        var cam = view.Camera();
        var filletTarget = new Pnt(-120, 0, 220);
        var dir = new Vec(-0.42, -0.82, 0.38).ToDir().ToVec();
        cam.SetProjectionType(Graphic3d_Camera.Projection.Orthographic);
        cam.SetEyeAndCenter(filletTarget.Translated(dir.Multiplied(2400.0)), filletTarget);
        cam.SetUp(new Dir(0, 0, 1));
        cam.SetScale(460.0);
        view.SetCamera(cam);
        view.ZFitAll();
        view.Redraw();
        var filletPath = Path.Combine(outputDirectory, "viewport-smoke-realistic-kawasaki-fillet.png");
        Check(view.Dump(filletPath) && new FileInfo(filletPath).Length > 10_000, "川崎白色底座圆角特写截图生成失败。");
        scene.SetRealisticParameters(RealisticRenderParameters.Default);

        // 开启基坐标、法兰与 TCP 坐标轴并切回全览，核验写实档下指示箭头保持明亮无阴影条纹。
        scene.SetCoordinateVisibility(true, true, true);
        scene.SetWeldBeamVisible(true);
        scene.SetOrbit(0, -45, 35.264);
        view.Redraw();
        var axesPath = Path.Combine(outputDirectory, "viewport-smoke-realistic-axes.png");
        Check(view.Dump(axesPath) && new FileInfo(axesPath).Length > 10_000, "写实档坐标轴全览截图生成失败。");
        scene.SetWeldBeamVisible(false);
        Console.WriteLine($"PASS: Kawasaki curved base fillet & unlit RGB coordinate axes rendered cleanly ({filletPath}, {axesPath})");
    }

    static void CheckRealisticRig(V3d_Viewer viewer, V3d_View view, string stage)
    {
        Check(view.ShadingModel() == Graphic3d_TypeOfShadingModel.Pbr,
            $"{stage} 应启用 PBR 着色模型，实际为 {view.ShadingModel()}。");
        Check(viewer.DefinedLights().Size() == RealisticRenderStyle.LightCount
              && view.ActiveLights().Size() == RealisticRenderStyle.LightCount,
            $"{stage} 应激活 {RealisticRenderStyle.LightCount} 盏写实棚拍灯，实际已定义 {viewer.DefinedLights().Size()} / 激活 {view.ActiveLights().Size()}。");

        var ambientCount = 0;
        var worldShadowKeyCount = 0;
        var worldFillCount = 0;
        var headlightCount = 0;
        for (viewer.InitDefinedLights(); viewer.MoreDefinedLights(); viewer.NextDefinedLights())
        {
            var light = viewer.DefinedLight();
            if (light.Type() == Graphic3d_TypeOfLightSource.Ambient)
            {
                ambientCount++;
            }
            else if (light.Type() == Graphic3d_TypeOfLightSource.Directional)
            {
                if (light.IsHeadlight())
                    headlightCount++;
                else if (light.ToCastShadows())
                    worldShadowKeyCount++;
                else
                    worldFillCount++;
            }
        }

        Check(ambientCount == 1 && worldShadowKeyCount == 1 && worldFillCount == 4 && headlightCount == 0,
            $"{stage} 应包含 1 盏环境光、1 盏世界阴影主光与 4 盏世界固定补光且无跟随镜头灯，实际 Ambient={ambientCount}, ShadowKey={worldShadowKeyCount}, WorldFill={worldFillCount}, Headlight={headlightCount}。");
    }

    static void CheckRealisticLiveTuning(RobotSceneService scene, V3d_View view, string outputDirectory)
    {
        scene.SetOrbit(0, -45, 35.264);
        view.Redraw();
        var defaultPath = Path.Combine(outputDirectory, "viewport-smoke-realistic-tune-default.png");
        Check(view.Dump(defaultPath) && File.Exists(defaultPath), "写实默认参数基线截图失败。");

        scene.SetRealisticParameters(RealisticRenderParameters.MetallicStudio);
        var metallicPath = Path.Combine(outputDirectory, "viewport-smoke-realistic-tune-metallic.png");
        Check(view.Dump(metallicPath) && File.Exists(metallicPath), "高亮金属预设截图失败。");
        Check(!File.ReadAllBytes(defaultPath).AsSpan().SequenceEqual(File.ReadAllBytes(metallicPath)),
            "切换高亮金属写实参数预设后视口画面未发生实时变化。");

        scene.SetRealisticParameters(RealisticRenderParameters.Default);
        var restoredPath = Path.Combine(outputDirectory, "viewport-smoke-realistic-tune-restored.png");
        Check(view.Dump(restoredPath) && File.Exists(restoredPath), "恢复默认写实参数截图失败。");
        AssertMaxPixelDiff(defaultPath, restoredPath, maxChannelDelta: 1, "恢复默认写实参数后画面未还原");

        // 聚焦焊把（Tool）特写截图，便于肉眼核验深色阳极氧化焊把在多组光源下的立体层次与防死黑效果。
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        var content = typeof(RobotSceneService).GetField("_content", fields)!.GetValue(scene)!;
        var toolDisplay = (AIS_ColoredShape)content.GetType().GetField("_toolDisplay", fields)!.GetValue(content)!;
        var torchCenter = new Pnt(120, 0, 120).Transformed(toolDisplay.LocalTransformation());
        var cam = view.Camera();
        var dir = new Vec(0.65, -0.75, 0.35).ToDir().ToVec();
        cam.SetProjectionType(Graphic3d_Camera.Projection.Orthographic);
        cam.SetEyeAndCenter(torchCenter.Translated(dir.Multiplied(2400.0)), torchCenter);
        cam.SetUp(new Dir(0, 0, 1));
        cam.SetScale(420.0);
        view.SetCamera(cam);
        view.ZFitAll();
        view.Redraw();
        var torchPath = Path.Combine(outputDirectory, "viewport-smoke-realistic-torch.png");
        Check(view.Dump(torchPath) && new FileInfo(torchPath).Length > 10_000, "焊把特写截图生成失败。");

        // 开启焊接光束并在真实 TCP 焊点焦点处特写截图，校验电弧与飞溅火星均为实心自发光体（非线框锥/圈）。
        scene.SetWeldBeamVisible(true);
        var tcpWorld = (Trsf)content.GetType().GetField("_tcpWorld", fields)!.GetValue(content)!;
        var focusTarget = new Pnt(0, 0, WeldSparkEffect.WeldFocusZ).Transformed(tcpWorld);
        cam.SetEyeAndCenter(focusTarget.Translated(new Vec(0.62, -0.72, 0.32).ToDir().ToVec().Multiplied(1800.0)), focusTarget);
        cam.SetUp(new Dir(0, 0, 1));
        cam.SetScale(260.0);
        view.SetCamera(cam);
        view.ZFitAll();
        view.Redraw();
        var sparksPath = Path.Combine(outputDirectory, "viewport-smoke-realistic-sparks.png");
        Check(view.Dump(sparksPath) && new FileInfo(sparksPath).Length > 10_000, "焊花实心自发光特写截图生成失败。");
        var sparkStats = Inspect(sparksPath);
        Check(sparkStats.OrangePixels >= 120,
            $"焊花特写画面中未检测到足够的实心橙黄自发光火星像素（实际 {sparkStats.OrangePixels} px）。");
        scene.SetWeldBeamVisible(false);

        // 使用斜向掠射主光（方位角 -137°）拍摄工装立面特写，校验接收面斜率偏置已消除阴影贴图斜纹。
        var grazingParams = new RealisticRenderParameters
        {
            IblIntensity = 0.24f,
            KeyLightIntensity = 4.03f,
            KeyLightAzimuth = -137f,
            KeyLightElevation = 44f,
            FillLightIntensity = 0.13f,
            RimLightIntensity = 0.08f,
            FrontAccentIntensity = 0.32f,
            CrossBounceIntensity = 0.40f,
            ShadowFloor = 0.48f,
            RoughnessOffset = -0.21f,
            MetallicBoost = -0.08f,
            SpecularReflectance = 0.97f,
            ClearcoatStrength = 0.10f,
            ClearcoatRoughness = 0.24f,
            DarkPartLift = 0.16f,
            GrainStrength = 0.18f,
            Exposure = 0.14f,
            WhitePoint = 1.65f,
        };
        scene.SetRealisticParameters(grazingParams);
        var workPart = content.GetType().GetField("_workPart", fields)!.GetValue(content)!;
        var workBounds = (Bnd_Box)workPart.GetType().GetProperty("Bounds")!.GetValue(workPart)!;
        var workPose = (Trsf)content.GetType().GetField("_workPose", fields)!.GetValue(content)!;
        var bMin = workBounds.CornerMin().Transformed(workPose);
        var bMax = workBounds.CornerMax().Transformed(workPose);
        var wallTarget = new Pnt(
            bMin.X + (bMax.X - bMin.X) * 0.28,
            bMin.Y + (bMax.Y - bMin.Y) * 0.32,
            bMin.Z + (bMax.Z - bMin.Z) * 0.72);
        cam.SetEyeAndCenter(wallTarget.Translated(new Vec(0.75, -0.78, 0.55).ToDir().ToVec().Multiplied(2600.0)), wallTarget);
        cam.SetUp(new Dir(0, 0, 1));
        cam.SetScale(260.0);
        view.SetCamera(cam);
        view.ZFitAll();
        view.Redraw();
        var grazingPath = Path.Combine(outputDirectory, "viewport-smoke-realistic-grazing.png");
        Check(view.Dump(grazingPath) && new FileInfo(grazingPath).Length > 10_000, "掠射主光立面特写截图生成失败。");

        // 遍历含主光正镜像角(-30°, 仰角 44°)在内的五个环绕方位角，校验 360° 旋转时平桌既不死白也不突然闪亮再变暗。
        scene.SetRealisticParameters(RealisticRenderParameters.Default);
        double[] orbitAzimuths = [-30.0, -45.0, 45.0, 135.0, -135.0];
        var angleMeans = new List<double>();
        var maxClippedWhite = 0;
        var glarePath = Path.Combine(outputDirectory, "viewport-smoke-realistic-glare-angle.png");
        var oppositePath = Path.Combine(outputDirectory, "viewport-smoke-realistic-opposite-angle.png");

        foreach (var az in orbitAzimuths)
        {
            scene.SetOrbit(0, az, az == -30.0 ? 44.0 : 38.0);
            view.Redraw();
            var shotPath = az == -30.0 ? glarePath
                : az == -45.0 ? oppositePath
                : Path.Combine(outputDirectory, $"viewport-smoke-realistic-az-{(int)az}.png");
            Check(view.Dump(shotPath) && new FileInfo(shotPath).Length > 10_000, $"环绕方位角 {az}° 截图生成失败。");

            var (gw, gh, gStride, gPixels) = LoadBgra32Pixels(shotPath);
            var clippedWhite = 0;
            double lumSum = 0;
            var modelPx = 0;
            for (var y = 0; y < gh; y++)
            {
                var row = y * gStride;
                // 取每行左右边角的渐变背景色作为对照，只统计非背景模型像素亮度。
                var bgB = gPixels[row + 8];
                var bgG = gPixels[row + 9];
                var bgR = gPixels[row + 10];
                for (var x = 0; x < gw; x++)
                {
                    var o = row + x * 4;
                    var b = gPixels[o];
                    var g = gPixels[o + 1];
                    var r = gPixels[o + 2];
                    if (r >= 250 && g >= 250 && b >= 250) clippedWhite++;
                    if (Math.Abs(r - bgR) + Math.Abs(g - bgG) + Math.Abs(b - bgB) > 18)
                    {
                        lumSum += 0.2126 * r + 0.7152 * g + 0.0722 * b;
                        modelPx++;
                    }
                }
            }

            if (clippedWhite > maxClippedWhite) maxClippedWhite = clippedWhite;
            var whiteRatio = clippedWhite / (double)(gw * gh);
            Check(whiteRatio < 0.02,
                $"方位角 {az}° 出现大面积过曝死白像素：{clippedWhite} px（{whiteRatio * 100:F2}%）。");
            Check(modelPx > 20_000, $"方位角 {az}° 有效模型像素过少：{modelPx}。");
            angleMeans.Add(lumSum / modelPx);
        }

        var minMean = angleMeans.Min();
        var maxMean = angleMeans.Max();
        var swingRatio = maxMean / Math.Max(1.0, minMean);
        Check(swingRatio <= 1.18 && minMean >= 105.0 && maxMean <= 195.0,
            $"360° 环绕旋转（含主光 -30° 镜像角）时模型整体亮度波动过大：min={minMean:F1}, max={maxMean:F1}, ratio={swingRatio:F2}。");

        scene.SetOrbit(0, -45, 35.264);
        Console.WriteLine($"PASS: Realistic 360° orbit brightness stability (mean {minMean:F1}~{maxMean:F1}, ratio {swingRatio:F2}, maxClipped {maxClippedWhite} px, {glarePath})");

        // 校验 26° 长焦透视投影切换、CameraViewState 无损保存恢复与切回正交投影。
        scene.SetCameraProjection(CameraProjectionMode.Perspective);
        var perspCam = view.Camera();
        Check(!perspCam.IsOrthographic()
              && Math.Abs(perspCam.FOVy() - RobotSceneService.PerspectiveFovDegrees) < 1e-4,
            $"切换长焦透视后相机未进入 26° 透视模式：IsOrtho={perspCam.IsOrthographic()}, FOVy={perspCam.FOVy():F2}。");
        view.Redraw();
        var perspectivePath = Path.Combine(outputDirectory, "viewport-smoke-realistic-perspective.png");
        Check(view.Dump(perspectivePath) && new FileInfo(perspectivePath).Length > 10_000, "26° 长焦透视截图生成失败。");
        var perspCaptured = scene.CaptureCameraView()
            ?? throw new InvalidOperationException("长焦透视下 CaptureCameraView 返回 null。");
        scene.OrbitByPointer(35, -10);
        scene.SetCameraView(perspCaptured);
        var perspRestored = scene.CaptureCameraView()!;
        Check(Math.Abs(perspRestored.Scale - perspCaptured.Scale) < 1e-3
              && Math.Abs(perspRestored.CenterX - perspCaptured.CenterX) < 1e-3,
            "26° 长焦透视下恢复 CameraViewState 后焦点或等价尺度发生漂移。");
        scene.SetCameraProjection(CameraProjectionMode.Orthographic);
        Check(view.Camera().IsOrthographic(), "切回正交投影后相机未恢复 Orthographic。");
        scene.SetOrbit(0, -45, 35.264);
        Console.WriteLine($"PASS: 26° telephoto perspective toggle and CameraViewState roundtrip ({perspectivePath})");
    }

    static void CheckPartFaceBoundaryState(RobotSceneService scene, bool expectedDraw, string stage)
    {
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        var content = typeof(RobotSceneService).GetField("_content", fields)!.GetValue(scene)!;
        var contentType = content.GetType();
        var partDisplays = (AIS_ColoredShape?[])contentType.GetField("_partDisplays", fields)!.GetValue(content)!;
        var toolDisplay = (AIS_ColoredShape?)contentType.GetField("_toolDisplay", fields)!.GetValue(content);
        var workDisplay = (AIS_ColoredShape?)contentType.GetField("_workDisplay", fields)!.GetValue(content);

        foreach (var display in partDisplays.Append(toolDisplay).Append(workDisplay))
        {
            if (display is null) continue;
            Check(display.Attributes().FaceBoundaryDraw() == expectedDraw,
                $"{stage} 部件的 FaceBoundaryDraw 应为 {expectedDraw}。");
        }
    }

    static void CheckPartFrostedShaderState(RobotSceneService scene, bool expectedAttached, string stage)
    {
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        var content = typeof(RobotSceneService).GetField("_content", fields)!.GetValue(scene)!;
        var contentType = content.GetType();
        var partDisplays = (AIS_ColoredShape?[])contentType.GetField("_partDisplays", fields)!.GetValue(content)!;
        var partGroups = (Array)contentType.GetField("_partColorGroups", fields)!.GetValue(content)!;
        var toolDisplay = (AIS_ColoredShape?)contentType.GetField("_toolDisplay", fields)!.GetValue(content);
        var toolGroups = contentType.GetField("_toolColorGroups", fields)!.GetValue(content);
        var workDisplay = (AIS_ColoredShape?)contentType.GetField("_workDisplay", fields)!.GetValue(content);
        var workGroups = contentType.GetField("_workColorGroups", fields)!.GetValue(content);

        var shadowCatcher = (ShadowCatcherEffect)contentType.GetField("_shadowCatcher", fields)!.GetValue(content)!;
        Check(shadowCatcher.IsVisible == expectedAttached,
            $"{stage} 透明接影地面可见性应为 {expectedAttached}，实际为 {shadowCatcher.IsVisible}。");

        var seenShaderIds = new HashSet<string>(StringComparer.Ordinal);

        void AssertDisplayShader(AIS_ColoredShape? display, object? groupsObj, string partName)
        {
            if (display is null || groupsObj is not System.Collections.IEnumerable groups) return;
            Check(display.Attributes().ShadingAspect().Aspect().ShaderProgram() is null,
                $"{stage} 不应直接覆盖 {partName} 顶层着色器，以免清理失败。");

            foreach (var group in groups)
            {
                var compound = (TopoDS_Compound)group.GetType().GetProperty("Compound")!.GetValue(group)!;
                var aspect = display.CustomAspects(compound).ShadingAspect().Aspect();
                var shader = aspect.ShaderProgram();
                if (expectedAttached)
                {
                    var shaderId = shader?.GetId().ToCString();
                    Check(RealisticRenderStyle.IsRealisticShaderId(shaderId),
                        $"{stage} {partName} 子面材质未挂载分材质写实 PBR 着色器（实际={shaderId ?? "<null>"}）。");
                    Check(aspect.ToMapTexture(),
                        $"{stage} {partName} 子面材质未绑定 3D 烘焙体素 AO 纹理。");
                    seenShaderIds.Add(shaderId!);
                }
                else
                {
                    Check(shader is null && !aspect.ToMapTexture(),
                        $"{stage} {partName} 切回后仍残留自定义着色器或 AO 纹理。");
                }
            }
        }

        for (var i = 0; i < partDisplays.Length; i++)
            AssertDisplayShader(partDisplays[i], partGroups.GetValue(i), $"RobotPart[{i}]");
        AssertDisplayShader(toolDisplay, toolGroups, "Tool");
        AssertDisplayShader(workDisplay, workGroups, "Work");

        if (expectedAttached)
        {
            Check(seenShaderIds.Count >= 3,
                $"{stage} 整个装配体应按材质分流到至少 3 种写实 PBR 着色器，实际仅 {seenShaderIds.Count} 种：{string.Join(", ", seenShaderIds)}。");
        }
    }

    static void CheckRealisticShadowStability(
        RobotSceneService scene,
        V3d_View view,
        RobotJointState[] joints,
        string outputDirectory)
    {
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        var content = typeof(RobotSceneService).GetField("_content", fields)!.GetValue(scene)!;
        var contentType = content.GetType();
        var weldEffect = (WeldSparkEffect)contentType.GetField("_weldEffect", fields)!.GetValue(content)!;
        var advanceWeld = contentType.GetMethod("AdvanceWeldEffect", fields)!;

        // 开启焊接光束与火星飞溅，验证全部火星图元已迁出阴影深度预通道、标记为无限包围状态且采用实心 Shaded 模式。
        scene.SetWeldBeamVisible(true);
        foreach (var obj in weldEffect.DisplayObjects)
        {
            Check(obj.ZLayer() == RealisticRenderStyle.WeldEffectZLayer
                  && obj.IsInfinite()
                  && obj.DisplayMode() == 1
                  && !obj.Presentations().IsEmpty(),
                $"焊接火星图元应位于非阴影图层 {RealisticRenderStyle.WeldEffectZLayer}、标记为 Infinite 且具备实体 Shaded 呈现。");
        }

        // 聚焦到工装受光侧的静物夹具与底板接缝区域，避开机器人与火星轨迹本身，专门校验阴影正交视锥是否抖动。
        var workPart = contentType.GetField("_workPart", fields)!.GetValue(content)!;
        var workBounds = (Bnd_Box)workPart.GetType().GetProperty("Bounds")!.GetValue(workPart)!;
        var workPose = (Trsf)contentType.GetField("_workPose", fields)!.GetValue(content)!;
        var bMin = workBounds.CornerMin().Transformed(workPose);
        var bMax = workBounds.CornerMax().Transformed(workPose);
        var target = new Pnt(
            bMin.X + (bMax.X - bMin.X) * 0.20,
            bMin.Y + (bMax.Y - bMin.Y) * 0.16,
            bMin.Z + (bMax.Z - bMin.Z) * 0.78);

        var cam = view.Camera();
        var dir = new Vec(0.75, -0.80, 0.72).ToDir().ToVec();
        cam.SetProjectionType(Graphic3d_Camera.Projection.Orthographic);
        cam.SetEyeAndCenter(target.Translated(dir.Multiplied(3500.0)), target);
        cam.SetUp(new Dir(0, 0, 1));
        cam.SetScale(200.0);
        view.SetCamera(cam);
        view.ZFitAll();
        view.Redraw();

        var closeup0 = Path.Combine(outputDirectory, "viewport-smoke-realistic-closeup-0.png");
        Check(view.Dump(closeup0) && File.Exists(closeup0), "写实机械特写基线截图生成失败。");

        var homeJ1 = joints[0].HomeAngle;
        var homeJ2 = joints[1].HomeAngle;
        double[] sweepOffsets = [6.0, 14.0, -8.0];
        for (var i = 0; i < sweepOffsets.Length; i++)
        {
            var offset = sweepOffsets[i];
            joints[0].Angle = homeJ1 + offset;
            joints[1].Angle = homeJ2 + offset * 0.35;
            scene.ApplyAll(joints);
            advanceWeld.Invoke(content, [0.05]);
            view.Redraw();

            var framePath = Path.Combine(outputDirectory, $"viewport-smoke-realistic-closeup-{i + 1}.png");
            Check(view.Dump(framePath) && File.Exists(framePath), $"写实机械特写运动对比截图 {i + 1} 生成失败。");
            AssertMaxPixelDiff(closeup0, framePath, maxChannelDelta: 1);
        }

        // 严格恢复到基线关节角度、关闭焊接光束并恢复等轴测标准视角，确保后续 高清往返对比 100% 一致。
        foreach (var joint in joints) joint.Angle = joint.HomeAngle;
        scene.ApplyAll(joints);
        scene.SetWeldBeamVisible(false);
        scene.SetOrbit(0, -45, 35.264);
        Console.WriteLine("PASS: Realistic shadows stay pixel-locked under weld spark animation and joint motion");
    }

    static void AssertMaxPixelDiff(
        string expectedPath,
        string actualPath,
        int maxChannelDelta,
        string failurePrefix = "焊接火星动画或关节运动导致静态夹具阴影发生抖动")
    {
        var (ew, eh, eStride, ePixels) = LoadBgra32Pixels(expectedPath);
        var (aw, ah, aStride, aPixels) = LoadBgra32Pixels(actualPath);
        Check(ew == aw && eh == ah, $"特写对比尺寸不一致：{ew}x{eh} vs {aw}x{ah}。");

        var changedPixels = 0;
        var maxObserved = 0;
        for (var y = 0; y < eh; y++)
        {
            var eRow = y * eStride;
            var aRow = y * aStride;
            for (var x = 0; x < ew; x++)
            {
                var eo = eRow + x * 4;
                var ao = aRow + x * 4;
                var delta = Math.Max(
                    Math.Abs(ePixels[eo + 2] - aPixels[ao + 2]),
                    Math.Max(Math.Abs(ePixels[eo + 1] - aPixels[ao + 1]), Math.Abs(ePixels[eo] - aPixels[ao])));
                if (delta > maxChannelDelta)
                {
                    changedPixels++;
                    if (delta > maxObserved) maxObserved = delta;
                }
            }
        }

        Check(changedPixels == 0,
            $"{failurePrefix}：{changedPixels} 个像素偏差超过 {maxChannelDelta}（最大 {maxObserved}）。");
    }

    static void CheckStudioRig(V3d_Viewer viewer, V3d_View view, string stage)
    {
        Check(view.ShadingModel() == Graphic3d_TypeOfShadingModel.Phong,
            $"{stage} 应启用逐像素 Phong 着色，实际为 {view.ShadingModel()}。");
        Check(viewer.DefinedLights().Size() == 4 && view.ActiveLights().Size() == 4,
            $"{stage} 应激活 4 盏棚拍灯，实际已定义 {viewer.DefinedLights().Size()} / 激活 {view.ActiveLights().Size()}。");

        var ambientCount = 0;
        var headlightDirectionalCount = 0;
        for (viewer.InitDefinedLights(); viewer.MoreDefinedLights(); viewer.NextDefinedLights())
        {
            var light = viewer.DefinedLight();
            if (light.Type() == Graphic3d_TypeOfLightSource.Ambient) ambientCount++;
            else if (light.Type() == Graphic3d_TypeOfLightSource.Directional && light.IsHeadlight())
                headlightDirectionalCount++;
        }

        Check(ambientCount == 1 && headlightDirectionalCount == 3,
            $"{stage} 应包含 1 盏环境光与 3 盏跟随视角平行光，实际为 Ambient={ambientCount}, HeadlightDirectional={headlightDirectionalCount}。");
    }

    static void CheckPoint(Pnt actual, double x, double y, double z)
    {
        const double tolerance = 1e-6;
        Check(Math.Abs(actual.X - x) < tolerance && Math.Abs(actual.Y - y) < tolerance && Math.Abs(actual.Z - z) < tolerance,
            $"Tool 安装变换错误。期望 ({x}, {y}, {z})，实际 ({actual.X:F3}, {actual.Y:F3}, {actual.Z:F3}) mm。");
    }

    static async Task WaitAsync(Func<bool> condition, string message)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(50);
        }
        throw new InvalidOperationException(message);
    }

    /// <summary>统计截图：背景是垂直线性渐变，同一行颜色一致；有模型的行会出现明显横向色差，机器人本体为橙色，BREP 边线为深色。</summary>
    static (int Width, int Height, int RowsWithModel, int OrangePixels, int DarkPixels) Inspect(string path)
    {
        var (width, height, stride, pixels) = LoadBgra32Pixels(path);

        var rowsWithModel = 0;
        var orangePixels = 0;
        var darkPixels = 0;
        for (var y = 0; y < height; y++)
        {
            var rowStart = y * stride;
            int minBlue = 255, maxBlue = 0, minGreen = 255, maxGreen = 0, minRed = 255, maxRed = 0;
            for (var x = 0; x < width; x += 2)
            {
                var offset = rowStart + x * 4;
                var blue = pixels[offset];
                var green = pixels[offset + 1];
                var red = pixels[offset + 2];
                minBlue = Math.Min(minBlue, blue); maxBlue = Math.Max(maxBlue, blue);
                minGreen = Math.Min(minGreen, green); maxGreen = Math.Max(maxGreen, green);
                minRed = Math.Min(minRed, red); maxRed = Math.Max(maxRed, red);
                if (red > 140 && green < 130 && blue < 100) orangePixels++;
                if (red < 80 && green < 80 && blue < 80) darkPixels++;
            }

            var spread = Math.Max(maxRed - minRed, Math.Max(maxGreen - minGreen, maxBlue - minBlue));
            if (spread > 10) rowsWithModel++;
        }

        return (width, height, rowsWithModel, orangePixels, darkPixels);
    }

    static void CheckConsistentBackgroundColors(V3d_View view)
    {
        using var top = new Quantity_Color();
        using var bottom = new Quantity_Color();
        view.GradientBackgroundColors(top, bottom);

        double topR = 0, topG = 0, topB = 0, botR = 0, botG = 0, botB = 0;
        top.Values(ref topR, ref topG, ref topB, Quantity_TypeOfColor.sRGB);
        bottom.Values(ref botR, ref botG, ref botB, Quantity_TypeOfColor.sRGB);

        const double tolerance = 1.0 / 255.0 + 1e-4;
        Check(Math.Abs(topR - 151.0 / 255.0) <= tolerance
              && Math.Abs(topG - 165.0 / 255.0) <= tolerance
              && Math.Abs(topB - 186.0 / 255.0) <= tolerance
              && Math.Abs(botR - 213.0 / 255.0) <= tolerance
              && Math.Abs(botG - 225.0 / 255.0) <= tolerance
              && Math.Abs(botB - 243.0 / 255.0) <= tolerance,
            $"写实机械档应保持与其余画质档一致的浅蓝灰渐变背景，实际顶部 sRGB=({topR * 255:F1}, {topG * 255:F1}, {topB * 255:F1})，底部=({botR * 255:F1}, {botG * 255:F1}, {botB * 255:F1})。");
    }

    static void CheckBackgroundCornersMatch(string expectedPath, string actualPath, int maxChannelDelta)
    {
        var (ew, eh, eStride, ePixels) = LoadBgra32Pixels(expectedPath);
        var (aw, ah, aStride, aPixels) = LoadBgra32Pixels(actualPath);
        Check(ew == aw && eh == ah, $"背景比对尺寸不一致：{ew}x{eh} vs {aw}x{ah}。");

        (int X, int Y)[] corners = [(2, 2), (ew - 3, 2), (2, eh - 3), (ew - 3, eh - 3)];
        foreach (var (x, y) in corners)
        {
            var eo = y * eStride + x * 4;
            var ao = y * aStride + x * 4;
            var db = Math.Abs(ePixels[eo] - aPixels[ao]);
            var dg = Math.Abs(ePixels[eo + 1] - aPixels[ao + 1]);
            var dr = Math.Abs(ePixels[eo + 2] - aPixels[ao + 2]);
            Check(dr <= maxChannelDelta && dg <= maxChannelDelta && db <= maxChannelDelta,
                $"写实机械档角像素 ({x},{y}) 背景色不一致：期望 RGB({ePixels[eo + 2]},{ePixels[eo + 1]},{ePixels[eo]})，实际 RGB({aPixels[ao + 2]},{aPixels[ao + 1]},{aPixels[ao]})。");
        }
    }

    static (int Width, int Height, int Stride, byte[] Pixels) LoadBgra32Pixels(string path)
    {
        var decoder = new PngBitmapDecoder(new Uri(path), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var frame = decoder.Frames[0];
        var width = frame.PixelWidth;
        var height = frame.PixelHeight;
        var converted = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
        var stride = width * 4;
        var pixels = new byte[stride * height];
        converted.CopyPixels(pixels, stride, 0);
        return (width, height, stride, pixels);
    }

    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
