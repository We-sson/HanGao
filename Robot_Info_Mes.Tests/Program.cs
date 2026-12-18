using System.Collections.ObjectModel;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Xml.Serialization;
using Generic_Extension;
using HanGao.RobotInfo.Modbus;
using LiveChartsCore.Kernel.Sketches;
using LiveChartsCore.SkiaSharpView.SKCharts;
using Robot_Info_Mes.Model;
using Robot_Info_Mes.ViewModel;
using RobotSimulator.Models;
using Roboto_Socket_Library;
using Roboto_Socket_Library.Model;
using static Roboto_Socket_Library.Model.Roboto_Socket_Model;

/// <summary>
/// Robot_Info_Mes 的轻量自检入口；沿用仓库现有控制台断言风格，不引入测试框架依赖。
/// </summary>
internal static class Program
{
    private static int _failures;

    [STAThread]
    private static int Main()
    {
        Check_DefaultLanguage_UsesZhCn();
        Check_AddDataAt_WritesZero();
        Check_DayReset_SameDayOfMonth();
        Check_ResetDaily_KeepsRunningState();
        Check_TwoProductsInOnePacket_KeepBothSamples();
        Check_JointOnlyPacket_StillAdvancesCycleDisplay();
        Check_WeldState_FromKukaXml();
        Check_WeldDisplaySwitch_ConfigAndGating();
        Check_ListenerStart_FailureIsReported();
        Check_ReadFailure_DoesNotTouchFile();
        Check_SimulationQuality_RestoresFromXml();
        Check_UserLog_Rollover_KeepsEntry501();
        Check_MesDateInt_ShrinksExcessDays();
        Check_TrendChart_SeriesSectionsAndAxesStayAligned();
        Check_TrendChart_YAxisAutoStepsOnWideRange();
        Check_Snapshot_RetainsRobotCycleList();
        Check_ModbusServerHost_PublishesLiveDelegateValues();
        Check_PopupMaxHeightConverter();
        RobotAxisValidationChecks.Run();
        AbbMesCommunicationChecks.RunProtocolChecks();
        AbbMesCommunicationChecks.RunXmlPersistenceChecks();
        AbbMesCommunicationChecks.RunHeadlessLoopbackAsync().GetAwaiter().GetResult();
        AbbMesCommunicationChecks.RunHeadlessEdgeChecksAsync().GetAwaiter().GetResult();
        FanucMesCommunicationChecks.RunProtocolChecks();
        FanucMesCommunicationChecks.RunHeadlessLoopbackAsync().GetAwaiter().GetResult();
        FanucMesCommunicationChecks.RunHeadlessEdgeChecksAsync().GetAwaiter().GetResult();
        KawasakiMesCommunicationChecks.RunProtocolChecks();
        KawasakiMesCommunicationChecks.RunHeadlessLoopbackAsync().GetAwaiter().GetResult();
        KawasakiMesCommunicationChecks.RunHeadlessEdgeChecksAsync().GetAwaiter().GetResult();
        SocketLifecycleChecks.RunAsync().GetAwaiter().GetResult();
        WifiReconnectChecks.RunAsync().GetAwaiter().GetResult();
        Check_MesViewport();

        Console.WriteLine(_failures == 0 ? "ALL CHECKS PASSED" : $"{_failures} CHECK(S) FAILED");
        return _failures == 0 ? 0 : 1;
    }

    private static void Check_MesViewport()
    {
        try
        {
            CycleTimingChecks.Run();
            MesViewportChecks.Run();
        }
        catch (Exception exception)
        {
            _failures++;
            Console.Error.WriteLine(exception);
        }
    }

    /// <summary>WPF 控件默认语言应为 zh-cn，且重复初始化入口幂等安全。</summary>
    private static void Check_DefaultLanguage_UsesZhCn()
    {
        Robot_Info_Mes.App.ConfigureDefaultLanguage();
        Robot_Info_Mes.App.ConfigureDefaultLanguage();

        var languageTag = new System.Windows.Controls.TextBlock().Language.IetfLanguageTag;
        Check(string.Equals(languageTag, "zh-cn", StringComparison.OrdinalIgnoreCase),
            $"WPF 默认语言应为 zh-cn，实际为 {languageTag}。");
    }

    private static void Check_AddDataAt_WritesZero()
    {
        var values = new ObservableCollection<double?>();

        values.AddDataAt(2, 0);

        Check(values.Count == 3, "AddDataAt 应补齐到索引 2。");
        Check(values[2] == 0, "AddDataAt 应写入 0 值。");
    }

    private static void Check_DayReset_SameDayOfMonth()
    {
        var model = new Mes_Robot_Info_Model
        {
            File_Update_Time = new DateTime(2026, 10, 5, 23, 0, 0),
            Robot_Work_ABCD_Number = 12,
            Work_Number_Pallets = 3,
        };
        model.Robot_Run_Time.Timer_UI = TimeSpan.FromHours(5);
        model.Robot_Work_Time.Timer_UI = TimeSpan.FromHours(4);
        model.Robot_Debug_Time.Timer_UI = TimeSpan.FromHours(2);
        model.Robot_Error_Time.Timer_UI = TimeSpan.FromHours(1);
        model.Robot_Time_Outside.Timer_UI = TimeSpan.FromSeconds(11);

        // 10 月 5 日与 11 月 5 日“几号”相同，旧实现会漏掉清空。
        model.Check_Day_Int_Time(new DateTime(2026, 11, 5, 0, 1, 0));

        Check(model.Robot_Work_ABCD_Number == 0, "跨月同日号应清零产量。");
        Check(model.Work_Number_Pallets == 0, "跨月同日号应清零栈板数。");
        Check(model.Robot_Run_Time.Timer_UI == TimeSpan.Zero, "跨月同日号应清零开机时间。");
        Check(model.Robot_Work_Time.Timer_UI == TimeSpan.Zero, "跨月同日号应清零作业时间。");
        Check(model.Robot_Debug_Time.Timer_UI == TimeSpan.Zero, "跨月同日号应清零调试时间。");
        Check(model.Robot_Error_Time.Timer_UI == TimeSpan.Zero, "跨月同日号应清零故障时间。");
        Check(model.Robot_Time_Outside.Timer_UI == TimeSpan.Zero, "跨月同日号应清零节拍外时间。");
    }

