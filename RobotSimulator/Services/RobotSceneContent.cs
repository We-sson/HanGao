namespace RobotSimulator.Services;

/// <summary>三维场景内容：显式累积 Base/J1～J6、Tool、Work 的世界变换矩阵并管理 AIS 与特效图元。</summary>
internal sealed class RobotSceneContent : IDisposable
{
    const int JointCount = 6, TrihedronDisplayMode = 0, TopmostZLayer = -3;
    const double BaseAxisLength = 64.0, FlangeAxisLength = 48.0, TcpAxisLength = 64.0;

    readonly AIS_InteractiveContext _context;
    readonly CadModelPart?[] _parts = new CadModelPart?[JointCount + 1];
    readonly AIS_ColoredShape?[] _partDisplays = new AIS_ColoredShape?[JointCount + 1];
    readonly IReadOnlyList<PartColorGroup>?[] _partColorGroups = new IReadOnlyList<PartColorGroup>?[JointCount + 1];
    readonly Trsf[] _partWorlds = new Trsf[JointCount + 1];
    readonly double[] _appliedJointAngles = new double[JointCount];
    readonly AIS_Trihedron _baseAxes, _flangeAxes, _tcpAxes;
    readonly WeldSparkEffect _weldEffect;
    readonly WeldTrailEffect _weldTrail;
    readonly ShadowCatcherEffect _shadowCatcher;
    readonly Graphic3d_Structure _shadowBoundsAnchor;
    readonly Trsf _flangePose;
    readonly double _j23CouplingFactor, _robotBaseReachRadius, _robotBaseReachHeight;

    CadModelPart? _toolPart, _workPart;
    AIS_ColoredShape? _toolDisplay, _workDisplay;
    IReadOnlyList<PartColorGroup>? _toolColorGroups, _workColorGroups;
    IReadOnlyList<RobotJointState>? _joints;
    Trsf _tcpPose = Trsf.Identity, _workPose = Trsf.Identity, _flangeWorld = Trsf.Identity, _tcpWorld = Trsf.Identity;
    bool _hasAppliedJointAngles, _realisticAppearance, _disposed;
    bool _baseAxesVisible = true, _flangeAxesVisible = true, _tcpAxesVisible = true;
    double _unitsPerPixel = 1.0, _appliedAxisScale = double.NaN;

    /// <summary>单个颜色槽位对应的面复合体及原始 sRGB 颜色字节。</summary>
    internal readonly record struct PartColorGroup(TopoDS_Compound Compound, byte R, byte G, byte B);

    /// <summary>创建并展示机器人七个连杆、三组参考坐标轴与焊接特效对象。</summary>
    RobotSceneContent(AIS_InteractiveContext context, IReadOnlyList<CadModelPart> parts, RobotConfiguration configuration, bool realisticAppearance = false)
    {
        _context = context;
        _realisticAppearance = realisticAppearance;
        _j23CouplingFactor = configuration.J23CouplingFactor;
        var origin = configuration.FlangeOrigin;
        var orient = configuration.FlangeOrientation;
        _flangePose = PoseTransform(new PoseConfiguration { X = origin.X, Y = origin.Y, Z = origin.Z, A = orient.A, B = orient.B, C = orient.C });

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

        foreach (var axes in new[] { _baseAxes, _flangeAxes, _tcpAxes })
        {
            _context.Display(axes, TrihedronDisplayMode, -1, false);
            _context.SetZLayer(axes, TopmostZLayer);
        }
        ApplyTransforms();
        UpdateShadowBoundsAnchor();
        UpdateShadowCatcher();
    }

