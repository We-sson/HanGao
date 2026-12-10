using System.Windows;
using System.Windows.Input;
using Macad.Occt;
using RobotSimulator.Services;
using RobotSimulator.ViewModels;

/// <summary>检查切换标准视角与鼠标 Z-up 绕模型中心转盘旋转约束。</summary>
internal static class CameraViewChecks
{
    public static void Run(MainViewModel viewModel)
    {
        var originalSpeed = viewModel.Viewport.OrbitSpeed;
        try
        {
            foreach (var command in new[] { viewModel.Viewport.FrontCommand, viewModel.Viewport.TopCommand, viewModel.Viewport.IsometricCommand })
            {
                viewModel.Viewport.OrbitSpeed = 15;
                command.Execute(null);
                Check(viewModel.Viewport.OrbitSpeed == 0, "切换标准视角后，页面环绕速度仍不为 0。");
            }
        }
        finally { viewModel.Viewport.OrbitSpeed = originalSpeed; }
    }

    public static void RunOrbitChecks()
    {
        var pivot = new Pnt(150, -80, 420);
        // 包含平移偏移（center != pivot），验证绕模型包围盒中心旋转时半径与相对位置均保持不变。
        var startEye = new Pnt(1650, -1080, 1420);
        var startCenter = new Pnt(250, -30, 500);
        var startUp = new Dir(0, 0, 1);

        double expectedEyeDist = Distance(startEye, pivot);
        double expectedCenterDist = Distance(startCenter, pivot);

        // 1. 纯水平偏航应严格绕 pivot 的 Z 轴旋转且保持 Z 不变。
        var (yawEye, yawCenter, yawUp) = RobotSceneService.OrbitCameraAroundPivot(
            startEye, startCenter, startUp, pivot, yawDegrees: 33.5, pitchDegrees: 0);
        double rad = 33.5 * Math.PI / 180.0;
        double cos = Math.Cos(rad);
        double sin = Math.Sin(rad);
        var refEye = new Pnt(
            pivot.X + (startEye.X - pivot.X) * cos - (startEye.Y - pivot.Y) * sin,
            pivot.Y + (startEye.X - pivot.X) * sin + (startEye.Y - pivot.Y) * cos,
            startEye.Z);
        var refCenter = new Pnt(
            pivot.X + (startCenter.X - pivot.X) * cos - (startCenter.Y - pivot.Y) * sin,
            pivot.Y + (startCenter.X - pivot.X) * sin + (startCenter.Y - pivot.Y) * cos,
            startCenter.Z);
        Check(NearPoint(yawEye, refEye, 1e-6) && NearPoint(yawCenter, refCenter, 1e-6),
            "纯水平偏航应与绕 Z 轴精确旋转结果完全一致。");
        Check(yawUp.Z > 0, "水平旋转后相机 Up.Z 必须保持向上。");

        // 2. 连续 40 步斜向拖拽：锁定支点距离、零滚转与 Z-up 约束。
        var eye = startEye;
        var center = startCenter;
        var up = startUp;
        for (int i = 0; i < 40; i++)
        {
            double yaw = (i % 2 == 0 ? 11.3 : -7.9);
            double pitch = (i < 20 ? -2.2 : 1.7);
            (eye, center, up) = RobotSceneService.OrbitCameraAroundPivot(eye, center, up, pivot, yaw, pitch);
            Check(Math.Abs(Distance(eye, pivot) - expectedEyeDist) < 1e-6, "旋转后 Eye 到旋转中心的半径发生漂移。");
            Check(Math.Abs(Distance(center, pivot) - expectedCenterDist) < 1e-6, "旋转后 Center 到旋转中心的半径发生漂移。");

            var viewDir = new Vec(eye, center).ToDir().ToVec();
            var upVec = up.ToVec();
            var right = viewDir.Crossed(upVec);
            Check(up.Z > 0, $"第 {i} 步旋转后出现相机倒置：Up.Z={up.Z}。");
            Check(Math.Abs(viewDir.Dot(upVec)) < 1e-9, "旋转后相机 Up 与视线不再正交。");
            Check(Math.Abs(right.Z) < 1e-9, $"旋转后出现非零相机滚转：right.Z={right.Z}。");
        }

        // 3. ±89° 极点限位，不翻转也不发散。
        var (topClampedEye, _, topClampedUp) = RobotSceneService.OrbitCameraAroundPivot(
            startEye, pivot, startUp, pivot, yawDegrees: 0, pitchDegrees: -500);
        var topBack = new Vec(pivot, topClampedEye).ToDir();
        double topElev = Math.Atan2(topBack.Z, Math.Sqrt(topBack.X * topBack.X + topBack.Y * topBack.Y)) * 180.0 / Math.PI;
        Check(topElev <= 89.0001 && topElev > 88.5 && topClampedUp.Z > 0, $"上极点仰角限位异常：{topElev}°。");

        var (botClampedEye, _, botClampedUp) = RobotSceneService.OrbitCameraAroundPivot(
            startEye, pivot, startUp, pivot, yawDegrees: 0, pitchDegrees: 500);
        var botBack = new Vec(pivot, botClampedEye).ToDir();
        double botElev = Math.Atan2(botBack.Z, Math.Sqrt(botBack.X * botBack.X + botBack.Y * botBack.Y)) * 180.0 / Math.PI;
        Check(botElev >= -89.0001 && botElev < -88.5 && botClampedUp.Z > 0, $"下极点仰角限位异常：{botElev}°。");

        // 4. 从正顶视图交互（Up=(0,1,0)）退出不万向节死锁、不翻转。
        var topEye = new Pnt(100, 200, 2200);
        var topCenter = new Pnt(100, 200, 200);
        var topUp = new Dir(0, 1, 0);
        var (downDragEye, _, downDragUp) = RobotSceneService.OrbitCameraAroundPivot(topEye, topCenter, topUp, topCenter, 0, -10);
        Check(double.IsFinite(downDragEye.X) && Math.Abs(Distance(downDragEye, topCenter) - 2000.0) < 1e-6 && double.IsFinite(downDragUp.Z),
            "正顶视图继续俯仰应安全保持稳定。");

        var (exitEye, _, exitUp) = RobotSceneService.OrbitCameraAroundPivot(topEye, topCenter, topUp, topCenter, 0, 10);
        var exitBack = new Vec(topCenter, exitEye).ToDir();
        double exitElev = Math.Atan2(exitBack.Z, Math.Sqrt(exitBack.X * exitBack.X + exitBack.Y * exitBack.Y)) * 180.0 / Math.PI;
        Check(Math.Abs(exitElev - 80.0) < 0.5 && exitUp.Z > 0, $"从正顶视图向外拖出角度异常：{exitElev}°。");

        var (spinEye, _, spinUp) = RobotSceneService.OrbitCameraAroundPivot(topEye, topCenter, topUp, topCenter, 30, 0);
        Check(Math.Abs(spinUp.Z) < 1e-6 && Math.Abs(new Vec(topCenter, spinEye).Magnitude() - 2000.0) < 1e-6,
            "正顶视图纯偏航旋转异常。");

        Console.WriteLine("PASS: Z-up turntable orbit around pivot (radius lock, zero roll, +/-89° clamp, top-view stability)");
        RunFramingChecks();
    }

