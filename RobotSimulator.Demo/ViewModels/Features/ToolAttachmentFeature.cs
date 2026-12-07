using RobotSimulator.Models;
using RobotSimulator.Services;

namespace RobotSimulator.ViewModels;

/// <summary>独立末端 Tool 型号切换、重载、TCP 编辑与保存功能对象。</summary>
public sealed class ToolAttachmentFeature : AttachmentFeatureBase<ToolModelDefinition, ToolConfiguration>
{
    private readonly IRobotSceneService _sceneService;
    private readonly ISimulatorCoordinator _coordinator;

    /// <summary>创建 Tool 功能对象，注入可用工具列表、三维场景服务与宿主协调器。</summary>
    internal ToolAttachmentFeature(
        IReadOnlyList<ToolModelDefinition> models,
        IRobotSceneService sceneService,
        ISimulatorCoordinator coordinator)
        : base(models, coordinator, CreateDescriptor(sceneService))
    {
        _sceneService = sceneService;
        _coordinator = coordinator;
    }

    /// <summary>导出独立工具配置，机器人参数不会进入保存结果。</summary>
    public override ToolConfiguration ToConfiguration() => new()
    {
        ToolName = Configuration?.ToolName ?? throw new InvalidOperationException("未选择 Tool。"),
        ModelFile = Configuration.ModelFile,
        Tcp = ClonePose()
    };

    /// <summary>仅在场景已加载且六个 TCP 数值均有限时同步坐标轴，避免传入非法值。</summary>
    protected override void OnPoseEdited()
    {
        if (CanOperateHost && Pose.IsFinite())
        {
            _sceneService.SetToolTcp(ClonePose());
        }
    }

    /// <summary>Tool 切换或重载完成后同步 TCP 位姿和坐标轴可见性。</summary>
    protected override void OnLoaded()
    {
        base.OnLoaded();
        _coordinator.SyncCoordinateVisibility();
    }

    private static AttachmentFeatureDescriptor<ToolModelDefinition, ToolConfiguration> CreateDescriptor(
        IRobotSceneService sceneService) => new()
    {
        InitialStatus = "尚未安装 Tool",
        UninstalledName = "未安装 Tool",
        UninstalledStatus = "未安装 Tool",
        InitialLoadFailedStatus = "Tool 加载失败，可重新载入",
        InitialLoadFailedTitle = "Tool 载入失败",
        SwitchSucceededMessage = "Tool 已更新，机器人当前姿态保持不变。",
        SwitchFailedTitle = "切换 Tool 失败",
        ReloadFailedTitle = "重新载入 Tool 失败",
        SaveSucceededPrefix = "Tool 配置已保存",
        SaveFailedTitle = "保存 Tool 失败",
        GetModelConfiguration = model => model.Configuration,
        GetModelId = model => model.Id,
        GetConfigurationPath = model => model.ConfigurationPath,
        GetConfigurationDisplayName = configuration => configuration.ToolName,
        GetConfigurationPose = configuration => configuration.Tcp,
        FormatInstalledStatus = displayName => $"已安装：{displayName}",
        LoadFromDisk = ToolConfigurationStore.Load,
        SaveToDisk = ToolConfigurationStore.Save,
        LoadIntoSceneAsync = (model, configuration, progress) =>
            sceneService.LoadToolAsync(model.Id, configuration, progress),
    };
}
