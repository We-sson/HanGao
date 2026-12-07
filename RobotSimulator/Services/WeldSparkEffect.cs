using System;
using System.Collections.Generic;
using Macad.Occt;

namespace RobotSimulator.Services;

/// <summary>
/// 分层自发光焊接电弧与世界空间抛物线飞溅火星效果。
/// 启动时预建并共享轻量化锥/球网格，运行时每帧仅更新矩阵，不重建 BREP 几何。
/// </summary>
internal sealed class WeldSparkEffect : IDisposable
{
    internal const double WeldFocusZ = 50.0;
    internal const double GravityZ = -2400.0;
    internal const double TeleportThresholdMm = 400.0;

    const int Tier0Count = 10;
    const int Tier1Count = 12;
    const int Tier2Count = 10;
    const int TotalSparkCount = Tier0Count + Tier1Count + Tier2Count;

    static readonly Trsf FocusLocalOffset = CreateTranslation(0, 0, WeldFocusZ);

    readonly AIS_InteractiveContext _context;
    readonly int _effectZLayer;
    readonly Random _random = new(20261202);
    readonly AIS_Shape _beamCore;
    readonly AIS_Shape _beamSheath;
    readonly AIS_Shape _arcCore;
    readonly AIS_Shape _arcInnerHalo;
    readonly AIS_Shape _arcOuterHalo;
    readonly AIS_Shape[] _sparkDisplays = new AIS_Shape[TotalSparkCount];
    readonly SparkParticle[] _sparks = new SparkParticle[TotalSparkCount];
    readonly List<AIS_InteractiveObject> _allObjects = [];

    Trsf _tcpWorld = Trsf.Identity;
    Pnt _focusPoint = new(0, 0, WeldFocusZ);
    Dir _sprayAxis = new(0, 0, -1);
    Pnt _lastFocusPoint = new(0, 0, WeldFocusZ);
    bool _hasLastFocus;
    bool _visible;
    bool _disposed;
    double _elapsedTime;

    /// <summary>单个飞溅火星的世界空间运动学状态。</summary>
    internal struct SparkParticle
    {
        public Pnt Origin;
        public Vec Velocity;
        public double Age;
        public double Lifetime;
        public double SizeScale;
        public int Tier;
    }

    /// <summary>初始化分层电弧与 32 枚飞溅火星图元，并以隐藏状态预注册到上下文。</summary>
    public WeldSparkEffect(AIS_InteractiveContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _effectZLayer = RealisticRenderStyle.EnsureWeldEffectZLayer(_context.CurrentViewer());

        _beamCore = CreateGlowingShape(
            new BRepPrimAPI_MakeCone(1.1, 0.5, WeldFocusZ).Shape(),
            CadColors.Srgb(255, 252, 232),
            0.06);
        _beamSheath = CreateGlowingShape(
            new BRepPrimAPI_MakeCone(2.6, 1.4, WeldFocusZ).Shape(),
            CadColors.Srgb(255, 118, 24),
            0.58);
        _arcCore = CreateGlowingShape(
            new BRepPrimAPI_MakeSphere(Pnt.Origin, 4.6).Shape(),
            CadColors.Srgb(255, 253, 242),
            0.0);
        _arcInnerHalo = CreateGlowingShape(
            new BRepPrimAPI_MakeSphere(Pnt.Origin, 10.5).Shape(),
            CadColors.Srgb(255, 200, 55),
            0.52);
        _arcOuterHalo = CreateGlowingShape(
            new BRepPrimAPI_MakeSphere(Pnt.Origin, 19.5).Shape(),
            CadColors.Srgb(255, 102, 18),
            0.82);

        _allObjects.Add(_beamCore);
        _allObjects.Add(_beamSheath);
        _allObjects.Add(_arcCore);
        _allObjects.Add(_arcInnerHalo);
        _allObjects.Add(_arcOuterHalo);

        // 三档火星共享各自锥体网格；锥尖朝局部 -Z，这样对齐飞行方向后粗头在前、细尾拖在后。
        var coneAxis = new Ax2(Pnt.Origin, new Dir(0, 0, -1));
        var tier0Shape = new BRepPrimAPI_MakeCone(coneAxis, 2.0, 0.0, 38.0).Shape();
        var tier1Shape = new BRepPrimAPI_MakeCone(coneAxis, 2.3, 0.0, 52.0).Shape();
        var tier2Shape = new BRepPrimAPI_MakeCone(coneAxis, 2.5, 0.0, 28.0).Shape();

        var tier0Color = CadColors.Srgb(255, 250, 200);
        var tier1Color = CadColors.Srgb(255, 185, 25);
        var tier2Color = CadColors.Srgb(255, 82, 12);

        for (var i = 0; i < TotalSparkCount; i++)
        {
            var tier = GetTierForIndex(i);
            var (shape, color, transparency) = tier switch
            {
                0 => (tier0Shape, tier0Color, 0.0),
                1 => (tier1Shape, tier1Color, 0.0),
                _ => (tier2Shape, tier2Color, 0.05),
            };

            var display = CreateGlowingShape(shape, color, transparency);
            _sparkDisplays[i] = display;
            _allObjects.Add(display);
        }

        foreach (var obj in _allObjects)
        {
            obj.SetInfiniteState(true);
            _context.Display(obj, 1, -1, false);
            _context.SetZLayer(obj, _effectZLayer);
            _context.Erase(obj, false);
        }

        ResetSparks();
    }

