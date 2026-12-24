using System.Globalization;
using System.IO;
using System.Net.NetworkInformation;
using System.Windows;
using System.Xml.Serialization;
using Robot_Info_Mes.Model;
using Robot_Info_Mes.Services.WifiControl;
using Robot_Info_Mes.View;
using Robot_Info_Mes.ViewModel;

/// <summary>验证 Wi-Fi 强关联配置持久化、Ping 前置防误触、连续失败防抖、1→2→3 级恢复、非管理员降级、退避冷却与重入保护。</summary>
internal static class WifiReconnectChecks
{
    /// <summary>执行全部 Wi-Fi 配置持久化、防误触、防抖、阶梯恢复及护栏断言。</summary>
    public static async Task RunAsync()
    {
        CheckXmlDefaultsAndRoundTrip();
        CheckConstructorHasNoSaveSideEffects();
        CheckAlertPopupConverter();
        await CheckPingHealthyPreventsFalseTriggerAsync();
        await CheckKanbanTcpHealthySuppressesIcmpBlockAsync();
        await CheckDebounceResetAndTier1SoftReconnectWithSelectableSsidAsync();
        await CheckTier2AndTier3EscalationAsync();
        await CheckManualWifiOffAndDisabledAdapterEdgeCasesAsync();
        await CheckNonAdminGracefulDowngradeAsync();
        CheckRestartAsAdministratorCommandAndWaitPid();
        await CheckBackoffCooldownManualBypassAndReentrancyAsync();
        await CheckSafetyGuardsAndHotReloadAsync();
        await CheckVirtualAdapterFilteringAndLocationRestrictedFallbackAsync();
        Console.WriteLine("PASS: Wi-Fi strong-binding config, Ping-gated debounce, tiered 1->2->3 recovery, non-admin downgrade, cooldown and guards verified");
    }

    /// <summary>验证旧配置默认关闭自动重连、默认目标 HG_pd、畸形 XML 容错及合法配置往返序列化。</summary>
    private static void CheckXmlDefaultsAndRoundTrip()
    {
        var serializer = new XmlSerializer(typeof(File_Int_Model));

        // 旧配置缺少 Mes_Wifi_Reconnect 或缺少 Auto_Reconnect_Enabled 时，必须默认关闭自动重连。
        using (var legacyReader = new StringReader("<File_Int_Model />"))
        {
            var legacy = (File_Int_Model)serializer.Deserialize(legacyReader)!;
            Check(!legacy.Mes_Wifi_Reconnect.Auto_Reconnect_Enabled, "旧配置缺少 Wi-Fi 节点时默认应关闭自动重连。");
            Check(legacy.Mes_Wifi_Reconnect.GetEffectiveTargetSsid() == "HG_PD", "旧配置默认目标 SSID 应为 HG_PD。");
            Check(legacy.Mes_Wifi_Reconnect.GetEffectivePingTarget("10.30.128.101") == "10.30.128.101", "未填自定义 Ping 目标时应复用看板 IP。");
            Check(legacy.Mes_Wifi_Reconnect.GetEffectiveFailureThreshold() == 3, "旧配置默认连续失败阈值应为 3。");
        }

        using (var partialReader = new StringReader("<File_Int_Model><Mes_Wifi_Reconnect /></File_Int_Model>"))
        {
            var partial = (File_Int_Model)serializer.Deserialize(partialReader)!;
            Check(!partial.Mes_Wifi_Reconnect.Auto_Reconnect_Enabled, "旧配置缺少 Auto_Reconnect_Enabled 字段时默认应关闭自动重连。");
        }

        // 新旧配置过渡及手工编辑异常容错：空白节点、大小写 True、nil 节点、非法整数均不得导致整份配置读取失败。
        foreach (string tolerantXml in new[]
        {
            "<File_Int_Model xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\"><Mes_Wifi_Reconnect xsi:nil=\"true\" /></File_Int_Model>",
            "<File_Int_Model><Mes_Wifi_Reconnect><Auto_Reconnect_Enabled></Auto_Reconnect_Enabled><Failure_Threshold></Failure_Threshold><Target_Ssid></Target_Ssid></Mes_Wifi_Reconnect></File_Int_Model>",
            "<File_Int_Model><Mes_Wifi_Reconnect><Auto_Reconnect_Enabled>invalid</Auto_Reconnect_Enabled><Failure_Threshold>abc</Failure_Threshold></Mes_Wifi_Reconnect></File_Int_Model>",
        })
        {
            using var tolerantReader = new StringReader(tolerantXml);
            var tolerant = (File_Int_Model)serializer.Deserialize(tolerantReader)!;
            Check(tolerant.Mes_Wifi_Reconnect is not null
                  && !tolerant.Mes_Wifi_Reconnect.Auto_Reconnect_Enabled
                  && tolerant.Mes_Wifi_Reconnect.GetEffectiveTargetSsid() == "HG_PD"
                  && tolerant.Mes_Wifi_Reconnect.GetEffectiveFailureThreshold() == 3,
                $"异常/空白 Wi-Fi XML 节点未安全回退默认值：{tolerantXml}");
        }

        using (var upperTrueReader = new StringReader("<File_Int_Model><Mes_Wifi_Reconnect><Auto_Reconnect_Enabled>True</Auto_Reconnect_Enabled><Failure_Threshold>4.0</Failure_Threshold></Mes_Wifi_Reconnect></File_Int_Model>"))
        {
            var upperTrue = (File_Int_Model)serializer.Deserialize(upperTrueReader)!;
            Check(upperTrue.Mes_Wifi_Reconnect.Auto_Reconnect_Enabled && upperTrue.Mes_Wifi_Reconnect.Failure_Threshold == 4,
                "大写 True 与浮点整数字符串应能兼容读取。");
        }

        var custom = new File_Int_Model();
        custom.Mes_Wifi_Reconnect.Auto_Reconnect_Enabled = true;
        custom.Mes_Wifi_Reconnect.Target_Ssid = "  Workshop_5G  ";
        custom.Mes_Wifi_Reconnect.Ping_Target_Ip = " 10.30.128.1 ";
        custom.Mes_Wifi_Reconnect.Adapter_Name = " WLAN 2 ";
        custom.Mes_Wifi_Reconnect.Failure_Threshold = 99;
        Check(custom.Mes_Wifi_Reconnect.Failure_Threshold == 10, "Failure_Threshold 超上限时应限幅到 10。");
        custom.Mes_Wifi_Reconnect.Failure_Threshold = 0;
        Check(custom.Mes_Wifi_Reconnect.Failure_Threshold == 1, "Failure_Threshold 超下限时应限幅到 1。");
        custom.Mes_Wifi_Reconnect.Failure_Threshold = 5;

        using var writer = new StringWriter();
        serializer.Serialize(writer, custom);
        using var reader = new StringReader(writer.ToString());
        var roundTripped = (File_Int_Model)serializer.Deserialize(reader)!;

        Check(roundTripped.Mes_Wifi_Reconnect.Auto_Reconnect_Enabled, "XML 往返应保留 Auto_Reconnect_Enabled=true。");
        Check(roundTripped.Mes_Wifi_Reconnect.Target_Ssid == "Workshop_5G", "XML 往返应保留并裁剪 Target_Ssid。");
        Check(roundTripped.Mes_Wifi_Reconnect.Ping_Target_Ip == "10.30.128.1", "XML 往返应保留 Ping_Target_Ip。");
        Check(roundTripped.Mes_Wifi_Reconnect.Adapter_Name == "WLAN 2", "XML 往返应保留 Adapter_Name。");
        Check(roundTripped.Mes_Wifi_Reconnect.Failure_Threshold == 5, "XML 往返应保留 Failure_Threshold。");
    }