    private static void Check_ResetDaily_KeepsRunningState()
    {
        var timer = new Time_Model
        {
            Timer_UI = TimeSpan.FromHours(2),
            Time_Offset = TimeSpan.FromHours(2),
        };
        timer.Start();

        timer.ResetDaily();

        Check(timer.Timer_UI == TimeSpan.Zero, "ResetDaily 应清零显示值。");
        Check(timer.Time_Offset == TimeSpan.Zero, "ResetDaily 应清零偏移量。");
        Check(timer.Timer.IsRunning, "ResetDaily 应保持原来的运行状态。");

        Thread.Sleep(100);
        Check(timer.Timer.Elapsed > TimeSpan.Zero, "ResetDaily 后 Stopwatch 应继续计时。");
        timer.Stop();
    }

    private static void Check_TwoProductsInOnePacket_KeepBothSamples()
    {
        var model = new Mes_Robot_Info_Model
        {
            Socket_Robot_Connect_State = Socket_Robot_Connect_State_Enum.Connected,
        };

        model.Robot_Info_Data = new Robot_Mes_Info_Data_Receive
        {
            Mes_Robot_Mode = KUKA_Mode_OP_Enum.Run,
            Robot_Process_Int = Robot_Process_Int_Enum.Spot_Surround_1,
            Mes_Work_A_State = true,
            Mes_Work_C_State = true,
        };

        // 模拟两个工位在当前包之前已累计的节拍。
        model.Robot_Work_A_Cycle.Timer_UI = TimeSpan.FromSeconds(10);
        model.Robot_Work_C_Cycle.Timer_UI = TimeSpan.FromSeconds(12);

        model.Robot_Info_Data = new Robot_Mes_Info_Data_Receive
        {
            Mes_Robot_Mode = KUKA_Mode_OP_Enum.Run,
            Robot_Process_Int = Robot_Process_Int_Enum.Spot_Surround_1,
            Mes_Work_A_State = false,
            Mes_Work_C_State = false,
        };

        Check(model.Robot_Work_ABCD_Number == 2, "同一包内 AB、CD 同时完成时应计 2 件。");
        Check(model.Robot_Work_ABCD_Cycle_List.ElementAtOrDefault(1).HasValue,
            "第一件产品的节拍应写入产品序号 1。");
        Check(model.Robot_Work_ABCD_Cycle_List.ElementAtOrDefault(2).HasValue,
            "同一包内第二件产品应写入产品序号 2，而不是覆盖序号 1。");
    }

    /// <summary>只有 J1～J6 变化的报文也必须推进节拍状态机，否则界面上的生产节拍会冻结一个周期。</summary>
    private static void Check_JointOnlyPacket_StillAdvancesCycleDisplay()
    {
        var model = new Mes_Robot_Info_Model
        {
            Socket_Robot_Connect_State = Socket_Robot_Connect_State_Enum.Connected,
        };
        var snapshot = new Robot_Mes_Info_Data_Receive
        {
            Mes_Robot_Mode = KUKA_Mode_OP_Enum.Run,
            Robot_Process_Int = Robot_Process_Int_Enum.R_Side_7,
            Mes_Work_A_State = true,
        };
        model.Robot_Info_Data = snapshot;

        // 控制台测试没有 UI 帧循环，直接给 A 区计时器一个已累计偏移，模拟界面计时器已走过 10 秒。
        model.Robot_Work_A_Cycle.Time_Offset = TimeSpan.FromSeconds(10);
        var notifiedSnapshot = model.Robot_Info_Data;

        // 运动报文每帧只有 J1～J6 变化，界面字段不变，走不替换快照的低开销推进路径。
        model.Advance_Robot_Info_Data(new Robot_Mes_Info_Data_Receive(snapshot));

        Check(model.Robot_Work_AB_Cycle.Timer_UI >= TimeSpan.FromSeconds(10),
            "只有关节变化的报文没有推进合成节拍显示。");
        Check(ReferenceEquals(notifiedSnapshot, model.Robot_Info_Data),
            "低开销推进不应替换界面快照，否则每帧都会整批刷新绑定。");
    }

    /// <summary>KUKA 上报的 $OUT[1] 焊接状态应进入快照，并在复制构造时保留。</summary>
    private static void Check_WeldState_FromKukaXml()
    {
        const string xml = "<Robot_Receive Robot_Type=\"KUKA\" Vision_Model=\"Mes_Info_Data\">"
            + "<Mes_Weld_State>true</Mes_Weld_State></Robot_Receive>";
        var data = KUKA_Send_Receive_Xml.String_Xml<Robot_Mes_Info_Data_Receive>(xml);

        Check(data.Mes_Weld_State, "KUKA XML 应解析 $OUT[1] 焊接状态。");
        Check(new Robot_Mes_Info_Data_Receive(data).Mes_Weld_State, "快照复制应保留焊接状态。");
    }

