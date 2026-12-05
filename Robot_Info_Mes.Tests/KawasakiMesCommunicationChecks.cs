using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using Macad.Occt;
using Robot_Info_Mes.Model;
using Robot_Info_Mes.MotionClient;
using Robot_Info_Mes.ViewModel;
using RobotSimulator.Controls;
using RobotSimulator.Models;
using RobotSimulator.ViewModels;
using Roboto_Socket_Library;
using Roboto_Socket_Library.Model;
using static Roboto_Socket_Library.Model.Roboto_Socket_Model;

/// <summary>验证川崎分号分隔 ASCII 协议编解码、向下兼容、双段 TCP_SEND 拆包/粘包、焊接开关、六轴跟随与节拍状态机。</summary>
internal static class KawasakiMesCommunicationChecks
{
    public static void RunProtocolChecks()
    {
        // 1. 历史 8 字段川崎报文（无焊接状态与六轴），确保对旧现场 AS 程序 100% 向下兼容。
        byte[] legacyFrame = KawasakiMesFrameCodec.BuildMesInfoFrame(
            mode: "T1", programName: "Main", processName: "Panel_Welding_1",
            workB: true, weldState: null, joints: null);
        var legacyProto = new Robot_Socket_Protocol(Socket_Robot_Protocols_Enum.川崎, legacyFrame);
        Check(legacyProto.Vision_Model == Vision_Model_Enum.Mes_Info_Data, "旧版川崎帧功能码识别失败。");
        var legacyDto = legacyProto.Socket_Receive_Get_Date<Robot_Mes_Info_Data_Receive>()!;
        Check(legacyDto.Robot_Type == Robot_Type_Enum.Kawasaki
            && legacyDto.Mes_Robot_Mode == KUKA_Mode_OP_Enum.T1
            && legacyDto.Mes_Programs_Name == "Main"
            && !legacyDto.Mes_Work_A_State
            && legacyDto.Mes_Work_B_State
            && !legacyDto.Mes_Work_C_State
            && !legacyDto.Mes_Work_D_State
            && legacyDto.Robot_Process_Int == Robot_Process_Int_Enum.Panel_Welding_1
            && !legacyDto.Mes_Weld_State
            && legacyDto.Robot_Axis is null,
            "旧版 8 字段川崎报文解码结果不正确。");

        // 2. 9 字段无轴帧 + 15 字段完整帧（含 $ENCODE(/F9.2) 前导空格与手册示例负角）。
        byte[] weldOnlyFrame = KawasakiMesFrameCodec.BuildMesInfoFrame(
            mode: "Run", programName: "Main", processName: "Panel_Welding_1",
            workA: true, weldState: true, joints: null);
        var weldOnly = new Robot_Socket_Protocol(Socket_Robot_Protocols_Enum.川崎, weldOnlyFrame)
            .Socket_Receive_Get_Date<Robot_Mes_Info_Data_Receive>()!;
        Check(weldOnly.Robot_Type == Robot_Type_Enum.Kawasaki
            && weldOnly.Mes_Weld_State
            && weldOnly.Robot_Axis is null
            && weldOnly.Robot_Process_Int == Robot_Process_Int_Enum.Panel_Welding_1,
            "9 字段川崎报文（仅焊接状态无轴组）解码错误。");

        double[] expectedAxes = [-16.19, -25.07, -151.26, -0.02, -53.73, 21.89];
        byte[] fullFrameWithSpaces = Encoding.ASCII.GetBytes(
            "Mes_Info_Data:Kawasaki,T1,Main,Panel_Welding_1,FALSE,FALSE,FALSE,FALSE,TRUE, -16.19, -25.07,-151.26,  -0.02, -53.73,  21.89;");
        var fullDto = new Robot_Socket_Protocol(Socket_Robot_Protocols_Enum.川崎, fullFrameWithSpaces)
            .Socket_Receive_Get_Date<Robot_Mes_Info_Data_Receive>()!;
        Check(fullDto.Robot_Type == Robot_Type_Enum.Kawasaki
            && fullDto.Mes_Weld_State
            && fullDto.Robot_Axis is not null
            && fullDto.Robot_Axis.HasCompleteFiniteAxes()
            && Near(fullDto.Robot_Axis.J1, expectedAxes[0])
            && Near(fullDto.Robot_Axis.J2, expectedAxes[1])
            && Near(fullDto.Robot_Axis.J3, expectedAxes[2])
            && Near(fullDto.Robot_Axis.J4, expectedAxes[3])
            && Near(fullDto.Robot_Axis.J5, expectedAxes[4])
            && Near(fullDto.Robot_Axis.J6, expectedAxes[5]),
            "完整 15 字段川崎报文（焊接开关 + 六轴）解码错误。");
        var copiedDto = new Robot_Mes_Info_Data_Receive(fullDto);
        Check(copiedDto.Robot_Type == Robot_Type_Enum.Kawasaki
            && copiedDto.Mes_Weld_State
            && copiedDto.Robot_Axis is not null
            && Near(copiedDto.Robot_Axis.J3, -151.26),
            "川崎快照复制丢失了焊接状态或六轴角度。");

        // 3. 缺轴、NaN、INF 及溢出占位符应产生未通过 HasCompleteFiniteAxes 的轴对象。
        byte[] partialAxesFrame = KawasakiMesFrameCodec.BuildMesInfoFrame(weldState: false, joints: [1.0, 2.0, 3.0]);
        var partialDto = new Robot_Socket_Protocol(Socket_Robot_Protocols_Enum.川崎, partialAxesFrame)
            .Socket_Receive_Get_Date<Robot_Mes_Info_Data_Receive>()!;
        Check(partialDto.Robot_Axis is not null && !partialDto.Robot_Axis.HasCompleteFiniteAxes(),
            "川崎缺轴报文未被标记为无效轴组。");

        foreach (string badAxis in new[] { "NaN", "INF", "-INF", "Infinity", "******" })
        {
            byte[] badFrame = Encoding.ASCII.GetBytes(
                $"Mes_Info_Data:Kawasaki,Run,Main,Panel_Welding_1,FALSE,FALSE,FALSE,FALSE,FALSE,{badAxis},0.00,0.00,0.00,0.00,0.00;");
            var badDto = new Robot_Socket_Protocol(Socket_Robot_Protocols_Enum.川崎, badFrame)
                .Socket_Receive_Get_Date<Robot_Mes_Info_Data_Receive>()!;
            Check(badDto.Robot_Axis is not null && !badDto.Robot_Axis.HasCompleteFiniteAxes(),
                $"川崎异常轴角 '{badAxis}' 未被拒绝。");
        }

        // 4. 缺少 ':' 分隔符或超过 15 段多余字段应明确抛出 InvalidDataException。
        ExpectInvalidData(() => new Robot_Socket_Protocol(
            Socket_Robot_Protocols_Enum.川崎,
            Encoding.ASCII.GetBytes("Mes_Info_Data_NO_COLON;")));

        ExpectInvalidData(() => new Robot_Socket_Protocol(
            Socket_Robot_Protocols_Enum.川崎,
            Encoding.ASCII.GetBytes("Mes_Info_Data:Kawasaki,Run,Main,Panel_Welding_1,FALSE,FALSE,FALSE,FALSE,FALSE,0,0,0,0,0,0,99;"))
            .Socket_Receive_Get_Date<Robot_Mes_Info_Data_Receive>());

        // 5. 全部工艺枚举均可往返解码。
        foreach (Robot_Process_Int_Enum process in Enum.GetValues<Robot_Process_Int_Enum>())
        {
            byte[] processFrame = KawasakiMesFrameCodec.BuildMesInfoFrame(processName: process.ToString(), weldState: false);
            var parsed = new Robot_Socket_Protocol(Socket_Robot_Protocols_Enum.川崎, processFrame)
                .Socket_Receive_Get_Date<Robot_Mes_Info_Data_Receive>()!;
            Check(parsed.Robot_Process_Int == process, $"川崎工艺枚举 {process} 往返失败。");
        }

        // 6. 8 字节川崎应答编码与收发监视格式化。
        var sendProto = new Robot_Socket_Protocol(Socket_Robot_Protocols_Enum.川崎, Vision_Model_Enum.Mes_Info_Data);
        byte[] ackOk = sendProto.Socket_Send_Set_Data(new Robot_Mes_Info_Data_Send { IsStatus = true, Socket_Polling_Time = 30000 })!;
        Check(ackOk.SequenceEqual(new byte[] { 1, 0, 0, 0, 30, 0, 0, 0 }), "川崎 8 字节确认回执编码错误。");

        var monitorConverter = new Socket_Data_Converts { Socket_Data_Type = Socket_Data_Type_Enum.ASCII };
        monitorConverter.Data_Converts_Str_Method(fullFrameWithSpaces, Socket_Robot_Protocols_Enum.川崎);
        Check(monitorConverter.Data_Converts_Str == Encoding.ASCII.GetString(fullFrameWithSpaces),
            $"川崎接收监视文本格式错误：{monitorConverter.Data_Converts_Str}");

        monitorConverter.Data_Converts_Str_Method(ackOk, Socket_Robot_Protocols_Enum.川崎);
        Check(monitorConverter.Data_Converts_Str == "IsStatus: 1\r\nSocket_Polling_Time: 30",
            $"川崎发送应答监视文本格式错误：{monitorConverter.Data_Converts_Str}");

        // 7. BA013N_AC01 品牌归属、零参考角/HomeAngle、无 J2/J3 耦合及协议一致性提醒。
        Check(RobotModelCatalog.GetBrand(RobotModelKind.BA013N_AC01) == "Kawasaki", "BA013N_AC01 配置品牌应为 Kawasaki。");
        var ba013Config = RobotConfigurationStore.LoadBuiltIn("BA013N_AC01");
        Check(ba013Config.Brand == "Kawasaki"
            && Math.Abs(ba013Config.J23CouplingFactor) < 1e-6
            && ba013Config.Joints.All(j => j.ModelReferenceAngle == 0)
            && ba013Config.Joints.Select(j => j.HomeAngle).SequenceEqual(new double[] { 0, 0, -90, 0, 0, 0 }),
            "Kawasaki BA013N-AC01 品牌、J2/J3 耦合系数、参考角或 L 型 HomeAngle 配置不正确。");

        var jointTransformMethod = typeof(RobotViewer).Assembly
            .GetType("RobotSimulator.Services.RobotSceneContent", throwOnError: true)!
            .GetMethod("JointTransform", BindingFlags.Static | BindingFlags.NonPublic, [typeof(JointViewModel)])!
            ?? throw new InvalidOperationException("未找到 RobotSceneContent.JointTransform。");
        for (int idx = 0; idx < 6; idx++)
        {
            var jvm = new JointViewModel(idx, ba013Config.Joints[idx])
            {
                // BA013N_AC01 的 J3 HomeAngle 为 -90°、ModelReferenceAngle 为 0°，需在模型参考角下验证单位变换。
                Angle = ba013Config.Joints[idx].ModelReferenceAngle
            };
            var trsf = (Trsf)jointTransformMethod.Invoke(null, [jvm])!;
            foreach (var pt in new[] { Pnt.Origin, new Pnt(1, 0, 0), new Pnt(0, 1, 0), new Pnt(0, 0, 1) })
            {
                var moved = pt.Transformed(trsf);
                Check(Math.Abs(moved.X - pt.X) < 1e-6 && Math.Abs(moved.Y - pt.Y) < 1e-6 && Math.Abs(moved.Z - pt.Z) < 1e-6,
                    $"Kawasaki BA013N-AC01 的 {jvm.Name} 在模型参考角下应为单位变换。");
            }
        }

        var mismatchCfg = new File_Int_Model();
        mismatchCfg.Mes_Run_Parameters.Socket_Robot_Model = Socket_Robot_Protocols_Enum.川崎;
        mismatchCfg.Mes_Digital_Simulation.Robot_Model = RobotModelKind.BA013N_AC01;
        var mismatchVm = new Robot_Info_VM(mismatchCfg);
        try
        {
            Check(mismatchVm.Simulation.GetProtocolMismatchWarning() is null
                && mismatchVm.Simulation.ProtocolMismatchWarning == string.Empty,
                "川崎协议配合 Kawasaki BA013N-AC01 模型时不应提示不一致。");

            foreach (var (otherModel, expectedBrand) in new[]
            {
                (RobotModelKind.KR_20_R1810_2, "KUKA"),
                (RobotModelKind.IRB2600_20_165, "ABB"),
                (RobotModelKind.M_20iB_25, "FANUC"),
            })
            {
                mismatchVm.File_Int_Parameters.Mes_Digital_Simulation.Robot_Model = otherModel;
                string? warning = mismatchVm.Simulation.GetProtocolMismatchWarning();
                Check(!string.IsNullOrEmpty(warning)
                    && warning.Contains("川崎", StringComparison.Ordinal)
                    && warning.Contains(expectedBrand, StringComparison.Ordinal)
                    && mismatchVm.File_Int_Parameters.Mes_Digital_Simulation.Robot_Model == otherModel,
                    $"川崎协议配合 {otherModel} 模型时应仅提示品牌冲突。");
            }

            mismatchVm.File_Int_Parameters.Mes_Digital_Simulation.Robot_Model = RobotModelKind.BA013N_AC01;
            foreach (var otherProtocol in new[]
            {
                Socket_Robot_Protocols_Enum.KUKA,
                Socket_Robot_Protocols_Enum.ABB,
                Socket_Robot_Protocols_Enum.FANUC,
            })
            {
                mismatchVm.File_Int_Parameters.Mes_Run_Parameters.Socket_Robot_Model = otherProtocol;
                string? warning = mismatchVm.Simulation.GetProtocolMismatchWarning();
                Check(!string.IsNullOrEmpty(warning)
                    && warning.Contains(otherProtocol.ToString(), StringComparison.Ordinal)
                    && warning.Contains("Kawasaki", StringComparison.Ordinal),
                    $"{otherProtocol} 协议配合 Kawasaki 模型时应提示不一致。");
            }

            mismatchVm.File_Int_Parameters.Mes_Run_Parameters.Socket_Robot_Model = Socket_Robot_Protocols_Enum.通用;
            Check(mismatchVm.Simulation.GetProtocolMismatchWarning() is null,
                "通用协议配合 Kawasaki 模型时不应误报品牌冲突。");
        }
        finally
        {
            mismatchVm.Simulation.Detach();
        }

        Console.WriteLine("PASS: Kawasaki ASCII MES protocol codec, legacy 8-field compatibility, weld state and 6-axis follow");
    }