    /// <summary>后台线程：读取 Base + J1～J6 的 .cad 显示缓存。</summary>
    internal static IReadOnlyList<CadModelPart> LoadParts(RobotConfiguration configuration, string modelId, IProgress<RobotLoadProgress>? progress)
    {
        var files = new string[JointCount + 1];
        files[0] = configuration.BaseFile;
        for (var i = 0; i < JointCount; i++) files[i + 1] = configuration.Joints[i].ModelFile;
        var parts = new CadModelPart[files.Length];
        var completed = 0;
        var sync = new object();
        // 限制模型解码并发并降为 BelowNormal，让出 CPU 给实机通信线程。
        Parallel.For(0, files.Length, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 2) }, index =>
        {
            var thread = Thread.CurrentThread;
            var origPriority = thread.Priority;
            try { thread.Priority = ThreadPriority.BelowNormal; } catch { /* 宿主环境不允许时保持默认优先级。 */ }
            try
            {
                using var source = ModelResources.OpenRobot(modelId, files[index]);
                var part = CadModelPart.Load(index == 0 ? "Base" : configuration.Joints[index - 1].Name, source);
                parts[index] = part;
                lock (sync) progress?.Report(new RobotLoadProgress(++completed, files.Length, part.LoadMessage));
            }
            finally
            {
                try { thread.Priority = origPriority; } catch { /* 恢复失败忽略。 */ }
            }
        });
        return parts;
    }

    /// <summary>UI 线程：把已解析的部件包成 AIS 显示对象。</summary>
    internal static RobotSceneContent Create(AIS_InteractiveContext context, IReadOnlyList<CadModelPart> parts, RobotConfiguration configuration, bool realisticAppearance = false) =>
        parts.Count == JointCount + 1 ? new RobotSceneContent(context, parts, configuration, realisticAppearance) : throw new ArgumentException("机器人模型需要 Base + J1～J6 共 7 个部件。", nameof(parts));

    /// <summary>当前末端焊接电弧与火星是否可见。</summary>
    internal bool IsWeldVisible => _weldEffect.IsVisible;
    /// <summary>当前是否存在尚未到达固定消失时间的立体焊道。</summary>
    internal bool IsWeldTrailAnimating => _weldTrail.HasActivePoints;
    /// <summary>更新关节状态集合并按变化连杆执行增量矩阵变换。</summary>
    internal void SetJoints(IReadOnlyList<RobotJointState> joints)
    {
        _joints = joints;
        ApplyJointTransforms();
    }
    /// <summary>控制末端焊接光束与飞溅火星三维对象的显隐状态。</summary>
    internal void SetWeldBeamVisible(bool visible) => _weldEffect.SetVisible(visible);
    /// <summary>同步立体焊道显示开关与实时出光状态。</summary>
    internal void SetWeldTrailState(bool visible, bool welding) => _weldTrail.SetState(visible, welding);
    /// <summary>清空当前焊接痕迹。</summary>
    internal void ClearWeldTrail() => _weldTrail.Clear();
    /// <summary>分别控制基座、法兰与 TCP 三组参考坐标轴的显示状态。</summary>
    internal void SetCoordinateVisibility(bool baseAxes, bool flangeAxes, bool tcpAxes)
    {
        SetAxisVisible(_baseAxes, ref _baseAxesVisible, baseAxes);
        SetAxisVisible(_flangeAxes, ref _flangeAxesVisible, flangeAxes);
        SetAxisVisible(_tcpAxes, ref _tcpAxesVisible, tcpAxes);
    }

    /// <summary>替换末端工具模型并同步到当前法兰世界位姿，可选同时应用 TCP 偏移。</summary>
    internal void ReplaceTool(CadModelPart part, PoseConfiguration? tcp = null)
    {
        ReplaceAttachment(ref _toolPart, ref _toolDisplay, ref _toolColorGroups, part, _flangeWorld);
        if (tcp is not null) SetToolTcp(tcp);
        else UpdateShadowBoundsAnchor();
    }

    /// <summary>替换工装模型并同步到当前工装基坐标位姿，可选同时应用安装位姿。</summary>
    internal void ReplaceWork(CadModelPart part, PoseConfiguration? pose = null)
    {
        ReplaceAttachment(ref _workPart, ref _workDisplay, ref _workColorGroups, part, _workPose);
        if (pose is not null) SetWorkPose(pose);
        else
        {
            UpdateShadowBoundsAnchor();
            UpdateShadowCatcher();
        }
    }

    /// <summary>换机器人时把 Tool/Work 及其位姿移交到新场景。</summary>
    internal void AdoptAttachmentsTo(RobotSceneContent target)
    {
        (target._toolPart, _toolPart, target._tcpPose) = (_toolPart ?? target._toolPart, null, _tcpPose);
        (target._workPart, _workPart, target._workPose) = (_workPart ?? target._workPart, null, _workPose);
        target.CreateAttachments();
    }

    /// <summary>在写实机械（PBR 无边线）与经典 CAD（缎面带边线）外观之间原地切换，不重载几何模型。</summary>
    internal void SetRealisticAppearance(bool realistic)
    {
        if (_disposed || _realisticAppearance == realistic) return;
        _realisticAppearance = realistic;
        for (var i = 0; i < _partDisplays.Length; i++) RedisplayPartIfLoaded(_parts[i], _partDisplays[i], _partColorGroups[i], true, realistic);
        RedisplayPartIfLoaded(_toolPart, _toolDisplay, _toolColorGroups, false, realistic);
        RedisplayPartIfLoaded(_workPart, _workDisplay, _workColorGroups, false, realistic);
        _weldEffect.SetRealisticAppearance(realistic);
        _shadowCatcher.SetVisible(realistic);
        foreach (var (axes, visible) in new[] { (_baseAxes, _baseAxesVisible), (_flangeAxes, _flangeAxesVisible), (_tcpAxes, _tcpAxesVisible) })
        {
            ApplyAxesAppearance(axes, realistic);
            if (visible) _context.Redisplay(axes, false);
            else axes.SetToUpdate(TrihedronDisplayMode);
        }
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

    /// <summary>按时间步推进电弧闪烁、飞溅火星轨迹与焊道余温退火/计时消失，返回是否需要重绘场景。</summary>
    internal bool AdvanceWeldEffect(double deltaSeconds)
    {
        var sparkChanged = _weldEffect.IsVisible;
        if (sparkChanged) _weldEffect.Advance(deltaSeconds);
        var trailChanged = _weldTrail.HasActivePoints && _weldTrail.Advance(deltaSeconds);
        return sparkChanged || trailChanged;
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

    /// <summary>收集各有效模型部件的 8 个世界空间包围盒角点，避免跨部件合并引入空白角点。</summary>
    internal IReadOnlyList<Pnt> GetModelCorners()
    {
        var corners = new List<Pnt>(9 * 8);
        ForEachModelPart((bounds, world) => AddWorldCorners(bounds, world, corners.Add));
        return corners;
    }

    /// <summary>注销旧附件图元并创建挂接新部件的三维显示对象。</summary>
    void ReplaceAttachment(ref CadModelPart? partSlot, ref AIS_ColoredShape? displaySlot, ref IReadOnlyList<PartColorGroup>? colorGroupSlot, CadModelPart part, Trsf initialTransform)
    {
        if (displaySlot is not null) _context.Remove(displaySlot, false);
        partSlot = part;
        DisplayAttachment(part, out displaySlot, out colorGroupSlot);
        displaySlot.SetLocalTransformation(initialTransform);
    }

    /// <summary>创建并显示单个附件部件。</summary>
    void DisplayAttachment(CadModelPart part, out AIS_ColoredShape display, out IReadOnlyList<PartColorGroup> groups)
    {
        (display, groups) = CreatePartDisplay(part, isRobotBody: false, _realisticAppearance);
        _context.Display(display, 1, -1, false);
    }

    /// <summary>接收继承来的 Tool 与 Work 部件时创建三维显示对象并刷新全部变换。</summary>
    void CreateAttachments()
    {
        if (_toolPart is not null && _toolDisplay is null) DisplayAttachment(_toolPart, out _toolDisplay, out _toolColorGroups);
        if (_workPart is not null && _workDisplay is null) DisplayAttachment(_workPart, out _workDisplay, out _workColorGroups);
        ApplyTransforms();
        UpdateShadowBoundsAnchor();
        UpdateShadowCatcher();
    }

    /// <summary>若部件已挂载则按指定外观模式原地刷新显示。</summary>
    void RedisplayPartIfLoaded(CadModelPart? part, AIS_ColoredShape? display, IReadOnlyList<PartColorGroup>? groups, bool isRobotBody, bool realistic)
    {
        if (part is null || display is null || groups is null) return;
        ApplyPartAppearance(display, part, groups, isRobotBody, realistic);
        _context.Redisplay(display, false);
    }

    /// <summary>遍历当前已加载的机器人连杆、工具与工装局部包围盒及其世界矩阵。</summary>
    void ForEachModelPart(Action<Bnd_Box, Trsf> visitor)
    {
        for (var i = 0; i < _parts.Length; i++) if (_parts[i] is not null) visitor(_parts[i]!.Bounds, _partWorlds[i]);
        if (_toolPart is not null) visitor(_toolPart.Bounds, _flangeWorld);
        if (_workPart is not null) visitor(_workPart.Bounds, _workPose);
    }

    /// <summary>全量更新全部件及固定场景元素变换。</summary>
    void ApplyTransforms()
    {
        UpdateWorlds();
        for (var i = 0; i < _partDisplays.Length; i++) _partDisplays[i]?.SetLocalTransformation(_partWorlds[i]);
        _baseAxes.SetLocalTransformation(Trsf.Identity);
        ApplyEndEffectorTransforms();
        _workDisplay?.SetLocalTransformation(_workPose);
        ApplyAxisScale();
        RecordAppliedJointAngles();
    }

    /// <summary>关节运动增量更新：只刷新角度发生变化及其下游连杆与末端附件。</summary>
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
            if (_joints[i].Angle == _appliedJointAngles[i]) continue;
            firstChanged = i;
            break;
        }
        if (firstChanged >= JointCount) return;

        UpdateWorlds();
        for (var i = firstChanged; i < JointCount; i++) _partDisplays[i + 1]?.SetLocalTransformation(_partWorlds[i + 1]);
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
        for (var i = 0; i < JointCount; i++) _appliedJointAngles[i] = _joints[i].Angle;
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
                var extra = i == 2 && _j23CouplingFactor != 0 ? _j23CouplingFactor * (_joints[1].Angle - _joints[1].ModelReferenceAngle) : 0.0;
                jointWorld = jointWorld.Multiplied(JointTransform(_joints[i], extra));
            }
            _partWorlds[i + 1] = jointWorld;
        }
        _flangeWorld = jointWorld.Multiplied(_flangePose);
        _tcpWorld = _flangeWorld.Multiplied(_tcpPose);
    }

    /// <summary>按视口像素尺度更新三组坐标轴大小并刷新显示。</summary>
    void ApplyAxisScale()
    {
        var scale = double.IsFinite(_unitsPerPixel) && _unitsPerPixel > 0 ? _unitsPerPixel : 1.0;
        if (Math.Abs(scale - _appliedAxisScale) < 1e-12) return;
        _appliedAxisScale = scale;
        _baseAxes.SetSize(BaseAxisLength * scale);
        _flangeAxes.SetSize(FlangeAxisLength * scale);
        _tcpAxes.SetSize(TcpAxisLength * scale);
        if (_baseAxesVisible) _context.Redisplay(_baseAxes, false);
        if (_flangeAxesVisible) _context.Redisplay(_flangeAxes, false);
        if (_tcpAxesVisible) _context.Redisplay(_tcpAxes, false);
    }

    /// <summary>按目标显隐状态展示或隐藏坐标轴交互对象。</summary>
    void SetAxisVisible(AIS_Trihedron axes, ref bool state, bool visible)
    {
        if (state == visible) return;
        state = visible;
        if (visible) _context.Display(axes, TrihedronDisplayMode, -1, false);
        else _context.Erase(axes, false);
    }

    /// <summary>判断包围盒是否有效且有限并输出最小与最大角点。</summary>
    static bool TryGetFiniteBounds(Bnd_Box? box, out Pnt min, out Pnt max)
    {
        if (box is null || box.IsVoid() || box.IsOpen())
        {
            min = default;
            max = default;
            return false;
        }
        min = box.CornerMin();
        max = box.CornerMax();
        return true;
    }

    /// <summary>将部件局部有限包围盒的八个顶点变换到世界空间并传递给接收方。</summary>
    static void AddWorldCorners(Bnd_Box source, Trsf world, Action<Pnt> onCorner)
    {
        if (!TryGetFiniteBounds(source, out var min, out var max)) return;
        for (var ix = 0; ix < 2; ix++)
            for (var iy = 0; iy < 2; iy++)
                for (var iz = 0; iz < 2; iz++)
                    onCorner(new Pnt(ix == 0 ? min.X : max.X, iy == 0 ? min.Y : max.Y, iz == 0 ? min.Z : max.Z).Transformed(world));
    }

    /// <summary>构造保留逐面原色并具备细腻缎面高光的工业 CAD 材质。</summary>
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
    static (AIS_ColoredShape Display, IReadOnlyList<PartColorGroup> Groups) CreatePartDisplay(CadModelPart part, bool isRobotBody, bool realisticAppearance)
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
    static void ApplyPartAppearance(AIS_ColoredShape display, CadModelPart part, IReadOnlyList<PartColorGroup> groups, bool isRobotBody, bool realisticAppearance)
    {
        // 先清空旧子面自定义 Drawer，保证写实模式着色器与纹理在切回经典 CAD 档后零残留。
        display.ClearCustomAspects();
        if (!realisticAppearance)
        {
            var boundary = new Prs3d_LineAspect(CadColors.Srgb(41, 45, 51), Aspect_TypeOfLine.SOLID, 1.0);
            display.SetMaterial(CreatePartMaterial());
            display.Attributes().SetFaceBoundaryAspect(boundary);
            display.Attributes().SetFaceBoundaryDraw(true);
            foreach (var group in groups)
            {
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
        foreach (var group in groups)
        {
            var (material, color, surfaceKind) = RealisticRenderStyle.CreatePartGroupMaterial(group.R, group.G, group.B, isRobotBody);
            display.SetCustomColor(group.Compound, color);
            var drawer = display.CustomAspects(group.Compound);
            drawer.SetFaceBoundaryDraw(false);
            drawer.SetupOwnShadingAspect();
            drawer.SetOwnMaterial();
            drawer.ShadingAspect().SetMaterial(material);
            drawer.ShadingAspect().SetColor(color);
            var aspect = drawer.ShadingAspect().Aspect();
            var shader = RealisticRenderStyle.GetMaterialShaderProgram(surfaceKind);
            if (shader.IsDone()) aspect.SetShaderProgram(shader);
            aspect.SetTextureMap(aoTexture);
            aspect.SetTextureMapOn();
        }
    }

    /// <summary>估算机器人在全行程下的静态圆柱包容半径与高度，用于锁定写实阴影视锥。</summary>
    static (double ReachRadius, double ReachHeight) ComputeRobotReachProfile(RobotConfiguration configuration, CadModelPart?[] parts)
    {
        double maxPartRadius = 0.0, maxPartZ = 0.0;
        foreach (var part in parts)
        {
            if (!TryGetFiniteBounds(part?.Bounds, out var min, out var max)) continue;
            maxPartRadius = Math.Max(maxPartRadius, Math.Max(double.Hypot(Math.Max(Math.Abs(min.X), Math.Abs(max.X)), Math.Max(Math.Abs(min.Y), Math.Abs(max.Y))), 1.0));
            maxPartZ = Math.Max(maxPartZ, max.Z);
        }
        var flange = configuration.FlangeOrigin;
        return (Math.Max(maxPartRadius * 1.45, Math.Max(double.Hypot(flange.X, flange.Y) * 1.65, 1100.0)), Math.Max(maxPartZ * 1.38, Math.Max(flange.Z * 1.40, 1600.0)));
    }

    /// <summary>在写实机械档挂载仅含包围盒的空图形结构锁定方向阴影正交视锥。</summary>
    void UpdateShadowBoundsAnchor()
    {
        if (_disposed) return;
        _shadowBoundsAnchor.Clear();
        if (!_realisticAppearance)
        {
            if (_shadowBoundsAnchor.IsDisplayed()) _shadowBoundsAnchor.Erase();
            return;
        }
        var toolSpan = TryGetFiniteBounds(_toolPart?.Bounds, out var tMin, out var tMax) ? tMin.Distance(tMax) : 0.0;
        var reachR = _robotBaseReachRadius + toolSpan;
        var bounds = new Bounds3D();
        bounds.Expand(-reachR, -reachR, 0.0);
        bounds.Expand(reachR, reachR, _robotBaseReachHeight + toolSpan);
        if (TryGetFiniteBounds(GetModelBounds(), out var bMin, out var bMax))
        {
            bounds.Expand(bMin);
            bounds.Expand(bMax);
        }
        _shadowBoundsAnchor.NewGroup().SetMinMaxValues(bounds.MinX, bounds.MinY, bounds.MinZ, bounds.MaxX, bounds.MaxY, bounds.MaxZ);
        if (!_shadowBoundsAnchor.IsDisplayed()) _shadowBoundsAnchor.Display();
    }

    /// <summary>按静态底座与当前工装的世界底面范围刷新写实档透明纯接影地面。</summary>
    void UpdateShadowCatcher()
    {
        if (_disposed) return;
        var bounds = new Bounds3D();
        if (_parts[0] is not null) AddWorldCorners(_parts[0]!.Bounds, _partWorlds[0], bounds.Expand);
        if (_workPart is not null) AddWorldCorners(_workPart.Bounds, _workPose, bounds.Expand);
        if (bounds.IsValid) _shadowCatcher.UpdateFootprint(bounds.MinX, bounds.MinY, bounds.MaxX, bounds.MaxY, bounds.MinZ);
        else _shadowCatcher.UpdateFootprint(0, 0, 0, 0, 0);
    }

    /// <summary>构造红/绿/蓝正交 XYZ 参考坐标轴图元。</summary>
    static AIS_Trihedron CreateAxes(double size, bool realisticAppearance)
    {
        var trihedron = new AIS_Trihedron(new Geom_Axis2Placement(Pnt.Origin, new Dir(0, 0, 1), new Dir(1, 0, 0)));
        trihedron.SetDatumDisplayMode(Prs3d_DatumMode.Shaded);
        trihedron.SetDrawArrows(true);
        trihedron.Attributes().DatumAspect().SetDrawLabels(false);
        trihedron.SetSize(size);
        Quantity_Color xColor = CadColors.Srgb(255, 26, 26), yColor = CadColors.Srgb(26, 204, 26), zColor = CadColors.Srgb(31, 107, 255);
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

    /// <summary>在写实档将坐标轴切换为 Unlit 防阴影压黑，切回经典档恢复默认着色。</summary>
    static void ApplyAxesAppearance(AIS_Trihedron trihedron, bool realisticAppearance)
    {
        var datumAspect = trihedron.Attributes().DatumAspect();
        var model = realisticAppearance ? Graphic3d_TypeOfShadingModel.Unlit : Graphic3d_TypeOfShadingModel.DEFAULT;
        foreach (var part in new[] { Prs3d_DatumParts.XAxis, Prs3d_DatumParts.YAxis, Prs3d_DatumParts.ZAxis, Prs3d_DatumAspect.ArrowPartForAxis(Prs3d_DatumParts.XAxis), Prs3d_DatumAspect.ArrowPartForAxis(Prs3d_DatumParts.YAxis), Prs3d_DatumAspect.ArrowPartForAxis(Prs3d_DatumParts.ZAxis), Prs3d_DatumParts.Origin })
        {
            if (datumAspect.ShadingAspect(part)?.Aspect() is not { } aspect) continue;
            aspect.SetShadingModel(model);
            aspect.SetDrawEdges(false);
        }
    }

    /// <summary>关节旋转变换：绕轴心旋转 (当前角 - 模型参考角)。</summary>
    internal static Trsf JointTransform(RobotJointState joint) => JointTransform(joint, 0.0);

    /// <summary>关节旋转变换：绕轴心旋转 (当前角 - 模型参考角 + 联动补偿角)。</summary>
    internal static Trsf JointTransform(RobotJointState joint, double extraAngleDegrees)
    {
        var lenSq = joint.AxisDirectionX * joint.AxisDirectionX + joint.AxisDirectionY * joint.AxisDirectionY + joint.AxisDirectionZ * joint.AxisDirectionZ;
        if (lenSq < 1e-18) return Trsf.Identity;
        return new Trsf(new Ax1(new Pnt(joint.AxisOriginX, joint.AxisOriginY, joint.AxisOriginZ), new Dir(joint.AxisDirectionX, joint.AxisDirectionY, joint.AxisDirectionZ)), (joint.Angle - joint.ModelReferenceAngle + extraAngleDegrees) * Math.PI / 180.0);
    }

    /// <summary>姿态变换：世界变换 = Rz(A) × Ry(B) × Rx(C) + 平移。</summary>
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
        foreach (var display in _partDisplays) if (display is not null) _context.Remove(display, false);
        if (_toolDisplay is not null) _context.Remove(_toolDisplay, false);
        if (_workDisplay is not null) _context.Remove(_workDisplay, false);
        foreach (var axes in new[] { _baseAxes, _flangeAxes, _tcpAxes }) _context.Remove(axes, false);
        if (_shadowBoundsAnchor.IsDisplayed()) _shadowBoundsAnchor.Erase();
        _shadowBoundsAnchor.Remove();
        _shadowCatcher.Dispose();
        _weldEffect.Dispose();
        _weldTrail.Dispose();
    }
}

/// <summary>可原地扩展的三维轴对齐包围盒辅助类。</summary>
internal sealed class Bounds3D
{
    /// <summary>X 轴最小坐标。</summary>
    public double MinX = double.PositiveInfinity;
    /// <summary>Y 轴最小坐标。</summary>
    public double MinY = double.PositiveInfinity;
    /// <summary>Z 轴最小坐标。</summary>
    public double MinZ = double.PositiveInfinity;
    /// <summary>X 轴最大坐标。</summary>
    public double MaxX = double.NegativeInfinity;
    /// <summary>Y 轴最大坐标。</summary>
    public double MaxY = double.NegativeInfinity;
    /// <summary>Z 轴最大坐标。</summary>
    public double MaxZ = double.NegativeInfinity;

    /// <summary>是否已写入至少一个坐标点。</summary>
    public bool IsValid => MaxX >= MinX;
    /// <summary>包围盒几何中心点。</summary>
    public Pnt Center => new((MinX + MaxX) * 0.5, (MinY + MaxY) * 0.5, (MinZ + MaxZ) * 0.5);

    /// <summary>用指定三维点扩展包围盒。</summary>
    public void Expand(Pnt point) => Expand(point.X, point.Y, point.Z);

    /// <summary>用指定标量坐标扩展包围盒。</summary>
    public void Expand(double x, double y, double z)
    {
        if (x < MinX) MinX = x;
        if (x > MaxX) MaxX = x;
        if (y < MinY) MinY = y;
        if (y > MaxY) MaxY = y;
        if (z < MinZ) MinZ = z;
        if (z > MaxZ) MaxZ = z;
    }
}