    /// <summary>通信设置“焊接开关”应可自由切换、持久化保存，并门控收到机器人焊接信号时是否显示三维焊接效果。</summary>
    private static void Check_WeldDisplaySwitch_ConfigAndGating()
    {
        var serializer = new XmlSerializer(typeof(File_Int_Model));
        using var legacyXml = new StringReader("<File_Int_Model><Mes_Run_Parameters /></File_Int_Model>");
        var legacyConfig = (File_Int_Model)serializer.Deserialize(legacyXml)!;
        Check(legacyConfig.Mes_Run_Parameters.Mes_Weld_Display_Enabled,
            "旧配置缺少 Mes_Weld_Display_Enabled 时，焊接开关应默认开启以兼容既有行为。");

        legacyConfig.Mes_Run_Parameters.Mes_Weld_Display_Enabled = false;
        using var savedWriter = new StringWriter();
        serializer.Serialize(savedWriter, legacyConfig);
        using var savedReader = new StringReader(savedWriter.ToString());
        var roundTripped = (File_Int_Model)serializer.Deserialize(savedReader)!;
        Check(!roundTripped.Mes_Run_Parameters.Mes_Weld_Display_Enabled,
            "Mes_Weld_Display_Enabled=false 经 XML 序列化往返后应保持关闭。");

        var config = new File_Int_Model();
        var vm = new Robot_Info_VM(config);
        try
        {
            var simModel = vm.Simulation.Model
                ?? throw new InvalidOperationException("测试 VM 未初始化三维仿真模型。");

            Check(!vm.Communication.WeldState.IsReadOnly && vm.Communication.WeldState.IsInteractive,
                "通信设置中的焊接开关应支持手动交互切换，不应设为只读。");
            Check(vm.Communication.WeldState.IsChecked,
                "默认情况下通信设置中的焊接开关应为开启。");

            var weldOnFrame = new Robot_Mes_Info_Data_Receive
            {
                Mes_Robot_Mode = KUKA_Mode_OP_Enum.Run,
                Robot_Process_Int = Robot_Process_Int_Enum.R_Side_7,
                Mes_Weld_State = true,
            };
            vm.Production.SetRobotInfoData(weldOnFrame);
            Check(simModel.WeldActive && simModel.Options.ShowWeldBeam && simModel.Options.IsWelding,
                "焊接开关开启且收到机器人焊接信号为 true 时，三维焊接光与焊接态应同步开启。");

            vm.Communication.WeldState.IsChecked = false;
            Check(!config.Mes_Run_Parameters.Mes_Weld_Display_Enabled,
                "手动关闭焊接开关应写入 Mes_Run_Parameters.Mes_Weld_Display_Enabled。");
            Check(!simModel.WeldActive && !simModel.Options.ShowWeldBeam && !simModel.Options.IsWelding,
                "手动关闭焊接开关后，三维焊接光与焊接态应立即关闭。");

            // 关闭期间继续收到机器人出光信号，不应强制改写焊接开关状态，也不应点亮三维焊接效果。
            vm.Production.SetRobotInfoData(new Robot_Mes_Info_Data_Receive(weldOnFrame));
            Check(!vm.Communication.WeldState.IsChecked && !config.Mes_Run_Parameters.Mes_Weld_Display_Enabled,
                "机器人上报焊接信号时，不应强制覆盖已关闭的焊接开关。");
            Check(!simModel.WeldActive && !simModel.Options.ShowWeldBeam && !simModel.Options.IsWelding,
                "焊接开关关闭期间收到机器人焊接信号，三维焊接显示仍应保持关闭。");
            Check(vm.Production.Mes_Robot_Info_Model_Data.Robot_Info_Data.Mes_Weld_State,
                "关闭焊接显示开关时，原始快照仍应保留机器人真实上报的 Mes_Weld_State。");

            // 在线重新开启焊接开关时，应立即按当前在线机器人信号恢复三维焊接效果。
            vm.Communication.WeldState.IsChecked = true;
            Check(simModel.WeldActive && simModel.Options.ShowWeldBeam && simModel.Options.IsWelding,
                "在线重新开启焊接开关时，应立即按当前机器人焊接信号恢复三维焊接显示。");

            // 机器人停止出光时，仅关闭三维焊接显示，不应强制关闭上位机的焊接开关配置。
            vm.Production.SetRobotInfoData(new Robot_Mes_Info_Data_Receive(weldOnFrame)
            {
                Mes_Weld_State = false,
            });
            Check(vm.Communication.WeldState.IsChecked && config.Mes_Run_Parameters.Mes_Weld_Display_Enabled,
                "机器人停止焊接信号时，不应强制关闭上位机焊接开关配置。");
            Check(!simModel.WeldActive && !simModel.Options.ShowWeldBeam && !simModel.Options.IsWelding,
                "机器人停止焊接信号后，三维焊接显示应关闭。");

            // 断线后焊接开关仍保持用户配置且可自由切换，离线开启不会误点亮三维焊接效果。
            vm.Production.DisconnectAllSenders();
            Check(vm.Communication.WeldState.IsChecked, "断线后焊接开关配置应保持为开启。");
            vm.Communication.WeldState.IsChecked = false;
            Check(!vm.Communication.WeldState.IsChecked && !simModel.WeldActive,
                "离线状态下手动关闭焊接开关应正常生效。");
            vm.Communication.WeldState.IsChecked = true;
            Check(vm.Communication.WeldState.IsChecked && !simModel.WeldActive,
                "离线状态下重新开启焊接开关不应在未收到在线信号时误点亮三维焊接效果。");
        }
        finally
        {
            vm.Production.Stop();
            vm.Communication.Stop();
            vm.ServerKanban.Stop();
            vm.Simulation.Detach();
        }

        // 启动前配置已关闭焊接开关时，初始化后即应抑制默认三维焊接显示。
        var disabledStartConfig = new File_Int_Model();
        disabledStartConfig.Mes_Run_Parameters.Mes_Weld_Display_Enabled = false;
        var disabledVm = new Robot_Info_VM(disabledStartConfig);
        try
        {
            var disabledSim = disabledVm.Simulation.Model
                ?? throw new InvalidOperationException("关闭初始配置的测试 VM 未初始化三维仿真模型。");
            Check(!disabledVm.Communication.WeldState.IsChecked && !disabledSim.WeldActive,
                "配置保存为关闭焊接开关时，启动初始化后焊接开关与三维焊接有效态均应为 false。");
        }
        finally
        {
            disabledVm.Production.Stop();
            disabledVm.Communication.Stop();
            disabledVm.ServerKanban.Stop();
            disabledVm.Simulation.Detach();
        }
    }

    /// <summary>
    /// 只读校验：正常配置读取不应触发回退日志。
    /// 损坏文件的改名行为只能在人工验证，这里不触碰 ProgramData 下的真实文件。
    /// </summary>
    private static void Check_ReadFailure_DoesNotTouchFile()
    {
        string? error = null;
        File_Int_Model config =
            File_Xml_Model.Read_Xml_File_Or_Default<File_Int_Model>(message => error = message);

        Check(error is null, "正常配置文件读取不应报错：" + error);
        Check(config is not null, "正常配置应返回实例。");
    }

