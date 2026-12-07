using System.Runtime.CompilerServices;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RobotSimulator.Models;
using RobotSimulator.Services;

namespace RobotSimulator.ViewModels;

/// <summary>三维位姿编辑功能基类，封装 X/Y/Z/A/B/C 数值读写、有限性约束前过滤和变化同步。</summary>
public abstract class PoseFeatureBase : ObservableObject
{
    private PoseConfiguration _pose = new();

    /// <summary>获取内部持有的可编辑位姿对象。</summary>
    internal PoseConfiguration Pose => _pose;

    /// <summary>X 平移或偏移，单位 mm。</summary>
    public double X { get => _pose.X; set => SetPoseComponent(_pose.X, value, v => _pose.X = v); }

    /// <summary>Y 平移或偏移，单位 mm。</summary>
    public double Y { get => _pose.Y; set => SetPoseComponent(_pose.Y, value, v => _pose.Y = v); }

    /// <summary>Z 平移或偏移，单位 mm。</summary>
    public double Z { get => _pose.Z; set => SetPoseComponent(_pose.Z, value, v => _pose.Z = v); }

    /// <summary>绕 Z 轴旋转的 A 角，单位度。</summary>
    public double A { get => _pose.A; set => SetPoseComponent(_pose.A, value, v => _pose.A = v); }

    /// <summary>绕 Y 轴旋转的 B 角，单位度。</summary>
    public double B { get => _pose.B; set => SetPoseComponent(_pose.B, value, v => _pose.B = v); }

    /// <summary>绕 X 轴旋转的 C 角，单位度。</summary>
    public double C { get => _pose.C; set => SetPoseComponent(_pose.C, value, v => _pose.C = v); }

    /// <summary>克隆当前六自由度位姿，避免与外部配置对象共享可变实例。</summary>
    public PoseConfiguration ClonePose() => _pose.Clone();

    /// <summary>应用位姿变化到对应的三维场景部件。</summary>
    public void ApplyPose() => OnPoseEdited();

    /// <summary>载入外部位姿副本并通知全部位姿绑定刷新。</summary>
    protected void LoadPose(PoseConfiguration pose)
    {
        _pose = pose.Clone();
        OnPropertyChanged(string.Empty);
    }

    /// <summary>由子类在位姿字段变化后将有限位姿同步到三维引擎。</summary>
    protected abstract void OnPoseEdited();

    /// <summary>仅当分量数值确实变化时写入并触发位姿通知与场景刷新。</summary>
    private void SetPoseComponent(
        double currentValue,
        double newValue,
        Action<double> setter,
        [CallerMemberName] string? propertyName = null)
    {
        if (!currentValue.Equals(newValue))
        {
            setter(newValue);
            OnPropertyChanged(propertyName);
            OnPoseEdited();
        }
    }
}

/// <summary>描述一类附件（Tool / 工装）在状态文案、配置读取与场景装载上的差异。</summary>
public sealed class AttachmentFeatureDescriptor<TModel, TConfig>
    where TModel : class
    where TConfig : class
{
    /// <summary>构造时默认的未安装状态文案。</summary>
    public required string InitialStatus { get; init; }

    /// <summary>尚未选中任何附件时显示的默认名称。</summary>
    public required string UninstalledName { get; init; }

    /// <summary>重置为未安装时的状态提示。</summary>
    public required string UninstalledStatus { get; init; }

    /// <summary>初始场景加载失败时的状态提示。</summary>
    public required string InitialLoadFailedStatus { get; init; }

    /// <summary>初始场景加载失败错误弹窗标题。</summary>
    public required string InitialLoadFailedTitle { get; init; }

    /// <summary>手动切换成功时的底部状态提示。</summary>
    public required string SwitchSucceededMessage { get; init; }

    /// <summary>手动切换失败错误弹窗标题。</summary>
    public required string SwitchFailedTitle { get; init; }

    /// <summary>重新载入失败错误弹窗标题。</summary>
    public required string ReloadFailedTitle { get; init; }

    /// <summary>保存成功时的状态前缀。</summary>
    public required string SaveSucceededPrefix { get; init; }

    /// <summary>保存失败错误弹窗标题。</summary>
    public required string SaveFailedTitle { get; init; }

    /// <summary>读取模型自带的初始配置。</summary>
    public required Func<TModel, TConfig> GetModelConfiguration { get; init; }

    /// <summary>获取模型稳定标识符。</summary>
    public required Func<TModel, string> GetModelId { get; init; }

    /// <summary>获取模型磁盘配置文件路径。</summary>
    public required Func<TModel, string> GetConfigurationPath { get; init; }

    /// <summary>从配置读取显示名称。</summary>
    public required Func<TConfig, string> GetConfigurationDisplayName { get; init; }

    /// <summary>从配置读取六自由度位姿。</summary>
    public required Func<TConfig, PoseConfiguration> GetConfigurationPose { get; init; }

    /// <summary>构造已安装状态的提示文案。</summary>
    public required Func<string, string> FormatInstalledStatus { get; init; }

    /// <summary>从磁盘读取并校验附件配置。</summary>
    public required Func<string, TConfig> LoadFromDisk { get; init; }

    /// <summary>将配置原子写入磁盘。</summary>
    public required Action<string, TConfig> SaveToDisk { get; init; }

    /// <summary>通知三维场景服务加载附件模型。</summary>
    public required Func<TModel, TConfig, IProgress<RobotLoadProgress>, Task> LoadIntoSceneAsync { get; init; }
}