    public static async Task RunHeadlessLoopbackAsync()
    {
        var config = new File_Int_Model();
        config.Mes_Digital_Simulation.Robot_Model = RobotModelKind.BA013N_AC01;
        var vm = new Robot_Info_VM(config);
        try
        {
            await RunLoopbackAsync(vm, viewer: null);
        }
        finally
        {
            vm.Simulation.Detach();
        }
    }

    public static async Task RunLoopbackAsync(Robot_Info_VM vm, RobotViewer? viewer = null)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        var simulation = vm.Simulation.Model
            ?? throw new InvalidOperationException("MES 采集端未初始化三维仿真。");
        var model = vm.Production.Mes_Robot_Info_Model_Data;
        var joints = viewer is null
            ? null
            : (IReadOnlyList<JointViewModel>)typeof(RobotViewer)
                .GetField("_joints", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(viewer)!;
        bool MatchesJoints(double j1, double j6) => joints is not null
            ? Near(joints[0].Angle, j1) && Near(joints[5].Angle, j6)
            : simulation.Joints.Length == 6 && Near(simulation.Joints[0], j1) && Near(simulation.Joints[5], j6);
        var expectedPollingSeconds = (int)(vm.File_Int_Parameters.Mes_Run_Parameters.File_Save_Cycle_Time * 1000) / 1000;

        var server = new Socket_Receive
        {
            Socket_Robot = Socket_Robot_Protocols_Enum.川崎,
            UseFramedReceive = true,
            Robot_Info_Model_Data_Delegate = vm.Production.ReceiveRobotFrame,
            Socket_ErrorInfo_delegate = vm.Production.HandleRobotError
        };
        server.Server_Strat(IPAddress.Loopback.ToString(), "0");
        Check(server.ServerStarted, "川崎回环测试监听启动失败：" + server.ServerStartError);
        var endpoint = (IPEndPoint)server.Socket_Sever!.LocalEndPoint!;

        try
        {
            var initialCount = model.Robot_Work_ABCD_Number;

            // 1. 独立川崎运动客户端连续上报六轴。
            var confirmed = await MesJointSender.RunKawasakiAsync(
                endpoint.Address.ToString(), endpoint.Port, TimeSpan.FromSeconds(2), Console.WriteLine, token);
            Check(confirmed > 1, "川崎独立客户端未收到连续角度回执。");
            Check(model.Robot_Work_ABCD_Number == initialCount, "川崎演示客户端不应产生模拟产量。");

            using var client = new TcpClient { NoDelay = true };
            await client.ConnectAsync(endpoint, token);
            using var stream = client.GetStream();

            // 2. 拆包测试（模拟 HG_Mes.as 两段 TCP_SEND 及关节中间拆包）+ 焊接开关置位 + 启动 A 区。
            double[] startAxes = [15.0, 22.0, -70.0, 10.0, -12.0, 25.0];
            byte[] splitFrame = KawasakiMesFrameCodec.BuildMesInfoFrame(
                mode: "Run", programName: "Main", processName: "R_Side_7",
                workA: true, workB: false, weldState: true, joints: startAxes);
            int headerSplit = Encoding.ASCII.GetString(splitFrame).IndexOf("TRUE,15.00", StringComparison.Ordinal);
            Check(headerSplit > 0, "未定位到川崎两段拆分点。");
            await stream.WriteAsync(splitFrame.AsMemory(0, headerSplit + 4), token);
            await Task.Delay(20, token);
            await stream.WriteAsync(splitFrame.AsMemory(headerSplit + 4, 15), token);
            await Task.Delay(20, token);
            await stream.WriteAsync(splitFrame.AsMemory(headerSplit + 19), token);

            var ack1 = await KawasakiMesFrameCodec.ReadAckAsync(stream, token);
            Check(ack1.IsStatus && ack1.PollingSeconds == expectedPollingSeconds, "川崎拆包帧确认状态或轮询秒数错误。");
            await WaitAsync(() => MatchesJoints(15, 25), token);
            Check(model.Socket_Robot_Connect_State == Socket_Robot_Connect_State_Enum.Connected, "川崎首包未使 MES 显示在线。");
            Check(model.Robot_Info_Data.Robot_Type == Robot_Type_Enum.Kawasaki, "川崎品牌未写入快照。");
            Check(model.Robot_Info_Data.Mes_Weld_State && simulation.WeldActive,
                "川崎焊接开关未同步到三维仿真。");
            Check(model.Robot_Work_A_Cycle.Timer.IsRunning, "川崎 A 工位信号未启动节拍。");

            // 3. 粘包测试（一次 Write 发出两帧）：第一帧关闭焊接并移动，第二帧仅变化六轴。
            await WaitAsync(() => model.Robot_Work_A_Cycle.LiveElapsed.TotalSeconds >= 1, token);
            double[] midAxes = [32.0, 25.0, -64.0, -18.0, 16.0, 40.0];
            double[] nextAxes = [38.0, 28.0, -60.0, -20.0, 18.0, 48.0];
            byte[] frameA = KawasakiMesFrameCodec.BuildMesInfoFrame(
                mode: "Run", programName: "Main", processName: "R_Side_7",
                workA: true, workB: false, weldState: false, joints: midAxes);
            byte[] frameB = KawasakiMesFrameCodec.BuildMesInfoFrame(
                mode: "Run", programName: "Main", processName: "R_Side_7",
                workA: true, workB: false, weldState: false, joints: nextAxes);
            byte[] coalesced = new byte[frameA.Length + frameB.Length];
            Buffer.BlockCopy(frameA, 0, coalesced, 0, frameA.Length);
            Buffer.BlockCopy(frameB, 0, coalesced, frameA.Length, frameB.Length);
            await stream.WriteAsync(coalesced, token);

            var ackA = await KawasakiMesFrameCodec.ReadAckAsync(stream, token);
            var ackB = await KawasakiMesFrameCodec.ReadAckAsync(stream, token);
            Check(ackA.IsStatus && ackB.IsStatus, "川崎粘包两帧未全部得到成功回执。");
            await WaitAsync(() => MatchesJoints(38, 48), token);
            Check(!simulation.WeldActive && !model.Robot_Info_Data.Mes_Weld_State, "川崎焊接关闭未生效。");
            Check(model.Robot_Work_AB_Cycle.Timer_Sec >= 1, "川崎连续运动帧未推进生产节拍显示。");

            // 4. 异常轴角（NaN 与缺轴）应返回 IsStatus=0、保留最近有效姿态，且不将异常前后的半周期拼成一件。
            var invalidNaN = KawasakiMesFrameCodec.BuildMesInfoFrame(
                mode: "Run", programName: "Main", processName: "R_Side_7",
                workA: true, workB: false, weldState: false, joints: [double.NaN, 20, -60, 0, 0, 0]);
            await stream.WriteAsync(invalidNaN, token);
            Check(!(await KawasakiMesFrameCodec.ReadAckAsync(stream, token)).IsStatus, "川崎 NaN 帧应返回 IsStatus=0。");

            var invalidPartial = KawasakiMesFrameCodec.BuildMesInfoFrame(
                mode: "Run", programName: "Main", processName: "R_Side_7",
                workA: true, workB: false, weldState: false, joints: [10, 20]);
            await stream.WriteAsync(invalidPartial, token);
            Check(!(await KawasakiMesFrameCodec.ReadAckAsync(stream, token)).IsStatus, "川崎缺轴帧应返回 IsStatus=0。");
            Check(Near(simulation.Joints[0], 38), "川崎无效轴帧改写了最近一次有效姿态。");

            await SendAndCheckAckAsync(stream, KawasakiMesFrameCodec.BuildMesInfoFrame(
                mode: "Run", programName: "Main", processName: "R_Side_7",
                workA: false, workB: true, weldState: false, joints: nextAxes), true, token);
            await SendAndCheckAckAsync(stream, KawasakiMesFrameCodec.BuildMesInfoFrame(
                mode: "Run", programName: "Main", processName: "R_Side_7",
                workA: false, workB: false, weldState: false, joints: nextAxes), true, token);
            Check(model.Robot_Work_ABCD_Number == initialCount, "川崎异常轴中断后的半周期被误计成产品。");

            // 5. 旧版 8 字段帧仍可正常接收并保留最近一次有效六轴。
            await SendAndCheckAckAsync(stream, KawasakiMesFrameCodec.BuildMesInfoFrame(
                mode: "Run", programName: "Main", processName: "R_Side_7",
                workA: false, workB: false, weldState: null, joints: null), true, token);
            Check(Near(simulation.Joints[0], 38), "川崎旧版 8 字段帧丢失了最近一次有效姿态。");

            // 6. 完整 R 边 A -> B -> 空闲计件 + 川崎默认 Panel_Welding_1 C 单信号计件 + 看板快照校验。
            await SendAndCheckAckAsync(stream, KawasakiMesFrameCodec.BuildMesInfoFrame(
                mode: "Run", programName: "Main", processName: "R_Side_7",
                workA: true, workB: false, weldState: true, joints: nextAxes), true, token);
            await SendAndCheckAckAsync(stream, KawasakiMesFrameCodec.BuildMesInfoFrame(
                mode: "Run", programName: "Main", processName: "R_Side_7",
                workA: false, workB: true, weldState: true, joints: nextAxes), true, token);
            await SendAndCheckAckAsync(stream, KawasakiMesFrameCodec.BuildMesInfoFrame(
                mode: "Run", programName: "Main", processName: "R_Side_7",
                workA: false, workB: false, weldState: true, joints: nextAxes), true, token);
            Check(model.Robot_Work_ABCD_Number == initialCount + 1, "川崎完整 R 边 A->B->空闲 周期未累计 1 件。");

            await SendAndCheckAckAsync(stream, KawasakiMesFrameCodec.BuildMesInfoFrame(
                mode: "Run", programName: "Main", processName: "Panel_Welding_1",
                workC: true, weldState: true, joints: nextAxes), true, token);
            await SendAndCheckAckAsync(stream, KawasakiMesFrameCodec.BuildMesInfoFrame(
                mode: "Run", programName: "Main", processName: "Panel_Welding_1",
                workC: false, weldState: true, joints: nextAxes), true, token);
            Check(model.Robot_Work_ABCD_Number == initialCount + 2, "川崎 Panel_Welding_1 单信号 C 周期未累计第 2 件。");

            var snapshot = vm.Production.CreateKanbanSnapshot();
            Check(snapshot.Robot_Mes_Info_Data.Robot_Type == Robot_Type_Enum.Kawasaki
                && snapshot.Robot_Mes_Info_Data.Robot_Process_Int == Robot_Process_Int_Enum.Panel_Welding_1
                && snapshot.Robot_Mes_Info_Data.Mes_Weld_State
                && snapshot.Robot_Mes_Info_Data.Robot_Axis is not null
                && Near(snapshot.Robot_Mes_Info_Data.Robot_Axis.J1, 38),
                "川崎上报看板快照未包含正确的品牌、工艺、焊接状态或最新六轴。");

            // 7. 断线后恢复离线并关闭三维焊接光。
            client.Close();
            await WaitAsync(() => model.Socket_Robot_Connect_State == Socket_Robot_Connect_State_Enum.Disconnected, token);
            Check(!simulation.WeldActive, "川崎断线后未关闭三维焊接光。");

            Console.WriteLine("PASS: Kawasaki TCP loopback framing (split/coalesced), weld state, 6-axis follow, invalid-axis rejection and R-side/panel cycles");
        }
        finally
        {
            server.Sever_End();
        }
    }

