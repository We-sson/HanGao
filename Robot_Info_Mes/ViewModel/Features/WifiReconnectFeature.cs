using System.Diagnostics;
using System.Windows.Input;
using Robot_Info_Mes.Services.WifiControl;

namespace Robot_Info_Mes.ViewModel;

/// <summary>顶部状态胶囊与通信设置中的 Wi-Fi 视觉状态等级。</summary>
public enum WifiVisualState
{
    /// <summary>未开启自动保活或无无线网卡（灰态休眠）。</summary>
    Inactive,
    /// <summary>Ping 与无线强关联健康（绿态）。</summary>
    Healthy,
    /// <summary>Ping 连续失败防抖警告或未连强关联热点（黄态）。</summary>
    Degraded,
    /// <summary>正在执行 1/2/3 级恢复（橙态）。</summary>
    Recovering,
    /// <summary>1~3 级恢复失败进入退避冷却或权限受限（红态）。</summary>
    Failed,
}

/// <summary>非阻塞 Wi-Fi 提示浮层严重程度。</summary>
public enum WifiAlertSeverity
{
    /// <summary>常规信息。</summary>
    Info,
    /// <summary>防抖警告或缺少系统配置。</summary>
    Warning,
    /// <summary>需要关注或恢复失败错误。</summary>
    Error,
    /// <summary>自动恢复完成提示。</summary>
    Success,
}

/// <summary>Wi-Fi 检测周期与 1→2→3 级恢复超时配置，支持测试注入高速时钟与短超时。</summary>
internal sealed record WifiTimingOptions
{
    /// <summary>默认生产环境时序配置。</summary>
    public static WifiTimingOptions Default { get; } = new();
    /// <summary>Ping 统一周期（默认 2 秒）。</summary>
    public TimeSpan PingInterval { get; init; } = TimeSpan.FromSeconds(2);
    /// <summary>单次 ICMP Ping 超时（毫秒）。</summary>
    public int PingTimeoutMilliseconds { get; init; } = 1000;
    /// <summary>看板故障提前唤醒最小间隔。</summary>
    public TimeSpan KanbanWakeMinSpacing { get; init; } = TimeSpan.FromMilliseconds(800);
    /// <summary>状态校验轮询间隔。</summary>
    public TimeSpan VerifyPollInterval { get; init; } = TimeSpan.FromMilliseconds(1500);
    /// <summary>1 级软重连校验超时。</summary>
    public TimeSpan Tier1VerifyTimeout { get; init; } = TimeSpan.FromSeconds(10);
    /// <summary>2/3 级启卡后接口就绪超时。</summary>
    public TimeSpan Tier2AdapterReadyTimeout { get; init; } = TimeSpan.FromSeconds(8);
    /// <summary>2 级网卡复位校验超时。</summary>
    public TimeSpan Tier2VerifyTimeout { get; init; } = TimeSpan.FromSeconds(12);
    /// <summary>3 级服务重启校验超时。</summary>
    public TimeSpan Tier3VerifyTimeout { get; init; } = TimeSpan.FromSeconds(15);
    /// <summary>恢复成功横幅自动隐藏时长。</summary>
    public TimeSpan SuccessBannerDuration { get; init; } = TimeSpan.FromSeconds(8);
    /// <summary>全失败退避冷却阶梯（秒）。</summary>
    public int[] BackoffCooldownSeconds { get; init; } = [15, 30, 60, 120];
    /// <summary>当前 UTC 时间提供器。</summary>
    public Func<DateTime> UtcNow { get; init; } = static () => DateTime.UtcNow;
}

/// <summary>负责 Wi-Fi 强关联检测、Ping 前置防误触与 1→2→3 级阶梯自愈的通信子模块。</summary>
public sealed partial class WifiReconnectFeature : ObservableObject
{
    /// <summary>网卡下拉列表默认项文案。</summary>
    public const string AutoAdapterDisplayText = "自动识别";

    private readonly File_Int_Model _rootConfig;
    private readonly IWifiControlService _wifiControl;
    private readonly Action<string> _addLog;
    private readonly Action _saveGlobalSettings;
    private readonly Action? _onWifiRecovered, _requestAppShutdown;
    private readonly WifiTimingOptions _timing;
    private readonly SemaphoreSlim _pingWakeSignal = new(0, 1), _recoveryGate = new(1, 1);
    private readonly object _stateLock = new();
    private CancellationTokenSource? _recoveryCts;
    private DateTime _lastPingUtc = DateTime.MinValue;
    private DateTime? _nextAutoRecoveryAllowedUtc, _successBannerExpiresUtc;
    private WifiAdapterSnapshot _latestSnapshot = WifiAdapterSnapshot.Empty;
    private string _lastMissingProfileSsid = string.Empty, _selectedTargetSsid, _selectedAdapterOption;
    private bool _loggedNoAdapter, _syncingToggle, _autoReconnectEnabled;
    private int _consecutiveFailures, _backoffStage, _isRecoveringFlag, _isRestartingAdminFlag;

