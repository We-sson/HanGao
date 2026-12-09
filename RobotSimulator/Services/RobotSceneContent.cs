using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Macad.Occt;
using RobotSimulator.Models;

namespace RobotSimulator.Services;

/// <summary>
/// 三维场景内容：Base/J1～J6、Tool、Work 的 BREP 直接用 AIS 显示对象表示。
/// AIS 没有场景节点树，因此这里显式累积绝对世界变换：
/// 关节世界 = 前置关节旋转连乘，法兰 = 关节世界 × 法兰位姿，Tool 挂法兰，TCP/焊接光挂法兰×TCP。
/// </summary>
internal sealed class RobotSceneContent : IDisposable
{
    const int JointCount = 6;
    // AIS_Trihedron 仅接受显示模式 0（Shaded 由 SetDatumDisplayMode 控制），传 1 会生成空图元。
    const int TrihedronDisplayMode = 0;
    // OCCT Graphic3d_ZLayerId_Topmost (-3)：清空深度后启用深度测试，避免基坐标与法兰轴被机器人或工具遮挡。
    const int TopmostZLayer = -3;
    const double BaseAxisLength = 64.0;
    const double FlangeAxisLength = 48.0;
    const double TcpAxisLength = 64.0;

    readonly AIS_InteractiveContext _context;
    readonly CadModelPart?[] _parts = new CadModelPart?[JointCount + 1];
    readonly AIS_ColoredShape?[] _partDisplays = new AIS_ColoredShape?[JointCount + 1];
    readonly IReadOnlyList<PartColorGroup>?[] _partColorGroups = new IReadOnlyList<PartColorGroup>?[JointCount + 1];
    readonly Trsf[] _partWorlds = new Trsf[JointCount + 1];
    readonly double[] _appliedJointAngles = new double[JointCount];
    bool _hasAppliedJointAngles;

    readonly AIS_Trihedron _baseAxes;
    readonly AIS_Trihedron _flangeAxes;
    readonly AIS_Trihedron _tcpAxes;
    readonly WeldSparkEffect _weldEffect;
    readonly WeldTrailEffect _weldTrail;
    readonly ShadowCatcherEffect _shadowCatcher;
    readonly Graphic3d_Structure _shadowBoundsAnchor;
    readonly Trsf _flangePose;
    readonly double _j23CouplingFactor;
    readonly double _robotBaseReachRadius;
    readonly double _robotBaseReachHeight;

    CadModelPart? _toolPart;
    CadModelPart? _workPart;
    AIS_ColoredShape? _toolDisplay;
    AIS_ColoredShape? _workDisplay;
    IReadOnlyList<PartColorGroup>? _toolColorGroups;
    IReadOnlyList<PartColorGroup>? _workColorGroups;

    IReadOnlyList<RobotJointState>? _joints;
    Trsf _tcpPose = Trsf.Identity;
    Trsf _workPose = Trsf.Identity;
    Trsf _flangeWorld = Trsf.Identity;
    Trsf _tcpWorld = Trsf.Identity;

    bool _realisticAppearance;
    bool _baseAxesVisible = true;
    bool _flangeAxesVisible = true;
    bool _tcpAxesVisible = true;
    double _unitsPerPixel = 1.0;
    double _appliedAxisScale = double.NaN;
    bool _disposed;

    /// <summary>单个颜色槽位对应的面复合体及原始 sRGB 颜色字节。</summary>
    internal readonly record struct PartColorGroup(TopoDS_Compound Compound, byte R, byte G, byte B);

    /// <summary>创建并展示机器人七个连杆、三组参考坐标轴与焊接光对象。</summary>
    RobotSceneContent(
        AIS_InteractiveContext context,
        IReadOnlyList<CadModelPart> parts,
        RobotConfiguration configuration,
        bool realisticAppearance = false)
    {
        _context = context;
        _realisticAppearance = realisticAppearance;
        _j23CouplingFactor = configuration.J23CouplingFactor;
        var origin = configuration.FlangeOrigin;
        var orientation = configuration.FlangeOrientation;
        _flangePose = PoseTransform(new PoseConfiguration
        {
            X = origin.X,
            Y = origin.Y,
            Z = origin.Z,
            A = orientation.A,
            B = orientation.B,
            C = orientation.C
        });

        for (var i = 0; i < _parts.Length && i < parts.Count; i++) _parts[i] = parts[i];

        for (var i = 0; i < _parts.Length; i++)
        {
            if (_parts[i] is null) continue;
            (_partDisplays[i], _partColorGroups[i]) = CreatePartDisplay(_parts[i]!, isRobotBody: true, _realisticAppearance);
            _context.Display(_partDisplays[i]!, 1, -1, false);
        }

        _baseAxes = CreateAxes(BaseAxisLength, _realisticAppearance);
        _flangeAxes = CreateAxes(FlangeAxisLength, _realisticAppearance);
        _tcpAxes = CreateAxes(TcpAxisLength, _realisticAppearance);
        _weldEffect = new WeldSparkEffect(_context);
        _weldEffect.SetRealisticAppearance(_realisticAppearance);
        _weldTrail = new WeldTrailEffect(_context);
        _shadowCatcher = new ShadowCatcherEffect(_context);
        _shadowCatcher.SetVisible(_realisticAppearance);
        _shadowBoundsAnchor = new Graphic3d_Structure(_context.CurrentViewer().StructureManager());
        (_robotBaseReachRadius, _robotBaseReachHeight) = ComputeRobotReachProfile(configuration, _parts);

        DisplayAxes(_baseAxes);
        DisplayAxes(_flangeAxes);
        DisplayAxes(_tcpAxes);

        ApplyTransforms();
        UpdateShadowBoundsAnchor();
        UpdateShadowCatcher();
    }

