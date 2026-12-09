using System.Collections;
using System.Reflection;
using Macad.Occt;
using RobotSimulator.Models;
using RobotSimulator.Services;

/// <summary>检查内嵌 CAD 显示缓存（.cad）、逐面颜色索引与关节/位姿变换，不打开真实三维视口。</summary>
internal static class CadResourceChecks
{
    public static void Run()
    {
        Check(ModelResources.RobotIds.Count > 0 && ModelResources.ToolIds.Count > 0 && ModelResources.WorkIds.Count > 0,
            "内置模型资源为空。");

        foreach (RobotModelKind model in Enum.GetValues<RobotModelKind>())
        {
            Check(RobotModelCatalog.TryGetDisplayName(model, out var displayName) && !string.IsNullOrWhiteSpace(displayName),
                $"RobotModelCatalog 缺少机器人 {model} 的显示名称。");
        }
        foreach (ToolKind tool in Enum.GetValues<ToolKind>())
        {
            Check(RobotModelCatalog.TryGetDisplayName(tool, out var displayName) && !string.IsNullOrWhiteSpace(displayName),
                $"RobotModelCatalog 缺少工具 {tool} 的显示名称。");
        }
        Check(Enum.GetValues<ToolKind>().Select(tool => ModelCatalog.GetId(tool)).Order(StringComparer.OrdinalIgnoreCase)
                .SequenceEqual(ModelResources.ToolIds, StringComparer.OrdinalIgnoreCase),
            "ToolKind 枚举与内嵌 Tool 资源目录不一致。");
        Check(SimulationDefaults.Tool == ModelCatalog.FirstTool,
            "SimulationDefaults.Tool 应与 ToolKind 第一项一致。");
        Check(ModelCatalog.NormalizeTool((ToolKind)999) == ModelCatalog.FirstTool
              && ModelCatalog.ParseToolOrFirst(null) == ModelCatalog.FirstTool
              && ModelCatalog.ParseToolOrFirst("   ") == ModelCatalog.FirstTool
              && ModelCatalog.ParseToolOrFirst("UnknownTool") == ModelCatalog.FirstTool
              && ModelCatalog.ParseToolOrFirst("1") == ModelCatalog.FirstTool
              && ModelCatalog.ParseToolOrFirst("RSideOldLaserHead") == ToolKind.RSideOldLaserHead
              && ModelCatalog.ResolveToolId((ToolKind)999) == ModelCatalog.GetId(ModelCatalog.FirstTool),
            "无效或无法解析的 Tool 枚举值未回退到第一项。");
        foreach (WorkKind work in Enum.GetValues<WorkKind>())
        {
            Check(RobotModelCatalog.TryGetDisplayName(work, out var displayName) && !string.IsNullOrWhiteSpace(displayName),
                $"RobotModelCatalog 缺少工装 {work} 的显示名称。");
        }
        Check(Enum.GetValues<WorkKind>().Select(work => ModelCatalog.GetId(work)).Order(StringComparer.OrdinalIgnoreCase)
                .SequenceEqual(ModelResources.WorkIds, StringComparer.OrdinalIgnoreCase),
            "WorkKind 枚举与内嵌工装资源目录不一致。");

        var loadedParts = 0;
        foreach (var robotId in ModelResources.RobotIds)
        {
            var configuration = RobotConfigurationStore.LoadBuiltIn(robotId);
            var files = new[] { configuration.BaseFile }.Concat(configuration.Joints.Select(joint => joint.ModelFile)).ToArray();
            Check(files.Length == 7, $"{robotId} 应该包含底座和六个关节模型。");
            foreach (var file in files)
            {
                using var source = ModelResources.OpenRobot(robotId, file);
                CheckPart($"{robotId}/{file}", CadModelPart.Load(file, source));
                loadedParts++;
            }
        }

        foreach (var toolId in ModelResources.ToolIds)
        {
            var configuration = ToolConfigurationStore.LoadBuiltIn(toolId);
            using var source = ModelResources.OpenTool(toolId, configuration.ModelFile);
            CheckPart($"ToolModels/{toolId}", CadModelPart.Load(configuration.ToolName, source));
            loadedParts++;
        }

        using (var laserHeadSource = ModelResources.OpenTool("激光切割头", "激光切割头.STEP"))
        {
            var laserHeadPart = CadModelPart.Load("激光切割头", laserHeadSource);
            Check(laserHeadPart.Package.FaceCount == 7287,
                $"激光切割头应包含 7287 个面，实际为 {laserHeadPart.Package.FaceCount}。");
            Check(laserHeadPart.Package.ColorCount >= 8,
                $"激光切割头应保留 8 种以上 STEP 配色，实际为 {laserHeadPart.Package.ColorCount}。");
        }

        foreach (var workId in ModelResources.WorkIds)
        {
            var configuration = WorkConfigurationStore.LoadBuiltIn(workId);
            using var source = ModelResources.OpenWork(workId, configuration.ModelFile);
            CheckPart($"WorkModels/{workId}", CadModelPart.Load(configuration.WorkName, source));
            loadedParts++;
        }

        var names = (IDictionary?)typeof(ModelResources)
            .GetField("ResourceNames", BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null)
            ?? throw new InvalidOperationException("无法读取内嵌资源索引。");
        var resourceNames = names.Keys.Cast<string>().ToArray();
        var expected = 7 * ModelResources.RobotIds.Count + ModelResources.ToolIds.Count + ModelResources.WorkIds.Count;
        Check(loadedParts == expected, $"应该加载 {expected} 个显示缓存，实际 {loadedParts} 个。");
        Check(resourceNames.Count(name => name.EndsWith(".cad", StringComparison.OrdinalIgnoreCase)) == expected,
            $"内嵌 CAD 显示缓存数量应为 {expected}。");
        Check(resourceNames.All(name => !name.EndsWith(".glb", StringComparison.OrdinalIgnoreCase)
                                        && !name.EndsWith(".STEP", StringComparison.OrdinalIgnoreCase)),
            "仍然内嵌了旧的 STEP/GLB 模型资源。");

        CheckTransforms();
        Console.WriteLine("PASS: embedded .cad display caches, per-face colors and joint/pose transforms");
    }