/// <summary>Tool 与工装共用的附件切换、重载、保存与状态通知功能基类。</summary>
public abstract class AttachmentFeatureBase<TModel, TConfig> : PoseFeatureBase
    where TModel : class
    where TConfig : class
{
    private readonly ISimulatorCoordinator _coordinator;
    private readonly AttachmentFeatureDescriptor<TModel, TConfig> _descriptor;
    private TModel? _current;
    private TConfig? _configuration;

    /// <summary>初始化附件列表、初始选中项、宿主协调器与附件描述器。</summary>
    internal AttachmentFeatureBase(
        IReadOnlyList<TModel> models,
        ISimulatorCoordinator coordinator,
        AttachmentFeatureDescriptor<TModel, TConfig> descriptor)
    {
        ArgumentNullException.ThrowIfNull(models);
        ArgumentNullException.ThrowIfNull(coordinator);
        ArgumentNullException.ThrowIfNull(descriptor);

        Models = models;
        _coordinator = coordinator;
        _descriptor = descriptor;
        Status = descriptor.InitialStatus;

        _current = models.FirstOrDefault();
        Selected = _current;
        if (_current is not null)
        {
            LoadConfiguration(descriptor.GetModelConfiguration(_current));
        }

        SelectCommand = new AsyncRelayCommand<TModel>(SelectAsync);
        ReloadCommand = new AsyncRelayCommand(ReloadAsync);
        SaveCommand = new RelayCommand(Save);
    }

    /// <summary>可选择的独立附件列表。</summary>
    public IReadOnlyList<TModel> Models { get; }

    /// <summary>下拉框选中项；真正加载通过选择命令触发。</summary>
    public TModel? Selected
    {
        get => field;
        set => SetProperty(ref field, value);
    }

    /// <summary>当前已经成功挂接到场景的附件模型，可为空。</summary>
    public TModel? Current => _current;

    /// <summary>当前已加载配置快照。</summary>
    protected TConfig? Configuration => _configuration;

    /// <summary>当前附件显示名称。</summary>
    public string Name => _configuration is null
        ? _descriptor.UninstalledName
        : _descriptor.GetConfigurationDisplayName(_configuration);

    /// <summary>当前附件安装或异常状态文本。</summary>
    public string Status
    {
        get => field;
        protected set => SetProperty(ref field, value);
    } = string.Empty;

    /// <summary>宿主允许操作且存在候选附件时允许切换。</summary>
    public bool CanSelect => _coordinator.CanOperate && Models.Count > 0;

    /// <summary>宿主允许操作且当前已挂接附件时允许编辑位姿与保存/重载。</summary>
    public bool CanEdit => _coordinator.CanOperate && _current is not null;

    /// <summary>获取外部宿主是否允许立即同步位姿到三维引擎。</summary>
    protected bool CanOperateHost => _coordinator.CanOperate;

    /// <summary>切换下拉选中附件命令。</summary>
    public IAsyncRelayCommand<TModel> SelectCommand { get; }

    /// <summary>从磁盘重新读取当前附件配置并重建模型。</summary>
    public IAsyncRelayCommand ReloadCommand { get; }

    /// <summary>将当前位姿配置原子写入附件 JSON 文件。</summary>
    public IRelayCommand SaveCommand { get; }

    /// <summary>导出当前可编辑配置。</summary>
    public abstract TConfig ToConfiguration();

    /// <summary>从已读取的配置中更新内部位姿并通知绑定属性刷新。</summary>
    public void LoadConfiguration(TConfig configuration)
    {
        _configuration = configuration;
        LoadPose(_descriptor.GetConfigurationPose(configuration));
    }

    /// <summary>通知附件切换与编辑可用性属性发生变化。</summary>
    public void NotifyAvailability()
    {
        OnPropertyChanged(nameof(CanSelect));
        OnPropertyChanged(nameof(CanEdit));
    }

    /// <summary>首次安装场景前将状态复位为未安装。</summary>
    public void ResetStatus() => Status = _descriptor.UninstalledStatus;

    /// <summary>在首次装配机器人场景时安装当前选中的附件。</summary>
    internal async Task<bool> InitializeInSceneAsync()
    {
        if (_current is null)
        {
            return true;
        }

        try
        {
            await _descriptor.LoadIntoSceneAsync(_current, ToConfiguration(), _coordinator.CreateProgress());
            Status = _descriptor.FormatInstalledStatus(Name);
            return true;
        }
        catch (Exception exception)
        {
            Status = _descriptor.InitialLoadFailedStatus;
            _coordinator.ReportError(exception, _descriptor.InitialLoadFailedTitle);
            return false;
        }
    }

    /// <summary>加载完成后同步位姿与附属显示。</summary>
    protected virtual void OnLoaded() => ApplyPose();

    /// <summary>响应用户下拉切换附件：验证允许操作后异步替换场景部件，失败则回滚选中项。</summary>
    private async Task SelectAsync(TModel? selected)
    {
        if (selected is null
            || (_current is not null && _descriptor.GetModelId(selected) == _descriptor.GetModelId(_current)))
        {
            return;
        }

        if (!CanSelect)
        {
            Selected = _current;
            return;
        }

        try
        {
            var path = _descriptor.GetConfigurationPath(selected);
            await ApplyLoadedAsync(selected, _descriptor.LoadFromDisk(path));
        }
        catch (Exception exception)
        {
            Selected = _current;
            _coordinator.ReportError(exception, _descriptor.SwitchFailedTitle);
        }
    }

    /// <summary>从磁盘重读当前附件配置并重新加载三维模型。</summary>
    private async Task ReloadAsync()
    {
        if (!CanEdit || _current is null)
        {
            return;
        }

        try
        {
            var path = _descriptor.GetConfigurationPath(_current);
            await ApplyLoadedAsync(_current, _descriptor.LoadFromDisk(path));
        }
        catch (Exception exception)
        {
            _coordinator.ReportError(exception, _descriptor.ReloadFailedTitle);
        }
    }

    /// <summary>将当前编辑中的附件配置原子保存到磁盘。</summary>
    private void Save()
    {
        if (!CanEdit || _current is null)
        {
            return;
        }

        var path = _descriptor.GetConfigurationPath(_current);
        try
        {
            _descriptor.SaveToDisk(path, ToConfiguration());
            _coordinator.SetStatusMessage($"{_descriptor.SaveSucceededPrefix}：{path}");
        }
        catch (Exception exception)
        {
            _coordinator.ReportError(exception, _descriptor.SaveFailedTitle);
        }
    }

    /// <summary>在宿主忙碌态保护下装配附件模型、更新配置副本并同步三维位姿。</summary>
    private Task ApplyLoadedAsync(TModel model, TConfig configuration) =>
        _coordinator.RunBusyAsync(
            async () =>
            {
                await _descriptor.LoadIntoSceneAsync(model, configuration, _coordinator.CreateProgress());
                _current = model;
                Selected = model;
                LoadConfiguration(configuration);
                Status = _descriptor.FormatInstalledStatus(Name);
                _coordinator.SetStatusMessage(_descriptor.SwitchSucceededMessage);
            },
            OnLoaded);
}
