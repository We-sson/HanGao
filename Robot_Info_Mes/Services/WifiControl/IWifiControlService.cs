namespace Robot_Info_Mes.Services.WifiControl
{
    /// <summary>无线网卡当前关联状态。</summary>
    public enum WifiAdapterConnectionState
    {
        /// <summary>本机未检测到可用无线网卡。</summary>
        NoAdapter,

        /// <summary>WLAN AutoConfig 系统服务未运行。</summary>
        ServiceStopped,

        /// <summary>无线网卡在系统中处于禁用状态（如网络连接中手动禁用）。</summary>
        Disabled,

        /// <summary>Windows Wi-Fi 软件开关处于关闭状态（如任务栏手动关闭 Wi-Fi）。</summary>
        RadioOff,

        /// <summary>无线网卡硬件射频开关处于关闭状态（需人工打开物理开关）。</summary>
        HardwareRadioOff,

        /// <summary>无线网卡已启用但未关联任何 Wi-Fi。</summary>
        Disconnected,

        /// <summary>无线网卡正在扫描、关联或认证中。</summary>
        Associating,

        /// <summary>无线网卡已成功关联到某个 Wi-Fi 热点。</summary>
        Connected,
    }

    /// <summary>系统已保存的一条 Windows Wi-Fi 配置文件与对应 SSID 映射。</summary>
    public sealed record WifiSavedProfile(string ProfileName, string Ssid);

    /// <summary>单次无线网卡状态与已保存配置快照。</summary>
    public sealed record WifiAdapterSnapshot(
        Guid InterfaceGuid,
        string InterfaceName,
        string InterfaceDescription,
        WifiAdapterConnectionState State,
        string ConnectedSsid,
        int SignalQuality,
        string? IPv4Address,
        bool IsApipaAddress,
        IReadOnlyList<WifiSavedProfile> SavedProfiles,
        IReadOnlyList<string> AllWirelessAdapterNames)
    {
        /// <summary>表示本机未发现无线网卡的空快照。</summary>
        public static WifiAdapterSnapshot Empty { get; } = new(
            Guid.Empty,
            string.Empty,
            string.Empty,
            WifiAdapterConnectionState.NoAdapter,
            string.Empty,
            -1,
            null,
            false,
            [],
            []);

        /// <summary>在已保存配置中查找匹配目标 SSID 的 Windows Profile 名称；找不到返回 null。</summary>
        public string? FindProfileNameForSsid(string? targetSsid)
        {
            if (string.IsNullOrWhiteSpace(targetSsid))
            {
                return null;
            }

            string normalized = targetSsid.Trim();
            foreach (WifiSavedProfile profile in SavedProfiles)
            {
                if (string.Equals(profile.Ssid, normalized, StringComparison.Ordinal))
                {
                    return profile.ProfileName;
                }
            }

            foreach (WifiSavedProfile profile in SavedProfiles)
            {
                if (string.Equals(profile.ProfileName, normalized, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(profile.Ssid, normalized, StringComparison.OrdinalIgnoreCase))
                {
                    return profile.ProfileName;
                }
            }

            return null;
        }
    }

    /// <summary>单次 ICMP Ping 探测结果。</summary>
    public readonly record struct WifiPingResult(bool IsReachable, long RoundtripMilliseconds, string DisplayText);

    /// <summary>单次 Wi-Fi 恢复动作的执行结果。</summary>
    public readonly record struct WifiOperationResult(bool Succeeded, string Message, bool RequiresElevation = false);

    /// <summary>抽象本机无线网卡查询、Ping 探测与 1~3 级恢复操作，便于业务测试隔离系统调用。</summary>
    public interface IWifiControlService
    {
        /// <summary>当前进程是否具备管理员权限（用于决定能否执行 2/3 级硬复位）。</summary>
        bool IsProcessElevated { get; }

        /// <summary>读取当前无线网卡状态、SSID、信号、IPv4 与系统已保存 Wi-Fi 配置列表。</summary>
        WifiAdapterSnapshot QuerySnapshot(string? preferredAdapterName);

        /// <summary>向指定目标主机发送一次 ICMP Ping。</summary>
        Task<WifiPingResult> PingAsync(string targetHost, int timeoutMilliseconds, CancellationToken cancellationToken);

        /// <summary>尝试打开 Windows Wi-Fi 软件射频开关（应对任务栏手动关闭 Wi-Fi 场景）。</summary>
        Task<WifiOperationResult> EnsureWifiRadioOnAsync(
            Guid interfaceGuid,
            string interfaceName,
            CancellationToken cancellationToken);

        /// <summary>仅启用处于禁用状态的指定无线网卡（需管理员权限），绝不触碰有线网卡。</summary>
        Task<WifiOperationResult> EnableWirelessAdapterAsync(
            Guid interfaceGuid,
            string interfaceName,
            CancellationToken cancellationToken);

        /// <summary>1 级恢复：断开当前无线连接并按系统已保存配置重新连接目标 SSID。</summary>
        Task<WifiOperationResult> SoftReconnectAsync(
            Guid interfaceGuid,
            string interfaceName,
            string targetSsid,
            string? profileName,
            CancellationToken cancellationToken);

        /// <summary>2 级恢复（需管理员）：仅禁用再重新启用指定无线网卡，绝不触碰有线网卡。</summary>
        Task<WifiOperationResult> ResetWirelessAdapterAsync(
            Guid interfaceGuid,
            string interfaceName,
            CancellationToken cancellationToken);

        /// <summary>3 级恢复（需管理员）：重启 WlanSvc 服务并仅对目标无线网卡执行 DHCP 续租。</summary>
        Task<WifiOperationResult> RestartWlanServiceAndRenewIpAsync(
            Guid interfaceGuid,
            string interfaceName,
            CancellationToken cancellationToken);

        /// <summary>以管理员权限（UAC runas）启动当前程序的新实例，并传入当前进程 PID 以便新实例等待端口释放。</summary>
        WifiOperationResult TryLaunchElevatedProcess(int currentProcessId);
    }
}
