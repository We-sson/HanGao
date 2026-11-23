namespace RobotSimulator.Models;

/// <summary>属于工具本身的独立配置，可用于任意机器人；现场只需调整 TCP。</summary>
public sealed class ToolConfiguration
{
    /// <summary>工具下拉框显示名称。</summary>
    public required string ToolName { get; init; }
    /// <summary>当前工具资源目录中的 STEP 文件名，模型仍然内嵌。</summary>
    public required string ModelFile { get; init; }
    /// <summary>相对于安装法兰的工具中心，XYZ 为 mm，ABC 为度。</summary>
    public required PoseConfiguration Tcp { get; init; }
}

/// <summary>独立工具记录，切换机器人时仍使用同一份工具配置。</summary>
/// <param name="Id">Resources/Tools 中的工具目录名。</param>
/// <param name="ConfigurationPath">程序目录中可编辑 tool.json 的路径。</param>
/// <param name="Configuration">发现工具时读取的配置，重载时再次读取外部文件。</param>
public sealed record ToolModelDefinition(string Id, string ConfigurationPath, ToolConfiguration Configuration)
{
    /// <summary>工具下拉框显示的友好名称。</summary>
    public string DisplayName => Configuration.ToolName;
}

/// <summary>只生成、读取和保存独立 tool.json，不处理机器人参数或旧格式。</summary>
public static class ToolConfigurationStore
{
    private static readonly AttachmentStoreDescriptor<ToolConfiguration, ToolModelDefinition> Descriptor = new(
        KindLabel: "Tool",
        ExtensionSuffix: ".tool.json",
        PoseLabel: "Tool TCP",
        GetIds: () => ModelResources.ToolIds,
        GetModelFile: ModelResources.GetToolModelFile,
        OpenBuiltIn: ModelResources.OpenTool,
        GetName: configuration => configuration.ToolName,
        GetModelFileName: configuration => configuration.ModelFile,
        GetPose: configuration => configuration.Tcp,
        CreateDefinition: (id, path, configuration) => new ToolModelDefinition(id, path, configuration));

    /// <summary>读取内置工具默认设置，用于首次生成或配置文件被删除后的恢复。</summary>
    public static ToolConfiguration LoadBuiltIn(string toolId) =>
        AttachmentConfigurationStore.LoadBuiltIn(Descriptor, toolId);

    /// <summary>读取工具外部配置，调用方负责提示格式和参数错误。</summary>
    public static ToolConfiguration Load(string path) =>
        AttachmentConfigurationStore.Load(Descriptor, path);

    /// <summary>只为缺失配置生成默认文件；不可用的工具单独报告并跳过，已有文件不覆盖。</summary>
    public static IReadOnlyList<ToolModelDefinition> Discover(string toolsRoot, Action<string>? reportWarning = null) =>
        AttachmentConfigurationStore.Discover(Descriptor, toolsRoot, reportWarning);

    /// <summary>先校验，再写临时文件并替换正式文件，避免失败时破坏原配置。</summary>
    public static void Save(string path, ToolConfiguration configuration) =>
        AttachmentConfigurationStore.Save(Descriptor, path, configuration);

    /// <summary>检查名称、模型文件名和 TCP 数值，拒绝将 NaN 或无穷大写入配置。</summary>
    internal static void Validate(ToolConfiguration configuration) =>
        AttachmentConfigurationStore.Validate(Descriptor, configuration);
}
