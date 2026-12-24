namespace Robot_Info_Mes.Services.WifiControl
{
    /// <summary>无线网卡当前关联状态。</summary>
    public enum WifiAdapterConnectionState
    {
        /// <summary>本机未检测到可用无线网卡。</summary>
        NoAdapter,
        /// <summary>WLAN AutoConfig 系统服务未运行。</summary>
        ServiceStopped,
        /// <summary>无线网卡在系统中处于禁用状态。</summary>
        Disabled,
        /// <summary>Windows Wi-Fi 软件开关处于关闭状态。</summary>
        RadioOff,
        /// <summary>无线网卡硬件射频开关处于关闭状态。</summary>
        HardwareRadioOff,
        /// <summary>无线网卡已启用但未关联任何 Wi-Fi。</summary>
        Disconnected,
        /// <summary>无线网卡正在扫描、关联或认证中。</summary>
        Associating,
        /// <summary>无线网卡已成功关联到某个 Wi-Fi 热点。</summary>
        Connected,
    }

    /// <summary>系统已保存的 Windows Wi-Fi 配置文件与 SSID 映射。</summary>
    /// <param name="ProfileName">Windows 无线配置文件名称。</param>
    /// <param name="Ssid">对应的无线网络 SSID。</param>
    public sealed record WifiSavedProfile(string ProfileName, string Ssid);

    /// <summary>单次无线网卡状态与已保存配置快照。</summary>
    /// <param name="InterfaceGuid">无线网卡接口 GUID。</param>
    /// <param name="InterfaceName">网络连接显示名称。</param>
    /// <param name="InterfaceDescription">无线网卡硬件描述。</param>
    /// <param name="State">当前连接与开关状态。</param>
    /// <param name="ConnectedSsid">当前已关联的 SSID。</param>
    /// <param name="SignalQuality">当前信号百分比（无信号为 -1）。</param>
    /// <param name="IPv4Address">当前无线网卡 IPv4 地址。</param>
    /// <param name="IsApipaAddress">是否为 169.254.x.x 自动私有地址。</param>
    /// <param name="SavedProfiles">该网卡已保存的系统 Wi-Fi 配置列表。</param>
    /// <param name="AllWirelessAdapterNames">探测到的全部无线网卡名称。</param>
    /// <param name="IsLocationAccessRestricted">Windows 位置权限关闭导致 WLAN 名称或配置读取受限。</param>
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
        IReadOnlyList<string> AllWirelessAdapterNames,
        bool IsLocationAccessRestricted = false)
    {
        /// <summary>表示本机未发现无线网卡的空快照。</summary>
        public static WifiAdapterSnapshot Empty { get; } = new(Guid.Empty, string.Empty, string.Empty, WifiAdapterConnectionState.NoAdapter, string.Empty, -1, null, false, [], []);

        /// <summary>在已保存配置中查找匹配目标 SSID 的 Windows Profile 名称；找不到返回 null。</summary>
        public string? FindProfileNameForSsid(string? targetSsid)
        {
            if (string.IsNullOrWhiteSpace(targetSsid))
            {
                return null;
            }

            string normalized = targetSsid.Trim();
            return SavedProfiles.FirstOrDefault(p => string.Equals(p.Ssid, normalized, StringComparison.Ordinal))?.ProfileName
                ?? SavedProfiles.FirstOrDefault(p => string.Equals(p.ProfileName, normalized, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(p.Ssid, normalized, StringComparison.OrdinalIgnoreCase))?.ProfileName;
        }
    }

    /// <summary>单次 ICMP Ping 探测结果。</summary>
    /// <param name="IsReachable">目标是否可达。</param>
    /// <param name="RoundtripMilliseconds">往返时延（毫秒）。</param>
    /// <param name="DisplayText">界面展示用的状态文本。</param>
    public readonly record struct WifiPingResult(bool IsReachable, long RoundtripMilliseconds, string DisplayText);

    /// <summary>单次 Wi-Fi 恢复动作执行结果。</summary>
    /// <param name="Succeeded">操作是否成功。</param>
    /// <param name="Message">结果说明消息。</param>
    /// <param name="RequiresElevation">是否因缺少管理员权限而失败。</param>
    public readonly record struct WifiOperationResult(bool Succeeded, string Message, bool RequiresElevation = false);

    /// <summary>抽象无线网卡查询、Ping 探测与 1~3 级恢复操作。</summary>
    public interface IWifiControlService
    {
        /// <summary>当前进程是否具备管理员权限。</summary>
        bool IsProcessElevated { get; }

        /// <summary>读取当前无线网卡状态、SSID、信号、IPv4 与系统已保存配置列表。</summary>
        WifiAdapterSnapshot QuerySnapshot(string? preferredAdapterName);

        /// <summary>向指定目标主机发送一次 ICMP Ping。</summary>
        Task<WifiPingResult> PingAsync(string targetHost, int timeoutMilliseconds, CancellationToken cancellationToken);

        /// <summary>尝试打开 Windows Wi-Fi 软件射频开关。</summary>
        Task<WifiOperationResult> EnsureWifiRadioOnAsync(Guid interfaceGuid, string interfaceName, CancellationToken cancellationToken);

        /// <summary>仅启用处于禁用状态的指定无线网卡。</summary>
        Task<WifiOperationResult> EnableWirelessAdapterAsync(Guid interfaceGuid, string interfaceName, CancellationToken cancellationToken);

        /// <summary>1 级恢复：断开当前连接并按系统已保存配置重连目标 SSID。</summary>
        Task<WifiOperationResult> SoftReconnectAsync(Guid interfaceGuid, string interfaceName, string targetSsid, string? profileName, CancellationToken cancellationToken);

        /// <summary>2 级恢复：仅禁用再重新启用指定无线网卡。</summary>
        Task<WifiOperationResult> ResetWirelessAdapterAsync(Guid interfaceGuid, string interfaceName, CancellationToken cancellationToken);

        /// <summary>3 级恢复：重启 WlanSvc 服务并仅对目标无线网卡执行 DHCP 续租。</summary>
        Task<WifiOperationResult> RestartWlanServiceAndRenewIpAsync(Guid interfaceGuid, string interfaceName, CancellationToken cancellationToken);

        /// <summary>以管理员权限启动当前程序新实例并传递退出等待 PID。</summary>
        WifiOperationResult TryLaunchElevatedProcess(int currentProcessId);
    }
}
