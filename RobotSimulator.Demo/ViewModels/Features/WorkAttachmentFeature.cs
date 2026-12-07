using RobotSimulator.Models;
using RobotSimulator.Services;

namespace RobotSimulator.ViewModels;

/// <summary>独立工装型号切换、重载、基坐标安装位姿编辑与保存功能对象。</summary>
public sealed class WorkAttachmentFeature : AttachmentFeatureBase<WorkModelDefinition, WorkConfiguration>
{
    private readonly IRobotSceneService _sceneService;

    /// <summary>创建工装功能对象，注入可用工装列表、三维场景服务与宿主协调器。</summary>
    internal WorkAttachmentFeature(
        IReadOnlyList<WorkModelDefinition> models,
        IRobotSceneService sceneService,
        ISimulatorCoordinator coordinator)
        : base(models, coordinator, CreateDescriptor(sceneService))
    {
        _sceneService = sceneService;
    }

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

    private static AttachmentFeatureDescriptor<WorkModelDefinition, WorkConfiguration> CreateDescriptor(
        IRobotSceneService sceneService) => new()
    {
        InitialStatus = "尚未安装工装",
        UninstalledName = "未安装工装",
        UninstalledStatus = "未安装工装",
        InitialLoadFailedStatus = "工装加载失败，可重新载入",
        InitialLoadFailedTitle = "工装载入失败",
        SwitchSucceededMessage = "工装已更新，机器人当前姿态和 Tool 保持不变。",
        SwitchFailedTitle = "切换工装失败",
        ReloadFailedTitle = "重新载入工装失败",
        SaveSucceededPrefix = "工装配置已保存",
        SaveFailedTitle = "保存工装失败",
        GetModelConfiguration = model => model.Configuration,
        GetModelId = model => model.Id,
        GetConfigurationPath = model => model.ConfigurationPath,
        GetConfigurationDisplayName = configuration => configuration.WorkName,
        GetConfigurationPose = configuration => configuration.Pose,
        FormatInstalledStatus = displayName => $"已安装：{displayName}（机器人基坐标）",
        LoadFromDisk = WorkConfigurationStore.Load,
        SaveToDisk = WorkConfigurationStore.Save,
        LoadIntoSceneAsync = (model, configuration, progress) =>
            sceneService.LoadWorkAsync(model.Id, configuration, progress),
    };
}
