using RobotSimulator.Models;
using RobotSimulator.Services;

namespace RobotSimulator.ViewModels;

/// <summary>独立工装型号切换、重载、基坐标安装位姿编辑与保存功能对象。</summary>
public sealed class WorkAttachmentFeature : AttachmentFeatureBase<WorkModelDefinition, WorkConfiguration>
{
    private readonly IRobotSceneService _sceneService;

    /// <summary>创建工装功能对象，注入可用工装列表及宿主场景协调回调。</summary>
    public WorkAttachmentFeature(
        IReadOnlyList<WorkModelDefinition> models,
        IRobotSceneService sceneService,
        Func<bool> canOperate,
        Func<Func<Task>, Action, Task> runBusyAsync,
        Func<IProgress<RobotLoadProgress>> createProgress,
        Action<string> setStatusMessage,
        Action<Exception, string> reportError)
        : base(models, canOperate, runBusyAsync, createProgress, setStatusMessage, reportError, "尚未安装工装")
    {
        _sceneService = sceneService;
    }

    /// <inheritdoc />
    protected override string UninstalledName => "未安装工装";
    /// <inheritdoc />
    protected override string UninstalledStatus => "未安装工装";
    /// <inheritdoc />
    protected override string InitialLoadFailedStatus => "工装加载失败，可重新载入";
    /// <inheritdoc />
    protected override string InitialLoadFailedTitle => "工装载入失败";
    /// <inheritdoc />
    protected override string SwitchSucceededMessage => "工装已更新，机器人当前姿态和 Tool 保持不变。";
    /// <inheritdoc />
    protected override string SwitchFailedTitle => "切换工装失败";
    /// <inheritdoc />
    protected override string ReloadFailedTitle => "重新载入工装失败";
    /// <inheritdoc />
    protected override string SaveSucceededPrefix => "工装配置已保存";
    /// <inheritdoc />
    protected override string SaveFailedTitle => "保存工装失败";

    /// <summary>导出独立工装配置，不写入机器人与 Tool 参数。</summary>
    public override WorkConfiguration ToConfiguration() => new()
    {
        WorkName = Configuration?.WorkName ?? throw new InvalidOperationException("未选择工装。"),
        ModelFile = Configuration.ModelFile,
        Pose = ClonePose()
    };

    /// <summary>仅在允许编辑当前工装且六个安装位姿数值均有限时同步场景位置。</summary>
    protected override void OnPoseEdited()
    {
        if (CanEdit && Pose.IsFinite())
        {
            _sceneService.SetWorkPose(ClonePose());
        }
    }

    /// <inheritdoc />
    protected override WorkConfiguration GetModelConfiguration(WorkModelDefinition model) => model.Configuration;
    /// <inheritdoc />
    protected override string GetModelId(WorkModelDefinition model) => model.Id;
    /// <inheritdoc />
    protected override string GetConfigurationPath(WorkModelDefinition model) => model.ConfigurationPath;
    /// <inheritdoc />
    protected override string GetConfigurationDisplayName(WorkConfiguration configuration) => configuration.WorkName;
    /// <inheritdoc />
    protected override PoseConfiguration GetConfigurationPose(WorkConfiguration configuration) => configuration.Pose;
    /// <inheritdoc />
    protected override string FormatInstalledStatus(string displayName) => $"已安装：{displayName}（机器人基坐标）";
    /// <inheritdoc />
    protected override WorkConfiguration LoadFromDisk(string path) => WorkConfigurationStore.Load(path);
    /// <inheritdoc />
    protected override void SaveToDisk(string path, WorkConfiguration configuration) => WorkConfigurationStore.Save(path, configuration);
    /// <inheritdoc />
    protected override Task LoadIntoSceneAsync(WorkModelDefinition model, WorkConfiguration configuration, IProgress<RobotLoadProgress> progress)
        => _sceneService.LoadWorkAsync(model.Id, configuration, progress);

    /// <summary>工装切换或重载完成后同步其在机器人基坐标下的安装位姿。</summary>
    protected override void OnLoaded() => ApplyPose();
}