    /// <summary>构造阶段不得触发任何保存回调，否则 Robot_Info_VM 组装 Communication 之前会触发 NullReferenceException。</summary>
    private static void CheckConstructorHasNoSaveSideEffects()
    {
        int saveCalls = 0;
        var fake = new FakeWifiControlService();
        var config = new File_Int_Model();
        config.Mes_Wifi_Reconnect.Auto_Reconnect_Enabled = true;

        var feature = new WifiReconnectFeature(
            config,
            fake,
            static _ => { },
            () => saveCalls++,
            timing: CreateFastTiming());

        Check(saveCalls == 0, $"WifiReconnectFeature 构造阶段不应调用保存回调，实际调用了 {saveCalls} 次。");
        Check(feature.AutoReconnectEnabled, "构造后 AutoReconnectEnabled 应与配置默认值 true 一致。");

        var vm = new Robot_Info_VM(new File_Int_Model());
        try
        {
            Check(!vm.Monitor.UserLog.User_Log.Contains("保存设置参数失败", StringComparison.Ordinal),
                $"Robot_Info_VM 构造期间不应发生保存失败日志：{vm.Monitor.UserLog.User_Log}");
        }
        finally
        {
            vm.Communication.Stop();
            vm.Simulation.Detach();
        }
    }

    /// <summary>验证非阻塞提示浮层转换器在明细展开、最小化与非激活窗口下自动隐藏。</summary>
    private static void CheckAlertPopupConverter()
    {
        var converter = new WifiAlertPopupOpenConverter();
        CultureInfo culture = CultureInfo.InvariantCulture;

        Check((bool)converter.Convert([true, false, WindowState.Maximized, true, true], typeof(bool), null!, culture),
            "有提示、未展开明细、窗口可见且激活时应显示 Wi-Fi 浮动提示。");
        Check(!(bool)converter.Convert([true, true, WindowState.Normal, true, true], typeof(bool), null!, culture),
            "展开状态明细弹层时应自动隐藏浮动提示，避免遮挡。");
        Check(!(bool)converter.Convert([true, false, WindowState.Minimized, true, true], typeof(bool), null!, culture),
            "窗口最小化时不应显示浮动提示。");
        Check(!(bool)converter.Convert([true, false, WindowState.Normal, true, false], typeof(bool), null!, culture),
            "窗口未激活时不应顶置显示浮动提示。");
        Check(!(bool)converter.Convert([false, false, WindowState.Normal, true, true], typeof(bool), null!, culture),
            "无提示标志时不应显示浮动提示。");
    }

    /// <summary>验证 Ping 正常前置防误触：无线未连或连其他热点时绝不触发重连。</summary>
    private static async Task CheckPingHealthyPreventsFalseTriggerAsync()
    {
        var fake = new FakeWifiControlService
        {
            Snapshot = CreateSnapshot(WifiAdapterConnectionState.Disconnected, string.Empty, null, ["HG_pd", "Line8_AP"]),
        };
        var feature = CreateFeature(fake, out _, out _);

        // 即使无线处于断开或连在别的 SSID，只要 Ping 正常（如走有线网口），防误触闸门绝不能触发重连。
        await feature.EvaluateCycleResultAsync(new WifiPingResult(true, 2, "2 ms"), "10.30.128.101", false, CancellationToken.None);
        Check(fake.SoftReconnectCalls == 0 && fake.ResetAdapterCalls == 0 && fake.RestartServiceCalls == 0,
            "Ping 正常时无线未连不应触发任何重连动作。");
        Check(feature.ConsecutiveFailureCount == 0 && !feature.IsAlertBannerVisible,
            "Ping 正常时失败计数应为 0 且不弹出异常提示。");

        fake.Snapshot = CreateSnapshot(WifiAdapterConnectionState.Connected, "Other_AP", "10.30.128.55", ["HG_PD", "Other_AP"]);
        await feature.EvaluateCycleResultAsync(new WifiPingResult(true, 4, "4 ms"), "10.30.128.101", false, CancellationToken.None);
        Check(fake.SoftReconnectCalls == 0 && feature.VisualState == WifiVisualState.Healthy,
            "连着其他热点但 Ping 正常时不应强行断网切换。");
        Check(feature.AvailableSsidOptions.Contains("HG_PD") && feature.AvailableSsidOptions.Contains("Other_AP"),
            "发现的系统已保存 Wi-Fi 配置应进入可选下拉列表。");
    }

    /// <summary>验证已连目标 SSID 且看板 TCP 近期正常时，抑制服务器禁 Ping 引起的误触发。</summary>
    private static async Task CheckKanbanTcpHealthySuppressesIcmpBlockAsync()
    {
        var fake = new FakeWifiControlService
        {
            Snapshot = CreateSnapshot(WifiAdapterConnectionState.Connected, "HG_pd", "10.30.128.66", ["HG_pd"]),
        };
        var config = new File_Int_Model();
        config.Mes_Wifi_Reconnect.Auto_Reconnect_Enabled = true;
        var feature = CreateFeature(fake, out _, out _, config);

        for (int i = 0; i < 5; i++)
        {
            await feature.EvaluateCycleResultAsync(
                new WifiPingResult(false, -1, "超时"),
                "10.30.128.101",
                isKanbanTcpRecentlyHealthy: true,
                CancellationToken.None);
        }

        Check(fake.SoftReconnectCalls == 0 && feature.ConsecutiveFailureCount == 0 && feature.VisualState == WifiVisualState.Healthy,
            "已连强关联 SSID 且看板 TCP 近期正常时，应抑制主机禁 Ping 导致的误重连。");
    }