    public static async Task RunHeadlessEdgeChecksAsync()
    {
        var config = new File_Int_Model();
        config.Mes_Digital_Simulation.Robot_Model = RobotModelKind.BA013N_AC01;
        var vm = new Robot_Info_VM(config);
        try
        {
            await RunEdgeChecksAsync(vm, viewer: null);
        }
        finally
        {
            vm.Simulation.Detach();
        }
    }

    public static async Task RunEdgeChecksAsync(Robot_Info_VM vm, RobotViewer? viewer = null)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        var simulation = vm.Simulation.Model
            ?? throw new InvalidOperationException("MES 采集端未初始化三维仿真。");
        var model = vm.Production.Mes_Robot_Info_Model_Data;
        var joints = viewer is null
            ? null
            : (IReadOnlyList<JointViewModel>)typeof(RobotViewer)
                .GetField("_joints", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(viewer)!;
        bool MatchesJ1(double expected) => joints is not null
            ? Near(joints[0].Angle, expected)
            : simulation.Joints.Length == 6 && Near(simulation.Joints[0], expected);

        var errors = new ConcurrentQueue<string>();
        var server = new Socket_Receive
        {
            Socket_Robot = Socket_Robot_Protocols_Enum.川崎,
            UseFramedReceive = true,
            Robot_Info_Model_Data_Delegate = vm.Production.ReceiveRobotFrame,
            Socket_ErrorInfo_delegate = (message, socket) =>
            {
                errors.Enqueue(message);
                vm.Production.HandleRobotError(message, socket);
            }
        };
        server.Server_Strat(IPAddress.Loopback.ToString(), "0");
        Check(server.ServerStarted, "川崎边缘测试监听启动失败：" + server.ServerStartError);
        var endpoint = (IPEndPoint)server.Socket_Sever!.LocalEndPoint!;

        try
        {
            // 1. 正常六轴 -> NaN/+INF/-INF/*******/缺轴拒收 -> 9字段与旧版8字段姿态保持 -> 恢复。
            using var first = new TcpClient { NoDelay = true };
            await first.ConnectAsync(endpoint, token);
            var stream = first.GetStream();

            Check(await SendKawasakiAsync(stream, token, joints: [35, 20, -60, 0, 0, 20]), "川崎正常角度未被确认。");
            await WaitAsync(() => MatchesJ1(35), token);
            Check(!await SendKawasakiAsync(stream, token, joints: [double.NaN, 20, -60, 0, 0, 20]), "川崎 NaN 轴角被错误确认。");
            Check(!await SendKawasakiAsync(stream, token, joints: [double.PositiveInfinity, 20, -60, 0, 0, 20]), "川崎 +INF 轴角被错误确认。");
            Check(!await SendKawasakiAsync(stream, token, joints: [double.NegativeInfinity, 20, -60, 0, 0, 20]), "川崎 -INF 轴角被错误确认。");
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                "Mes_Info_Data:Kawasaki,Unknown,Main,R_Side_7,FALSE,FALSE,FALSE,FALSE,FALSE,******,20,-60,0,0,20;"), token);
            Check(!(await KawasakiMesFrameCodec.ReadAckAsync(stream, token)).IsStatus, "川崎溢出占位符未被拒绝。");
            Check(!await SendKawasakiAsync(stream, token, joints: [0]), "川崎单轴不完整帧被错误确认。");
            Check(!await SendKawasakiAsync(stream, token, joints: [1, 2, 3]), "川崎三轴不完整帧被错误确认。");
            Check(Near(simulation.Joints[0], 35), "川崎无效轴帧改写了最近一次有效角度。");