    public static void RunFramingChecks()
    {
        var corners = new List<Pnt>();
        AddBoxCorners(corners, -660, 1390, -1295, 770, -450, 518);
        AddBoxCorners(corners, -200, 1150, -220, 220, 0, 1600);

        var az = -45.0 * Math.PI / 180.0;
        var el = 16.8 * Math.PI / 180.0;
        var dir = new Vec(Math.Cos(el) * Math.Cos(az), Math.Cos(el) * Math.Sin(az), Math.Sin(el));
        var desiredUp = new Dir(0, 0, 1);

        // 1. 横屏宽视口（模拟 MES 下半区）：高度受限时底边精确落在 BottomFitMargin，顶边落在 1 - TopFitMargin。
        const double wideAspect = 2.4;
        var (wideEye, wideCenter, wideUp, wideScale, _) = RobotSceneService.ComputeOrthographicFraming(
            corners, dir, desiredUp, wideAspect);
        var (wideMinX, wideMaxX, wideMinY, wideMaxY) = ProjectNormalizedBounds(
            corners, wideEye, wideCenter, wideUp, wideAspect, wideScale);
        Check(wideMinY >= RobotSceneService.BottomFitMargin - 1e-4 && wideMaxY <= 1.0 - RobotSceneService.TopFitMargin + 1e-4,
            $"低仰角横屏构图超出垂直安全留白：Y=[{wideMinY:F4}, {wideMaxY:F4}]。");
        Check(Math.Abs(wideMinY - RobotSceneService.BottomFitMargin) < 1e-4
            && Math.Abs(wideMaxY - (1.0 - RobotSceneService.TopFitMargin)) < 1e-4,
            $"横屏高度受限时应紧贴上下留白边界：Y=[{wideMinY:F4}, {wideMaxY:F4}]。");
        Check(wideMinX >= RobotSceneService.SideFitMargin - 1e-4 && wideMaxX <= 1.0 - RobotSceneService.SideFitMargin + 1e-4,
            $"横屏水平构图越界：X=[{wideMinX:F4}, {wideMaxX:F4}]。");

        // 2. 竖屏窄视口（aspect < 1）：验证 OCCT Scale 换算后左右仍留边且不撞底部浮层。
        const double tallAspect = 0.75;
        var (tallEye, tallCenter, tallUp, tallScale, _) = RobotSceneService.ComputeOrthographicFraming(
            corners, dir, desiredUp, tallAspect);
        var (tallMinX, tallMaxX, tallMinY, tallMaxY) = ProjectNormalizedBounds(
            corners, tallEye, tallCenter, tallUp, tallAspect, tallScale);
        Check(tallMinX >= RobotSceneService.SideFitMargin - 1e-4 && tallMaxX <= 1.0 - RobotSceneService.SideFitMargin + 1e-4,
            $"竖屏水平构图越界：X=[{tallMinX:F4}, {tallMaxX:F4}]。");
        Check(tallMinY >= RobotSceneService.BottomFitMargin - 1e-4 && tallMaxY <= 1.0 - RobotSceneService.TopFitMargin + 1e-4,
            $"竖屏垂直构图超出安全留白：Y=[{tallMinY:F4}, {tallMaxY:F4}]。");

        // 3. 正交尺度 <-> 26° 长焦透视视距无损往返换算（横屏与竖屏宽高比均成立）。
        foreach (var testAspect in new[] { 2.4, 1.3333, 1.0, 0.75 })
        {
            const double sampleScale = 1850.0;
            var dist = RobotSceneService.ComputePerspectiveDistance(sampleScale, testAspect);
            var roundtrip = RobotSceneService.ComputeEquivalentOrthoScale(dist, testAspect);
            Check(dist > sampleScale && Math.Abs(roundtrip - sampleScale) < 1e-9,
                $"长焦透视与正交尺度往返换算失败：aspect={testAspect}, dist={dist:F3}, roundtrip={roundtrip:F6}。");
        }

        // 4. 动态占空比帧间隔换算：低耗时维持 20 FPS，核显较慢帧按 2.4× 自动拉宽防 GPU 顶满 100%，极端慢帧钳位 8 FPS。
        Check(Math.Abs(RobotSceneService.ComputeAdaptiveFrameInterval(0.0) - RobotSceneService.BaseAnimationIntervalSeconds) < 1e-9
              && Math.Abs(RobotSceneService.ComputeAdaptiveFrameInterval(double.NaN) - RobotSceneService.BaseAnimationIntervalSeconds) < 1e-9
              && Math.Abs(RobotSceneService.ComputeAdaptiveFrameInterval(0.010) - RobotSceneService.BaseAnimationIntervalSeconds) < 1e-9
              && Math.Abs(RobotSceneService.ComputeAdaptiveFrameInterval(0.030) - 0.030 * RobotSceneService.TargetDutyCycleMultiplier) < 1e-9
              && Math.Abs(RobotSceneService.ComputeAdaptiveFrameInterval(0.100) - RobotSceneService.MaxAdaptiveIntervalSeconds) < 1e-9,
            "自适应 GPU 占空比帧间隔计算不符合预期。");

        Console.WriteLine("PASS: per-part orthographic framing, lossless 26° perspective conversion and adaptive GPU duty-cycle pacing");
    }

