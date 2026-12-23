namespace RobotSimulator.Services;

/// <summary>分层自发光焊接电弧与世界空间抛物线飞溅火星效果；预建共享锥/球网格，运行时仅更新矩阵。</summary>
internal sealed class WeldSparkEffect : IDisposable
{
    /// <summary>激光焦点沿 TCP +Z 轴的偏移距离（mm）。</summary>
    internal const double WeldFocusZ = 50.0;
    /// <summary>火星飞溅重力加速度 Z 分量（mm/s²）。</summary>
    internal const double GravityZ = -2400.0;
    /// <summary>焊点单步跳变超过该阈值（mm）时原地重生成火星。</summary>
    internal const double TeleportThresholdMm = 400.0;

    const int Tier0Count = 10, Tier1Count = 12, Tier2Count = 10;
    const int TotalSparkCount = Tier0Count + Tier1Count + Tier2Count;
    static readonly Trsf FocusLocalOffset = CreateTranslation(0, 0, WeldFocusZ);

    readonly AIS_InteractiveContext _context;
    readonly int _effectZLayer;
    readonly Random _random = new(20261202);
    readonly AIS_Shape _beamCore, _beamSheath, _arcCore, _arcInnerHalo, _arcOuterHalo;
    readonly AIS_Shape[] _sparkDisplays = new AIS_Shape[TotalSparkCount];
    readonly SparkParticle[] _sparks = new SparkParticle[TotalSparkCount];
    readonly List<GlowItem> _glowItems = [];

    Trsf _tcpWorld = Trsf.Identity;
    Pnt _focusPoint = new(0, 0, WeldFocusZ), _lastFocusPoint = new(0, 0, WeldFocusZ);
    Dir _sprayAxis = new(0, 0, -1);
    bool _hasLastFocus, _visible, _realisticAppearance, _disposed;
    double _elapsedTime;

    /// <summary>自发光图元所属着色类别。</summary>
    enum GlowKind
    {
        /// <summary>高亮实心光核。</summary>
        SolidCore,
        /// <summary>电弧与护套柔边光晕。</summary>
        ArcHalo,
        /// <summary>飞溅拖尾火星。</summary>
        SparkTrail
    }

    /// <summary>单个自发光图元与其基础颜色、透明度和着色类别。</summary>
    readonly record struct GlowItem(AIS_Shape Display, Quantity_Color Color, double Transparency, GlowKind Kind);

    /// <summary>单个飞溅火星的世界空间运动学状态。</summary>
    internal struct SparkParticle
    {
        /// <summary>发射原点（世界空间）。</summary>
        public Pnt Origin;
        /// <summary>初速度向量（mm/s）。</summary>
        public Vec Velocity;
        /// <summary>已存活时间（秒）。</summary>
        public double Age;
        /// <summary>总寿命（秒）。</summary>
        public double Lifetime;
        /// <summary>个体缩放系数。</summary>
        public double SizeScale;
        /// <summary>火星速度/拖尾分档（0/1/2）。</summary>
        public int Tier;
    }

