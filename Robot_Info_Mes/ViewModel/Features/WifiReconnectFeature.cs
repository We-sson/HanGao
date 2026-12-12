using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PropertyChanged;
using Robot_Info_Mes.Model;
using Robot_Info_Mes.Services.WifiControl;

namespace Robot_Info_Mes.ViewModel
{
    /// <summary>顶栏胶囊与详情卡片使用的 Wi-Fi 语义视觉状态。</summary>
    public enum WifiVisualState
    {
        /// <summary>初始化或首次检测中。</summary>
        Checking,

        /// <summary>网络正常（已连目标 SSID 且 Ping 通，或由有线正常连通）。</summary>
        Healthy,

        /// <summary>检测到异常、防抖计数中、冷却等待或配置缺失。</summary>
        Degraded,

        /// <summary>正在执行 1~3 级阶梯重连恢复。</summary>
        Recovering,

        /// <summary>连接断开或阶梯恢复失败。</summary>
        Failed,

        /// <summary>无无线网卡或自动保活已手动关闭且当前正常。</summary>
        Inactive,
    }

    /// <summary>UI 非阻塞浮层提示条的严重级别。</summary>
    public enum WifiAlertSeverity
    {
        None,
        Info,
        Warning,
        Error,
        Success,
    }

    /// <summary>Wi-Fi 检测、验证与冷却退避的时间参数；生产使用默认值，测试可注入极短耗时。</summary>
    internal sealed record WifiTimingOptions
    {
        public static WifiTimingOptions Default { get; } = new();

        public TimeSpan PingInterval { get; init; } = TimeSpan.FromSeconds(2);
        public int PingTimeoutMilliseconds { get; init; } = 1000;
        public TimeSpan KanbanWakeMinSpacing { get; init; } = TimeSpan.FromMilliseconds(800);
        public TimeSpan VerifyPollInterval { get; init; } = TimeSpan.FromMilliseconds(1500);
        public TimeSpan Tier1VerifyTimeout { get; init; } = TimeSpan.FromSeconds(10);
        public TimeSpan Tier2AdapterReadyTimeout { get; init; } = TimeSpan.FromSeconds(8);
        public TimeSpan Tier2VerifyTimeout { get; init; } = TimeSpan.FromSeconds(12);
        public TimeSpan Tier3VerifyTimeout { get; init; } = TimeSpan.FromSeconds(15);
        public TimeSpan SuccessBannerDuration { get; init; } = TimeSpan.FromSeconds(8);
        public int[] BackoffCooldownSeconds { get; init; } = [15, 30, 60, 120];
        public Func<DateTime> UtcNow { get; init; } = static () => DateTime.UtcNow;
    }

    /// <summary>
    /// 采集端 Wi-Fi 强关联状态检测、Ping 联动防抖与 1→2→3 级阶梯重连功能对象。
    /// </summary>
    /// <remarks>
    /// 防误触原则：先以 Ping 连通性为前置闸门，Ping 正常时仅展示当前无线状态、绝不触发重连；
    /// 仅在 Ping 连续异常达到配置阈值时，在 UI 给出明确提示并按「1 级软重连 → 2 级禁用/启用无线网卡 → 3 级重启 WlanSvc 与无线续租」阶梯恢复。
    /// </remarks>
    [DoNotNotify]
    public sealed partial class WifiReconnectFeature : ObservableObject
    {
        /// <summary>无线网卡下拉框中表示“自动识别无线网卡”的显示文本。</summary>
        public const string AutoAdapterDisplayText = "自动识别";

        private readonly File_Int_Model _rootConfig;
        private readonly IWifiControlService _wifiControl;
        private readonly Action<string> _addLog;
        private readonly Action _saveGlobalSettings;
        private readonly Action? _onRecovered;
        private readonly Action? _requestAppShutdown;
        private readonly WifiTimingOptions _timing;

        private readonly SemaphoreSlim _recoveryGate = new(1, 1);
        private readonly SemaphoreSlim _pingWakeSignal = new(0, 1);
        private readonly object _stateLock = new();

        private CancellationTokenSource? _recoveryCancelSource;
        private WifiAdapterSnapshot _latestSnapshot = WifiAdapterSnapshot.Empty;
        private DateTime _lastPingUtc = DateTime.MinValue;
        private DateTime? _nextAutoRecoveryAllowedUtc;
        private DateTime? _successBannerExpiresUtc;
        private int _consecutiveFailures;
        private int _isRecoveringFlag;
        private int _isRestartingAsAdminFlag;
        private int _backoffStage;
        private bool _alertDismissedByUser;
        private string _lastLoggedMissingProfileTarget = string.Empty;
        private bool _loggedNoAdapter;
        private bool _syncingAutoToggle;

        /// <summary>初始化 Wi-Fi 配置控件模型、状态摘要与手动重连/刷新/管理员重启命令。</summary>
        internal WifiReconnectFeature(
            File_Int_Model rootConfiguration,
            IWifiControlService wifiControl,
            Action<string> addLog,
            Action saveGlobalSettings,
            Action? onRecovered = null,
            WifiTimingOptions? timing = null,
            Action? requestAppShutdown = null)
        {
            _rootConfig = rootConfiguration;
            _wifiControl = wifiControl;
            _addLog = addLog;
            _saveGlobalSettings = saveGlobalSettings;
            _onRecovered = onRecovered;
            _requestAppShutdown = requestAppShutdown;
            _timing = timing ?? WifiTimingOptions.Default;

            IsElevated = _wifiControl.IsProcessElevated;
            PrivilegeHintText = IsElevated ? "管理员" : "普通权限·仅软重连";
            PrivilegeToolTip = IsElevated
                ? "管理员权限：支持 1 级软重连、2 级禁用/启用无线网卡、3 级重启 WlanSvc"
                : "普通权限：仅支持 1 级软重连；2/3 级硬复位网卡需以管理员身份运行";
            CapsuleText = "Wi-Fi 检测中";
            StatusHeadline = "等待检测";
            string initialPingTarget = Config.GetEffectivePingTarget(_rootConfig.Mes_Run_Parameters.Sever_Mes_Info_IP);
            StatusDetailText = string.IsNullOrWhiteSpace(initialPingTarget)
                ? $"目标 {Config.GetEffectiveTargetSsid()}"
                : $"目标 {Config.GetEffectiveTargetSsid()} · Ping {initialPingTarget}";
            AlertMessage = string.Empty;
            ManualButtonText = "断开重连 Wi-Fi";

            AutoReconnectField = new ToggleSettingField(
                "自动重连",
                () => Config.Auto_Reconnect_Enabled,
                value => SetAutoReconnectEnabled(value, persistNow: false),
                Config,
                nameof(WifiReconnectConfiguration.Auto_Reconnect_Enabled),
                onText: "开启",
                offText: "关闭",
                toolTip: "开启后跟随看板 Ping 连续异常自动开启并阶梯重连强关联 Wi-Fi；纯有线工位可关闭");

            FailureThresholdField = new SliderSettingField(
                "触发次数",
                "次",
                WifiReconnectConfiguration.MinFailureThreshold,
                WifiReconnectConfiguration.MaxFailureThreshold,
                1,
                () => Config.Failure_Threshold,
                v => Config.Failure_Threshold = (int)Math.Round(v),
                Config,
                nameof(WifiReconnectConfiguration.Failure_Threshold),
                "{0:F0}",
                85);

            AvailableSsidOptions = new ObservableCollection<string> { Config.GetEffectiveTargetSsid() };
            AvailableAdapterOptions = new ObservableCollection<string> { AutoAdapterDisplayText };
            if (!string.IsNullOrWhiteSpace(Config.Adapter_Name))
            {
                AvailableAdapterOptions.Add(Config.Adapter_Name);
            }

            // 构造阶段直接初始化后备字段，避免触发属性 setter 的落盘回调与运行期副作用。
            _selectedTargetSsid = Config.GetEffectiveTargetSsid();
            _selectedAdapterOption = string.IsNullOrWhiteSpace(Config.Adapter_Name)
                ? AutoAdapterDisplayText
                : Config.Adapter_Name;
            _autoReconnectEnabled = Config.Auto_Reconnect_Enabled;

            ManualReconnectCommand = new AsyncRelayCommand(ExecuteManualReconnectAsync, () => !IsRecovering);
            RefreshDiscoveryCommand = new RelayCommand(RefreshWirelessDiscovery);
            DismissAlertCommand = new RelayCommand(DismissAlertBanner);
            RestartAsAdministratorCommand = new RelayCommand(ExecuteRestartAsAdministrator, CanRestartAsAdministrator);
        }

        /// <summary>持久化 Wi-Fi 强关联配置节点。</summary>
        public WifiReconnectConfiguration Config => _rootConfig.Mes_Wifi_Reconnect;

        /// <summary>通信设置中的 Wi-Fi 自动保活开关行模型。</summary>
        public ToggleSettingField AutoReconnectField { get; }