    private static void Check_SimulationQuality_RestoresFromXml()
    {
        var serializer = new XmlSerializer(typeof(File_Int_Model));
        using var previousXml = new StringReader("<File_Int_Model><Mes_Digital_Simulation /></File_Int_Model>");
        var config = (File_Int_Model)serializer.Deserialize(previousXml)!;
        Check(config.Mes_Digital_Simulation.Render_Quality == RenderQuality.High,
            "配置缺少画质时，应使用高清档。");
        Check(config.Mes_Digital_Simulation.Show_Weld_Trail,
            "配置缺少焊接痕迹开关时，应默认开启。");
        var firstTool = Enum.GetValues<ToolKind>()[0];
        Check(config.Mes_Digital_Simulation.Tool_Model == firstTool,
            "配置缺少 Tool 型号时，应默认第一项。");

        foreach (var invalidXml in new[]
        {
            "<File_Int_Model><Mes_Digital_Simulation><Tool_Model></Tool_Model></Mes_Digital_Simulation></File_Int_Model>",
            "<File_Int_Model><Mes_Digital_Simulation><Tool_Model>UnknownToolName</Tool_Model></Mes_Digital_Simulation></File_Int_Model>",
            "<File_Int_Model><Mes_Digital_Simulation><Tool_Model>999</Tool_Model></Mes_Digital_Simulation></File_Int_Model>",
        })
        {
            using var reader = new StringReader(invalidXml);
            var fallbackConfig = (File_Int_Model)serializer.Deserialize(reader)!;
            Check(fallbackConfig.Mes_Digital_Simulation.Tool_Model == firstTool,
                $"无效或空白的 Tool_Model XML 未回退到第一项：{invalidXml}");
        }

        config.Mes_Digital_Simulation.Render_Quality = RenderQuality.Balanced;
        config.Mes_Digital_Simulation.Show_Weld_Trail = false;
        foreach (var (tool, expectedName) in new[]
        {
            (ToolKind.RSideOldLaserHead, "R边工装旧激光头"),
            (ToolKind.RSideNewLaserHead, "R边工装新激光头"),
            (ToolKind.SurroundNewLaserHead, "围边工装新激光头"),
            (ToolKind.SurroundOldLaserHead, "围边工装旧激光头"),
            (ToolKind.LaserCuttingHead, "激光切割头"),
        })
        {
            Check(RobotSimulator.Controls.EnumDescriptionConverter.GetDescription(tool) == expectedName,
                $"ToolKind.{tool} 显示名称应为 {expectedName}。");
            config.Mes_Digital_Simulation.Tool_Model = tool;
            using var saved = new StringWriter();
            serializer.Serialize(saved, config);
            using var savedXml = new StringReader(saved.ToString());
            var restored = (File_Int_Model)serializer.Deserialize(savedXml)!;
            Check(restored.Mes_Digital_Simulation.Render_Quality == RenderQuality.Balanced,
                "重新读取 MES 配置时，应恢复已保存的均衡档。");
            Check(!restored.Mes_Digital_Simulation.Show_Weld_Trail,
                "重新读取 MES 配置时，应恢复已保存的焊接痕迹开关状态。");
            Check(restored.Mes_Digital_Simulation.Tool_Model == tool,
                $"重新读取 MES 配置时，应恢复已保存的 Tool 型号 {tool}。");
        }

        Check(RobotSimulator.Controls.EnumDescriptionConverter.GetDescription(RenderQuality.Realistic)
              == "写实机械（PBR 材质/阴影）",
            "RenderQuality.Realistic 中文描述不符合预期。");
        config.Mes_Digital_Simulation.Render_Quality = RenderQuality.Realistic;
        using (var realisticSaved = new StringWriter())
        {
            serializer.Serialize(realisticSaved, config);
            using var realisticXml = new StringReader(realisticSaved.ToString());
            var restoredRealistic = (File_Int_Model)serializer.Deserialize(realisticXml)!;
            Check(restoredRealistic.Mes_Digital_Simulation.Render_Quality == RenderQuality.Realistic,
                "重新读取 MES 配置时，应恢复已保存的写实机械档。");
        }

        Check(config.Mes_Digital_Simulation.Work_Offset_X == 0
              && config.Mes_Digital_Simulation.Work_Offset_Y == 0
              && config.Mes_Digital_Simulation.Work_Offset_Z == 0
              && config.Mes_Digital_Simulation.Work_Offset_A == 0
              && config.Mes_Digital_Simulation.Work_Offset_B == 0
              && config.Mes_Digital_Simulation.Work_Offset_C == 0,
            "配置缺少工装偏移时，默认应全部为 0。");

        foreach (var (work, expectedName) in new[]
        {
            (WorkKind.RSideWelding, "R边焊接工装"),
            (WorkKind.DoubleSpotWelding, "双点焊工装"),
            (WorkKind.LaserCutting, "激光切割工装"),
            (WorkKind.SurroundWelding, "围边焊接工装"),
            (WorkKind.PanelWelding, "面板焊接工装"),
        })
        {
            Check(RobotSimulator.Controls.EnumDescriptionConverter.GetDescription(work) == expectedName,
                $"WorkKind.{work} 显示名称应为 {expectedName}。");
            config.Mes_Digital_Simulation.Work_Model = work;
            config.Mes_Digital_Simulation.Work_Offset_X = 150.5;
            config.Mes_Digital_Simulation.Work_Offset_Y = -80.25;
            config.Mes_Digital_Simulation.Work_Offset_Z = 42.0;
            config.Mes_Digital_Simulation.Work_Offset_A = 12.5;
            config.Mes_Digital_Simulation.Work_Offset_B = -4.0;
            config.Mes_Digital_Simulation.Work_Offset_C = 3.2;
            config.Mes_Digital_Simulation.Work_Offset_X = double.NaN;
            config.Mes_Digital_Simulation.Work_Offset_A = double.PositiveInfinity;
            using var saved = new StringWriter();
            serializer.Serialize(saved, config);
            using var savedXml = new StringReader(saved.ToString());
            var restored = (File_Int_Model)serializer.Deserialize(savedXml)!;
            Check(restored.Mes_Digital_Simulation.Work_Model == work,
                $"重新读取 MES 配置时，应恢复已保存的工装型号 {work}。");
            Check(restored.Mes_Digital_Simulation.Work_Offset_X == 150.5
                  && restored.Mes_Digital_Simulation.Work_Offset_Y == -80.25
                  && restored.Mes_Digital_Simulation.Work_Offset_Z == 42.0
                  && restored.Mes_Digital_Simulation.Work_Offset_A == 12.5
                  && restored.Mes_Digital_Simulation.Work_Offset_B == -4.0
                  && restored.Mes_Digital_Simulation.Work_Offset_C == 3.2,
                $"重新读取 MES 配置时，应完整恢复工装偏移参数（工装 {work}）。");
        }

        // 验证迁移至 MES 宿主的 DigitalSimulationConfiguration 与 Digital_Simulation 运行行为。
        var simConfig = new DigitalSimulationConfiguration { Robot_Model = RobotModelKind.KR_10_R1440_2 };
        simConfig.Tool_Model = (ToolKind)999;
        Check(simConfig.Tool_Model == ModelCatalog.FirstTool,
            "DigitalSimulationConfiguration 写入未定义 Tool 枚举时未回退到第一项。");

        var simulation = new Digital_Simulation(simConfig);
        simulation.SetJoints([1, 2, 3, 4, 5, 6]);
        Check(simulation.Joints.SequenceEqual(new double[] { 1, 2, 3, 4, 5, 6 }),
            "Digital_Simulation.SetJoints 没有保存 J1～J6。");
        simulation.SetJoints([double.NaN, 2, 3, 4, 5, 6]);
        simulation.Joints = [1, 2, 3, double.PositiveInfinity, 5, 6];
        simulation.Joints = [1, 2, 3, 4, 5];
        Check(simulation.Joints.SequenceEqual(new double[] { 1, 2, 3, 4, 5, 6 }),
            "异常或不完整六轴帧覆盖了 Digital_Simulation 的有效模型角度。");
        simulation.ResetJointsToHome();
        Check(simulation.Joints.SequenceEqual(new double[] { 0, -90, 90, 0, 0, 0 }),
            "Digital_Simulation.ResetJointsToHome 没有回到内置初始角。");
    }

