using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Xml.Linq;
using Microsoft.Win32;
using Windows.Devices.Radios;

namespace Robot_Info_Mes.Services.WifiControl
{
    /// <summary>
    /// 基于 Windows Native Wifi API (<c>wlanapi.dll</c>)、WinRT <see cref="Radio"/> 与定向命令行工具的无线网卡状态检测及 1~3 级阶梯恢复实现。
    /// </summary>
    /// <remarks>
    /// 所有网卡操作均严格绑定到经 <c>WlanEnumInterfaces</c>、<see cref="NetworkInterfaceType.Wireless80211"/>
    /// 或注册表 <c>*IfType=71</c>（IEEE 802.11）确认的无线接口，绝不触碰连机器人或 PLC 的有线以太网口。
    /// </remarks>
    public sealed class WindowsWifiControlService : IWifiControlService
    {
        private const uint ErrorSuccess = 0;
        private const uint ErrorServiceNotActive = 1062;
        private const uint WlanIntfOpcodeRadioState = 6;
        private const uint WlanIntfOpcodeCurrentConnection = 7;
        private const uint WlanConnectionModeProfile = 0;
        private const uint Dot11BssTypeAny = 3;
        private const uint Dot11RadioStateOn = 1;
        private const uint Dot11RadioStateOff = 2;
        private const int IfTypeIeee80211 = 71;
        private const uint CmLocateDevNodeNormal = 0;
        private const int ProcessTimeoutMilliseconds = 15_000;

        private const string NetworkAdapterClassKey = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}";
        private const string NetworkConnectionKey = @"SYSTEM\CurrentControlSet\Control\Network\{4D36E972-E325-11CE-BFC1-08002BE10318}";

        // 缓存已确认属于无线网卡的 GUID 与友好名称，供网卡短暂禁用或 WlanSvc 停止期间仍能定向恢复。
        private readonly ConcurrentDictionary<Guid, CachedWirelessAdapter> _knownWirelessAdapters = new();

        /// <inheritdoc />
        public bool IsProcessElevated
        {
            get
            {
                try
                {
                    using WindowsIdentity identity = WindowsIdentity.GetCurrent();
                    var principal = new WindowsPrincipal(identity);
                    return principal.IsInRole(WindowsBuiltInRole.Administrator);
                }
                catch
                {
                    return false;
                }
            }
        }

        /// <inheritdoc />
        public WifiAdapterSnapshot QuerySnapshot(string? preferredAdapterName)
        {
            Dictionary<Guid, NetworkInterface> allNicsByGuid = ReadNetworkInterfacesByGuid();
            List<NetworkInterface> wirelessNics = allNicsByGuid.Values
                .Where(static nic => nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
                .ToList();

            foreach (NetworkInterface nic in wirelessNics)
            {
                if (Guid.TryParse(nic.Id, out Guid nicGuid))
                {
                    _knownWirelessAdapters[nicGuid] = new CachedWirelessAdapter(nicGuid, nic.Name, nic.Description);
                }
            }

            // 同时探测注册表中处于在位但已禁用的 802.11 无线网卡，避免程序启动前手动禁用网卡被误判为“无无线网卡”。
            foreach (CachedWirelessAdapter presentWireless in DiscoverPresentRegistryWirelessAdapters())
            {
                _knownWirelessAdapters.TryAdd(presentWireless.Guid, presentWireless);
            }

            IntPtr clientHandle = IntPtr.Zero;
            uint openResult = WlanOpenHandle(2, IntPtr.Zero, out _, out clientHandle);
            if (openResult != ErrorSuccess)
            {
                if (openResult == ErrorServiceNotActive)
                {
                    return BuildFallbackSnapshotWhenWlanUnavailable(preferredAdapterName, wirelessNics, serviceStopped: true);
                }

                return BuildFallbackSnapshotWhenWlanUnavailable(preferredAdapterName, wirelessNics, serviceStopped: false);
            }

            try
            {
                List<WlanInterfaceEntry> entries = EnumerateWlanInterfaces(clientHandle, allNicsByGuid);
                if (entries.Count == 0)
                {
                    return BuildFallbackSnapshotWhenWlanUnavailable(preferredAdapterName, wirelessNics, serviceStopped: false);
                }

                foreach (WlanInterfaceEntry entry in entries)
                {
                    _knownWirelessAdapters[entry.InterfaceGuid] = new CachedWirelessAdapter(
                        entry.InterfaceGuid,
                        entry.InterfaceName,
                        entry.InterfaceDescription);
                }

                IReadOnlyList<string> allNames = entries
                    .Select(static e => e.InterfaceName)
                    .Concat(_knownWirelessAdapters.Values.Select(static c => c.Name))
                    .Where(static name => !string.IsNullOrWhiteSpace(name))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();

                WlanInterfaceEntry selected = SelectPreferredInterface(entries, preferredAdapterName);
                IReadOnlyList<WifiSavedProfile> profiles = ReadSavedProfiles(clientHandle, selected.InterfaceGuid);
                (WifiAdapterConnectionState state, string connectedSsid, int signalQuality) =
                    QueryConnectionDetails(clientHandle, selected);

                // 当界面报告未连接或未就绪时，进一步查询软/硬件射频开关状态，精确区分“手动关 Wi-Fi 开关”与普通断连。
                if (state != WifiAdapterConnectionState.Connected)
                {
                    RadioSwitchStatus radioStatus = QueryRadioSwitchStatus(clientHandle, selected.InterfaceGuid);
                    if (radioStatus == RadioSwitchStatus.HardwareOff)
                    {
                        state = WifiAdapterConnectionState.HardwareRadioOff;
                    }
                    else if (radioStatus == RadioSwitchStatus.SoftwareOff)
                    {
                        state = WifiAdapterConnectionState.RadioOff;
                    }
                }

                (string? ipv4, bool isApipa) = ReadIPv4Info(allNicsByGuid.GetValueOrDefault(selected.InterfaceGuid));

                return new WifiAdapterSnapshot(
                    selected.InterfaceGuid,
                    selected.InterfaceName,
                    selected.InterfaceDescription,
                    state,
                    connectedSsid,
                    signalQuality,
                    ipv4,
                    isApipa,
                    profiles,
                    allNames);
            }
            finally
            {
                if (clientHandle != IntPtr.Zero)
                {
                    _ = WlanCloseHandle(clientHandle, IntPtr.Zero);
                }
            }
        }

        /// <inheritdoc />
        public async Task<WifiPingResult> PingAsync(
            string targetHost,
            int timeoutMilliseconds,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(targetHost))
            {
                return new WifiPingResult(false, -1, "未配置");
            }

            try
            {
                using Ping ping = new();
                PingReply reply = await ping
                    .SendPingAsync(targetHost.Trim(), TimeSpan.FromMilliseconds(Math.Clamp(timeoutMilliseconds, 200, 10_000)), cancellationToken: cancellationToken)
                    .ConfigureAwait(false);

                bool reachable = reply.Status == IPStatus.Success;
                string displayText = reachable
                    ? $"{reply.RoundtripTime} ms"
                    : reply.Status == IPStatus.TimedOut ? "超时" : "不可达";
                return new WifiPingResult(reachable, reachable ? reply.RoundtripTime : -1, displayText);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return new WifiPingResult(false, -1, "不可达");
            }
        }

