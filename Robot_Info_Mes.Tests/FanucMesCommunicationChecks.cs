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

/// <summary>验证 FANUC 分号分隔 ASCII 协议编解码、向下兼容、拆包粘包、焊接开关、六轴跟随与节拍状态机。</summary>
internal static class FanucMesCommunicationChecks
{
    public static void RunProtocolChecks()
    {
        // 1. 历史 8 字段 FANUC 报文，确保对旧现场 KAREL 程序 100% 向下兼容。
        byte[] legacyFrame = FanucMesFrameCodec.BuildMesInfoFrame(
            mode: "T1", programName: "MAIN", processName: "R_Side_9",
            workB: true, weldState: null, joints: null);
        var legacyProto = new Robot_Socket_Protocol(Socket_Robot_Protocols_Enum.FANUC, legacyFrame);
        Check(legacyProto.Vision_Model == Vision_Model_Enum.Mes_Info_Data, "旧版 FANUC 帧功能码识别失败。");
        var legacyDto = legacyProto.Socket_Receive_Get_Date<Robot_Mes_Info_Data_Receive>()!;
        Check(legacyDto.Robot_Type == Robot_Type_Enum.FANUC
            && legacyDto.Mes_Robot_Mode == KUKA_Mode_OP_Enum.T1
            && legacyDto.Mes_Programs_Name == "MAIN"
            && !legacyDto.Mes_Work_A_State
            && legacyDto.Mes_Work_B_State
            && !legacyDto.Mes_Work_C_State
            && !legacyDto.Mes_Work_D_State
            && legacyDto.Robot_Process_Int == Robot_Process_Int_Enum.R_Side_9
            && !legacyDto.Mes_Weld_State
            && legacyDto.Robot_Axis is null,
            "旧版 8 字段 FANUC 报文解码结果不正确。");

        // 2. 9 字段（仅含焊接状态、无轴组）与 15 字段完整帧（含 KAREL CNV_REAL_STR 前导空格）。
        byte[] weldOnlyFrame = FanucMesFrameCodec.BuildMesInfoFrame(
            mode: "Run", programName: "MAIN", processName: "Spot_Sink_9",
            workA: true, weldState: true, joints: null);
        var weldOnly = new Robot_Socket_Protocol(Socket_Robot_Protocols_Enum.FANUC, weldOnlyFrame)
            .Socket_Receive_Get_Date<Robot_Mes_Info_Data_Receive>()!;
        Check(weldOnly.Mes_Weld_State
            && weldOnly.Robot_Axis is null
            && weldOnly.Robot_Process_Int == Robot_Process_Int_Enum.Spot_Sink_9,
            "9 字段 FANUC 报文（仅焊接状态无轴组）解码错误。");

        double[] expectedAxes = [12.5, -75.25, 90.5, 14.0, -10.5, 20.0];
        byte[] fullFrameWithSpaces = Encoding.ASCII.GetBytes(
            "Mes_Info_Data:FANUC,Run,MAIN,LaserCutting_1,TRUE,FALSE,TRUE,FALSE,TRUE,  12.50, -75.25,  90.50,  14.00, -10.50,  20.00;");
        var fullDto = new Robot_Socket_Protocol(Socket_Robot_Protocols_Enum.FANUC, fullFrameWithSpaces)
            .Socket_Receive_Get_Date<Robot_Mes_Info_Data_Receive>()!;
        Check(fullDto.Mes_Weld_State
            && fullDto.Robot_Axis is not null
            && fullDto.Robot_Axis.HasCompleteFiniteAxes()
            && Near(fullDto.Robot_Axis.J1, expectedAxes[0])
            && Near(fullDto.Robot_Axis.J2, expectedAxes[1])
            && Near(fullDto.Robot_Axis.J3, expectedAxes[2])
            && Near(fullDto.Robot_Axis.J4, expectedAxes[3])
            && Near(fullDto.Robot_Axis.J5, expectedAxes[4])
            && Near(fullDto.Robot_Axis.J6, expectedAxes[5]),
            "完整 15 字段 FANUC 报文（焊接开关 + 六轴）解码错误。");
        Check(new Robot_Mes_Info_Data_Receive(fullDto).Mes_Weld_State
            && Near(new Robot_Mes_Info_Data_Receive(fullDto).Robot_Axis!.J3, 90.5),
            "FANUC 快照复制丢失了焊接状态或六轴角度。");

        // 3. 缺轴、NaN、INF 及 KAREL 溢出占位符应产生未通过 HasCompleteFiniteAxes 的轴对象。
        byte[] partialAxesFrame = FanucMesFrameCodec.BuildMesInfoFrame(weldState: false, joints: [1.0, 2.0, 3.0]);
        var partialDto = new Robot_Socket_Protocol(Socket_Robot_Protocols_Enum.FANUC, partialAxesFrame)
            .Socket_Receive_Get_Date<Robot_Mes_Info_Data_Receive>()!;
        Check(partialDto.Robot_Axis is not null && !partialDto.Robot_Axis.HasCompleteFiniteAxes(),
            "FANUC 缺轴报文未被标记为无效轴组。");

        foreach (string badAxis in new[] { "NaN", "INF", "-INF", "Infinity", "******" })
        {
            byte[] badFrame = Encoding.ASCII.GetBytes(
                $"Mes_Info_Data:FANUC,Run,MAIN,R_Side_7,FALSE,FALSE,FALSE,FALSE,FALSE,{badAxis},0.00,0.00,0.00,0.00,0.00;");
            var badDto = new Robot_Socket_Protocol(Socket_Robot_Protocols_Enum.FANUC, badFrame)
                .Socket_Receive_Get_Date<Robot_Mes_Info_Data_Receive>()!;
            Check(badDto.Robot_Axis is not null && !badDto.Robot_Axis.HasCompleteFiniteAxes(),
                $"FANUC 异常轴角 '{badAxis}' 未被拒绝。");
        }

        // 4. 缺少 ':' 分隔符或超过 15 段多余字段应明确抛出 InvalidDataException。
        ExpectInvalidData(() => new Robot_Socket_Protocol(
            Socket_Robot_Protocols_Enum.FANUC,
            Encoding.ASCII.GetBytes("Mes_Info_Data_NO_COLON;")));

        ExpectInvalidData(() => new Robot_Socket_Protocol(
            Socket_Robot_Protocols_Enum.FANUC,
            Encoding.ASCII.GetBytes("Mes_Info_Data:FANUC,Run,MAIN,R_Side_7,FALSE,FALSE,FALSE,FALSE,FALSE,0,0,0,0,0,0,99;"))
            .Socket_Receive_Get_Date<Robot_Mes_Info_Data_Receive>());

        // 5. 全部工艺枚举均可往返解码。
        foreach (Robot_Process_Int_Enum process in Enum.GetValues<Robot_Process_Int_Enum>())
        {
            byte[] processFrame = FanucMesFrameCodec.BuildMesInfoFrame(processName: process.ToString(), weldState: false);
            var parsed = new Robot_Socket_Protocol(Socket_Robot_Protocols_Enum.FANUC, processFrame)
                .Socket_Receive_Get_Date<Robot_Mes_Info_Data_Receive>()!;
            Check(parsed.Robot_Process_Int == process, $"FANUC 工艺枚举 {process} 往返失败。");
        }

        // 6. 8 字节 FANUC 应答编码与收发监视格式化。
        var sendProto = new Robot_Socket_Protocol(Socket_Robot_Protocols_Enum.FANUC, Vision_Model_Enum.Mes_Info_Data);
        byte[] ackOk = sendProto.Socket_Send_Set_Data(new Robot_Mes_Info_Data_Send { IsStatus = true, Socket_Polling_Time = 30000 })!;
        Check(ackOk.SequenceEqual(new byte[] { 1, 0, 0, 0, 30, 0, 0, 0 }), "FANUC 8 字节确认回执编码错误。");

        var monitorConverter = new Socket_Data_Converts { Socket_Data_Type = Socket_Data_Type_Enum.ASCII };
        monitorConverter.Data_Converts_Str_Method(fullFrameWithSpaces, Socket_Robot_Protocols_Enum.FANUC);
        Check(monitorConverter.Data_Converts_Str == Encoding.ASCII.GetString(fullFrameWithSpaces),
            $"FANUC 接收监视文本格式错误：{monitorConverter.Data_Converts_Str}");

        monitorConverter.Data_Converts_Str_Method(ackOk, Socket_Robot_Protocols_Enum.FANUC);
        Check(monitorConverter.Data_Converts_Str == "IsStatus: 1\r\nSocket_Polling_Time: 30",
            $"FANUC 发送应答监视文本格式错误：{monitorConverter.Data_Converts_Str}");

        // 7. M_20iB_25 品牌归属、零位参考角、J2/J3 耦合参数及协议一致性提醒。
        Check(RobotModelCatalog.GetBrand(RobotModelKind.M_20iB_25) == "FANUC", "M-20iB/25 配置品牌应为 FANUC。");
        var m20Config = RobotConfigurationStore.LoadBuiltIn("M_20iB_25");
        Check(m20Config.Brand == "FANUC"
            && Math.Abs(m20Config.J23CouplingFactor - 1.0) < 1e-6
            && m20Config.Joints.All(j => j.HomeAngle == 0 && j.ModelReferenceAngle == 0),
            "FANUC M-20iB/25 品牌、J2/J3 耦合系数或零位参考角配置不正确。");

        var jointTransformMethod = typeof(RobotViewer).Assembly
            .GetType("RobotSimulator.Services.RobotSceneContent", throwOnError: true)!
            .GetMethod("JointTransform", BindingFlags.Static | BindingFlags.NonPublic, [typeof(JointViewModel)])!
            ?? throw new InvalidOperationException("未找到 RobotSceneContent.JointTransform。");
        for (int idx = 0; idx < 6; idx++)
        {
            var jvm = new JointViewModel(idx, m20Config.Joints[idx]);
            var trsf = (Trsf)jointTransformMethod.Invoke(null, [jvm])!;
            foreach (var pt in new[] { Pnt.Origin, new Pnt(1, 0, 0), new Pnt(0, 1, 0), new Pnt(0, 0, 1) })
            {
                var moved = pt.Transformed(trsf);
                Check(Math.Abs(moved.X - pt.X) < 1e-6 && Math.Abs(moved.Y - pt.Y) < 1e-6 && Math.Abs(moved.Z - pt.Z) < 1e-6,
                    $"FANUC M-20iB/25 的 {jvm.Name} 在零位下应为单位变换。");
            }
        }

        var mismatchCfg = new File_Int_Model();
        mismatchCfg.Mes_Run_Parameters.Socket_Robot_Model = Socket_Robot_Protocols_Enum.FANUC;
        mismatchCfg.Mes_Digital_Simulation.Robot_Model = RobotModelKind.KR_20_R1810_2;
        var mismatchVm = new Robot_Info_VM(mismatchCfg);
        try
        {
            string? fanucMismatch = mismatchVm.Simulation.GetProtocolMismatchWarning();
            Check(!string.IsNullOrEmpty(fanucMismatch)
                && fanucMismatch.Contains("FANUC", StringComparison.Ordinal)
                && fanucMismatch.Contains("KUKA", StringComparison.Ordinal)
                && mismatchVm.File_Int_Parameters.Mes_Digital_Simulation.Robot_Model == RobotModelKind.KR_20_R1810_2,
                "FANUC 协议配合 KUKA 模型时应仅提示选错，不应自动更改仿真模型。");

            mismatchVm.File_Int_Parameters.Mes_Digital_Simulation.Robot_Model = RobotModelKind.M_20iB_25;
            Check(mismatchVm.Simulation.GetProtocolMismatchWarning() is null
                && mismatchVm.Simulation.ProtocolMismatchWarning == string.Empty,
                "FANUC 协议配合 FANUC 模型时不应提示不一致。");

            mismatchVm.File_Int_Parameters.Mes_Run_Parameters.Socket_Robot_Model = Socket_Robot_Protocols_Enum.ABB;
            string? abbVsFanuc = mismatchVm.Simulation.GetProtocolMismatchWarning();
            Check(!string.IsNullOrEmpty(abbVsFanuc)
                && abbVsFanuc.Contains("ABB", StringComparison.Ordinal)
                && abbVsFanuc.Contains("FANUC", StringComparison.Ordinal),
                "ABB 协议配合 FANUC 模型时应提示不一致。");

            mismatchVm.File_Int_Parameters.Mes_Run_Parameters.Socket_Robot_Model = Socket_Robot_Protocols_Enum.通用;
            Check(mismatchVm.Simulation.GetProtocolMismatchWarning() is null,
                "通用协议配合 FANUC 模型时不应误报品牌冲突。");
        }
        finally
        {
            mismatchVm.Simulation.Detach();
        }

        Console.WriteLine("PASS: FANUC ASCII MES protocol codec, legacy 8-field compatibility, weld state and 6-axis follow");
    }

