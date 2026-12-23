namespace RobotSimulator.Services;

/// <summary>激光焦点（TCP + Z 轴 50 mm）处的 3D 立体焊道轨迹与余温冷却效果；通过单一 Graphic3d_Structure 三角面片渲染。</summary>
internal sealed class WeldTrailEffect : IDisposable
{
    /// <summary>激光焦点沿 TCP +Z 轴的偏移距离（mm）。</summary>
    internal const double WeldFocusZ = WeldSparkEffect.WeldFocusZ;
    /// <summary>最小轨迹采样间距（mm）。</summary>
    internal const double MinSampleSpacingMm = 3.0;
    /// <summary>判定焊点瞬移断开轨迹的距离阈值（mm）。</summary>
    internal const double TeleportThresholdMm = WeldSparkEffect.TeleportThresholdMm;
    /// <summary>连续焊道管截面半径（mm）。</summary>
    internal const double BeadRadiusMm = 3.2;
    /// <summary>单点焊斑半径（mm）。</summary>
    internal const double SpotRadiusMm = 4.2;
    /// <summary>沿法向抬升避免与工件面深度冲突的偏移量（mm）。</summary>
    internal const double SurfaceOffsetMm = 0.4;
    /// <summary>余温退火冷却持续时间（秒）。</summary>
    internal const double CoolingDurationSeconds = 3.2;
    /// <summary>焊道总存活时间（秒）。</summary>
    internal const double TrailLifetimeSeconds = 15.0;
    /// <summary>生命周期末尾平滑收细渐隐时长（秒）。</summary>
    internal const double FadeOutDurationSeconds = 1.5;
    /// <summary>开始收细渐隐的年龄阈值（秒）。</summary>
    internal const double FadeStartSeconds = TrailLifetimeSeconds - FadeOutDurationSeconds;
    /// <summary>内存中保留的最大焊道采样点数。</summary>
    internal const int MaxTotalPoints = 4000;

    const int RadialSegments = 6;
    const double SpotHalfHeightMm = 2.4;

    static readonly (double Time, double R, double G, double B)[] AnnealingStops =
    [
        CreateStop(0.00, 255, 252, 224), CreateStop(0.25, 255, 186, 68), CreateStop(0.85, 232, 92, 38),
        CreateStop(1.65, 184, 128, 122), CreateStop(2.40, 205, 212, 222), CreateStop(CoolingDurationSeconds, 234, 239, 246),
    ];
    static readonly (double Cos, double Sin)[] RingAngles = CreateRingAngles();

    readonly Graphic3d_Structure _structure;
    readonly int _effectZLayer;
    readonly Graphic3d_AspectFillArea3d _aspect;
    readonly List<List<TrailPoint>> _strokes = [];

    List<TrailPoint>? _activeStroke;
    Pnt _lastFocus;
    Dir _lastUp = new(0, 0, -1);
    bool _hasFocus, _hasState, _enabled, _welding, _disposed;
    int _totalPoints;

    /// <summary>单条焊道上的轨迹采样点。</summary>
    internal record struct TrailPoint(Pnt Position, Dir Up, double Age);

    /// <summary>初始化底层图形结构与带多边形偏移的立体焊道材质。</summary>
    public WeldTrailEffect(AIS_InteractiveContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var viewer = context.CurrentViewer();
        _effectZLayer = RealisticRenderStyle.EnsureWeldEffectZLayer(viewer);
        _structure = new Graphic3d_Structure(viewer.StructureManager());
        _structure.SetInfiniteState(true);
        _structure.SetZLayer(_effectZLayer);
        _aspect = CreateBeadAspect();
    }

    /// <summary>配置开关是否允许显示与记录焊接痕迹。</summary>
    public bool IsEnabled => _enabled;
    /// <summary>当前是否处于机器人焊接出光状态。</summary>
    public bool IsWelding => _welding;
    /// <summary>是否存在尚未到固定消失时间、仍在生命周期内的焊道采样点。</summary>
    public bool HasActivePoints => _totalPoints > 0;
    /// <summary>当前保留的焊道总采样点数。</summary>
    public int PointCount => _totalPoints;
    /// <summary>当前保留的连续焊道段数。</summary>
    public int StrokeCount => _strokes.Count;