        /// <inheritdoc />
        public async Task<WifiOperationResult> EnsureWifiRadioOnAsync(
            Guid interfaceGuid,
            string interfaceName,
            CancellationToken cancellationToken)
        {
            bool anyAttemptSucceeded = false;
            List<string> notes = [];

            // 1. 优先调用 Windows 10/11 Radio Management (WinRT Radio API)，直接对应任务栏 Wi-Fi 软件开关。
            try
            {
                RadioAccessStatus access = await Radio.RequestAccessAsync().AsTask(cancellationToken).ConfigureAwait(false);
                if (access == RadioAccessStatus.Allowed)
                {
                    IReadOnlyList<Radio> radios = await Radio.GetRadiosAsync().AsTask(cancellationToken).ConfigureAwait(false);
                    foreach (Radio radio in radios)
                    {
                        if (radio.Kind != RadioKind.WiFi)
                        {
                            continue;
                        }

                        if (radio.State == RadioState.On)
                        {
                            anyAttemptSucceeded = true;
                            continue;
                        }

                        if (radio.State == RadioState.Off)
                        {
                            RadioAccessStatus setStatus = await radio.SetStateAsync(RadioState.On).AsTask(cancellationToken).ConfigureAwait(false);
                            if (setStatus == RadioAccessStatus.Allowed)
                            {
                                anyAttemptSucceeded = true;
                                notes.Add($"WinRT Radio({radio.Name}) 已开启");
                            }
                            else
                            {
                                notes.Add($"WinRT Radio({radio.Name}) 返回 {setStatus}");
                            }
                        }
                        else if (radio.State == RadioState.Disabled)
                        {
                            notes.Add($"WinRT Radio({radio.Name}) 处于 Disabled");
                        }
                    }
                }
                else
                {
                    notes.Add($"WinRT Radio 权限={access}");
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                notes.Add($"WinRT Radio 异常：{ex.Message}");
            }

            // 2. 同时通过 Native Wifi API WlanSetInterface(wlan_intf_opcode_radio_state) 对所有 PHY 开启软件射频，双路径兜底。
            if (interfaceGuid != Guid.Empty)
            {
                (bool nativeOk, bool hardwareOff, string nativeNote) = TrySetNativeSoftwareRadioOn(interfaceGuid);
                if (!string.IsNullOrEmpty(nativeNote))
                {
                    notes.Add(nativeNote);
                }

                if (hardwareOff)
                {
                    return new WifiOperationResult(false, "检测到 Wi-Fi 硬件开关已关闭，请先人工打开物理无线开关。");
                }

                if (nativeOk)
                {
                    anyAttemptSucceeded = true;
                }
            }

            // 等待射频开关完成状态切换，避免立即 WlanConnect 时仍处于未就绪态。
            if (anyAttemptSucceeded)
            {
                await WaitForRadioOnAsync(interfaceGuid, TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
                string detail = notes.Count > 0 ? $"（{string.Join("；", notes)}）" : string.Empty;
                return new WifiOperationResult(true, $"已确认 Wi-Fi 软件开关开启{detail}。");
            }

            string failDetail = notes.Count > 0 ? string.Join("；", notes) : "未能开启无线软件射频开关";
            return new WifiOperationResult(false, $"开启 Wi-Fi 软件开关失败：{failDetail}");
        }

        /// <inheritdoc />
        public async Task<WifiOperationResult> EnableWirelessAdapterAsync(
            Guid interfaceGuid,
            string interfaceName,
            CancellationToken cancellationToken)
        {
            if (!IsProcessElevated)
            {
                return new WifiOperationResult(false, "当前非管理员权限，无法启用已禁用的无线网卡。", RequiresElevation: true);
            }

            string resolvedName = ResolveVerifiedWirelessAdapterName(interfaceGuid, interfaceName);
            if (string.IsNullOrEmpty(resolvedName))
            {
                return new WifiOperationResult(false, "未能确认目标无线网卡身份，已中止启用操作以保护有线网口。");
            }

            ProcessExecutionResult enableResult = await RunProcessAsync(
                "netsh",
                $"interface set interface name=\"{EscapeArgument(resolvedName)}\" admin=enabled",
                cancellationToken).ConfigureAwait(false);

            if (enableResult.ExitCode != 0)
            {
                return new WifiOperationResult(false, $"启用无线网卡“{resolvedName}”失败：{enableResult.Summary}");
            }

            return new WifiOperationResult(true, $"已重新启用无线网卡“{resolvedName}”。");
        }

        /// <inheritdoc />
        public async Task<WifiOperationResult> SoftReconnectAsync(
            Guid interfaceGuid,
            string interfaceName,
            string targetSsid,
            string? profileName,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(targetSsid))
            {
                return new WifiOperationResult(false, "目标 SSID 为空，无法执行软重连。");
            }

            if (interfaceGuid == Guid.Empty)
            {
                return new WifiOperationResult(false, "未找到可用无线网卡接口。");
            }

            string effectiveProfile = string.IsNullOrWhiteSpace(profileName) ? targetSsid.Trim() : profileName.Trim();

            IntPtr clientHandle = IntPtr.Zero;
            uint openResult = WlanOpenHandle(2, IntPtr.Zero, out _, out clientHandle);
            if (openResult != ErrorSuccess)
            {
                return new WifiOperationResult(false, $"打开 WLAN 服务失败（错误码 {openResult}）。");
            }

            try
            {
                Guid guid = interfaceGuid;
                _ = WlanDisconnect(clientHandle, ref guid, IntPtr.Zero);
                await Task.Delay(1200, cancellationToken).ConfigureAwait(false);

                var parameters = new WLAN_CONNECTION_PARAMETERS
                {
                    wlanConnectionMode = WlanConnectionModeProfile,
                    strProfile = effectiveProfile,
                    pDot11Ssid = IntPtr.Zero,
                    pDesiredBssidList = IntPtr.Zero,
                    dot11BssType = Dot11BssTypeAny,
                    dwFlags = 0,
                };

                uint connectResult = WlanConnect(clientHandle, ref guid, ref parameters, IntPtr.Zero);
                if (connectResult == ErrorSuccess)
                {
                    return new WifiOperationResult(true, $"已发起 1 级软重连（配置：{effectiveProfile}）。");
                }

                // Native API 未命中时尝试同网卡 netsh 回退一次，仍然严格限定无线接口名。
                if (!string.IsNullOrWhiteSpace(interfaceName))
                {
                    ProcessExecutionResult fallback = await RunProcessAsync(
                        "netsh",
                        $"wlan connect name=\"{EscapeArgument(effectiveProfile)}\" ssid=\"{EscapeArgument(targetSsid.Trim())}\" interface=\"{EscapeArgument(interfaceName)}\"",
                        cancellationToken).ConfigureAwait(false);
                    if (fallback.ExitCode == 0)
                    {
                        return new WifiOperationResult(true, $"已通过 netsh 发起 1 级软重连（配置：{effectiveProfile}）。");
                    }

                    return new WifiOperationResult(
                        false,
                        $"1 级软重连失败（WlanConnect={connectResult}，netsh={fallback.Summary}）。");
                }

                return new WifiOperationResult(false, $"1 级软重连失败（WlanConnect 错误码 {connectResult}）。");
            }
            finally
            {
                if (clientHandle != IntPtr.Zero)
                {
                    _ = WlanCloseHandle(clientHandle, IntPtr.Zero);
                }
            }
        }

        /// <inheritdoc />
        public async Task<WifiOperationResult> ResetWirelessAdapterAsync(
            Guid interfaceGuid,
            string interfaceName,
            CancellationToken cancellationToken)
        {
            if (!IsProcessElevated)
            {
                return new WifiOperationResult(false, "当前非管理员权限，无法禁用/启用无线网卡。", RequiresElevation: true);
            }

            string resolvedName = ResolveVerifiedWirelessAdapterName(interfaceGuid, interfaceName);
            if (string.IsNullOrEmpty(resolvedName))
            {
                return new WifiOperationResult(false, "未能确认目标无线网卡身份，已中止 2 级复位以保护有线网口。");
            }

            ProcessExecutionResult disableResult = await RunProcessAsync(
                "netsh",
                $"interface set interface name=\"{EscapeArgument(resolvedName)}\" admin=disabled",
                cancellationToken).ConfigureAwait(false);

            if (disableResult.ExitCode != 0)
            {
                return new WifiOperationResult(false, $"禁用无线网卡“{resolvedName}”失败：{disableResult.Summary}");
            }

            bool reEnabled = false;
            string enableError = string.Empty;
            try
            {
                await Task.Delay(2500, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                // 一旦已禁用无线网卡，即便程序正在退出或取消，也必须在 finally 中无条件恢复启用，避免网卡长期遗留禁用态。
                for (int attempt = 0; attempt < 2 && !reEnabled; attempt++)
                {
                    if (attempt > 0)
                    {
                        await Task.Delay(1500, CancellationToken.None).ConfigureAwait(false);
                    }

                    ProcessExecutionResult enableResult = await RunProcessAsync(
                        "netsh",
                        $"interface set interface name=\"{EscapeArgument(resolvedName)}\" admin=enabled",
                        CancellationToken.None).ConfigureAwait(false);

                    reEnabled = enableResult.ExitCode == 0;
                    enableError = enableResult.Summary;
                }
            }

            if (!reEnabled)
            {
                return new WifiOperationResult(false, $"重新启用无线网卡“{resolvedName}”失败：{enableError}");
            }

            return new WifiOperationResult(true, $"已完成无线网卡“{resolvedName}”禁用并重新启用。");
        }

        /// <inheritdoc />
        public async Task<WifiOperationResult> RestartWlanServiceAndRenewIpAsync(
            Guid interfaceGuid,
            string interfaceName,
            CancellationToken cancellationToken)
        {
            if (!IsProcessElevated)
            {
                return new WifiOperationResult(false, "当前非管理员权限，无法重启 WlanSvc 服务。", RequiresElevation: true);
            }

            _ = await RunProcessAsync("sc.exe", "stop WlanSvc", cancellationToken).ConfigureAwait(false);
            await WaitForWlanServiceStateAsync(wantRunning: false, TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);

            ProcessExecutionResult startResult = await RunProcessAsync("sc.exe", "start WlanSvc", cancellationToken).ConfigureAwait(false);
            bool running = await WaitForWlanServiceStateAsync(wantRunning: true, TimeSpan.FromSeconds(12), cancellationToken).ConfigureAwait(false);
            if (!running)
            {
                return new WifiOperationResult(false, $"重启 WlanSvc 服务失败：{startResult.Summary}");
            }

            // 等待 WLAN 服务完成无线接口重枚举。
            await Task.Delay(2000, cancellationToken).ConfigureAwait(false);

            string resolvedName = ResolveVerifiedWirelessAdapterName(interfaceGuid, interfaceName);
            if (!string.IsNullOrEmpty(resolvedName) && IsWirelessAdapterDhcpEnabled(interfaceGuid, resolvedName))
            {
                // 严格按无线网卡名称续租 DHCP，绝不执行全局 ipconfig /renew 干扰有线网口。
                _ = await RunProcessAsync("ipconfig", $"/release \"{EscapeArgument(resolvedName)}\"", cancellationToken).ConfigureAwait(false);
                _ = await RunProcessAsync("ipconfig", $"/renew \"{EscapeArgument(resolvedName)}\"", cancellationToken).ConfigureAwait(false);
            }

            return new WifiOperationResult(true, "已重启 WlanSvc 服务并完成无线网络初始化。");
        }

        /// <inheritdoc />
        public WifiOperationResult TryLaunchElevatedProcess(int currentProcessId)
        {
            const int errorCancelled = 1223;
            string? processPath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(processPath) || !File.Exists(processPath))
            {
                return new WifiOperationResult(false, "无法定位当前程序可执行文件路径，无法发起管理员重启。");
            }

            List<string> forwardArgs = BuildElevatedForwardArguments(Environment.GetCommandLineArgs(), currentProcessId);
            var startInfo = new ProcessStartInfo
            {
                FileName = processPath,
                Arguments = string.Join(" ", forwardArgs.Select(QuoteCommandLineArgument)),
                WorkingDirectory = Path.GetDirectoryName(processPath) ?? Environment.CurrentDirectory,
                UseShellExecute = true,
                Verb = "runas",
            };

            try
            {
                using Process? started = Process.Start(startInfo);
                return started is not null
                    ? new WifiOperationResult(true, "已发起管理员权限实例启动。")
                    : new WifiOperationResult(false, "未能启动管理员权限实例。");
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == errorCancelled)
            {
                return new WifiOperationResult(false, "已取消管理员提权重启。");
            }
            catch (Exception ex)
            {
                return new WifiOperationResult(false, $"以管理员身份启动失败：{ex.Message}");
            }
        }

        /// <summary>整理透传给管理员新实例的命令行参数：剔除旧的 --wait-pid 对并追加本次退出等待 PID。</summary>
        private static List<string> BuildElevatedForwardArguments(string[] rawCommandLineArgs, int currentProcessId)
        {
            var result = new List<string>();
            for (int i = 1; i < rawCommandLineArgs.Length; i++)
            {
                if (string.Equals(rawCommandLineArgs[i], "--wait-pid", StringComparison.OrdinalIgnoreCase))
                {
                    i++;
                    continue;
                }

                result.Add(rawCommandLineArgs[i]);
            }

            if (currentProcessId > 0)
            {
                result.Add("--wait-pid");
                result.Add(currentProcessId.ToString());
            }

            return result;
        }

        /// <summary>按 Windows ShellExecute 规则对包含空白或引号的命令行参数加引号转义。</summary>
        private static string QuoteCommandLineArgument(string argument)
        {
            if (string.IsNullOrEmpty(argument))
            {
                return "\"\"";
            }

            bool needsQuotes = argument.Any(static ch => char.IsWhiteSpace(ch) || ch == '"');
            return needsQuotes ? $"\"{EscapeArgument(argument)}\"" : argument;
        }

        /// <summary>查询无线网卡全部 PHY 的软/硬件射频开关状态，并结合 WinRT Radio 状态判定是否已手动关闭 Wi-Fi。</summary>
        private static RadioSwitchStatus QueryRadioSwitchStatus(IntPtr clientHandle, Guid interfaceGuid)
        {
            Guid guid = interfaceGuid;
            uint queryResult = WlanQueryInterface(
                clientHandle,
                ref guid,
                WlanIntfOpcodeRadioState,
                IntPtr.Zero,
                out _,
                out IntPtr dataPtr,
                IntPtr.Zero);

            if (queryResult == ErrorSuccess && dataPtr != IntPtr.Zero)
            {
                try
                {
                    uint phyCount = Math.Min((uint)Marshal.ReadInt32(dataPtr, 0), 64u);
                    bool anySoftwareOff = false;
                    for (int i = 0; i < phyCount; i++)
                    {
                        WLAN_PHY_RADIO_STATE phy = Marshal.PtrToStructure<WLAN_PHY_RADIO_STATE>(IntPtr.Add(dataPtr, 4 + i * 12));
                        if (phy.dot11HardwareRadioState == Dot11RadioStateOff)
                        {
                            return RadioSwitchStatus.HardwareOff;
                        }

                        if (phy.dot11SoftwareRadioState == Dot11RadioStateOff)
                        {
                            anySoftwareOff = true;
                        }
                    }

                    if (anySoftwareOff)
                    {
                        return RadioSwitchStatus.SoftwareOff;
                    }
                }
                finally
                {
                    WlanFreeMemory(dataPtr);
                }
            }

            return RadioSwitchStatus.On;
        }

        /// <summary>调用 Native Wifi API WlanSetInterface 为全部 PHY 开启软件射频开关。</summary>
        private static (bool Succeeded, bool HardwareOff, string Note) TrySetNativeSoftwareRadioOn(Guid interfaceGuid)
        {
            IntPtr clientHandle = IntPtr.Zero;
            uint openResult = WlanOpenHandle(2, IntPtr.Zero, out _, out clientHandle);
            if (openResult != ErrorSuccess)
            {
                return (false, false, $"WlanOpenHandle 失败({openResult})");
            }

            try
            {
                Guid guid = interfaceGuid;
                uint phyCount = 1;
                uint queryResult = WlanQueryInterface(
                    clientHandle,
                    ref guid,
                    WlanIntfOpcodeRadioState,
                    IntPtr.Zero,
                    out _,
                    out IntPtr dataPtr,
                    IntPtr.Zero);

                if (queryResult == ErrorSuccess && dataPtr != IntPtr.Zero)
                {
                    try
                    {
                        uint reportedCount = Math.Min((uint)Marshal.ReadInt32(dataPtr, 0), 64u);
                        if (reportedCount > 0)
                        {
                            phyCount = reportedCount;
                        }

                        for (int i = 0; i < reportedCount; i++)
                        {
                            WLAN_PHY_RADIO_STATE phy = Marshal.PtrToStructure<WLAN_PHY_RADIO_STATE>(IntPtr.Add(dataPtr, 4 + i * 12));
                            if (phy.dot11HardwareRadioState == Dot11RadioStateOff)
                            {
                                return (false, true, "硬件射频开关已关闭");
                            }
                        }
                    }
                    finally
                    {
                        WlanFreeMemory(dataPtr);
                    }
                }

                bool anySuccess = false;
                uint lastError = ErrorSuccess;
                uint structSize = (uint)Marshal.SizeOf<WLAN_PHY_RADIO_STATE>();
                for (uint phyIndex = 0; phyIndex < phyCount; phyIndex++)
                {
                    var desired = new WLAN_PHY_RADIO_STATE
                    {
                        dwPhyIndex = phyIndex,
                        dot11SoftwareRadioState = Dot11RadioStateOn,
                        dot11HardwareRadioState = 0,
                    };

                    uint setResult = WlanSetInterface(
                        clientHandle,
                        ref guid,
                        WlanIntfOpcodeRadioState,
                        structSize,
                        ref desired,
                        IntPtr.Zero);

                    if (setResult == ErrorSuccess)
                    {
                        anySuccess = true;
                    }
                    else
                    {
                        lastError = setResult;
                    }
                }

                return anySuccess
                    ? (true, false, "WlanSetInterface 已开启射频")
                    : (false, false, $"WlanSetInterface 返回错误码 {lastError}");
            }
            finally
            {
                if (clientHandle != IntPtr.Zero)
                {
                    _ = WlanCloseHandle(clientHandle, IntPtr.Zero);
                }
            }
        }

        /// <summary>在开启 Wi-Fi 软件开关后按单调时钟等待无线射频进入开启态。</summary>
        private static async Task WaitForRadioOnAsync(Guid interfaceGuid, TimeSpan timeout, CancellationToken cancellationToken)
        {
            if (interfaceGuid == Guid.Empty)
            {
                await Task.Delay(800, cancellationToken).ConfigureAwait(false);
                return;
            }

            long startedAt = Stopwatch.GetTimestamp();
            while (Stopwatch.GetElapsedTime(startedAt) < timeout)
            {
                IntPtr clientHandle = IntPtr.Zero;
                if (WlanOpenHandle(2, IntPtr.Zero, out _, out clientHandle) == ErrorSuccess)
                {
                    try
                    {
                        if (QueryRadioSwitchStatus(clientHandle, interfaceGuid) == RadioSwitchStatus.On)
                        {
                            return;
                        }
                    }
                    finally
                    {
                        _ = WlanCloseHandle(clientHandle, IntPtr.Zero);
                    }
                }

                await Task.Delay(400, cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>扫描注册表中 *IfType=71（IEEE 802.11）且当前硬件在位的无线网卡，覆盖启动前已禁用网卡的场景。</summary>
        private static List<CachedWirelessAdapter> DiscoverPresentRegistryWirelessAdapters()
        {
            var found = new List<CachedWirelessAdapter>();
            try
            {
                using RegistryKey? classKey = Registry.LocalMachine.OpenSubKey(NetworkAdapterClassKey);
                if (classKey is null)
                {
                    return found;
                }

                foreach (string subKeyName in classKey.GetSubKeyNames())
                {
                    if (subKeyName.Length != 4 || !subKeyName.All(char.IsDigit))
                    {
                        continue;
                    }

                    using RegistryKey? adapterKey = classKey.OpenSubKey(subKeyName);
                    if (adapterKey is null)
                    {
                        continue;
                    }

                    object? rawIfType = adapterKey.GetValue("*IfType");
                    if (rawIfType is null || Convert.ToInt32(rawIfType) != IfTypeIeee80211)
                    {
                        continue;
                    }

                    string? instanceIdText = adapterKey.GetValue("NetCfgInstanceId") as string;
                    if (string.IsNullOrWhiteSpace(instanceIdText) || !Guid.TryParse(instanceIdText, out Guid guid))
                    {
                        continue;
                    }

                    string description = adapterKey.GetValue("DriverDesc") as string ?? string.Empty;
                    using RegistryKey? connKey = Registry.LocalMachine.OpenSubKey($@"{NetworkConnectionKey}\{guid:B}\Connection");
                    if (connKey is null)
                    {
                        continue;
                    }

                    string? friendlyName = connKey.GetValue("Name") as string;
                    string? pnpId = connKey.GetValue("PnpInstanceID") as string;
                    if (string.IsNullOrWhiteSpace(friendlyName) || string.IsNullOrWhiteSpace(pnpId))
                    {
                        continue;
                    }

                    // 仅纳入当前在位设备（包含已禁用的真实无线网卡，排除已拔出的历史幽灵 USB 网卡）。
                    if (CM_Locate_DevNodeW(out _, pnpId, CmLocateDevNodeNormal) == ErrorSuccess)
                    {
                        found.Add(new CachedWirelessAdapter(guid, friendlyName.Trim(), description.Trim()));
                    }
                }
            }
            catch
            {
                // 注册表读取受限时静默忽略，继续依赖 WlanEnumInterfaces 与 NetworkInterface。
            }

            return found;
        }

        /// <summary>确保待操作接口明确属于无线网卡，且绝不与任何有线以太网口冲突。</summary>
        private string ResolveVerifiedWirelessAdapterName(Guid interfaceGuid, string interfaceName)
        {
            Dictionary<Guid, NetworkInterface> allNics = ReadNetworkInterfacesByGuid();

            if (interfaceGuid != Guid.Empty && allNics.TryGetValue(interfaceGuid, out NetworkInterface? liveNic))
            {
                return liveNic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211
                    ? liveNic.Name
                    : string.Empty;
            }

            if (interfaceGuid != Guid.Empty && _knownWirelessAdapters.TryGetValue(interfaceGuid, out CachedWirelessAdapter? cached))
            {
                bool collidesWithWired = allNics.Values.Any(nic =>
                    nic.NetworkInterfaceType != NetworkInterfaceType.Wireless80211
                    && string.Equals(nic.Name, cached.Name, StringComparison.OrdinalIgnoreCase));
                return collidesWithWired ? string.Empty : cached.Name;
            }

            if (!string.IsNullOrWhiteSpace(interfaceName))
            {
                string trimmed = interfaceName.Trim();
                bool isNonWireless = allNics.Values.Any(nic =>
                    nic.NetworkInterfaceType != NetworkInterfaceType.Wireless80211
                    && string.Equals(nic.Name, trimmed, StringComparison.OrdinalIgnoreCase));
                if (isNonWireless)
                {
                    return string.Empty;
                }

                if (_knownWirelessAdapters.Values.Any(item => string.Equals(item.Name, trimmed, StringComparison.OrdinalIgnoreCase))
                    || allNics.Values.Any(nic =>
                        nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211
                        && string.Equals(nic.Name, trimmed, StringComparison.OrdinalIgnoreCase)))
                {
                    return trimmed;
                }
            }

            return string.Empty;
        }

        /// <summary>判断目标无线网卡是否开启 DHCP；静态 IP 场景跳过 ipconfig 续租以避免无效耗时。</summary>
        private static bool IsWirelessAdapterDhcpEnabled(Guid interfaceGuid, string interfaceName)
        {
            try
            {
                foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.NetworkInterfaceType != NetworkInterfaceType.Wireless80211)
                    {
                        continue;
                    }

                    bool matchByGuid = interfaceGuid != Guid.Empty
                        && Guid.TryParse(nic.Id, out Guid nicGuid)
                        && nicGuid == interfaceGuid;
                    bool matchByName = string.Equals(nic.Name, interfaceName, StringComparison.OrdinalIgnoreCase);
                    if (!matchByGuid && !matchByName)
                    {
                        continue;
                    }

                    IPv4InterfaceProperties? ipv4Props = nic.GetIPProperties().GetIPv4Properties();
                    return ipv4Props?.IsDhcpEnabled ?? false;
                }
            }
            catch
            {
                // 网卡刚恢复时尚未拿到 IPv4 属性时返回 false，后续由 WlanConnect 自动触发地址获取。
            }

            return false;
        }

        /// <summary>在 WlanOpenHandle 不可用或无活动无线接口时，结合系统网卡枚举与历史缓存构造降级快照。</summary>
        private WifiAdapterSnapshot BuildFallbackSnapshotWhenWlanUnavailable(
            string? preferredAdapterName,
            List<NetworkInterface> wirelessNics,
            bool serviceStopped)
        {
            List<CachedWirelessAdapter> candidates = [];
            foreach (NetworkInterface nic in wirelessNics)
            {
                if (Guid.TryParse(nic.Id, out Guid guid))
                {
                    candidates.Add(new CachedWirelessAdapter(guid, nic.Name, nic.Description));
                }
            }

            foreach (CachedWirelessAdapter cached in _knownWirelessAdapters.Values)
            {
                if (candidates.All(item => item.Guid != cached.Guid))
                {
                    candidates.Add(cached);
                }
            }

            if (candidates.Count == 0)
            {
                return WifiAdapterSnapshot.Empty;
            }

            CachedWirelessAdapter selected = candidates.FirstOrDefault(item =>
                !string.IsNullOrWhiteSpace(preferredAdapterName)
                && string.Equals(item.Name, preferredAdapterName.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? candidates[0];

            IReadOnlyList<string> names = candidates
                .Select(static c => c.Name)
                .Where(static n => !string.IsNullOrWhiteSpace(n))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            return new WifiAdapterSnapshot(
                selected.Guid,
                selected.Name,
                selected.Description,
                serviceStopped ? WifiAdapterConnectionState.ServiceStopped : WifiAdapterConnectionState.Disabled,
                string.Empty,
                -1,
                null,
                false,
                [],
                names);
        }

        /// <summary>读取本机全部网络接口并按接口 GUID 建立索引。</summary>
        private static Dictionary<Guid, NetworkInterface> ReadNetworkInterfacesByGuid()
        {
            var result = new Dictionary<Guid, NetworkInterface>();
            try
            {
                foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (Guid.TryParse(nic.Id, out Guid guid))
                    {
                        result[guid] = nic;
                    }
                }
            }
            catch
            {
                // 网卡列表查询偶发异常时回退为空字典，继续依赖 WLAN API 数据。
            }

            return result;
        }

        /// <summary>通过 WlanEnumInterfaces 枚举本机活动无线接口并关联 Windows 友好网卡名。</summary>
        private static List<WlanInterfaceEntry> EnumerateWlanInterfaces(
            IntPtr clientHandle,
            Dictionary<Guid, NetworkInterface> allNicsByGuid)
        {
            var entries = new List<WlanInterfaceEntry>();
            uint enumResult = WlanEnumInterfaces(clientHandle, IntPtr.Zero, out IntPtr listPtr);
            if (enumResult != ErrorSuccess || listPtr == IntPtr.Zero)
            {
                return entries;
            }

            try
            {
                int count = Marshal.ReadInt32(listPtr, 0);
                int itemSize = Marshal.SizeOf<WLAN_INTERFACE_INFO>();
                IntPtr current = IntPtr.Add(listPtr, 8);
                for (int i = 0; i < count; i++)
                {
                    WLAN_INTERFACE_INFO info = Marshal.PtrToStructure<WLAN_INTERFACE_INFO>(IntPtr.Add(current, i * itemSize));
                    string nicName = allNicsByGuid.TryGetValue(info.InterfaceGuid, out NetworkInterface? nic)
                        ? nic.Name
                        : info.strInterfaceDescription;
                    entries.Add(new WlanInterfaceEntry(
                        info.InterfaceGuid,
                        nicName,
                        info.strInterfaceDescription ?? string.Empty,
                        info.isState));
                }
            }
            finally
            {
                WlanFreeMemory(listPtr);
            }

            return entries;
        }

        /// <summary>根据配置优先选择指定无线网卡；未指定时优先已连接接口，其次返回首个无线接口。</summary>
        private static WlanInterfaceEntry SelectPreferredInterface(
            List<WlanInterfaceEntry> entries,
            string? preferredAdapterName)
        {
            if (!string.IsNullOrWhiteSpace(preferredAdapterName))
            {
                string trimmed = preferredAdapterName.Trim();
                WlanInterfaceEntry? matched = entries.FirstOrDefault(e =>
                    string.Equals(e.InterfaceName, trimmed, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(e.InterfaceDescription, trimmed, StringComparison.OrdinalIgnoreCase));
                if (matched is not null)
                {
                    return matched;
                }
            }

            return entries.FirstOrDefault(static e => e.State == WLAN_INTERFACE_STATE.Connected) ?? entries[0];
        }

        /// <summary>读取指定无线接口在系统中已保存的全部 Wi-Fi 配置名称与对应 SSID。</summary>
        private static IReadOnlyList<WifiSavedProfile> ReadSavedProfiles(IntPtr clientHandle, Guid interfaceGuid)
        {
            var profiles = new List<WifiSavedProfile>();
            Guid guid = interfaceGuid;
            uint listResult = WlanGetProfileList(clientHandle, ref guid, IntPtr.Zero, out IntPtr listPtr);
            if (listResult != ErrorSuccess || listPtr == IntPtr.Zero)
            {
                return profiles;
            }

            try
            {
                int count = Marshal.ReadInt32(listPtr, 0);
                int itemSize = Marshal.SizeOf<WLAN_PROFILE_INFO>();
                IntPtr current = IntPtr.Add(listPtr, 8);
                for (int i = 0; i < count; i++)
                {
                    WLAN_PROFILE_INFO info = Marshal.PtrToStructure<WLAN_PROFILE_INFO>(IntPtr.Add(current, i * itemSize));
                    string profileName = info.strProfileName?.Trim() ?? string.Empty;
                    if (string.IsNullOrEmpty(profileName))
                    {
                        continue;
                    }

                    string ssid = TryReadProfileSsid(clientHandle, interfaceGuid, profileName) ?? profileName;
                    profiles.Add(new WifiSavedProfile(profileName, ssid));
                }
            }
            finally
            {
                WlanFreeMemory(listPtr);
            }

            return profiles;
        }

        /// <summary>从已保存 Wi-Fi Profile 的公开 XML（不请求明文密码）中提取真实 SSID 名称。</summary>
        private static string? TryReadProfileSsid(IntPtr clientHandle, Guid interfaceGuid, string profileName)
        {
            Guid guid = interfaceGuid;
            uint flags = 0;
            uint result = WlanGetProfile(clientHandle, ref guid, profileName, IntPtr.Zero, out IntPtr xmlPtr, ref flags, out _);
            if (result != ErrorSuccess || xmlPtr == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                string? xml = Marshal.PtrToStringUni(xmlPtr);
                if (string.IsNullOrWhiteSpace(xml))
                {
                    return null;
                }

                XDocument doc = XDocument.Parse(xml);
                XElement? ssidName = doc.Descendants().FirstOrDefault(static e =>
                    e.Name.LocalName == "name" && e.Parent?.Name.LocalName == "SSID");
                string? value = ssidName?.Value.Trim();
                return string.IsNullOrEmpty(value) ? null : value;
            }
            catch
            {
                return null;
            }
            finally
            {
                WlanFreeMemory(xmlPtr);
            }
        }

        /// <summary>查询当前无线接口的关联状态、已连 SSID 与信号质量百分比。</summary>
        private static (WifiAdapterConnectionState State, string ConnectedSsid, int SignalQuality) QueryConnectionDetails(
            IntPtr clientHandle,
            WlanInterfaceEntry entry)
        {
            WifiAdapterConnectionState mappedState = entry.State switch
            {
                WLAN_INTERFACE_STATE.Connected => WifiAdapterConnectionState.Connected,
                WLAN_INTERFACE_STATE.Associating
                or WLAN_INTERFACE_STATE.Discovering
                or WLAN_INTERFACE_STATE.Authenticating => WifiAdapterConnectionState.Associating,
                WLAN_INTERFACE_STATE.NotReady => WifiAdapterConnectionState.RadioOff,
                _ => WifiAdapterConnectionState.Disconnected,
            };

            if (mappedState != WifiAdapterConnectionState.Connected)
            {
                return (mappedState, string.Empty, -1);
            }

            Guid guid = entry.InterfaceGuid;
            uint queryResult = WlanQueryInterface(
                clientHandle,
                ref guid,
                WlanIntfOpcodeCurrentConnection,
                IntPtr.Zero,
                out _,
                out IntPtr dataPtr,
                IntPtr.Zero);

            if (queryResult != ErrorSuccess || dataPtr == IntPtr.Zero)
            {
                return (mappedState, string.Empty, -1);
            }

            try
            {
                WLAN_CONNECTION_ATTRIBUTES attrs = Marshal.PtrToStructure<WLAN_CONNECTION_ATTRIBUTES>(dataPtr);
                int ssidLen = (int)Math.Min(attrs.wlanAssociationAttributes.dot11Ssid.uSSIDLength, 32u);
                string ssid = ssidLen > 0
                    ? Encoding.UTF8.GetString(attrs.wlanAssociationAttributes.dot11Ssid.ucSSID, 0, ssidLen).TrimEnd('\0')
                    : (attrs.strProfileName?.Trim() ?? string.Empty);
                int signal = (int)Math.Clamp(attrs.wlanAssociationAttributes.wlanSignalQuality, 0u, 100u);
                return (WifiAdapterConnectionState.Connected, ssid, signal);
            }
            finally
            {
                WlanFreeMemory(dataPtr);
            }
        }

        /// <summary>读取无线网卡当前的 IPv4 地址，并识别是否为 169.254.x.x 自动私有无效地址。</summary>
        private static (string? IPv4Address, bool IsApipa) ReadIPv4Info(NetworkInterface? nic)
        {
            if (nic is null)
            {
                return (null, false);
            }

            try
            {
                foreach (UnicastIPAddressInformation unicast in nic.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork)
                    {
                        continue;
                    }

                    byte[] bytes = unicast.Address.GetAddressBytes();
                    bool isApipa = bytes.Length == 4 && bytes[0] == 169 && bytes[1] == 254;
                    return (unicast.Address.ToString(), isApipa);
                }
            }
            catch
            {
                // 网卡刚切换状态时读取 IP 属性可能抛异常，按暂无有效 IP 处理。
            }

            return (null, false);
        }

        /// <summary>轮询 WlanSvc 服务状态直至进入目标运行/停止态或达到单调超时上限。</summary>
        private static async Task<bool> WaitForWlanServiceStateAsync(
            bool wantRunning,
            TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            long startedAt = Stopwatch.GetTimestamp();
            string expectedToken = wantRunning ? "RUNNING" : "STOPPED";
            while (Stopwatch.GetElapsedTime(startedAt) < timeout)
            {
                ProcessExecutionResult query = await RunProcessAsync("sc.exe", "query WlanSvc", cancellationToken).ConfigureAwait(false);
                if (query.Output.Contains(expectedToken, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                await Task.Delay(500, cancellationToken).ConfigureAwait(false);
            }

            return false;
        }

        /// <summary>以无窗口隐藏方式执行定向系统命令并捕获输出与退出码，超时自动终止子进程。</summary>
        private static async Task<ProcessExecutionResult> RunProcessAsync(
            string fileName,
            string arguments,
            CancellationToken cancellationToken)
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            try
            {
                using var process = new Process { StartInfo = startInfo };
                if (!process.Start())
                {
                    return new ProcessExecutionResult(-1, string.Empty, "无法启动系统进程");
                }

                Task<string> stdOutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
                Task<string> stdErrTask = process.StandardError.ReadToEndAsync(cancellationToken);

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(ProcessTimeoutMilliseconds);

                try
                {
                    await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    TryKillProcess(process);
                    return new ProcessExecutionResult(-1, string.Empty, $"命令执行超时（{ProcessTimeoutMilliseconds / 1000}s）");
                }

                string stdout = await stdOutTask.ConfigureAwait(false);
                string stderr = await stdErrTask.ConfigureAwait(false);
                return new ProcessExecutionResult(process.ExitCode, stdout, stderr);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new ProcessExecutionResult(-1, string.Empty, ex.Message);
            }
        }

        /// <summary>尝试安全结束超时未退出的子进程树，忽略进程已退出的竞态异常。</summary>
        private static void TryKillProcess(Process process)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // 进程可能刚好退出，忽略清理异常。
            }
        }

        /// <summary>转义命令行参数中的双引号，防止含特殊字符的网卡名或 SSID 破坏命令语法。</summary>
        private static string EscapeArgument(string value) => value.Replace("\"", "\\\"", StringComparison.Ordinal);

        private enum RadioSwitchStatus
        {
            On,
            SoftwareOff,
            HardwareOff,
        }

        private sealed record CachedWirelessAdapter(Guid Guid, string Name, string Description);

        private sealed record WlanInterfaceEntry(
            Guid InterfaceGuid,
            string InterfaceName,
            string InterfaceDescription,
            WLAN_INTERFACE_STATE State);

        private readonly record struct ProcessExecutionResult(int ExitCode, string Output, string Error)
        {
            public string Summary
            {
                get
                {
                    string raw = string.IsNullOrWhiteSpace(Error) ? Output : Error;
                    string compact = raw.Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal).Trim();
                    return string.IsNullOrEmpty(compact) ? $"退出码 {ExitCode}" : compact;
                }
            }
        }

        #region Native Wifi API (wlanapi.dll & cfgmgr32.dll)

        private enum WLAN_INTERFACE_STATE : uint
        {
            NotReady = 0,
            Connected = 1,
            AdHocNetworkFormed = 2,
            Disconnecting = 3,
            Disconnected = 4,
            Associating = 5,
            Discovering = 6,
            Authenticating = 7,
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WLAN_INTERFACE_INFO
        {
            public Guid InterfaceGuid;

            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
            public string strInterfaceDescription;

            public WLAN_INTERFACE_STATE isState;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WLAN_PROFILE_INFO
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
            public string strProfileName;

            public uint dwFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WLAN_PHY_RADIO_STATE
        {
            public uint dwPhyIndex;
            public uint dot11SoftwareRadioState;
            public uint dot11HardwareRadioState;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DOT11_SSID
        {
            public uint uSSIDLength;

            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
            public byte[] ucSSID;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WLAN_ASSOCIATION_ATTRIBUTES
        {
            public DOT11_SSID dot11Ssid;
            public uint dot11BssType;

            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 6)]
            public byte[] dot11Bssid;

            public uint dot11PhyType;
            public uint uDot11PhyIndex;
            public uint wlanSignalQuality;
            public uint ulRxRate;
            public uint ulTxRate;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WLAN_SECURITY_ATTRIBUTES
        {
            [MarshalAs(UnmanagedType.Bool)]
            public bool bSecurityEnabled;

            [MarshalAs(UnmanagedType.Bool)]
            public bool bOneXEnabled;

            public uint dot11AuthAlgorithm;
            public uint dot11CipherAlgorithm;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WLAN_CONNECTION_ATTRIBUTES
        {
            public WLAN_INTERFACE_STATE isState;
            public uint wlanConnectionMode;

            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
            public string strProfileName;

            public WLAN_ASSOCIATION_ATTRIBUTES wlanAssociationAttributes;
            public WLAN_SECURITY_ATTRIBUTES wlanSecurityAttributes;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WLAN_CONNECTION_PARAMETERS
        {
            public uint wlanConnectionMode;

            [MarshalAs(UnmanagedType.LPWStr)]
            public string? strProfile;

            public IntPtr pDot11Ssid;
            public IntPtr pDesiredBssidList;
            public uint dot11BssType;
            public uint dwFlags;
        }

        [DllImport("wlanapi.dll", SetLastError = true)]
        private static extern uint WlanOpenHandle(
            uint dwClientVersion,
            IntPtr pReserved,
            out uint pdwNegotiatedVersion,
            out IntPtr phClientHandle);

        [DllImport("wlanapi.dll", SetLastError = true)]
        private static extern uint WlanCloseHandle(IntPtr hClientHandle, IntPtr pReserved);

        [DllImport("wlanapi.dll")]
        private static extern void WlanFreeMemory(IntPtr pMemory);

        [DllImport("wlanapi.dll", SetLastError = true)]
        private static extern uint WlanEnumInterfaces(
            IntPtr hClientHandle,
            IntPtr pReserved,
            out IntPtr ppInterfaceList);

        [DllImport("wlanapi.dll", SetLastError = true)]
        private static extern uint WlanGetProfileList(
            IntPtr hClientHandle,
            ref Guid pInterfaceGuid,
            IntPtr pReserved,
            out IntPtr ppProfileList);

        [DllImport("wlanapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern uint WlanGetProfile(
            IntPtr hClientHandle,
            ref Guid pInterfaceGuid,
            [MarshalAs(UnmanagedType.LPWStr)] string strProfileName,
            IntPtr pReserved,
            out IntPtr pstrProfileXml,
            ref uint pdwFlags,
            out uint pdwGrantedAccess);

        [DllImport("wlanapi.dll", SetLastError = true)]
        private static extern uint WlanQueryInterface(
            IntPtr hClientHandle,
            ref Guid pInterfaceGuid,
            uint opCode,
            IntPtr pReserved,
            out uint pdwDataSize,
            out IntPtr ppData,
            IntPtr pWlanOpcodeValueType);

        [DllImport("wlanapi.dll", SetLastError = true)]
        private static extern uint WlanSetInterface(
            IntPtr hClientHandle,
            ref Guid pInterfaceGuid,
            uint opCode,
            uint dwDataSize,
            ref WLAN_PHY_RADIO_STATE pData,
            IntPtr pReserved);

        [DllImport("wlanapi.dll", SetLastError = true)]
        private static extern uint WlanDisconnect(
            IntPtr hClientHandle,
            ref Guid pInterfaceGuid,
            IntPtr pReserved);

        [DllImport("wlanapi.dll", SetLastError = true)]
        private static extern uint WlanConnect(
            IntPtr hClientHandle,
            ref Guid pInterfaceGuid,
            ref WLAN_CONNECTION_PARAMETERS pConnectionParameters,
            IntPtr pReserved);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        private static extern uint CM_Locate_DevNodeW(
            out uint pdnDevInst,
            string pDeviceID,
            uint ulFlags);

        #endregion
    }
}