    private static void Check_ListenerStart_FailureIsReported()
    {
        var occupied = new TcpListener(IPAddress.Loopback, 0);
        occupied.Start();
        try
        {
            int port = ((IPEndPoint)occupied.LocalEndpoint).Port;
            var listener = new Socket_Receive(IPAddress.Loopback.ToString(), port.ToString());

            Check(!listener.ServerStarted, "端口被占用时 ServerStarted 应为 false。");
            Check(!string.IsNullOrWhiteSpace(listener.ServerStartError), "端口被占用时应记录启动失败原因。");
        }
        finally
        {
            occupied.Stop();
        }
    }

    /// <summary>日志达到 500 条回卷清空后应保留第 501 条记录，且读取序号本身不产生副作用。</summary>
    private static void Check_UserLog_Rollover_KeepsEntry501()
    {
        var log = new User_Log_Models();
        int initialNumber = log.User_Log_Number;
        Check(initialNumber == 0 && log.User_Log_Number == 0,
            "读取 User_Log_Number 不应改变当前序号。");

        for (int i = 0; i < 500; i++)
        {
            log.User_Log = $"msg-{i}";
        }
        Check(log.User_Log_Number == 500, "连续写入 500 条日志后序号应为 500。");

        log.User_Log = "entry-501";
        Check(log.User_Log_Number == 1, "第 501 条日志写入触发回卷后序号应推进为 1。");
        string rendered = log.User_Log;
        Check(rendered.Contains("000 | ") && rendered.Contains("entry-501"),
            "满 500 条回卷后应保留第 501 条新日志，而不是在 getter 中直接清空。");
    }

    /// <summary>当月天数少于已有月度槽位时，Mes_Date_Int 应一次性裁剪全部多余尾部元素。</summary>
    private static void Check_MesDateInt_ShrinksExcessDays()
    {
        var series = new Work_Factor_Seried_Model();
        for (int i = 0; i < 35; i++)
        {
            series.Robot_Work_ABCD_Number_List.Add(i);
            series.Work_Availability_Factor_List.Add(i);
            series.Work_Performance_Factor_List.Add(i);
            series.Robot_Work_Time_List.Add(i);
            series.Robot_Work_ABCD_Cycle_Mean_List.Add(i);
        }

        DateTime now = DateTime.Now;
        int expectedDays = DateTime.DaysInMonth(now.Year, now.Month);
        series.Mes_Date_Int();

        Check(series.Robot_Work_ABCD_Number_List.Count == expectedDays,
            $"Mes_Date_Int 应将月度产量集合裁剪为当月 {expectedDays} 天。");
        Check(series.Work_Availability_Factor_List.Count == expectedDays
            && series.Work_Performance_Factor_List.Count == expectedDays
            && series.Robot_Work_Time_List.Count == expectedDays
            && series.Robot_Work_ABCD_Cycle_Mean_List.Count == expectedDays,
            "Mes_Date_Int 应将其余月度趋势集合一并裁剪到当月天数。");
    }