    /// <summary>初始化分层电弧与 32 枚飞溅火星图元，并以隐藏状态预注册到上下文。</summary>
    public WeldSparkEffect(AIS_InteractiveContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _effectZLayer = RealisticRenderStyle.EnsureWeldEffectZLayer(_context.CurrentViewer());

        _beamCore = RegisterGlow(new BRepPrimAPI_MakeCone(1.1, 0.5, WeldFocusZ).Shape(), CadColors.Srgb(255, 252, 232), 0.06, GlowKind.SolidCore);
        _beamSheath = RegisterGlow(new BRepPrimAPI_MakeCone(2.6, 1.4, WeldFocusZ).Shape(), CadColors.Srgb(255, 118, 24), 0.58, GlowKind.ArcHalo);
        _arcCore = RegisterGlow(new BRepPrimAPI_MakeSphere(Pnt.Origin, 4.6).Shape(), CadColors.Srgb(255, 253, 242), 0.0, GlowKind.SolidCore);
        _arcInnerHalo = RegisterGlow(new BRepPrimAPI_MakeSphere(Pnt.Origin, 10.5).Shape(), CadColors.Srgb(255, 200, 55), 0.52, GlowKind.ArcHalo);
        _arcOuterHalo = RegisterGlow(new BRepPrimAPI_MakeSphere(Pnt.Origin, 19.5).Shape(), CadColors.Srgb(255, 102, 18), 0.82, GlowKind.ArcHalo);

        // 三档火星共享各自锥体网格；锥尖朝局部 -Z，对齐飞行方向后细锐光头在前、长拖尾在后。
        var coneAxis = new Ax2(Pnt.Origin, new Dir(0, 0, -1));
        (TopoDS_Shape Shape, Quantity_Color Color, double Transparency)[] tiers =
        [
            (new BRepPrimAPI_MakeCone(coneAxis, 1.35, 0.0, 34.0).Shape(), CadColors.Srgb(255, 250, 200), 0.0),
            (new BRepPrimAPI_MakeCone(coneAxis, 1.55, 0.0, 48.0).Shape(), CadColors.Srgb(255, 185, 25), 0.0),
            (new BRepPrimAPI_MakeCone(coneAxis, 1.75, 0.0, 26.0).Shape(), CadColors.Srgb(255, 82, 12), 0.05),
        ];
        for (var i = 0; i < TotalSparkCount; i++)
        {
            var spec = tiers[GetTierForIndex(i)];
            _sparkDisplays[i] = RegisterGlow(spec.Shape, spec.Color, spec.Transparency, GlowKind.SparkTrail);
        }

        foreach (var item in _glowItems)
        {
            // OCCT AIS_Shape::Compute 在 IsInfinite()==true 时会退化成线框，须先 Shaded 呈现再设 Infinite。
            DisplayShadedInfinite(item.Display);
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
            var alpha = realistic && item.Kind == GlowKind.SparkTrail ? Math.Max(item.Transparency, 0.02) : item.Transparency;
            ApplyShadingAspect(item.Display, item.Color, alpha, shader);
            item.Display.SetInfiniteState(false);
            if (_visible)
            {
                _context.Redisplay(item.Display, false);
                _context.SetZLayer(item.Display, _effectZLayer);
            }
            else item.Display.SetToUpdate(1);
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
            foreach (var item in _glowItems) DisplayShadedInfinite(item.Display);
        }
        else
            foreach (var item in _glowItems) _context.Erase(item.Display, false);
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

        var teleported = !_hasLastFocus || _lastFocusPoint.Distance(_focusPoint) > TeleportThresholdMm;
        _lastFocusPoint = _focusPoint;
        _hasLastFocus = true;
        if (teleported) ResetSparks();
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
            if (spark.Age >= spark.Lifetime) spark = SpawnParticle(_focusPoint, _sprayAxis, _random, spark.Tier, initialNormalizedAge: 0.0);
            ApplySparkTransform(i, in spark);
        }
    }

    /// <summary>计算单枚火星在当前年龄下的世界位置、瞬时速度与缩放包络。</summary>
    internal static (Pnt Position, Vec Velocity, double Scale) EvaluateParticle(in SparkParticle particle)
    {
        var t = Math.Max(0.0, particle.Age);
        var pos = new Pnt(particle.Origin.X + particle.Velocity.X * t, particle.Origin.Y + particle.Velocity.Y * t, particle.Origin.Z + particle.Velocity.Z * t + 0.5 * GravityZ * t * t);
        var vel = new Vec(particle.Velocity.X, particle.Velocity.Y, particle.Velocity.Z + GravityZ * t);
        var u = particle.Lifetime > 1e-9 ? Math.Clamp(t / particle.Lifetime, 0.0, 1.0) : 1.0;
        var envelope = u < 0.10 ? 0.45 + 0.55 * (u / 0.10) : u < 0.55 ? 1.0 : 1.0 - 0.68 * ((u - 0.55) / 0.45);
        return (pos, vel, envelope * particle.SizeScale);
    }

    /// <summary>在焊点按指定档位与初始归一化寿命生成一枚沿反冲圆锥飞溅的火星。</summary>
    internal static SparkParticle SpawnParticle(Pnt focusPoint, Dir sprayAxis, Random random, int tier, double initialNormalizedAge = 0.0)
    {
        var (minSpread, maxSpread, minSpd, maxSpd, minLife, maxLife, minScale, maxScale) = tier switch
        {
            0 => (28.0, 82.0, 460.0, 820.0, 0.18, 0.34, 0.80, 1.20),
            1 => (24.0, 88.0, 360.0, 700.0, 0.26, 0.48, 0.85, 1.25),
            _ => (35.0, 100.0, 240.0, 500.0, 0.36, 0.64, 0.80, 1.20),
        };
        var axisVec = sprayAxis.ToVec();
        var (tangentU, tangentV) = BuildOrthonormalBasis(axisVec);
        double azimuth = random.NextDouble() * Math.PI * 2.0, spreadRad = NextRange(random, minSpread, maxSpread) * Math.PI / 180.0;
        double radial = Math.Sin(spreadRad), axial = Math.Cos(spreadRad);
        var dirVec = axisVec.Multiplied(axial).Added(tangentU.Multiplied(radial * Math.Cos(azimuth))).Added(tangentV.Multiplied(radial * Math.Sin(azimuth)));
        var lifetime = NextRange(random, minLife, maxLife);
        return new SparkParticle
        {
            Origin = focusPoint, Velocity = dirVec.Multiplied(NextRange(random, minSpd, maxSpd)),
            Age = Math.Clamp(initialNormalizedAge, 0.0, 0.98) * lifetime, Lifetime = lifetime,
            SizeScale = NextRange(random, minScale, maxScale), Tier = tier,
        };
    }

    /// <summary>构造将局部火星锥体（粗头在原点、细尾沿 -Z）对齐到瞬时速度方向的刚体缩放变换。</summary>
    internal static Trsf BuildSparkTransform(Pnt position, Vec velocity, double scale)
    {
        var dirZ = velocity.Magnitude() > 1e-6 ? new Dir(velocity.X, velocity.Y, velocity.Z) : new Dir(0, 0, -1);
        var (dirXVec, _) = BuildOrthonormalBasis(dirZ.ToVec());
        var trsf = new Trsf();
        trsf.SetDisplacement(Ax3.XOY, new Ax3(position, dirZ, dirXVec.ToDir()));
        return trsf.Multiplied(CreateUniformScale(scale));
    }

    /// <summary>构造与给定单位轴垂直的正交基向量对。</summary>
    internal static (Vec U, Vec V) BuildOrthonormalBasis(Vec unitAxis)
    {
        var refVec = Math.Abs(unitAxis.Z) < 0.9 ? new Vec(0, 0, 1) : new Vec(1, 0, 0);
        var u = refVec.Crossed(unitAxis);
        var uUnit = u.Magnitude() > 1e-6 ? u.ToDir().ToVec() : new Vec(1, 0, 0);
        var v = unitAxis.Crossed(uUnit);
        return (uUnit, v.Magnitude() > 1e-6 ? v.ToDir().ToVec() : new Vec(0, 1, 0));
    }

    /// <summary>创建并登记一个无边框自发光图元。</summary>
    AIS_Shape RegisterGlow(TopoDS_Shape shape, Quantity_Color color, double transparency, GlowKind kind)
    {
        var display = new AIS_Shape(shape);
        display.SetDisplayMode(1);
        ApplyShadingAspect(display, color, transparency, shader: null);
        _glowItems.Add(new GlowItem(display, color, transparency, kind));
        return display;
    }

    /// <summary>先以有限状态触发 Shaded 三角化，再设为 Infinite 并挂载到非阴影特效 Z-Layer。</summary>
    void DisplayShadedInfinite(AIS_Shape display)
    {
        display.SetInfiniteState(false);
        _context.Display(display, 1, -1, false);
        display.SetInfiniteState(true);
        _context.SetZLayer(display, _effectZLayer);
    }

    /// <summary>按错开寿命在当前焊点重新生成全部 32 枚火星，确保首帧呈现完整飞溅扇面。</summary>
    void ResetSparks()
    {
        for (var i = 0; i < _sparks.Length; i++)
        {
            _sparks[i] = SpawnParticle(_focusPoint, _sprayAxis, _random, GetTierForIndex(i), (i + 0.35) / _sparks.Length);
            ApplySparkTransform(i, in _sparks[i]);
        }
    }

    /// <summary>更新光束与三层电弧核心的位姿和脉动缩放。</summary>
    void ApplyArcAndBeamTransforms()
    {
        _beamCore.SetLocalTransformation(_tcpWorld);
        _beamSheath.SetLocalTransformation(_tcpWorld);
        var t = _elapsedTime;
        var arcBase = _tcpWorld.Multiplied(FocusLocalOffset);
        _arcCore.SetLocalTransformation(arcBase.Multiplied(CreateUniformScale(1.0 + 0.12 * Math.Sin(t * 47.0) + 0.06 * Math.Cos(t * 83.0))));
        _arcInnerHalo.SetLocalTransformation(arcBase.Multiplied(CreateUniformScale(1.0 + 0.16 * Math.Sin(t * 31.0 + 1.1) + 0.08 * Math.Sin(t * 67.0))));
        _arcOuterHalo.SetLocalTransformation(arcBase.Multiplied(CreateUniformScale(1.0 + 0.22 * Math.Sin(t * 23.0 + 2.4) + 0.10 * Math.Cos(t * 53.0))));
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
        var flicker = 0.88f + 0.18f * MathF.Sin((float)(_elapsedTime * 53.0)) + 0.10f * MathF.Cos((float)(_elapsedTime * 89.0));
        RealisticRenderStyle.UpdateDynamicWeldArcLight((float)_focusPoint.X, (float)_focusPoint.Y, (float)_focusPoint.Z, Math.Max(0.25f, flicker * 1.15f), 1.0f, 0.84f, 0.56f);
    }

    /// <summary>使用全新的 Prs3d_ShadingAspect 原地替换图元着色配置，避免对 Macad 句柄调用 SetShaderProgram(null)。</summary>
    static void ApplyShadingAspect(AIS_Shape display, Quantity_Color color, double transparency, Graphic3d_ShaderProgram? shader)
    {
        display.SetColor(color);
        if (transparency > 0.0) display.SetTransparency(transparency);
        else display.UnsetTransparency();

        var material = new Graphic3d_MaterialAspect(Graphic3d_NameOfMaterial.Plastified);
        if (transparency > 0.0) material.SetTransparency((float)transparency);
        var shadingAspect = new Prs3d_ShadingAspect();
        shadingAspect.SetMaterial(material);
        shadingAspect.SetColor(color);
        if (transparency > 0.0) shadingAspect.SetTransparency(transparency);

        var aspect = shadingAspect.Aspect();
        aspect.SetInteriorStyle(Aspect_InteriorStyle.SOLID);
        aspect.SetDrawEdges(false);
        aspect.SetSuppressBackFaces(false);
        aspect.SetShadingModel(Graphic3d_TypeOfShadingModel.Unlit);
        aspect.SetInteriorColor(color);
        aspect.SetBackInteriorColor(color);
        if (transparency > 0.0 || shader is not null) aspect.SetAlphaMode(Graphic3d_AlphaMode.Blend);
        if (shader is not null) aspect.SetShaderProgram(shader);

        var drawer = display.Attributes();
        drawer.SetFaceBoundaryDraw(false);
        drawer.SetShadingAspect(shadingAspect);
    }

    /// <summary>根据火星索引映射所属速度与长度档位。</summary>
    static int GetTierForIndex(int index) => index < Tier0Count ? 0 : index < Tier0Count + Tier1Count ? 1 : 2;
    /// <summary>在指定闭区间内生成随机浮点数。</summary>
    static double NextRange(Random random, double min, double max) => min + random.NextDouble() * (max - min);

    /// <summary>构造纯平移刚体变换矩阵。</summary>
    static Trsf CreateTranslation(double x, double y, double z)
    {
        var trsf = new Trsf();
        trsf.SetTranslationPart(new Vec(x, y, z));
        return trsf;
    }

    /// <summary>构造原点处均匀缩放变换矩阵。</summary>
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
        foreach (var item in _glowItems) _context.Remove(item.Display, false);
    }
}
