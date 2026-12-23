namespace RobotSimulator.Services;

/// <summary>六轴显示的临界阻尼速度控制；通信跟随和示例动作共用同一套速度、加速度限制，帧推进由 WPF 渲染事件驱动。</summary>
public static class JointMotion
{
    /// <summary>默认响应频率，单位 Hz。</summary>
    public const double DefaultResponseFrequencyHz = 2.0;
    /// <summary>默认最大显示速度，单位度/秒。</summary>
    public const double DefaultMaxSpeedDegreesPerSecond = 360;
    /// <summary>默认最大显示加速度，单位度/秒²。</summary>
    public const double DefaultMaxAccelerationDegreesPerSecondSquared = 1440;
    /// <summary>默认到达容差，单位度。</summary>
    public const double DefaultToleranceDegrees = 0.02;
    /// <summary>默认三维位置刷新频率，单位 Hz；渲染仍按界面帧率进行。</summary>
    public const double DefaultApplyRateHz = 20;
    /// <summary>到达目标时的速度判定，单位度/秒。</summary>
    internal const double StopSpeedDegreesPerSecond = 0.5;

    /// <summary>按一帧时间推进角度和速度；目标始终从当前位置连续逼近，不瞬移。</summary>
    public static void Step(ref double angle, ref double velocity, double target, double deltaSeconds, double frequencyHz = DefaultResponseFrequencyHz, double maxSpeed = DefaultMaxSpeedDegreesPerSecond, double maxAcceleration = DefaultMaxAccelerationDegreesPerSecondSquared, double tolerance = DefaultToleranceDegrees)
    {
        if (!double.IsFinite(target) || !double.IsFinite(deltaSeconds) || !double.IsFinite(frequencyHz) || !double.IsFinite(maxSpeed) || !double.IsFinite(maxAcceleration) || !double.IsFinite(tolerance) || deltaSeconds <= 0 || maxSpeed <= 0 || maxAcceleration <= 0)
            return;
        // 有效帧到达后也能恢复旧版本留下的非有限插值状态。
        if (!double.IsFinite(angle)) angle = target;
        if (!double.IsFinite(velocity)) velocity = 0;

        var difference = target - angle;
        if (Math.Abs(difference) <= tolerance && Math.Abs(velocity) <= StopSpeedDegreesPerSecond)
        {
            angle = target;
            velocity = 0;
            return;
        }

        var omega = 2 * Math.PI * Math.Max(frequencyHz, 0.1);
        var acceleration = Math.Clamp(omega * omega * difference - 2 * omega * velocity, -maxAcceleration, maxAcceleration);
        velocity = Math.Clamp(velocity + acceleration * deltaSeconds, -maxSpeed, maxSpeed);
        angle += velocity * deltaSeconds;

        if (Math.Abs(target - angle) <= tolerance && Math.Abs(velocity) <= StopSpeedDegreesPerSecond)
        {
            angle = target;
            velocity = 0;
        }
    }
}

/// <summary>封装六轴的临界阻尼插值状态（角度与角速度），供三维视口跟踪与示例动画共用。</summary>
internal sealed class JointMotionSmoother(int axisCount = 6)
{
    /// <summary>单帧允许的最大时间步长（秒），避免窗口卡顿造成大幅跳变。</summary>
    internal const double MaxFrameDeltaSeconds = 0.05;
    private readonly double[] _angles = new double[axisCount];
    private readonly double[] _velocities = new double[axisCount];

    /// <summary>当前插值角度缓冲区。</summary>
    internal double[] Angles => _angles;

    /// <summary>直接贴合目标角度并清零速度，用于初始对齐或关闭平滑时。</summary>
    internal void Snap(ReadOnlySpan<double> angles)
    {
        angles[.._angles.Length].CopyTo(_angles);
        Array.Clear(_velocities, 0, _velocities.Length);
    }

    /// <summary>从当前关节状态初始化平滑起点并清零速度。</summary>
    internal void ResetFromJoints(IReadOnlyList<RobotJointState> joints)
    {
        for (var i = 0; i < _angles.Length; i++)
        {
            _angles[i] = joints[i].Angle;
            _velocities[i] = 0;
        }
    }

    /// <summary>推进一帧临界阻尼插值并按关节行程限幅，返回全部轴是否已稳定到达目标。</summary>
    internal bool Step(ReadOnlySpan<double> targets, IReadOnlyList<RobotJointState> joints, double deltaSeconds, double frequencyHz = JointMotion.DefaultResponseFrequencyHz, double maxSpeed = JointMotion.DefaultMaxSpeedDegreesPerSecond, double maxAcceleration = JointMotion.DefaultMaxAccelerationDegreesPerSecondSquared, double tolerance = JointMotion.DefaultToleranceDegrees)
    {
        double clampedMaxSpeed = Math.Max(maxSpeed, 0), clampedMaxAccel = Math.Max(maxAcceleration, 1e-3), clampedTol = Math.Max(tolerance, 0);
        var settled = true;
        for (var i = 0; i < _angles.Length; i++)
        {
            JointMotion.Step(ref _angles[i], ref _velocities[i], targets[i], deltaSeconds, frequencyHz, clampedMaxSpeed, clampedMaxAccel, clampedTol);
            var clampedAngle = Math.Clamp(_angles[i], joints[i].Minimum, joints[i].Maximum);
            if (clampedAngle != _angles[i]) _velocities[i] = 0;
            _angles[i] = clampedAngle;
            if (Math.Abs(targets[i] - _angles[i]) > clampedTol || Math.Abs(_velocities[i]) > JointMotion.StopSpeedDegreesPerSecond) settled = false;
        }
        return settled;
    }

    /// <summary>将平滑后的角度写回关节状态模型。</summary>
    internal void CopyToJoints(IReadOnlyList<RobotJointState> joints)
    {
        for (var i = 0; i < _angles.Length; i++) joints[i].Angle = _angles[i];
    }
}
