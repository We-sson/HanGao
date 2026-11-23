using System.Diagnostics;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RobotSimulator.Models;
using RobotSimulator.Services;

namespace RobotSimulator.ViewModels;

/// <summary>多点示例运动播放、平滑控制参数与 WPF 渲染帧驱动功能对象。</summary>
public sealed class ExampleMotionFeature : ObservableObject
{
    /// <summary>示例动作默认的模拟通信帧间隔，单位毫秒。</summary>
    private const double DefaultExampleFrameIntervalMilliseconds = 200;

    private readonly IRobotSceneService _sceneService;
    private readonly Func<bool> _canOperate;
    private readonly Func<IReadOnlyList<JointViewModel>> _getJoints;
    private readonly Action<bool> _setSuppressJointUpdates;
    private readonly Action<string> _setStatusMessage;
    private readonly Stopwatch _animationClock = new();
    private readonly JointMotionSmoother _exampleSmoother = new();

    private double[][] _examplePoints = [];
    private double[] _exampleTarget = new double[6];
    private int _examplePointIndex;
    private double _nextExampleFrameSeconds;
    private TimeSpan? _lastAnimationRenderTime;
    private bool _isPlaying;

    private double _responseFrequencyHz = JointMotion.DefaultResponseFrequencyHz;
    private double _maxSpeedDegreesPerSecond = JointMotion.DefaultMaxSpeedDegreesPerSecond;
    private double _maxAccelerationDegreesPerSecondSquared = JointMotion.DefaultMaxAccelerationDegreesPerSecondSquared;
    private double _frameIntervalMilliseconds = DefaultExampleFrameIntervalMilliseconds;

    /// <summary>初始化示例动作功能对象及播放/参数重置命令。</summary>
    public ExampleMotionFeature(
        IRobotSceneService sceneService,
        Func<bool> canOperate,
        Func<IReadOnlyList<JointViewModel>> getJoints,
        Action<bool> setSuppressJointUpdates,
        Action<string> setStatusMessage)
    {
        _sceneService = sceneService;
        _canOperate = canOperate;
        _getJoints = getJoints;
        _setSuppressJointUpdates = setSuppressJointUpdates;
        _setStatusMessage = setStatusMessage;

        PlayCommand = new RelayCommand(TogglePlay);
        ResetParametersCommand = new RelayCommand(ResetParameters);
    }

    /// <summary>示例动作是否播放中；变化时同步更新按钮文本。</summary>
    public bool IsPlaying
    {
        get => _isPlaying;
        private set
        {
            if (SetProperty(ref _isPlaying, value))
            {
                OnPropertyChanged(nameof(PlayButtonText));
            }
        }
    }

    /// <summary>根据播放状态显示动作按钮文案。</summary>
    public string PlayButtonText => IsPlaying ? "停止动作" : "示例动作";

    /// <summary>示例动作响应频率，单位 Hz；越低越柔和。</summary>
    public double ResponseFrequencyHz
    {
        get => _responseFrequencyHz;
        set => SetProperty(ref _responseFrequencyHz, Math.Clamp(value, 0.5, 5.0));
    }

    /// <summary>示例动作最大显示速度，单位度/秒。</summary>
    public double MaxSpeedDegreesPerSecond
    {
        get => _maxSpeedDegreesPerSecond;
        set => SetProperty(ref _maxSpeedDegreesPerSecond, Math.Clamp(value, 30, 720));
    }

    /// <summary>示例动作最大显示加速度，单位度/秒²。</summary>
    public double MaxAccelerationDegreesPerSecondSquared
    {
        get => _maxAccelerationDegreesPerSecondSquared;
        set => SetProperty(ref _maxAccelerationDegreesPerSecondSquared, Math.Clamp(value, 100, 5000));
    }

    /// <summary>示例动作模拟的通信帧间隔，单位毫秒。</summary>
    public double FrameIntervalMilliseconds
    {
        get => _frameIntervalMilliseconds;
        set => SetProperty(ref _frameIntervalMilliseconds, Math.Clamp(value, 50, 500));
    }

    /// <summary>开始或暂停多点示例动作。</summary>
    public IRelayCommand PlayCommand { get; }

    /// <summary>将平滑频率、速度、加速度和模拟帧间隔恢复为默认值。</summary>
    public IRelayCommand ResetParametersCommand { get; }

    /// <summary>取消渲染帧订阅并停止动画计时器。</summary>
    public void Stop()
    {
        CompositionTarget.Rendering -= OnAnimationFrame;
        _animationClock.Stop();
        _lastAnimationRenderTime = null;
        IsPlaying = false;
    }

