using System.Text.Json;
using System.Text.Json.Serialization;

namespace RobotSimulator.Models;

/// <summary>描述附件（工具或工装）配置的存取规则与校验委托，避免 Tool/Work 存储重复实现。</summary>
internal sealed record AttachmentStoreDescriptor<TConfig, TModel>(
    string KindLabel,
    string ExtensionSuffix,
    string PoseLabel,
    Func<IEnumerable<string>> GetIds,
    Func<string, string> GetModelFile,
    Func<string, string, Stream> OpenBuiltIn,
    Func<TConfig, string> GetName,
    Func<TConfig, string> GetModelFileName,
    Func<TConfig, PoseConfiguration?> GetPose,
    Func<string, string, TConfig, TModel> CreateDefinition);

/// <summary>提供附件配置的统一 JSON 序列化、原子写入、内置加载、目录发现与基础校验。</summary>
internal static class AttachmentConfigurationStore
{
    /// <summary>统一的配置文件 JSON 序列化选项。</summary>
    internal static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    /// <summary>先写入同目录临时文件再覆盖目标文件，避免写入中断破坏原 JSON 配置。</summary>
    internal static void WriteJsonAtomically<T>(string path, T value, bool ensureDirectory = true)
    {
        if (ensureDirectory) Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temporaryPath = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(value, JsonOptions));
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally { File.Delete(temporaryPath); }
    }

    /// <summary>从内嵌资源加载指定标识的默认附件配置并校验。</summary>
    internal static TConfig LoadBuiltIn<TConfig, TModel>(AttachmentStoreDescriptor<TConfig, TModel> descriptor, string id)
    {
        var modelFile = descriptor.GetModelFile(id);
        using var stream = descriptor.OpenBuiltIn(id, GetConfigurationFileName(descriptor, modelFile));
        var configuration = Read(descriptor, stream);
        if (!string.Equals(descriptor.GetModelFileName(configuration), modelFile, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"{descriptor.KindLabel} {id} 的配置必须引用同名模型 {modelFile}。");
        return configuration;
    }

    /// <summary>从外部 JSON 文件读取附件配置并验证文件名和数值范围。</summary>
    internal static TConfig Load<TConfig, TModel>(AttachmentStoreDescriptor<TConfig, TModel> descriptor, string path)
    {
        using var stream = File.OpenRead(path);
        var configuration = Read(descriptor, stream);
        ValidateFileName(descriptor, path, configuration);
        return configuration;
    }

    /// <summary>扫描内嵌目录，为缺失配置文件生成默认副本并返回可用定义列表，损坏配置仅上报警告并跳过。</summary>
    internal static IReadOnlyList<TModel> Discover<TConfig, TModel>(AttachmentStoreDescriptor<TConfig, TModel> descriptor, string root, Action<string>? reportWarning = null)
    {
        var models = new List<TModel>();
        foreach (var id in descriptor.GetIds())
        {
            var defaults = LoadBuiltIn(descriptor, id);
            var path = Path.Combine(root, id, GetConfigurationFileName(descriptor, descriptor.GetModelFileName(defaults)));
            try
            {
                if (!File.Exists(path)) Save(descriptor, path, defaults);
                models.Add(descriptor.CreateDefinition(id, path, Load(descriptor, path)));
            }
            catch (Exception exception) when (exception is JsonException or InvalidDataException or IOException or UnauthorizedAccessException)
            {
                reportWarning?.Invoke($"{descriptor.KindLabel} {id} 配置不可用，已跳过：{Path.GetFullPath(path)}\n{exception.Message}");
            }
        }
        return models;
    }

    /// <summary>校验附件名称、文件名和位姿后再执行原子写入。</summary>
    internal static void Save<TConfig, TModel>(AttachmentStoreDescriptor<TConfig, TModel> descriptor, string path, TConfig configuration)
    {
        Validate(descriptor, configuration);
        ValidateFileName(descriptor, path, configuration);
        WriteJsonAtomically(path, configuration);
    }

    /// <summary>校验附件名称、STEP 模型文件名和六维位姿有限性。</summary>
    internal static void Validate<TConfig, TModel>(AttachmentStoreDescriptor<TConfig, TModel> descriptor, TConfig configuration)
    {
        var name = descriptor.GetName(configuration);
        var modelFile = descriptor.GetModelFileName(configuration);
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(modelFile))
            throw new InvalidDataException($"{descriptor.KindLabel} 名称和模型资源文件名不能为空。");
        if (modelFile.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || !modelFile.EndsWith(".STEP", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(Path.GetFileNameWithoutExtension(modelFile)))
            throw new InvalidDataException($"{descriptor.KindLabel} 模型必须是本目录中的 STEP 文件名。");
        var pose = descriptor.GetPose(configuration);
        if (pose is null || !pose.IsFinite()) throw new InvalidDataException($"{descriptor.PoseLabel} 的 XYZ/ABC 必须是有限数值。");
    }

    /// <summary>反序列化 JSON 配置流并在返回前执行合法性校验。</summary>
    private static TConfig Read<TConfig, TModel>(AttachmentStoreDescriptor<TConfig, TModel> descriptor, Stream stream)
    {
        var configuration = JsonSerializer.Deserialize<TConfig>(stream, JsonOptions) ?? throw new InvalidDataException($"{descriptor.KindLabel} 配置内容为空。");
        Validate(descriptor, configuration);
        return configuration;
    }

    /// <summary>根据 STEP 模型文件名推算同名的 JSON 配置文件名。</summary>
    private static string GetConfigurationFileName<TConfig, TModel>(AttachmentStoreDescriptor<TConfig, TModel> descriptor, string modelFile) =>
        $"{Path.GetFileNameWithoutExtension(modelFile)}{descriptor.ExtensionSuffix}";

    /// <summary>核对磁盘配置文件名是否与配置内声明的 STEP 模型名一致，防止张冠李戴。</summary>
    private static void ValidateFileName<TConfig, TModel>(AttachmentStoreDescriptor<TConfig, TModel> descriptor, string path, TConfig configuration)
    {
        var modelFile = descriptor.GetModelFileName(configuration);
        var expected = GetConfigurationFileName(descriptor, modelFile);
        if (!string.Equals(Path.GetFileName(path), expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"{descriptor.KindLabel} 配置必须与模型同名：{modelFile} 对应 {expected}。");
    }
}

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
        "Tool", ".tool.json", "Tool TCP", () => ModelResources.ToolIds, ModelResources.GetToolModelFile, ModelResources.OpenTool,
        c => c.ToolName, c => c.ModelFile, c => c.Tcp, (id, path, c) => new ToolModelDefinition(id, path, c));

    /// <summary>读取内置工具默认设置，用于首次生成或配置文件被删除后的恢复。</summary>
    public static ToolConfiguration LoadBuiltIn(string toolId) => AttachmentConfigurationStore.LoadBuiltIn(Descriptor, toolId);
    /// <summary>读取工具外部配置，调用方负责提示格式和参数错误。</summary>
    public static ToolConfiguration Load(string path) => AttachmentConfigurationStore.Load(Descriptor, path);
    /// <summary>只为缺失配置生成默认文件；不可用的工具单独报告并跳过，已有文件不覆盖。</summary>
    public static IReadOnlyList<ToolModelDefinition> Discover(string toolsRoot, Action<string>? reportWarning = null) => AttachmentConfigurationStore.Discover(Descriptor, toolsRoot, reportWarning);
    /// <summary>先校验，再写临时文件并替换正式文件，避免失败时破坏原配置。</summary>
    public static void Save(string path, ToolConfiguration configuration) => AttachmentConfigurationStore.Save(Descriptor, path, configuration);
    /// <summary>检查名称、模型文件名和 TCP 数值，拒绝将 NaN 或无穷大写入配置。</summary>
    internal static void Validate(ToolConfiguration configuration) => AttachmentConfigurationStore.Validate(Descriptor, configuration);
}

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
        "工装", ".work.json", "工装安装位置", () => ModelResources.WorkIds, ModelResources.GetWorkModelFile, ModelResources.OpenWork,
        c => c.WorkName, c => c.ModelFile, c => c.Pose, (id, path, c) => new WorkModelDefinition(id, path, c));

    /// <summary>读取内置工装默认设置，用于首次生成或配置损坏后的手动恢复参考。</summary>
    public static WorkConfiguration LoadBuiltIn(string workId) => AttachmentConfigurationStore.LoadBuiltIn(Descriptor, workId);
    /// <summary>读取工装外部配置，调用方负责提示格式和参数错误。</summary>
    public static WorkConfiguration Load(string path) => AttachmentConfigurationStore.Load(Descriptor, path);
    /// <summary>不可用的工装单独报告并跳过，不覆盖原文件或回退到默认安装位姿。</summary>
    public static IReadOnlyList<WorkModelDefinition> Discover(string workRoot, Action<string>? reportWarning = null) => AttachmentConfigurationStore.Discover(Descriptor, workRoot, reportWarning);
    /// <summary>先校验工装名称、模型文件名和位姿有限性，再原子写盘保存。</summary>
    public static void Save(string path, WorkConfiguration configuration) => AttachmentConfigurationStore.Save(Descriptor, path, configuration);
    /// <summary>检查工装名称、模型文件名与安装位姿，拒绝写入 NaN 或无穷大。</summary>
    internal static void Validate(WorkConfiguration configuration) => AttachmentConfigurationStore.Validate(Descriptor, configuration);
}