    /// <summary>切换六个趋势指标时，曲线、参考线及可见 X/Y 轴索引必须保持一致且具备有效数据范围。</summary>
    private static void Check_TrendChart_SeriesSectionsAndAxesStayAligned()
    {
        var model = new Work_Factor_Seried_Model();
        model.Mes_Date_Int();
        model.ApplyStandardTargets(60, 90, 200, 30, 8);

        model.Work_Availability_Factor_List[0] = 40;
        model.Work_Availability_Factor_List[1] = 85;
        model.Work_Performance_Factor_List[0] = 110;
        model.Work_Performance_Factor_List[1] = 113;
        model.Robot_Work_ABCD_Number_List[0] = 120;
        model.Robot_Work_ABCD_Number_List[1] = 150;
        model.Robot_Work_ABCD_Cycle_Mean_List[0] = 25;
        model.Robot_Work_ABCD_Cycle_Mean_List[1] = 28;
        model.Robot_Work_Time_List[0] = 4.5;
        model.Robot_Work_Time_List[1] = 6.2;
        model.Robot_Robot_Time_Outside_List.Add(12);
        model.Robot_Robot_Time_Outside_List.Add(18);
        model.SetTimeOutsideMean(15);

        (int Index, int ScalesXAt, int ScalesYAt, string YAxisName)[] expectations =
        [
            (1, 0, 0, "达成率"),
            (2, 0, 1, "生产数量"),
            (3, 0, 2, "平均节拍"),
            (4, 0, 3, "作业时间"),
            (5, 1, 4, "节拍外时间"),
            (0, 0, 0, "达成率"),
        ];

        foreach (var (index, expectedX, expectedY, expectedYAxisName) in expectations)
        {
            var series = (ICartesianSeries)model.Mes_Data_View_List_Series[index];
            var section = model.Mes_Data_View_List_Sections[index];
            Check(series.ScalesYAt == expectedY && section.ScalesYAt == expectedY,
                $"指标 {index} 的曲线或参考线 Y 轴索引未对齐到 {expectedY}。");
            Check(series.ScalesXAt == expectedX && section.ScalesXAt == expectedX,
                $"指标 {index} 的曲线或参考线 X 轴索引未对齐到 {expectedX}。");

            model.Mes_Data_View_Selected_Index = index;

            for (int i = 0; i < model.Mes_Data_View_List_Series.Count; i++)
            {
                Check(model.Mes_Data_View_List_Series[i].IsVisible == (i == index),
                    $"切换到指标 {index} 后曲线 {i} 可见性错误。");
            }

            for (int i = 0; i < model.Mes_Data_View_List_Sections.Count; i++)
            {
                Check(model.Mes_Data_View_List_Sections[i].IsVisible == (i == index),
                    $"切换到指标 {index} 后参考线 {i} 可见性错误。");
            }

            for (int i = 0; i < model.YAxes.Count; i++)
            {
                Check(model.YAxes[i].IsVisible == (i == expectedY),
                    $"切换到指标 {index} 后 Y 轴 {i} 可见性错误。");
            }

            for (int i = 0; i < model.XAxes.Count; i++)
            {
                Check(model.XAxes[i].IsVisible == (i == expectedX),
                    $"切换到指标 {index} 后 X 轴 {i} 可见性错误。");
            }

            Check(model.YAxes[expectedY].Name == expectedYAxisName,
                $"指标 {index} 应显示 Y 轴 {expectedYAxisName}，实际为 {model.YAxes[expectedY].Name}。");

            var chart = new SKCartesianChart
            {
                Width = 1200,
                Height = 300,
                Series = model.Mes_Data_View_List_Series,
                Sections = model.Mes_Data_View_List_Sections,
                XAxes = model.XAxes,
                YAxes = model.YAxes,
            };
            using var image = chart.GetImage();
            Check(image is not null, $"指标 {index} 离屏渲染图表失败。");

            var yBounds = model.YAxes[expectedY].DataBounds;
            var xBounds = model.XAxes[expectedX].DataBounds;
            Check(double.IsFinite(yBounds.Min) && double.IsFinite(yBounds.Max) && yBounds.Min <= yBounds.Max,
                $"指标 {index} 的 Y 轴数据范围无效：[{yBounds.Min}, {yBounds.Max}]。");
            Check(double.IsFinite(xBounds.Min) && double.IsFinite(xBounds.Max) && xBounds.Min <= xBounds.Max,
                $"指标 {index} 的 X 轴数据范围无效：[{xBounds.Min}, {xBounds.Max}]。");
        }
    }

    /// <summary>高低差很大的样本下 Y 轴应随画布高度自动放大刻度步长、无浮点尾数噪声且真实标签像素无重叠，小跨度仍保留最小步长下限。</summary>
    private static void Check_TrendChart_YAxisAutoStepsOnWideRange()
    {
        static Work_Factor_Seried_Model CreateBaseModel()
        {
            var m = new Work_Factor_Seried_Model();
            m.Mes_Date_Int();
            m.ApplyStandardTargets(60, 90, 200, 30, 8);
            return m;
        }

        static Work_Factor_Seried_Model CreateWideTimeOutsideModel(double? overridePeak53 = null)
        {
            var m = CreateBaseModel();
            int[] spikeIndices = [5, 8, 9, 19, 27, 45, 49, 53, 65, 72, 76, 82, 89, 98, 100, 108, 109, 112, 116, 130];
            double[] spikeValues = [136, 103, 117, 85, 48, 117, 48, 292, 72, 118, 118, 63, 45, 73, 122, 97, 105, 72, 72, 136];
            for (int i = 0; i < 144; i++)
            {
                int spikePos = Array.IndexOf(spikeIndices, i);
                double value = spikePos >= 0 ? spikeValues[spikePos] : (i * 7 % 15) + 1;
                m.Robot_Robot_Time_Outside_List.Add(value);
            }

            if (overridePeak53 is { } peak)
            {
                m.Robot_Robot_Time_Outside_List[53] = peak;
            }

            m.SetTimeOutsideMean(22);
            return m;
        }

        var checkModel = CreateBaseModel();
        foreach (var yAxis in checkModel.YAxes.OfType<LiveChartsCore.SkiaSharpView.Axis>())
        {
            Check(!yAxis.ForceStepToMin && yAxis.MinStep > 0,
                $"Y 轴 {yAxis.Name} 应启用自适应步长并保留 MinStep 下限（ForceStepToMin={yAxis.ForceStepToMin}, MinStep={yAxis.MinStep}）。");
        }

        static FieldInfo ResolveActiveSeparatorsField(Type axisType)
        {
            for (Type? current = axisType; current is not null; current = current.BaseType)
            {
                if (current.GetField("activeSeparators", BindingFlags.Instance | BindingFlags.NonPublic) is { } field)
                {
                    return field;
                }
            }

            throw new InvalidOperationException($"未在类型 {axisType.FullName} 及其基类上找到 activeSeparators 字段。");
        }

        static (double Step, List<(double Value, string Text)> Labels) RenderAndCollectLabels(
            Work_Factor_Seried_Model chartModel,
            int seriesIndex,
            int yAxisIndex,
            int width,
            int height,
            string? savePngPath = null)
        {
            chartModel.Mes_Data_View_Selected_Index = seriesIndex;
            var yAxis = (LiveChartsCore.SkiaSharpView.Axis)chartModel.YAxes[yAxisIndex];

            var chart = new SKCartesianChart
            {
                Width = width,
                Height = height,
                Series = chartModel.Mes_Data_View_List_Series,
                Sections = chartModel.Mes_Data_View_List_Sections,
                XAxes = chartModel.XAxes,
                YAxes = chartModel.YAxes,
            };
            using var image = chart.GetImage();
            Check(image is not null, $"指标 {seriesIndex} ({width}×{height}) 离屏渲染失败。");
            if (!string.IsNullOrEmpty(savePngPath))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(savePngPath)!);
                using var encoded = image!.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
                using var stream = File.Create(savePngPath);
                encoded.SaveTo(stream);
            }