    /// <summary>验证 Ping 连续异常防抖计数、中途恢复清零、切换强关联 SSID 及 1 级软重连成功流程。</summary>
    private static async Task CheckDebounceResetAndTier1SoftReconnectWithSelectableSsidAsync()
    {
        var fake = new FakeWifiControlService
        {
            Snapshot = CreateSnapshot(
                WifiAdapterConnectionState.Connected,
                "Wrong_AP",
                "192.168.1.99",
                [new WifiSavedProfile("HG_AP", "HG_AP"), new WifiSavedProfile("Line9_Profile_2", "Line9_AP")]),
            PingResult = new WifiPingResult(false, -1, "超时"),
        };

        var config = new File_Int_Model();
        config.Mes_Wifi_Reconnect.Auto_Reconnect_Enabled = true;
        config.Mes_Wifi_Reconnect.Failure_Threshold = 3;
        var feature = CreateFeature(fake, out List<string> logs, out StrongBoxInt recoveredCounter, config);

        // 选择切换另一个强关联 SSID（Line9_AP），验证配置可自由切换并准确映射到 Profile 名 Line9_Profile_2。
        feature.SelectedTargetSsid = "Line9_AP";
        feature.ApplyConfigurationChanges();

        // 连续 2 次 Ping 失败：只做 UI 防抖提示，不触发重连。
        await feature.EvaluateCycleResultAsync(new WifiPingResult(false, -1, "超时"), "10.30.128.101", false, CancellationToken.None);
        Check(feature.ConsecutiveFailureCount == 1 && feature.IsAlertBannerVisible && feature.AlertSeverity == WifiAlertSeverity.Warning
              && feature.AlertMessage.Contains("1/3", StringComparison.Ordinal) && fake.SoftReconnectCalls == 0,
            "第 1 次 Ping 失败应显示 1/3 警告提示且不触发重连。");

        await feature.EvaluateCycleResultAsync(new WifiPingResult(false, -1, "超时"), "10.30.128.101", false, CancellationToken.None);
        Check(feature.ConsecutiveFailureCount == 2 && feature.AlertMessage.Contains("2/3", StringComparison.Ordinal) && fake.SoftReconnectCalls == 0,
            "第 2 次 Ping 失败应显示 2/3 警告提示且仍不触发重连。");

        // 中途恢复一次 Ping 正常：防抖计数必须清零并取消提示。
        await feature.EvaluateCycleResultAsync(new WifiPingResult(true, 3, "3 ms"), "10.30.128.101", false, CancellationToken.None);
        Check(feature.ConsecutiveFailureCount == 0 && !feature.IsAlertBannerVisible && fake.SoftReconnectCalls == 0,
            "中途 Ping 恢复正常后防抖计数未清零。");

        // 模拟 1 级软重连后切到 Line9_AP 并恢复 Ping。
        fake.OnSoftReconnect = (_, _, ssid, profile) =>
        {
            Check(ssid == "Line9_AP" && profile == "Line9_Profile_2",
                $"1 级软重连应使用解析后的系统配置名 Line9_Profile_2，实际 ssid={ssid}, profile={profile}。");
            fake.Snapshot = CreateSnapshot(
                WifiAdapterConnectionState.Connected,
                "Line9_AP",
                "10.30.128.88",
                [new WifiSavedProfile("HG_AP", "HG_AP"), new WifiSavedProfile("Line9_Profile_2", "Line9_AP")]);
            fake.PingResult = new WifiPingResult(true, 5, "5 ms");
            return new WifiOperationResult(true, "soft ok");
        };

        for (int i = 0; i < 3; i++)
        {
            await feature.EvaluateCycleResultAsync(new WifiPingResult(false, -1, "超时"), "10.30.128.101", false, CancellationToken.None);
        }

        Check(fake.SoftReconnectCalls == 1 && fake.ResetAdapterCalls == 0 && fake.RestartServiceCalls == 0,
            "连续 3 次 Ping 失败应先执行 1 级软重连并在成功后停止升级。");
        Check(feature.VisualState == WifiVisualState.Healthy
              && feature.AlertSeverity == WifiAlertSeverity.Success
              && feature.IsAlertBannerVisible
              && feature.ConsecutiveFailureCount == 0,
            "1 级软重连成功后应切换为健康状态并展示成功提示。");
        Check(logs.Any(l => l.Contains("1 级软重连成功", StringComparison.Ordinal)),
            "1 级软重连成功应写入运行日志。");
        Check(recoveredCounter.Value == 1, "Wi-Fi 恢复后应触发唤醒看板上报回调。");
    }

    /// <summary>验证 1 级失败自动升级 2 级无线网卡复位，以及 1/2 级均失败升级 3 级服务重启。</summary>
    private static async Task CheckTier2AndTier3EscalationAsync()
    {
        // 场景 A：1 级软重连后仍不通，自动升级 2 级无线网卡复位后恢复。
        var fakeTier2 = new FakeWifiControlService
        {
            IsProcessElevated = true,
            Snapshot = CreateSnapshot(WifiAdapterConnectionState.Connected, "HG_pd", "169.254.10.2", ["HG_pd"], isApipa: true),
            PingResult = new WifiPingResult(false, -1, "不可达"),
        };
        fakeTier2.OnResetAdapter = (_, _) =>
        {
            fakeTier2.Snapshot = CreateSnapshot(WifiAdapterConnectionState.Connected, "HG_pd", "10.30.128.77", ["HG_pd"]);
            fakeTier2.PingResult = new WifiPingResult(true, 6, "6 ms");
            return new WifiOperationResult(true, "reset ok");
        };

        var f2 = CreateFeature(fakeTier2, out _, out _);
        bool ok2 = await f2.ExecuteTieredRecoveryAsync(isManual: true, "10.30.128.101", CancellationToken.None);
        Check(ok2 && fakeTier2.SoftReconnectCalls == 2 && fakeTier2.ResetAdapterCalls == 1 && fakeTier2.RestartServiceCalls == 0,
            $"2 级复位成功时调用次数应为 L1=2, L2=1, L3=0，实际 {fakeTier2.SoftReconnectCalls}/{fakeTier2.ResetAdapterCalls}/{fakeTier2.RestartServiceCalls}。");

        // 场景 B：1、2 级均未恢复，自动升级 3 级重启 WlanSvc + 无线续租后恢复。
        var fakeTier3 = new FakeWifiControlService
        {
            IsProcessElevated = true,
            Snapshot = CreateSnapshot(WifiAdapterConnectionState.Disconnected, string.Empty, null, ["HG_pd"]),
            PingResult = new WifiPingResult(false, -1, "不可达"),
        };
        fakeTier3.OnRestartService = (_, _) =>
        {
            fakeTier3.Snapshot = CreateSnapshot(WifiAdapterConnectionState.Connected, "HG_pd", "10.30.128.78", ["HG_pd"]);
            fakeTier3.PingResult = new WifiPingResult(true, 7, "7 ms");
            return new WifiOperationResult(true, "wlansvc ok");
        };

        var f3 = CreateFeature(fakeTier3, out _, out _);
        bool ok3 = await f3.ExecuteTieredRecoveryAsync(isManual: true, "10.30.128.101", CancellationToken.None);
        Check(ok3 && fakeTier3.ResetAdapterCalls == 1 && fakeTier3.RestartServiceCalls == 1,
            "1/2 级均失败时应自动升级到 3 级服务重启并完成恢复。");
    }

