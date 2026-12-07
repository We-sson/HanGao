using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RobotSimulator.Models;
using RobotSimulator.Services;

namespace RobotSimulator.ViewModels;

/// <summary>三维视口坐标显示、渲染画质、相机预设视角与自转控制功能对象。</summary>
public sealed partial class ViewportControlFeature : ObservableObject
{
    /// <summary>相机环绕仰角固定为标准等轴测角度。</summary>
    private const double OrbitElevationDegrees = 35.264;

    private readonly IRobotSceneService _sceneService;
    private readonly Func<bool> _canOperate;
    private readonly Func<bool> _isViewerReady;
    private readonly Func<bool> _isClosing;

    /// <summary>是否显示基坐标箭头。</summary>
    [ObservableProperty]
    private bool _showBaseCoordinates = true;

    /// <summary>是否显示法兰箭头，独立于 TCP。</summary>
    [ObservableProperty]
    private bool _showFlangeCoordinates = true;

    /// <summary>是否显示 TCP 箭头。</summary>
    [ObservableProperty]
    private bool _showTcpCoordinates = true;

    /// <summary>是否显示从 TCP 沿工具 Z 轴射出的焊接光。</summary>
    [ObservableProperty]
    private bool _showWeldBeam = true;

    /// <summary>是否在激光焦点轨迹位置保留 3D 焊接痕迹。</summary>
    [ObservableProperty]
    private bool _showWeldTrail = SimulationDefaults.ShowWeldTrail;

    /// <summary>相机环绕速度，度/秒；0 表示不旋转。</summary>
    [ObservableProperty]
    private double _orbitSpeed = 15;

    /// <summary>相机环绕起始方位角，单位度。</summary>
    [ObservableProperty]
    private double _orbitAngle = -45;

    /// <summary>渲染画质档位；切换只影响抗锯齿、灯光着色、物理材质与超采样，不重载模型。</summary>
    [ObservableProperty]
    private RenderQuality _renderQuality = RenderQuality.High;

    /// <summary>初始化视口控制属性与相机、坐标切换命令。</summary>
    public ViewportControlFeature(
        IRobotSceneService sceneService,
        Func<bool> canOperate,
        Func<bool> isViewerReady,
        Func<bool> isClosing)
    {
        _sceneService = sceneService;
        _canOperate = canOperate;
        _isViewerReady = isViewerReady;
        _isClosing = isClosing;

        IsometricCommand = new RelayCommand(() => SetStandardView(RobotView.Isometric));
        FrontCommand = new RelayCommand(() => SetStandardView(RobotView.Front));
        TopCommand = new RelayCommand(() => SetStandardView(RobotView.Top));
        ZoomAllCommand = new RelayCommand(_sceneService.ZoomAll);
        UpdateCoordinateVisibilityCommand = new RelayCommand(ApplyCoordinateVisibility);
    }

    /// <summary>渲染画质下拉框可选项。</summary>
    public IReadOnlyList<RenderQuality> RenderQualities { get; } = Enum.GetValues<RenderQuality>();

    /// <summary>切换等轴测视角。</summary>
    public IRelayCommand IsometricCommand { get; }

    /// <summary>切换正视角。</summary>
    public IRelayCommand FrontCommand { get; }

    /// <summary>切换俯视角。</summary>
    public IRelayCommand TopCommand { get; }

    /// <summary>让完整模型居中并适配窗口。</summary>
    public IRelayCommand ZoomAllCommand { get; }

    /// <summary>同步三个坐标轴和焊接光可见性开关到三维场景。</summary>
    public IRelayCommand UpdateCoordinateVisibilityCommand { get; }

    partial void OnRenderQualityChanged(RenderQuality value) => ApplyRenderQualityIfReady();

    partial void OnOrbitSpeedChanged(double value) => ApplyOrbit();

    partial void OnOrbitAngleChanged(double value) => ApplyOrbit();

    /// <summary>在场景就绪时将当前画质档位同步到渲染引擎。</summary>
    public void ApplyRenderQualityIfReady()
    {
        if (_isViewerReady())
        {
            _sceneService.SetRenderQuality(RenderQuality);
        }
    }

    /// <summary>将坐标轴及焊接光复选框状态应用到当前三维场景。</summary>
    public void ApplyCoordinateVisibility()
    {
        if (_canOperate())
        {
            _sceneService.SetCoordinateVisibility(ShowBaseCoordinates, ShowFlangeCoordinates, ShowTcpCoordinates);
            _sceneService.SetWeldBeamVisible(ShowWeldBeam);
            _sceneService.SetWeldTrailState(ShowWeldTrail, ShowWeldBeam);
        }
    }

    /// <summary>将当前环绕速度、起始方位角与固定仰角同步到相机控制器。</summary>
    public void ApplyOrbit()
    {
        if (!_isViewerReady() || _isClosing())
        {
            return;
        }

        _sceneService.SetOrbit(OrbitSpeed, OrbitAngle, OrbitElevationDegrees);
    }

    /// <summary>手动切换标准视角时停止自转，并同步更新场景相机。</summary>
    public void SetStandardView(RobotView view)
    {
        OrbitSpeed = 0;
        _sceneService.SetView(view);
    }
}