            Check(await SendKawasakiAsync(stream, token, weldState: true, joints: null), "川崎 9 字段无轴状态包未被接受。");
            Check(Near(simulation.Joints[0], 35), "川崎 9 字段无轴状态包丢失了最近姿态。");
            Check(await SendKawasakiAsync(stream, token, weldState: null, joints: null), "川崎旧版 8 字段状态包未被接受。");
            Check(Near(simulation.Joints[0], 35), "川崎旧版 8 字段状态包丢失了最近姿态。");

            Check(await SendKawasakiAsync(stream, token, joints: [-20, 20, -60, 0, 0, 20]), "川崎异常角度后的正常帧未恢复。");
            await WaitAsync(() => MatchesJ1(-20), token);

            // 2. 有限超限角度按 BA013N_AC01 模型行程限位 (165°) + 显式全零角度进入看板快照。
            Check(await SendKawasakiAsync(stream, token, joints: [195, 20, -60, 0, 0, 20]), "川崎有限超限角度被错误拒绝。");
            if (joints is not null)
            {
                await WaitAsync(() => Near(joints[0].Angle, joints[0].Maximum), token);
            }
            else
            {
                await WaitAsync(() => Near(simulation.Joints[0], 195), token);
                var kawasakiConfig = RobotConfigurationStore.LoadBuiltIn("BA013N_AC01");
                var j1Vm = new JointViewModel(0, kawasakiConfig.Joints[0]) { Angle = simulation.Joints[0] };
                Check(Near(j1Vm.Angle, kawasakiConfig.Joints[0].Maximum), "BA013N-AC01 模型 J1 未按行程上限限位。");
            }