    /// <summary>覆盖手动关闭 Wi-Fi 开关、驱动静默射频关、网卡被禁用、重启网卡保留射频关、硬件开关关及 WlanSvc 停止六类边缘场景。</summary>
    private static async Task CheckManualWifiOffAndDisabledAdapterEdgeCasesAsync()
    {
        // 1. 手动关闭 Windows Wi-Fi 开关（RadioOff，且关闭时 SavedProfiles 可能为空）：必须先开 Wi-Fi 开关再连 HG_pd，不得误报缺配置或只重启网卡。
        var radioOffFake = new FakeWifiControlService
        {
            IsProcessElevated = true,
            Snapshot = CreateSnapshot(WifiAdapterConnectionState.RadioOff, string.Empty, null, Array.Empty<string>()),
            PingResult = new WifiPingResult(false, -1, "不可达"),
        };
        radioOffFake.OnEnsureRadioOn = (_, _) =>
        {
            radioOffFake.Snapshot = CreateSnapshot(WifiAdapterConnectionState.Disconnected, string.Empty, null, ["HG_pd"]);
            return new WifiOperationResult(true, "radio turned on");
        };
        radioOffFake.OnSoftReconnect = (_, _, ssid, _) =>
        {
            radioOffFake.Snapshot = CreateSnapshot(WifiAdapterConnectionState.Connected, ssid, "10.30.131.125", ["HG_pd"]);
            radioOffFake.PingResult = new WifiPingResult(true, 4, "4 ms");
            return new WifiOperationResult(true, "connected");
        };
        var radioOffConfig = new File_Int_Model();
        radioOffConfig.Mes_Wifi_Reconnect.Auto_Reconnect_Enabled = true;
        radioOffConfig.Mes_Wifi_Reconnect.Failure_Threshold = 2;
        var radioOffFeature = CreateFeature(radioOffFake, out _, out _, radioOffConfig);

        await radioOffFeature.EvaluateCycleResultAsync(new WifiPingResult(false, -1, "超时"), "10.30.128.101", false, CancellationToken.None);
        Check(radioOffFake.EnsureRadioOnCalls == 0 && radioOffFeature.AlertMessage.Contains("Wi-Fi 开关已关闭", StringComparison.Ordinal),
            "第 1 次检测到手动关闭 Wi-Fi 时应给出明确防抖提示并等待达到阈值。");
        await radioOffFeature.EvaluateCycleResultAsync(new WifiPingResult(false, -1, "超时"), "10.30.128.101", false, CancellationToken.None);
        Check(radioOffFake.EnsureRadioOnCalls == 1
              && radioOffFake.SoftReconnectCalls == 1
              && radioOffFake.ResetAdapterCalls == 0
              && radioOffFeature.VisualState == WifiVisualState.Healthy,
            "手动关闭 Wi-Fi 后应先开启 Wi-Fi 开关再连 HG_pd 并直接恢复，不应退化成仅重启网卡。");

        // 2. 部分驱动在射频关闭时仍报 Disconnected 导致首次 WlanConnect 失败：应自动补开 Wi-Fi 开关并重试 1 级重连。
        var silentOffFake = new FakeWifiControlService
        {
            IsProcessElevated = true,
            Snapshot = CreateSnapshot(WifiAdapterConnectionState.Disconnected, string.Empty, null, ["HG_pd"]),
            PingResult = new WifiPingResult(false, -1, "不可达"),
        };
        bool radioTurnedOn = false;
        silentOffFake.OnEnsureRadioOn = (_, _) =>
        {
            radioTurnedOn = true;
            return new WifiOperationResult(true, "radio on");
        };
        silentOffFake.OnSoftReconnect = (_, _, ssid, _) =>
        {
            if (!radioTurnedOn)
            {
                return new WifiOperationResult(false, "WlanConnect=5023");
            }

            silentOffFake.Snapshot = CreateSnapshot(WifiAdapterConnectionState.Connected, ssid, "10.30.131.126", ["HG_pd"]);
            silentOffFake.PingResult = new WifiPingResult(true, 5, "5 ms");
            return new WifiOperationResult(true, "connected after radio on");
        };
        var silentOffFeature = CreateFeature(silentOffFake, out _, out _);
        bool silentOk = await silentOffFeature.ExecuteTieredRecoveryAsync(isManual: true, "10.30.128.101", CancellationToken.None);
        Check(silentOk && silentOffFake.EnsureRadioOnCalls == 1 && silentOffFake.SoftReconnectCalls == 2 && silentOffFake.ResetAdapterCalls == 0,
            "首次 1 级软重连失败时应自动补开 Wi-Fi 开关并重试成功。");

        // 3. 无线网卡在网络连接中被手动禁用（Disabled），且启用后软件射频仍关：应先启用网卡 → 再开 Wi-Fi 开关 → 连接 HG_pd。
        var disabledFake = new FakeWifiControlService
        {
            IsProcessElevated = true,
            Snapshot = CreateSnapshot(WifiAdapterConnectionState.Disabled, string.Empty, null, Array.Empty<string>()),
            PingResult = new WifiPingResult(false, -1, "不可达"),
        };
        disabledFake.OnEnableAdapter = (_, _) =>
        {
            disabledFake.Snapshot = CreateSnapshot(WifiAdapterConnectionState.RadioOff, string.Empty, null, Array.Empty<string>());
            return new WifiOperationResult(true, "adapter enabled");
        };
        disabledFake.OnEnsureRadioOn = (_, _) =>
        {
            disabledFake.Snapshot = CreateSnapshot(WifiAdapterConnectionState.Disconnected, string.Empty, null, ["HG_pd"]);
            return new WifiOperationResult(true, "radio enabled");
        };
        disabledFake.OnSoftReconnect = (_, _, ssid, _) =>
        {
            disabledFake.Snapshot = CreateSnapshot(WifiAdapterConnectionState.Connected, ssid, "10.30.131.127", ["HG_pd"]);
            disabledFake.PingResult = new WifiPingResult(true, 3, "3 ms");
            return new WifiOperationResult(true, "connected");
        };
        var disabledFeature = CreateFeature(disabledFake, out _, out _);
        bool disabledOk = await disabledFeature.ExecuteTieredRecoveryAsync(isManual: true, "10.30.128.101", CancellationToken.None);
        Check(disabledOk && disabledFake.EnableAdapterCalls == 1 && disabledFake.EnsureRadioOnCalls == 1 && disabledFake.ResetAdapterCalls == 0,
            "无线网卡处于禁用态时应先直接启用网卡、再开射频开关并重连，无需多余禁用步骤。");

        // 4. 2 级禁用/启用网卡后若系统仍保持 RadioOff，必须显式调用 EnsureWifiRadioOnAsync 开启射频再连接。
        var resetKeepsRadioOffFake = new FakeWifiControlService
        {
            IsProcessElevated = true,
            Snapshot = CreateSnapshot(WifiAdapterConnectionState.Connected, "HG_pd", "10.30.131.128", ["HG_pd"]),
            PingResult = new WifiPingResult(false, -1, "超时"),
        };
        bool resetRan = false;
        bool radioReEnabledAfterReset = false;
        resetKeepsRadioOffFake.OnResetAdapter = (_, _) =>
        {
            resetRan = true;
            resetKeepsRadioOffFake.Snapshot = CreateSnapshot(WifiAdapterConnectionState.RadioOff, string.Empty, null, Array.Empty<string>());
            return new WifiOperationResult(true, "reset done");
        };
        resetKeepsRadioOffFake.OnEnsureRadioOn = (_, _) =>
        {
            if (resetRan)
            {
                radioReEnabledAfterReset = true;
                resetKeepsRadioOffFake.Snapshot = CreateSnapshot(WifiAdapterConnectionState.Disconnected, string.Empty, null, ["HG_pd"]);
            }
            return new WifiOperationResult(true, "radio on");
        };
        resetKeepsRadioOffFake.OnSoftReconnect = (_, _, ssid, _) =>
        {
            if (radioReEnabledAfterReset)
            {
                resetKeepsRadioOffFake.Snapshot = CreateSnapshot(WifiAdapterConnectionState.Connected, ssid, "10.30.131.129", ["HG_pd"]);
                resetKeepsRadioOffFake.PingResult = new WifiPingResult(true, 4, "4 ms");
            }
            return new WifiOperationResult(true, "soft");
        };
        var resetRadioFeature = CreateFeature(resetKeepsRadioOffFake, out _, out _);
        bool resetRadioOk = await resetRadioFeature.ExecuteTieredRecoveryAsync(isManual: true, "10.30.128.101", CancellationToken.None);
        Check(resetRadioOk && resetKeepsRadioOffFake.ResetAdapterCalls == 1 && radioReEnabledAfterReset,
            "2 级无线网卡复位后若射频保持关闭，必须自动补开 Wi-Fi 开关并成功重连。");

        // 5. 硬件无线物理开关关闭（HardwareRadioOff）：应给出明确人工提示且不执行无效复位。
        var hwOffFake = new FakeWifiControlService
        {
            IsProcessElevated = true,
            Snapshot = CreateSnapshot(WifiAdapterConnectionState.HardwareRadioOff, string.Empty, null, Array.Empty<string>()),
            PingResult = new WifiPingResult(false, -1, "不可达"),
        };
        var hwOffFeature = CreateFeature(hwOffFake, out _, out _);
        bool hwOk = await hwOffFeature.ExecuteTieredRecoveryAsync(isManual: true, "10.30.128.101", CancellationToken.None);
        Check(!hwOk
              && hwOffFake.EnsureRadioOnCalls == 0
              && hwOffFake.ResetAdapterCalls == 0
              && hwOffFake.RestartServiceCalls == 0
              && hwOffFeature.AlertMessage.Contains("硬件开关", StringComparison.Ordinal),
            "检测到硬件无线开关关闭时应明确提示人工打开，不执行无效操作。");

        // 6. WlanSvc 停止（ServiceStopped）：跳过 1/2 级直接重启 WlanSvc 并补开射频开关后连接。
        var svcStoppedFake = new FakeWifiControlService
        {
            IsProcessElevated = true,
            Snapshot = CreateSnapshot(WifiAdapterConnectionState.ServiceStopped, string.Empty, null, Array.Empty<string>()),
            PingResult = new WifiPingResult(false, -1, "不可达"),
        };
        svcStoppedFake.OnRestartService = (_, _) =>
        {
            svcStoppedFake.Snapshot = CreateSnapshot(WifiAdapterConnectionState.RadioOff, string.Empty, null, Array.Empty<string>());
            return new WifiOperationResult(true, "wlansvc started");
        };
        svcStoppedFake.OnEnsureRadioOn = (_, _) =>
        {
            svcStoppedFake.Snapshot = CreateSnapshot(WifiAdapterConnectionState.Disconnected, string.Empty, null, ["HG_pd"]);
            return new WifiOperationResult(true, "radio on");
        };
        svcStoppedFake.OnSoftReconnect = (_, _, ssid, _) =>
        {
            svcStoppedFake.Snapshot = CreateSnapshot(WifiAdapterConnectionState.Connected, ssid, "10.30.131.130", ["HG_pd"]);
            svcStoppedFake.PingResult = new WifiPingResult(true, 4, "4 ms");
            return new WifiOperationResult(true, "connected");
        };
        var svcStoppedFeature = CreateFeature(svcStoppedFake, out _, out _);
        bool svcOk = await svcStoppedFeature.ExecuteTieredRecoveryAsync(isManual: true, "10.30.128.101", CancellationToken.None);
        Check(svcOk
              && svcStoppedFake.ResetAdapterCalls == 0
              && svcStoppedFake.RestartServiceCalls == 1
              && svcStoppedFake.EnsureRadioOnCalls == 1,
            "WlanSvc 停止时应直接启动服务、开启射频开关并重连恢复。");
    }

