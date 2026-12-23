using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.ServiceProcess;
using ManagedNativeWifi;
using Microsoft.Win32;
using Windows.Devices.Radios;

namespace Robot_Info_Mes.Services.WifiControl;

/// <summary>基于 ManagedNativeWifi、WinRT Radio、ServiceController 与网络命令的 Windows 无线控制实现。</summary>
public sealed class WindowsWifiControlService : IWifiControlService
{
    /// <summary>外部系统命令进程执行超时上限（毫秒）。</summary>
    private const int ProcessTimeoutMs = 20_000;
    /// <summary>Windows 网络适配器设备类注册表路径。</summary>
    private const string AdapterClassKey = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}";
    /// <summary>Windows 网络连接名称映射注册表路径。</summary>
    private const string NetConnKey = @"SYSTEM\CurrentControlSet\Control\Network\{4D36E972-E325-11CE-BFC1-08002BE10318}";
    private readonly ConcurrentDictionary<Guid, CachedAdapter> _knownAdapters = new();

    /// <inheritdoc />
    public bool IsProcessElevated
    {
        get
        {
            using WindowsIdentity id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    /// <inheritdoc />
    public WifiAdapterSnapshot QuerySnapshot(string? preferredAdapterName)
    {
        Dictionary<Guid, NetworkInterface> allNics = ReadNetworkInterfacesByGuid();
        foreach (NetworkInterface nic in allNics.Values.Where(static n => n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211))
            if (Guid.TryParse(nic.Id, out Guid g)) _knownAdapters[g] = new CachedAdapter(g, nic.Name, nic.Description);
        foreach (CachedAdapter present in DiscoverPresentRegistryWirelessAdapters()) _knownAdapters.TryAdd(present.Guid, present);
        if (IsWlanServiceStopped()) return BuildFallbackSnapshot(preferredAdapterName, allNics.Values, serviceStopped: true);
        try
        {
            List<InterfaceInfo> interfaces = NativeWifi.EnumerateInterfaces().ToList();
            if (interfaces.Count == 0) return BuildFallbackSnapshot(preferredAdapterName, allNics.Values, serviceStopped: IsWlanServiceStopped());
            Dictionary<Guid, string> names = [];
            foreach (InterfaceInfo iface in interfaces)
            {
                string friendly = allNics.TryGetValue(iface.Id, out NetworkInterface? live) && !string.IsNullOrWhiteSpace(live.Name) ? live.Name : iface.Description;
                _knownAdapters[iface.Id] = new CachedAdapter(iface.Id, names[iface.Id] = friendly, iface.Description);
            }
            string[] allNames = [.. names.Values.Concat(_knownAdapters.Values.Select(static c => c.Name)).Where(static n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase)];
            InterfaceInfo selected = SelectPreferredInterface(interfaces, names, preferredAdapterName);
            WifiSavedProfile[] profiles = [.. NativeWifi.EnumerateProfiles().Where(p => p.InterfaceInfo.Id == selected.Id && !string.IsNullOrWhiteSpace(p.Name))
                .Select(static p => new WifiSavedProfile(p.Name.Trim(), (p.Document?.Ssid?.ToString() ?? p.Name).Trim())).GroupBy(static p => p.ProfileName, StringComparer.OrdinalIgnoreCase).Select(static g => g.First())];
            (WifiAdapterConnectionState state, string ssid, int signal) = ReadConnectionDetails(selected);
            if (state != WifiAdapterConnectionState.Connected && NativeWifi.GetRadio(selected.Id) is { } radio)
                state = radio.RadioStates.Any(static s => !s.IsHardwareOn) ? WifiAdapterConnectionState.HardwareRadioOff : radio.RadioStates.Any(static s => !s.IsSoftwareOn) ? WifiAdapterConnectionState.RadioOff : state;
            (string? ipv4, bool isApipa) = ReadIPv4Info(allNics.GetValueOrDefault(selected.Id));
            return new WifiAdapterSnapshot(selected.Id, names[selected.Id], selected.Description, state, ssid, signal, ipv4, isApipa, profiles, allNames);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1062) { return BuildFallbackSnapshot(preferredAdapterName, allNics.Values, serviceStopped: true); }
        catch { return BuildFallbackSnapshot(preferredAdapterName, allNics.Values, serviceStopped: IsWlanServiceStopped()); }
    }

    /// <inheritdoc />
    public async Task<WifiPingResult> PingAsync(string targetHost, int timeoutMilliseconds, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(targetHost)) return new WifiPingResult(false, -1, "未配置");
        try
        {
            using Ping ping = new();
            PingReply reply = await ping.SendPingAsync(targetHost.Trim(), TimeSpan.FromMilliseconds(Math.Clamp(timeoutMilliseconds, 200, 10_000)), cancellationToken: cancellationToken).ConfigureAwait(false);
            bool ok = reply.Status == IPStatus.Success;
            return new WifiPingResult(ok, ok ? reply.RoundtripTime : -1, ok ? $"{reply.RoundtripTime} ms" : reply.Status == IPStatus.TimedOut ? "超时" : "不可达");
        }
        catch (OperationCanceledException) { throw; }
        catch { return new WifiPingResult(false, -1, "不可达"); }
    }

    /// <inheritdoc />
    public async Task<WifiOperationResult> EnsureWifiRadioOnAsync(Guid interfaceGuid, string interfaceName, CancellationToken cancellationToken)
    {
        bool anyOk = false;
        List<string> notes = [];
        try
        {
            RadioAccessStatus access = await Radio.RequestAccessAsync().AsTask(cancellationToken).ConfigureAwait(false);
            if (access == RadioAccessStatus.Allowed)
                foreach (Radio r in (await Radio.GetRadiosAsync().AsTask(cancellationToken).ConfigureAwait(false)).Where(static r => r.Kind == RadioKind.WiFi))
                {
                    if (r.State == RadioState.On) anyOk = true;
                    else if (r.State == RadioState.Off)
                    {
                        RadioAccessStatus set = await r.SetStateAsync(RadioState.On).AsTask(cancellationToken).ConfigureAwait(false);
                        if (set == RadioAccessStatus.Allowed) anyOk = true;
                        notes.Add($"WinRT Radio({r.Name})={set}");
                    }
                    else notes.Add($"WinRT Radio({r.Name})={r.State}");
                }
            else notes.Add($"WinRT Radio 权限={access}");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { notes.Add($"WinRT Radio 异常：{ex.Message}"); }
        if (interfaceGuid != Guid.Empty)
        {
            if (NativeWifi.GetRadio(interfaceGuid)?.RadioStates.Any(static s => !s.IsHardwareOn) == true) return Fail("检测到 Wi-Fi 硬件开关已关闭，请先人工打开物理无线开关。");
            try
            {
                if (NativeWifi.TurnOnRadio(interfaceGuid))
                {
                    anyOk = true;
                    notes.Add("NativeWifi 已开启软件射频");
                }
            }
            catch (UnauthorizedAccessException) { notes.Add("NativeWifi 需要管理员权限"); }
            catch (Exception ex) { notes.Add($"NativeWifi 异常：{ex.Message}"); }
        }
        if (!anyOk) return Fail($"开启 Wi-Fi 软件开关失败：{(notes.Count > 0 ? string.Join("；", notes) : "未能开启无线软件射频开关")}");
        await WaitUntilAsync(() => NativeWifi.GetRadio(interfaceGuid)?.RadioStates.All(static s => s.IsSoftwareOn) == true, TimeSpan.FromSeconds(5), 250, cancellationToken).ConfigureAwait(false);
        return Ok($"已确认 Wi-Fi 软件开关开启{(notes.Count > 0 ? $"（{string.Join("；", notes)}）" : string.Empty)}。");
    }

    /// <inheritdoc />
    public async Task<WifiOperationResult> EnableWirelessAdapterAsync(Guid interfaceGuid, string interfaceName, CancellationToken cancellationToken)
    {
        if (ResolveElevatedAdapter(interfaceGuid, interfaceName, "无法启用已禁用的无线网卡", "已中止启用操作", out string resolved) is { } guard) return guard;
        ProcessResult res = await SetAdapterAdminAsync(resolved, true, cancellationToken).ConfigureAwait(false);
        return res.ExitCode == 0 ? Ok($"已重新启用无线网卡“{resolved}”。") : Fail($"启用无线网卡“{resolved}”失败：{res.Summary}");
    }

    /// <inheritdoc />
    public async Task<WifiOperationResult> SoftReconnectAsync(Guid interfaceGuid, string interfaceName, string targetSsid, string? profileName, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(targetSsid) || interfaceGuid == Guid.Empty) return Fail(string.IsNullOrWhiteSpace(targetSsid) ? "目标 SSID 为空，无法执行软重连。" : "未找到可用无线网卡接口。");
        string profile = string.IsNullOrWhiteSpace(profileName) ? targetSsid.Trim() : profileName.Trim();
        _ = NativeWifi.DisconnectNetwork(interfaceGuid);
        await Task.Delay(1200, cancellationToken).ConfigureAwait(false);
        if (await NativeWifi.ConnectNetworkAsync(interfaceGuid, profile, BssType.Any, TimeSpan.FromSeconds(4), cancellationToken).ConfigureAwait(false)) return Ok($"已发起 1 级软重连（配置：{profile}）。");
        if (string.IsNullOrWhiteSpace(interfaceName)) return Fail("1 级软重连失败（NativeWifi 未能完成连接）。");
        ProcessResult fb = await RunProcessAsync("netsh", $"wlan connect name=\"{EscapeArg(profile)}\" ssid=\"{EscapeArg(targetSsid.Trim())}\" interface=\"{EscapeArg(interfaceName)}\"", cancellationToken).ConfigureAwait(false);
        return fb.ExitCode == 0 ? Ok($"已通过 netsh 发起 1 级软重连（配置：{profile}）。") : Fail($"1 级软重连失败（netsh={fb.Summary}）。");
    }

    /// <inheritdoc />
    public async Task<WifiOperationResult> ResetWirelessAdapterAsync(Guid interfaceGuid, string interfaceName, CancellationToken cancellationToken)
    {
        if (ResolveElevatedAdapter(interfaceGuid, interfaceName, "无法禁用/启用无线网卡", "已中止 2 级复位", out string resolved) is { } guard) return guard;
        ProcessResult dis = await SetAdapterAdminAsync(resolved, false, cancellationToken).ConfigureAwait(false);
        if (dis.ExitCode != 0) return Fail($"禁用无线网卡“{resolved}”失败：{dis.Summary}");
        bool reEnabled = false;
        string enableErr = string.Empty;
        try { await Task.Delay(2500, cancellationToken).ConfigureAwait(false); }
        finally
        {
            for (int i = 0; i < 2 && !reEnabled; i++)
            {
                if (i > 0) await Task.Delay(1500, CancellationToken.None).ConfigureAwait(false);
                ProcessResult en = await SetAdapterAdminAsync(resolved, true, CancellationToken.None).ConfigureAwait(false);
                reEnabled = en.ExitCode == 0;
                enableErr = en.Summary;
            }
        }
        return reEnabled ? Ok($"已完成无线网卡“{resolved}”禁用并重新启用。") : Fail($"重新启用无线网卡“{resolved}”失败：{enableErr}");
    }

    /// <inheritdoc />
    public async Task<WifiOperationResult> RestartWlanServiceAndRenewIpAsync(Guid interfaceGuid, string interfaceName, CancellationToken cancellationToken)
    {
        if (!IsProcessElevated) return Fail("当前非管理员权限，无法重启 WlanSvc 服务。", true);
        try
        {
            using var svc = new ServiceController("WlanSvc");
            svc.Refresh();
            if (svc.Status is not (ServiceControllerStatus.Stopped or ServiceControllerStatus.StopPending)) svc.Stop();
            await WaitUntilAsync(() => IsServiceInState(svc, ServiceControllerStatus.Stopped), TimeSpan.FromSeconds(10), 250, cancellationToken).ConfigureAwait(false);
            if (IsServiceInState(svc, ServiceControllerStatus.Stopped)) svc.Start();
            if (!await WaitUntilAsync(() => IsServiceInState(svc, ServiceControllerStatus.Running), TimeSpan.FromSeconds(12), 250, cancellationToken).ConfigureAwait(false)) return Fail("重启 WlanSvc 服务超时未进入运行状态。");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return Fail($"重启 WlanSvc 服务失败：{ex.Message}"); }
        await Task.Delay(2000, cancellationToken).ConfigureAwait(false);
        string resolved = ResolveVerifiedWirelessAdapterName(interfaceGuid, interfaceName);
        if (!string.IsNullOrEmpty(resolved) && IsWirelessAdapterDhcpEnabled(interfaceGuid, resolved))
        {
            _ = await RunProcessAsync("ipconfig", $"/release \"{EscapeArg(resolved)}\"", cancellationToken).ConfigureAwait(false);
            _ = await RunProcessAsync("ipconfig", $"/renew \"{EscapeArg(resolved)}\"", cancellationToken).ConfigureAwait(false);
        }
        return Ok("已重启 WlanSvc 服务并完成无线网络初始化。");
    }

    /// <inheritdoc />
    public WifiOperationResult TryLaunchElevatedProcess(int currentProcessId)
    {
        string? exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe)) return Fail("无法定位当前程序可执行文件路径，无法发起管理员重启。");
        List<string> args = [];
        string[] raw = Environment.GetCommandLineArgs();
        for (int i = 1; i < raw.Length; i++)
            if (string.Equals(raw[i], "--wait-pid", StringComparison.OrdinalIgnoreCase)) i++;
            else args.Add(raw[i]);
        if (currentProcessId > 0)
        {
            args.Add("--wait-pid");
            args.Add(currentProcessId.ToString());
        }
        var si = new ProcessStartInfo { FileName = exe, Arguments = string.Join(" ", args.Select(a => string.IsNullOrEmpty(a) ? "\"\"" : a.Any(c => char.IsWhiteSpace(c) || c == '"') ? $"\"{EscapeArg(a)}\"" : a)), WorkingDirectory = Path.GetDirectoryName(exe) ?? Environment.CurrentDirectory, UseShellExecute = true, Verb = "runas" };
        try
        {
            using Process? proc = Process.Start(si);
            return proc is not null ? Ok("已发起管理员权限实例启动。") : Fail("未能启动管理员权限实例。");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { return Fail("已取消管理员提权重启。"); }
        catch (Exception ex) { return Fail($"以管理员身份启动失败：{ex.Message}"); }
    }

    /// <summary>构造成功的无线操作结果。</summary>
    private static WifiOperationResult Ok(string message) => new(true, message);

    /// <summary>构造失败的无线操作结果。</summary>
    private static WifiOperationResult Fail(string message, bool requiresElevation = false) => new(false, message, requiresElevation);

    /// <summary>通过 netsh 启用或禁用指定物理接口。</summary>
    private static Task<ProcessResult> SetAdapterAdminAsync(string adapterName, bool enabled, CancellationToken cancellationToken)
        => RunProcessAsync("netsh", $"interface set interface name=\"{EscapeArg(adapterName)}\" admin={(enabled ? "enabled" : "disabled")}", cancellationToken);

    /// <summary>校验管理员权限并确认目标确实为非有线无线网卡。</summary>
    private WifiOperationResult? ResolveElevatedAdapter(Guid guid, string name, string elevVerb, string abortAction, out string resolved)
    {
        resolved = string.Empty;
        if (!IsProcessElevated) return Fail($"当前非管理员权限，{elevVerb}。", true);
        resolved = ResolveVerifiedWirelessAdapterName(guid, name);
        return string.IsNullOrEmpty(resolved) ? Fail($"未能确认目标无线网卡身份，{abortAction}以保护有线网口。") : null;
    }

    /// <summary>刷新并判断 Windows 系统服务是否达到指定状态。</summary>
    private static bool IsServiceInState(ServiceController svc, ServiceControllerStatus expected)
    {
        svc.Refresh();
        return svc.Status == expected;
    }

    /// <summary>检测 WlanSvc 系统服务是否处于停止或暂停态。</summary>
    private static bool IsWlanServiceStopped()
    {
        try
        {
            using var svc = new ServiceController("WlanSvc");
            return svc.Status is ServiceControllerStatus.Stopped or ServiceControllerStatus.Paused;
        }
        catch { return false; }
    }

    /// <summary>从注册表发现当前硬件在位但可能已禁用的 802.11 无线网卡。</summary>
    private static List<CachedAdapter> DiscoverPresentRegistryWirelessAdapters()
    {
        List<CachedAdapter> found = [];
        try
        {
            using RegistryKey? classKey = Registry.LocalMachine.OpenSubKey(AdapterClassKey);
            if (classKey is null) return found;
            foreach (string sub in classKey.GetSubKeyNames().Where(static s => s.Length == 4 && s.All(char.IsDigit)))
            {
                using RegistryKey? key = classKey.OpenSubKey(sub);
                if (key?.GetValue("*IfType") is not object ifType || Convert.ToInt32(ifType) != 71) continue;
                if (key.GetValue("NetCfgInstanceId") is not string idStr || !Guid.TryParse(idStr, out Guid guid)) continue;
                using RegistryKey? connKey = Registry.LocalMachine.OpenSubKey($@"{NetConnKey}\{guid:B}\Connection");
                if (connKey?.GetValue("Name") is string name && !string.IsNullOrWhiteSpace(name) && connKey.GetValue("PnpInstanceID") is string pnpId && !string.IsNullOrWhiteSpace(pnpId) && CM_Locate_DevNodeW(out _, pnpId, 0) == 0)
                    found.Add(new CachedAdapter(guid, name.Trim(), (key.GetValue("DriverDesc") as string ?? string.Empty).Trim()));
            }
        }
        catch { }
        return found;
    }

    /// <summary>校验目标接口确实为无线网卡且绝不与有线网卡重名。</summary>
    private string ResolveVerifiedWirelessAdapterName(Guid interfaceGuid, string interfaceName)
    {
        Dictionary<Guid, NetworkInterface> all = ReadNetworkInterfacesByGuid();
        if (interfaceGuid != Guid.Empty && all.TryGetValue(interfaceGuid, out NetworkInterface? live)) return live.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ? live.Name : string.Empty;
        if (interfaceGuid != Guid.Empty && _knownAdapters.TryGetValue(interfaceGuid, out CachedAdapter? cached))
            return all.Values.Any(n => n.NetworkInterfaceType != NetworkInterfaceType.Wireless80211 && string.Equals(n.Name, cached.Name, StringComparison.OrdinalIgnoreCase)) ? string.Empty : cached.Name;
        string t = interfaceName?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(t) || all.Values.Any(n => n.NetworkInterfaceType != NetworkInterfaceType.Wireless80211 && string.Equals(n.Name, t, StringComparison.OrdinalIgnoreCase))) return string.Empty;
        return _knownAdapters.Values.Any(c => string.Equals(c.Name, t, StringComparison.OrdinalIgnoreCase)) || all.Values.Any(n => n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 && string.Equals(n.Name, t, StringComparison.OrdinalIgnoreCase)) ? t : string.Empty;
    }

    /// <summary>判断无线网卡是否开启 DHCP。</summary>
    private static bool IsWirelessAdapterDhcpEnabled(Guid interfaceGuid, string interfaceName)
    {
        try
        {
            NetworkInterface? target = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n => n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211
                && ((interfaceGuid != Guid.Empty && Guid.TryParse(n.Id, out Guid g) && g == interfaceGuid) || string.Equals(n.Name, interfaceName, StringComparison.OrdinalIgnoreCase)));
            return target?.GetIPProperties().GetIPv4Properties()?.IsDhcpEnabled ?? false;
        }
        catch { return false; }
    }

    /// <summary>构造 WLAN 接口不可用或服务停止时的降级快照。</summary>
    private WifiAdapterSnapshot BuildFallbackSnapshot(string? preferredAdapterName, IEnumerable<NetworkInterface> allNics, bool serviceStopped)
    {
        List<CachedAdapter> list = [.. allNics.Where(static n => n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211).Select(static n => Guid.TryParse(n.Id, out Guid g) ? new CachedAdapter(g, n.Name, n.Description) : null).Where(static c => c is not null).Cast<CachedAdapter>()];
        foreach (CachedAdapter c in _knownAdapters.Values.Where(c => list.All(x => x.Guid != c.Guid))) list.Add(c);
        if (list.Count == 0) return WifiAdapterSnapshot.Empty;
        CachedAdapter sel = list.FirstOrDefault(i => !string.IsNullOrWhiteSpace(preferredAdapterName) && string.Equals(i.Name, preferredAdapterName.Trim(), StringComparison.OrdinalIgnoreCase)) ?? list[0];
        return new WifiAdapterSnapshot(sel.Guid, sel.Name, sel.Description, serviceStopped ? WifiAdapterConnectionState.ServiceStopped : WifiAdapterConnectionState.Disabled, string.Empty, -1, null, false, [], [.. list.Select(static c => c.Name).Where(static n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase)]);
    }

    /// <summary>读取当前活跃无线接口的连接状态、SSID 与信号强度。</summary>
    private static (WifiAdapterConnectionState State, string Ssid, int Signal) ReadConnectionDetails(InterfaceInfo iface)
    {
        WifiAdapterConnectionState state = iface.State switch
        {
            InterfaceState.Connected => WifiAdapterConnectionState.Connected,
            InterfaceState.Associating or InterfaceState.Discovering or InterfaceState.Authenticating or InterfaceState.Disconnecting => WifiAdapterConnectionState.Associating,
            _ => WifiAdapterConnectionState.Disconnected,
        };
        if (state != WifiAdapterConnectionState.Connected) return (state, string.Empty, -1);
        (ActionResult res, CurrentConnectionInfo? info) = NativeWifi.GetCurrentConnection(iface.Id);
        return res == ActionResult.Success && info is not null ? (WifiAdapterConnectionState.Connected, info.Ssid?.ToString()?.TrimEnd('\0') ?? info.ProfileName?.Trim() ?? string.Empty, Math.Clamp(info.SignalQuality, 0, 100)) : (state, string.Empty, -1);
    }

    /// <summary>选择匹配首选名称或优先已连接的无线接口。</summary>
    private static InterfaceInfo SelectPreferredInterface(List<InterfaceInfo> list, Dictionary<Guid, string> nameByGuid, string? preferred)
    {
        if (!string.IsNullOrWhiteSpace(preferred))
        {
            string t = preferred.Trim();
            if (list.FirstOrDefault(i => string.Equals(nameByGuid[i.Id], t, StringComparison.OrdinalIgnoreCase) || string.Equals(i.Description, t, StringComparison.OrdinalIgnoreCase)) is { } match) return match;
        }
        return list.FirstOrDefault(static i => i.State == InterfaceState.Connected) ?? list[0];
    }

    /// <summary>读取本机全部网络接口并按接口 GUID 建立索引。</summary>
    private static Dictionary<Guid, NetworkInterface> ReadNetworkInterfacesByGuid()
    {
        Dictionary<Guid, NetworkInterface> map = [];
        try { foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces()) if (Guid.TryParse(nic.Id, out Guid g)) map[g] = nic; }
        catch { }
        return map;
    }

    /// <summary>读取指定网卡当前的 IPv4 地址并识别 APIPA 无效地址。</summary>
    private static (string? IPv4, bool IsApipa) ReadIPv4Info(NetworkInterface? nic)
    {
        if (nic is null) return (null, false);
        try
        {
            foreach (UnicastIPAddressInformation ua in nic.GetIPProperties().UnicastAddresses)
                if (ua.Address.AddressFamily == AddressFamily.InterNetwork)
                {
                    byte[] b = ua.Address.GetAddressBytes();
                    return (ua.Address.ToString(), b.Length == 4 && b[0] == 169 && b[1] == 254);
                }
        }
        catch { }
        return (null, false);
    }

    /// <summary>轮询条件直至成立或到达超时上限。</summary>
    private static async Task<bool> WaitUntilAsync(Func<bool> predicate, TimeSpan timeout, int pollMs, CancellationToken cancellationToken)
    {
        long start = Stopwatch.GetTimestamp();
        while (!predicate() && Stopwatch.GetElapsedTime(start) < timeout) await Task.Delay(pollMs, cancellationToken).ConfigureAwait(false);
        return predicate();
    }

    /// <summary>异步执行无窗口系统命令行进程并收集退出码与输出摘要。</summary>
    private static async Task<ProcessResult> RunProcessAsync(string fileName, string arguments, CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo { FileName = fileName, Arguments = arguments, CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        try
        {
            using var proc = new Process { StartInfo = info };
            if (!proc.Start()) return new ProcessResult(-1, "无法启动系统进程");
            Task<string> outTask = proc.StandardOutput.ReadToEndAsync(cancellationToken), errTask = proc.StandardError.ReadToEndAsync(cancellationToken);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(ProcessTimeoutMs);
            try { await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                return new ProcessResult(-1, $"命令执行超时（{ProcessTimeoutMs / 1000}s）");
            }
            string msg = ((await errTask.ConfigureAwait(false)).Trim() + " " + (await outTask.ConfigureAwait(false)).Trim()).Trim();
            return new ProcessResult(proc.ExitCode, msg.Replace("\r", " ").Replace("\n", " "));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return new ProcessResult(-1, ex.Message); }
    }

    /// <summary>转义命令行参数中的双引号。</summary>
    private static string EscapeArg(string value) => value.Replace("\"", "\\\"", StringComparison.Ordinal);

    /// <summary>查询即插即用设备节点是否存在于系统设备树中，用以识别已禁用但未拔出的网卡。</summary>
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Locate_DevNodeW(out uint pdnDevInst, string pDeviceID, uint ulFlags);

    /// <summary>缓存的在位或历史已识别无线网卡基本信息。</summary>
    private sealed record CachedAdapter(Guid Guid, string Name, string Description);

    /// <summary>系统命令执行结果摘要。</summary>
    private readonly record struct ProcessResult(int ExitCode, string ErrorText)
    {
        /// <summary>生成包含退出码与错误文本的摘要。</summary>
        public string Summary => string.IsNullOrEmpty(ErrorText) ? $"exit={ExitCode}" : ErrorText;
    }
}
