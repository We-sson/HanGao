using System.IO;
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
    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    /// <summary>先写入同目录临时文件再覆盖目标文件，避免写入中断破坏原 JSON 配置。</summary>
    internal static void WriteJsonAtomically<T>(string path, T value, bool ensureDirectory = true)
    {
        if (ensureDirectory)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        }

        var temporaryPath = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(value, JsonOptions));
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporaryPath);
        }
    }

    /// <summary>从内嵌资源加载指定标识的默认附件配置并校验。</summary>
    internal static TConfig LoadBuiltIn<TConfig, TModel>(
        AttachmentStoreDescriptor<TConfig, TModel> descriptor,
        string id)
    {
        var modelFile = descriptor.GetModelFile(id);
        using var stream = descriptor.OpenBuiltIn(id, GetConfigurationFileName(descriptor, modelFile));
        var configuration = Read(descriptor, stream);
        if (!string.Equals(descriptor.GetModelFileName(configuration), modelFile, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"{descriptor.KindLabel} {id} 的配置必须引用同名模型 {modelFile}。");
        }

        return configuration;
    }

    /// <summary>从外部 JSON 文件读取附件配置并验证文件名和数值范围。</summary>
    internal static TConfig Load<TConfig, TModel>(
        AttachmentStoreDescriptor<TConfig, TModel> descriptor,
        string path)
    {
        using var stream = File.OpenRead(path);
        var configuration = Read(descriptor, stream);
        ValidateFileName(descriptor, path, configuration);
        return configuration;
    }

    /// <summary>扫描内嵌目录，为缺失配置文件生成默认副本并返回可用定义列表，损坏配置仅上报警告并跳过。</summary>
    internal static IReadOnlyList<TModel> Discover<TConfig, TModel>(
        AttachmentStoreDescriptor<TConfig, TModel> descriptor,
        string root,
        Action<string>? reportWarning = null)
    {
        var models = new List<TModel>();
        foreach (var id in descriptor.GetIds())
        {
            var defaults = LoadBuiltIn(descriptor, id);
            var path = Path.Combine(root, id, GetConfigurationFileName(descriptor, descriptor.GetModelFileName(defaults)));
            try
            {
                if (!File.Exists(path))
                {
                    Save(descriptor, path, defaults);
                }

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
    internal static void Save<TConfig, TModel>(
        AttachmentStoreDescriptor<TConfig, TModel> descriptor,
        string path,
        TConfig configuration)
    {
        Validate(descriptor, configuration);
        ValidateFileName(descriptor, path, configuration);
        WriteJsonAtomically(path, configuration);
    }

    /// <summary>校验附件名称、STEP 模型文件名和六维位姿有限性。</summary>
    internal static void Validate<TConfig, TModel>(
        AttachmentStoreDescriptor<TConfig, TModel> descriptor,
        TConfig configuration)
    {
        var name = descriptor.GetName(configuration);
        var modelFile = descriptor.GetModelFileName(configuration);
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(modelFile))
        {
            throw new InvalidDataException($"{descriptor.KindLabel} 名称和模型资源文件名不能为空。");
        }

        if (modelFile.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || !modelFile.EndsWith(".STEP", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(Path.GetFileNameWithoutExtension(modelFile)))
        {
            throw new InvalidDataException($"{descriptor.KindLabel} 模型必须是本目录中的 STEP 文件名。");
        }

        var pose = descriptor.GetPose(configuration);
        if (pose is null || !pose.IsFinite())
        {
            throw new InvalidDataException($"{descriptor.PoseLabel} 的 XYZ/ABC 必须是有限数值。");
        }
    }

    /// <summary>反序列化 JSON 配置流并在返回前执行合法性校验。</summary>
    private static TConfig Read<TConfig, TModel>(
        AttachmentStoreDescriptor<TConfig, TModel> descriptor,
        Stream stream)
    {
        var configuration = JsonSerializer.Deserialize<TConfig>(stream, JsonOptions)
            ?? throw new InvalidDataException($"{descriptor.KindLabel} 配置内容为空。");
        Validate(descriptor, configuration);
        return configuration;
    }

    /// <summary>根据 STEP 模型文件名推算同名的 JSON 配置文件名。</summary>
    private static string GetConfigurationFileName<TConfig, TModel>(
        AttachmentStoreDescriptor<TConfig, TModel> descriptor,
        string modelFile) =>
        $"{Path.GetFileNameWithoutExtension(modelFile)}{descriptor.ExtensionSuffix}";

    /// <summary>核对磁盘配置文件名是否与配置内声明的 STEP 模型名一致，防止张冠李戴。</summary>
    private static void ValidateFileName<TConfig, TModel>(
        AttachmentStoreDescriptor<TConfig, TModel> descriptor,
        string path,
        TConfig configuration)
    {
        var modelFile = descriptor.GetModelFileName(configuration);
        var expected = GetConfigurationFileName(descriptor, modelFile);
        if (!string.Equals(Path.GetFileName(path), expected, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"{descriptor.KindLabel} 配置必须与模型同名：{modelFile} 对应 {expected}。");
        }
    }
}