    /// <summary>切换示例动作播放/暂停；使用 WPF 渲染事件驱动。</summary>
    private void TogglePlay()
    {
        if (!_canOperate())
        {
            return;
        }

        if (IsPlaying)
        {
            Stop();
            _setStatusMessage("示例动作已暂停。");
            return;
        }

        var joints = _getJoints();
        IsPlaying = true;
        _animationClock.Restart();
        _examplePoints = CreateExamplePoints(joints);
        _examplePointIndex = 0;
        _nextExampleFrameSeconds = FrameIntervalMilliseconds / 1000.0;
        _lastAnimationRenderTime = null;
        _exampleSmoother.ResetFromJoints(joints);
        for (var index = 0; index < joints.Count; index++)
        {
            _exampleTarget[index] = joints[index].Angle;
        }
        CompositionTarget.Rendering += OnAnimationFrame;
        _setStatusMessage($"正在播放多点通信示例（{FrameIntervalMilliseconds:F0}ms 一帧）…");
    }

    /// <summary>恢复示例动作的默认速度平滑参数。</summary>
    private void ResetParameters()
    {
        ResponseFrequencyHz = JointMotion.DefaultResponseFrequencyHz;
        MaxSpeedDegreesPerSecond = JointMotion.DefaultMaxSpeedDegreesPerSecond;
        MaxAccelerationDegreesPerSecondSquared = JointMotion.DefaultMaxAccelerationDegreesPerSecondSquared;
        FrameIntervalMilliseconds = DefaultExampleFrameIntervalMilliseconds;
    }

    /// <summary>每个 WPF 渲染帧推进一次平滑关节插值。</summary>
    private void OnAnimationFrame(object? sender, EventArgs e) => UpdateAnimation(e);

    /// <summary>按模拟通信帧更新目标，并使用与正式通信一致的速度/加速度限制逼近目标。</summary>
    private void UpdateAnimation(EventArgs e)
    {
        if (!IsPlaying || _examplePoints.Length == 0 || e is not RenderingEventArgs renderArgs)
        {
            return;
        }

        // 不论是否暂停都推进渲染时间，恢复时只按最后一帧步进，避免累计时间造成跳跃。
        var renderTime = renderArgs.RenderingTime;
        var deltaSeconds = _lastAnimationRenderTime is null
            ? 0
            : (renderTime - _lastAnimationRenderTime.Value).TotalSeconds;
        _lastAnimationRenderTime = renderTime;
        if (deltaSeconds <= 0)
        {
            return;
        }
        deltaSeconds = Math.Min(deltaSeconds, JointMotionSmoother.MaxFrameDeltaSeconds);

        // 用户拖动视角时让路：暂停计时器，松开后从暂停处继续，不跳姿态。
        if (_sceneService.IsUserAdjustingView)
        {
            _animationClock.Stop();
            return;
        }
        if (!_animationClock.IsRunning)
        {
            _animationClock.Start();
        }

        // 模拟正式通信：目标只在帧到达时更新，帧间隔由页面参数控制。
        var seconds = _animationClock.Elapsed.TotalSeconds;
        while (seconds >= _nextExampleFrameSeconds)
        {
            _exampleTarget = _examplePoints[_examplePointIndex];
            _examplePointIndex = (_examplePointIndex + 1) % _examplePoints.Length;
            _nextExampleFrameSeconds += FrameIntervalMilliseconds / 1000.0;
        }

        var joints = _getJoints();
        _setSuppressJointUpdates(true);
        _exampleSmoother.Step(
            _exampleTarget,
            joints,
            deltaSeconds,
            ResponseFrequencyHz,
            MaxSpeedDegreesPerSecond,
            MaxAccelerationDegreesPerSecondSquared);
        _exampleSmoother.CopyToJoints(joints);
        _setSuppressJointUpdates(false);
        _sceneService.ApplyAll(joints);
    }

    /// <summary>按当前机器人的初始位和行程生成一组多点示例目标。</summary>
    private static double[][] CreateExamplePoints(IReadOnlyList<JointViewModel> joints)
    {
        double[] Point(params double[] offsets) => joints
            .Select((joint, index) => Math.Clamp(joint.HomeAngle + offsets[index], joint.Minimum, joint.Maximum))
            .ToArray();

        return
        [
            Point(0, 0, 0, 0, 0, 0),
            Point(35, -10, 10, 0, 20, 0),
            Point(35, 15, 20, 45, 30, 60),
            Point(0, 25, 30, 90, 40, 120),
            Point(-35, 15, 20, 45, 30, 60),
            Point(-35, -10, 10, 0, 20, 0),
            Point(0, 0, 0, 0, 0, 0),
        ];
    }
}