    /// <summary>当前焊接电弧与飞溅火星是否处于显示状态。</summary>
    public bool IsVisible => _visible;

    /// <summary>切换电弧与飞溅火星显隐；每次重新开启时用错开寿命预热首帧飞溅形态。</summary>
    public void SetVisible(bool visible)
    {
        if (_disposed || _visible == visible) return;
        _visible = visible;

        if (visible)
        {
            ResetSparks();
            foreach (var obj in _allObjects)
            {
                obj.SetInfiniteState(true);
                _context.Display(obj, 1, -1, false);
                _context.SetZLayer(obj, _effectZLayer);
            }
        }
        else
        {
            foreach (var obj in _allObjects)
                _context.Erase(obj, false);
        }
    }

    /// <summary>同步最新 TCP 世界矩阵；若焊点大幅跳变则原地重生成火星，避免残留在旧位置。</summary>
    public void UpdateTcpWorld(Trsf tcpWorld)
    {
        if (_disposed) return;

        _tcpWorld = tcpWorld;
        _focusPoint = new Pnt(0, 0, WeldFocusZ).Transformed(tcpWorld);
        _sprayAxis = new Dir(0, 0, -1).Transformed(tcpWorld);

        ApplyArcAndBeamTransforms();

        if (!_hasLastFocus || _lastFocusPoint.Distance(_focusPoint) > TeleportThresholdMm)
        {
            _lastFocusPoint = _focusPoint;
            _hasLastFocus = true;
            ResetSparks();
            return;
        }

        _lastFocusPoint = _focusPoint;
    }

    /// <summary>推进电弧闪烁与 32 枚飞溅火星的世界空间抛物线轨迹。</summary>
    public void Advance(double deltaSeconds)
    {
        if (_disposed || !_visible || deltaSeconds <= 0) return;

        _elapsedTime += deltaSeconds;
        ApplyArcAndBeamTransforms();

        for (var i = 0; i < _sparks.Length; i++)
        {
            ref var spark = ref _sparks[i];
            spark.Age += deltaSeconds;
            if (spark.Age >= spark.Lifetime)
            {
                spark = SpawnParticle(_focusPoint, _sprayAxis, _random, spark.Tier, initialNormalizedAge: 0.0);
            }

            ApplySparkTransform(i, in spark);
        }
    }