    static void AddBoxCorners(List<Pnt> target, double minX, double maxX, double minY, double maxY, double minZ, double maxZ)
    {
        for (var ix = 0; ix < 2; ix++)
        for (var iy = 0; iy < 2; iy++)
        for (var iz = 0; iz < 2; iz++)
        {
            target.Add(new Pnt(ix == 0 ? minX : maxX, iy == 0 ? minY : maxY, iz == 0 ? minZ : maxZ));
        }
    }

    static (double MinX, double MaxX, double MinY, double MaxY) ProjectNormalizedBounds(
        IReadOnlyList<Pnt> corners,
        Pnt eye,
        Pnt center,
        Dir up,
        double aspect,
        double scale)
    {
        var viewDir = new Vec(eye, center).ToDir().ToVec();
        var right = viewDir.Crossed(up.ToVec()).ToDir().ToVec();
        var viewHeight = aspect >= 1.0 ? scale : scale / aspect;
        var viewWidth = viewHeight * aspect;

        var minX = double.PositiveInfinity;
        var maxX = double.NegativeInfinity;
        var minY = double.PositiveInfinity;
        var maxY = double.NegativeInfinity;
        foreach (var corner in corners)
        {
            var rel = new Vec(center, corner);
            var xNorm = 0.5 + rel.Dot(right) / viewWidth;
            var yNorm = 0.5 + rel.Dot(up.ToVec()) / viewHeight;
            if (xNorm < minX) minX = xNorm;
            if (xNorm > maxX) maxX = xNorm;
            if (yNorm < minY) minY = yNorm;
            if (yNorm > maxY) maxY = yNorm;
        }
        return (minX, maxX, minY, maxY);
    }

