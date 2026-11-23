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

/// <summary>Tool 与工装共用的附件切换、重载、保存与状态通知功能基类。</summary>
public abstract class AttachmentFeatureBase<TModel, TConfig> : PoseFeatureBase
    where TModel : class
    where TConfig : class
{
    private readonly Func<bool> _canOperate;
    private readonly Func<Func<Task>, Action, Task> _runBusyAsync;
    private readonly Func<IProgress<RobotLoadProgress>> _createProgress;
    private readonly Action<string> _setStatusMessage;
    private readonly Action<Exception, string> _reportError;

    private TModel? _current;
    private TModel? _selected;
    private TConfig? _configuration;
    private string _status;

    /// <summary>初始化附件列表、初始选中项和宿主生命周期委托。</summary>
    protected AttachmentFeatureBase(
        IReadOnlyList<TModel> models,
        Func<bool> canOperate,
        Func<Func<Task>, Action, Task> runBusyAsync,
        Func<IProgress<RobotLoadProgress>> createProgress,
        Action<string> setStatusMessage,
        Action<Exception, string> reportError,
        string initialStatus)
    {
        Models = models;
        _canOperate = canOperate;
        _runBusyAsync = runBusyAsync;
        _createProgress = createProgress;
        _setStatusMessage = setStatusMessage;
        _reportError = reportError;
        _status = initialStatus;

        _current = models.FirstOrDefault();
        _selected = _current;
        if (_current is not null)
        {
            LoadConfiguration(GetModelConfiguration(_current));
        }

        SelectCommand = new AsyncRelayCommand<TModel>(SelectAsync);
        ReloadCommand = new AsyncRelayCommand(ReloadAsync);
        SaveCommand = new RelayCommand(Save);
    }

    /// <summary>可选择的独立附件列表。</summary>
    public IReadOnlyList<TModel> Models { get; }

    /// <summary>下拉框选中项；真正加载通过选择命令触发。</summary>
    public TModel? Selected { get => _selected; set => SetProperty(ref _selected, value); }

    /// <summary>当前已经成功挂接到场景的附件模型，可为空。</summary>
    public TModel? Current => _current;

    /// <summary>当前已加载配置快照。</summary>
    protected TConfig? Configuration => _configuration;

    /// <summary>当前附件显示名称。</summary>
    public string Name => _configuration is null ? UninstalledName : GetConfigurationDisplayName(_configuration);

    /// <summary>当前附件安装或异常状态文本。</summary>
    public string Status { get => _status; protected set => SetProperty(ref _status, value); }

    /// <summary>宿主允许操作且存在候选附件时允许切换。</summary>
    public bool CanSelect => _canOperate() && Models.Count > 0;

    /// <summary>宿主允许操作且当前已挂接附件时允许编辑位姿与保存/重载。</summary>
    public bool CanEdit => _canOperate() && _current is not null;

    /// <summary>切换下拉选中附件命令。</summary>
    public IAsyncRelayCommand<TModel> SelectCommand { get; }

    /// <summary>从磁盘重新读取当前附件配置并重建模型。</summary>
    public IAsyncRelayCommand ReloadCommand { get; }

    /// <summary>将当前位姿配置原子写入附件 JSON 文件。</summary>
    public IRelayCommand SaveCommand { get; }

    /// <summary>未安装时的默认名称。</summary>
    protected abstract string UninstalledName { get; }
    /// <summary>重置为未安装时的状态提示。</summary>
    protected abstract string UninstalledStatus { get; }
    /// <summary>初始场景加载失败时的状态提示。</summary>
    protected abstract string InitialLoadFailedStatus { get; }
    /// <summary>初始场景加载失败错误弹窗标题。</summary>
    protected abstract string InitialLoadFailedTitle { get; }
    /// <summary>手动切换成功时的底部状态提示。</summary>
    protected abstract string SwitchSucceededMessage { get; }
    /// <summary>手动切换失败错误弹窗标题。</summary>
    protected abstract string SwitchFailedTitle { get; }
    /// <summary>重新载入失败错误弹窗标题。</summary>
    protected abstract string ReloadFailedTitle { get; }
    /// <summary>保存成功时的状态前缀。</summary>
    protected abstract string SaveSucceededPrefix { get; }
    /// <summary>保存失败错误弹窗标题。</summary>
    protected abstract string SaveFailedTitle { get; }

    /// <summary>导出当前可编辑配置。</summary>
    public abstract TConfig ToConfiguration();

    /// <summary>从已读取的配置中更新内部位姿并通知绑定属性刷新。</summary>
    public void LoadConfiguration(TConfig configuration)
    {
        _configuration = configuration;
        LoadPose(GetConfigurationPose(configuration));
    }

    /// <summary>通知附件切换与编辑可用性属性发生变化。</summary>
    public void NotifyAvailability()
    {
        OnPropertyChanged(nameof(CanSelect));
        OnPropertyChanged(nameof(CanEdit));
    }

    /// <summary>首次安装场景前将状态复位为未安装。</summary>
    public void ResetStatus() => Status = UninstalledStatus;

    /// <summary>在首次装配机器人场景时安装当前选中的附件。</summary>
    internal async Task<bool> InitializeInSceneAsync()
    {
        if (_current is null)
        {
            return true;
        }

        try
        {
            await LoadIntoSceneAsync(_current, ToConfiguration(), _createProgress());
            Status = FormatInstalledStatus(Name);
            return true;
        }
        catch (Exception exception)
        {
            Status = InitialLoadFailedStatus;
            _reportError(exception, InitialLoadFailedTitle);
            return false;
        }
    }

    /// <summary>获取外部宿主是否允许立即同步位姿到三维引擎。</summary>
    protected bool CanOperateHost => _canOperate();

    /// <summary>读取模型自带的初始配置。</summary>
    protected abstract TConfig GetModelConfiguration(TModel model);
    /// <summary>获取模型稳定标识符。</summary>
    protected abstract string GetModelId(TModel model);
    /// <summary>获取模型磁盘配置文件路径。</summary>
    protected abstract string GetConfigurationPath(TModel model);
    /// <summary>从配置读取显示名称。</summary>
    protected abstract string GetConfigurationDisplayName(TConfig configuration);
    /// <summary>从配置读取六自由度位姿。</summary>
    protected abstract PoseConfiguration GetConfigurationPose(TConfig configuration);
    /// <summary>构造已安装状态的提示文案。</summary>
    protected abstract string FormatInstalledStatus(string displayName);
    /// <summary>从磁盘读取并校验附件配置。</summary>
    protected abstract TConfig LoadFromDisk(string path);
    /// <summary>将配置原子写入磁盘。</summary>
    protected abstract void SaveToDisk(string path, TConfig configuration);
    /// <summary>通知三维场景服务加载附件模型。</summary>
    protected abstract Task LoadIntoSceneAsync(TModel model, TConfig configuration, IProgress<RobotLoadProgress> progress);
    /// <summary>加载完成后同步位姿与附属显示。</summary>
    protected abstract void OnLoaded();

    /// <summary>响应用户下拉切换附件：验证允许操作后异步替换场景部件，失败则回滚选中项。</summary>
    private async Task SelectAsync(TModel? selected)
    {
        if (selected is null || (_current is not null && GetModelId(selected) == GetModelId(_current)))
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
            await ApplyLoadedAsync(selected, LoadFromDisk(GetConfigurationPath(selected)));
        }
        catch (Exception exception)
        {
            Selected = _current;
            _reportError(exception, SwitchFailedTitle);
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
            await ApplyLoadedAsync(_current, LoadFromDisk(GetConfigurationPath(_current)));
        }
        catch (Exception exception)
        {
            _reportError(exception, ReloadFailedTitle);
        }
    }

    /// <summary>将当前编辑中的附件配置原子保存到磁盘。</summary>
    private void Save()
    {
        if (!CanEdit || _current is null)
        {
            return;
        }

        var path = GetConfigurationPath(_current);
        try
        {
            SaveToDisk(path, ToConfiguration());
            _setStatusMessage($"{SaveSucceededPrefix}：{path}");
        }
        catch (Exception exception)
        {
            _reportError(exception, SaveFailedTitle);
        }
    }

    /// <summary>在宿主忙碌态保护下装配附件模型、更新配置副本并同步三维位姿。</summary>
    private Task ApplyLoadedAsync(TModel model, TConfig configuration) =>
        _runBusyAsync(
            async () =>
            {
                await LoadIntoSceneAsync(model, configuration, _createProgress());
                _current = model;
                Selected = model;
                LoadConfiguration(configuration);
                Status = FormatInstalledStatus(Name);
                _setStatusMessage(SwitchSucceededMessage);
            },
            OnLoaded);
}