            Check(await SendKawasakiAsync(stream, token, weldState: true, joints: [0, 0, 0, 0, 0, 0]), "川崎合法零角度被错误拒绝。");
            await WaitAsync(() => MatchesJ1(0), token);
            var snapshot = vm.Production.CreateKanbanSnapshot();
            Check(snapshot.Robot_Mes_Info_Data.Robot_Type == Robot_Type_Enum.Kawasaki
                && snapshot.Robot_Mes_Info_Data.Mes_Weld_State
                && snapshot.Robot_Mes_Info_Data.Robot_Axis?.J1 == 0,
                "川崎上传看板的零角度或焊接状态不是最新有效值。");

            // 3. 多来源切换与断线回收。
            using var second = new TcpClient { NoDelay = true };
            await second.ConnectAsync(endpoint, token);
            Check(await SendKawasakiAsync(second.GetStream(), token, mode: "Run", weldState: true, joints: [25, 20, -60, 0, 0, 20]),
                "川崎第二来源报文未被接受。");
            await WaitAsync(() => MatchesJ1(25), token);
            first.Close();
            await Task.Delay(100, token);
            Check(model.Socket_Robot_Connect_State == Socket_Robot_Connect_State_Enum.Connected,
                "川崎旧连接断开把有效新连接误标为离线。");
            second.Close();
            await WaitAsync(() => model.Socket_Robot_Connect_State == Socket_Robot_Connect_State_Enum.Disconnected, token);
            Check(!model.Robot_Work_Time.Timer.IsRunning, "川崎最后一个来源断线后作业时间仍在累计。");
            Check(!simulation.WeldActive, "川崎最后一个来源断线后三维焊接光未关闭。");