    /// <summary>后台线程：读取 Base + J1～J6 的 .cad 显示缓存。</summary>
    internal static IReadOnlyList<CadModelPart> LoadParts(
        RobotConfiguration configuration,
        string modelId,
        IProgress<RobotLoadProgress>? progress)
    {
        var files = new string[JointCount + 1];
        files[0] = configuration.BaseFile;
        for (var i = 0; i < JointCount; i++) files[i + 1] = configuration.Joints[i].ModelFile;

        var parts = new CadModelPart[files.Length];
        var completed = 0;
        var sync = new object();
        // 限制模型解码并发并降为 BelowNormal，让出 CPU 给实机通信线程。
        var maxParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 2);
        Parallel.For(0, files.Length, new ParallelOptions { MaxDegreeOfParallelism = maxParallelism }, index =>
        {
            var currentThread = Thread.CurrentThread;
            var originalPriority = currentThread.Priority;
            try
            {
                currentThread.Priority = ThreadPriority.BelowNormal;
            }
            catch (Exception)
            {
                // 宿主环境不允许调整线程优先级时保持默认优先级。
            }

            try
            {
                using var source = ModelResources.OpenRobot(modelId, files[index]);
                var name = index == 0 ? "Base" : configuration.Joints[index - 1].Name;
                var part = CadModelPart.Load(name, source);
                parts[index] = part;
                lock (sync)
                {
                    completed++;
                    progress?.Report(new RobotLoadProgress(completed, files.Length, part.LoadMessage));
                }
            }
            finally
            {
                try { currentThread.Priority = originalPriority; }
                catch (Exception) { }
            }
        });
        return parts;
    }

    /// <summary>UI 线程：把已解析的部件包成 AIS 显示对象。</summary>
    internal static RobotSceneContent Create(
        AIS_InteractiveContext context,
        IReadOnlyList<CadModelPart> parts,
        RobotConfiguration configuration,
        bool realisticAppearance = false)
    {
        if (parts.Count != JointCount + 1)
            throw new ArgumentException("机器人模型需要 Base + J1～J6 共 7 个部件。", nameof(parts));
        return new RobotSceneContent(context, parts, configuration, realisticAppearance);
    }

    /// <summary>更新关节状态集合并按变化连杆执行增量矩阵变换。</summary>
    internal void SetJoints(IReadOnlyList<RobotJointState> joints)
    {
        _joints = joints;
        ApplyJointTransforms();
    }

    /// <summary>替换末端工具模型并同步到当前法兰世界位姿。</summary>
    internal void ReplaceTool(CadModelPart part)
    {
        ReplaceAttachment(ref _toolPart, ref _toolDisplay, ref _toolColorGroups, part, _flangeWorld);
        UpdateShadowBoundsAnchor();
    }

    /// <summary>替换工装模型并同步到当前工装基坐标位姿。</summary>
    internal void ReplaceWork(CadModelPart part)
    {
        ReplaceAttachment(ref _workPart, ref _workDisplay, ref _workColorGroups, part, _workPose);
        UpdateShadowBoundsAnchor();
        UpdateShadowCatcher();
    }

    /// <summary>Tool 与 Work 共用的场景部件替换辅助方法，先注销旧图元再挂接新部件。</summary>
    void ReplaceAttachment(
        ref CadModelPart? partSlot,
        ref AIS_ColoredShape? displaySlot,
        ref IReadOnlyList<PartColorGroup>? colorGroupSlot,
        CadModelPart part,
        Trsf initialTransform)
    {
        if (displaySlot is not null) _context.Remove(displaySlot, false);
        partSlot = part;
        (displaySlot, colorGroupSlot) = CreatePartDisplay(part, isRobotBody: false, _realisticAppearance);
        _context.Display(displaySlot, 1, -1, false);
        displaySlot.SetLocalTransformation(initialTransform);
    }

    /// <summary>换机器人时把 Tool/Work 及其位姿移交到新场景，旧场景只负责移除自己的显示对象。</summary>
    internal void AdoptAttachmentsTo(RobotSceneContent target)
    {
        if (_toolPart is not null)
        {
            target._toolPart = _toolPart;
            _toolPart = null;
        }
        target._tcpPose = _tcpPose;

        if (_workPart is not null)
        {
            target._workPart = _workPart;
            _workPart = null;
        }
        target._workPose = _workPose;

        target.CreateAttachments();
    }

    /// <summary>接收继承来的 Tool 与 Work 部件时创建对应的三维显示对象并刷新全部变换。</summary>
    void CreateAttachments()
    {
        if (_toolPart is not null && _toolDisplay is null)
        {
            (_toolDisplay, _toolColorGroups) = CreatePartDisplay(_toolPart, isRobotBody: false, _realisticAppearance);
            _context.Display(_toolDisplay, 1, -1, false);
        }
        if (_workPart is not null && _workDisplay is null)
        {
            (_workDisplay, _workColorGroups) = CreatePartDisplay(_workPart, isRobotBody: false, _realisticAppearance);
            _context.Display(_workDisplay, 1, -1, false);
        }
        ApplyTransforms();
        UpdateShadowBoundsAnchor();
        UpdateShadowCatcher();
    }

    /// <summary>在写实机械（PBR 无边线）与经典 CAD（缎面带边线）外观之间原地切换，不重载几何模型。</summary>
    internal void SetRealisticAppearance(bool realistic)
    {
        if (_disposed || _realisticAppearance == realistic) return;
        _realisticAppearance = realistic;

        for (var i = 0; i < _partDisplays.Length; i++)
        {
            if (_parts[i] is { } part && _partDisplays[i] is { } display && _partColorGroups[i] is { } groups)
            {
                ApplyPartAppearance(display, part, groups, isRobotBody: true, realistic);
                _context.Redisplay(display, false);
            }
        }

        if (_toolPart is not null && _toolDisplay is not null && _toolColorGroups is not null)
        {
            ApplyPartAppearance(_toolDisplay, _toolPart, _toolColorGroups, isRobotBody: false, realistic);
            _context.Redisplay(_toolDisplay, false);
        }

        if (_workPart is not null && _workDisplay is not null && _workColorGroups is not null)
        {
            ApplyPartAppearance(_workDisplay, _workPart, _workColorGroups, isRobotBody: false, realistic);
            _context.Redisplay(_workDisplay, false);
        }

        _weldEffect.SetRealisticAppearance(realistic);
        _shadowCatcher.SetVisible(realistic);
        ApplyAxesAppearance(_baseAxes, realistic);
        ApplyAxesAppearance(_flangeAxes, realistic);
        ApplyAxesAppearance(_tcpAxes, realistic);
        RefreshAxesPresentation(_baseAxes, _baseAxesVisible);
        RefreshAxesPresentation(_flangeAxes, _flangeAxesVisible);
        RefreshAxesPresentation(_tcpAxes, _tcpAxesVisible);
        UpdateShadowBoundsAnchor();
        UpdateShadowCatcher();
    }

    /// <summary>设置工具中心点（TCP）相对法兰的局部偏移并更新坐标变换。</summary>
    internal void SetToolTcp(PoseConfiguration pose)
    {
        _tcpPose = PoseTransform(pose);
        ApplyTransforms();
        UpdateShadowBoundsAnchor();
    }

    /// <summary>设置工装相对机器人基座系的整体位姿并更新坐标变换。</summary>
    internal void SetWorkPose(PoseConfiguration pose)
    {
        _workPose = PoseTransform(pose);
        ApplyTransforms();
        UpdateShadowBoundsAnchor();
        UpdateShadowCatcher();
    }

    /// <summary>分别控制基座、法兰与 TCP 三组参考坐标轴的显示状态。</summary>
    internal void SetCoordinateVisibility(bool baseAxes, bool flangeAxes, bool tcpAxes)
    {
        SetAxisVisible(_baseAxes, ref _baseAxesVisible, baseAxes);
        SetAxisVisible(_flangeAxes, ref _flangeAxesVisible, flangeAxes);
        SetAxisVisible(_tcpAxes, ref _tcpAxesVisible, tcpAxes);
    }

    /// <summary>当前末端焊接电弧与火星是否可见。</summary>
    internal bool IsWeldVisible => _weldEffect.IsVisible;

    /// <summary>当前是否存在尚未到达固定消失时间的立体焊道。</summary>
    internal bool IsWeldTrailAnimating => _weldTrail.HasActivePoints;

    /// <summary>控制末端焊接光束与飞溅火星三维对象的显隐状态。</summary>
    internal void SetWeldBeamVisible(bool visible)
    {
        _weldEffect.SetVisible(visible);
    }

    /// <summary>同步立体焊道显示开关与实时出光状态。</summary>
    internal void SetWeldTrailState(bool visible, bool welding)
    {
        _weldTrail.SetState(visible, welding);
    }

    /// <summary>清空当前焊接痕迹。</summary>
    internal void ClearWeldTrail()
    {
        _weldTrail.Clear();
    }

    /// <summary>按时间步推进电弧闪烁、飞溅火星轨迹与焊道余温退火/计时消失，返回是否需要重绘场景。</summary>
    internal bool AdvanceWeldEffect(double deltaSeconds)
    {
        var changed = false;
        if (_weldEffect.IsVisible)
        {
            _weldEffect.Advance(deltaSeconds);
            changed = true;
        }
        if (_weldTrail.HasActivePoints && _weldTrail.Advance(deltaSeconds))
        {
            changed = true;
        }
        return changed;
    }

    /// <summary>按当前视口像素比例更新坐标轴矢量的屏幕尺寸。</summary>
    internal void UpdateCoordinateScale(double unitsPerPixel)
    {
        if (!double.IsFinite(unitsPerPixel) || unitsPerPixel <= 0) return;
        _unitsPerPixel = unitsPerPixel;
        ApplyAxisScale();
    }

    /// <summary>模型包围盒（不含坐标轴与焊接光），用于相机适配。</summary>
    internal Bnd_Box GetModelBounds()
    {
        var box = new Bnd_Box();
        ForEachModelPart((bounds, world) => AddWorldCorners(bounds, world, box.Add));
        return box;
    }

    /// <summary>收集各有效模型部件的 8 个世界空间包围盒角点（不含坐标轴与焊接光），避免跨部件合并引入空白角点。</summary>
    internal IReadOnlyList<Pnt> GetModelCorners()
    {
        var corners = new List<Pnt>(9 * 8);
        ForEachModelPart((bounds, world) => AddWorldCorners(bounds, world, corners.Add));
        return corners;
    }

    /// <summary>遍历当前已加载的机器人连杆、工具与工装局部包围盒及其世界矩阵。</summary>
    void ForEachModelPart(Action<Bnd_Box, Trsf> visitor)
    {
        for (var i = 0; i < _parts.Length; i++)
        {
            if (_parts[i] is not null) visitor(_parts[i]!.Bounds, _partWorlds[i]);
        }
        if (_toolPart is not null) visitor(_toolPart.Bounds, _flangeWorld);
        if (_workPart is not null) visitor(_workPart.Bounds, _workPose);
    }

    /// <summary>全量更新全部件及固定场景元素变换（加载、换工具、换工装时调用）。</summary>
    void ApplyTransforms()
    {
        UpdateWorlds();
        for (var i = 0; i < _partDisplays.Length; i++)
            _partDisplays[i]?.SetLocalTransformation(_partWorlds[i]);

        _baseAxes.SetLocalTransformation(Trsf.Identity);
        ApplyEndEffectorTransforms();
        _workDisplay?.SetLocalTransformation(_workPose);
        ApplyAxisScale();
        RecordAppliedJointAngles();
    }

    /// <summary>关节运动增量更新：只刷新角度发生变化及其下游连杆与末端附件，跳过底座、静态坐标和工装。</summary>
    void ApplyJointTransforms()
    {
        if (!_hasAppliedJointAngles || _joints is not { Count: >= JointCount })
        {
            ApplyTransforms();
            return;
        }

        var firstChanged = JointCount;
        for (var i = 0; i < JointCount; i++)
        {
            if (_joints[i].Angle != _appliedJointAngles[i])
            {
                firstChanged = i;
                break;
            }
        }

        if (firstChanged >= JointCount) return;

        UpdateWorlds();
        for (var i = firstChanged; i < JointCount; i++)
            _partDisplays[i + 1]?.SetLocalTransformation(_partWorlds[i + 1]);

        ApplyEndEffectorTransforms();
        RecordAppliedJointAngles();
    }

    /// <summary>同步法兰坐标、TCP 坐标、焊接光与末端工具模型到最新世界矩阵。</summary>
    void ApplyEndEffectorTransforms()
    {
        _flangeAxes.SetLocalTransformation(_flangeWorld);
        _tcpAxes.SetLocalTransformation(_tcpWorld);
        _weldEffect.UpdateTcpWorld(_tcpWorld);
        _weldTrail.UpdateTcpWorld(_tcpWorld);
        _toolDisplay?.SetLocalTransformation(_flangeWorld);
    }

    /// <summary>缓存最近一次写入三维图元的六轴角度，供下次增量差分比较。</summary>
    void RecordAppliedJointAngles()
    {
        if (_joints is not { Count: >= JointCount })
        {
            _hasAppliedJointAngles = false;
            return;
        }

        for (var i = 0; i < JointCount; i++)
            _appliedJointAngles[i] = _joints[i].Angle;
        _hasAppliedJointAngles = true;
    }

    /// <summary>沿运动链累乘六轴旋转矩阵，计算全部连杆、法兰与 TCP 的世界变换。</summary>
    void UpdateWorlds()
    {
        var jointWorld = Trsf.Identity;
        _partWorlds[0] = Trsf.Identity;
        for (var i = 0; i < JointCount; i++)
        {
            if (_joints is { Count: >= JointCount })
            {
                var extraAngle = i == 2 && _j23CouplingFactor != 0
                    ? _j23CouplingFactor * (_joints[1].Angle - _joints[1].ModelReferenceAngle)
                    : 0.0;
                jointWorld = jointWorld.Multiplied(JointTransform(_joints[i], extraAngle));
            }
            _partWorlds[i + 1] = jointWorld;
        }
        _flangeWorld = jointWorld.Multiplied(_flangePose);
        _tcpWorld = _flangeWorld.Multiplied(_tcpPose);
    }

    /// <summary>按视口像素尺度更新三组坐标轴大小并刷新显示。</summary>
    void ApplyAxisScale()
    {
        var scale = _unitsPerPixel;
        if (!double.IsFinite(scale) || scale <= 0) scale = 1.0;
        if (Math.Abs(scale - _appliedAxisScale) < 1e-12) return;
        _appliedAxisScale = scale;
        _baseAxes.SetSize(BaseAxisLength * scale);
        _flangeAxes.SetSize(FlangeAxisLength * scale);
        _tcpAxes.SetSize(TcpAxisLength * scale);
        if (_baseAxesVisible) _context.Redisplay(_baseAxes, false);
        if (_flangeAxesVisible) _context.Redisplay(_flangeAxes, false);
        if (_tcpAxesVisible) _context.Redisplay(_tcpAxes, false);
    }

    /// <summary>在顶层 Z-Layer 以模式 0 初次显示参考坐标轴图元。</summary>
    void DisplayAxes(AIS_Trihedron axes)
    {
        _context.Display(axes, TrihedronDisplayMode, -1, false);
        _context.SetZLayer(axes, TopmostZLayer);
    }

    /// <summary>统一按目标显隐状态展示或隐藏坐标轴交互对象；AIS_Trihedron 仅接受显示模式 0。</summary>
    void SetAxisVisible(AIS_Trihedron axes, ref bool state, bool visible)
    {
        if (state == visible) return;
        state = visible;
        if (visible) _context.Display(axes, TrihedronDisplayMode, -1, false);
        else _context.Erase(axes, false);
    }

    /// <summary>将部件局部有限包围盒的八个顶点变换到世界空间并传递给接收方。</summary>
    static void AddWorldCorners(Bnd_Box source, Trsf world, Action<Pnt> onCorner)
    {
        if (source.IsVoid() || source.IsOpen()) return;
        var min = source.CornerMin();
        var max = source.CornerMax();
        for (var ix = 0; ix < 2; ix++)
        for (var iy = 0; iy < 2; iy++)
        for (var iz = 0; iz < 2; iz++)
        {
            var point = new Pnt(ix == 0 ? min.X : max.X, iy == 0 ? min.Y : max.Y, iz == 0 ? min.Z : max.Z);
            onCorner(point.Transformed(world));
        }
    }

    /// <summary>构造保留逐面原色并具备细腻缎面高光的工业 CAD 材质，避免默认 Plastified 零高光发灰。</summary>
    internal static Graphic3d_MaterialAspect CreatePartMaterial()
    {
        var material = new Graphic3d_MaterialAspect(Graphic3d_NameOfMaterial.Plastified);
        material.SetAmbientColor(new Quantity_Color(0.24, 0.24, 0.24, Quantity_TypeOfColor.RGB));
        material.SetDiffuseColor(new Quantity_Color(0.80, 0.80, 0.80, Quantity_TypeOfColor.RGB));
        material.SetSpecularColor(new Quantity_Color(0.36, 0.36, 0.36, Quantity_TypeOfColor.RGB));
        material.SetShininess(0.32f);
        return material;
    }

    /// <summary>为单个 CAD 部件构造着色显示对象并缓存按颜色槽位聚合的面复合体。</summary>
    static (AIS_ColoredShape Display, IReadOnlyList<PartColorGroup> Groups) CreatePartDisplay(
        CadModelPart part,
        bool isRobotBody,
        bool realisticAppearance)
    {
        var faces = new TopTools_IndexedMapOfShape();
        TopExp.MapShapes(part.Package.Shape, TopAbs_ShapeEnum.FACE, faces);

        var display = new AIS_ColoredShape(part.Package.Shape);
        display.SetColor(CadColors.Srgb(255, 255, 255));

        var builder = new BRep_Builder();
        var slotCompounds = new Dictionary<int, TopoDS_Compound>();
        var faceCount = Math.Min(faces.Size(), part.Package.FaceCount);
        for (var face = 1; face <= faceCount; face++)
        {
            var slot = part.Package.ColorSlot(face);
            if (!slotCompounds.TryGetValue(slot, out var compound))
            {
                compound = new TopoDS_Compound();
                builder.MakeCompound(compound);
                slotCompounds[slot] = compound;
            }
            builder.Add(compound, faces.FindKey(face));
        }

        var groups = new List<PartColorGroup>(slotCompounds.Count);
        foreach (var pair in slotCompounds)
        {
            var (r, g, b) = part.Package.PaletteSrgb(pair.Key);
            groups.Add(new PartColorGroup(pair.Value, r, g, b));
        }

        ApplyPartAppearance(display, part, groups, isRobotBody, realisticAppearance);
        return (display, groups);
    }

    /// <summary>按当前外观模式为部件应用经典 CAD 材质边线或写实分材质 PBR + 3D 体素缝隙 AO 纹理。</summary>
    static void ApplyPartAppearance(
        AIS_ColoredShape display,
        CadModelPart part,
        IReadOnlyList<PartColorGroup> groups,
        bool isRobotBody,
        bool realisticAppearance)
    {
        // 先清空旧子面自定义 Drawer，避免写实模式创建的独立 ShadingAspect 与纹理在切回 CAD 档后残留覆盖材质。
        display.ClearCustomAspects();

        if (!realisticAppearance)
        {
            var boundary = new Prs3d_LineAspect(CadColors.Srgb(41, 45, 51), Aspect_TypeOfLine.SOLID, 1.0);
            display.SetMaterial(CreatePartMaterial());
            display.Attributes().SetFaceBoundaryAspect(boundary);
            display.Attributes().SetFaceBoundaryDraw(true);

            for (var i = 0; i < groups.Count; i++)
            {
                var group = groups[i];
                display.SetCustomColor(group.Compound, CadColors.Srgb(group.R, group.G, group.B));
                var drawer = display.CustomAspects(group.Compound);
                drawer.SetFaceBoundaryAspect(boundary);
                drawer.SetFaceBoundaryDraw(true);
            }
            return;
        }

        display.SetMaterial(RealisticRenderStyle.CreateBasePbrMaterial());
        display.Attributes().SetFaceBoundaryDraw(false);
        var aoTexture = part.Package.AoVolume?.CreateTexture() ?? RealisticRenderStyle.CreateFallbackAoTexture();

        for (var i = 0; i < groups.Count; i++)
        {
            var group = groups[i];
            var (material, color, surfaceKind) = RealisticRenderStyle.CreatePartGroupMaterial(
                group.R,
                group.G,
                group.B,
                isRobotBody);
            display.SetCustomColor(group.Compound, color);
            var drawer = display.CustomAspects(group.Compound);
            drawer.SetFaceBoundaryDraw(false);
            drawer.SetupOwnShadingAspect();
            drawer.SetOwnMaterial();
            drawer.ShadingAspect().SetMaterial(material);
            drawer.ShadingAspect().SetColor(color);
            var aspect = drawer.ShadingAspect().Aspect();
            var shader = RealisticRenderStyle.GetMaterialShaderProgram(surfaceKind);
            // 仅把分材质 PBR 着色器与 3D 烘焙 AO 纹理挂到子面 CustomAspects，保证 ClearCustomAspects() 原地剥离且零残留。
            if (shader.IsDone())
                aspect.SetShaderProgram(shader);
            aspect.SetTextureMap(aoTexture);
            aspect.SetTextureMapOn();
        }
    }

    /// <summary>
    /// 估算机器人在全行程水平摆动与抬升姿态下的静态圆柱包容半径与高度，用于锁定写实阴影视锥。
    /// </summary>
    static (double ReachRadius, double ReachHeight) ComputeRobotReachProfile(
        RobotConfiguration configuration,
        CadModelPart?[] parts)
    {
        var maxPartRadius = 0.0;
        var maxPartZ = 0.0;
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            if (part is null || part.Bounds.IsVoid() || part.Bounds.IsOpen()) continue;
            var min = part.Bounds.CornerMin();
            var max = part.Bounds.CornerMax();
            var cornerRadius = Math.Max(
                double.Hypot(Math.Max(Math.Abs(min.X), Math.Abs(max.X)), Math.Max(Math.Abs(min.Y), Math.Abs(max.Y))),
                1.0);
            if (cornerRadius > maxPartRadius) maxPartRadius = cornerRadius;
            if (max.Z > maxPartZ) maxPartZ = max.Z;
        }

        var flange = configuration.FlangeOrigin;
        var flangeRadius = double.Hypot(flange.X, flange.Y);
        var reachRadius = Math.Max(maxPartRadius * 1.45, Math.Max(flangeRadius * 1.65, 1100.0));
        var reachHeight = Math.Max(maxPartZ * 1.38, Math.Max(flange.Z * 1.40, 1600.0));
        return (reachRadius, reachHeight);
    }

    /// <summary>计算融合机器人工作包络、工具跨度与当前工装包络的静态世界空间阴影锚点包围盒。</summary>
    (double MinX, double MinY, double MinZ, double MaxX, double MaxY, double MaxZ) ComputeShadowEnvelope()
    {
        var toolSpan = 0.0;
        if (_toolPart is not null && !_toolPart.Bounds.IsVoid() && !_toolPart.Bounds.IsOpen())
        {
            var tMin = _toolPart.Bounds.CornerMin();
            var tMax = _toolPart.Bounds.CornerMax();
            toolSpan = tMin.Distance(tMax);
        }

        var reachR = _robotBaseReachRadius + toolSpan;
        var minX = -reachR;
        var minY = -reachR;
        var minZ = 0.0;
        var maxX = reachR;
        var maxY = reachR;
        var maxZ = _robotBaseReachHeight + toolSpan;

        var bounds = GetModelBounds();
        if (!bounds.IsVoid() && !bounds.IsOpen())
        {
            var bMin = bounds.CornerMin();
            var bMax = bounds.CornerMax();
            minX = Math.Min(minX, bMin.X);
            minY = Math.Min(minY, bMin.Y);
            minZ = Math.Min(minZ, bMin.Z);
            maxX = Math.Max(maxX, bMax.X);
            maxY = Math.Max(maxY, bMax.Y);
            maxZ = Math.Max(maxZ, bMax.Z);
        }

        return (minX, minY, minZ, maxX, maxY, maxZ);
    }

    /// <summary>
    /// 在写实机械档挂载仅含包围盒的空图形结构锁定方向阴影正交视锥，避免六轴运动或火星飞溅引起静物阴影抖动。
    /// </summary>
    void UpdateShadowBoundsAnchor()
    {
        if (_disposed) return;

        _shadowBoundsAnchor.Clear();
        if (!_realisticAppearance)
        {
            if (_shadowBoundsAnchor.IsDisplayed())
                _shadowBoundsAnchor.Erase();
            return;
        }

        var (minX, minY, minZ, maxX, maxY, maxZ) = ComputeShadowEnvelope();
        var group = _shadowBoundsAnchor.NewGroup();
        group.SetMinMaxValues(minX, minY, minZ, maxX, maxY, maxZ);
        if (!_shadowBoundsAnchor.IsDisplayed())
            _shadowBoundsAnchor.Display();
    }

    /// <summary>按静态底座与当前工装的世界底面范围刷新写实档透明纯接影地面，不受六轴摆动影响。</summary>
    void UpdateShadowCatcher()
    {
        if (_disposed) return;

        var minX = double.PositiveInfinity;
        var minY = double.PositiveInfinity;
        var minZ = double.PositiveInfinity;
        var maxX = double.NegativeInfinity;
        var maxY = double.NegativeInfinity;
        var hasStaticPart = false;

        void Accumulate(Bnd_Box bounds, Trsf world)
        {
            AddWorldCorners(bounds, world, corner =>
            {
                hasStaticPart = true;
                if (corner.X < minX) minX = corner.X;
                if (corner.Y < minY) minY = corner.Y;
                if (corner.Z < minZ) minZ = corner.Z;
                if (corner.X > maxX) maxX = corner.X;
                if (corner.Y > maxY) maxY = corner.Y;
            });
        }

        if (_parts[0] is not null)
            Accumulate(_parts[0]!.Bounds, _partWorlds[0]);
        if (_workPart is not null)
            Accumulate(_workPart.Bounds, _workPose);

        if (hasStaticPart)
            _shadowCatcher.UpdateFootprint(minX, minY, maxX, maxY, minZ);
        else
            _shadowCatcher.UpdateFootprint(0, 0, 0, 0, 0);
    }

    /// <summary>同步单组坐标轴的显示呈现；已显示时原地重绘，隐藏时标记失效以便下次开启即采用最新着色模式。</summary>
    void RefreshAxesPresentation(AIS_Trihedron axes, bool visible)
    {
        if (visible)
            _context.Redisplay(axes, false);
        else
            axes.SetToUpdate(TrihedronDisplayMode);
    }

    /// <summary>构造红/绿/蓝正交 XYZ 参考坐标轴图元。</summary>
    static AIS_Trihedron CreateAxes(double size, bool realisticAppearance)
    {
        var trihedron = new AIS_Trihedron(new Geom_Axis2Placement(Pnt.Origin, new Dir(0, 0, 1), new Dir(1, 0, 0)));
        trihedron.SetDatumDisplayMode(Prs3d_DatumMode.Shaded);
        trihedron.SetDrawArrows(true);
        trihedron.Attributes().DatumAspect().SetDrawLabels(false);
        trihedron.SetSize(size);
        var xColor = CadColors.Srgb(255, 26, 26);
        var yColor = CadColors.Srgb(26, 204, 26);
        var zColor = CadColors.Srgb(31, 107, 255);
        trihedron.SetXAxisColor(xColor);
        trihedron.SetYAxisColor(yColor);
        trihedron.SetAxisColor(zColor);
        trihedron.SetArrowColor(Prs3d_DatumParts.XAxis, xColor);
        trihedron.SetArrowColor(Prs3d_DatumParts.YAxis, yColor);
        trihedron.SetArrowColor(Prs3d_DatumParts.ZAxis, zColor);
        trihedron.SetOriginColor(CadColors.Srgb(230, 230, 230));
        ApplyAxesAppearance(trihedron, realisticAppearance);
        return trihedron;
    }

    /// <summary>
    /// 在写实 PBR 阴影档位将三组指示坐标轴切换为无阴影自发光（Unlit），
    /// 避免细圆柱箭头被机器人阴影压黑或在掠射方向产生阴影贴图横条；切回经典档后恢复默认着色。
    /// </summary>
    static void ApplyAxesAppearance(AIS_Trihedron trihedron, bool realisticAppearance)
    {
        var datumAspect = trihedron.Attributes().DatumAspect();
        var shadingModel = realisticAppearance
            ? Graphic3d_TypeOfShadingModel.Unlit
            : Graphic3d_TypeOfShadingModel.DEFAULT;

        Prs3d_DatumParts[] parts =
        [
            Prs3d_DatumParts.XAxis,
            Prs3d_DatumParts.YAxis,
            Prs3d_DatumParts.ZAxis,
            Prs3d_DatumAspect.ArrowPartForAxis(Prs3d_DatumParts.XAxis),
            Prs3d_DatumAspect.ArrowPartForAxis(Prs3d_DatumParts.YAxis),
            Prs3d_DatumAspect.ArrowPartForAxis(Prs3d_DatumParts.ZAxis),
            Prs3d_DatumParts.Origin,
        ];

        for (var i = 0; i < parts.Length; i++)
        {
            var aspect = datumAspect.ShadingAspect(parts[i])?.Aspect();
            if (aspect is null) continue;
            aspect.SetShadingModel(shadingModel);
            aspect.SetDrawEdges(false);
        }
    }

    /// <summary>关节旋转变换：绕轴心旋转 (当前角 - 模型参考角)。</summary>
    internal static Trsf JointTransform(RobotJointState joint) => JointTransform(joint, 0.0);

    /// <summary>关节旋转变换：绕轴心旋转 (当前角 - 模型参考角 + 联动补偿角)。</summary>
    internal static Trsf JointTransform(RobotJointState joint, double extraAngleDegrees)
    {
        var lengthSquared = joint.AxisDirectionX * joint.AxisDirectionX
                            + joint.AxisDirectionY * joint.AxisDirectionY
                            + joint.AxisDirectionZ * joint.AxisDirectionZ;
        if (lengthSquared < 1e-18) return Trsf.Identity;

        var origin = new Pnt(joint.AxisOriginX, joint.AxisOriginY, joint.AxisOriginZ);
        var direction = new Dir(joint.AxisDirectionX, joint.AxisDirectionY, joint.AxisDirectionZ);
        var angle = (joint.Angle - joint.ModelReferenceAngle + extraAngleDegrees) * Math.PI / 180.0;
        return new Trsf(new Ax1(origin, direction), angle);
    }

    /// <summary>姿态变换：与迁移前一致，世界变换 = Rz(A) × Ry(B) × Rx(C) + 平移。</summary>
    internal static Trsf PoseTransform(PoseConfiguration pose)
    {
        var rz = new Trsf(new Ax1(Pnt.Origin, new Dir(0, 0, 1)), pose.A * Math.PI / 180.0);
        var ry = new Trsf(new Ax1(Pnt.Origin, new Dir(0, 1, 0)), pose.B * Math.PI / 180.0);
        var rx = new Trsf(new Ax1(Pnt.Origin, new Dir(1, 0, 0)), pose.C * Math.PI / 180.0);
        var rotation = rz.Multiplied(ry).Multiplied(rx);
        rotation.SetTranslationPart(new Vec(pose.X, pose.Y, pose.Z));
        return rotation;
    }

    /// <summary>从交互上下文移除当前场景注册的全部连杆、附件与坐标轴图元。</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        foreach (var display in _partDisplays)
            if (display is not null) _context.Remove(display, false);
        if (_toolDisplay is not null) _context.Remove(_toolDisplay, false);
        if (_workDisplay is not null) _context.Remove(_workDisplay, false);
        _context.Remove(_baseAxes, false);
        _context.Remove(_flangeAxes, false);
        _context.Remove(_tcpAxes, false);
        if (_shadowBoundsAnchor.IsDisplayed())
            _shadowBoundsAnchor.Erase();
        _shadowBoundsAnchor.Remove();
        _shadowCatcher.Dispose();
        _weldEffect.Dispose();
        _weldTrail.Dispose();
    }
}