    public static async Task RunHeadlessLoopbackAsync()
    {
        var config = new File_Int_Model();
        config.Mes_Digital_Simulation.Robot_Model = RobotModelKind.M_20iB_25;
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
            Socket_Robot = Socket_Robot_Protocols_Enum.FANUC,
            UseFramedReceive = true,
            Robot_Info_Model_Data_Delegate = vm.Production.ReceiveRobotFrame,
            Socket_ErrorInfo_delegate = vm.Production.HandleRobotError
        };
        server.Server_Strat(IPAddress.Loopback.ToString(), "0");
        Check(server.ServerStarted, "FANUC 回环测试监听启动失败：" + server.ServerStartError);
        var endpoint = (IPEndPoint)server.Socket_Sever!.LocalEndPoint!;

        try
        {
            var initialCount = model.Robot_Work_ABCD_Number;

            // 1. 独立 FANUC 运动客户端连续上报六轴。
            var confirmed = await MesJointSender.RunFanucAsync(
                endpoint.Address.ToString(), endpoint.Port, TimeSpan.FromSeconds(2), Console.WriteLine, token);
            Check(confirmed > 1, "FANUC 独立客户端未收到连续角度回执。");
            Check(model.Robot_Work_ABCD_Number == initialCount, "FANUC 演示客户端不应产生模拟产量。");

            using var client = new TcpClient { NoDelay = true };
            await client.ConnectAsync(endpoint, token);
            using var stream = client.GetStream();

            // 2. 拆包测试（在 ':'、字段逗号与 ';' 之间拆分写入）+ 焊接开关置位 + 启动 A 区。
            double[] startAxes = [15.0, 22.0, -10.0, 10.0, -12.0, 25.0];
            byte[] splitFrame = FanucMesFrameCodec.BuildMesInfoFrame(
                mode: "Run", programName: "MAIN", processName: "R_Side_7",
                workA: true, workB: false, weldState: true, joints: startAxes);
            await stream.WriteAsync(splitFrame.AsMemory(0, 14), token);
            await Task.Delay(20, token);
            await stream.WriteAsync(splitFrame.AsMemory(14, 18), token);
            await Task.Delay(20, token);
            await stream.WriteAsync(splitFrame.AsMemory(32), token);

            var ack1 = await FanucMesFrameCodec.ReadAckAsync(stream, token);
            Check(ack1.IsStatus && ack1.PollingSeconds == expectedPollingSeconds, "FANUC 拆包帧确认状态或轮询秒数错误。");
            await WaitAsync(() => MatchesJoints(15, 25), token);
            Check(model.Socket_Robot_Connect_State == Socket_Robot_Connect_State_Enum.Connected, "FANUC 首包未使 MES 显示在线。");
            Check(model.Robot_Info_Data.Robot_Type == Robot_Type_Enum.FANUC, "FANUC 品牌未写入快照。");
            Check(model.Robot_Info_Data.Mes_Weld_State && simulation.WeldActive, "FANUC 焊接开关未同步到三维焊接光。");
            Check(model.Robot_Work_A_Cycle.Timer.IsRunning, "FANUC A 工位信号未启动节拍。");

            // 3. 粘包测试（一次 Write 发出两帧）：第一帧关闭焊接并移动，第二帧仅变化六轴。
            await WaitAsync(() => model.Robot_Work_A_Cycle.LiveElapsed.TotalSeconds >= 1, token);
            double[] midAxes = [32.0, 25.0, -12.0, -18.0, 16.0, 40.0];
            double[] nextAxes = [38.0, 28.0, -14.0, -20.0, 18.0, 48.0];
            byte[] frameA = FanucMesFrameCodec.BuildMesInfoFrame(
                mode: "Run", programName: "MAIN", processName: "R_Side_7",
                workA: true, workB: false, weldState: false, joints: midAxes);
            byte[] frameB = FanucMesFrameCodec.BuildMesInfoFrame(
                mode: "Run", programName: "MAIN", processName: "R_Side_7",
                workA: true, workB: false, weldState: false, joints: nextAxes);
            byte[] coalesced = new byte[frameA.Length + frameB.Length];
            Buffer.BlockCopy(frameA, 0, coalesced, 0, frameA.Length);
            Buffer.BlockCopy(frameB, 0, coalesced, frameA.Length, frameB.Length);
            await stream.WriteAsync(coalesced, token);

            var ackA = await FanucMesFrameCodec.ReadAckAsync(stream, token);
            var ackB = await FanucMesFrameCodec.ReadAckAsync(stream, token);
            Check(ackA.IsStatus && ackB.IsStatus, "FANUC 粘包两帧未全部得到成功回执。");
            await WaitAsync(() => MatchesJoints(38, 48), token);
            Check(!simulation.WeldActive && !model.Robot_Info_Data.Mes_Weld_State, "FANUC 焊接关闭未生效。");
            Check(model.Robot_Work_AB_Cycle.Timer_Sec >= 1, "FANUC 连续运动帧未推进生产节拍显示。");

            // 4. 异常轴角（NaN 与缺轴）应返回 IsStatus=0、保留最近有效姿态，且不将异常前后的半周期拼成一件。
            var invalidNaN = FanucMesFrameCodec.BuildMesInfoFrame(
                mode: "Run", programName: "MAIN", processName: "R_Side_7",
                workA: true, workB: false, weldState: false, joints: [double.NaN, 20, 0, 0, 0, 0]);
            await stream.WriteAsync(invalidNaN, token);
            Check(!(await FanucMesFrameCodec.ReadAckAsync(stream, token)).IsStatus, "FANUC NaN 帧应返回 IsStatus=0。");

            var invalidPartial = FanucMesFrameCodec.BuildMesInfoFrame(
                mode: "Run", programName: "MAIN", processName: "R_Side_7",
                workA: true, workB: false, weldState: false, joints: [10, 20]);
            await stream.WriteAsync(invalidPartial, token);
            Check(!(await FanucMesFrameCodec.ReadAckAsync(stream, token)).IsStatus, "FANUC 缺轴帧应返回 IsStatus=0。");
            Check(Near(simulation.Joints[0], 38), "FANUC 无效轴帧改写了最近一次有效姿态。");

            await SendAndCheckAckAsync(stream, FanucMesFrameCodec.BuildMesInfoFrame(
                mode: "Run", programName: "MAIN", processName: "R_Side_7",
                workA: false, workB: true, weldState: false, joints: nextAxes), true, token);
            await SendAndCheckAckAsync(stream, FanucMesFrameCodec.BuildMesInfoFrame(
                mode: "Run", programName: "MAIN", processName: "R_Side_7",
                workA: false, workB: false, weldState: false, joints: nextAxes), true, token);
            Check(model.Robot_Work_ABCD_Number == initialCount, "FANUC 异常轴中断后的半周期被误计成产品。");

            // 5. 旧版 8 字段帧仍可正常接收并保留最近一次有效六轴。
            await SendAndCheckAckAsync(stream, FanucMesFrameCodec.BuildMesInfoFrame(
                mode: "Run", programName: "MAIN", processName: "R_Side_7",
                workA: false, workB: false, weldState: null, joints: null), true, token);
            Check(Near(simulation.Joints[0], 38), "FANUC 旧版 8 字段帧丢失了最近一次有效姿态。");

            // 6. 完整 A -> B -> 空闲 R 边周期计件 + 看板快照校验。
            await SendAndCheckAckAsync(stream, FanucMesFrameCodec.BuildMesInfoFrame(
                mode: "Run", programName: "MAIN", processName: "R_Side_7",
                workA: true, workB: false, weldState: true, joints: nextAxes), true, token);
            await SendAndCheckAckAsync(stream, FanucMesFrameCodec.BuildMesInfoFrame(
                mode: "Run", programName: "MAIN", processName: "R_Side_7",
                workA: false, workB: true, weldState: true, joints: nextAxes), true, token);
            await SendAndCheckAckAsync(stream, FanucMesFrameCodec.BuildMesInfoFrame(
                mode: "Run", programName: "MAIN", processName: "R_Side_7",
                workA: false, workB: false, weldState: true, joints: nextAxes), true, token);
            Check(model.Robot_Work_ABCD_Number == initialCount + 1, "FANUC 完整 A->B->空闲 周期未累计 1 件。");

            var snapshot = vm.Production.CreateKanbanSnapshot();
            Check(snapshot.Robot_Mes_Info_Data.Robot_Type == Robot_Type_Enum.FANUC
                && snapshot.Robot_Mes_Info_Data.Mes_Weld_State
                && snapshot.Robot_Mes_Info_Data.Robot_Axis is not null
                && Near(snapshot.Robot_Mes_Info_Data.Robot_Axis.J1, 38),
                "FANUC 上报看板快照未包含正确的品牌、焊接状态或最新六轴。");

            // 7. 断线后恢复离线并关闭三维焊接光。
            client.Close();
            await WaitAsync(() => model.Socket_Robot_Connect_State == Socket_Robot_Connect_State_Enum.Disconnected, token);
            Check(!simulation.WeldActive, "FANUC 断线后未关闭三维焊接光。");

            Console.WriteLine("PASS: FANUC TCP loopback framing (split/coalesced), weld state, 6-axis follow, invalid-axis rejection and R-side cycle");
        }
        finally
        {
            server.Sever_End();
        }
    }

    public static async Task RunHeadlessEdgeChecksAsync()
    {
        var config = new File_Int_Model();
        config.Mes_Digital_Simulation.Robot_Model = RobotModelKind.M_20iB_25;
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
            Socket_Robot = Socket_Robot_Protocols_Enum.FANUC,
            UseFramedReceive = true,
            Robot_Info_Model_Data_Delegate = vm.Production.ReceiveRobotFrame,
            Socket_ErrorInfo_delegate = (message, socket) =>
            {
                errors.Enqueue(message);
                vm.Production.HandleRobotError(message, socket);
            }
        };
        server.Server_Strat(IPAddress.Loopback.ToString(), "0");
        Check(server.ServerStarted, "FANUC 边缘测试监听启动失败：" + server.ServerStartError);
        var endpoint = (IPEndPoint)server.Socket_Sever!.LocalEndPoint!;

        try
        {
            // 1. 正常六轴 -> NaN/+INF/-INF/*******/缺轴拒收 -> 9字段与旧版8字段姿态保持 -> 恢复。
            using var first = new TcpClient { NoDelay = true };
            await first.ConnectAsync(endpoint, token);
            var stream = first.GetStream();

            Check(await SendFanucAsync(stream, token, joints: [35, 20, -10, 0, 0, 20]), "FANUC 正常角度未被确认。");
            await WaitAsync(() => MatchesJ1(35), token);
            Check(!await SendFanucAsync(stream, token, joints: [double.NaN, 20, -10, 0, 0, 20]), "FANUC NaN 轴角被错误确认。");
            Check(!await SendFanucAsync(stream, token, joints: [double.PositiveInfinity, 20, -10, 0, 0, 20]), "FANUC +INF 轴角被错误确认。");
            Check(!await SendFanucAsync(stream, token, joints: [double.NegativeInfinity, 20, -10, 0, 0, 20]), "FANUC -INF 轴角被错误确认。");
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                "Mes_Info_Data:FANUC,Unknown,MAIN,R_Side_7,FALSE,FALSE,FALSE,FALSE,FALSE,******,20,0,0,0,0;"), token);
            Check(!(await FanucMesFrameCodec.ReadAckAsync(stream, token)).IsStatus, "FANUC 溢出占位符未被拒绝。");
            Check(!await SendFanucAsync(stream, token, joints: [0]), "FANUC 单轴不完整帧被错误确认。");
            Check(!await SendFanucAsync(stream, token, joints: [1, 2, 3]), "FANUC 三轴不完整帧被错误确认。");
            Check(Near(simulation.Joints[0], 35), "FANUC 无效轴帧改写了最近一次有效角度。");

            Check(await SendFanucAsync(stream, token, weldState: true, joints: null), "FANUC 9 字段无轴状态包未被接受。");
            Check(Near(simulation.Joints[0], 35), "FANUC 9 字段无轴状态包丢失了最近姿态。");
            Check(await SendFanucAsync(stream, token, weldState: null, joints: null), "FANUC 旧版 8 字段状态包未被接受。");
            Check(Near(simulation.Joints[0], 35), "FANUC 旧版 8 字段状态包丢失了最近姿态。");

            Check(await SendFanucAsync(stream, token, joints: [-20, 20, -10, 0, 0, 20]), "FANUC 异常角度后的正常帧未恢复。");
            await WaitAsync(() => MatchesJ1(-20), token);

            // 2. 有限超限角度按 M_20iB_25 模型行程限位 + 显式全零角度进入看板快照。
            Check(await SendFanucAsync(stream, token, joints: [195, 20, -10, 0, 0, 20]), "FANUC 有限超限角度被错误拒绝。");
            if (joints is not null)
            {
                await WaitAsync(() => Near(joints[0].Angle, joints[0].Maximum), token);
            }
            else
            {
                await WaitAsync(() => Near(simulation.Joints[0], 195), token);
                var fanucConfig = RobotConfigurationStore.LoadBuiltIn("M_20iB_25");
                var j1Vm = new JointViewModel(0, fanucConfig.Joints[0]) { Angle = simulation.Joints[0] };
                Check(Near(j1Vm.Angle, fanucConfig.Joints[0].Maximum), "M-20iB/25 模型 J1 未按行程上限限位。");
            }

            Check(await SendFanucAsync(stream, token, weldState: true, joints: [0, 0, 0, 0, 0, 0]), "FANUC 合法零角度被错误拒绝。");
            await WaitAsync(() => MatchesJ1(0), token);
            var snapshot = vm.Production.CreateKanbanSnapshot();
            Check(snapshot.Robot_Mes_Info_Data.Robot_Type == Robot_Type_Enum.FANUC
                && snapshot.Robot_Mes_Info_Data.Mes_Weld_State
                && snapshot.Robot_Mes_Info_Data.Robot_Axis?.J1 == 0,
                "FANUC 上传看板的零角度或焊接状态不是最新有效值。");

            // 3. 多来源切换与断线回收。
            using var second = new TcpClient { NoDelay = true };
            await second.ConnectAsync(endpoint, token);
            Check(await SendFanucAsync(second.GetStream(), token, mode: "Run", weldState: true, joints: [25, 20, -10, 0, 0, 20]),
                "FANUC 第二来源报文未被接受。");
            await WaitAsync(() => MatchesJ1(25), token);
            first.Close();
            await Task.Delay(100, token);
            Check(model.Socket_Robot_Connect_State == Socket_Robot_Connect_State_Enum.Connected,
                "FANUC 旧连接断开把有效新连接误标为离线。");
            second.Close();
            await WaitAsync(() => model.Socket_Robot_Connect_State == Socket_Robot_Connect_State_Enum.Disconnected, token);
            Check(!model.Robot_Work_Time.Timer.IsRunning, "FANUC 最后一个来源断线后作业时间仍在累计。");
            Check(!simulation.WeldActive, "FANUC 最后一个来源断线后三维焊接光未关闭。");

            // 4. 重连与异常帧半周期防护。
            using var reconnect = new TcpClient { NoDelay = true };
            await reconnect.ConnectAsync(endpoint, token);
            var reconnectStream = reconnect.GetStream();
            Check(await SendFanucAsync(reconnectStream, token, joints: [-35, 20, -10, 0, 0, 20]), "FANUC 重连报文未确认。");
            await WaitAsync(() => MatchesJ1(-35), token);
            var completed = model.Robot_Work_ABCD_Number;
            Check(await SendFanucAsync(reconnectStream, token, mode: "Run", workA: true, joints: [-35, 20, -10, 0, 0, 20]),
                "FANUC R 边首区报文未确认。");
            Check(!await SendFanucAsync(reconnectStream, token, mode: "Run", workA: true, joints: [double.NaN, 20, -10, 0, 0, 20]),
                "FANUC 在途 NaN 异常帧被错误接受。");
            Check(await SendFanucAsync(reconnectStream, token, mode: "Run", workB: true, joints: [-35, 20, -10, 0, 0, 20]),
                "FANUC 恢复后 B 区报文未确认。");
            Check(await SendFanucAsync(reconnectStream, token, mode: "Run", joints: [-35, 20, -10, 0, 0, 20]),
                "FANUC 恢复后空闲报文未确认。");
            Check(model.Robot_Work_ABCD_Number == completed, "FANUC 异常帧前后的半周期被误拼接成产品。");

            Check(await SendFanucAsync(reconnectStream, token, mode: "Run", workA: true, joints: [-35, 20, -10, 0, 0, 20]),
                "FANUC 正常重跑 A 区未确认。");
            Check(await SendFanucAsync(reconnectStream, token, mode: "Run", workB: true, joints: [-35, 20, -10, 0, 0, 20]),
                "FANUC 正常重跑 B 区未确认。");
            Check(await SendFanucAsync(reconnectStream, token, mode: "Run", joints: [-35, 20, -10, 0, 0, 20]),
                "FANUC 正常重跑空闲未确认。");
            Check(model.Robot_Work_ABCD_Number == completed + 1, "FANUC 异常帧后完整 A-B 周期未恢复计件。");
            reconnect.Close();
            await WaitAsync(() => model.Socket_Robot_Connect_State == Socket_Robot_Connect_State_Enum.Disconnected, token);

            // 5. FANUC 异常流隔离：断流半包（无 ';'）、缺少 ':'、多余字段（> 15 段）仅关闭异常连接，不影响后续合法连接。
            errors.Clear();
            using (var truncated = new TcpClient { NoDelay = true })
            {
                await truncated.ConnectAsync(endpoint, token);
                var truncatedStream = truncated.GetStream();
                await truncatedStream.WriteAsync(Encoding.ASCII.GetBytes("Mes_Info_Data:FANUC,Run,MAIN"), token);
                truncated.Client.Shutdown(SocketShutdown.Send);
                await WaitClosedAsync(truncatedStream, token);
            }
            await WaitAsync(() => errors.Any(e => e.Contains("未完成的 FANUC 报文", StringComparison.Ordinal)), token);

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
                    "Mes_Info_Data:FANUC,Run,MAIN,R_Side_7,FALSE,FALSE,FALSE,FALSE,FALSE,0,0,0,0,0,0,99;"), token);
                await WaitClosedAsync(extraFields.GetStream(), token);
            }
            await WaitAsync(() => errors.Any(e => e.Contains("未识别的多余字段", StringComparison.Ordinal)), token);

            using (var healthyAfterFaults = new TcpClient { NoDelay = true })
            {
                await healthyAfterFaults.ConnectAsync(endpoint, token);
                Check(await SendFanucAsync(healthyAfterFaults.GetStream(), token, joints: [10, 20, -10, 0, 0, 20]),
                    "FANUC 异常客户端关闭后，新合法连接未恢复正常应答。");
            }
            await WaitAsync(() => model.Socket_Robot_Connect_State == Socket_Robot_Connect_State_Enum.Disconnected, token);

            Console.WriteLine("PASS: FANUC local edge checks (NaN/INF/overflow/partial/legacy/clamp/zero/multi-source/reconnect/malformed-frame isolation)");
        }
        finally
        {
            server.Sever_End();
        }
    }

    private static async Task<bool> SendFanucAsync(
        NetworkStream stream,
        CancellationToken token,
        string mode = "Unknown",
        bool workA = false,
        bool workB = false,
        bool? weldState = false,
        double[]? joints = null)
    {
        byte[] frame = FanucMesFrameCodec.BuildMesInfoFrame(
            mode: mode,
            programName: "MAIN",
            processName: "R_Side_7",
            workA: workA,
            workB: workB,
            weldState: weldState,
            joints: joints);
        await stream.WriteAsync(frame, token);
        var (isStatus, _) = await FanucMesFrameCodec.ReadAckAsync(stream, token);
        return isStatus;
    }

    private static void ExpectInvalidData(Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("非法 FANUC 报文未被拒绝。");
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
        var (isStatus, _) = await FanucMesFrameCodec.ReadAckAsync(stream, token);
        Check(isStatus == expectedStatus, $"FANUC 回执状态不符：期望 {expectedStatus}，实际 {isStatus}。");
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