    /// <summary>初始化 Wi-Fi 强关联保活子模块；构造阶段绝不触发磁盘写入。</summary>
    internal WifiReconnectFeature(File_Int_Model rootConfig, IWifiControlService wifiControl, Action<string> addLog, Action saveGlobalSettings, Action? onWifiRecovered = null, WifiTimingOptions? timing = null, Action? requestAppShutdown = null)
    {
        (_rootConfig, _wifiControl, _addLog, _saveGlobalSettings, _onWifiRecovered, _requestAppShutdown, _timing) = (rootConfig, wifiControl, addLog, saveGlobalSettings, onWifiRecovered, requestAppShutdown, timing ?? WifiTimingOptions.Default);
        _autoReconnectEnabled = Config.Auto_Reconnect_Enabled;
        _selectedTargetSsid = Config.GetEffectiveTargetSsid();
        _selectedAdapterOption = string.IsNullOrWhiteSpace(Config.Adapter_Name) ? AutoAdapterDisplayText : Config.Adapter_Name;
        AvailableSsidOptions = [_selectedTargetSsid];
        AvailableAdapterOptions = [AutoAdapterDisplayText];
        if (!string.Equals(_selectedAdapterOption, AutoAdapterDisplayText, StringComparison.Ordinal)) AvailableAdapterOptions.Add(_selectedAdapterOption);
        AutoReconnectField = new ToggleSettingField("Wi-Fi 断线自动恢复", () => AutoReconnectEnabled, value => SetAutoReconnectEnabled(value, true), Config, nameof(WifiReconnectConfiguration.Auto_Reconnect_Enabled));
        FailureThresholdField = new SliderSettingField("连续失败触发次数", "次", WifiReconnectConfiguration.MinFailureThreshold, WifiReconnectConfiguration.MaxFailureThreshold, 1, () => Config.Failure_Threshold, value => Config.Failure_Threshold = (int)Math.Round(value), Config, nameof(WifiReconnectConfiguration.Failure_Threshold), "{0:F0}", 125);
        ManualReconnectCommand = new AsyncRelayCommand(() => ExecuteTieredRecoveryAsync(true, Config.GetEffectivePingTarget(_rootConfig.Mes_Run_Parameters.Sever_Mes_Info_IP), CancellationToken.None), () => !IsRecovering);
        RefreshDiscoveryCommand = new RelayCommand(RefreshWirelessDiscovery);
        DismissAlertCommand = new RelayCommand(() => DispatchUi(ClearAlertUi));
        RestartAsAdministratorCommand = new RelayCommand(ExecuteRestartAsAdministrator, () => NeedsElevation && !IsRecovering && Volatile.Read(ref _isRestartingAdminFlag) == 0);
        ApplyElevationPresentation(_wifiControl.IsProcessElevated);
        StatusDetailText = "正在等待首轮无线状态检测...";
        ManualButtonText = "断开重连 Wi-Fi";
        VisualState = _autoReconnectEnabled ? WifiVisualState.Degraded : WifiVisualState.Inactive;
        CapsuleText = _autoReconnectEnabled ? "Wi-Fi 检测中" : "Wi-Fi 未连";
        StatusHeadline = _autoReconnectEnabled ? "等待检测" : "自动重连已关闭";
    }

    /// <summary>持久化配置节点。</summary>
    public WifiReconnectConfiguration Config => _rootConfig.Mes_Wifi_Reconnect;
    /// <summary>自动重连开关设置行。</summary>
    public ToggleSettingField AutoReconnectField { get; }
    /// <summary>连续失败阈值设置行。</summary>
    public SliderSettingField FailureThresholdField { get; }
    /// <summary>可选强关联 SSID 列表。</summary>
    public ObservableCollection<string> AvailableSsidOptions { get; }
    /// <summary>可选无线网卡列表。</summary>
    public ObservableCollection<string> AvailableAdapterOptions { get; }
    /// <summary>当前进程是否以管理员权限运行。</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(NeedsElevation))] public partial bool IsElevated { get; private set; }
    /// <summary>是否需要提示用户切换至管理员权限。</summary>
    public bool NeedsElevation => !IsElevated;
    /// <summary>权限状态标签文案。</summary>
    [ObservableProperty] public partial string PrivilegeHintText { get; private set; } = string.Empty;
    /// <summary>权限说明提示文案。</summary>
    [ObservableProperty] public partial string PrivilegeToolTip { get; private set; } = string.Empty;
    /// <summary>Wi-Fi 当前视觉健康状态。</summary>
    [ObservableProperty] public partial WifiVisualState VisualState { get; private set; }
    /// <summary>顶部状态胶囊显示文案。</summary>
    [ObservableProperty] public partial string CapsuleText { get; private set; } = string.Empty;
    /// <summary>详情弹层与设置卡片主标题。</summary>
    [ObservableProperty] public partial string StatusHeadline { get; private set; } = string.Empty;
    /// <summary>无线适配器与 IP 详细描述。</summary>
    [ObservableProperty] public partial string StatusDetailText { get; private set; } = string.Empty;
    /// <summary>当前已连接的 Wi-Fi SSID。</summary>
    [ObservableProperty] public partial string ConnectedSsid { get; private set; } = string.Empty;
    /// <summary>当前无线信号强度文案。</summary>
    [ObservableProperty] public partial string SignalQualityText { get; private set; } = "—";
    /// <summary>当前连续异常次数。</summary>
    [ObservableProperty] public partial int ConsecutiveFailureCount { get; private set; }
    /// <summary>是否正在执行 Wi-Fi 恢复动作。</summary>
    [ObservableProperty] public partial bool IsRecovering { get; private set; }
    /// <summary>手动重连按钮当前文案。</summary>
    [ObservableProperty] public partial string ManualButtonText { get; private set; } = string.Empty;
    /// <summary>非阻塞告警浮层消息文案。</summary>
    [ObservableProperty] public partial string AlertMessage { get; private set; } = string.Empty;
    /// <summary>非阻塞告警浮层严重程度。</summary>
    [ObservableProperty] public partial WifiAlertSeverity AlertSeverity { get; private set; }
    /// <summary>非阻塞告警浮层是否可见。</summary>
    [ObservableProperty] public partial bool IsAlertBannerVisible { get; private set; }
    /// <summary>手动断开并阶梯重连命令。</summary>
    public IAsyncRelayCommand ManualReconnectCommand { get; }
    /// <summary>刷新网卡与已保存 SSID 列表命令。</summary>
    public ICommand RefreshDiscoveryCommand { get; }
    /// <summary>关闭告警提示浮层命令。</summary>
    public ICommand DismissAlertCommand { get; }
    /// <summary>以管理员身份重启应用命令。</summary>
    public IRelayCommand RestartAsAdministratorCommand { get; }
    /// <summary>是否开启自动 Wi-Fi 保活。</summary>
    public bool AutoReconnectEnabled { get => _autoReconnectEnabled; set => SetAutoReconnectEnabled(value, true); }

    /// <summary>强关联目标 SSID，修改立即同步配置且允许切换。</summary>
    public string SelectedTargetSsid
    {
        get => _selectedTargetSsid;
        set { if (SetProperty(ref _selectedTargetSsid, value?.Trim() ?? string.Empty)) Config.Target_Ssid = _selectedTargetSsid; }
    }

    /// <summary>选择的无线网卡名称；“自动识别”映射为空字符串。</summary>
    public string SelectedAdapterOption
    {
        get => _selectedAdapterOption;
        set
        {
            string norm = string.IsNullOrWhiteSpace(value) ? AutoAdapterDisplayText : value.Trim();
            if (SetProperty(ref _selectedAdapterOption, norm)) Config.Adapter_Name = string.Equals(norm, AutoAdapterDisplayText, StringComparison.Ordinal) ? string.Empty : norm;
        }
    }

