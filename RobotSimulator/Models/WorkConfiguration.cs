namespace RobotSimulator.Models;

/// <summary>独立工装的模型和安装位姿，坐标相对于机器人基坐标。</summary>
public sealed class WorkConfiguration
{
    /// <summary>工装下拉框显示名称。</summary>
    public required string WorkName { get; init; }
    /// <summary>当前工装资源目录中的 STEP 文件名，模型仍然内嵌。</summary>
    public required string ModelFile { get; init; }
    /// <summary>整体安装位姿：XYZ 为 mm，ABC 为度；全零保留 STEP 原有摆放。</summary>
    public required PoseConfiguration Pose { get; init; }
}

/// <summary>每套工装独立保存安装位置，可搭配不同机器人与 Tool。</summary>
public sealed record WorkModelDefinition(string Id, string ConfigurationPath, WorkConfiguration Configuration)
{
    /// <summary>工装下拉框显示的友好名称。</summary>
    public string DisplayName => Configuration.WorkName;
}

/// <summary>工装采用与 STEP 同名的 work.json；首次生成默认配置，已有配置不覆盖。</summary>
public static class WorkConfigurationStore
{
    private static readonly AttachmentStoreDescriptor<WorkConfiguration, WorkModelDefinition> Descriptor = new(
        KindLabel: "工装",
        ExtensionSuffix: ".work.json",
        PoseLabel: "工装安装位置",
        GetIds: () => ModelResources.WorkIds,
        GetModelFile: ModelResources.GetWorkModelFile,
        OpenBuiltIn: ModelResources.OpenWork,
        GetName: configuration => configuration.WorkName,
        GetModelFileName: configuration => configuration.ModelFile,
        GetPose: configuration => configuration.Pose,
        CreateDefinition: (id, path, configuration) => new WorkModelDefinition(id, path, configuration));

    /// <summary>读取内置工装默认设置，用于首次生成或配置损坏后的手动恢复参考。</summary>
    public static WorkConfiguration LoadBuiltIn(string workId) =>
        AttachmentConfigurationStore.LoadBuiltIn(Descriptor, workId);

    /// <summary>读取工装外部配置，调用方负责提示格式和参数错误。</summary>
    public static WorkConfiguration Load(string path) =>
        AttachmentConfigurationStore.Load(Descriptor, path);

    /// <summary>不可用的工装单独报告并跳过，不覆盖原文件或回退到默认安装位姿。</summary>
    public static IReadOnlyList<WorkModelDefinition> Discover(string workRoot, Action<string>? reportWarning = null) =>
        AttachmentConfigurationStore.Discover(Descriptor, workRoot, reportWarning);

    /// <summary>先校验工装名称、模型文件名和位姿有限性，再原子写盘保存。</summary>
    public static void Save(string path, WorkConfiguration configuration) =>
        AttachmentConfigurationStore.Save(Descriptor, path, configuration);

    /// <summary>检查工装名称、模型文件名与安装位姿，拒绝写入 NaN 或无穷大。</summary>
    internal static void Validate(WorkConfiguration configuration) =>
        AttachmentConfigurationStore.Validate(Descriptor, configuration);
}