    /// <summary>验证非管理员权限下 1 级失败自动降级并跳过 2/3 级操作，同时记录明确提示。</summary>
    private static async Task CheckNonAdminGracefulDowngradeAsync()
    {
        var fake = new FakeWifiControlService
        {
            IsProcessElevated = false,
            Snapshot = CreateSnapshot(WifiAdapterConnectionState.Disconnected, string.Empty, null, ["HG_pd"]),
            PingResult = new WifiPingResult(false, -1, "不可达"),
        };
        var feature = CreateFeature(fake, out List<string> logs, out _);

        bool ok = await feature.ExecuteTieredRecoveryAsync(isManual: false, "10.30.128.101", CancellationToken.None);
        Check(!ok && fake.SoftReconnectCalls == 1 && fake.ResetAdapterCalls == 0 && fake.RestartServiceCalls == 0,
            "非管理员权限下 1 级失败后必须优雅降级，绝不调用 2/3 级硬复位。");
        Check(feature.AlertSeverity == WifiAlertSeverity.Error
              && feature.AlertMessage.Contains("非管理员权限", StringComparison.Ordinal)
              && logs.Any(l => l.Contains("非管理员权限", StringComparison.Ordinal)),
            "非管理员降级时应在 UI 提示与运行日志中明确说明原因。");
    }

    /// <summary>验证普通权限下“管理员重启”命令的显示条件、UAC 取消回退、提权成功触发有序退出及 --wait-pid 解析。</summary>
    private static void CheckRestartAsAdministratorCommandAndWaitPid()
    {
        // 1. 管理员权限下 NeedsElevation=false 且命令不可执行，不触发启动。
        var adminFake = new FakeWifiControlService { IsProcessElevated = true };
        int adminShutdownCalls = 0;
        var adminFeature = new WifiReconnectFeature(
            new File_Int_Model(),
            adminFake,
            static _ => { },
            static () => { },
            timing: CreateFastTiming(),
            requestAppShutdown: () => adminShutdownCalls++);
        Check(!adminFeature.NeedsElevation && !adminFeature.RestartAsAdministratorCommand.CanExecute(null),
            "管理员权限下不应显示或允许执行管理员重启命令。");
        adminFeature.RestartAsAdministratorCommand.Execute(null);
        Check(adminFake.LaunchElevatedCalls == 0 && adminShutdownCalls == 0,
            "管理员权限下执行管理员重启不应启动新进程或关闭当前进程。");

        // 2. 普通权限下用户取消 UAC：不关闭当前程序、给出提示并允许后续再次点击。
        var userFake = new FakeWifiControlService
        {
            IsProcessElevated = false,
            OnTryLaunchElevated = _ => new WifiOperationResult(false, "已取消管理员提权重启。"),
        };
        var userLogs = new List<string>();
        int userShutdownCalls = 0;
        var userFeature = new WifiReconnectFeature(
            new File_Int_Model(),
            userFake,
            userLogs.Add,
            static () => { },
            timing: CreateFastTiming(),
            requestAppShutdown: () => userShutdownCalls++);

        Check(userFeature.NeedsElevation && userFeature.RestartAsAdministratorCommand.CanExecute(null),
            "普通权限下 NeedsElevation 应为 true 且允许点击管理员重启。");
        userFeature.RestartAsAdministratorCommand.Execute(null);
        Check(userFake.LaunchElevatedCalls == 1
              && userShutdownCalls == 0
              && userFeature.RestartAsAdministratorCommand.CanExecute(null)
              && userLogs.Any(l => l.Contains("已取消管理员提权重启", StringComparison.Ordinal)),
            "用户取消 UAC 提示后不应退出原程序，且应恢复按钮可再次点击。");

        // 3. 普通权限下 UAC 确认启动成功：传入当前 PID 并触发优雅退出回调，防重入不再重复拉起。
        int observedPid = 0;
        userFake.OnTryLaunchElevated = pid =>
        {
            observedPid = pid;
            return new WifiOperationResult(true, "elevated launched");
        };
        userFeature.RestartAsAdministratorCommand.Execute(null);
        userFeature.RestartAsAdministratorCommand.Execute(null);
        Check(userFake.LaunchElevatedCalls == 2
              && observedPid == Environment.ProcessId
              && userShutdownCalls == 1
              && !userFeature.RestartAsAdministratorCommand.CanExecute(null),
            "管理员新实例启动成功后应传入当前 PID、仅触发一次有序关闭并锁定按钮避免重复拉起。");

        // 4. --wait-pid 启动参数解析在空参数、非数字、自身 PID 及已退出 PID 场景下均不抛异常。
        Robot_Info_Mes.App.WaitForPreviousInstanceExitIfRequested(null, 200);
        Robot_Info_Mes.App.WaitForPreviousInstanceExitIfRequested(["--wait-pid", "not-a-number"], 200);
        Robot_Info_Mes.App.WaitForPreviousInstanceExitIfRequested(["--wait-pid", Environment.ProcessId.ToString()], 200);
        Robot_Info_Mes.App.WaitForPreviousInstanceExitIfRequested(["--wait-pid", "99999999"], 200);
    }

