using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using RobotSimulator.Services;

namespace RobotSimulator.Models;

/// <summary>三维仿真跨项目共享的默认选项，供视口参数与 MES 持久化配置共同引用。</summary>
public static class SimulationDefaults
{
    /// <summary>默认选用的内置机器人型号。</summary>
    public const RobotModelKind Robot = RobotModelKind.KR_20_R1810_2;
    /// <summary>默认选用的内置工具。</summary>
    public const ToolKind Tool = ToolKind.RSideNewLaserHead;
    /// <summary>默认选用的内置工装。</summary>
    public const WorkKind Work = WorkKind.RSideWelding;
    /// <summary>默认三维抗锯齿渲染档位。</summary>
    public const RenderQuality RenderQuality = Models.RenderQuality.High;
    /// <summary>默认三维相机投影模式（正交工程视角）。</summary>
    public const CameraProjectionMode CameraProjection = CameraProjectionMode.Orthographic;
    /// <summary>默认显示机器人基坐标轴。</summary>
    public const bool ShowBaseCoordinates = false;
    /// <summary>默认显示末端法兰坐标轴。</summary>
    public const bool ShowFlangeCoordinates = false;
    /// <summary>默认显示工具中心点（TCP）坐标轴。</summary>
    public const bool ShowTcpCoordinates = false;
    /// <summary>默认显示焊接痕迹。</summary>
    public const bool ShowWeldTrail = true;
    /// <summary>默认相机自动环绕角速度（度/秒）。</summary>
    public const double OrbitSpeedDegreesPerSecond = 15;
    /// <summary>默认相机环绕起始方位角（度，对应标准等轴测视图）。</summary>
    public const double OrbitStartAngleDegrees = -45;
    /// <summary>默认相机环绕固定仰角（度，对应标准等轴测俯视角）。</summary>
    public const double OrbitElevationDegrees = 35.264;
}

/// <summary>三维正交相机的持久化位姿与缩放快照（相机坐标、观察焦点、上方向及视图纵深尺度）。</summary>
public sealed record CameraViewState(
    double EyeX,
    double EyeY,
    double EyeZ,
    double CenterX,
    double CenterY,
    double CenterZ,
    double UpX,
    double UpY,
    double UpZ,
    double Scale)
{
    /// <summary>校验相机坐标、焦点、上方向与缩放尺度是否构成非退化的正交视锥。</summary>
    public bool IsValid()
    {
        if (!double.IsFinite(EyeX) || !double.IsFinite(EyeY) || !double.IsFinite(EyeZ)
            || !double.IsFinite(CenterX) || !double.IsFinite(CenterY) || !double.IsFinite(CenterZ)
            || !double.IsFinite(UpX) || !double.IsFinite(UpY) || !double.IsFinite(UpZ)
            || !double.IsFinite(Scale) || Scale <= 1e-6)
        {
            return false;
        }

        var vx = EyeX - CenterX;
        var vy = EyeY - CenterY;
        var vz = EyeZ - CenterZ;
        var viewLenSq = vx * vx + vy * vy + vz * vz;
        var upLenSq = UpX * UpX + UpY * UpY + UpZ * UpZ;
        if (viewLenSq <= 1e-9 || upLenSq <= 1e-9) return false;

        var cx = vy * UpZ - vz * UpY;
        var cy = vz * UpX - vx * UpZ;
        var cz = vx * UpY - vy * UpX;
        return cx * cx + cy * cy + cz * cz > 1e-9 * viewLenSq * upLenSq;
    }
}

/// <summary>固定机器人、Tool 和工装组合；宿主在本地配置一次，运行时只推送关节角度。</summary>
public sealed class RobotViewerOptions
{
    /// <summary>内置机器人型号。</summary>
    public RobotModelKind Robot { get; init; } = SimulationDefaults.Robot;

    /// <summary>内置 Tool；未配置或枚举值无效时使用枚举的第一项。</summary>
    public ToolKind Tool
    {
        get => field;
        init => field = ModelCatalog.NormalizeTool(value);
    } = ModelCatalog.FirstTool;

    /// <summary>内置工装；未配置时使用枚举的第一项。</summary>
    public WorkKind Work { get; init; } = SimulationDefaults.Work;

    /// <summary>三维视口抗锯齿档位。</summary>
    public RenderQuality RenderQuality { get; init; } = SimulationDefaults.RenderQuality;