    /// <summary>计算单枚火星在当前年龄下的世界位置、瞬时速度与缩放包络。</summary>
    internal static (Pnt Position, Vec Velocity, double Scale) EvaluateParticle(in SparkParticle particle)
    {
        var t = Math.Max(0.0, particle.Age);
        var pos = new Pnt(
            particle.Origin.X + particle.Velocity.X * t,
            particle.Origin.Y + particle.Velocity.Y * t,
            particle.Origin.Z + particle.Velocity.Z * t + 0.5 * GravityZ * t * t);

        var vel = new Vec(
            particle.Velocity.X,
            particle.Velocity.Y,
            particle.Velocity.Z + GravityZ * t);

        var u = particle.Lifetime > 1e-9 ? Math.Clamp(t / particle.Lifetime, 0.0, 1.0) : 1.0;
        double envelope;
        if (u < 0.10)
            envelope = 0.45 + 0.55 * (u / 0.10);
        else if (u < 0.55)
            envelope = 1.0;
        else
            envelope = 1.0 - 0.68 * ((u - 0.55) / 0.45);

        return (pos, vel, envelope * particle.SizeScale);
    }

    /// <summary>在焊点按指定档位与初始归一化寿命生成一枚沿反冲圆锥飞溅的火星。</summary>
    internal static SparkParticle SpawnParticle(
        Pnt focusPoint,
        Dir sprayAxis,
        Random random,
        int tier,
        double initialNormalizedAge = 0.0)
    {
        var (minSpreadDeg, maxSpreadDeg, minSpeed, maxSpeed, minLife, maxLife, minScale, maxScale) = tier switch
        {
            0 => (28.0, 82.0, 460.0, 820.0, 0.18, 0.34, 0.80, 1.20),
            1 => (24.0, 88.0, 360.0, 700.0, 0.26, 0.48, 0.85, 1.25),
            _ => (35.0, 100.0, 240.0, 500.0, 0.36, 0.64, 0.80, 1.20),
        };

        var axisVec = sprayAxis.ToVec();
        var refVec = Math.Abs(axisVec.Z) < 0.9 ? new Vec(0, 0, 1) : new Vec(1, 0, 0);
        var tangentU = refVec.Crossed(axisVec).ToDir().ToVec();
        var tangentV = axisVec.Crossed(tangentU).ToDir().ToVec();

        var azimuth = random.NextDouble() * Math.PI * 2.0;
        var spreadRad = NextRange(random, minSpreadDeg, maxSpreadDeg) * Math.PI / 180.0;
        var radial = Math.Sin(spreadRad);
        var axial = Math.Cos(spreadRad);
        var dirVec = axisVec.Multiplied(axial)
            .Added(tangentU.Multiplied(radial * Math.Cos(azimuth)))
            .Added(tangentV.Multiplied(radial * Math.Sin(azimuth)));

        var speed = NextRange(random, minSpeed, maxSpeed);
        var lifetime = NextRange(random, minLife, maxLife);
        var sizeScale = NextRange(random, minScale, maxScale);
        var clampedNormalizedAge = Math.Clamp(initialNormalizedAge, 0.0, 0.98);

        return new SparkParticle
        {
            Origin = focusPoint,
            Velocity = dirVec.Multiplied(speed),
            Age = clampedNormalizedAge * lifetime,
            Lifetime = lifetime,
            SizeScale = sizeScale,
            Tier = tier,
        };
    }

    /// <summary>构造将局部火星锥体（粗头在原点、细尾沿 -Z）对齐到瞬时速度方向的刚体缩放变换。</summary>
    internal static Trsf BuildSparkTransform(Pnt position, Vec velocity, double scale)
    {
        var dirZ = velocity.Magnitude() > 1e-6
            ? new Dir(velocity.X, velocity.Y, velocity.Z)
            : new Dir(0, 0, -1);
        var refVec = Math.Abs(dirZ.Z) < 0.9 ? new Vec(0, 0, 1) : new Vec(1, 0, 0);
        var dirX = refVec.Crossed(dirZ.ToVec()).ToDir();

        var trsf = new Trsf();
        trsf.SetDisplacement(Ax3.XOY, new Ax3(position, dirZ, dirX));

        var scaleTrsf = new Trsf();
        scaleTrsf.SetScale(Pnt.Origin, Math.Max(0.05, scale));
        return trsf.Multiplied(scaleTrsf);
    }