    /// <summary>验证全失败递增冷却退避、手动触发绕过冷却且不拉长自动冷却，以及并发防重入锁。</summary>
    private static async Task CheckBackoffCooldownManualBypassAndReentrancyAsync()
    {
        DateTime fakeNow = new(2026, 12, 10, 4, 0, 0, DateTimeKind.Utc);
        var fake = new FakeWifiControlService
        {
            IsProcessElevated = true,
            Snapshot = CreateSnapshot(WifiAdapterConnectionState.Disconnected, string.Empty, null, ["HG_pd"]),
            PingResult = new WifiPingResult(false, -1, "不可达"),
        };
        var config = new File_Int_Model();
        config.Mes_Wifi_Reconnect.Auto_Reconnect_Enabled = true;
        config.Mes_Wifi_Reconnect.Failure_Threshold = 1;
        var timing = CreateFastTiming(() => fakeNow);
        var feature = CreateFeature(fake, out _, out _, config, timing);

        // 第 1 轮全部失败 → 进入 15s 冷却。
        await feature.EvaluateCycleResultAsync(new WifiPingResult(false, -1, "不可达"), "10.30.128.101", false, CancellationToken.None);
        int callsAfterRound1 = fake.RestartServiceCalls;
        Check(callsAfterRound1 == 1 && feature.VisualState == WifiVisualState.Failed, "第 1 轮失败后应进入失败冷却态。");

        // 10s 后仍在 15s 冷却内，不应再次触发自动恢复。
        fakeNow = fakeNow.AddSeconds(10);
        await feature.EvaluateCycleResultAsync(new WifiPingResult(false, -1, "不可达"), "10.30.128.101", false, CancellationToken.None);
        Check(fake.RestartServiceCalls == callsAfterRound1 && feature.AlertMessage.Contains("冷却中", StringComparison.Ordinal),
            "冷却期内自动巡检不应重复复位网卡，且应提示剩余冷却时间。");

        // 手动触发应跳过冷却立即执行。
        await feature.ExecuteTieredRecoveryAsync(isManual: true, "10.30.128.101", CancellationToken.None);
        Check(fake.RestartServiceCalls == callsAfterRound1 + 1, "手动重连应跳过自动冷却立即执行。");

        // 第 2 轮自动触发在冷却到期后执行，并递增至 30s 冷却。
        fakeNow = fakeNow.AddSeconds(16);
        await feature.EvaluateCycleResultAsync(new WifiPingResult(false, -1, "不可达"), "10.30.128.101", false, CancellationToken.None);
        Check(fake.RestartServiceCalls == callsAfterRound1 + 2, "冷却到期后应允许下一轮自动恢复。");

        fakeNow = fakeNow.AddSeconds(20);
        await feature.EvaluateCycleResultAsync(new WifiPingResult(false, -1, "不可达"), "10.30.128.101", false, CancellationToken.None);
        Check(fake.RestartServiceCalls == callsAfterRound1 + 2, "第 2 轮失败后冷却应递增到 30s，20s 时不应触发。");

        // 并发防重入锁验证：恢复执行中再次调用应直接返回 false。
        var enterGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.SoftReconnectAsyncOverride = async (_, _, _, _, _) =>
        {
            enterGate.TrySetResult();
            await releaseGate.Task;
            return new WifiOperationResult(false, "blocked");
        };

        Task<bool> first = feature.ExecuteTieredRecoveryAsync(isManual: true, "10.30.128.101", CancellationToken.None);
        await enterGate.Task.WaitAsync(TimeSpan.FromSeconds(5));
        bool secondEntered = await feature.ExecuteTieredRecoveryAsync(isManual: true, "10.30.128.101", CancellationToken.None);
        releaseGate.TrySetResult();
        await first;
        Check(!secondEntered, "已有 Wi-Fi 恢复在执行时，并发触发必须被防重入锁拦下。");
    }

    /// <summary>验证默认关闭、无无线网卡、缺失系统配置护栏及修改 SSID 后的热生效行为。</summary>
    private static async Task CheckSafetyGuardsAndHotReloadAsync()
    {
        // 0. 默认关闭状态下 Ping 失败不触发自动重连。
        var defaultOffFake = new FakeWifiControlService
        {
            Snapshot = CreateSnapshot(WifiAdapterConnectionState.Disconnected, string.Empty, null, ["HG_pd"]),
        };
        var defaultOffFeature = CreateFeature(defaultOffFake, out _, out _, new File_Int_Model());
        for (int i = 0; i < 4; i++)
        {
            await defaultOffFeature.EvaluateCycleResultAsync(new WifiPingResult(false, -1, "不可达"), "10.30.128.101", false, CancellationToken.None);
        }
        Check(defaultOffFake.SoftReconnectCalls == 0 && !defaultOffFeature.AutoReconnectEnabled,
            "默认配置关闭自动保活时，连续 Ping 失败不应触发自动重连。");

        // 1. 无无线网卡护栏。
        var enabledConfig = new File_Int_Model();
        enabledConfig.Mes_Wifi_Reconnect.Auto_Reconnect_Enabled = true;
        var noAdapterFake = new FakeWifiControlService { Snapshot = WifiAdapterSnapshot.Empty };
        var noAdapterFeature = CreateFeature(noAdapterFake, out _, out _, enabledConfig);
        for (int i = 0; i < 4; i++)
        {
            await noAdapterFeature.EvaluateCycleResultAsync(new WifiPingResult(false, -1, "不可达"), "10.30.128.101", false, CancellationToken.None);
        }
        Check(noAdapterFake.SoftReconnectCalls == 0 && noAdapterFeature.VisualState == WifiVisualState.Inactive,
            "无无线网卡时必须自动休眠，不触发恢复。");

        // 2. 系统未保存目标 SSID 配置护栏。
        var missingConfig = new File_Int_Model();
        missingConfig.Mes_Wifi_Reconnect.Auto_Reconnect_Enabled = true;
        var missingProfileFake = new FakeWifiControlService
        {
            Snapshot = CreateSnapshot(WifiAdapterConnectionState.Disconnected, string.Empty, null, ["Only_Other_AP"]),
        };
        var missingFeature = CreateFeature(missingProfileFake, out _, out _, missingConfig);
        for (int i = 0; i < 4; i++)
        {
            await missingFeature.EvaluateCycleResultAsync(new WifiPingResult(false, -1, "不可达"), "10.30.128.101", false, CancellationToken.None);
        }
        Check(missingProfileFake.SoftReconnectCalls == 0
              && missingFeature.VisualState == WifiVisualState.Degraded
              && missingFeature.IsAlertBannerVisible
              && missingFeature.AlertMessage.Contains("未保存", StringComparison.Ordinal),
            "缺少强关联 SSID 系统配置时应显示提示并休眠，不反复重置网卡。");

        // 3. 热生效切换到已保存 SSID 后立即生效。
        string? reconnectedSsid = null;
        missingProfileFake.OnSoftReconnect = (_, _, ssid, _) =>
        {
            reconnectedSsid = ssid;
            missingProfileFake.Snapshot = CreateSnapshot(WifiAdapterConnectionState.Connected, ssid, "10.30.128.91", ["Only_Other_AP"]);
            missingProfileFake.PingResult = new WifiPingResult(true, 4, "4 ms");
            return new WifiOperationResult(true, "switched ok");
        };
        missingFeature.SelectedTargetSsid = "Only_Other_AP";
        missingFeature.Config.Failure_Threshold = 1;
        missingFeature.ApplyConfigurationChanges();
        await missingFeature.EvaluateCycleResultAsync(new WifiPingResult(false, -1, "不可达"), "10.30.128.101", false, CancellationToken.None);
        Check(missingProfileFake.SoftReconnectCalls == 1 && reconnectedSsid == "Only_Other_AP",
            "修改强关联 SSID 并热生效后应立即按新目标执行恢复。");

        // 4. 关闭自动保活后不再自动触发。
        int callsBeforeDisable = missingProfileFake.SoftReconnectCalls;
        missingFeature.AutoReconnectEnabled = false;
        await missingFeature.EvaluateCycleResultAsync(new WifiPingResult(false, -1, "不可达"), "10.30.128.101", false, CancellationToken.None);
        Check(missingProfileFake.SoftReconnectCalls == callsBeforeDisable && !missingFeature.IsAlertBannerVisible,
            "关闭自动保活开关后不应触发自动重连。");
    }