    public static void RunMouseControlChecks()
    {
        var events = new List<bool>();
        var control = new RobotViewportMouseControl(held => events.Add(held));

        // 1. 未按任何视口操作键时移动、移出(Cancel)、松键或按非操作扩展键，均不应误触发交互状态。
        control.MouseMove(new Point(10, 10), null!, ModifierKeys.None);
        control.Cancel();
        control.MouseUp(new Point(10, 10), MouseButton.Left, null!, ModifierKeys.None);
        control.MouseDown(new Point(10, 10), MouseButton.XButton1, 1, null!, ModifierKeys.None);
        Check(events.Count == 0, $"空闲鼠标移动或移出视口误触发了交互通知：{string.Join(",", events)}。");

        // 2. 在视口内按下左键后移出视口(Cancel)应只通知一次结束，重复 Cancel 不得再次触发。
        control.MouseDown(new Point(20, 20), MouseButton.Left, 1, null!, ModifierKeys.None);
        control.Cancel();
        control.Cancel();
        Check(events.SequenceEqual(new[] { true, false }), $"左键按下后 Cancel 通知序列异常：{string.Join(",", events)}。");

        // 3. 右键正常按下并松开后，再移出视口(Cancel)不应额外触发通知。
        events.Clear();
        control.MouseDown(new Point(30, 30), MouseButton.Right, 1, null!, ModifierKeys.None);
        control.MouseUp(new Point(40, 40), MouseButton.Right, null!, ModifierKeys.None);
        control.Cancel();
        Check(events.SequenceEqual(new[] { true, false }), $"右键松开后 Cancel 通知序列异常：{string.Join(",", events)}。");

        Console.WriteLine("PASS: idle mouse leave/cancel does not trigger false pointer interaction");
    }

    static double Distance(Pnt a, Pnt b) => new Vec(a, b).Magnitude();

    static bool NearPoint(Pnt a, Pnt b, double tol)
        => Math.Abs(a.X - b.X) <= tol && Math.Abs(a.Y - b.Y) <= tol && Math.Abs(a.Z - b.Z) <= tol;

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