    static void CheckPart(string name, CadModelPart part)
    {
        Check(part.Package.FaceCount > 0, $"{name} 没有可显示的面。");
        var faces = new TopTools_IndexedMapOfShape();
        TopExp.MapShapes(part.Package.Shape, TopAbs_ShapeEnum.FACE, faces);
        Check(faces.Size() == part.Package.FaceCount, $"{name} 的颜色索引与 BREP 面数不一致。");

        Check(!part.Bounds.IsVoid() && !part.Bounds.IsWhole(), $"{name} 的包围盒无效。");
        var min = part.Bounds.CornerMin();
        var max = part.Bounds.CornerMax();
        double[] size = [max.X - min.X, max.Y - min.Y, max.Z - min.Z];
        Check(size.All(value => double.IsFinite(value) && value > 0), $"{name} 的包围盒尺寸无效。");
        Check(size.Max() < 1e6, $"{name} 仍包含无限面。");

        for (var face = 1; face <= part.Package.FaceCount; face++)
        {
            var slot = part.Package.ColorSlot(face);
            Check(part.Package.ColorCount == 0
                    ? slot == 0
                    : slot >= 0 && slot < part.Package.ColorCount,
                $"{name} 第 {face} 个面的颜色槽位越界。");
        }

        Check(part.Package.AoVolume is { GridSize: BakedAoVolume.ExpectedGridSize } ao
              && ao.Voxels.Length == BakedAoVolume.ExpectedGridSize * BakedAoVolume.ExpectedGridSize * BakedAoVolume.ExpectedGridSize * 3
              && ao.MaxX > ao.MinX && ao.MaxY > ao.MinY && ao.MaxZ > ao.MinZ,
            $"{name} 缺少有效的 v2 32³ 烘焙体素 AO 场。");
        var minAo = byte.MaxValue;
        var maxAo = byte.MinValue;
        var voxels = part.Package.AoVolume!.Voxels;
        for (var i = 0; i < voxels.Length; i++)
        {
            if (voxels[i] < minAo) minAo = voxels[i];
            if (voxels[i] > maxAo) maxAo = voxels[i];
        }
        Check(maxAo >= 240 && minAo <= 235,
            $"{name} 的 32³ 烘焙体素 AO 动态范围异常：[{minAo}..{maxAo}]。");
    }

