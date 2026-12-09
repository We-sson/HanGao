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
    readonly List<GlowItem> _glowItems = [];

    Trsf _tcpWorld = Trsf.Identity;
    Pnt _focusPoint = new(0, 0, WeldFocusZ);
    Dir _sprayAxis = new(0, 0, -1);
    Pnt _lastFocusPoint = new(0, 0, WeldFocusZ);
    bool _hasLastFocus;
    bool _visible;
    bool _realisticAppearance;
    bool _disposed;
    double _elapsedTime;

    enum GlowKind
    {
        SolidCore,
        ArcHalo,
        SparkTrail,
    }

    readonly record struct GlowItem(AIS_Shape Display, Quantity_Color Color, double Transparency, GlowKind Kind);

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

        var beamCoreColor = CadColors.Srgb(255, 252, 232);
        var beamSheathColor = CadColors.Srgb(255, 118, 24);
        var arcCoreColor = CadColors.Srgb(255, 253, 242);
        var arcInnerColor = CadColors.Srgb(255, 200, 55);
        var arcOuterColor = CadColors.Srgb(255, 102, 18);

        _beamCore = CreateGlowingShape(
            new BRepPrimAPI_MakeCone(1.1, 0.5, WeldFocusZ).Shape(),
            beamCoreColor,
            0.06);
        _beamSheath = CreateGlowingShape(
            new BRepPrimAPI_MakeCone(2.6, 1.4, WeldFocusZ).Shape(),
            beamSheathColor,
            0.58);
        _arcCore = CreateGlowingShape(
            new BRepPrimAPI_MakeSphere(Pnt.Origin, 4.6).Shape(),
            arcCoreColor,
            0.0);
        _arcInnerHalo = CreateGlowingShape(
            new BRepPrimAPI_MakeSphere(Pnt.Origin, 10.5).Shape(),
            arcInnerColor,
            0.52);
        _arcOuterHalo = CreateGlowingShape(
            new BRepPrimAPI_MakeSphere(Pnt.Origin, 19.5).Shape(),
            arcOuterColor,
            0.82);

        _glowItems.Add(new GlowItem(_beamCore, beamCoreColor, 0.06, GlowKind.SolidCore));
        _glowItems.Add(new GlowItem(_beamSheath, beamSheathColor, 0.58, GlowKind.ArcHalo));
        _glowItems.Add(new GlowItem(_arcCore, arcCoreColor, 0.0, GlowKind.SolidCore));
        _glowItems.Add(new GlowItem(_arcInnerHalo, arcInnerColor, 0.52, GlowKind.ArcHalo));
        _glowItems.Add(new GlowItem(_arcOuterHalo, arcOuterColor, 0.82, GlowKind.ArcHalo));

        // 三档火星共享各自锥体网格；锥尖朝局部 -Z，这样对齐飞行方向后细锐光头在前、长拖尾在后。
        var coneAxis = new Ax2(Pnt.Origin, new Dir(0, 0, -1));
        var tier0Shape = new BRepPrimAPI_MakeCone(coneAxis, 1.35, 0.0, 34.0).Shape();
        var tier1Shape = new BRepPrimAPI_MakeCone(coneAxis, 1.55, 0.0, 48.0).Shape();
        var tier2Shape = new BRepPrimAPI_MakeCone(coneAxis, 1.75, 0.0, 26.0).Shape();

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
            _glowItems.Add(new GlowItem(display, color, transparency, GlowKind.SparkTrail));
        }

        foreach (var item in _glowItems)
        {
            // 关键：OCCT AIS_Shape::Compute 在 IsInfinite()==true 时会退化成线框(StdPrs_WFShape)！
            // 必须先以非无限状态完成 Shaded 实体三角化呈现，再标记 Infinite 隔离阴影与 FitAll 包围盒。
            item.Display.SetInfiniteState(false);
            _context.Display(item.Display, 1, -1, false);
            item.Display.SetInfiniteState(true);
            _context.SetZLayer(item.Display, _effectZLayer);
            _context.Erase(item.Display, false);
        }

        ResetSparks();
        SyncDynamicArcLight();
    }

    /// <summary>当前焊接电弧与飞溅火星是否处于显示状态。</summary>
    public bool IsVisible => _visible;

    /// <summary>暴露内部电弧与飞溅火星显示对象集合，供回归测试校验图层、无限状态与着色器绑定。</summary>
    internal IReadOnlyList<AIS_Shape> DisplayObjects => _glowItems.ConvertAll(static item => item.Display);

    /// <summary>在写实（Fresnel 柔边电弧光晕 + 拖尾发光火星 + 局部暖光反射）与经典 CAD 纯色实体之间切换。</summary>
    internal void SetRealisticAppearance(bool realistic)
    {
        if (_disposed || _realisticAppearance == realistic) return;
        _realisticAppearance = realistic;

        var haloShader = realistic ? RealisticRenderStyle.GetWeldArcHaloShaderProgram() : null;
        var sparkShader = realistic ? RealisticRenderStyle.GetWeldSparkShaderProgram() : null;

        foreach (var item in _glowItems)
        {
            var shader = item.Kind switch
            {
                GlowKind.ArcHalo => haloShader is { } hs && hs.IsDone() ? hs : null,
                GlowKind.SparkTrail => sparkShader is { } ss && ss.IsDone() ? ss : null,
                _ => null,
            };

            // 写实档给火星赋予微小透明度以启用 GL_BLEND 拖尾羽化；经典档恢复原始纯色参数，确保切回像素一致。
            var effectiveTransparency = realistic && item.Kind == GlowKind.SparkTrail
                ? Math.Max(item.Transparency, 0.02)
                : item.Transparency;

            ApplyShadingAspect(item.Display, item.Color, effectiveTransparency, shader);

            item.Display.SetInfiniteState(false);
            if (_visible)
            {
                _context.Redisplay(item.Display, false);
                _context.SetZLayer(item.Display, _effectZLayer);
            }
            else
            {
                item.Display.SetToUpdate(1);
            }
            item.Display.SetInfiniteState(true);
        }

        SyncDynamicArcLight();
    }

    /// <summary>切换电弧与飞溅火星显隐；每次重新开启时用错开寿命预热首帧飞溅形态。</summary>
    public void SetVisible(bool visible)
    {
        if (_disposed || _visible == visible) return;
        _visible = visible;

        if (visible)
        {
            ResetSparks();
            foreach (var item in _glowItems)
            {
                item.Display.SetInfiniteState(false);
                _context.Display(item.Display, 1, -1, false);
                item.Display.SetInfiniteState(true);
                _context.SetZLayer(item.Display, _effectZLayer);
            }
        }
        else
        {
            foreach (var item in _glowItems)
                _context.Erase(item.Display, false);
        }

        SyncDynamicArcLight();
    }

    /// <summary>同步最新 TCP 世界矩阵；若焊点大幅跳变则原地重生成火星，避免残留在旧位置。</summary>
    public void UpdateTcpWorld(Trsf tcpWorld)
    {
        if (_disposed) return;

        _tcpWorld = tcpWorld;
        _focusPoint = new Pnt(0, 0, WeldFocusZ).Transformed(tcpWorld);
        _sprayAxis = new Dir(0, 0, -1).Transformed(tcpWorld);

        ApplyArcAndBeamTransforms();
        SyncDynamicArcLight();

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
        SyncDynamicArcLight();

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

    /// <summary>在写实档焊接出光时向机械着色器推送焊点柔和暖光反照，隐藏或离开写实档时立即清零。</summary>
    void SyncDynamicArcLight()
    {
        if (_disposed || !_visible || !_realisticAppearance)
        {
            RealisticRenderStyle.UpdateDynamicWeldArcLight(0f, 0f, 0f, 0f, 1.0f, 0.84f, 0.56f);
            return;
        }

        var flicker = 0.88f
            + 0.18f * MathF.Sin((float)(_elapsedTime * 53.0))
            + 0.10f * MathF.Cos((float)(_elapsedTime * 89.0));
        RealisticRenderStyle.UpdateDynamicWeldArcLight(
            (float)_focusPoint.X,
            (float)_focusPoint.Y,
            (float)_focusPoint.Z,
            Math.Max(0.25f, flicker * 1.15f),
            1.0f,
            0.84f,
            0.56f);
    }

    /// <summary>构造无边框、无光照发暗（Unlit）的纯自发光实体显示图元。</summary>
    static AIS_Shape CreateGlowingShape(TopoDS_Shape shape, Quantity_Color color, double transparency)
    {
        var display = new AIS_Shape(shape);
        display.SetDisplayMode(1);
        ApplyShadingAspect(display, color, transparency, shader: null);
        return display;
    }

    /// <summary>使用全新的 Prs3d_ShadingAspect 原地替换图元着色配置，避免对 Macad 句柄调用 SetShaderProgram(null)。</summary>
    static void ApplyShadingAspect(
        AIS_Shape display,
        Quantity_Color color,
        double transparency,
        Graphic3d_ShaderProgram? shader)
    {
        display.SetColor(color);
        if (transparency > 0.0)
            display.SetTransparency(transparency);
        else
            display.UnsetTransparency();

        var material = new Graphic3d_MaterialAspect(Graphic3d_NameOfMaterial.Plastified);
        if (transparency > 0.0)
            material.SetTransparency((float)transparency);

        var shadingAspect = new Prs3d_ShadingAspect();
        shadingAspect.SetMaterial(material);
        shadingAspect.SetColor(color);
        if (transparency > 0.0)
            shadingAspect.SetTransparency(transparency);

        var aspect = shadingAspect.Aspect();
        aspect.SetInteriorStyle(Aspect_InteriorStyle.SOLID);
        aspect.SetDrawEdges(false);
        aspect.SetSuppressBackFaces(false);
        aspect.SetShadingModel(Graphic3d_TypeOfShadingModel.Unlit);
        aspect.SetInteriorColor(color);
        aspect.SetBackInteriorColor(color);
        if (transparency > 0.0 || shader is not null)
            aspect.SetAlphaMode(Graphic3d_AlphaMode.Blend);
        if (shader is not null)
            aspect.SetShaderProgram(shader);

        var drawer = display.Attributes();
        drawer.SetFaceBoundaryDraw(false);
        drawer.SetShadingAspect(shadingAspect);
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

    /// <summary>从上下文移除全部电弧与火星图元，并归零动态焊弧光照。</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _visible = false;
        RealisticRenderStyle.UpdateDynamicWeldArcLight(0f, 0f, 0f, 0f, 1.0f, 0.84f, 0.56f);

        foreach (var item in _glowItems)
            _context.Remove(item.Display, false);
    }
}