            // 4. 重连与异常帧半周期防护。
            using var reconnect = new TcpClient { NoDelay = true };
            await reconnect.ConnectAsync(endpoint, token);
            var reconnectStream = reconnect.GetStream();
            Check(await SendKawasakiAsync(reconnectStream, token, joints: [-35, 20, -60, 0, 0, 20]), "川崎重连报文未确认。");
            await WaitAsync(() => MatchesJ1(-35), token);
            var completed = model.Robot_Work_ABCD_Number;
            Check(await SendKawasakiAsync(reconnectStream, token, mode: "Run", workA: true, joints: [-35, 20, -60, 0, 0, 20]),
                "川崎 R 边首区报文未确认。");
            Check(!await SendKawasakiAsync(reconnectStream, token, mode: "Run", workA: true, joints: [double.NaN, 20, -60, 0, 0, 20]),
                "川崎在途 NaN 异常帧被错误接受。");
            Check(await SendKawasakiAsync(reconnectStream, token, mode: "Run", workB: true, joints: [-35, 20, -60, 0, 0, 20]),
                "川崎恢复后 B 区报文未确认。");
            Check(await SendKawasakiAsync(reconnectStream, token, mode: "Run", joints: [-35, 20, -60, 0, 0, 20]),
                "川崎恢复后空闲报文未确认。");
            Check(model.Robot_Work_ABCD_Number == completed, "川崎异常帧前后的半周期被误拼接成产品。");

