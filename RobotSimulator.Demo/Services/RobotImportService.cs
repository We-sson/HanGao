using System.IO;
using System.Text.Json;
using RobotSimulator.Models;

namespace RobotSimulator.Services;

/// <summary>开发工具的源文件入口，不参与仿真运行时的机器人发现。</summary>
public static class RobotImportService
{
    /// <summary>根据源模型目录名生成同名的 <c>.robot.json</c> 配置文件路径。</summary>
    public static string GetConfigurationPath(string directory) =>
        Path.Combine(directory, $"{new DirectoryInfo(directory).Name}.robot.json");

    /// <summary>枚举源目录中全部 STEP 文件名，用于向导下拉框绑定。</summary>
    public static IReadOnlyList<string> GetModelFiles(string directory)
    {
        if (!Directory.Exists(directory)) throw new DirectoryNotFoundException("请选择存在的机器人源模型目录。");
        return Directory.EnumerateFiles(directory)
            .Where(path => Path.GetExtension(path).Equals(".STEP", StringComparison.OrdinalIgnoreCase))
            .Select(Path.GetFileName).OfType<string>().Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>若源目录已存在 <c>.robot.json</c> 则加载并校验以回填向导表单；不存在则返回 null。</summary>
    public static RobotConfiguration? LoadExisting(string directory)
    {
        var path = GetConfigurationPath(directory);
        if (!File.Exists(path)) return null;
        using var stream = File.OpenRead(path);
        var configuration = JsonSerializer.Deserialize<RobotConfiguration>(stream, AttachmentConfigurationStore.JsonOptions)
            ?? throw new InvalidDataException("机器人配置为空，请检查源文件。");
        RobotConfigurationStore.Validate(configuration);
        return configuration;
    }

    /// <summary>确认 Base 与 J1～J6 共七个互不重复的有效 STEP 文件。</summary>
    public static void ValidateFiles(string directory, string baseFile, IEnumerable<string> jointFiles)
    {
        var files = new[] { baseFile }.Concat(jointFiles).ToArray();
        if (files.Length != 7 || files.Distinct(StringComparer.OrdinalIgnoreCase).Count() != 7)
            throw new InvalidDataException("请分别为 Base 和 J1～J6 选择七个不同的 STEP 文件。");
        foreach (var file in files)
            ValidateFile(directory, file);
    }

    /// <summary>校验单个 STEP 文件名合法且存在于源目录中、文件大小非零。</summary>
    internal static void ValidateFile(string directory, string file)
    {
        if (string.IsNullOrWhiteSpace(file) || Path.GetFileName(file) != file
            || !Path.GetExtension(file).Equals(".STEP", StringComparison.OrdinalIgnoreCase)
            || !File.Exists(Path.Combine(directory, file)))
            throw new InvalidDataException($"源目录中缺少 STEP 文件：{file}。");
        if (new FileInfo(Path.Combine(directory, file)).Length == 0)
            throw new InvalidDataException($"STEP 文件为空：{file}。");
    }

    /// <summary>校验机器人运动链与七个源 STEP 文件后，原子写入源目录的 <c>.robot.json</c>。</summary>
    public static string Save(string directory, RobotConfiguration configuration)
    {
        RobotConfigurationStore.Validate(configuration);
        ValidateFiles(directory, configuration.BaseFile, configuration.Joints.Select(joint => joint.ModelFile));
        var path = GetConfigurationPath(directory);
        AttachmentConfigurationStore.WriteJsonAtomically(path, configuration, ensureDirectory: false);
        return path;
    }
}