    /// <summary>验证虚拟无线网卡过滤、降级快照真实状态推导及 Windows 位置权限受限场景的展示与恢复流程。</summary>
    private static async Task CheckVirtualAdapterFilteringAndLocationRestrictedFallbackAsync()
    {
        Check(WindowsWifiControlService.IsVirtualWirelessAdapter("本地连接* 9", "Microsoft Wi-Fi Direct Virtual Adapter"),
            "应识别中文名称本地连接* 9 与 Microsoft Wi-Fi Direct Virtual Adapter 为虚拟无线网卡。");
        Check(WindowsWifiControlService.IsVirtualWirelessAdapter("Local Area Connection* 10", "Intel(R) Wi-Fi 6"),
            "应识别英文名称 Local Area Connection* 10 为虚拟无线网卡。");
        Check(WindowsWifiControlService.IsVirtualWirelessAdapter("WLAN 3", "Microsoft Hosted Network Virtual Adapter"),
            "应识别 Hosted Network 虚拟适配器为虚拟无线网卡。");
        Check(WindowsWifiControlService.IsVirtualWirelessAdapter("WLAN 4", "Generic", @"{5d624f94-8850-40c3-a3fa-a4fd2080baf3}\vwifimp_wfd\5&1234&0&11"),
            "应识别 vwifimp PnP 设备路径为虚拟无线网卡。");
        Check(WindowsWifiControlService.IsVirtualWirelessAdapter("WLAN 5", "Generic", @"SWD\MSRRAS\MS_NDISWANIP"),
            "应识别 SWD\\ 前缀设备为虚拟适配器。");
        Check(!WindowsWifiControlService.IsVirtualWirelessAdapter("WLAN", "Intel(R) Wi-Fi 6 AX201 160MHz", @"PCI\VEN_8086&DEV_A0F0"),
            "真实 PCIe 无线网卡不应被误判为虚拟网卡。");
        Check(!WindowsWifiControlService.IsVirtualWirelessAdapter("WLAN 2", "Realtek 8822BU Wireless LAN 802.11ac USB NIC", @"USB\VID_0BDA&PID_B812"),
            "真实 USB 无线网卡不应被误判为虚拟网卡。");

        Guid virtualGuid = Guid.Parse("aaaaaaaa-1111-2222-3333-444444444444");
        Guid physicalGuid = Guid.Parse("bbbbbbbb-1111-2222-3333-444444444444");

        // 1. 现场复现：虚拟网卡 本地连接* 9 在前且 Down，真实物理网卡 WLAN 在线 Up 且持有有效 IPv4。
        WifiAdapterSnapshot liveUpFallback = WindowsWifiControlService.BuildFallbackSnapshotFromCandidates(
            preferredAdapterName: null,
            [
                new WindowsWifiControlService.FallbackWirelessCandidate(virtualGuid, "本地连接* 9", "Microsoft Wi-Fi Direct Virtual Adapter", true, OperationalStatus.Down, null, false),
                new WindowsWifiControlService.FallbackWirelessCandidate(physicalGuid, "WLAN", "Intel(R) Wi-Fi 6 AX201 160MHz", true, OperationalStatus.Up, "10.30.128.125", false),
            ],
            serviceStopped: false,
            locationRestricted: true);
        Check(liveUpFallback.InterfaceGuid == physicalGuid
              && liveUpFallback.InterfaceName == "WLAN"
              && liveUpFallback.State == WifiAdapterConnectionState.Connected
              && liveUpFallback.IPv4Address == "10.30.128.125"
              && liveUpFallback.IsLocationAccessRestricted
              && !liveUpFallback.AllWirelessAdapterNames.Contains("本地连接* 9"),
            "降级快照应过滤虚拟网卡 本地连接* 9，选中在线物理网卡 WLAN 并保留 Connected 与 IPv4。");

        // 2. 物理网卡仅存在于注册表/缓存（IsLive=false）时，才应判定为 Disabled。
        WifiAdapterSnapshot disabledFallback = WindowsWifiControlService.BuildFallbackSnapshotFromCandidates(
            preferredAdapterName: null,
            [
                new WindowsWifiControlService.FallbackWirelessCandidate(virtualGuid, "本地连接* 9", "Microsoft Wi-Fi Direct Virtual Adapter", true, OperationalStatus.Down, null, false),
                new WindowsWifiControlService.FallbackWirelessCandidate(physicalGuid, "WLAN", "Intel(R) Wi-Fi 6 AX201 160MHz", false, OperationalStatus.Down, null, false),
            ],
            serviceStopped: false,
            locationRestricted: false);
        Check(disabledFallback.InterfaceName == "WLAN" && disabledFallback.State == WifiAdapterConnectionState.Disabled,
            "仅缓存存在且未出现在活动接口列表中的物理无线网卡应判定为 Disabled。");

        // 3. 活动物理网卡处于 Down 时应判定为 Disconnected 而非 Disabled。
        WifiAdapterSnapshot disconnectedFallback = WindowsWifiControlService.BuildFallbackSnapshotFromCandidates(
            preferredAdapterName: null,
            [
                new WindowsWifiControlService.FallbackWirelessCandidate(physicalGuid, "WLAN", "Intel(R) Wi-Fi 6 AX201 160MHz", true, OperationalStatus.Down, null, false),
            ],
            serviceStopped: false,
            locationRestricted: false);
        Check(disconnectedFallback.State == WifiAdapterConnectionState.Disconnected,
            "出现在活动接口列表但 OperationalStatus=Down 的物理无线网卡应判定为 Disconnected。");

        // 4. 位置权限受限时 UI 展示与恢复流不得误报有线/已禁用或缺少配置。
        var restrictedFake = new FakeWifiControlService
        {
            Snapshot = new WifiAdapterSnapshot(
                physicalGuid,
                "WLAN",
                "Intel(R) Wi-Fi 6 AX201 160MHz",
                WifiAdapterConnectionState.Connected,
                string.Empty,
                -1,
                "10.30.128.125",
                false,
                [],
                ["WLAN"],
                IsLocationAccessRestricted: true),
        };
        var restrictedConfig = new File_Int_Model();
        restrictedConfig.Mes_Wifi_Reconnect.Auto_Reconnect_Enabled = true;
        restrictedConfig.Mes_Wifi_Reconnect.Failure_Threshold = 1;
        var restrictedFeature = CreateFeature(restrictedFake, out _, out _, restrictedConfig);

        await restrictedFeature.EvaluateCycleResultAsync(new WifiPingResult(true, 4, "4 ms"), "10.30.128.83", false, CancellationToken.None);
        Check(restrictedFeature.VisualState == WifiVisualState.Healthy
              && restrictedFeature.CapsuleText == "Wi-Fi 已连"
              && restrictedFeature.StatusHeadline.Contains("Wi-Fi 已连接", StringComparison.Ordinal)
              && restrictedFeature.StatusHeadline.Contains("定位", StringComparison.Ordinal)
              && !restrictedFeature.StatusHeadline.Contains("有线", StringComparison.Ordinal)
              && !restrictedFeature.StatusHeadline.Contains("已禁用", StringComparison.Ordinal)
              && restrictedFeature.StatusDetailText.Contains("网卡：WLAN", StringComparison.Ordinal)
              && restrictedFeature.StatusDetailText.Contains("IP：10.30.128.125", StringComparison.Ordinal),
            $"位置权限受限时应准确显示 Wi-Fi 已连接与定位提示，实际标题={restrictedFeature.StatusHeadline}，胶囊={restrictedFeature.CapsuleText}，详情={restrictedFeature.StatusDetailText}");

        // Ping 失败时不得误报缺少配置，且异常文案不得出现当前连在「」，并应继续发起恢复。
        restrictedConfig.Mes_Wifi_Reconnect.Failure_Threshold = 2;
        await restrictedFeature.EvaluateCycleResultAsync(new WifiPingResult(false, -1, "超时"), "10.30.128.83", false, CancellationToken.None);
        Check(!restrictedFeature.AlertMessage.Contains("缺少", StringComparison.Ordinal)
              && !restrictedFeature.AlertMessage.Contains("当前连在「」", StringComparison.Ordinal),
            $"位置权限受限且 Ping 异常时不应输出误导文案，实际={restrictedFeature.AlertMessage}");

        await restrictedFeature.EvaluateCycleResultAsync(new WifiPingResult(false, -1, "超时"), "10.30.128.83", false, CancellationToken.None);
        Check(restrictedFake.SoftReconnectCalls >= 1,
            "位置权限受限且 Ping 连续失败达到阈值时不应因配置列表为空而中止恢复。");
    }