            Check(await SendKawasakiAsync(reconnectStream, token, mode: "Run", workA: true, joints: [-35, 20, -60, 0, 0, 20]),
                "川崎正常重跑 A 区未确认。");
            Check(await SendKawasakiAsync(reconnectStream, token, mode: "Run", workB: true, joints: [-35, 20, -60, 0, 0, 20]),
                "川崎正常重跑 B 区未确认。");
            Check(await SendKawasakiAsync(reconnectStream, token, mode: "Run", joints: [-35, 20, -60, 0, 0, 20]),
                "川崎正常重跑空闲未确认。");
            Check(model.Robot_Work_ABCD_Number == completed + 1, "川崎异常帧后完整 A-B 周期未恢复计件。");
            reconnect.Close();
            await WaitAsync(() => model.Socket_Robot_Connect_State == Socket_Robot_Connect_State_Enum.Disconnected, token);

            // 5. 川崎异常流隔离：断流半包（无 ';'）、缺少 ':'、多余字段（> 15 段）仅关闭异常连接，不影响后续合法连接。
            errors.Clear();
            using (var truncated = new TcpClient { NoDelay = true })
            {
                await truncated.ConnectAsync(endpoint, token);
                var truncatedStream = truncated.GetStream();
                await truncatedStream.WriteAsync(Encoding.ASCII.GetBytes("Mes_Info_Data:Kawasaki,Run,Main"), token);
                truncated.Client.Shutdown(SocketShutdown.Send);
                await WaitClosedAsync(truncatedStream, token);
            }
            await WaitAsync(() => errors.Any(e => e.Contains("未完成的 川崎 报文", StringComparison.Ordinal)), token);