    /// <summary>三维相机投影模式（正交工程视角或 26° 长焦写实透视）。</summary>
    public CameraProjectionMode CameraProjection { get; init; } = SimulationDefaults.CameraProjection;

    /// <summary>覆盖 Tool 配置中的 TCP；为空时使用内置配置。</summary>
    public PoseConfiguration? ToolTcp { get; init; }

    /// <summary>覆盖工装配置中的安装位姿；为空时使用内置配置。</summary>
    public PoseConfiguration? WorkPose { get; init; }

    /// <summary>是否显示机器人基坐标箭头。</summary>
    public bool ShowBaseCoordinates { get; init; } = SimulationDefaults.ShowBaseCoordinates;

    /// <summary>是否显示法兰坐标箭头。</summary>
    public bool ShowFlangeCoordinates { get; init; } = SimulationDefaults.ShowFlangeCoordinates;

    /// <summary>是否显示 TCP 坐标箭头。</summary>
    public bool ShowTcpCoordinates { get; init; } = SimulationDefaults.ShowTcpCoordinates;

    /// <summary>是否显示 TCP 前方的焊接光显示模型；仅用于视觉效果。</summary>
    public bool ShowWeldBeam { get; init; } = false;

    /// <summary>是否显示激光焦点处的 3D 立体焊接痕迹；关闭时立即隐藏并暂停记录。</summary>
    public bool ShowWeldTrail { get; init; } = SimulationDefaults.ShowWeldTrail;

    /// <summary>机器人当前是否处于真实出光状态（独立于焊接光显示开关）。</summary>
    public bool IsWelding { get; init; }

    /// <summary>相机环绕速度，度/秒；0 表示不旋转，默认加载完成后缓慢旋转。</summary>
    public double OrbitSpeedDegreesPerSecond { get; init; } = SimulationDefaults.OrbitSpeedDegreesPerSecond;

    /// <summary>相机环绕起始方位角，单位度；默认 -45 对应标准等轴测方向。</summary>
    public double OrbitStartAngleDegrees { get; init; } = SimulationDefaults.OrbitStartAngleDegrees;

    /// <summary>相机环绕仰角，单位度；默认值对应标准等轴测方向。</summary>
    public double OrbitElevationDegrees { get; init; } = SimulationDefaults.OrbitElevationDegrees;

    /// <summary>已保存的自定义三维视角位置与缩放；为空时首次加载自动适配模型并应用默认等轴测视角。</summary>
    public CameraViewState? CameraView { get; init; }

    /// <summary>关节跟随响应频率，单位 Hz；越低越柔和。</summary>
    public double JointResponseFrequencyHz { get; init; } = JointMotion.DefaultResponseFrequencyHz;

    /// <summary>关节跟随最大显示速度，单位度/秒。</summary>
    public double JointMaxSpeedDegreesPerSecond { get; init; } = JointMotion.DefaultMaxSpeedDegreesPerSecond;

    /// <summary>关节跟随最大显示加速度，单位度/秒²。</summary>
    public double JointMaxAccelerationDegreesPerSecondSquared { get; init; } = JointMotion.DefaultMaxAccelerationDegreesPerSecondSquared;

    /// <summary>三维关节位置刷新频率，单位 Hz；低于渲染帧率可减轻 UI 线程压力。</summary>
    public double JointApplyRateHz { get; init; } = JointMotion.DefaultApplyRateHz;

    /// <summary>判断两份参数中的模型装配与覆盖位姿是否一致，用于区分增量切换与仅显示参数调整。</summary>
    public bool HasSameAssembly(RobotViewerOptions? other) =>
        other is not null
        && Robot == other.Robot
        && Tool == other.Tool
        && Work == other.Work
        && ArePosesEqual(ToolTcp, other.ToolTcp)
        && ArePosesEqual(WorkPose, other.WorkPose);

    /// <summary>比较两组覆盖位姿是否数值一致。</summary>
    public static bool ArePosesEqual(PoseConfiguration? first, PoseConfiguration? second)
    {
        if (ReferenceEquals(first, second)) return true;
        if (first is null || second is null) return false;
        return first.X == second.X && first.Y == second.Y && first.Z == second.Z
            && first.A == second.A && first.B == second.B && first.C == second.C;
    }
}