        /// <summary>通信设置中的连续 Ping 失败触发阈值滑块行模型。</summary>
        public SliderSettingField FailureThresholdField { get; }

        /// <summary>可供选择的强关联 Wi-Fi SSID 列表（来自系统已保存配置并保留当前目标）。</summary>
        public ObservableCollection<string> AvailableSsidOptions { get; }

        /// <summary>可供选择的无线网卡列表（首项为“自动识别”）。</summary>
        public ObservableCollection<string> AvailableAdapterOptions { get; }

        /// <summary>当前进程是否具备管理员权限。</summary>
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(NeedsElevation))]
        public partial bool IsElevated { get; private set; }

        /// <summary>当前进程是否处于普通权限（仅在普通权限时展示“管理员重启”提权按钮）。</summary>
        public bool NeedsElevation => !IsElevated;

        /// <summary>权限能力简述（显示在状态详情卡片中）。</summary>
        [ObservableProperty]
        public partial string PrivilegeHintText { get; private set; }

        /// <summary>权限能力悬停详细说明。</summary>
        [ObservableProperty]
        public partial string PrivilegeToolTip { get; private set; }

        /// <summary>顶栏胶囊与状态点使用的语义状态。</summary>
        [ObservableProperty]
        public partial WifiVisualState VisualState { get; private set; }

        /// <summary>顶栏 S1 状态胶囊中展示的精简 Wi-Fi 文本。</summary>
        [ObservableProperty]
        public partial string CapsuleText { get; private set; }

        /// <summary>通讯明细卡片中展示的 Wi-Fi 状态主标题。</summary>
        [ObservableProperty]
        public partial string StatusHeadline { get; private set; }

        /// <summary>通讯明细卡片中展示的网卡、信号、IP 与目标摘要。</summary>
        [ObservableProperty]
        public partial string StatusDetailText { get; private set; }

        /// <summary>最近一次已关联的 Wi-Fi SSID。</summary>
        [ObservableProperty]
        public partial string ConnectedSsid { get; private set; } = string.Empty;

        /// <summary>最近一次信号强度文本（如 88% 或 —）。</summary>
        [ObservableProperty]
        public partial string SignalQualityText { get; private set; } = "—";

        /// <summary>当前连续 Ping 异常次数。</summary>
        [ObservableProperty]
        public partial int ConsecutiveFailureCount { get; private set; }

        /// <summary>是否正在执行 1~3 级 Wi-Fi 重连恢复。</summary>
        [ObservableProperty]
        public partial bool IsRecovering { get; private set; }

        /// <summary>手动重连按钮文案（空闲显示“断开重连 Wi-Fi”，执行中显示当前阶段）。</summary>
        [ObservableProperty]
        public partial string ManualButtonText { get; private set; }

        /// <summary>界面提示条及详情卡展示的告警/恢复进度文案。</summary>
        [ObservableProperty]
        public partial string AlertMessage { get; private set; }

        /// <summary>界面提示条的语义严重级别。</summary>
        [ObservableProperty]
        public partial WifiAlertSeverity AlertSeverity { get; private set; }

        /// <summary>是否显示顶部非阻塞 Wi-Fi 提示浮层。</summary>
        [ObservableProperty]
        public partial bool IsAlertBannerVisible { get; private set; }

        /// <summary>手动立即执行 1→2→3 级阶梯重连的命令（跳过防抖与冷却，共享防重入锁）。</summary>
        public IAsyncRelayCommand ManualReconnectCommand { get; }

        /// <summary>重新枚举本机无线网卡与系统已保存 Wi-Fi 配置列表的命令。</summary>
        public ICommand RefreshDiscoveryCommand { get; }

        /// <summary>手动关闭当前浮动提示条的命令。</summary>
        public ICommand DismissAlertCommand { get; }

        /// <summary>普通权限运行时请求 UAC 提权并以管理员身份重启当前软件的命令。</summary>
        public IRelayCommand RestartAsAdministratorCommand { get; }

        private bool _autoReconnectEnabled;

        /// <summary>状态明细卡片中快捷切换自动保活的双向属性；切换后立即生效并落盘。</summary>
        public bool AutoReconnectEnabled
        {
            get => _autoReconnectEnabled;
            set => SetAutoReconnectEnabled(value, persistNow: true);
        }

        private string _selectedTargetSsid = WifiReconnectConfiguration.DefaultTargetSsid;

        /// <summary>通信设置中选定或输入的强关联目标 SSID。</summary>
        public string SelectedTargetSsid
        {
            get => _selectedTargetSsid;
            set
            {
                string trimmed = value?.Trim() ?? string.Empty;
                if (!SetProperty(ref _selectedTargetSsid, trimmed))
                {
                    return;
                }

                Config.Target_Ssid = trimmed;
            }
        }

        private string _selectedAdapterOption = AutoAdapterDisplayText;

        /// <summary>通信设置中选定的无线网卡选项（“自动识别”对应空字符串）。</summary>
        public string SelectedAdapterOption
        {
            get => _selectedAdapterOption;
            set
            {
                string normalized = string.IsNullOrWhiteSpace(value) ? AutoAdapterDisplayText : value.Trim();
                if (!SetProperty(ref _selectedAdapterOption, normalized))
                {
                    return;
                }

                Config.Adapter_Name = string.Equals(normalized, AutoAdapterDisplayText, StringComparison.Ordinal)
                    ? string.Empty
                    : normalized;
            }
        }

        /// <summary>通知监控循环在最小间隔外尽快执行下一次 Ping 联动检查（如看板 TCP 上报失败时）。</summary>
        public void NotifyKanbanFailure()
        {
            try
            {
                _pingWakeSignal.Release();
            }
            catch (SemaphoreFullException)
            {
                // 已有待处理唤醒信号，无需重复释放。
            }
        }

        /// <summary>等待下一轮统一 Ping 周期，期间可被看板失败或配置热更新提前唤醒。</summary>
        internal async Task WaitForNextPingSlotAsync(CancellationToken cancellationToken)
        {
            bool wokenEarly = false;
            try
            {
                wokenEarly = await _pingWakeSignal.WaitAsync(_timing.PingInterval, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }

            if (wokenEarly)
            {
                TimeSpan elapsed = _timing.UtcNow() - _lastPingUtc;
                if (elapsed < _timing.KanbanWakeMinSpacing)
                {
                    TimeSpan wait = _timing.KanbanWakeMinSpacing - elapsed;
                    if (wait > TimeSpan.Zero)
                    {
                        await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
                    }
                }
            }
        }

        /// <summary>保存通信设置后热生效 Wi-Fi 参数：立即重置冷却与旧提示并触发新一轮检测。</summary>
        public void ApplyConfigurationChanges()
        {
            string effectiveSsid = Config.GetEffectiveTargetSsid();
            Config.Target_Ssid = effectiveSsid;
            Config.Failure_Threshold = Config.GetEffectiveFailureThreshold();

            lock (_stateLock)
            {
                _nextAutoRecoveryAllowedUtc = null;
                _backoffStage = 0;
                _lastLoggedMissingProfileTarget = string.Empty;
                _loggedNoAdapter = false;
                _alertDismissedByUser = false;
                if (!Config.Auto_Reconnect_Enabled)
                {
                    _consecutiveFailures = 0;
                }
            }

            DispatchUi(() =>
            {
                EnsureOptionPresent(AvailableSsidOptions, effectiveSsid);
                if (!string.Equals(_selectedTargetSsid, effectiveSsid, StringComparison.Ordinal))
                {
                    _selectedTargetSsid = effectiveSsid;
                    OnPropertyChanged(nameof(SelectedTargetSsid));
                }

                string adapterOption = string.IsNullOrWhiteSpace(Config.Adapter_Name)
                    ? AutoAdapterDisplayText
                    : Config.Adapter_Name;
                EnsureOptionPresent(AvailableAdapterOptions, adapterOption);
                if (!string.Equals(_selectedAdapterOption, adapterOption, StringComparison.Ordinal))
                {
                    _selectedAdapterOption = adapterOption;
                    OnPropertyChanged(nameof(SelectedAdapterOption));
                }

                _syncingAutoToggle = true;
                try
                {
                    SetProperty(ref _autoReconnectEnabled, Config.Auto_Reconnect_Enabled, nameof(AutoReconnectEnabled));
                    AutoReconnectField.Refresh();
                    FailureThresholdField.Refresh();
                }
                finally
                {
                    _syncingAutoToggle = false;
                }

                if (!Config.Auto_Reconnect_Enabled)
                {
                    ConsecutiveFailureCount = 0;
                    ClearAlertUi();
                }
            });

            _addLog(
                $"Wi-Fi 重连参数已即时生效：自动重连={(Config.Auto_Reconnect_Enabled ? "开启" : "关闭")}，" +
                $"强关联 SSID={effectiveSsid}，触发次数={Config.GetEffectiveFailureThreshold()} 次。");

            NotifyKanbanFailure();
        }

        /// <summary>扫描当前本机无线网卡和系统已保存 Wi-Fi 配置，供通信设置下拉选择。</summary>
        public void RefreshWirelessDiscovery()
        {
            _ = Task.Run(() =>
            {
                try
                {
                    WifiAdapterSnapshot snapshot = _wifiControl.QuerySnapshot(Config.Adapter_Name);
                    UpdateDiscoveryChoices(snapshot);
                    UpdateStatusPresentationFromSnapshot(snapshot);
                }
                catch (Exception ex)
                {
                    _addLog($"刷新无线网卡与 Wi-Fi 配置列表失败：{ex.Message}");
                }
            });
        }

        /// <summary>取消正在进行中的手动或自动恢复等待，供窗口退出阶段调用。</summary>
        public void Stop()
        {
            CancellationTokenSource? cts;
            lock (_stateLock)
            {
                cts = _recoveryCancelSource;
                _recoveryCancelSource = null;
            }

            if (cts is not null)
            {
                try
                {
                    cts.Cancel();
                }
                catch
                {
                }
            }
        }

        /// <summary>
        /// 执行一次完整的“Ping 探测 → Wi-Fi 状态读取 → 防误触判定 → 防抖累计 / 阶梯恢复”周期。
        /// </summary>
        internal async Task RunUnifiedPingCycleAsync(
            string kanbanServerIp,
            Func<bool> isKanbanTcpRecentlyHealthy,
            Action<WifiPingResult> updateKanbanPingUi,
            CancellationToken cancellationToken)
        {
            _lastPingUtc = _timing.UtcNow();

            string effectiveKanbanIp = kanbanServerIp?.Trim() ?? string.Empty;
            string effectiveWifiPingTarget = Config.GetEffectivePingTarget(effectiveKanbanIp);

            // 默认情况下自定义 Ping 目标留空，一次 Ping 同时服务于看板状态与 Wi-Fi 保活，避免重复发包。
            WifiPingResult kanbanPing = await _wifiControl
                .PingAsync(effectiveKanbanIp, _timing.PingTimeoutMilliseconds, cancellationToken)
                .ConfigureAwait(false);
            updateKanbanPingUi(kanbanPing);

            WifiPingResult wifiPing = string.Equals(effectiveWifiPingTarget, effectiveKanbanIp, StringComparison.OrdinalIgnoreCase)
                ? kanbanPing
                : await _wifiControl
                    .PingAsync(effectiveWifiPingTarget, _timing.PingTimeoutMilliseconds, cancellationToken)
                    .ConfigureAwait(false);

            await EvaluateCycleResultAsync(
                wifiPing,
                effectiveWifiPingTarget,
                isKanbanTcpRecentlyHealthy(),
                cancellationToken).ConfigureAwait(false);
        }

        /// <summary>根据单次 Ping 结果与实时无线快照推进防误触判定、防抖计数及阶梯恢复。</summary>
        internal async Task EvaluateCycleResultAsync(
            WifiPingResult pingResult,
            string effectivePingTarget,
            bool isKanbanTcpRecentlyHealthy,
            CancellationToken cancellationToken)
        {
            WifiAdapterSnapshot snapshot = _wifiControl.QuerySnapshot(Config.Adapter_Name);
            _latestSnapshot = snapshot;
            UpdateDiscoveryChoices(snapshot);

            // 若当前已有手动/自动恢复流程在执行，本轮只刷新无线快照，不重复计数或抢占恢复锁。
            if (Volatile.Read(ref _isRecoveringFlag) != 0)
            {
                return;
            }

            DateTime nowUtc = _timing.UtcNow();
            string targetSsid = Config.GetEffectiveTargetSsid();
            int threshold = Config.GetEffectiveFailureThreshold();

            // 1. 防误触前置闸门：只要 Ping 正常，直接归零失败计数并结束，绝不触发任何 Wi-Fi 断开/重启。
            if (pingResult.IsReachable)
            {
                HandlePingHealthy(snapshot, targetSsid, pingResult, effectivePingTarget, nowUtc);
                return;
            }

            // 2. Ping 失败，进入下一步无线诊断与安全护栏判断。
            if (snapshot.State == WifiAdapterConnectionState.NoAdapter)
            {
                HandleNoAdapterOnPingFailure(effectivePingTarget);
                return;
            }

            if (!Config.Auto_Reconnect_Enabled)
            {
                lock (_stateLock)
                {
                    _consecutiveFailures = 0;
                }

                DispatchUi(() =>
                {
                    ConsecutiveFailureCount = 0;
                    ConnectedSsid = snapshot.ConnectedSsid;
                    SignalQualityText = FormatSignal(snapshot.SignalQuality);
                    VisualState = WifiVisualState.Inactive;
                    CapsuleText = string.IsNullOrEmpty(snapshot.ConnectedSsid) ? "Wi-Fi 未连" : snapshot.ConnectedSsid;
                    StatusHeadline = "自动重连已关闭";
                    StatusDetailText = BuildAdapterSummary(snapshot, targetSsid, effectivePingTarget, string.Empty);
                    ClearAlertUi();
                });
                return;
            }

            // 仅当无线接口处于活动且射频开启状态时才校验已保存 Profile，避免关 Wi-Fi 或禁用网卡时误报缺少配置。
            bool canInspectProfiles = IsAdapterActiveForProfileLookup(snapshot.State);
            if (canInspectProfiles && snapshot.FindProfileNameForSsid(targetSsid) is null)
            {
                HandleMissingTargetProfile(snapshot, targetSsid, effectivePingTarget);
                return;
            }

            // 硬件无线物理开关关闭无法由软件打开，直接提示人工处理，避免反复尝试。
            if (snapshot.State == WifiAdapterConnectionState.HardwareRadioOff)
            {
                HandleHardwareRadioOff(snapshot, targetSsid, effectivePingTarget);
                return;
            }

            // 已连上目标 SSID 且 IP 正常，但看板业务 TCP 近期仍在正常收发（典型如主机防火墙禁 Ping），抑制误复位。
            bool connectedToTargetWithValidIp =
                snapshot.State == WifiAdapterConnectionState.Connected
                && string.Equals(snapshot.ConnectedSsid, targetSsid, StringComparison.OrdinalIgnoreCase)
                && !snapshot.IsApipaAddress
                && !string.IsNullOrWhiteSpace(snapshot.IPv4Address);

            if (connectedToTargetWithValidIp && isKanbanTcpRecentlyHealthy)
            {
                lock (_stateLock)
                {
                    _consecutiveFailures = 0;
                    _nextAutoRecoveryAllowedUtc = null;
                    _backoffStage = 0;
                }

                DispatchUi(() =>
                {
                    ConsecutiveFailureCount = 0;
                    ConnectedSsid = snapshot.ConnectedSsid;
                    SignalQualityText = FormatSignal(snapshot.SignalQuality);
                    VisualState = WifiVisualState.Healthy;
                    CapsuleText = snapshot.ConnectedSsid;
                    StatusHeadline = $"已连接 · {snapshot.ConnectedSsid}";
                    StatusDetailText = BuildAdapterSummary(snapshot, targetSsid, effectivePingTarget, "看板 TCP 正常（已抑制禁 Ping 误触）");
                    ClearExpiredSuccessOrWarningAlert(nowUtc);
                });
                return;
            }

            // 3. 跟随 Ping 累计连续异常次数（防抖）。
            int nextFailureCount;
            lock (_stateLock)
            {
                _consecutiveFailures++;
                nextFailureCount = _consecutiveFailures;
            }

            string anomalyReason = DescribeWirelessAnomaly(snapshot, targetSsid, pingResult);

            if (nextFailureCount < threshold)
            {
                string prompt = $"Ping 连续异常（{nextFailureCount}/{threshold}，{anomalyReason}），达到 {threshold} 次将自动软重连「{targetSsid}」";
                DispatchUi(() =>
                {
                    ConsecutiveFailureCount = nextFailureCount;
                    ConnectedSsid = snapshot.ConnectedSsid;
                    SignalQualityText = FormatSignal(snapshot.SignalQuality);
                    VisualState = WifiVisualState.Degraded;
                    CapsuleText = $"Wi-Fi 异常 {nextFailureCount}/{threshold}";
                    StatusHeadline = $"异常防抖 ({nextFailureCount}/{threshold})";
                    StatusDetailText = BuildAdapterSummary(snapshot, targetSsid, effectivePingTarget, anomalyReason);
                    ShowAlertUi(prompt, WifiAlertSeverity.Warning, forceReshow: nextFailureCount == 1);
                });
                return;
            }

            // 达到防抖阈值：检查退避冷却期。
            DateTime? nextAllowedUtc;
            lock (_stateLock)
            {
                nextAllowedUtc = _nextAutoRecoveryAllowedUtc;
            }

            if (nextAllowedUtc is { } deadline && nowUtc < deadline)
            {
                int remainingSeconds = Math.Max(1, (int)Math.Ceiling((deadline - nowUtc).TotalSeconds));
                string cooldownPrompt = $"Wi-Fi 自动恢复冷却中（{remainingSeconds} 秒后重试「{targetSsid}」），可点击手动立即重连";
                DispatchUi(() =>
                {
                    ConsecutiveFailureCount = nextFailureCount;
                    ConnectedSsid = snapshot.ConnectedSsid;
                    SignalQualityText = FormatSignal(snapshot.SignalQuality);
                    VisualState = WifiVisualState.Failed;
                    CapsuleText = $"Wi-Fi 冷却 {remainingSeconds}s";
                    StatusHeadline = $"冷却等待 ({remainingSeconds}s)";
                    StatusDetailText = BuildAdapterSummary(snapshot, targetSsid, effectivePingTarget, anomalyReason);
                    ShowAlertUi(cooldownPrompt, WifiAlertSeverity.Error, forceReshow: false);
                });
                return;
            }

            DispatchUi(() => ConsecutiveFailureCount = nextFailureCount);
            await ExecuteTieredRecoveryAsync(isManual: false, effectivePingTarget, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>手动点击“断开重连 Wi-Fi”入口：跳过防抖与冷却，立即走 1→2→3 级阶梯恢复。</summary>
        private async Task ExecuteManualReconnectAsync()
        {
            string targetIp = Config.GetEffectivePingTarget(_rootConfig.Mes_Run_Parameters.Sever_Mes_Info_IP);
            using var linkedCts = CreateRecoveryCts(CancellationToken.None);
            await ExecuteTieredRecoveryAsync(isManual: true, targetIp, linkedCts.Token).ConfigureAwait(false);
        }

        /// <summary>执行共享防重入锁保护下的 1→2→3 级阶梯恢复流程。</summary>
        internal async Task<bool> ExecuteTieredRecoveryAsync(
            bool isManual,
            string effectivePingTarget,
            CancellationToken cancellationToken)
        {
            if (!await _recoveryGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            {
                return false;
            }

            Volatile.Write(ref _isRecoveringFlag, 1);
            using var linkedCts = CreateRecoveryCts(cancellationToken);
            CancellationToken token = linkedCts.Token;
            int currentFailureSnapshot;
            lock (_stateLock)
            {
                currentFailureSnapshot = _consecutiveFailures;
            }

            string triggerLabel = isManual ? "手动触发" : $"Ping 连续异常 {currentFailureSnapshot} 次触发";
            string targetSsid = Config.GetEffectiveTargetSsid();

            try
            {
                SetRecoveryRunningUi(true, "准备重连...", $"正在启动 Wi-Fi 阶梯恢复（目标：{targetSsid}）...");
                _addLog($"Wi-Fi 恢复开始（{triggerLabel}）：目标 SSID={targetSsid}，Ping 目标={effectivePingTarget}。");

                WifiAdapterSnapshot snapshot = _wifiControl.QuerySnapshot(Config.Adapter_Name);
                _latestSnapshot = snapshot;
                UpdateDiscoveryChoices(snapshot);

                if (snapshot.State == WifiAdapterConnectionState.NoAdapter)
                {
                    string message = "未检测到无线网卡，无法执行 Wi-Fi 断开重连。";
                    _addLog(message);
                    DispatchUi(() =>
                    {
                        VisualState = WifiVisualState.Inactive;
                        CapsuleText = "无无线网卡";
                        StatusHeadline = "无无线网卡";
                        StatusDetailText = message;
                        ShowAlertUi(message, WifiAlertSeverity.Warning, forceReshow: true);
                    });
                    return false;
                }

                if (snapshot.State == WifiAdapterConnectionState.HardwareRadioOff)
                {
                    string message = "检测到 Wi-Fi 硬件开关已关闭，请先在设备机身打开物理无线开关。";
                    _addLog(message);
                    DispatchUi(() =>
                    {
                        VisualState = WifiVisualState.Failed;
                        CapsuleText = "硬件开关已关";
                        StatusHeadline = "Wi-Fi 硬件开关已关闭";
                        StatusDetailText = BuildAdapterSummary(snapshot, targetSsid, effectivePingTarget, "请打开物理无线开关");
                        ShowAlertUi(message, WifiAlertSeverity.Error, forceReshow: true);
                    });
                    return false;
                }

                // 0. 前置唤醒：若无线网卡被手动禁用，先尝试直接启用网卡（需管理员权限）。
                if (snapshot.State == WifiAdapterConnectionState.Disabled)
                {
                    bool elevatedForEnable = RefreshElevationState();
                    if (!elevatedForEnable)
                    {
                        string msg = "无线网卡已禁用；当前非管理员权限，无法自动启用无线网卡。";
                        _addLog(msg);
                        ScheduleFailureCooldown(isManual, snapshot, targetSsid, effectivePingTarget, msg);
                        return false;
                    }

                    SetRecoveryStageUi(
                        "启用无线网卡",
                        "正在启用无线网卡...",
                        "启用网卡中...",
                        $"检测到无线网卡「{snapshot.InterfaceName}」已禁用，正在自动启用...");

                    WifiOperationResult enableOp = await _wifiControl
                        .EnableWirelessAdapterAsync(snapshot.InterfaceGuid, snapshot.InterfaceName, token)
                        .ConfigureAwait(false);
                    _addLog($"[Wi-Fi 启用网卡] {enableOp.Message}");
                    if (enableOp.Succeeded)
                    {
                        snapshot = await WaitForAdapterPresentAfterEnableAsync(_timing.Tier2AdapterReadyTimeout, token).ConfigureAwait(false);
                        _latestSnapshot = snapshot;
                        UpdateDiscoveryChoices(snapshot);
                    }
                }

                // 0b. 前置开无线开关：若用户手动关闭了 Windows Wi-Fi 开关（软件射频关闭），先开启 Wi-Fi 再连接。
                if (snapshot.State == WifiAdapterConnectionState.RadioOff)
                {
                    SetRecoveryStageUi(
                        "开启 Wi-Fi 中",
                        "正在开启 Wi-Fi 开关...",
                        "开启 Wi-Fi 中...",
                        $"检测到 Wi-Fi 开关已关闭，正在自动开启 Wi-Fi 并连接「{targetSsid}」...");

                    WifiOperationResult radioOnOp = await _wifiControl
                        .EnsureWifiRadioOnAsync(snapshot.InterfaceGuid, snapshot.InterfaceName, token)
                        .ConfigureAwait(false);
                    _addLog($"[Wi-Fi 开启开关] {radioOnOp.Message}");

                    snapshot = await WaitForAdapterReadyAsync(_timing.Tier2AdapterReadyTimeout, token).ConfigureAwait(false);
                    _latestSnapshot = snapshot;
                    UpdateDiscoveryChoices(snapshot);
                }

                string? resolvedProfile = snapshot.FindProfileNameForSsid(targetSsid);
                bool canInspectProfiles = IsAdapterActiveForProfileLookup(snapshot.State);
                if (canInspectProfiles && resolvedProfile is null)
                {
                    string message = $"系统未保存强关联 Wi-Fi「{targetSsid}」的配置，请先在 Windows 连接并保存后再重试。";
                    _addLog(message);
                    DispatchUi(() =>
                    {
                        VisualState = WifiVisualState.Degraded;
                        CapsuleText = "缺少 Wi-Fi 配置";
                        StatusHeadline = $"未保存「{targetSsid}」";
                        StatusDetailText = BuildAdapterSummary(snapshot, targetSsid, effectivePingTarget, "缺少系统 Wi-Fi 配置");
                        ShowAlertUi(message, WifiAlertSeverity.Warning, forceReshow: true);
                    });
                    return false;
                }

                // ===== 1 级恢复：开启 Wi-Fi 开关（如关闭）并断开重连强关联 Wi-Fi =====
                if (IsAdapterActiveForProfileLookup(snapshot.State))
                {
                    SetRecoveryStageUi(
                        "Wi-Fi 软重连中",
                        "1 级软重连中...",
                        "软重连中...",
                        $"正在执行 1 级恢复：断开并重连强关联 Wi-Fi「{targetSsid}」...");

                    WifiOperationResult tier1Op = await _wifiControl
                        .SoftReconnectAsync(snapshot.InterfaceGuid, snapshot.InterfaceName, targetSsid, resolvedProfile, token)
                        .ConfigureAwait(false);
                    _addLog($"[Wi-Fi 1级] {tier1Op.Message}");

                    // 部分驱动在软开关关闭时仍报 Disconnected 而令 WlanConnect 失败，此时补一次开无线开关再试一次。
                    if (!tier1Op.Succeeded)
                    {
                        WifiOperationResult radioRetryOp = await _wifiControl
                            .EnsureWifiRadioOnAsync(snapshot.InterfaceGuid, snapshot.InterfaceName, token)
                            .ConfigureAwait(false);
                        _addLog($"[Wi-Fi 1级补开开关] {radioRetryOp.Message}");
                        if (radioRetryOp.Succeeded)
                        {
                            snapshot = await WaitForAdapterReadyAsync(_timing.Tier2AdapterReadyTimeout, token).ConfigureAwait(false);
                            resolvedProfile = snapshot.FindProfileNameForSsid(targetSsid) ?? resolvedProfile;
                            if (IsAdapterActiveForProfileLookup(snapshot.State))
                            {
                                tier1Op = await _wifiControl
                                    .SoftReconnectAsync(snapshot.InterfaceGuid, snapshot.InterfaceName, targetSsid, resolvedProfile, token)
                                    .ConfigureAwait(false);
                                _addLog($"[Wi-Fi 1级重试] {tier1Op.Message}");
                            }
                        }
                    }

                    if (tier1Op.Succeeded)
                    {
                        (bool ok, WifiAdapterSnapshot afterSnap, WifiPingResult afterPing) =
                            await WaitForRecoveryVerificationAsync(targetSsid, effectivePingTarget, _timing.Tier1VerifyTimeout, token)
                                .ConfigureAwait(false);
                        if (ok)
                        {
                            CompleteRecoverySuccess("1 级软重连", afterSnap, afterPing, targetSsid, effectivePingTarget);
                            return true;
                        }
                    }
                }

                // ===== 权限检查：2/3 级需要管理员权限，否则优雅降级 =====
                bool elevated = RefreshElevationState();

                if (!elevated)
                {
                    string downgradeMessage = $"1 级软重连未能连通「{targetSsid}」；当前非管理员权限，已跳过 2/3 级网卡复位与服务重启。";
                    _addLog(downgradeMessage);
                    ScheduleFailureCooldown(isManual, snapshot, targetSsid, effectivePingTarget, downgradeMessage);
                    return false;
                }

                // ===== 2 级恢复：禁用并重新启用无线网卡，并确认 Wi-Fi 软件开关开启 =====
                if (snapshot.State != WifiAdapterConnectionState.ServiceStopped)
                {
                    SetRecoveryStageUi(
                        "Wi-Fi 复位网卡",
                        "2 级复位无线网卡中...",
                        "复位网卡中...",
                        $"1 级软重连未恢复，正在执行 2 级恢复：关闭并重新启用无线网卡「{snapshot.InterfaceName}」...");

                    WifiOperationResult tier2Op = await _wifiControl
                        .ResetWirelessAdapterAsync(snapshot.InterfaceGuid, snapshot.InterfaceName, token)
                        .ConfigureAwait(false);
                    _addLog($"[Wi-Fi 2级] {tier2Op.Message}");

                    if (tier2Op.Succeeded)
                    {
                        WifiAdapterSnapshot afterResetSnap =
                            await WaitForAdapterPresentAfterEnableAsync(_timing.Tier2AdapterReadyTimeout, token).ConfigureAwait(false);
                        // Windows 禁用/启用网卡后会保留原 Wi-Fi 软件关闭状态，复位后必须显式确认开启射频开关。
                        WifiOperationResult tier2RadioOp = await _wifiControl
                            .EnsureWifiRadioOnAsync(afterResetSnap.InterfaceGuid, afterResetSnap.InterfaceName, token)
                            .ConfigureAwait(false);
                        _addLog($"[Wi-Fi 2级开开关] {tier2RadioOp.Message}");

                        WifiAdapterSnapshot readySnap =
                            await WaitForAdapterReadyAsync(_timing.Tier2AdapterReadyTimeout, token).ConfigureAwait(false);
                        string? tier2Profile = readySnap.FindProfileNameForSsid(targetSsid) ?? resolvedProfile;
                        if (readySnap.InterfaceGuid != Guid.Empty)
                        {
                            WifiOperationResult reconnectOp = await _wifiControl
                                .SoftReconnectAsync(readySnap.InterfaceGuid, readySnap.InterfaceName, targetSsid, tier2Profile, token)
                                .ConfigureAwait(false);
                            _addLog($"[Wi-Fi 2级重连] {reconnectOp.Message}");
                        }

                        (bool ok, WifiAdapterSnapshot afterSnap, WifiPingResult afterPing) =
                            await WaitForRecoveryVerificationAsync(targetSsid, effectivePingTarget, _timing.Tier2VerifyTimeout, token)
                                .ConfigureAwait(false);
                        if (ok)
                        {
                            CompleteRecoverySuccess("2 级无线网卡复位", afterSnap, afterPing, targetSsid, effectivePingTarget);
                            return true;
                        }
                    }
                }

                // ===== 3 级恢复：重启 WlanSvc 服务、确认开启 Wi-Fi 开关并仅对无线网卡续租 IP（永不重启电脑） =====
                SetRecoveryStageUi(
                    "Wi-Fi 重启服务",
                    "3 级重启 WLAN 服务中...",
                    "重启服务中...",
                    $"2 级复位未恢复，正在执行 3 级恢复：重启 WlanSvc 服务并重置无线网络「{snapshot.InterfaceName}」...");

                WifiOperationResult tier3Op = await _wifiControl
                    .RestartWlanServiceAndRenewIpAsync(snapshot.InterfaceGuid, snapshot.InterfaceName, token)
                    .ConfigureAwait(false);
                _addLog($"[Wi-Fi 3级] {tier3Op.Message}");

                if (tier3Op.Succeeded)
                {
                    WifiAdapterSnapshot afterSvcSnap =
                        await WaitForAdapterPresentAfterEnableAsync(_timing.Tier2AdapterReadyTimeout, token).ConfigureAwait(false);
                    WifiOperationResult tier3RadioOp = await _wifiControl
                        .EnsureWifiRadioOnAsync(afterSvcSnap.InterfaceGuid, afterSvcSnap.InterfaceName, token)
                        .ConfigureAwait(false);
                    _addLog($"[Wi-Fi 3级开开关] {tier3RadioOp.Message}");

                    WifiAdapterSnapshot readySnap =
                        await WaitForAdapterReadyAsync(_timing.Tier2AdapterReadyTimeout, token).ConfigureAwait(false);
                    string? tier3Profile = readySnap.FindProfileNameForSsid(targetSsid) ?? resolvedProfile;
                    if (readySnap.InterfaceGuid != Guid.Empty)
                    {
                        WifiOperationResult reconnectOp = await _wifiControl
                            .SoftReconnectAsync(readySnap.InterfaceGuid, readySnap.InterfaceName, targetSsid, tier3Profile, token)
                            .ConfigureAwait(false);
                        _addLog($"[Wi-Fi 3级重连] {reconnectOp.Message}");
                    }

                    (bool ok, WifiAdapterSnapshot afterSnap, WifiPingResult afterPing) =
                        await WaitForRecoveryVerificationAsync(targetSsid, effectivePingTarget, _timing.Tier3VerifyTimeout, token)
                            .ConfigureAwait(false);
                    if (ok)
                    {
                        CompleteRecoverySuccess("3 级 WLAN 服务恢复", afterSnap, afterPing, targetSsid, effectivePingTarget);
                        return true;
                    }
                }

                WifiAdapterSnapshot finalSnapshot = _wifiControl.QuerySnapshot(Config.Adapter_Name);
                _latestSnapshot = finalSnapshot;
                ScheduleFailureCooldown(
                    isManual,
                    finalSnapshot,
                    targetSsid,
                    effectivePingTarget,
                    $"Wi-Fi 1~3 级阶梯恢复均未连通「{targetSsid}」（目标 {effectivePingTarget} 不可达）");
                return false;
            }
            catch (OperationCanceledException)
            {
                _addLog("Wi-Fi 恢复流程已随程序退出取消。");
                return false;
            }
            catch (Exception ex)
            {
                string errorText = $"Wi-Fi 恢复异常：{ex.Message}";
                _addLog(errorText);
                ScheduleFailureCooldown(isManual, _latestSnapshot, targetSsid, effectivePingTarget, errorText);
                return false;
            }
            finally
            {
                lock (_stateLock)
                {
                    if (ReferenceEquals(_recoveryCancelSource, linkedCts))
                    {
                        _recoveryCancelSource = null;
                    }
                }

                SetRecoveryRunningUi(false, "断开重连 Wi-Fi", alertText: null);
                Volatile.Write(ref _isRecoveringFlag, 0);
                _recoveryGate.Release();
            }
        }

        /// <summary>Ping 检测正常时的前置防误触处理：清零异常计数与退避状态，仅更新界面只读无线展示。</summary>
        private void HandlePingHealthy(
            WifiAdapterSnapshot snapshot,
            string targetSsid,
            WifiPingResult pingResult,
            string effectivePingTarget,
            DateTime nowUtc)
        {
            bool hadFailures;
            lock (_stateLock)
            {
                hadFailures = _consecutiveFailures > 0;
                _consecutiveFailures = 0;
                _nextAutoRecoveryAllowedUtc = null;
                _backoffStage = 0;
                _loggedNoAdapter = false;
            }

            if (hadFailures)
            {
                _addLog($"Ping 已恢复正常（{pingResult.DisplayText}），已取消 Wi-Fi 异常计数。");
            }

            DispatchUi(() =>
            {
                ConsecutiveFailureCount = 0;
                ConnectedSsid = snapshot.ConnectedSsid;
                SignalQualityText = FormatSignal(snapshot.SignalQuality);

                if (snapshot.State == WifiAdapterConnectionState.NoAdapter)
                {
                    VisualState = WifiVisualState.Inactive;
                    CapsuleText = "无无线网卡";
                    StatusHeadline = "无无线网卡（网络正常）";
                    StatusDetailText = $"当前 Ping {effectivePingTarget} 正常（{pingResult.DisplayText}），本机无无线网卡";
                }
                else if (snapshot.State == WifiAdapterConnectionState.Connected)
                {
                    bool onTarget = string.Equals(snapshot.ConnectedSsid, targetSsid, StringComparison.OrdinalIgnoreCase);
                    VisualState = WifiVisualState.Healthy;
                    CapsuleText = string.IsNullOrEmpty(snapshot.ConnectedSsid) ? "Wi-Fi 已连" : snapshot.ConnectedSsid;
                    StatusHeadline = onTarget
                        ? $"已连接 · {snapshot.ConnectedSsid}"
                        : $"已连 {snapshot.ConnectedSsid}（Ping 正常）";
                    string note = onTarget
                        ? string.Empty
                        : "Ping 正常，未切换";
                    StatusDetailText = BuildAdapterSummary(snapshot, targetSsid, effectivePingTarget, note);
                }
                else
                {
                    VisualState = WifiVisualState.Inactive;
                    CapsuleText = "Wi-Fi 未连";
                    StatusHeadline = "无线未连接（Ping 正常）";
                    StatusDetailText = BuildAdapterSummary(snapshot, targetSsid, effectivePingTarget, "其他链路可达");
                }

                ClearExpiredSuccessOrWarningAlert(nowUtc);
            });
        }

        /// <summary>Ping 不可达且本机无无线网卡时进入休眠状态，仅首次记日志避免刷屏。</summary>
        private void HandleNoAdapterOnPingFailure(string effectivePingTarget)
        {
            bool shouldLog;
            lock (_stateLock)
            {
                _consecutiveFailures = 0;
                shouldLog = !_loggedNoAdapter;
                _loggedNoAdapter = true;
            }

            if (shouldLog)
            {
                _addLog($"检测到 Ping {effectivePingTarget} 不可达，但本机未发现无线网卡，Wi-Fi 自动重连已进入休眠。");
            }

            DispatchUi(() =>
            {
                ConsecutiveFailureCount = 0;
                ConnectedSsid = string.Empty;
                SignalQualityText = "—";
                VisualState = WifiVisualState.Inactive;
                CapsuleText = "无无线网卡";
                StatusHeadline = "无无线网卡";
                StatusDetailText = $"本机未检测到无线网卡（Ping {effectivePingTarget} 不可达）";
                ClearAlertUi();
            });
        }

        /// <summary>系统未保存强关联 SSID 配置时休眠保活并输出清晰提示，避免盲目复位无线网卡。</summary>
        private void HandleMissingTargetProfile(
            WifiAdapterSnapshot snapshot,
            string targetSsid,
            string effectivePingTarget)
        {
            bool shouldLog;
            lock (_stateLock)
            {
                _consecutiveFailures = 0;
                shouldLog = !string.Equals(_lastLoggedMissingProfileTarget, targetSsid, StringComparison.OrdinalIgnoreCase);
                _lastLoggedMissingProfileTarget = targetSsid;
            }

            string prompt = $"Ping 异常，但系统未保存强关联 Wi-Fi「{targetSsid}」的配置，请先在 Windows 连接保存或在通信设置中切换 SSID";
            if (shouldLog)
            {
                _addLog(prompt);
            }

            DispatchUi(() =>
            {
                ConsecutiveFailureCount = 0;
                ConnectedSsid = snapshot.ConnectedSsid;
                SignalQualityText = FormatSignal(snapshot.SignalQuality);
                VisualState = WifiVisualState.Degraded;
                CapsuleText = "缺少 Wi-Fi 配置";
                StatusHeadline = $"未保存「{targetSsid}」";
                StatusDetailText = BuildAdapterSummary(snapshot, targetSsid, effectivePingTarget, "缺少系统 Wi-Fi 配置");
                ShowAlertUi(prompt, WifiAlertSeverity.Warning, forceReshow: shouldLog);
            });
        }

        /// <summary>无线网卡硬件射频开关关闭时展示明确人工介入提示，不执行无效重试。</summary>
        private void HandleHardwareRadioOff(
            WifiAdapterSnapshot snapshot,
            string targetSsid,
            string effectivePingTarget)
        {
            lock (_stateLock)
            {
                _consecutiveFailures = 0;
            }

            string prompt = "检测到 Wi-Fi 硬件开关已关闭，请先在设备机身打开物理无线开关";
            DispatchUi(() =>
            {
                ConsecutiveFailureCount = 0;
                ConnectedSsid = string.Empty;
                SignalQualityText = "—";
                VisualState = WifiVisualState.Failed;
                CapsuleText = "硬件开关已关";
                StatusHeadline = "Wi-Fi 硬件开关已关闭";
                StatusDetailText = BuildAdapterSummary(snapshot, targetSsid, effectivePingTarget, "请打开物理无线开关");
                ShowAlertUi(prompt, WifiAlertSeverity.Error, forceReshow: false);
            });
        }

        /// <summary>判断无线接口当前是否处于可查询 Profile 并发起 WlanConnect 的活动状态。</summary>
        private static bool IsAdapterActiveForProfileLookup(WifiAdapterConnectionState state)
            => state is WifiAdapterConnectionState.Connected
                or WifiAdapterConnectionState.Disconnected
                or WifiAdapterConnectionState.Associating;

        /// <summary>判断当前是否允许触发“以管理员身份重启”（仅普通权限且未在恢复或重启流程中允许执行）。</summary>
        private bool CanRestartAsAdministrator()
            => NeedsElevation && !IsRecovering && Volatile.Read(ref _isRestartingAsAdminFlag) == 0;

        /// <summary>通过 UAC runas 启动管理员权限新实例，并在启动成功后有序关闭当前普通权限进程。</summary>
        private void ExecuteRestartAsAdministrator()
        {
            if (IsElevated || Interlocked.Exchange(ref _isRestartingAsAdminFlag, 1) != 0)
            {
                return;
            }

            RestartAsAdministratorCommand.NotifyCanExecuteChanged();
            try
            {
                WifiOperationResult launchResult = _wifiControl.TryLaunchElevatedProcess(Environment.ProcessId);
                if (!launchResult.Succeeded)
                {
                    Interlocked.Exchange(ref _isRestartingAsAdminFlag, 0);
                    RestartAsAdministratorCommand.NotifyCanExecuteChanged();
                    _addLog(launchResult.Message);
                    DispatchUi(() => ShowAlertUi(launchResult.Message, WifiAlertSeverity.Warning, forceReshow: true));
                    return;
                }

                _addLog("已启动管理员权限实例，正在关闭当前普通权限进程...");
                _requestAppShutdown?.Invoke();
            }
            catch (Exception ex)
            {
                Interlocked.Exchange(ref _isRestartingAsAdminFlag, 0);
                RestartAsAdministratorCommand.NotifyCanExecuteChanged();
                string errorMessage = $"管理员提权重启异常：{ex.Message}";
                _addLog(errorMessage);
                DispatchUi(() => ShowAlertUi(errorMessage, WifiAlertSeverity.Error, forceReshow: true));
            }
        }

        /// <summary>刷新进程管理员权限标志与详情卡权限徽章文案。</summary>
        private bool RefreshElevationState()
        {
            bool elevated = _wifiControl.IsProcessElevated;
            DispatchUi(() =>
            {
                IsElevated = elevated;
                PrivilegeHintText = elevated ? "管理员" : "普通权限·仅软重连";
                PrivilegeToolTip = elevated
                    ? "管理员权限：支持 1 级软重连、2 级禁用/启用无线网卡、3 级重启 WlanSvc"
                    : "普通权限：仅支持 1 级软重连；2/3 级硬复位网卡需以管理员身份运行";
                RestartAsAdministratorCommand.NotifyCanExecuteChanged();
            });
            return elevated;
        }

        /// <summary>启用无线网卡或重启服务后，等待接口从禁用/服务停止状态重新出现在 WLAN 枚举中（允许此时射频尚处关闭态）。</summary>
        private async Task<WifiAdapterSnapshot> WaitForAdapterPresentAfterEnableAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            long startedAt = Stopwatch.GetTimestamp();
            WifiAdapterSnapshot snapshot = _wifiControl.QuerySnapshot(Config.Adapter_Name);
            while (Stopwatch.GetElapsedTime(startedAt) < timeout)
            {
                if (snapshot.InterfaceGuid != Guid.Empty
                    && snapshot.State is not (WifiAdapterConnectionState.NoAdapter
                        or WifiAdapterConnectionState.Disabled
                        or WifiAdapterConnectionState.ServiceStopped))
                {
                    return snapshot;
                }

                await Task.Delay(_timing.VerifyPollInterval, cancellationToken).ConfigureAwait(false);
                snapshot = _wifiControl.QuerySnapshot(Config.Adapter_Name);
            }

            return snapshot;
        }

        /// <summary>2/3 级操作或开启 Wi-Fi 开关后按单调时钟等待无线网卡进入可关联状态。</summary>
        private async Task<WifiAdapterSnapshot> WaitForAdapterReadyAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            long startedAt = Stopwatch.GetTimestamp();
            WifiAdapterSnapshot snapshot = _wifiControl.QuerySnapshot(Config.Adapter_Name);
            while (Stopwatch.GetElapsedTime(startedAt) < timeout)
            {
                if (snapshot.InterfaceGuid != Guid.Empty && IsAdapterActiveForProfileLookup(snapshot.State))
                {
                    return snapshot;
                }

                await Task.Delay(_timing.VerifyPollInterval, cancellationToken).ConfigureAwait(false);
                snapshot = _wifiControl.QuerySnapshot(Config.Adapter_Name);
            }

            return snapshot;
        }

        /// <summary>按单调时钟轮询校验无线是否已连上目标 SSID、获取有效 IPv4 且目标 IP 可 Ping 通。</summary>
        private async Task<(bool Succeeded, WifiAdapterSnapshot Snapshot, WifiPingResult Ping)> WaitForRecoveryVerificationAsync(
            string targetSsid,
            string effectivePingTarget,
            TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            long startedAt = Stopwatch.GetTimestamp();
            WifiAdapterSnapshot snapshot = WifiAdapterSnapshot.Empty;
            WifiPingResult ping = new(false, -1, "不可达");

            while (true)
            {
                snapshot = _wifiControl.QuerySnapshot(Config.Adapter_Name);
                bool associatedOnTarget =
                    snapshot.State == WifiAdapterConnectionState.Connected
                    && string.Equals(snapshot.ConnectedSsid, targetSsid, StringComparison.OrdinalIgnoreCase)
                    && !snapshot.IsApipaAddress
                    && !string.IsNullOrWhiteSpace(snapshot.IPv4Address);

                if (associatedOnTarget)
                {
                    ping = await _wifiControl
                        .PingAsync(effectivePingTarget, _timing.PingTimeoutMilliseconds, cancellationToken)
                        .ConfigureAwait(false);
                    if (ping.IsReachable)
                    {
                        return (true, snapshot, ping);
                    }
                }

                if (Stopwatch.GetElapsedTime(startedAt) >= timeout)
                {
                    return (false, snapshot, ping);
                }

                await Task.Delay(_timing.VerifyPollInterval, cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>任一恢复阶段验证连通后更新健康状态、展示短时成功提示并通知看板循环立即重连。</summary>
        private void CompleteRecoverySuccess(
            string stageLabel,
            WifiAdapterSnapshot snapshot,
            WifiPingResult ping,
            string targetSsid,
            string effectivePingTarget)
        {
            _latestSnapshot = snapshot;
            DateTime nowUtc = _timing.UtcNow();
            lock (_stateLock)
            {
                _consecutiveFailures = 0;
                _nextAutoRecoveryAllowedUtc = null;
                _backoffStage = 0;
                _successBannerExpiresUtc = nowUtc + _timing.SuccessBannerDuration;
                _alertDismissedByUser = false;
            }

            string message = $"{stageLabel}成功：已恢复连接「{targetSsid}」（Ping {ping.DisplayText}）";
            _addLog(message);

            DispatchUi(() =>
            {
                ConsecutiveFailureCount = 0;
                ConnectedSsid = snapshot.ConnectedSsid;
                SignalQualityText = FormatSignal(snapshot.SignalQuality);
                VisualState = WifiVisualState.Healthy;
                CapsuleText = snapshot.ConnectedSsid;
                StatusHeadline = $"已恢复 · {snapshot.ConnectedSsid}";
                StatusDetailText = BuildAdapterSummary(snapshot, targetSsid, effectivePingTarget, $"{stageLabel}成功 · Ping {ping.DisplayText}");
                ShowAlertUi(message, WifiAlertSeverity.Success, forceReshow: true);
            });

            _onRecovered?.Invoke();
        }

        /// <summary>恢复未连通时设置递增退避冷却期（15s→30s→60s→120s）并刷新失败提示；手动触发不拉长自动冷却。</summary>
        private void ScheduleFailureCooldown(
            bool isManual,
            WifiAdapterSnapshot snapshot,
            string targetSsid,
            string effectivePingTarget,
            string reason)
        {
            int cooldownSeconds;
            lock (_stateLock)
            {
                DateTime nowUtc = _timing.UtcNow();
                int[] schedule = _timing.BackoffCooldownSeconds.Length > 0
                    ? _timing.BackoffCooldownSeconds
                    : [15, 30, 60, 120];

                if (isManual)
                {
                    // 手动触发失败不推进自动退避阶梯；若已有未到期的自动冷却则保持原到期时间，避免误拉长自动重试间隔。
                    if (_nextAutoRecoveryAllowedUtc is { } existing && existing > nowUtc)
                    {
                        cooldownSeconds = Math.Max(1, (int)Math.Ceiling((existing - nowUtc).TotalSeconds));
                    }
                    else
                    {
                        cooldownSeconds = schedule[0];
                        _nextAutoRecoveryAllowedUtc = nowUtc.AddSeconds(cooldownSeconds);
                    }
                }
                else
                {
                    int stageIndex = Math.Clamp(_backoffStage, 0, schedule.Length - 1);
                    cooldownSeconds = schedule[stageIndex];
                    if (_backoffStage < schedule.Length - 1)
                    {
                        _backoffStage++;
                    }

                    _nextAutoRecoveryAllowedUtc = nowUtc.AddSeconds(cooldownSeconds);
                }

                _successBannerExpiresUtc = null;
            }

            string prompt = $"{reason}，{cooldownSeconds} 秒后自动重试";
            _addLog(prompt);

            DispatchUi(() =>
            {
                ConnectedSsid = snapshot.ConnectedSsid;
                SignalQualityText = FormatSignal(snapshot.SignalQuality);
                VisualState = WifiVisualState.Failed;
                CapsuleText = "Wi-Fi 恢复失败";
                StatusHeadline = "恢复失败（等待重试）";
                StatusDetailText = BuildAdapterSummary(snapshot, targetSsid, effectivePingTarget, $"{cooldownSeconds} 秒后自动重试");
                ShowAlertUi(prompt, WifiAlertSeverity.Error, forceReshow: true);
            });
        }

        /// <summary>同步修改自动保活开关配置与界面状态，按需立即落盘并清空旧异常计数。</summary>
        private void SetAutoReconnectEnabled(bool value, bool persistNow)
        {
            if (_syncingAutoToggle)
            {
                return;
            }

            bool changed = Config.Auto_Reconnect_Enabled != value || _autoReconnectEnabled != value;
            if (!changed)
            {
                return;
            }

            _syncingAutoToggle = true;
            try
            {
                Config.Auto_Reconnect_Enabled = value;
                SetProperty(ref _autoReconnectEnabled, value, nameof(AutoReconnectEnabled));
                AutoReconnectField.Refresh();
            }
            finally
            {
                _syncingAutoToggle = false;
            }

            if (!value)
            {
                lock (_stateLock)
                {
                    _consecutiveFailures = 0;
                    _nextAutoRecoveryAllowedUtc = null;
                    _backoffStage = 0;
                }

                DispatchUi(() =>
                {
                    ConsecutiveFailureCount = 0;
                    ClearAlertUi();
                });
            }

            if (persistNow)
            {
                _saveGlobalSettings();
                _addLog($"Wi-Fi 自动重连已{(value ? "开启" : "关闭")}。");
                NotifyKanbanFailure();
            }
        }

        /// <summary>合并本机已保存 Wi-Fi 配置、当前热点与配置目标，原地刷新下拉选项列表。</summary>
        private void UpdateDiscoveryChoices(WifiAdapterSnapshot snapshot)
        {
            string configuredSsid = Config.GetEffectiveTargetSsid();
            string configuredAdapter = Config.Adapter_Name;

            List<string> ssids = [];
            void AddUniqueSsid(string? s)
            {
                if (!string.IsNullOrWhiteSpace(s) && !ssids.Contains(s.Trim(), StringComparer.OrdinalIgnoreCase))
                {
                    ssids.Add(s.Trim());
                }
            }

            AddUniqueSsid(configuredSsid);
            AddUniqueSsid(WifiReconnectConfiguration.DefaultTargetSsid);
            AddUniqueSsid(snapshot.ConnectedSsid);
            foreach (WifiSavedProfile profile in snapshot.SavedProfiles)
            {
                AddUniqueSsid(profile.Ssid);
            }

            List<string> adapters = [AutoAdapterDisplayText];
            if (!string.IsNullOrWhiteSpace(configuredAdapter)
                && !adapters.Contains(configuredAdapter, StringComparer.OrdinalIgnoreCase))
            {
                adapters.Add(configuredAdapter);
            }

            foreach (string name in snapshot.AllWirelessAdapterNames)
            {
                if (!string.IsNullOrWhiteSpace(name) && !adapters.Contains(name, StringComparer.OrdinalIgnoreCase))
                {
                    adapters.Add(name);
                }
            }

            DispatchUi(() =>
            {
                SyncObservableCollection(AvailableSsidOptions, ssids);
                SyncObservableCollection(AvailableAdapterOptions, adapters);
            });
        }

        /// <summary>手动刷新发现列表后同步更新初始无线摘要展示。</summary>
        private void UpdateStatusPresentationFromSnapshot(WifiAdapterSnapshot snapshot)
        {
            string targetSsid = Config.GetEffectiveTargetSsid();
            string pingTarget = Config.GetEffectivePingTarget(_rootConfig.Mes_Run_Parameters.Sever_Mes_Info_IP);

            DispatchUi(() =>
            {
                ConnectedSsid = snapshot.ConnectedSsid;
                SignalQualityText = FormatSignal(snapshot.SignalQuality);
                if (VisualState == WifiVisualState.Checking)
                {
                    StatusDetailText = BuildAdapterSummary(snapshot, targetSsid, pingTarget, "等待 Ping 探测");
                }
            });
        }

        /// <summary>切换恢复执行中状态、按钮可用性与初始进度提示。</summary>
        private void SetRecoveryRunningUi(bool running, string buttonText, string? alertText)
        {
            DispatchUi(() =>
            {
                IsRecovering = running;
                ManualButtonText = buttonText;
                ManualReconnectCommand.NotifyCanExecuteChanged();
                RestartAsAdministratorCommand.NotifyCanExecuteChanged();
                if (running)
                {
                    VisualState = WifiVisualState.Recovering;
                    if (!string.IsNullOrEmpty(alertText))
                    {
                        ShowAlertUi(alertText, WifiAlertSeverity.Info, forceReshow: true);
                    }
                }
            });
        }

        /// <summary>更新 1/2/3 级恢复阶段的胶囊文案、主状态标题、按钮文案与顶部提示条。</summary>
        private void SetRecoveryStageUi(string capsuleText, string headline, string buttonText, string alertText)
        {
            DispatchUi(() =>
            {
                VisualState = WifiVisualState.Recovering;
                CapsuleText = capsuleText;
                StatusHeadline = headline;
                ManualButtonText = buttonText;
                ShowAlertUi(alertText, WifiAlertSeverity.Info, forceReshow: true);
            });
        }

        /// <summary>更新界面告警/进度提示内容与可见性，支持关键状态切换时强制重新显示。</summary>
        private void ShowAlertUi(string message, WifiAlertSeverity severity, bool forceReshow)
        {
            if (forceReshow)
            {
                lock (_stateLock)
                {
                    _alertDismissedByUser = false;
                }
            }

            bool dismissed;
            lock (_stateLock)
            {
                dismissed = _alertDismissedByUser;
            }

            AlertMessage = message;
            AlertSeverity = severity;
            IsAlertBannerVisible = !dismissed && severity != WifiAlertSeverity.None && !string.IsNullOrWhiteSpace(message);
        }

        /// <summary>Ping 恢复正常后自动清理警告提示，并在成功提示超过展示时长后隐藏。</summary>
        private void ClearExpiredSuccessOrWarningAlert(DateTime nowUtc)
        {
            DateTime? successUntil;
            lock (_stateLock)
            {
                successUntil = _successBannerExpiresUtc;
            }

            if (AlertSeverity == WifiAlertSeverity.Success && successUntil is { } until && nowUtc < until)
            {
                return;
            }

            lock (_stateLock)
            {
                _successBannerExpiresUtc = null;
            }

            ClearAlertUi();
        }

        /// <summary>清空提示文案与告警级别并隐藏浮层提示条。</summary>
        private void ClearAlertUi()
        {
            AlertMessage = string.Empty;
            AlertSeverity = WifiAlertSeverity.None;
            IsAlertBannerVisible = false;
        }

        /// <summary>用户主动关闭浮层提示条时隐藏当前提示，后续新异常阶段仍会重新提示。</summary>
        private void DismissAlertBanner()
        {
            lock (_stateLock)
            {
                _alertDismissedByUser = true;
            }

            DispatchUi(() => IsAlertBannerVisible = false);
        }

        /// <summary>创建与外部生命周期关联的恢复取消源并登记，供退出清理时中止等待。</summary>
        private CancellationTokenSource CreateRecoveryCts(CancellationToken outerToken)
        {
            CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(outerToken);
            lock (_stateLock)
            {
                _recoveryCancelSource = linked;
            }

            return linked;
        }

        /// <summary>将无线快照状态与 Ping 结果归结为简明的中文异常原因，供防抖提示展示。</summary>
        private static string DescribeWirelessAnomaly(
            WifiAdapterSnapshot snapshot,
            string targetSsid,
            WifiPingResult pingResult)
        {
            return snapshot.State switch
            {
                WifiAdapterConnectionState.ServiceStopped => "WLAN 服务未运行",
                WifiAdapterConnectionState.Disabled => "无线网卡已禁用",
                WifiAdapterConnectionState.RadioOff => "Wi-Fi 开关已关闭",
                WifiAdapterConnectionState.HardwareRadioOff => "Wi-Fi 硬件开关已关闭",
                WifiAdapterConnectionState.Disconnected => "Wi-Fi 已断开",
                WifiAdapterConnectionState.Associating => "Wi-Fi 关联中",
                WifiAdapterConnectionState.Connected when !string.Equals(snapshot.ConnectedSsid, targetSsid, StringComparison.OrdinalIgnoreCase)
                    => $"已连非目标热点「{snapshot.ConnectedSsid}」",
                WifiAdapterConnectionState.Connected when snapshot.IsApipaAddress
                    => $"无线 IP 异常（{snapshot.IPv4Address}）",
                WifiAdapterConnectionState.Connected when string.IsNullOrWhiteSpace(snapshot.IPv4Address)
                    => "无线网卡未获取 IPv4",
                _ => $"已连「{snapshot.ConnectedSsid}」但 Ping {pingResult.DisplayText}",
            };
        }

        /// <summary>拼装单行精简无线摘要（网卡、IP、目标 SSID、检测用看板 Ping IP 与补充状态）。</summary>
        private string BuildAdapterSummary(
            WifiAdapterSnapshot snapshot,
            string targetSsid,
            string pingTarget,
            string extraNote)
        {
            string adapter = string.IsNullOrWhiteSpace(snapshot.InterfaceName) ? "未识别" : snapshot.InterfaceName;
            string ipPart = string.IsNullOrWhiteSpace(snapshot.IPv4Address) ? string.Empty : $" · {snapshot.IPv4Address}";
            string pingPart = string.IsNullOrWhiteSpace(pingTarget) ? string.Empty : $" · Ping {pingTarget}";
            string notePart = string.IsNullOrWhiteSpace(extraNote) ? string.Empty : $" · {extraNote}";
            return $"{adapter}{ipPart} · 目标 {targetSsid}{pingPart}{notePart}";
        }

        /// <summary>将 0~100 信号质量格式化为百分比文本，未知时返回破折号。</summary>
        private static string FormatSignal(int signalQuality)
            => signalQuality is >= 0 and <= 100 ? $"{signalQuality}%" : "—";

        /// <summary>确保指定配置项存在于下拉集合中，避免界面绑定选中项丢失。</summary>
        private static void EnsureOptionPresent(ObservableCollection<string> target, string option)
        {
            if (!string.IsNullOrWhiteSpace(option) && !target.Contains(option))
            {
                target.Add(option);
            }
        }

        /// <summary>按原地差异同步下拉选项集合，避免整表清空导致展开中的 ComboBox 重置选择。</summary>
        private static void SyncObservableCollection(ObservableCollection<string> target, IReadOnlyList<string> desired)
        {
            if (target.Count == desired.Count && target.SequenceEqual(desired, StringComparer.Ordinal))
            {
                return;
            }

            // 原地增删避免 Clear() 导致正在展开或输入的 ComboBox 丢失选中项。
            for (int i = target.Count - 1; i >= 0; i--)
            {
                if (!desired.Contains(target[i], StringComparer.Ordinal))
                {
                    target.RemoveAt(i);
                }
            }

            foreach (string item in desired)
            {
                if (!target.Contains(item))
                {
                    target.Add(item);
                }
            }
        }

        /// <summary>将状态属性更新安全派发到 WPF UI 线程；无 Dispatcher（如控制台单测）时直接同步执行。</summary>
        private static void DispatchUi(Action action)
        {
            if (SocketListenerUtility.AppDispatcher is not null)
            {
                SocketListenerUtility.InvokeOnUi(action);
            }
            else
            {
                action();
            }
        }
    }
}