            var activeSeparatorsField = ResolveActiveSeparatorsField(yAxis.GetType());
            var separatorsByChart = (Dictionary<LiveChartsCore.Chart, Dictionary<string, LiveChartsCore.Kernel.Helpers.AxisVisualSeprator>>)
                activeSeparatorsField.GetValue(yAxis)!;
            var getCoreChartMethod = Enumerable
                .Range(0, 8)
                .Select((_, depth) =>
                {
                    Type? t = chart.GetType();
                    for (int d = 0; d < depth && t is not null; d++) t = t.BaseType;
                    return t?.GetMethod("GetCoreChart", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                })
                .First(m => m is not null)!;
            var coreChart = (LiveChartsCore.Chart)getCoreChartMethod.Invoke(chart, null)!;
            Check(separatorsByChart.TryGetValue(coreChart, out var activeMap),
                $"指标 {seriesIndex} ({width}×{height}) 未在 Y 轴 activeSeparators 中找到对应图表实例。");

            var rendered = activeMap!.Values
                .Where(sep => sep.Label is { } label && !label.RemoveOnCompleted && label.Opacity > 0.5f && sep.Value >= 0)
                .OrderBy(sep => sep.Value)
                .ToList();
            Check(rendered.Count >= 2,
                $"指标 {seriesIndex} ({width}×{height}) 有效非负 Y 轴刻度不足 2 个，实际 {rendered.Count} 个。");

            var byY = rendered.OrderBy(sep => sep.Label!.Y).ToList();
            for (int i = 1; i < byY.Count; i++)
            {
                var prev = byY[i - 1].Label!;
                var curr = byY[i].Label!;
                float gap = curr.Y - prev.Y;
                Check(gap >= curr.TextSize,
                    $"指标 {seriesIndex} ({width}×{height}) Y 轴标签像素重叠：'{prev.Text}'(Y={prev.Y:F1}) 与 '{curr.Text}'(Y={curr.Y:F1}) 间距 {gap:F1} < TextSize {curr.TextSize:F1}。");
            }

            double step = rendered[1].Value - rendered[0].Value;
            var labels = rendered
                .Select(sep => (sep.Value, sep.Label!.Text ?? string.Empty))
                .ToList();
            return (step, labels);
        }

        // 1. 贴近现场截图的高低差数据（144 个样本，常规 1~15 秒，穿插 72/118/136/292 秒尖峰，均值 22 秒）。
        string smokeDir = Path.Combine(AppContext.BaseDirectory, "mes-smoke");
        var (step460, labels460) = RenderAndCollectLabels(
            CreateWideTimeOutsideModel(), 5, 4, 1200, 460,
            Path.Combine(smokeDir, "trend-time-outside-460.png"));
        Check(step460 >= 20 && labels460.Count >= 3 && labels460.Count <= 20,
            $"292 秒尖峰在 1200×460 下节拍外 Y 轴步长应 >= 20 且刻度数 3~20，实际步长 {step460}、共 {labels460.Count} 个：{string.Join(", ", labels460.Select(l => l.Text))}。");
        Check(labels460.All(l => l.Text.EndsWith(" 秒", StringComparison.Ordinal) && !l.Text.Contains("0000", StringComparison.Ordinal)),
            $"292 秒尖峰在 1200×460 下节拍外 Y 轴标签格式异常：{string.Join(", ", labels460.Select(l => l.Text))}。");

        var (step280, labels280) = RenderAndCollectLabels(
            CreateWideTimeOutsideModel(), 5, 4, 1200, 280,
            Path.Combine(smokeDir, "trend-time-outside-280.png"));
        Check(step280 >= 50 && labels280.Count >= 3 && labels280.Count <= 10,
            $"292 秒尖峰在 1200×280 下节拍外 Y 轴步长应 >= 50 且刻度数 3~10，实际步长 {step280}、共 {labels280.Count} 个：{string.Join(", ", labels280.Select(l => l.Text))}。");
        Check(labels280.All(l => l.Text.EndsWith(" 秒", StringComparison.Ordinal) && !l.Text.Contains("0000", StringComparison.Ordinal)),
            $"292 秒尖峰在 1200×280 下节拍外 Y 轴标签格式异常：{string.Join(", ", labels280.Select(l => l.Text))}。");

        // 2. 极端异常峰值场景（3600 秒）与小跨度场景（1~14 秒，应保持 5 的整数倍刻度，不出小数）。
        var (step3600, labels3600) = RenderAndCollectLabels(CreateWideTimeOutsideModel(3600), 5, 4, 1200, 280);
        Check(step3600 >= 500 && labels3600.Count >= 3 && labels3600.Count <= 12,
            $"3600 秒极端峰值在 1200×280 下节拍外 Y 轴步长应 >= 500 且刻度数 3~12，实际步长 {step3600}、共 {labels3600.Count} 个：{string.Join(", ", labels3600.Select(l => l.Text))}。");
        Check(labels3600.All(l => l.Text.EndsWith(" 秒", StringComparison.Ordinal) && !l.Text.Contains("0000", StringComparison.Ordinal)),
            $"3600 秒极端峰值下 Y 轴标签格式异常：{string.Join(", ", labels3600.Select(l => l.Text))}。");