/// <summary>三维视口的多重采样抗锯齿、灯光着色、物理材质与分辨率档位。</summary>
public enum RenderQuality
{
    /// <summary>两倍多重采样与默认双灯，兼顾低配显卡。</summary>
    [Description("性能（2× MSAA）")]
    Performance,

    /// <summary>四倍多重采样与默认双灯。</summary>
    [Description("均衡（4× MSAA）")]
    Balanced,

    /// <summary>八倍多重采样并启用三点棚拍灯光与逐像素 Phong 着色，轮廓平滑且立体层次清晰。</summary>
    [Description("高清（8× MSAA + 灯光）")]
    High,

    /// <summary>八倍多重采样叠加三点棚拍灯光与 1.5 倍超采样；显卡不支持时由驱动自动降级。</summary>
    [Description("极致（8× MSAA + 灯光/超采样）")]
    Ultra,

    /// <summary>八倍多重采样叠加 PBR 物理材质、工业棚拍环境反射、实时方向阴影与 Filmic 色调映射，呈现写实机械质感。</summary>
    [Description("写实机械（PBR 材质/阴影）")]
    Realistic,
}

/// <summary>三维相机投影模式：支持无畸变工程正交与 26° 长焦工业产品写实透视。</summary>
public enum CameraProjectionMode
{
    /// <summary>标准正交工程视角，尺寸比例严格一致，便于读图与对位。</summary>
    [Description("正交工程视角")]
    Orthographic,

    /// <summary>26° 垂直视场角长焦透视，兼具自然纵深立体感与极低边缘畸变。</summary>
    [Description("长焦透视视角")]
    Perspective,
}

/// <summary>内置机器人型号；枚举名用于代码选择，资源标识由特性固定，所属品牌由内嵌机器人配置文件定义。</summary>
public enum RobotModelKind
{
    [ModelId("KR_10_R1420_HP")]
    KR_10_R1420_HP,

    [ModelId("KR_10_R1440-2")]
    KR_10_R1440_2,

    [ModelId("KR_20_R1810_2")]
    KR_20_R1810_2,

    [ModelId("KR_35_R1820_2")]
    KR_35_R1820_2,

    [ModelId("IRB2600_20_165")]
    IRB2600_20_165,

    [ModelId("M_20iB_25")]
    M_20iB_25,

    [ModelId("BA013N_AC01")]
    BA013N_AC01,
}

/// <summary>从内嵌配置文件读取机器人品牌及各内置模型（机器人、Tool、工装）的界面显示名称。</summary>
public static class RobotModelCatalog
{
    private static readonly Lazy<IReadOnlyDictionary<RobotModelKind, string>> Brands = new(LoadBrands);
    private static readonly Lazy<IReadOnlyDictionary<Enum, string>> DisplayNames = new(LoadDisplayNames);

    /// <summary>获取内置机器人型号配置文件中声明的控制器品牌。</summary>
    public static string GetBrand(RobotModelKind model)
        => Brands.Value.TryGetValue(model, out string? brand)
            ? brand
            : throw new InvalidOperationException($"机器人型号 {model} 未配置有效品牌。");

    /// <summary>获取内置模型枚举在配置文件中声明的显示名称，避免各界面维护重复映射。</summary>
    public static bool TryGetDisplayName(Enum value, out string displayName)
        => DisplayNames.Value.TryGetValue(value, out displayName!);

    /// <summary>从全部内置机器人配置读取控制器品牌并缓存映射表。</summary>
    private static IReadOnlyDictionary<RobotModelKind, string> LoadBrands()
    {
        var map = new Dictionary<RobotModelKind, string>();
        foreach (RobotModelKind model in Enum.GetValues<RobotModelKind>())
        {
            string modelId = ModelCatalog.GetId(model);
            RobotConfiguration config = RobotConfigurationStore.LoadBuiltIn(modelId);
            map[model] = config.Brand.Trim();
        }

        return map;
    }