    /// <summary>同步显示开关与实时出光状态。</summary>
    public void SetState(bool enabled, bool welding)
    {
        if (_disposed) return;
        bool hadState = _hasState, wasEnabled = _enabled, wasWelding = _welding;
        _hasState = true;
        _enabled = enabled;
        _welding = welding;

        if (!enabled)
        {
            _activeStroke = null;
            EraseStructure(clear: false);
            return;
        }
        if (wasWelding && !welding) _activeStroke = null;

        // 首次进入 SetState 仅记录基线状态，避免未联机预览态在初始位留下孤立焊点。
        var dirty = false;
        if (hadState && !wasWelding && welding && _hasFocus)
        {
            StartNewStroke(_lastFocus, _lastUp);
            dirty = true;
        }
        else if (!wasEnabled && enabled && _totalPoints > 0) dirty = true;
        if (dirty) RebuildStructure();
    }

    /// <summary>同步最新 TCP 世界矩阵；出光且移动超过步长阈值时沿激光焦点延伸立体焊道。</summary>
    public void UpdateTcpWorld(Trsf tcpWorld)
    {
        if (_disposed) return;
        var focus = new Pnt(0, 0, WeldFocusZ).Transformed(tcpWorld);
        var up = new Dir(0, 0, -1).Transformed(tcpWorld);
        if (!_hasFocus)
        {
            _lastFocus = focus;
            _lastUp = up;
            _hasFocus = true;
            return;
        }

        var distance = _lastFocus.Distance(focus);
        var updated = false;
        if (_enabled && _welding)
        {
            if (distance > TeleportThresholdMm)
            {
                _activeStroke = null;
                StartNewStroke(focus, up);
                updated = true;
            }
            else if (distance >= MinSampleSpacingMm)
            {
                if (_activeStroke is null) StartNewStroke(_lastFocus, _lastUp);
                AppendPoint(_activeStroke!, focus, up);
                updated = true;
            }
            else return;
        }
        _lastFocus = focus;
        _lastUp = up;
        if (updated) RebuildStructure();
    }

    /// <summary>推进全部焊点的余温退火与固定时长消失计时；仅当可见几何变化时重建网格并请求重绘。</summary>
    public bool Advance(double deltaSeconds)
    {
        if (_disposed || _totalPoints == 0 || deltaSeconds <= 0) return false;
        bool visualChanged = false, expiredAny = false;
        for (var s = _strokes.Count - 1; s >= 0; s--)
        {
            var points = _strokes[s];
            for (var p = points.Count - 1; p >= 0; p--)
            {
                var pt = points[p];
                var nextAge = pt.Age + deltaSeconds;
                if (nextAge >= TrailLifetimeSeconds)
                {
                    points.RemoveAt(p);
                    expiredAny = true;
                    visualChanged = true;
                    continue;
                }
                points[p] = pt with { Age = nextAge };
                if (pt.Age < CoolingDurationSeconds || nextAge > FadeStartSeconds) visualChanged = true;
            }
            if (points.Count == 0)
            {
                if (ReferenceEquals(points, _activeStroke)) _activeStroke = null;
                _strokes.RemoveAt(s);
            }
        }

        if (expiredAny) RecalculateState();
        if (!_enabled || !visualChanged) return false;
        if (_totalPoints == 0)
        {
            EraseStructure(clear: true);
            return true;
        }
        RebuildStructure();
        return true;
    }

    /// <summary>清空当前焊接痕迹。</summary>
    public void Clear()
    {
        if (_disposed) return;
        _strokes.Clear();
        _activeStroke = null;
        RecalculateState();
        EraseStructure(clear: true);
    }

    /// <summary>根据焊点生成后的冷却时长计算线性 RGB 余温退火颜色。</summary>
    internal static Quantity_Color EvaluateAnnealingColor(double ageSeconds)
    {
        if (!double.IsFinite(ageSeconds) || ageSeconds <= AnnealingStops[0].Time)
            return new Quantity_Color(AnnealingStops[0].R, AnnealingStops[0].G, AnnealingStops[0].B, Quantity_TypeOfColor.RGB);
        var last = AnnealingStops[^1];
        if (ageSeconds >= last.Time) return new Quantity_Color(last.R, last.G, last.B, Quantity_TypeOfColor.RGB);
        for (var i = 0; i < AnnealingStops.Length - 1; i++)
        {
            var a = AnnealingStops[i];
            var b = AnnealingStops[i + 1];
            if (ageSeconds <= b.Time)
            {
                var span = b.Time - a.Time;
                var t = span > 1e-9 ? Math.Clamp((ageSeconds - a.Time) / span, 0.0, 1.0) : 1.0;
                return new Quantity_Color(a.R + (b.R - a.R) * t, a.G + (b.G - a.G) * t, a.B + (b.B - a.B) * t, Quantity_TypeOfColor.RGB);
            }
        }
        return new Quantity_Color(last.R, last.G, last.B, Quantity_TypeOfColor.RGB);
    }

