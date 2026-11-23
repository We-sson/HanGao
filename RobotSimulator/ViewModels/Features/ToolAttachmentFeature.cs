using RobotSimulator.Models;
using RobotSimulator.Services;

namespace RobotSimulator.ViewModels;

/// <summary>独立末端 Tool 型号切换、重载、TCP 编辑与保存功能对象。</summary>
public sealed class ToolAttachmentFeature : AttachmentFeatureBase<ToolModelDefinition, ToolConfiguration>
{
    private readonly IRobotSceneService _sceneService;
    private readonly Action _syncCoordinateVisibility;

    /// <summary>创建 Tool 功能对象，注入可用工具列表及宿主场景协调回调。</summary>
    public ToolAttachmentFeature(
        IReadOnlyList<ToolModelDefinition> models,
        IRobotSceneService sceneService,
        Func<bool> canOperate,
        Func<Func<Task>, Action, Task> runBusyAsync,
        Func<IProgress<RobotLoadProgress>> createProgress,
        Action syncCoordinateVisibility,
        Action<string> setStatusMessage,
        Action<Exception, string> reportError)
        : base(models, canOperate, runBusyAsync, createProgress, setStatusMessage, reportError, "尚未安装 Tool")
    {
        _sceneService = sceneService;
        _syncCoordinateVisibility = syncCoordinateVisibility;
    }

    /// <inheritdoc />
    protected override string UninstalledName => "未安装 Tool";
    /// <inheritdoc />
    protected override string UninstalledStatus => "未安装 Tool";
    /// <inheritdoc />
    protected override string InitialLoadFailedStatus => "Tool 加载失败，可重新载入";
    /// <inheritdoc />
    protected override string InitialLoadFailedTitle => "Tool 载入失败";
    /// <inheritdoc />
    protected override string SwitchSucceededMessage => "Tool 已更新，机器人当前姿态保持不变。";
    /// <inheritdoc />
    protected override string SwitchFailedTitle => "切换 Tool 失败";
    /// <inheritdoc />
    protected override string ReloadFailedTitle => "重新载入 Tool 失败";
    /// <inheritdoc />
    protected override string SaveSucceededPrefix => "Tool 配置已保存";
    /// <inheritdoc />
    protected override string SaveFailedTitle => "保存 Tool 失败";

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

    /// <inheritdoc />
    protected override ToolConfiguration GetModelConfiguration(ToolModelDefinition model) => model.Configuration;
    /// <inheritdoc />
    protected override string GetModelId(ToolModelDefinition model) => model.Id;
    /// <inheritdoc />
    protected override string GetConfigurationPath(ToolModelDefinition model) => model.ConfigurationPath;
    /// <inheritdoc />
    protected override string GetConfigurationDisplayName(ToolConfiguration configuration) => configuration.ToolName;
    /// <inheritdoc />
    protected override PoseConfiguration GetConfigurationPose(ToolConfiguration configuration) => configuration.Tcp;
    /// <inheritdoc />
    protected override string FormatInstalledStatus(string displayName) => $"已安装：{displayName}";
    /// <inheritdoc />
    protected override ToolConfiguration LoadFromDisk(string path) => ToolConfigurationStore.Load(path);
    /// <inheritdoc />
    protected override void SaveToDisk(string path, ToolConfiguration configuration) => ToolConfigurationStore.Save(path, configuration);
    /// <inheritdoc />
    protected override Task LoadIntoSceneAsync(ToolModelDefinition model, ToolConfiguration configuration, IProgress<RobotLoadProgress> progress)
        => _sceneService.LoadToolAsync(model.Id, configuration, progress);

    /// <summary>Tool 切换或重载完成后同步 TCP 位姿和坐标轴可见性。</summary>
    protected override void OnLoaded()
    {
        ApplyPose();
        _syncCoordinateVisibility();
    }
}