    /// <summary>分别读取机器人、工具和工装的内嵌配置文件以汇总界面显示名称。</summary>
    private static IReadOnlyDictionary<Enum, string> LoadDisplayNames()
    {
        var map = new Dictionary<Enum, string>();
        foreach (RobotModelKind model in Enum.GetValues<RobotModelKind>())
        {
            var name = RobotConfigurationStore.LoadBuiltIn(ModelCatalog.GetId(model)).ModelName.Trim();
            if (!string.IsNullOrEmpty(name)) map[model] = name;
        }

        foreach (ToolKind tool in Enum.GetValues<ToolKind>())
        {
            var name = ToolConfigurationStore.LoadBuiltIn(ModelCatalog.GetId(tool)).ToolName.Trim();
            if (!string.IsNullOrEmpty(name)) map[tool] = name;
        }

        foreach (WorkKind work in Enum.GetValues<WorkKind>())
        {
            var name = WorkConfigurationStore.LoadBuiltIn(ModelCatalog.GetId(work)).WorkName.Trim();
            if (!string.IsNullOrEmpty(name)) map[work] = name;
        }

        return map;
    }
}

/// <summary>内置 Tool。</summary>
public enum ToolKind
{
    /// <summary>R边工装新激光头。</summary>
    [ModelId("R边工装新激光头")] RSideNewLaserHead,
    /// <summary>R边工装旧激光头。</summary>
    [ModelId("R边工装旧激光头")] RSideOldLaserHead,
    /// <summary>围边工装新激光头。</summary>
    [ModelId("围边工装新激光头")] SurroundNewLaserHead,
    /// <summary>围边工装旧激光头。</summary>
    [ModelId("围边工装旧激光头")] SurroundOldLaserHead,
    /// <summary>激光切割头。</summary>
    [ModelId("激光切割头")] LaserCuttingHead,
}

/// <summary>内置工装。</summary>
public enum WorkKind
{
    [Description("R边焊接工装")]
    [ModelId("R边焊接工装")] RSideWelding,
    [Description("双点焊工装")]
    [ModelId("双点焊工装")] DoubleSpotWelding,
    /// <summary>激光切割工装。</summary>
    [Description("激光切割工装")]
    [ModelId("激光切割工装")] LaserCutting,
    /// <summary>围边焊接工装。</summary>
    [Description("围边焊接工装")]
    [ModelId("围边焊接工装")] SurroundWelding,
    /// <summary>面板焊接工装。</summary>
    [Description("面板焊接工装")]
    [ModelId("面板焊接工装")] PanelWelding,
}

/// <summary>把枚举成员映射到内嵌资源目录标识，避免宿主手写字符串。</summary>
public static class ModelCatalog
{
    /// <summary>内置 Tool 枚举的第一项，作为缺失或无效工具值时的默认项。</summary>
    public static ToolKind FirstTool { get; } = Enum.GetValues<ToolKind>()[0];

    /// <summary>规范化 Tool 枚举值；未定义值统一回退到第一项。</summary>
    public static ToolKind NormalizeTool(ToolKind value) =>
        Enum.IsDefined(value) ? value : FirstTool;

    /// <summary>按枚举名称解析 Tool；为空、数字或无法识别时统一回退到第一项。</summary>
    public static ToolKind ParseToolOrFirst(string? value)
    {
        var trimmed = value?.Trim();
        return !string.IsNullOrEmpty(trimmed)
            && !int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)
            && Enum.TryParse<ToolKind>(trimmed, ignoreCase: true, out var parsed)
            && Enum.IsDefined(parsed)
            ? parsed
            : FirstTool;
    }

    /// <summary>解析内置 Tool 资源标识；枚举无效或对应资源不存在时回退到第一个可用 Tool。</summary>
    public static string ResolveToolId(ToolKind value)
    {
        var id = GetId(NormalizeTool(value));
        if (ModelResources.ToolIds.Contains(id, StringComparer.OrdinalIgnoreCase))
        {
            return id;
        }

        return ModelResources.ToolIds.Count > 0
            ? ModelResources.ToolIds[0]
            : throw new InvalidOperationException("程序中未包含任何内置 Tool 资源。");
    }

    /// <summary>读取枚举成员上的资源标识；缺少特性说明枚举与资源目录脱节。</summary>
    public static string GetId(Enum value)
    {
        var field = value.GetType().GetField(value.ToString());
        return field?.GetCustomAttribute<ModelIdAttribute>()?.Id
            ?? throw new InvalidOperationException($"枚举 {value} 没有配置模型资源标识。");
    }
}

/// <summary>标记枚举成员对应的内嵌模型目录名。</summary>
[AttributeUsage(AttributeTargets.Field)]
internal sealed class ModelIdAttribute(string id) : Attribute
{
    /// <summary>Resources 下对应目录的名称。</summary>
    public string Id { get; } = id;
}