    static void CheckTransforms()
    {
        var configuration = RobotConfigurationStore.LoadBuiltIn("KR_10_R1440-2");
        var jointConfig = configuration.Joints[0];
        var joint = new RobotJointState(0, jointConfig);
        CheckIdentity(RobotSceneContent.JointTransform(joint), "关节处于模型参考角时变换不是单位矩阵。");

        joint.Angle = jointConfig.ModelReferenceAngle + 90;
        var rotation = RobotSceneContent.JointTransform(joint);
        var origin = new Pnt(jointConfig.AxisOrigin.X, jointConfig.AxisOrigin.Y, jointConfig.AxisOrigin.Z);
        var axis = Normalize(jointConfig.AxisDirection.X, jointConfig.AxisDirection.Y, jointConfig.AxisDirection.Z);
        var helper = Math.Abs(axis.X) > 0.9 ? (X: 0.0, Y: 1.0, Z: 0.0) : (X: 1.0, Y: 0.0, Z: 0.0);
        var perpendicular = Normalize(axis.Y * helper.Z - axis.Z * helper.Y, axis.Z * helper.X - axis.X * helper.Z,
            axis.X * helper.Y - axis.Y * helper.X);

        var probe = new Pnt(origin.X + perpendicular.X * 10, origin.Y + perpendicular.Y * 10, origin.Z + perpendicular.Z * 10);
        var rotated = probe.Transformed(rotation);
        Check(Near(Distance(rotated, origin), 10), "关节旋转改变了点到转轴的距离。");
        var onAxis = origin.Transformed(rotation);
        Check(Near(onAxis.X, origin.X) && Near(onAxis.Y, origin.Y) && Near(onAxis.Z, origin.Z), "关节旋转移动了转轴上的点。");
        Check(!Near(rotated.X, probe.X) || !Near(rotated.Y, probe.Y) || !Near(rotated.Z, probe.Z), "关节角度变化没有产生旋转。");

        CheckIdentity(RobotSceneContent.PoseTransform(new PoseConfiguration()), "零姿态变换不是单位矩阵。");
        var translated = Pnt.Origin.Transformed(RobotSceneContent.PoseTransform(new PoseConfiguration { X = 10, Y = 20, Z = 30 }));
        Check(Near(translated.X, 10) && Near(translated.Y, 20) && Near(translated.Z, 30), "姿态平移没有写入世界变换。");
        var turned = new Pnt(1, 0, 0).Transformed(RobotSceneContent.PoseTransform(new PoseConfiguration { A = 90 }));
        Check(Near(turned.X, 0) && Near(turned.Y, 1) && Near(turned.Z, 0), "A 角没有按 Z 轴旋转。");

        // 验证 FANUC M-20iB/25 平行连杆 J2/J3 耦合（j23CouplingFactor == 1）：
        // 示教器 J2=+30°、J3=0° 时，小臂方向仍应保持水平 (1, 0, 0)；再把 J3 置为 +20° 时小臂沿 J3 正方向抬升 20°。
        var fanucConfig = RobotConfigurationStore.LoadBuiltIn("M_20iB_25");
        Check(Near(fanucConfig.J23CouplingFactor, 1.0), "FANUC M-20iB/25 的 J2/J3 耦合系数应为 1。");
        var fanucJ2 = new RobotJointState(1, fanucConfig.Joints[1]) { Angle = 30.0 };
        var fanucJ3 = new RobotJointState(2, fanucConfig.Joints[2]) { Angle = 0.0 };
        var coupledExtra = fanucConfig.J23CouplingFactor * (fanucJ2.Angle - fanucJ2.ModelReferenceAngle);
        var worldAfterJ3 = RobotSceneContent.JointTransform(fanucJ2)
            .Multiplied(RobotSceneContent.JointTransform(fanucJ3, coupledExtra));
        var forearmZeroDir = new Vec(1, 0, 0).Transformed(worldAfterJ3);
        Check(Near(forearmZeroDir.X, 1) && Near(forearmZeroDir.Y, 0) && Near(forearmZeroDir.Z, 0),
            $"FANUC J2=+30°、J3=0° 耦合后小臂应保持水平，实际方向=({forearmZeroDir.X:F4}, {forearmZeroDir.Y:F4}, {forearmZeroDir.Z:F4})。");

        fanucJ3.Angle = 20.0;
        var worldAfterJ3Tilted = RobotSceneContent.JointTransform(fanucJ2)
            .Multiplied(RobotSceneContent.JointTransform(fanucJ3, coupledExtra));
        var forearmTiltedDir = new Vec(1, 0, 0).Transformed(worldAfterJ3Tilted);
        var expectedCos = Math.Cos(20.0 * Math.PI / 180.0);
        var expectedSin = Math.Sin(20.0 * Math.PI / 180.0);
        Check(Near(forearmTiltedDir.X, expectedCos) && Near(forearmTiltedDir.Y, 0) && Near(forearmTiltedDir.Z, expectedSin),
            $"FANUC J2=+30°、J3=+20° 耦合后小臂应向上抬升 20°，实际方向=({forearmTiltedDir.X:F4}, {forearmTiltedDir.Y:F4}, {forearmTiltedDir.Z:F4})。");

        foreach (var jointFile in new[] { "J1.STEP", "J2.STEP", "J3.STEP", "J4.STEP", "J5.STEP" })
        {
            using var jointStream = ModelResources.OpenRobot("M_20iB_25", jointFile);
            var jointPart = CadModelPart.Load($"M_20iB_25/{jointFile}", jointStream);
            Check(jointPart.Package.ColorCount == 1 && jointPart.Package.PaletteSrgb(0) == (255, 238, 0),
                $"M_20iB_25/{jointFile} 应使用 FANUC 亮黄 sRGB(255, 238, 0)，实际颜色数={jointPart.Package.ColorCount}，色值={jointPart.Package.PaletteSrgb(0)}。");
        }

        // 验证 Kawasaki BA013N-AC01 运动学、L 型启动法兰位姿及官方吊装姿态方向。
        var ba013Config = RobotConfigurationStore.LoadBuiltIn("BA013N_AC01");
        Check(ba013Config.Brand == "Kawasaki", "BA013N_AC01 配置品牌应为 Kawasaki。");
        Check(Near(ba013Config.J23CouplingFactor, 0.0), "Kawasaki BA013N-AC01 的 J2/J3 耦合系数应为 0。");
        Check(ba013Config.Joints.All(j => Near(j.ModelReferenceAngle, 0.0)), "BA013N_AC01 模型参考角应全为 0。");
        double[] expectedBa013Homes = [0, 0, -90, 0, 0, 0];
        for (var i = 0; i < 6; i++)
        {
            Check(Near(ba013Config.Joints[i].HomeAngle, expectedBa013Homes[i]),
                $"BA013N_AC01 J{i + 1} 默认启动角应为 {expectedBa013Homes[i]}°。");
        }

        var ba013HomeJ3 = new RobotJointState(2, ba013Config.Joints[2]);
        var ba013FlangePose = RobotSceneContent.PoseTransform(new PoseConfiguration
        {
            X = ba013Config.FlangeOrigin.X,
            Y = ba013Config.FlangeOrigin.Y,
            Z = ba013Config.FlangeOrigin.Z,
            A = ba013Config.FlangeOrientation.A,
            B = ba013Config.FlangeOrientation.B,
            C = ba013Config.FlangeOrientation.C
        });
        var ba013HomeFlange = RobotSceneContent.JointTransform(ba013HomeJ3).Multiplied(ba013FlangePose);
        var homeOrigin = Pnt.Origin.Transformed(ba013HomeFlange);
        var homeX = new Vec(1, 0, 0).Transformed(ba013HomeFlange);
        var homeY = new Vec(0, 1, 0).Transformed(ba013HomeFlange);
        var homeZ = new Vec(0, 0, 1).Transformed(ba013HomeFlange);
        Check(Near(homeOrigin.X, 1035) && Near(homeOrigin.Y, 0) && Near(homeOrigin.Z, 1240),
            $"BA013N_AC01 默认 L 型姿态法兰位置应为 (1035, 0, 1240)，实际为 ({homeOrigin.X:F3}, {homeOrigin.Y:F3}, {homeOrigin.Z:F3})。");
        Check(Near(homeX.X, 0) && Near(homeX.Y, 0) && Near(homeX.Z, -1)
            && Near(homeY.X, 0) && Near(homeY.Y, 1) && Near(homeY.Z, 0)
            && Near(homeZ.X, 1) && Near(homeZ.Y, 0) && Near(homeZ.Z, 0),
            $"BA013N_AC01 默认 L 型姿态法兰方向错误：X=({homeX.X:F3},{homeX.Y:F3},{homeX.Z:F3}), Y=({homeY.X:F3},{homeY.Y:F3},{homeY.Z:F3}), Z=({homeZ.X:F3},{homeZ.Y:F3},{homeZ.Z:F3})。");

        var ba013HoistJ2 = new RobotJointState(1, ba013Config.Joints[1]) { Angle = -95.0 };
        var ba013HoistJ3 = new RobotJointState(2, ba013Config.Joints[2]) { Angle = -185.0 };
        var ba013HoistJ5 = new RobotJointState(4, ba013Config.Joints[4]) { Angle = -90.0 };
        var hoistedAfterJ3 = RobotSceneContent.JointTransform(ba013HoistJ2)
            .Multiplied(RobotSceneContent.JointTransform(ba013HoistJ3));
        var hoistedArmDir = new Vec(0, 0, 1).Transformed(hoistedAfterJ3);
        Check(Near(hoistedArmDir.X, 1) && Near(hoistedArmDir.Y, 0) && Near(hoistedArmDir.Z, 0),
            $"BA013N_AC01 官方吊装姿态下小臂应水平向前 (1, 0, 0)，实际为 ({hoistedArmDir.X:F4}, {hoistedArmDir.Y:F4}, {hoistedArmDir.Z:F4})。");
        var hoistedAfterJ5 = hoistedAfterJ3.Multiplied(RobotSceneContent.JointTransform(ba013HoistJ5));
        var hoistedFlangeDir = new Vec(0, 0, 1).Transformed(hoistedAfterJ5);
        Check(Near(hoistedFlangeDir.X, 0) && Near(hoistedFlangeDir.Y, 0) && Near(hoistedFlangeDir.Z, -1),
            $"BA013N_AC01 官方吊装姿态下法兰法向应垂直向下 (0, 0, -1)，实际为 ({hoistedFlangeDir.X:F4}, {hoistedFlangeDir.Y:F4}, {hoistedFlangeDir.Z:F4})。");

        using (var baseStream = ModelResources.OpenRobot("BA013N_AC01", "Base.STEP"))
        {
            var basePart = CadModelPart.Load("BA013N_AC01/Base.STEP", baseStream);
            var baseMin = basePart.Bounds.CornerMin();
            var baseMax = basePart.Bounds.CornerMax();
            Check(baseMin.X < -350 && Math.Abs(baseMin.Y + baseMax.Y) < 1.0,
                $"BA013N_AC01 Base.cad 应沿 +X 向前（尾部接线盒在 -X 侧），实际包围盒 X[{baseMin.X:F1},{baseMax.X:F1}] Y[{baseMin.Y:F1},{baseMax.Y:F1}]。");
        }
        using (var j6Stream = ModelResources.OpenRobot("BA013N_AC01", "J6.STEP"))
        {
            var j6Part = CadModelPart.Load("BA013N_AC01/J6.STEP", j6Stream);
            var j6Min = j6Part.Bounds.CornerMin();
            var j6Max = j6Part.Bounds.CornerMax();
            var j6CenterX = (j6Min.X + j6Max.X) * 0.5;
            var j6CenterY = (j6Min.Y + j6Max.Y) * 0.5;
            Check(Math.Abs(j6CenterX - (-50.0)) < 1.0 && Math.Abs(j6CenterY) < 1.0,
                $"BA013N_AC01 J6.cad 法兰中心应位于 (-50, 0, *)，实际中心 ({j6CenterX:F2}, {j6CenterY:F2})。");
        }

        var expectedBeamX = Math.Cos(15.0 * Math.PI / 180.0);
        var expectedBeamZ = Math.Sin(15.0 * Math.PI / 180.0);
        foreach (var (toolId, expX, expY, expZ) in new[]
        {
            ("R边工装旧激光头", expectedBeamX, 0.0, expectedBeamZ),
            ("R边工装新激光头", expectedBeamX, 0.0, expectedBeamZ),
            ("围边工装新激光头", 0.0, 0.0, 1.0),
            ("围边工装旧激光头", 0.0, 0.0, 1.0),
            ("激光切割头", Math.Cos(12.0 * Math.PI / 180.0), 0.0, Math.Sin(12.0 * Math.PI / 180.0)),
        })
        {
            var tcp = ToolConfigurationStore.LoadBuiltIn(toolId).Tcp;
            var tcpTransform = RobotSceneContent.PoseTransform(tcp);
            var tip = Pnt.Origin.Transformed(tcpTransform);
            var beamDir = new Vec(0, 0, 1).Transformed(tcpTransform);
            Check(Near(tip.X, tcp.X) && Near(tip.Y, tcp.Y) && Near(tip.Z, tcp.Z),
                $"{toolId} 的 TCP 原点变换错误。");
            Check(Math.Abs(beamDir.X - expX) <= 1e-5
                  && Math.Abs(beamDir.Y - expY) <= 1e-5
                  && Math.Abs(beamDir.Z - expZ) <= 1e-5,
                $"{toolId} 的 TCP +Z 出光方向应为 ({expX:F4}, {expY:F4}, {expZ:F4})，实际 ({beamDir.X:F4}, {beamDir.Y:F4}, {beamDir.Z:F4})。");
        }

        CheckWeldSparkPhysics();
    }