    /// <summary>按错开寿命在当前焊点重新生成全部 32 枚火星，确保首帧和静态截图也呈现完整飞溅扇面。</summary>
    void ResetSparks()
    {
        for (var i = 0; i < _sparks.Length; i++)
        {
            var tier = GetTierForIndex(i);
            var normalizedAge = (i + 0.35) / _sparks.Length;
            _sparks[i] = SpawnParticle(_focusPoint, _sprayAxis, _random, tier, normalizedAge);
            ApplySparkTransform(i, in _sparks[i]);
        }
    }

    /// <summary>更新光束与三层电弧核心的位姿和脉动缩放。</summary>
    void ApplyArcAndBeamTransforms()
    {
        _beamCore.SetLocalTransformation(_tcpWorld);
        _beamSheath.SetLocalTransformation(_tcpWorld);

        var t = _elapsedTime;
        var coreScale = 1.0 + 0.12 * Math.Sin(t * 47.0) + 0.06 * Math.Cos(t * 83.0);
        var innerScale = 1.0 + 0.16 * Math.Sin(t * 31.0 + 1.1) + 0.08 * Math.Sin(t * 67.0);
        var outerScale = 1.0 + 0.22 * Math.Sin(t * 23.0 + 2.4) + 0.10 * Math.Cos(t * 53.0);

        var arcBase = _tcpWorld.Multiplied(FocusLocalOffset);
        _arcCore.SetLocalTransformation(arcBase.Multiplied(CreateUniformScale(coreScale)));
        _arcInnerHalo.SetLocalTransformation(arcBase.Multiplied(CreateUniformScale(innerScale)));
        _arcOuterHalo.SetLocalTransformation(arcBase.Multiplied(CreateUniformScale(outerScale)));
    }

    /// <summary>把单枚火星的当前运动学矩阵写入对应的 AIS 图元。</summary>
    void ApplySparkTransform(int index, in SparkParticle spark)
    {
        var (position, velocity, scale) = EvaluateParticle(in spark);
        _sparkDisplays[index].SetLocalTransformation(BuildSparkTransform(position, velocity, scale));
    }

    /// <summary>构造无边框、无光照发暗（Unlit）的纯自发光显示图元。</summary>
    static AIS_Shape CreateGlowingShape(TopoDS_Shape shape, Quantity_Color color, double transparency)
    {
        var display = new AIS_Shape(shape);
        display.SetColor(color);
        if (transparency > 0.0)
            display.SetTransparency(transparency);

        var drawer = display.Attributes();
        drawer.SetupOwnShadingAspect();
        drawer.SetFaceBoundaryDraw(false);
        var aspect = drawer.ShadingAspect().Aspect();
        aspect.SetShadingModel(Graphic3d_TypeOfShadingModel.Unlit);
        aspect.SetInteriorColor(color);
        display.SetInfiniteState(true);
        return display;
    }

    static int GetTierForIndex(int index) => index < Tier0Count
        ? 0
        : index < Tier0Count + Tier1Count ? 1 : 2;

    static double NextRange(Random random, double min, double max) =>
        min + random.NextDouble() * (max - min);

    static Trsf CreateTranslation(double x, double y, double z)
    {
        var trsf = new Trsf();
        trsf.SetTranslationPart(new Vec(x, y, z));
        return trsf;
    }

    static Trsf CreateUniformScale(double scale)
    {
        var trsf = new Trsf();
        trsf.SetScale(Pnt.Origin, Math.Max(0.05, scale));
        return trsf;
    }

    /// <summary>从上下文移除全部电弧与火星图元。</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _visible = false;

        foreach (var obj in _allObjects)
            _context.Remove(obj, false);
    }
}