    /// <summary>由看板 TCP 上报失败唤醒下一轮 Ping 探测。</summary>
    public void NotifyKanbanFailure() { try { _pingWakeSignal.Release(); } catch (SemaphoreFullException) { } }

    /// <summary>等待下一轮统一 Ping 周期，期间响应看板提前唤醒并遵守最小间隔。</summary>
    internal async Task WaitForNextPingSlotAsync(CancellationToken cancellationToken)
    {
        if (!await _pingWakeSignal.WaitAsync(_timing.PingInterval, cancellationToken).ConfigureAwait(false)) return;
        TimeSpan wait = _timing.KanbanWakeMinSpacing - (_timing.UtcNow() - _lastPingUtc);
        if (wait > TimeSpan.Zero) await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>热生效通信设置中的 Wi-Fi 参数并重置旧防抖与冷却状态。</summary>
    public void ApplyConfigurationChanges()
    {
        string ssid = Config.GetEffectiveTargetSsid();
        Config.Target_Ssid = ssid;
        Config.Failure_Threshold = Config.GetEffectiveFailureThreshold();
        lock (_stateLock)
        {
            _nextAutoRecoveryAllowedUtc = null;
            _backoffStage = 0;
            _lastMissingProfileSsid = string.Empty;
            _loggedNoAdapter = false;
            if (!Config.Auto_Reconnect_Enabled) _consecutiveFailures = 0;
        }
        DispatchUi(() =>
        {
            SyncOption(AvailableSsidOptions, ref _selectedTargetSsid, ssid, nameof(SelectedTargetSsid));
            SyncOption(AvailableAdapterOptions, ref _selectedAdapterOption, string.IsNullOrWhiteSpace(Config.Adapter_Name) ? AutoAdapterDisplayText : Config.Adapter_Name, nameof(SelectedAdapterOption));
            _syncingToggle = true;
            try
            {
                SetProperty(ref _autoReconnectEnabled, Config.Auto_Reconnect_Enabled, nameof(AutoReconnectEnabled));
                AutoReconnectField.Refresh();
                FailureThresholdField.Refresh();
            }
            finally { _syncingToggle = false; }
            if (!Config.Auto_Reconnect_Enabled) ResetUiFailures();
        });
        _addLog($"Wi-Fi 重连参数已即时生效：自动重连={(Config.Auto_Reconnect_Enabled ? "开启" : "关闭")}，强关联 SSID={ssid}，触发次数={Config.GetEffectiveFailureThreshold()} 次。");
        NotifyKanbanFailure();
    }

    /// <summary>在后台刷新无线网卡、当前连接与已保存 Wi-Fi 列表。</summary>
    public void RefreshWirelessDiscovery() => _ = Task.Run(() =>
    {
        try
        {
            WifiAdapterSnapshot snap = RefreshSnapshot();
            string ssid = Config.GetEffectiveTargetSsid(), pingTarget = Config.GetEffectivePingTarget(_rootConfig.Mes_Run_Parameters.Sever_Mes_Info_IP);
            if (TryHandlePassiveBlocker(snap, ssid, pingTarget, false)) return;
            if (snap.State == WifiAdapterConnectionState.Connected) ApplyHealthyPresentation(snap, ssid, pingTarget, string.Empty, _timing.UtcNow());
            else SetStatus(snap, ssid, pingTarget, WifiVisualState.Degraded, snap.State == WifiAdapterConnectionState.RadioOff ? "Wi-Fi 已关闭" : "Wi-Fi 未连", DescribeAnomaly(snap, ssid, new WifiPingResult(false, -1, string.Empty)), string.Empty, ConsecutiveFailureCount, null, WifiAlertSeverity.Info, false);
        }
        catch (Exception ex) { _addLog($"刷新无线网卡与 Wi-Fi 配置列表失败：{ex.Message}"); }
    });

    /// <summary>取消进行中的恢复任务，供窗口关闭阶段调用。</summary>
    public void Stop()
    {
        CancellationTokenSource? cts;
        lock (_stateLock)
        {
            cts = _recoveryCts;
            _recoveryCts = null;
        }
        try { cts?.Cancel(); } catch { }
    }

    /// <summary>执行“Ping 探测 → 无线状态读取 → 防误触判定 → 防抖/阶梯恢复”完整周期。</summary>
    internal async Task RunUnifiedPingCycleAsync(string kanbanServerIp, Func<bool> isKanbanTcpHealthy, Action<WifiPingResult> updateKanbanUi, CancellationToken cancellationToken)
    {
        _lastPingUtc = _timing.UtcNow();
        string kanbanIp = kanbanServerIp?.Trim() ?? string.Empty, wifiTarget = Config.GetEffectivePingTarget(kanbanIp);
        WifiPingResult kanbanPing = await _wifiControl.PingAsync(kanbanIp, _timing.PingTimeoutMilliseconds, cancellationToken).ConfigureAwait(false);
        updateKanbanUi(kanbanPing);
        WifiPingResult wifiPing = string.Equals(wifiTarget, kanbanIp, StringComparison.OrdinalIgnoreCase) ? kanbanPing : await _wifiControl.PingAsync(wifiTarget, _timing.PingTimeoutMilliseconds, cancellationToken).ConfigureAwait(false);
        await EvaluateCycleResultAsync(wifiPing, wifiTarget, isKanbanTcpHealthy(), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>根据单次 Ping 结果与当前无线快照推进防误触判定、防抖计数及阶梯恢复。</summary>
    internal async Task EvaluateCycleResultAsync(WifiPingResult pingResult, string effectivePingTarget, bool isKanbanTcpRecentlyHealthy, CancellationToken cancellationToken)
    {
        WifiAdapterSnapshot snap = RefreshSnapshot();
        if (Volatile.Read(ref _isRecoveringFlag) != 0) return;
        DateTime now = _timing.UtcNow();
        string targetSsid = Config.GetEffectiveTargetSsid();
        int threshold = Config.GetEffectiveFailureThreshold();
        if (pingResult.IsReachable)
        {
            ResetFailureTracking();
            ApplyHealthyPresentation(snap, targetSsid, effectivePingTarget, $"Ping 正常 ({pingResult.DisplayText})", now);
            return;
        }
        if (TryHandlePassiveBlocker(snap, targetSsid, effectivePingTarget, true)) return;
        if (snap.State == WifiAdapterConnectionState.Connected && (string.Equals(snap.ConnectedSsid, targetSsid, StringComparison.OrdinalIgnoreCase) || (snap.IsLocationAccessRestricted && string.IsNullOrEmpty(snap.ConnectedSsid))) && !snap.IsApipaAddress && !string.IsNullOrWhiteSpace(snap.IPv4Address) && isKanbanTcpRecentlyHealthy)
        {
            ResetFailureTracking();
            ApplyHealthyPresentation(snap, targetSsid, effectivePingTarget, "看板 TCP 正常（已抑制禁 Ping 误触）", now);
            return;
        }
        int failures;
        lock (_stateLock) failures = ++_consecutiveFailures;
        string reason = DescribeAnomaly(snap, targetSsid, pingResult);
        if (failures < threshold)
        {
            SetStatus(snap, targetSsid, effectivePingTarget, WifiVisualState.Degraded, $"Wi-Fi 异常 {failures}/{threshold}", $"异常防抖 ({failures}/{threshold})", reason, failures, $"Ping 连续异常（{failures}/{threshold}，{reason}），达到 {threshold} 次将自动软重连「{targetSsid}」", WifiAlertSeverity.Warning, failures == 1);
            return;
        }
        DateTime? nextAllowed;
        lock (_stateLock) nextAllowed = _nextAutoRecoveryAllowedUtc;
        if (nextAllowed is { } deadline && now < deadline)
        {
            int sec = Math.Max(1, (int)Math.Ceiling((deadline - now).TotalSeconds));
            SetStatus(snap, targetSsid, effectivePingTarget, WifiVisualState.Failed, $"Wi-Fi 冷却 {sec}s", $"冷却等待 ({sec}s)", reason, failures, $"Wi-Fi 自动恢复冷却中（{sec} 秒后重试「{targetSsid}」），可点击手动立即重连", WifiAlertSeverity.Error, false);
            return;
        }
        DispatchUi(() => ConsecutiveFailureCount = failures);
        await ExecuteTieredRecoveryAsync(false, effectivePingTarget, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>执行共享防重入锁保护下的 1→2→3 级 Wi-Fi 阶梯恢复流程。</summary>
    internal async Task<bool> ExecuteTieredRecoveryAsync(bool isManual, string effectivePingTarget, CancellationToken cancellationToken)
    {
        if (!await _recoveryGate.WaitAsync(0, cancellationToken).ConfigureAwait(false)) return false;
        Volatile.Write(ref _isRecoveringFlag, 1);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (_stateLock) _recoveryCts = linkedCts;
        CancellationToken token = linkedCts.Token;
        int failSnapshot;
        lock (_stateLock) failSnapshot = _consecutiveFailures;
        string targetSsid = Config.GetEffectiveTargetSsid();
        try
        {
            SetRecoveringUi(true, "准备重连...", $"正在启动 Wi-Fi 阶梯恢复（目标：{targetSsid}）...");
            _addLog($"Wi-Fi 恢复开始（{(isManual ? "手动触发" : $"Ping 连续异常 {failSnapshot} 次触发")}）：目标 SSID={targetSsid}，Ping 目标={effectivePingTarget}。");
            WifiAdapterSnapshot snap = RefreshSnapshot();
            if (snap.State == WifiAdapterConnectionState.NoAdapter) return AbortRecovery(snap, targetSsid, effectivePingTarget, WifiVisualState.Inactive, "无无线网卡", "无无线网卡", "未检测到无线网卡，无法执行 Wi-Fi 断开重连。", "未检测到无线网卡，无法执行 Wi-Fi 断开重连。", WifiAlertSeverity.Warning);
            if (snap.State == WifiAdapterConnectionState.HardwareRadioOff) return AbortRecovery(snap, targetSsid, effectivePingTarget, WifiVisualState.Failed, "硬件开关已关", "Wi-Fi 硬件开关已关闭", "请打开物理无线开关", "检测到 Wi-Fi 硬件开关已关闭，请先在设备机身打开物理无线开关。", WifiAlertSeverity.Error);
            if (snap.State == WifiAdapterConnectionState.Disabled)
            {
                if (!RefreshElevationState()) return FailWithCooldown(isManual, snap, targetSsid, effectivePingTarget, "无线网卡已禁用；当前非管理员权限，无法自动启用无线网卡。");
                WifiOperationResult en = await RunStageAsync("启用无线网卡", "正在启用无线网卡...", "启用网卡中...", $"检测到无线网卡「{snap.InterfaceName}」已禁用，正在自动启用...", "Wi-Fi 启用网卡", () => _wifiControl.EnableWirelessAdapterAsync(snap.InterfaceGuid, snap.InterfaceName, token)).ConfigureAwait(false);
                if (en.Succeeded) snap = await PollSnapshotAsync(IsInterfacePresent, _timing.Tier2AdapterReadyTimeout, token).ConfigureAwait(false);
            }
            if (snap.State == WifiAdapterConnectionState.RadioOff)
            {
                _ = await RunStageAsync("开启 Wi-Fi 中", "正在开启 Wi-Fi 开关...", "开启 Wi-Fi 中...", $"检测到 Wi-Fi 开关已关闭，正在自动开启 Wi-Fi 并连接「{targetSsid}」...", "Wi-Fi 开启开关", () => _wifiControl.EnsureWifiRadioOnAsync(snap.InterfaceGuid, snap.InterfaceName, token)).ConfigureAwait(false);
                snap = await PollSnapshotAsync(static s => IsAdapterActive(s.State), _timing.Tier2AdapterReadyTimeout, token).ConfigureAwait(false);
            }
            string? profile = snap.FindProfileNameForSsid(targetSsid);
            if (IsAdapterActive(snap.State) && !snap.IsLocationAccessRestricted && profile is null) return AbortRecovery(snap, targetSsid, effectivePingTarget, WifiVisualState.Degraded, "缺少 Wi-Fi 配置", $"未保存「{targetSsid}」", "缺少系统 Wi-Fi 配置", $"系统未保存强关联 Wi-Fi「{targetSsid}」的配置，请先在 Windows 连接并保存后再重试。", WifiAlertSeverity.Warning);
            if (IsAdapterActive(snap.State))
            {
                WifiOperationResult l1 = await RunStageAsync("Wi-Fi 软重连中", "1 级软重连中...", "软重连中...", $"正在执行 1 级恢复：断开并重连强关联 Wi-Fi「{targetSsid}」...", "Wi-Fi 1级", () => _wifiControl.SoftReconnectAsync(snap.InterfaceGuid, snap.InterfaceName, targetSsid, profile, token)).ConfigureAwait(false);
                if (!l1.Succeeded)
                {
                    WifiOperationResult rr = await _wifiControl.EnsureWifiRadioOnAsync(snap.InterfaceGuid, snap.InterfaceName, token).ConfigureAwait(false);
                    _addLog($"[Wi-Fi 1级补开开关] {rr.Message}");
                    if (rr.Succeeded)
                    {
                        snap = await PollSnapshotAsync(static s => IsAdapterActive(s.State), _timing.Tier2AdapterReadyTimeout, token).ConfigureAwait(false);
                        profile = snap.FindProfileNameForSsid(targetSsid) ?? profile;
                        if (IsAdapterActive(snap.State))
                        {
                            l1 = await _wifiControl.SoftReconnectAsync(snap.InterfaceGuid, snap.InterfaceName, targetSsid, profile, token).ConfigureAwait(false);
                            _addLog($"[Wi-Fi 1级重试] {l1.Message}");
                        }
                    }
                }
                if (l1.Succeeded && await VerifyAndCompleteAsync("1 级软重连", targetSsid, effectivePingTarget, _timing.Tier1VerifyTimeout, token).ConfigureAwait(false)) return true;
            }
            if (!RefreshElevationState()) return FailWithCooldown(isManual, snap, targetSsid, effectivePingTarget, $"1 级软重连未能连通「{targetSsid}」；当前非管理员权限，已跳过 2/3 级网卡复位与服务重启。");
            if (snap.State != WifiAdapterConnectionState.ServiceStopped)
            {
                WifiOperationResult l2 = await RunStageAsync("Wi-Fi 复位网卡", "2 级复位无线网卡中...", "复位网卡中...", $"1 级软重连未恢复，正在执行 2 级恢复：关闭并重新启用无线网卡「{snap.InterfaceName}」...", "Wi-Fi 2级", () => _wifiControl.ResetWirelessAdapterAsync(snap.InterfaceGuid, snap.InterfaceName, token)).ConfigureAwait(false);
                if (l2.Succeeded && await TryCompleteHardRecoveryAsync("2 级无线网卡复位", "Wi-Fi 2级", targetSsid, profile, effectivePingTarget, _timing.Tier2VerifyTimeout, token).ConfigureAwait(false)) return true;
            }
            WifiOperationResult l3 = await RunStageAsync("Wi-Fi 重启服务", "3 级重启 WLAN 服务中...", "重启服务中...", $"2 级复位未恢复，正在执行 3 级恢复：重启 WlanSvc 服务并重置无线网络「{snap.InterfaceName}」...", "Wi-Fi 3级", () => _wifiControl.RestartWlanServiceAndRenewIpAsync(snap.InterfaceGuid, snap.InterfaceName, token)).ConfigureAwait(false);
            if (l3.Succeeded && await TryCompleteHardRecoveryAsync("3 级 WLAN 服务恢复", "Wi-Fi 3级", targetSsid, profile, effectivePingTarget, _timing.Tier3VerifyTimeout, token).ConfigureAwait(false)) return true;
            return FailWithCooldown(isManual, RefreshSnapshot(), targetSsid, effectivePingTarget, $"Wi-Fi 1~3 级阶梯恢复均未连通「{targetSsid}」（目标 {effectivePingTarget} 不可达）");
        }
        catch (OperationCanceledException)
        {
            _addLog("Wi-Fi 恢复流程已随程序退出取消。");
            return false;
        }
        catch (Exception ex) { return FailWithCooldown(isManual, _latestSnapshot, targetSsid, effectivePingTarget, $"Wi-Fi 恢复过程异常：{ex.Message}"); }
        finally
        {
            lock (_stateLock) _recoveryCts = null;
            Volatile.Write(ref _isRecoveringFlag, 0);
            SetRecoveringUi(false, null, null);
            _recoveryGate.Release();
        }
    }

    /// <summary>统一记录日志并中止不可恢复前置状态。</summary>
    private bool AbortRecovery(WifiAdapterSnapshot snap, string targetSsid, string pingTarget, WifiVisualState state, string capsule, string headline, string note, string msg, WifiAlertSeverity severity)
    {
        _addLog(msg);
        SetStatus(snap, targetSsid, pingTarget, state, capsule, headline, note, ConsecutiveFailureCount, msg, severity, true);
        return false;
    }

    /// <summary>统一更新阶段胶囊文案、执行恢复动作并写日志。</summary>
    private async Task<WifiOperationResult> RunStageAsync(string capsule, string headline, string btnText, string detail, string logTag, Func<Task<WifiOperationResult>> action)
    {
        DispatchUi(() =>
        {
            VisualState = WifiVisualState.Recovering;
            CapsuleText = capsule;
            StatusHeadline = headline;
            ManualButtonText = btnText;
            StatusDetailText = detail;
        });
        WifiOperationResult op = await action().ConfigureAwait(false);
        _addLog($"[{logTag}] {op.Message}");
        return op;
    }

    /// <summary>执行 2/3 级硬复位后的接口等待、射频复开、软重连与 Ping 校验共享流程。</summary>
    private async Task<bool> TryCompleteHardRecoveryAsync(string stageLabel, string logTag, string targetSsid, string? fallbackProfile, string pingTarget, TimeSpan verifyTimeout, CancellationToken token)
    {
        WifiAdapterSnapshot present = await PollSnapshotAsync(IsInterfacePresent, _timing.Tier2AdapterReadyTimeout, token).ConfigureAwait(false);
        WifiOperationResult radioOp = await _wifiControl.EnsureWifiRadioOnAsync(present.InterfaceGuid, present.InterfaceName, token).ConfigureAwait(false);
        _addLog($"[{logTag}开开关] {radioOp.Message}");
        WifiAdapterSnapshot ready = await PollSnapshotAsync(static s => IsAdapterActive(s.State), _timing.Tier2AdapterReadyTimeout, token).ConfigureAwait(false);
        if (ready.InterfaceGuid != Guid.Empty)
        {
            WifiOperationResult conn = await _wifiControl.SoftReconnectAsync(ready.InterfaceGuid, ready.InterfaceName, targetSsid, ready.FindProfileNameForSsid(targetSsid) ?? fallbackProfile, token).ConfigureAwait(false);
            _addLog($"[{logTag}重连] {conn.Message}");
        }
        return await VerifyAndCompleteAsync(stageLabel, targetSsid, pingTarget, verifyTimeout, token).ConfigureAwait(false);
    }

    /// <summary>轮询确认无线连接、IPv4 与 Ping 恢复连通并完成成功态切换。</summary>
    private async Task<bool> VerifyAndCompleteAsync(string stageName, string targetSsid, string pingTarget, TimeSpan timeout, CancellationToken token)
    {
        long started = Stopwatch.GetTimestamp();
        while (true)
        {
            WifiAdapterSnapshot snap = RefreshSnapshot();
            WifiPingResult ping = await _wifiControl.PingAsync(pingTarget, _timing.PingTimeoutMilliseconds, token).ConfigureAwait(false);
            if (snap.State == WifiAdapterConnectionState.Connected && !snap.IsApipaAddress && !string.IsNullOrWhiteSpace(snap.IPv4Address) && ping.IsReachable)
            {
                ResetFailureTracking();
                lock (_stateLock) _successBannerExpiresUtc = _timing.UtcNow().Add(_timing.SuccessBannerDuration);
                string ssid = string.IsNullOrEmpty(snap.ConnectedSsid) ? targetSsid : snap.ConnectedSsid, summary = $"{stageName}成功：已连接「{ssid}」（IP {snap.IPv4Address}，Ping {ping.DisplayText}）";
                _addLog(summary);
                SetStatus(snap, targetSsid, pingTarget, WifiVisualState.Healthy, ssid, $"已连接 · {ssid}", $"Ping 正常 ({ping.DisplayText})", 0, summary, WifiAlertSeverity.Success, true);
                _onWifiRecovered?.Invoke();
                return true;
            }
            if (Stopwatch.GetElapsedTime(started) >= timeout) return false;
            await Task.Delay(_timing.VerifyPollInterval, token).ConfigureAwait(false);
        }
    }

    /// <summary>轮询无线网卡快照直到满足给定条件或到达超时。</summary>
    private async Task<WifiAdapterSnapshot> PollSnapshotAsync(Func<WifiAdapterSnapshot, bool> condition, TimeSpan timeout, CancellationToken token)
    {
        long started = Stopwatch.GetTimestamp();
        WifiAdapterSnapshot snap = RefreshSnapshot();
        while (!condition(snap) && Stopwatch.GetElapsedTime(started) < timeout)
        {
            await Task.Delay(_timing.VerifyPollInterval, token).ConfigureAwait(false);
            snap = RefreshSnapshot();
        }
        return snap;
    }

    /// <summary>处理无网卡、自动重连关闭、缺少 Profile 与硬件开关关闭等前置护栏状态。</summary>
    private bool TryHandlePassiveBlocker(WifiAdapterSnapshot snap, string targetSsid, string effectivePingTarget, bool isAutoFailurePath)
    {
        if (snap.State == WifiAdapterConnectionState.NoAdapter)
        {
            ResetFailureTracking();
            if (!_loggedNoAdapter && isAutoFailurePath)
            {
                _loggedNoAdapter = true;
                _addLog("未检测到无线网卡，Wi-Fi 自动保活保持休眠。");
            }
            SetStatus(snap, targetSsid, effectivePingTarget, WifiVisualState.Inactive, "无无线网卡", "未检测到无线网卡", "无无线网卡（仅使用有线或离线）", 0, string.Empty, WifiAlertSeverity.Info, false);
            return true;
        }
        if (!Config.Auto_Reconnect_Enabled)
        {
            lock (_stateLock) _consecutiveFailures = 0;
            string inactiveCapsule = string.IsNullOrEmpty(snap.ConnectedSsid)
                ? (snap.State == WifiAdapterConnectionState.Connected ? "Wi-Fi 已连" : "Wi-Fi 未连")
                : snap.ConnectedSsid;
            SetStatus(snap, targetSsid, effectivePingTarget, WifiVisualState.Inactive, inactiveCapsule, "自动重连已关闭", string.Empty, 0, string.Empty, WifiAlertSeverity.Info, false, string.IsNullOrEmpty(snap.IPv4Address) ? $"网卡：{snap.InterfaceName}" : $"网卡：{snap.InterfaceName} · IP：{snap.IPv4Address}");
            return true;
        }
        if (IsAdapterActive(snap.State) && !snap.IsLocationAccessRestricted && snap.FindProfileNameForSsid(targetSsid) is null)
        {
            ResetFailureTracking();
            if (!string.Equals(_lastMissingProfileSsid, targetSsid, StringComparison.Ordinal))
            {
                _lastMissingProfileSsid = targetSsid;
                _addLog($"未在系统已保存 Wi-Fi 配置中找到强关联 SSID「{targetSsid}」，请先在 Windows 连接并保存该网络。");
            }
            SetStatus(snap, targetSsid, effectivePingTarget, WifiVisualState.Degraded, "缺少 Wi-Fi 配置", $"未保存「{targetSsid}」", "缺少系统 Wi-Fi 配置", 0, $"系统未保存强关联 Wi-Fi「{targetSsid}」的配置，请在 Windows 设置中连接并保存后再启用保活", WifiAlertSeverity.Warning, isAutoFailurePath);
            return true;
        }
        if (snap.State == WifiAdapterConnectionState.HardwareRadioOff)
        {
            lock (_stateLock) _consecutiveFailures = 0;
            SetStatus(snap, targetSsid, effectivePingTarget, WifiVisualState.Failed, "硬件开关已关", "Wi-Fi 硬件开关已关闭", "请打开物理无线开关", 0, "检测到 Wi-Fi 硬件开关已关闭，请先在设备机身打开物理无线开关", WifiAlertSeverity.Error, false);
            return true;
        }
        return false;
    }

    /// <summary>记录失败退避冷却时间、输出日志并更新界面告警。</summary>
    private bool FailWithCooldown(bool isManual, WifiAdapterSnapshot snap, string targetSsid, string pingTarget, string reason)
    {
        int cooldownSec;
        lock (_stateLock)
        {
            DateTime now = _timing.UtcNow();
            int[] schedule = _timing.BackoffCooldownSeconds.Length > 0 ? _timing.BackoffCooldownSeconds : [15, 30, 60, 120];
            if (isManual && _nextAutoRecoveryAllowedUtc is { } existing && existing > now) cooldownSec = Math.Max(1, (int)Math.Ceiling((existing - now).TotalSeconds));
            else
            {
                cooldownSec = schedule[isManual ? 0 : Math.Clamp(_backoffStage, 0, schedule.Length - 1)];
                if (!isManual && _backoffStage < schedule.Length - 1) _backoffStage++;
                _nextAutoRecoveryAllowedUtc = now.AddSeconds(cooldownSec);
            }
            _successBannerExpiresUtc = null;
        }
        string prompt = $"{reason}，{cooldownSec} 秒后自动重试";
        _addLog(prompt);
        SetStatus(snap, targetSsid, pingTarget, WifiVisualState.Failed, "Wi-Fi 恢复失败", "恢复失败（等待重试）", $"{cooldownSec} 秒后自动重试", ConsecutiveFailureCount, prompt, WifiAlertSeverity.Error, true);
        return false;
    }

    /// <summary>刷新健康状态展示并在成功横幅超期后自动收起警告。</summary>
    private void ApplyHealthyPresentation(WifiAdapterSnapshot snap, string targetSsid, string pingTarget, string note, DateTime now)
    {
        string headline = snap.State switch
        {
            WifiAdapterConnectionState.Connected when !string.IsNullOrEmpty(snap.ConnectedSsid) => $"已连接 · {snap.ConnectedSsid}",
            WifiAdapterConnectionState.Connected => snap.IsLocationAccessRestricted ? "Wi-Fi 已连接（系统未开定位，无法读取名称）" : "Wi-Fi 已连接",
            WifiAdapterConnectionState.Disabled => "有线/网络连通（无线网卡已禁用）",
            WifiAdapterConnectionState.RadioOff => "有线/网络连通（Wi-Fi 开关已关闭）",
            _ => snap.State == WifiAdapterConnectionState.NoAdapter ? "网络连通（无无线网卡）" : "网络连通（无线未连）",
        };
        string capsule = !string.IsNullOrEmpty(snap.ConnectedSsid)
            ? snap.ConnectedSsid
            : snap.State == WifiAdapterConnectionState.Connected
                ? "Wi-Fi 已连"
                : snap.State == WifiAdapterConnectionState.NoAdapter
                    ? "有线已连通"
                    : "Wi-Fi 待命";
        SetStatus(snap, targetSsid, pingTarget, WifiVisualState.Healthy, capsule, headline, note, 0, null, WifiAlertSeverity.Info, false, clearExpiredSuccessAt: now);
    }

    /// <summary>统一派发无线状态、胶囊、详情与可选告警到 UI 线程。</summary>
    private void SetStatus(WifiAdapterSnapshot snap, string targetSsid, string pingTarget, WifiVisualState state, string capsule, string headline, string note, int failureCount, string? alertText, WifiAlertSeverity severity, bool showAlert, string? detailOverride = null, DateTime? clearExpiredSuccessAt = null) => DispatchUi(() =>
    {
        ConsecutiveFailureCount = failureCount;
        ConnectedSsid = snap.ConnectedSsid;
        SignalQualityText = FormatSignal(snap.SignalQuality);
        VisualState = state;
        CapsuleText = capsule;
        StatusHeadline = headline;
        StatusDetailText = detailOverride ?? BuildAdapterSummary(snap, targetSsid, pingTarget, note);
        if (clearExpiredSuccessAt is { } now && (AlertSeverity == WifiAlertSeverity.Warning || (AlertSeverity == WifiAlertSeverity.Success && _successBannerExpiresUtc is { } exp && now >= exp))) ClearAlertUi();
        if (alertText is null) return;
        if (string.IsNullOrEmpty(alertText)) ClearAlertUi();
        else ShowAlertMessage(alertText, severity, showAlert);
    });

    /// <summary>设置恢复运行态标志与按钮可用状态。</summary>
    private void SetRecoveringUi(bool running, string? buttonText, string? detailText) => DispatchUi(() =>
    {
        IsRecovering = running;
        ManualButtonText = running ? buttonText ?? "恢复中..." : "断开重连 Wi-Fi";
        if (detailText is not null) StatusDetailText = detailText;
        ManualReconnectCommand.NotifyCanExecuteChanged();
        RestartAsAdministratorCommand.NotifyCanExecuteChanged();
    });

    /// <summary>以 UAC runas 启动管理员新实例并在成功后退出当前进程。</summary>
    private void ExecuteRestartAsAdministrator()
    {
        if (IsElevated || Interlocked.Exchange(ref _isRestartingAdminFlag, 1) != 0) return;
        RestartAsAdministratorCommand.NotifyCanExecuteChanged();
        try
        {
            WifiOperationResult res = _wifiControl.TryLaunchElevatedProcess(Environment.ProcessId);
            if (!res.Succeeded)
            {
                FailAdminRestart(res.Message, WifiAlertSeverity.Warning);
                return;
            }
            _addLog("已启动管理员权限实例，正在关闭当前普通权限进程...");
            _requestAppShutdown?.Invoke();
        }
        catch (Exception ex) { FailAdminRestart($"管理员提权重启异常：{ex.Message}", WifiAlertSeverity.Error); }
    }

    /// <summary>回滚提权重启状态并提示失败原因。</summary>
    private void FailAdminRestart(string message, WifiAlertSeverity severity)
    {
        Interlocked.Exchange(ref _isRestartingAdminFlag, 0);
        RestartAsAdministratorCommand.NotifyCanExecuteChanged();
        _addLog(message);
        DispatchUi(() => ShowAlertMessage(message, severity));
    }

    /// <summary>在 UI 线程显示告警消息浮层。</summary>
    private void ShowAlertMessage(string message, WifiAlertSeverity severity, bool showBanner = true)
    {
        AlertMessage = message;
        AlertSeverity = severity;
        if (showBanner) IsAlertBannerVisible = true;
    }

    /// <summary>同步修改自动保活开关配置并按需立即持久化。</summary>
    private void SetAutoReconnectEnabled(bool value, bool persistNow)
    {
        if (_syncingToggle || (Config.Auto_Reconnect_Enabled == value && _autoReconnectEnabled == value)) return;
        _syncingToggle = true;
        try
        {
            Config.Auto_Reconnect_Enabled = value;
            SetProperty(ref _autoReconnectEnabled, value, nameof(AutoReconnectEnabled));
            AutoReconnectField.Refresh();
        }
        finally { _syncingToggle = false; }
        if (!value)
        {
            ResetFailureTracking();
            DispatchUi(ResetUiFailures);
        }
        if (persistNow)
        {
            _saveGlobalSettings();
            _addLog($"Wi-Fi 自动重连已{(value ? "开启" : "关闭")}。");
        }
        NotifyKanbanFailure();
    }

    /// <summary>读取并缓存当前无线适配器最新快照，同时刷新界面可选热点与网卡列表。</summary>
    private WifiAdapterSnapshot RefreshSnapshot()
    {
        WifiAdapterSnapshot snap = _wifiControl.QuerySnapshot(Config.Adapter_Name);
        _latestSnapshot = snap;
        DispatchUi(() =>
        {
            EnsureOptionPresent(AvailableSsidOptions, Config.GetEffectiveTargetSsid());
            foreach (string ssid in snap.SavedProfiles.Select(static p => p.Ssid)) EnsureOptionPresent(AvailableSsidOptions, ssid);
            EnsureOptionPresent(AvailableSsidOptions, snap.ConnectedSsid);
            EnsureOptionPresent(AvailableAdapterOptions, AutoAdapterDisplayText);
            foreach (string adapter in snap.AllWirelessAdapterNames) EnsureOptionPresent(AvailableAdapterOptions, adapter);
        });
        return snap;
    }

    /// <summary>同步刷新管理员权限标签与详情提示文案。</summary>
    private void ApplyElevationPresentation(bool elevated)
    {
        IsElevated = elevated;
        PrivilegeHintText = elevated ? "管理员" : "普通权限·仅软重连";
        PrivilegeToolTip = elevated ? "管理员权限：支持 1 级软重连、2 级禁用/启用无线网卡、3 级重启 WlanSvc" : "普通权限：仅支持 1 级软重连；2/3 级硬复位网卡需以管理员身份运行";
        RestartAsAdministratorCommand.NotifyCanExecuteChanged();
    }

    /// <summary>刷新管理员权限状态与详情提示文案。</summary>
    private bool RefreshElevationState()
    {
        bool elevated = _wifiControl.IsProcessElevated;
        DispatchUi(() => ApplyElevationPresentation(elevated));
        return elevated;
    }

    /// <summary>同步确保下拉选项集合包含指定值并更新对应属性。</summary>
    private void SyncOption(ObservableCollection<string> list, ref string backingField, string value, string propertyName)
    {
        EnsureOptionPresent(list, value);
        if (string.Equals(backingField, value, StringComparison.Ordinal)) return;
        backingField = value;
        OnPropertyChanged(propertyName);
    }

    /// <summary>在 UI 线程重置连续异常次数显示与告警横幅。</summary>
    private void ResetUiFailures()
    {
        ConsecutiveFailureCount = 0;
        ClearAlertUi();
    }

    /// <summary>在 UI 线程清空告警浮层状态。</summary>
    private void ClearAlertUi()
    {
        IsAlertBannerVisible = false;
        AlertMessage = string.Empty;
    }

    /// <summary>清零连续失败计数与退避冷却计时。</summary>
    private void ResetFailureTracking()
    {
        lock (_stateLock)
        {
            _consecutiveFailures = _backoffStage = 0;
            _nextAutoRecoveryAllowedUtc = null;
        }
    }

    /// <summary>生成无线网卡、目标热点与 Ping 目标的详情摘要字符串。</summary>
    private static string BuildAdapterSummary(WifiAdapterSnapshot snap, string targetSsid, string pingTarget, string note)
    {
        List<string> parts = [];
        if (!string.IsNullOrEmpty(snap.InterfaceName)) parts.Add($"网卡：{snap.InterfaceName}");
        if (!string.IsNullOrEmpty(snap.IPv4Address)) parts.Add(snap.IsApipaAddress ? $"IP：{snap.IPv4Address}(APIPA)" : $"IP：{snap.IPv4Address}");
        parts.Add($"强关联：{targetSsid}");
        if (!string.IsNullOrEmpty(pingTarget)) parts.Add($"Ping：{pingTarget}");
        if (!string.IsNullOrEmpty(note)) parts.Add(note);
        return string.Join(" · ", parts);
    }

    /// <summary>将当前无线网卡与 Ping 异常分类为可读故障描述。</summary>
    private static string DescribeAnomaly(WifiAdapterSnapshot snap, string targetSsid, WifiPingResult pingResult) => snap.State switch
    {
        WifiAdapterConnectionState.Disabled => "无线网卡已被手动禁用",
        WifiAdapterConnectionState.RadioOff => "Windows Wi-Fi 开关已关闭",
        WifiAdapterConnectionState.HardwareRadioOff => "Wi-Fi 硬件开关已关闭",
        WifiAdapterConnectionState.ServiceStopped => "WLAN AutoConfig 服务未运行",
        WifiAdapterConnectionState.Disconnected => "无线网卡未连接热点",
        WifiAdapterConnectionState.Associating => "无线网卡正在尝试关联热点",
        _ when !string.IsNullOrEmpty(snap.ConnectedSsid) && !string.Equals(snap.ConnectedSsid, targetSsid, StringComparison.OrdinalIgnoreCase) => $"当前连在「{snap.ConnectedSsid}」而非「{targetSsid}」",
        _ when snap.IsApipaAddress || string.IsNullOrWhiteSpace(snap.IPv4Address) => "无线网卡未获取有效 DHCP IPv4",
        _ => $"Ping 目标({pingResult.DisplayText})",
    };

    /// <summary>判断无线适配器接口是否已就绪且未被禁用或停服。</summary>
    private static bool IsInterfacePresent(WifiAdapterSnapshot s) => s.InterfaceGuid != Guid.Empty && s.State is not (WifiAdapterConnectionState.NoAdapter or WifiAdapterConnectionState.Disabled or WifiAdapterConnectionState.ServiceStopped);

    /// <summary>判断接口是否处于可查询配置并发起连接的活动态。</summary>
    private static bool IsAdapterActive(WifiAdapterConnectionState s) => s is WifiAdapterConnectionState.Connected or WifiAdapterConnectionState.Disconnected or WifiAdapterConnectionState.Associating;

    /// <summary>格式化信号百分比展示字符串。</summary>
    private static string FormatSignal(int quality) => quality >= 0 ? $"{quality}%" : "—";

    /// <summary>若下拉集合尚未包含目标文本则追加。</summary>
    private static void EnsureOptionPresent(ObservableCollection<string> list, string option)
    {
        if (!string.IsNullOrWhiteSpace(option) && !list.Any(i => string.Equals(i, option, StringComparison.OrdinalIgnoreCase))) list.Add(option);
    }

    /// <summary>若存在已创建的 WPF Dispatcher 则派发到 UI 线程执行。</summary>
    private static void DispatchUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess()) action();
        else dispatcher.Invoke(action);
    }
}
