using System;
using System.Collections.Generic;
using Macad.Occt;

namespace RobotSimulator.Services;

/// <summary>
/// 激光焦点（TCP + Z 轴 50 mm）处的 3D 立体焊道轨迹与余温冷却效果。
/// 直接通过单一 <see cref="Graphic3d_Structure"/> 与三角面片数组渲染，避免实时 BREP 扫掠与三角化开销。
/// </summary>
internal sealed class WeldTrailEffect : IDisposable
{
    internal const double WeldFocusZ = WeldSparkEffect.WeldFocusZ;
    internal const double MinSampleSpacingMm = 3.0;
    internal const double TeleportThresholdMm = WeldSparkEffect.TeleportThresholdMm;
    internal const double BeadRadiusMm = 3.2;
    internal const double SpotRadiusMm = 4.2;
    internal const double SurfaceOffsetMm = 0.4;
    internal const double CoolingDurationSeconds = 3.2;
    internal const double TrailLifetimeSeconds = 15.0;
    internal const double FadeOutDurationSeconds = 1.5;
    internal const double FadeStartSeconds = TrailLifetimeSeconds - FadeOutDurationSeconds;
    internal const int MaxTotalPoints = 4000;

    const int RadialSegments = 6;
    const double SpotHalfHeightMm = 2.4;

    static readonly (double Time, double R, double G, double B)[] AnnealingStops =
    [
        CreateStop(0.00, 255, 252, 224),
        CreateStop(0.25, 255, 186, 68),
        CreateStop(0.85, 232, 92, 38),
        CreateStop(1.65, 184, 128, 122),
        CreateStop(2.40, 205, 212, 222),
        CreateStop(CoolingDurationSeconds, 234, 239, 246),
    ];

    static readonly (double Cos, double Sin)[] RingAngles = CreateRingAngles();

    readonly Graphic3d_Structure _structure;
    readonly int _effectZLayer;
    readonly Graphic3d_AspectFillArea3d _aspect;
    readonly List<TrailStroke> _strokes = [];

    TrailStroke? _activeStroke;
    Pnt _lastFocus;
    Dir _lastUp = new(0, 0, -1);
    bool _hasFocus;
    bool _hasState;
    bool _enabled;
    bool _welding;
    int _totalPoints;
    bool _hasCoolingPoints;
    bool _disposed;

    /// <summary>单条焊道上的轨迹采样点。</summary>
    internal struct TrailPoint
    {
        public Pnt Position;
        public Dir Up;
        public double Age;
    }

    /// <summary>单次连续出光形成的焊接轨迹段。</summary>
    sealed class TrailStroke
    {
        public List<TrailPoint> Points = [];
    }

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

    /// <summary>是否存在仍在余温冷却渐变中的采样点。</summary>
    public bool HasCoolingPoints => _hasCoolingPoints;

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

        var hadState = _hasState;
        var wasEnabled = _enabled;
        var wasWelding = _welding;
        _hasState = true;
        _enabled = enabled;
        _welding = welding;

        if (!enabled)
        {
            _activeStroke = null;
            if (_structure.IsDisplayed())
                _structure.Erase();
            return;
        }

        if (wasWelding && !welding)
            _activeStroke = null;

        var dirty = false;
        // 首次进入 SetState 仅记录基线状态，避免 MES 未联机预览态在初始位留下孤立焊点。
        if (hadState && !wasWelding && welding && _hasFocus)
        {
            StartNewStroke(_lastFocus, _lastUp);
            dirty = true;
        }
        else if (!wasEnabled && enabled && _totalPoints > 0)
        {
            dirty = true;
        }