            errors.Clear();
            using (var missingColon = new TcpClient { NoDelay = true })
            {
                await missingColon.ConnectAsync(endpoint, token);
                await missingColon.GetStream().WriteAsync(Encoding.ASCII.GetBytes("Mes_Info_Data_BAD_HEADER;"), token);
                await WaitClosedAsync(missingColon.GetStream(), token);
            }
            await WaitAsync(() => errors.Any(e => e.Contains("缺少功能码分隔符", StringComparison.Ordinal)), token);

            errors.Clear();
            using (var extraFields = new TcpClient { NoDelay = true })
            {
                await extraFields.ConnectAsync(endpoint, token);
                await extraFields.GetStream().WriteAsync(Encoding.ASCII.GetBytes(
                    "Mes_Info_Data:Kawasaki,Run,Main,Panel_Welding_1,FALSE,FALSE,FALSE,FALSE,FALSE,0,0,0,0,0,0,99;"), token);
                await WaitClosedAsync(extraFields.GetStream(), token);
            }
            await WaitAsync(() => errors.Any(e => e.Contains("未识别的多余字段", StringComparison.Ordinal)), token);

            using (var healthyAfterFaults = new TcpClient { NoDelay = true })
            {
                await healthyAfterFaults.ConnectAsync(endpoint, token);
                Check(await SendKawasakiAsync(healthyAfterFaults.GetStream(), token, joints: [10, 20, -60, 0, 0, 20]),
                    "川崎异常客户端关闭后，新合法连接未恢复正常应答。");
            }
            await WaitAsync(() => model.Socket_Robot_Connect_State == Socket_Robot_Connect_State_Enum.Disconnected, token);

            Console.WriteLine("PASS: Kawasaki local edge checks (NaN/INF/overflow/partial/legacy/clamp/zero/multi-source/reconnect/malformed-frame isolation)");
        }
        finally
        {
            server.Sever_End();
        }
    }

    private static async Task<bool> SendKawasakiAsync(
        NetworkStream stream,
        CancellationToken token,
        string mode = "Unknown",
        bool workA = false,
        bool workB = false,
        bool? weldState = false,
        double[]? joints = null)
    {
        byte[] frame = KawasakiMesFrameCodec.BuildMesInfoFrame(
            mode: mode,
            programName: "Main",
            processName: "R_Side_7",
            workA: workA,
            workB: workB,
            weldState: weldState,
            joints: joints);
        await stream.WriteAsync(frame, token);
        var (isStatus, _) = await KawasakiMesFrameCodec.ReadAckAsync(stream, token);
        return isStatus;
    }

    private static void ExpectInvalidData(Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("非法川崎报文未被拒绝。");
    }

    private static async Task WaitClosedAsync(NetworkStream stream, CancellationToken token)
    {
        try
        {
            byte[] buffer = new byte[64];
            while (await stream.ReadAsync(buffer, token) > 0) { }
        }
        catch (IOException) { }
    }

    private static async Task SendAndCheckAckAsync(
        NetworkStream stream, byte[] frame, bool expectedStatus, CancellationToken token)
    {
        await stream.WriteAsync(frame, token);
        var (isStatus, _) = await KawasakiMesFrameCodec.ReadAckAsync(stream, token);
        Check(isStatus == expectedStatus, $"川崎回执状态不符：期望 {expectedStatus}，实际 {isStatus}。");
    }

    private static async Task WaitAsync(Func<bool> condition, CancellationToken token)
    {
        while (!condition()) await Task.Delay(25, token);
    }

    private static bool Near(double actual, double expected) => Math.Abs(actual - expected) < 0.1;

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }
}