        var smallModel = CreateBaseModel();
        for (int i = 0; i < 20; i++)
        {
            smallModel.Robot_Robot_Time_Outside_List.Add((i % 14) + 1);
        }
        smallModel.SetTimeOutsideMean(7);
        var (smallStep, smallLabels) = RenderAndCollectLabels(smallModel, 5, 4, 1200, 460);
        Check(Math.Abs(smallStep - 5) < 1e-6 && smallLabels.Count >= 3 && smallLabels.Count <= 10,
            $"小跨度（1~14 秒）节拍外 Y 轴步长应为 5 且刻度数 3~10，实际步长 {smallStep}、共 {smallLabels.Count} 个：{string.Join(", ", smallLabels.Select(l => l.Text))}。");
        foreach (var (tickValue, text) in smallLabels)
        {
            Check(text.EndsWith(" 秒", StringComparison.Ordinal), $"小跨度 Y 轴标签缺少单位：{text}");
            Check(Math.Abs(tickValue % 5) < 1e-6,
                $"小跨度（1~14 秒）节拍外 Y 轴刻度应保持 MinStep=5 的整数倍，实际出现：{tickValue} ({text})。");
        }

        // 3. 生产数量（1500 峰值）与作业时间（22.5 小时峰值）在 1200×280 下也不应过密。
        var qtyModel = CreateBaseModel();
        qtyModel.Robot_Work_ABCD_Number_List[0] = 120;
        qtyModel.Robot_Work_ABCD_Number_List[1] = 1500;
        var (qtyStep, qtyLabels) = RenderAndCollectLabels(qtyModel, 2, 1, 1200, 280);
        Check(qtyStep >= 100 && qtyLabels.Count >= 3 && qtyLabels.Count <= 12,
            $"生产数量（1500 峰值）在 1200×280 下 Y 轴步长应 >= 100 且刻度数 3~12，实际步长 {qtyStep}、共 {qtyLabels.Count} 个：{string.Join(", ", qtyLabels.Select(l => l.Text))}。");

        var hourModel = CreateBaseModel();
        hourModel.Robot_Work_Time_List[0] = 4.5;
        hourModel.Robot_Work_Time_List[1] = 22.5;
        var (hourStep, hourLabels) = RenderAndCollectLabels(hourModel, 4, 3, 1200, 280);
        Check(hourStep >= 2.0 && hourLabels.Count >= 3 && hourLabels.Count <= 12,
            $"作业时间（22.5 小时峰值）在 1200×280 下 Y 轴步长应 >= 2.0 且刻度数 3~12，实际步长 {hourStep}、共 {hourLabels.Count} 个：{string.Join(", ", hourLabels.Select(l => l.Text))}。");

        Console.WriteLine("PASS: trend chart Y-axes adapt step size on wide ranges while preserving MinStep on small ranges");
    }

    /// <summary>Client 上报快照应携带机器人逐件节拍样本，而不是空的 Work_Factor_Seried 集合。</summary>
    private static void Check_Snapshot_RetainsRobotCycleList()
    {
        var vm = new Robot_Info_VM(new File_Int_Model());
        try
        {
            vm.Production.Mes_Robot_Info_Model_Data.File_Update_Time = DateTime.Now;
            vm.Production.Mes_Robot_Info_Model_Data.Robot_Work_ABCD_Cycle_List.AddDataAt(1, 18.5);
            var snapshot = vm.Production.CreateKanbanSnapshot();
            Check(snapshot.Mes_Server_Date.Robot_Work_ABCD_Cycle_List.ElementAtOrDefault(1) == 18.5,
                "CreateKanbanSnapshot 应复制设备模型中的逐件节拍样本列表。");
        }
        finally
        {
            vm.Simulation.Detach();
        }
    }

    /// <summary>Modbus TCP 托管宿主应通过实时读取委托刷新各内置寄存器值文本。</summary>
    private static void Check_ModbusServerHost_PublishesLiveDelegateValues()
    {
        var probe = new TcpListener(IPAddress.Any, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        var config = RobotInfoModbusConfiguration.CreateDefault();
        config.Port = port;

        uint production = 321;
        ushort status = 1;
        var host = new RobotInfoModbusServerHost(() => new RobotInfoModbusRegisterData
        {
            DailyProduction = production,
            StatusCode = status,
        });

        try
        {
            host.StartAsync(config).GetAwaiter().GetResult();
            var statusPoint = config.RegisterPoints.First(p => p.Order == 4);
            var productionPoint = config.RegisterPoints.First(p => p.Order == 5);
            Check(statusPoint.CurrentValueText == "1", "Modbus 启动首帧应发布实时状态值。");
            Check(productionPoint.CurrentValueText == "321", "Modbus 启动首帧应发布实时当天产量。");

            production = 654;
            status = 0;
            host.PublishNow();
            Check(statusPoint.CurrentValueText == "0", "PublishNow 应刷新实时状态值。");
            Check(productionPoint.CurrentValueText == "654", "PublishNow 应刷新实时当天产量。");
        }
        finally
        {
            host.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    /// <summary>弹层最大高度转换器应保留底部留白、钳制最小高度，并在无效输入时退回无限制。</summary>
    private static void Check_PopupMaxHeightConverter()
    {
        var converter = new Robot_Info_Mes.View.PopupMaxHeightConverter();
        var culture = System.Globalization.CultureInfo.InvariantCulture;

        double normal = (double)converter.Convert(758.0, typeof(double), null!, culture);
        Check(Math.Abs(normal - 746.0) < 1e-6,
            $"工作区高度 758 时弹层 MaxHeight 应为 746，实际为 {normal}。");

        double clamped = (double)converter.Convert(200.0, typeof(double), null!, culture);
        Check(Math.Abs(clamped - 320.0) < 1e-6,
            $"工作区高度 200 时弹层 MaxHeight 应钳制到 320，实际为 {clamped}。");

        foreach (object? invalid in new object?[] { 0.0, double.NaN, null })
        {
            double fallback = (double)converter.Convert(invalid!, typeof(double), null!, culture);
            Check(double.IsPositiveInfinity(fallback),
                $"无效工作区高度 {invalid ?? "null"} 应返回 PositiveInfinity，实际为 {fallback}。");
        }
    }

    private static void Check(bool condition, string message)
    {
        if (condition)
        {
            return;
        }

        _failures++;
        Console.WriteLine("FAIL: " + message);
    }
}