    /// <summary>按焊点年龄计算末尾收细渐隐的半径缩放比例（平滑降至 0 后移除）。</summary>
    internal static double EvaluateRadiusScale(double ageSeconds)
    {
        if (!double.IsFinite(ageSeconds) || ageSeconds <= FadeStartSeconds) return 1.0;
        if (ageSeconds >= TrailLifetimeSeconds) return 0.0;
        var span = TrailLifetimeSeconds - FadeStartSeconds;
        var t = span > 1e-9 ? Math.Clamp((ageSeconds - FadeStartSeconds) / span, 0.0, 1.0) : 1.0;
        return 1.0 - t * t * (3.0 - 2.0 * t);
    }

    /// <summary>释放底层 OCCT 图形结构资源。</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _strokes.Clear();
        _activeStroke = null;
        _totalPoints = 0;
        EraseStructure(clear: false);
        _structure.Remove();
    }

    /// <summary>擦除并在需要时清空底层图形结构。</summary>
    void EraseStructure(bool clear)
    {
        if (clear) _structure.Clear();
        if (_structure.IsDisplayed()) _structure.Erase();
    }

    /// <summary>启动一段新的连续焊接轨迹并写入首个采样点。</summary>
    void StartNewStroke(Pnt position, Dir up)
    {
        _activeStroke = [];
        _strokes.Add(_activeStroke);
        AppendPoint(_activeStroke, position, up);
    }

    /// <summary>向指定轨迹段追加采样点并执行总容量裁剪。</summary>
    void AppendPoint(List<TrailPoint> stroke, Pnt position, Dir up)
    {
        stroke.Add(new TrailPoint(position, up, 0.0));
        _totalPoints++;
        EnforceCapacity();
    }

    /// <summary>超出采样上限时优先丢弃最早轨迹段，保留当前活动段至少两个端点。</summary>
    void EnforceCapacity()
    {
        while (_totalPoints > MaxTotalPoints && _strokes.Count > 0)
        {
            var oldest = _strokes[0];
            if (ReferenceEquals(oldest, _activeStroke) && _strokes.Count == 1)
            {
                var overflow = _totalPoints - MaxTotalPoints;
                if (overflow > 0 && oldest.Count > 2)
                {
                    var removeCount = Math.Min(overflow, oldest.Count - 2);
                    oldest.RemoveRange(0, removeCount);
                    _totalPoints -= removeCount;
                }
                break;
            }
            _totalPoints -= oldest.Count;
            if (ReferenceEquals(oldest, _activeStroke)) _activeStroke = null;
            _strokes.RemoveAt(0);
        }
        RecalculateState();
    }

    /// <summary>重算总采样点数。</summary>
    void RecalculateState() => _totalPoints = _strokes.Sum(static s => s.Count);

    /// <summary>把全部保留焊道合并重建到单一三角面片数组并提交显示。</summary>
    void RebuildStructure()
    {
        if (_disposed || !_enabled) return;
        int totalVertices = 0, totalIndices = 0;
        foreach (var stroke in _strokes)
        {
            if (stroke.Count == 0) continue;
            totalVertices += stroke.Count * RadialSegments + 2;
            totalIndices += stroke.Count * RadialSegments * 6;
        }
        if (totalVertices == 0 || totalIndices == 0)
        {
            EraseStructure(clear: true);
            return;
        }

        var triangles = new Graphic3d_ArrayOfTriangles(totalVertices, totalIndices, theHasVNormals: true, theHasVColors: true, theHasVTexels: false);
        for (var s = 0; s < _strokes.Count; s++)
        {
            var points = _strokes[s];
            if (points.Count == 1) AppendSpotNugget(triangles, points[0]);
            else if (points.Count >= 2) AppendBeadTube(triangles, points);
        }

        _structure.Clear();
        _structure.SetInfiniteState(true);
        _structure.SetZLayer(_effectZLayer);
        var group = _structure.NewGroup();
        group.SetGroupPrimitivesAspect(_aspect);
        group.AddPrimitiveArray(triangles);
        if (!_structure.IsDisplayed()) _structure.Display();
    }

    /// <summary>为孤立单点焊斑写入双锥六棱晶三角面片。</summary>
    static void AppendSpotNugget(Graphic3d_ArrayOfTriangles triangles, TrailPoint point)
    {
        var upVec = point.Up.ToVec();
        var center = OffsetPoint(point.Position, upVec, SurfaceOffsetMm);
        var (u, v) = WeldSparkEffect.BuildOrthonormalBasis(upVec);
        using var color = EvaluateAnnealingColor(point.Age);
        var scale = EvaluateRadiusScale(point.Age);
        var topIdx = triangles.AddVertex(OffsetPoint(center, upVec, SpotHalfHeightMm * scale), point.Up, color);
        var botIdx = triangles.AddVertex(OffsetPoint(center, upVec, -SpotHalfHeightMm * scale), point.Up.Reversed(), color);

        Span<int> ring = stackalloc int[RadialSegments];
        for (var k = 0; k < RadialSegments; k++)
        {
            var radial = u.Multiplied(RingAngles[k].Cos).Added(v.Multiplied(RingAngles[k].Sin));
            ring[k] = triangles.AddVertex(OffsetPoint(center, radial, SpotRadiusMm * scale), SafeDir(radial.Added(upVec.Multiplied(0.35)), point.Up), color);
        }
        for (var k = 0; k < RadialSegments; k++)
        {
            var next = (k + 1) % RadialSegments;
            triangles.AddTriangleEdges(topIdx, ring[k], ring[next]);
            triangles.AddTriangleEdges(botIdx, ring[next], ring[k]);
        }
    }

    /// <summary>沿连续焊点序列扫掠六棱柱焊道管及两端锥帽三角面片。</summary>
    static void AppendBeadTube(Graphic3d_ArrayOfTriangles triangles, List<TrailPoint> points)
    {
        var count = points.Count;
        var centers = new Pnt[count];
        var tangents = new Vec[count];
        var ringBase = new int[count * RadialSegments];
        for (var i = 0; i < count; i++) centers[i] = OffsetPoint(points[i].Position, points[i].Up.ToVec(), SurfaceOffsetMm);

        var lastValid = new Vec(1, 0, 0);
        for (var i = 0; i < count; i++)
        {
            Vec raw = i == 0 ? new Vec(centers[0], centers[1]) : i == count - 1 ? new Vec(centers[count - 2], centers[count - 1]) : new Vec(centers[i - 1], centers[i + 1]);
            if (raw.Magnitude() <= 1e-6 && i > 0) raw = new Vec(centers[i - 1], centers[i]);
            if (raw.Magnitude() <= 1e-6 && i + 1 < count) raw = new Vec(centers[i], centers[i + 1]);
            tangents[i] = raw.Magnitude() > 1e-6 ? lastValid = raw.ToDir().ToVec() : lastValid;
        }

        var prevUp = new Vec(0, 0, 1);
        for (var i = 0; i < count; i++)
        {
            var tangent = tangents[i];
            var up = OrthogonalizeUnit(i == 0 ? points[0].Up.ToVec() : prevUp, tangent);
            if (up is null && i > 0) up = OrthogonalizeUnit(points[i].Up.ToVec(), tangent);
            if (up is null) up = OrthogonalizeUnit(Math.Abs(tangent.Z) < 0.9 ? new Vec(0, 0, 1) : new Vec(1, 0, 0), tangent) ?? new Vec(0, 1, 0);
            prevUp = up.Value;
            var side = SafeUnit(tangent.Crossed(prevUp), new Vec(0, 1, 0));

            using var color = EvaluateAnnealingColor(points[i].Age);
            var radius = BeadRadiusMm * EvaluateRadiusScale(points[i].Age);
            for (var k = 0; k < RadialSegments; k++)
            {
                var radial = side.Multiplied(RingAngles[k].Cos).Added(prevUp.Multiplied(RingAngles[k].Sin));
                ringBase[i * RadialSegments + k] = triangles.AddVertex(OffsetPoint(centers[i], radial, radius), SafeDir(radial, Dir.DZ), color);
            }
        }

        const double capLen = BeadRadiusMm * 0.6;
        using var startColor = EvaluateAnnealingColor(points[0].Age);
        var startApex = triangles.AddVertex(OffsetPoint(centers[0], tangents[0], -capLen * EvaluateRadiusScale(points[0].Age)), SafeDir(tangents[0].Reversed(), Dir.DX.Reversed()), startColor);
        using var endColor = EvaluateAnnealingColor(points[count - 1].Age);
        var endApex = triangles.AddVertex(OffsetPoint(centers[count - 1], tangents[count - 1], capLen * EvaluateRadiusScale(points[count - 1].Age)), SafeDir(tangents[count - 1], Dir.DX), endColor);

        for (var i = 0; i < count - 1; i++)
        {
            int rowA = i * RadialSegments, rowB = rowA + RadialSegments;
            for (var k = 0; k < RadialSegments; k++)
            {
                var next = (k + 1) % RadialSegments;
                triangles.AddTriangleEdges(ringBase[rowA + k], ringBase[rowA + next], ringBase[rowB + k]);
                triangles.AddTriangleEdges(ringBase[rowA + next], ringBase[rowB + next], ringBase[rowB + k]);
            }
        }
        var lastRow = (count - 1) * RadialSegments;
        for (var k = 0; k < RadialSegments; k++)
        {
            var next = (k + 1) % RadialSegments;
            triangles.AddTriangleEdges(startApex, ringBase[next], ringBase[k]);
            triangles.AddTriangleEdges(endApex, ringBase[lastRow + k], ringBase[lastRow + next]);
        }
    }

    /// <summary>沿指定方向偏移三维坐标点。</summary>
    static Pnt OffsetPoint(Pnt origin, Vec direction, double distance) => new(origin.X + direction.X * distance, origin.Y + direction.Y * distance, origin.Z + direction.Z * distance);
    /// <summary>将候选向量正交投影到单位轴垂面并归一化。</summary>
    static Vec? OrthogonalizeUnit(Vec candidate, Vec axisUnit) => candidate.Subtracted(axisUnit.Multiplied(candidate.Dot(axisUnit))) is var p && p.Magnitude() > 1e-6 ? p.ToDir().ToVec() : null;
    /// <summary>安全归一化向量，过小时返回回退向量。</summary>
    static Vec SafeUnit(Vec vec, Vec fallback) => vec.Magnitude() > 1e-6 ? vec.ToDir().ToVec() : fallback;
    /// <summary>安全转为方向句柄，过小时返回回退方向。</summary>
    static Dir SafeDir(Vec vec, Dir fallback) => vec.Magnitude() > 1e-6 ? vec.ToDir() : fallback;

    /// <summary>创建带多边形偏移、启用顶点色插值的立体焊道填充面外观。</summary>
    static Graphic3d_AspectFillArea3d CreateBeadAspect()
    {
        var material = new Graphic3d_MaterialAspect(Graphic3d_NameOfMaterial.Plastified);
        material.SetAmbientColor(new Quantity_Color(0.62, 0.62, 0.62, Quantity_TypeOfColor.RGB));
        material.SetDiffuseColor(new Quantity_Color(0.82, 0.82, 0.82, Quantity_TypeOfColor.RGB));
        material.SetSpecularColor(new Quantity_Color(0.68, 0.68, 0.68, Quantity_TypeOfColor.RGB));
        material.SetShininess(0.52f);
        var white = new Quantity_Color(1.0, 1.0, 1.0, Quantity_TypeOfColor.RGB);
        var aspect = new Graphic3d_AspectFillArea3d();
        aspect.SetInteriorStyle(Aspect_InteriorStyle.SOLID);
        aspect.SetInteriorColor(white);
        aspect.SetBackInteriorColor(white);
        aspect.SetFrontMaterial(material);
        aspect.SetBackMaterial(material);
        aspect.SetDrawEdges(false);
        aspect.SetSuppressBackFaces(false);
        aspect.SetShadingModel(Graphic3d_TypeOfShadingModel.DEFAULT);
        aspect.SetPolygonOffsets((int)Aspect_PolygonOffsetMode.Fill, -1.0f, -1.0f);
        return aspect;
    }

    /// <summary>将 sRGB 字节色标转换为线性 RGB 退火关键帧。</summary>
    static (double Time, double R, double G, double B) CreateStop(double time, byte r, byte g, byte b)
    {
        using var color = CadColors.Srgb(r, g, b);
        return (time, color.Red(), color.Green(), color.Blue());
    }

    /// <summary>预计算六棱截面圆周单位余弦与正弦表。</summary>
    static (double Cos, double Sin)[] CreateRingAngles() =>
        Enumerable.Range(0, RadialSegments).Select(k => 2.0 * Math.PI * k / RadialSegments).Select(rad => (Math.Cos(rad), Math.Sin(rad))).ToArray();
}
