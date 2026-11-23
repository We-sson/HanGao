using RobotSimulator.ViewModels;

namespace RobotSimulator.Services;

/// <summary>封装六轴的临界阻尼插值状态（角度与角速度），供三维视口跟踪与示例动画共用。</summary>
internal sealed class JointMotionSmoother(int axisCount = 6)
{
    internal const double MaxFrameDeltaSeconds = 0.05;
    private const double StopSpeedDegreesPerSecond = 0.5;

    private readonly double[] _angles = new double[axisCount];
    private readonly double[] _velocities = new double[axisCount];

    internal double[] Angles => _angles;

    /// <summary>直接贴合目标角度并清零速度，用于初始对齐或关闭平滑时。</summary>
    internal void Snap(ReadOnlySpan<double> angles)
    {
        angles[.._angles.Length].CopyTo(_angles);
        Array.Clear(_velocities, 0, _velocities.Length);
    }

    /// <summary>从当前关节状态初始化平滑起点并清零速度。</summary>
    internal void ResetFromJoints(IReadOnlyList<JointViewModel> joints)
    {
        for (var index = 0; index < _angles.Length; index++)
        {
            _angles[index] = joints[index].Angle;
            _velocities[index] = 0;
        }
    }

    /// <summary>推进一帧临界阻尼插值并按关节行程限幅，返回全部轴是否已稳定到达目标。</summary>
    internal bool Step(
        ReadOnlySpan<double> targets,
        IReadOnlyList<JointViewModel> joints,
        double deltaSeconds,
        double frequencyHz = JointMotion.DefaultResponseFrequencyHz,
        double maxSpeed = JointMotion.DefaultMaxSpeedDegreesPerSecond,
        double maxAcceleration = JointMotion.DefaultMaxAccelerationDegreesPerSecondSquared,
        double tolerance = JointMotion.DefaultToleranceDegrees)
    {
        var clampedMaxSpeed = Math.Max(maxSpeed, 0);
        var clampedMaxAcceleration = Math.Max(maxAcceleration, 1e-3);
        var clampedTolerance = Math.Max(tolerance, 0);

        var settled = true;
        for (var index = 0; index < _angles.Length; index++)
        {
            JointMotion.Step(
                ref _angles[index],
                ref _velocities[index],
                targets[index],
                deltaSeconds,
                frequencyHz,
                clampedMaxSpeed,
                clampedMaxAcceleration,
                clampedTolerance);

            var joint = joints[index];
            var clampedAngle = Math.Clamp(_angles[index], joint.Minimum, joint.Maximum);
            if (clampedAngle != _angles[index])
            {
                _velocities[index] = 0;
            }

            _angles[index] = clampedAngle;
            if (Math.Abs(targets[index] - _angles[index]) > clampedTolerance
                || Math.Abs(_velocities[index]) > StopSpeedDegreesPerSecond)
            {
                settled = false;
            }
        }

        return settled;
    }

    /// <summary>将平滑后的角度写回关节状态模型。</summary>
    internal void CopyToJoints(IReadOnlyList<JointViewModel> joints)
    {
        for (var index = 0; index < _angles.Length; index++)
        {
            joints[index].Angle = _angles[index];
        }
    }
}