        if (dirty)
            RebuildStructure();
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
        if (_enabled && _welding)
        {
            if (distance > TeleportThresholdMm)
            {
                _activeStroke = null;
                StartNewStroke(focus, up);
                _lastFocus = focus;
                _lastUp = up;
                RebuildStructure();
                return;
            }

            if (distance >= MinSampleSpacingMm)
            {
                if (_activeStroke is null)
                {
                    StartNewStroke(_lastFocus, _lastUp);
                }

                AppendPoint(_activeStroke!, focus, up);
                _lastFocus = focus;
                _lastUp = up;
                RebuildStructure();
                return;
            }
        }
        else
        {
            _lastFocus = focus;
            _lastUp = up;
        }
    }

    /// <summary>推进全部焊点的余温退火与固定时长消失计时；仅当可见几何变化时重建网格并请求重绘。</summary>
    public bool Advance(double deltaSeconds)
    {
        if (_disposed || _totalPoints == 0 || deltaSeconds <= 0) return false;

        var anyCooling = false;
        var visualChanged = false;
        var expiredAny = false;
        for (var s = _strokes.Count - 1; s >= 0; s--)
        {
            var stroke = _strokes[s];
            var points = stroke.Points;
            for (var p = points.Count - 1; p >= 0; p--)
            {
                var pt = points[p];
                var prevAge = pt.Age;
                var nextAge = prevAge + deltaSeconds;
                if (nextAge >= TrailLifetimeSeconds)
                {
                    points.RemoveAt(p);
                    expiredAny = true;
                    visualChanged = true;
                    continue;
                }

                pt.Age = nextAge;
                points[p] = pt;
                if (nextAge < CoolingDurationSeconds)
                    anyCooling = true;
                if (prevAge < CoolingDurationSeconds || nextAge > FadeStartSeconds)
                    visualChanged = true;
            }

            if (points.Count == 0)
            {
                if (ReferenceEquals(stroke, _activeStroke))
                    _activeStroke = null;
                _strokes.RemoveAt(s);
            }
        }

        if (expiredAny)
        {
            RecalculateState();
        }
        else
        {
            _hasCoolingPoints = anyCooling;
        }

        if (!_enabled || !visualChanged)
            return false;

        if (_totalPoints == 0)
        {
            _structure.Clear();
            if (_structure.IsDisplayed())
                _structure.Erase();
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
        _structure.Clear();
        if (_structure.IsDisplayed())
            _structure.Erase();
    }

    /// <summary>根据焊点生成后的冷却时长计算线性 RGB 余温退火颜色。</summary>
    internal static Quantity_Color EvaluateAnnealingColor(double ageSeconds)
    {
        if (!double.IsFinite(ageSeconds) || ageSeconds <= AnnealingStops[0].Time)
        {
            var first = AnnealingStops[0];
            return new Quantity_Color(first.R, first.G, first.B, Quantity_TypeOfColor.RGB);
        }

        var last = AnnealingStops[^1];
        if (ageSeconds >= last.Time)
            return new Quantity_Color(last.R, last.G, last.B, Quantity_TypeOfColor.RGB);

        for (var i = 0; i < AnnealingStops.Length - 1; i++)
        {
            var a = AnnealingStops[i];
            var b = AnnealingStops[i + 1];
            if (ageSeconds <= b.Time)
            {
                var span = b.Time - a.Time;
                var t = span > 1e-9 ? Math.Clamp((ageSeconds - a.Time) / span, 0.0, 1.0) : 1.0;
                return new Quantity_Color(
                    a.R + (b.R - a.R) * t,
                    a.G + (b.G - a.G) * t,
                    a.B + (b.B - a.B) * t,
                    Quantity_TypeOfColor.RGB);
            }
        }

        return new Quantity_Color(last.R, last.G, last.B, Quantity_TypeOfColor.RGB);
    }

    /// <summary>按焊点年龄计算末尾收细渐隐的半径缩放比例（平滑降至 0 后移除）。</summary>
    internal static double EvaluateRadiusScale(double ageSeconds)
    {
        if (!double.IsFinite(ageSeconds) || ageSeconds <= FadeStartSeconds)
            return 1.0;
        if (ageSeconds >= TrailLifetimeSeconds)
            return 0.0;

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
        _hasCoolingPoints = false;

        if (_structure.IsDisplayed())
            _structure.Erase();
        _structure.Remove();
    }

    void StartNewStroke(Pnt position, Dir up)
    {
        var stroke = new TrailStroke();
        _strokes.Add(stroke);
        _activeStroke = stroke;
        AppendPoint(stroke, position, up);
    }

    void AppendPoint(TrailStroke stroke, Pnt position, Dir up)
    {
        stroke.Points.Add(new TrailPoint
        {
            Position = position,
            Up = up,
            Age = 0.0,
        });
        _totalPoints++;
        _hasCoolingPoints = true;
        EnforceCapacity();
    }

    void EnforceCapacity()
    {
        while (_totalPoints > MaxTotalPoints && _strokes.Count > 0)
        {
            var oldest = _strokes[0];
            if (ReferenceEquals(oldest, _activeStroke) && _strokes.Count == 1)
            {
                var overflow = _totalPoints - MaxTotalPoints;
                if (overflow > 0 && oldest.Points.Count > 2)
                {
                    var removeCount = Math.Min(overflow, oldest.Points.Count - 2);
                    oldest.Points.RemoveRange(0, removeCount);
                    _totalPoints -= removeCount;
                }
                break;
            }

            _totalPoints -= oldest.Points.Count;
            if (ReferenceEquals(oldest, _activeStroke))
                _activeStroke = null;
            _strokes.RemoveAt(0);
        }

        RecalculateState();
    }

    void RecalculateState()
    {
        var total = 0;
        var cooling = false;
        for (var s = 0; s < _strokes.Count; s++)
        {
            var points = _strokes[s].Points;
            total += points.Count;
            if (!cooling)
            {
                for (var p = 0; p < points.Count; p++)
                {
                    if (points[p].Age < CoolingDurationSeconds)
                    {
                        cooling = true;
                        break;
                    }
                }
            }
        }
        _totalPoints = total;
        _hasCoolingPoints = cooling;
    }

    void RebuildStructure()
    {
        if (_disposed || !_enabled) return;

        var totalVertices = 0;
        var totalIndices = 0;
        for (var s = 0; s < _strokes.Count; s++)
        {
            var n = _strokes[s].Points.Count;
            if (n == 1)
            {
                totalVertices += RadialSegments + 2;
                totalIndices += RadialSegments * 2 * 3;
            }
            else if (n >= 2)
            {
                totalVertices += n * RadialSegments + 2;
                totalIndices += ((n - 1) * RadialSegments * 2 + RadialSegments * 2) * 3;
            }
        }

        if (totalVertices == 0 || totalIndices == 0)
        {
            _structure.Clear();
            if (_structure.IsDisplayed())
                _structure.Erase();
            return;
        }

        var triangles = new Graphic3d_ArrayOfTriangles(
            totalVertices,
            totalIndices,
            theHasVNormals: true,
            theHasVColors: true,
            theHasVTexels: false);

        for (var s = 0; s < _strokes.Count; s++)
        {
            var points = _strokes[s].Points;
            if (points.Count == 1)
                AppendSpotNugget(triangles, points[0]);
            else if (points.Count >= 2)
                AppendBeadTube(triangles, points);
        }

        _structure.Clear();
        _structure.SetInfiniteState(true);
        _structure.SetZLayer(_effectZLayer);
        var group = _structure.NewGroup();
        group.SetGroupPrimitivesAspect(_aspect);
        group.AddPrimitiveArray(triangles);
        if (!_structure.IsDisplayed())
            _structure.Display();
    }

    static void AppendSpotNugget(Graphic3d_ArrayOfTriangles triangles, TrailPoint point)
    {
        var upVec = point.Up.ToVec();
        var center = LiftCenter(point.Position, upVec);
        var (u, v) = BuildOrthonormalBasis(upVec);

        using var color = EvaluateAnnealingColor(point.Age);
        var scale = EvaluateRadiusScale(point.Age);
        var topVertex = OffsetPoint(center, upVec, SpotHalfHeightMm * scale);
        var bottomVertex = OffsetPoint(center, upVec, -SpotHalfHeightMm * scale);

        var topIndex = triangles.AddVertex(topVertex, point.Up, color);
        var bottomIndex = triangles.AddVertex(bottomVertex, point.Up.Reversed(), color);

        Span<int> ringIndices = stackalloc int[RadialSegments];
        for (var k = 0; k < RadialSegments; k++)
        {
            var (cos, sin) = RingAngles[k];
            var radial = u.Multiplied(cos).Added(v.Multiplied(sin));
            var ringPoint = OffsetPoint(center, radial, SpotRadiusMm * scale);
            var normal = SafeDir(radial.Added(upVec.Multiplied(0.35)), point.Up);
            ringIndices[k] = triangles.AddVertex(ringPoint, normal, color);
        }

        for (var k = 0; k < RadialSegments; k++)
        {
            var next = (k + 1) % RadialSegments;
            triangles.AddTriangleEdges(topIndex, ringIndices[k], ringIndices[next]);
            triangles.AddTriangleEdges(bottomIndex, ringIndices[next], ringIndices[k]);
        }
    }

    static void AppendBeadTube(Graphic3d_ArrayOfTriangles triangles, List<TrailPoint> points)
    {
        var count = points.Count;
        var centers = new Pnt[count];
        var tangents = new Vec[count];
        var ringBaseIndices = new int[count * RadialSegments];

        for (var i = 0; i < count; i++)
            centers[i] = LiftCenter(points[i].Position, points[i].Up.ToVec());

        var lastValidTangent = new Vec(1, 0, 0);
        for (var i = 0; i < count; i++)
        {
            Vec raw = i == 0
                ? new Vec(centers[0], centers[1])
                : i == count - 1
                    ? new Vec(centers[count - 2], centers[count - 1])
                    : new Vec(centers[i - 1], centers[i + 1]);

            if (raw.Magnitude() <= 1e-6 && i > 0)
                raw = new Vec(centers[i - 1], centers[i]);
            if (raw.Magnitude() <= 1e-6 && i + 1 < count)
                raw = new Vec(centers[i], centers[i + 1]);

            if (raw.Magnitude() > 1e-6)
            {
                raw = raw.ToDir().ToVec();
                lastValidTangent = raw;
            }
            else
            {
                raw = lastValidTangent;
            }
            tangents[i] = raw;
        }

        var prevUp = new Vec(0, 0, 1);
        for (var i = 0; i < count; i++)
        {
            var tangent = tangents[i];
            var preferredUp = i == 0 ? points[0].Up.ToVec() : prevUp;
            var up = OrthogonalizeUnit(preferredUp, tangent);
            if (up is null && i > 0)
                up = OrthogonalizeUnit(points[i].Up.ToVec(), tangent);
            if (up is null)
            {
                var fallback = Math.Abs(tangent.Z) < 0.9 ? new Vec(0, 0, 1) : new Vec(1, 0, 0);
                up = OrthogonalizeUnit(fallback, tangent) ?? new Vec(0, 1, 0);
            }

            var frameUp = up.Value;
            prevUp = frameUp;
            var side = SafeUnit(tangent.Crossed(frameUp), new Vec(0, 1, 0));

            using var color = EvaluateAnnealingColor(points[i].Age);
            var radius = BeadRadiusMm * EvaluateRadiusScale(points[i].Age);
            var rowOffset = i * RadialSegments;
            for (var k = 0; k < RadialSegments; k++)
            {
                var (cos, sin) = RingAngles[k];
                var radial = side.Multiplied(cos).Added(frameUp.Multiplied(sin));
                var vertex = OffsetPoint(centers[i], radial, radius);
                var normal = SafeDir(radial, Dir.DZ);
                ringBaseIndices[rowOffset + k] = triangles.AddVertex(vertex, normal, color);
            }
        }

        var capLength = BeadRadiusMm * 0.6;
        using var startColor = EvaluateAnnealingColor(points[0].Age);
        var startApex = OffsetPoint(centers[0], tangents[0], -capLength * EvaluateRadiusScale(points[0].Age));
        var startApexIndex = triangles.AddVertex(startApex, SafeDir(tangents[0].Reversed(), Dir.DX.Reversed()), startColor);

        using var endColor = EvaluateAnnealingColor(points[count - 1].Age);
        var endApex = OffsetPoint(centers[count - 1], tangents[count - 1], capLength * EvaluateRadiusScale(points[count - 1].Age));
        var endApexIndex = triangles.AddVertex(endApex, SafeDir(tangents[count - 1], Dir.DX), endColor);

        for (var i = 0; i < count - 1; i++)
        {
            var rowA = i * RadialSegments;
            var rowB = (i + 1) * RadialSegments;
            for (var k = 0; k < RadialSegments; k++)
            {
                var next = (k + 1) % RadialSegments;
                var a0 = ringBaseIndices[rowA + k];
                var a1 = ringBaseIndices[rowA + next];
                var b0 = ringBaseIndices[rowB + k];
                var b1 = ringBaseIndices[rowB + next];
                triangles.AddTriangleEdges(a0, a1, b0);
                triangles.AddTriangleEdges(a1, b1, b0);
            }
        }

        var lastRow = (count - 1) * RadialSegments;
        for (var k = 0; k < RadialSegments; k++)
        {
            var next = (k + 1) % RadialSegments;
            triangles.AddTriangleEdges(startApexIndex, ringBaseIndices[next], ringBaseIndices[k]);
            triangles.AddTriangleEdges(endApexIndex, ringBaseIndices[lastRow + k], ringBaseIndices[lastRow + next]);
        }
    }

    static Pnt LiftCenter(Pnt position, Vec upVec) => OffsetPoint(position, upVec, SurfaceOffsetMm);

    static Pnt OffsetPoint(Pnt origin, Vec direction, double distance) =>
        new(
            origin.X + direction.X * distance,
            origin.Y + direction.Y * distance,
            origin.Z + direction.Z * distance);

    static (Vec U, Vec V) BuildOrthonormalBasis(Vec normalUnit)
    {
        var refVec = Math.Abs(normalUnit.Z) < 0.9 ? new Vec(0, 0, 1) : new Vec(1, 0, 0);
        var u = SafeUnit(refVec.Crossed(normalUnit), new Vec(1, 0, 0));
        var v = SafeUnit(normalUnit.Crossed(u), new Vec(0, 1, 0));
        return (u, v);
    }

    static Vec? OrthogonalizeUnit(Vec candidate, Vec axisUnit)
    {
        var projected = candidate.Subtracted(axisUnit.Multiplied(candidate.Dot(axisUnit)));
        return projected.Magnitude() > 1e-6 ? projected.ToDir().ToVec() : null;
    }

    static Vec SafeUnit(Vec vec, Vec fallback) =>
        vec.Magnitude() > 1e-6 ? vec.ToDir().ToVec() : fallback;

    static Dir SafeDir(Vec vec, Dir fallback) =>
        vec.Magnitude() > 1e-6 ? vec.ToDir() : fallback;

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

    static (double Time, double R, double G, double B) CreateStop(double time, byte r, byte g, byte b)
    {
        using var color = CadColors.Srgb(r, g, b);
        return (time, color.Red(), color.Green(), color.Blue());
    }

    static (double Cos, double Sin)[] CreateRingAngles()
    {
        var angles = new (double, double)[RadialSegments];
        for (var k = 0; k < RadialSegments; k++)
        {
            var rad = 2.0 * Math.PI * k / RadialSegments;
            angles[k] = (Math.Cos(rad), Math.Sin(rad));
        }
        return angles;
    }
}