    private static WifiReconnectFeature CreateFeature(
        FakeWifiControlService fake,
        out List<string> logs,
        out StrongBoxInt recoveredCounter,
        File_Int_Model? config = null,
        WifiTimingOptions? timing = null)
    {
        var logList = new List<string>();
        var counter = new StrongBoxInt();
        logs = logList;
        recoveredCounter = counter;
        return new WifiReconnectFeature(
            config ?? new File_Int_Model(),
            fake,
            logList.Add,
            static () => { },
            () => counter.Value++,
            timing ?? CreateFastTiming());
    }

    private static WifiTimingOptions CreateFastTiming(Func<DateTime>? utcNow = null) => new()
    {
        PingInterval = TimeSpan.FromMilliseconds(20),
        PingTimeoutMilliseconds = 100,
        KanbanWakeMinSpacing = TimeSpan.FromMilliseconds(10),
        VerifyPollInterval = TimeSpan.FromMilliseconds(5),
        Tier1VerifyTimeout = TimeSpan.FromMilliseconds(20),
        Tier2AdapterReadyTimeout = TimeSpan.FromMilliseconds(20),
        Tier2VerifyTimeout = TimeSpan.FromMilliseconds(20),
        Tier3VerifyTimeout = TimeSpan.FromMilliseconds(20),
        SuccessBannerDuration = TimeSpan.FromSeconds(8),
        BackoffCooldownSeconds = [15, 30, 60, 120],
        UtcNow = utcNow ?? (static () => DateTime.UtcNow),
    };

    private static WifiAdapterSnapshot CreateSnapshot(
        WifiAdapterConnectionState state,
        string connectedSsid,
        string? ipv4,
        IReadOnlyList<string> savedSsids,
        bool isApipa = false)
        => CreateSnapshot(
            state,
            connectedSsid,
            ipv4,
            savedSsids.Select(static s => new WifiSavedProfile(s, s)).ToArray(),
            isApipa);

    private static WifiAdapterSnapshot CreateSnapshot(
        WifiAdapterConnectionState state,
        string connectedSsid,
        string? ipv4,
        IReadOnlyList<WifiSavedProfile> savedProfiles,
        bool isApipa = false)
        => new(
            Guid.Parse("11111111-2222-3333-4444-555555555555"),
            "WLAN",
            "Simulated Wi-Fi 6 Adapter",
            state,
            connectedSsid,
            state == WifiAdapterConnectionState.Connected ? 86 : -1,
            ipv4,
            isApipa,
            savedProfiles,
            ["WLAN"]);

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private sealed class StrongBoxInt
    {
        public int Value;
    }

    private sealed class FakeWifiControlService : IWifiControlService
    {
        public bool IsProcessElevated { get; set; } = true;
        public WifiAdapterSnapshot Snapshot { get; set; } = WifiAdapterSnapshot.Empty;
        public WifiPingResult PingResult { get; set; } = new(false, -1, "不可达");

        public int EnsureRadioOnCalls { get; private set; }
        public int EnableAdapterCalls { get; private set; }
        public int SoftReconnectCalls { get; private set; }
        public int ResetAdapterCalls { get; private set; }
        public int RestartServiceCalls { get; private set; }
        public int LaunchElevatedCalls { get; private set; }

        public Func<Guid, string, WifiOperationResult>? OnEnsureRadioOn { get; set; }
        public Func<Guid, string, WifiOperationResult>? OnEnableAdapter { get; set; }
        public Func<Guid, string, string, string?, WifiOperationResult>? OnSoftReconnect { get; set; }
        public Func<Guid, string, string, string?, CancellationToken, Task<WifiOperationResult>>? SoftReconnectAsyncOverride { get; set; }
        public Func<Guid, string, WifiOperationResult>? OnResetAdapter { get; set; }
        public Func<Guid, string, WifiOperationResult>? OnRestartService { get; set; }
        public Func<int, WifiOperationResult>? OnTryLaunchElevated { get; set; }

        public WifiAdapterSnapshot QuerySnapshot(string? preferredAdapterName) => Snapshot;

        public Task<WifiPingResult> PingAsync(string targetHost, int timeoutMilliseconds, CancellationToken cancellationToken)
            => Task.FromResult(PingResult);

        public Task<WifiOperationResult> EnsureWifiRadioOnAsync(
            Guid interfaceGuid,
            string interfaceName,
            CancellationToken cancellationToken)
        {
            EnsureRadioOnCalls++;
            return Task.FromResult(OnEnsureRadioOn?.Invoke(interfaceGuid, interfaceName)
                ?? new WifiOperationResult(true, $"radio on -> {interfaceName}"));
        }

        public Task<WifiOperationResult> EnableWirelessAdapterAsync(
            Guid interfaceGuid,
            string interfaceName,
            CancellationToken cancellationToken)
        {
            EnableAdapterCalls++;
            return Task.FromResult(OnEnableAdapter?.Invoke(interfaceGuid, interfaceName)
                ?? new WifiOperationResult(true, $"enable -> {interfaceName}"));
        }

        public async Task<WifiOperationResult> SoftReconnectAsync(
            Guid interfaceGuid,
            string interfaceName,
            string targetSsid,
            string? profileName,
            CancellationToken cancellationToken)
        {
            SoftReconnectCalls++;
            if (SoftReconnectAsyncOverride is not null)
            {
                return await SoftReconnectAsyncOverride(interfaceGuid, interfaceName, targetSsid, profileName, cancellationToken);
            }

            return OnSoftReconnect?.Invoke(interfaceGuid, interfaceName, targetSsid, profileName)
                ?? new WifiOperationResult(true, $"soft reconnect -> {targetSsid}");
        }

        public Task<WifiOperationResult> ResetWirelessAdapterAsync(
            Guid interfaceGuid,
            string interfaceName,
            CancellationToken cancellationToken)
        {
            ResetAdapterCalls++;
            return Task.FromResult(OnResetAdapter?.Invoke(interfaceGuid, interfaceName)
                ?? new WifiOperationResult(true, $"reset -> {interfaceName}"));
        }

        public Task<WifiOperationResult> RestartWlanServiceAndRenewIpAsync(
            Guid interfaceGuid,
            string interfaceName,
            CancellationToken cancellationToken)
        {
            RestartServiceCalls++;
            return Task.FromResult(OnRestartService?.Invoke(interfaceGuid, interfaceName)
                ?? new WifiOperationResult(true, "restart WlanSvc"));
        }

        public WifiOperationResult TryLaunchElevatedProcess(int currentProcessId)
        {
            LaunchElevatedCalls++;
            return OnTryLaunchElevated?.Invoke(currentProcessId)
                ?? new WifiOperationResult(true, "elevated ok");
        }
    }
}