    static void CheckWeldSparkPhysics()
    {
        var rng = new Random(42);
        var focus = new Pnt(1000, 100, 1200);
        var sprayAxis = new Dir(-1, 0, 0);

        for (var tier = 0; tier < 3; tier++)
        {
            var particle = WeldSparkEffect.SpawnParticle(focus, sprayAxis, rng, tier, initialNormalizedAge: 0.0);
            Check(Near(Distance(particle.Origin, focus), 0.0), "火星发射原点应精确位于焊点。");
            var speed = particle.Velocity.Magnitude();
            Check(speed > 200.0 && speed < 900.0, $"火星初速度 {speed:F1} 超出预期物理范围。");
            var angleDeg = sprayAxis.Angle(new Dir(particle.Velocity.X, particle.Velocity.Y, particle.Velocity.Z)) * 180.0 / Math.PI;
            Check(angleDeg >= 20.0 && angleDeg <= 105.0, $"火星喷射角 {angleDeg:F1}° 超出预期反冲圆锥范围。");
        }

        var testParticle = new WeldSparkEffect.SparkParticle
        {
            Origin = new Pnt(0, 0, 1000),
            Velocity = new Vec(400, 0, 200),
            Age = 0.0,
            Lifetime = 0.5,
            SizeScale = 1.0,
            Tier = 1,
        };
        var (p0, v0, s0) = WeldSparkEffect.EvaluateParticle(in testParticle);
        testParticle.Age = 0.15;
        var (p1, v1, s1) = WeldSparkEffect.EvaluateParticle(in testParticle);
        testParticle.Age = 0.45;
        var (p2, v2, s2) = WeldSparkEffect.EvaluateParticle(in testParticle);

        Check(p1.X > p0.X && p2.X > p1.X, "火星沿水平方向应持续向前飞行。");
        Check(v1.Z < v0.Z && v2.Z < v1.Z, "受 -Z 重力加速度影响，火星竖直速度应严格递减。");
        Check(s0 < s1 && s2 < s1, $"火星缩放包络应先弹出达到峰值后在生命末段收细（实际 s0={s0:F2}, s1={s1:F2}, s2={s2:F2}）。");

        var sparkTrsf = WeldSparkEffect.BuildSparkTransform(p1, v1, 0.75);
        var mappedOrigin = Pnt.Origin.Transformed(sparkTrsf);
        Check(Near(Distance(mappedOrigin, p1), 0.0), "火星局部原点应映射到当前世界位置。");
        var mappedForward = new Pnt(0, 0, 10).Transformed(sparkTrsf);
        var actualDir = new Vec(mappedOrigin, mappedForward).ToDir();
        var expectedDir = v1.ToDir();
        Check(actualDir.Angle(expectedDir) < 1e-6, "火星局部 +Z 应精确对齐瞬时速度方向。");
        Check(Near(Distance(mappedOrigin, mappedForward), 7.5), "火星局部缩放系数应严格作用于几何尺寸。");
    }

    static void CheckIdentity(Trsf transform, string message)
    {
        foreach (var point in new[] { Pnt.Origin, new Pnt(1, 0, 0), new Pnt(0, 1, 0), new Pnt(0, 0, 1) })
        {
            var moved = point.Transformed(transform);
            Check(Near(moved.X, point.X) && Near(moved.Y, point.Y) && Near(moved.Z, point.Z), message);
        }
    }

    static (double X, double Y, double Z) Normalize(double x, double y, double z)
    {
        var length = Math.Sqrt(x * x + y * y + z * z);
        Check(length > 1e-12, "关节轴方向为 0。");
        return (x / length, y / length, z / length);
    }

    static double Distance(Pnt first, Pnt second)
    {
        var dx = first.X - second.X;
        var dy = first.Y - second.Y;
        var dz = first.Z - second.Z;
        return Math.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    static bool Near(double first, double second) => Math.Abs(first - second) <= 1e-6;

    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
