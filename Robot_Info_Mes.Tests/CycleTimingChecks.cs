using Robot_Info_Mes.Model;
using Roboto_Socket_Library.Model;
using static Roboto_Socket_Library.Model.Roboto_Socket_Model;

internal static class CycleTimingChecks
{
    public static void Run()
    {
        var single = CreateModel();
        single.Robot_Info_Data = Packet(Robot_Process_Int_Enum.Spot_Surround_1, a: true);
        Thread.Sleep(25);
        single.Robot_Info_Data = Packet(Robot_Process_Int_Enum.Spot_Surround_1);
        CheckRecorded(single, single.Robot_Work_A_Cycle.Timer.Elapsed, "单工位");

        var paired = CreateModel();
        paired.Robot_Info_Data = Packet(Robot_Process_Int_Enum.R_Side_7, a: true);
        Thread.Sleep(25);
        paired.Robot_Info_Data = Packet(Robot_Process_Int_Enum.R_Side_7, b: true);
        Thread.Sleep(25);
        paired.Robot_Info_Data = Packet(Robot_Process_Int_Enum.R_Side_7);
        CheckRecorded(paired, paired.Robot_Work_A_Cycle.Timer.Elapsed + paired.Robot_Work_B_Cycle.Timer.Elapsed, "R 边双工位");

        CheckPairedBidirectionalAndIdleGap();
        CheckPairedOrder();
        CheckSurroundFourChannelIndependent();
        CheckDisconnect();
        CheckShortIdleAndWork();
        CheckLoadFactors();
        CheckModeTimers();
        Console.WriteLine("PASS: exact cycle timing, bidirectional A<->B/C<->D with idle gap, interruption cancellation and finite OEE values.");
    }

    static void CheckPairedBidirectionalAndIdleGap()
    {
        const Robot_Process_Int_Enum process = Robot_Process_Int_Enum.R_Side_9;

        // 1. 现场典型 KUKA R 边流程：A 面完成回位进入双区空闲，再到 B 面完成。
        var aGapB = CreateModel();
        aGapB.Robot_Info_Data = Packet(process, a: true);
        Thread.Sleep(25);
        aGapB.Robot_Info_Data = Packet(process);
        TimeSpan aElapsed = aGapB.Robot_Work_A_Cycle.Timer.Elapsed;
        Check(aElapsed > TimeSpan.Zero
              && !aGapB.Robot_Work_A_Cycle.Timer.IsRunning
              && aGapB.Robot_Work_AB_Cycle.Timer_UI == aElapsed
              && aGapB.Robot_Work_ABCD_Number == 0,
            "R 边 A 面结束后进入空闲间隙时应保留 A 面已用时且暂不计件。");
        Thread.Sleep(20);
        aGapB.Robot_Info_Data = Packet(process, b: true);
        Thread.Sleep(25);
        aGapB.Robot_Info_Data = Packet(process);
        CheckRecorded(aGapB, aElapsed + aGapB.Robot_Work_B_Cycle.Timer.Elapsed, "R 边 A→空闲→B");
        Check(aGapB.Work_Number_Pallets == 1, "R 边 A→空闲→B 完成后栈板计数应 +1。");

        // 第二件的 A→空闲→B 间隙不应把第一件的节拍外空闲时间冲刷或提前截止。
        Thread.Sleep(25);
        aGapB.Robot_Info_Data = Packet(process, a: true);
        double firstOutside = aGapB.Robot_Robot_Time_Outside_List.ElementAtOrDefault(1) ?? 0;
        Check(firstOutside > 0, "第一件 R 边完成后进入第二件 A 面应记录两件之间的节拍外时间。");
        Thread.Sleep(20);
        aGapB.Robot_Info_Data = Packet(process);
        Check(!aGapB.Robot_Time_Outside.Timer.IsRunning
              && (aGapB.Robot_Robot_Time_Outside_List.ElementAtOrDefault(1) ?? 0) == firstOutside,
            "第二件 A↔B 之间的单件内部空闲不应启动或覆盖节拍外时间。");
        aGapB.Robot_Info_Data = Packet(process, b: true);
        Thread.Sleep(20);
        aGapB.Robot_Info_Data = Packet(process);
        Check(aGapB.Robot_Work_ABCD_Number == 2 && aGapB.Work_Number_Pallets == 2, "第二件 A→空闲→B 完成后总产量与栈板计数应分别为 2。");

        // 2. 反向 B → A（无间隙）及 B → 空闲 → A（带间隙）。
        var bDirectA = CreateModel();
        bDirectA.Robot_Info_Data = Packet(process, b: true);
        Thread.Sleep(20);
        bDirectA.Robot_Info_Data = Packet(process, a: true);
        Thread.Sleep(20);
        bDirectA.Robot_Info_Data = Packet(process);
        CheckRecorded(bDirectA, bDirectA.Robot_Work_A_Cycle.Timer.Elapsed + bDirectA.Robot_Work_B_Cycle.Timer.Elapsed, "R 边 B→A");

        var bGapA = CreateModel();
        bGapA.Robot_Info_Data = Packet(process, b: true);
        Thread.Sleep(25);
        bGapA.Robot_Info_Data = Packet(process);
        TimeSpan bElapsed = bGapA.Robot_Work_B_Cycle.Timer.Elapsed;
        Check(bElapsed > TimeSpan.Zero
              && !bGapA.Robot_Work_B_Cycle.Timer.IsRunning
              && bGapA.Robot_Work_AB_Cycle.Timer_UI == bElapsed
              && bGapA.Robot_Work_ABCD_Number == 0,
            "R 边 B 面结束后进入空闲间隙时应保留 B 面已用时且暂不计件。");
        Thread.Sleep(20);
        bGapA.Robot_Info_Data = Packet(process, a: true);
        Thread.Sleep(25);
        bGapA.Robot_Info_Data = Packet(process);
        CheckRecorded(bGapA, bGapA.Robot_Work_A_Cycle.Timer.Elapsed + bElapsed, "R 边 B→空闲→A");

        // 3. CD 通道支持 C→空闲→D 与 D→空闲→C，且 AB 与 CD 交错时互不干扰。
        var cdModel = CreateModel();
        cdModel.Robot_Info_Data = Packet(process, c: true);
        Thread.Sleep(20);
        cdModel.Robot_Info_Data = Packet(process);
        TimeSpan cElapsed = cdModel.Robot_Work_C_Cycle.Timer.Elapsed;
        cdModel.Robot_Info_Data = Packet(process, d: true);
        Thread.Sleep(20);
        cdModel.Robot_Info_Data = Packet(process);
        TimeSpan cdTotal = cElapsed + cdModel.Robot_Work_D_Cycle.Timer.Elapsed;
        Check(cdModel.Robot_Work_ABCD_Number == 1
              && cdModel.Robot_Work_CD_Cycle.Timer_UI == cdTotal
              && cdModel.Robot_Work_ABCD_Cycle_List.ElementAtOrDefault(1) == cdTotal.TotalSeconds,
            "CD 通道 C→空闲→D 未正确累计并记录节拍。");

        cdModel.Robot_Info_Data = Packet(process, d: true);
        Thread.Sleep(20);
        cdModel.Robot_Info_Data = Packet(process);
        TimeSpan dElapsed = cdModel.Robot_Work_D_Cycle.Timer.Elapsed;
        cdModel.Robot_Info_Data = Packet(process, c: true);
        Thread.Sleep(20);
        cdModel.Robot_Info_Data = Packet(process);
        TimeSpan dcTotal = cdModel.Robot_Work_C_Cycle.Timer.Elapsed + dElapsed;
        Check(cdModel.Robot_Work_ABCD_Number == 2
              && cdModel.Robot_Work_CD_Cycle.Timer_UI == dcTotal,
            "CD 通道 D→空闲→C 未正确累计并记录节拍。");

        var interleaved = CreateModel();
        interleaved.Robot_Info_Data = Packet(process, a: true);
        Thread.Sleep(15);
        interleaved.Robot_Info_Data = Packet(process);
        interleaved.Robot_Info_Data = Packet(process, c: true);
        Thread.Sleep(15);
        interleaved.Robot_Info_Data = Packet(process);
        interleaved.Robot_Info_Data = Packet(process, b: true);
        Thread.Sleep(15);
        interleaved.Robot_Info_Data = Packet(process);
        interleaved.Robot_Info_Data = Packet(process, d: true);
        Thread.Sleep(15);
        interleaved.Robot_Info_Data = Packet(process);
        Check(interleaved.Robot_Work_ABCD_Number == 2 && interleaved.Robot_Work_ABCD_Cycle_List.Count == 3,
            "AB 与 CD 交错穿插完成两件时应保留两件计数与两条独立节拍。");

        // 4. 同侧重做后仍能与另一侧正常成对计 1 件（A→空闲→A→空闲→B→空闲）。
        var redoA = CreateModel();
        redoA.Robot_Info_Data = Packet(process, a: true);
        Thread.Sleep(35);
        redoA.Robot_Info_Data = Packet(process);
        redoA.Robot_Info_Data = Packet(process, a: true);
        Thread.Sleep(15);
        redoA.Robot_Info_Data = Packet(process);
        TimeSpan secondA = redoA.Robot_Work_A_Cycle.Timer.Elapsed;
        Check(redoA.Robot_Work_ABCD_Number == 0 && redoA.Robot_Work_AB_Cycle.Timer_UI == secondA,
            "单侧连续重做在未经过另一侧时不应计件且应保留最新单侧计时。");
        redoA.Robot_Info_Data = Packet(process, b: true);
        Thread.Sleep(15);
        redoA.Robot_Info_Data = Packet(process);
        CheckRecorded(redoA, secondA + redoA.Robot_Work_B_Cycle.Timer.Elapsed, "A重做后接B");
    }

    static void CheckPairedOrder()
    {
        const Robot_Process_Int_Enum process = Robot_Process_Int_Enum.R_Side_7;
        var repeated = CreateModel();
        foreach (var packet in new[] { Packet(process, a: true), Packet(process, a: true),
                     Packet(process, b: true), Packet(process, b: true), Packet(process), Packet(process) })
            repeated.Robot_Info_Data = packet;
        Check(repeated.Robot_Work_ABCD_Number == 1, "重复有效电平不应重复计件。");

        // 验证半件等待（仅单侧A / 仅单侧B）未完成配对前不计件，收到另一侧后才完成计 1 件。
        foreach (bool startWithA in new[] { true, false })
        {
            var halfOnly = CreateModel();
            halfOnly.Robot_Info_Data = Packet(process, a: startWithA, b: !startWithA);
            halfOnly.Robot_Info_Data = Packet(process);
            Check(halfOnly.Robot_Work_ABCD_Number == 0
                  && !halfOnly.Robot_Work_A_Cycle.Timer.IsRunning
                  && !halfOnly.Robot_Work_B_Cycle.Timer.IsRunning,
                $"仅单侧{(startWithA ? "A" : "B")}后进入空闲不应提前计件，也不应继续计时。");

            halfOnly.Robot_Info_Data = Packet(process, a: !startWithA, b: startWithA);
            halfOnly.Robot_Info_Data = Packet(process);
            Check(halfOnly.Robot_Work_ABCD_Number == 1,
                $"仅单侧{(startWithA ? "A" : "B")}在收到另一侧并回到空闲后未能完成计件。");
        }

        (string Name, Robot_Mes_Info_Data_Receive[] Packets)[] cancelled =
        [
            ("A-B-A回跳", [Packet(process, a: true), Packet(process, b: true), Packet(process, a: true), Packet(process)]),
            ("B-A-B回跳", [Packet(process, b: true), Packet(process, a: true), Packet(process, b: true), Packet(process)]),
            ("A-空闲-B-A回跳", [Packet(process, a: true), Packet(process), Packet(process, b: true), Packet(process, a: true), Packet(process)]),
            ("B-空闲-A-B回跳", [Packet(process, b: true), Packet(process), Packet(process, a: true), Packet(process, b: true), Packet(process)]),
            ("双侧同时有效", [Packet(process, a: true), Packet(process, a: true, b: true), Packet(process, b: true), Packet(process)]),
            ("故障结束", [Packet(process, a: true), Packet(process, b: true), Packet(process, mode: KUKA_Mode_OP_Enum.Error)]),
            ("半件等待期故障", [Packet(process, a: true), Packet(process), Packet(process, mode: KUKA_Mode_OP_Enum.Error)]),
            ("模式中断", [Packet(process, a: true), Packet(process, a: true, mode: KUKA_Mode_OP_Enum.T1), Packet(process, b: true), Packet(process)]),
            ("工艺号变化", [Packet(process, a: true), Packet(Robot_Process_Int_Enum.Spot_Surround_1, a: true),
                Packet(process, b: true), Packet(process)])
        ];
        foreach (var scenario in cancelled)
        {
            var model = CreateModel();
            foreach (var packet in scenario.Packets) model.Robot_Info_Data = packet;
            Check(model.Robot_Work_ABCD_Number == 0, $"{scenario.Name}错误计为完整产品。");
            Check(!model.Robot_Work_A_Cycle.Timer.IsRunning && !model.Robot_Work_B_Cycle.Timer.IsRunning,
                $"{scenario.Name}取消后仍在累计节拍。");
            model.Robot_Info_Data = Packet(process);
            model.Robot_Info_Data = Packet(process, a: true);
            model.Robot_Info_Data = Packet(process, b: true);
            model.Robot_Info_Data = Packet(process);
            Check(model.Robot_Work_ABCD_Number == 1, $"{scenario.Name}后下一件正常产品无法恢复计件。");
        }

        // 验证半件等待期发生故障并清除后，随后单独收到 B 面不会与故障前 A 面拼接计件，需重新完整 B→A 才计 1 件。
        var halfGapError = CreateModel();
        halfGapError.Robot_Info_Data = Packet(process, a: true);
        Thread.Sleep(20);
        halfGapError.Robot_Info_Data = Packet(process);
        halfGapError.Robot_Info_Data = Packet(process, mode: KUKA_Mode_OP_Enum.Error);
        Check(halfGapError.Robot_Work_AB_Cycle.Timer_UI == TimeSpan.Zero, "半件等待期发生故障后应清除前一面耗时。");
        halfGapError.Robot_Info_Data = Packet(process, b: true);
        halfGapError.Robot_Info_Data = Packet(process);
        Check(halfGapError.Robot_Work_ABCD_Number == 0 && halfGapError.Robot_Work_A_Cycle.Timer_UI == TimeSpan.Zero,
            "半件等待期故障清除后仅收到 B 面不应与故障前 A 面拼接计件。");
        halfGapError.Robot_Info_Data = Packet(process, a: true);
        halfGapError.Robot_Info_Data = Packet(process);
        Check(halfGapError.Robot_Work_ABCD_Number == 1, "半件等待期故障后新开始的 B→A 周期应正常计 1 件。");

        // 验证半件等待期断线重连后，不能继续把断线前旧半件拼成一整件。
        var halfGapDisconnect = CreateModel();
        halfGapDisconnect.Robot_Info_Data = Packet(process, a: true);
        halfGapDisconnect.Robot_Info_Data = Packet(process);
        halfGapDisconnect.Socket_Robot_Connect_State = Socket_Robot_Connect_State_Enum.Disconnected;
        halfGapDisconnect.Socket_Robot_Connect_State = Socket_Robot_Connect_State_Enum.Connected;
        halfGapDisconnect.Robot_Info_Data = Packet(process, b: true);
        halfGapDisconnect.Robot_Info_Data = Packet(process);
        Check(halfGapDisconnect.Robot_Work_ABCD_Number == 0 && halfGapDisconnect.Robot_Work_AB_Cycle.Timer_UI == TimeSpan.Zero,
            "半件等待期断线重连后不应将旧半件与新半件拼接计件。");

        var simultaneous = CreateModel();
        simultaneous.Robot_Info_Data = Packet(process, a: true, c: true);
        simultaneous.Robot_Info_Data = Packet(process, b: true, d: true);
        simultaneous.Robot_Info_Data = Packet(process);
        Check(simultaneous.Robot_Work_ABCD_Number == 2 && simultaneous.Robot_Work_ABCD_Cycle_List.Count == 3,
            "AB和CD同包完成应保留两件和两条独立节拍。");
    }

    static void CheckSurroundFourChannelIndependent()
    {
        Robot_Process_Int_Enum[] surrounds =
        [
            Robot_Process_Int_Enum.Panel_Surround_7,
            Robot_Process_Int_Enum.Panel_Surround_8,
            Robot_Process_Int_Enum.Panel_Surround_9,
            Robot_Process_Int_Enum.Spot_Surround_1,
            Robot_Process_Int_Enum.Spot_Surround_2
        ];

        // 1. 全部 5 个围边工艺 A、B、C、D 各自独立计件并写入对应区节拍显示。
        foreach (var process in surrounds)
        {
            var model = CreateModel();
            var channels = new (string Name, Func<Robot_Mes_Info_Data_Receive> On, Func<Time_Model> ChannelTimer, Func<Time_Model> DisplayTimer)[]
            {
                ("A", () => Packet(process, a: true), () => model.Robot_Work_A_Cycle, () => model.Robot_Work_AB_Cycle),
                ("B", () => Packet(process, b: true), () => model.Robot_Work_B_Cycle, () => model.Robot_Work_AB_Cycle),
                ("C", () => Packet(process, c: true), () => model.Robot_Work_C_Cycle, () => model.Robot_Work_CD_Cycle),
                ("D", () => Packet(process, d: true), () => model.Robot_Work_D_Cycle, () => model.Robot_Work_CD_Cycle)
            };
            int expectedCount = 0;
            foreach (var ch in channels)
            {
                model.Robot_Info_Data = ch.On();
                Thread.Sleep(15);
                model.Robot_Info_Data = Packet(process);
                expectedCount++;
                TimeSpan elapsed = ch.ChannelTimer().Timer.Elapsed;
                Check(elapsed > TimeSpan.Zero
                      && ch.DisplayTimer().Timer_UI == elapsed
                      && model.Robot_Work_ABCD_Number == expectedCount
                      && model.Work_Number_Pallets == expectedCount
                      && model.Robot_Work_ABCD_Cycle_List.ElementAtOrDefault(expectedCount) == elapsed.TotalSeconds,
                    $"{process} 通道 {ch.Name} 未独立计件并更新对应区节拍。");
            }
            model.CancelActiveCycles();
        }

        // 2. 同包同时完成 A+B 或 C+D 时分别写入两个独立样本索引且产量/栈板均 +2。
        const Robot_Process_Int_Enum sampleProcess = Robot_Process_Int_Enum.Panel_Surround_9;
        var abSimultaneous = CreateModel();
        abSimultaneous.Robot_Info_Data = Packet(sampleProcess, a: true, b: true);
        Thread.Sleep(15);
        abSimultaneous.Robot_Info_Data = Packet(sampleProcess);
        Check(abSimultaneous.Robot_Work_ABCD_Number == 2
              && abSimultaneous.Work_Number_Pallets == 2
              && abSimultaneous.Robot_Work_ABCD_Cycle_List.Count == 3
              && (abSimultaneous.Robot_Work_ABCD_Cycle_List[1] ?? 0) > 0
              && (abSimultaneous.Robot_Work_ABCD_Cycle_List[2] ?? 0) > 0,
            "围边工艺 A+B 同包完成未分别记录两条独立节拍样本。");

        var cdSimultaneous = CreateModel();
        cdSimultaneous.Robot_Info_Data = Packet(sampleProcess, c: true, d: true);
        Thread.Sleep(15);
        cdSimultaneous.Robot_Info_Data = Packet(sampleProcess);
        Check(cdSimultaneous.Robot_Work_ABCD_Number == 2
              && cdSimultaneous.Work_Number_Pallets == 2
              && cdSimultaneous.Robot_Work_ABCD_Cycle_List.Count == 3
              && (cdSimultaneous.Robot_Work_ABCD_Cycle_List[1] ?? 0) > 0
              && (cdSimultaneous.Robot_Work_ABCD_Cycle_List[2] ?? 0) > 0,
            "围边工艺 C+D 同包完成未分别记录两条独立节拍样本。");

        // 3. B/D 通道在途中切换 T1/Error 或断线应作废不计件，回零解锁后下一轮恢复计件。
        foreach (bool isB in new[] { true, false })
        {
            foreach (var abortMode in new[] { KUKA_Mode_OP_Enum.T1, KUKA_Mode_OP_Enum.Error })
            {
                var abortedModel = CreateModel();
                abortedModel.Robot_Info_Data = Packet(sampleProcess, b: isB, d: !isB);
                Thread.Sleep(15);
                abortedModel.Robot_Info_Data = Packet(sampleProcess, b: isB, d: !isB, mode: abortMode);
                abortedModel.Robot_Info_Data = Packet(sampleProcess, b: isB, d: !isB);
                abortedModel.Robot_Info_Data = Packet(sampleProcess);
                Check(abortedModel.Robot_Work_ABCD_Number == 0
                      && !abortedModel.Robot_Work_B_Cycle.Timer.IsRunning
                      && !abortedModel.Robot_Work_D_Cycle.Timer.IsRunning,
                    $"围边通道 {(isB ? "B" : "D")} 在 {abortMode} 中断后不应计件或继续计时。");
                abortedModel.Robot_Info_Data = Packet(sampleProcess, b: isB, d: !isB);
                abortedModel.Robot_Info_Data = Packet(sampleProcess);
                Check(abortedModel.Robot_Work_ABCD_Number == 1,
                    $"围边通道 {(isB ? "B" : "D")} 在 {abortMode} 中断回零后未能恢复计件。");
            }

            var disconnectedModel = CreateModel();
            disconnectedModel.Robot_Info_Data = Packet(sampleProcess, b: isB, d: !isB);
            Thread.Sleep(15);
            disconnectedModel.Socket_Robot_Connect_State = Socket_Robot_Connect_State_Enum.Disconnected;
            disconnectedModel.Socket_Robot_Connect_State = Socket_Robot_Connect_State_Enum.Connected;
            var displayAfterDisconnect = isB ? disconnectedModel.Robot_Work_AB_Cycle.Timer_UI : disconnectedModel.Robot_Work_CD_Cycle.Timer_UI;
            Check(displayAfterDisconnect == TimeSpan.Zero, $"围边通道 {(isB ? "B" : "D")} 断线后应清零显示节拍。");
            disconnectedModel.Robot_Info_Data = Packet(sampleProcess, b: isB, d: !isB);
            disconnectedModel.Robot_Info_Data = Packet(sampleProcess);
            Check(disconnectedModel.Robot_Work_ABCD_Number == 0, $"围边通道 {(isB ? "B" : "D")} 断线重连后高电平未回零不应计件。");
            disconnectedModel.Robot_Info_Data = Packet(sampleProcess, b: isB, d: !isB);
            disconnectedModel.Robot_Info_Data = Packet(sampleProcess);
            Check(disconnectedModel.Robot_Work_ABCD_Number == 1, $"围边通道 {(isB ? "B" : "D")} 断线恢复后下一轮未正常计件。");
        }

        // 4. 围边工艺 B/D 运行时计入实时负荷率；非围边 Panel_Welding_1 仍忽略 B/D。
        var factors = new Work_Factor_Seried_Model();
        var loadModel = CreateModel();
        loadModel.Robot_Info_Data = Packet(sampleProcess, b: true);
        loadModel.Robot_Work_B_Cycle.Timer_UI = TimeSpan.FromSeconds(12);
        Check(factors.Get_Work_Cycle_Load_Factor(sampleProcess, ref loadModel.Robot_Work_A_Cycle, ref loadModel.Robot_Work_B_Cycle, ref loadModel.Robot_Work_C_Cycle, ref loadModel.Robot_Work_D_Cycle, 30) == 40,
            "围边工艺 B 通道运行时未计入实时节拍负荷率。");
        loadModel.Robot_Info_Data = Packet(sampleProcess, d: true);
        loadModel.Robot_Work_D_Cycle.Timer_UI = TimeSpan.FromSeconds(18);
        Check(factors.Get_Work_Cycle_Load_Factor(sampleProcess, ref loadModel.Robot_Work_A_Cycle, ref loadModel.Robot_Work_B_Cycle, ref loadModel.Robot_Work_C_Cycle, ref loadModel.Robot_Work_D_Cycle, 30) == 60,
            "围边工艺 D 通道运行时未计入实时节拍负荷率。");
        loadModel.CancelActiveCycles();

        var nonSurround = CreateModel();
        nonSurround.Robot_Info_Data = Packet(Robot_Process_Int_Enum.Panel_Welding_1, b: true);
        Thread.Sleep(15);
        nonSurround.Robot_Info_Data = Packet(Robot_Process_Int_Enum.Panel_Welding_1);
        nonSurround.Robot_Info_Data = Packet(Robot_Process_Int_Enum.Panel_Welding_1, d: true);
        Thread.Sleep(15);
        nonSurround.Robot_Info_Data = Packet(Robot_Process_Int_Enum.Panel_Welding_1);
        Check(nonSurround.Robot_Work_ABCD_Number == 0, "非围边工艺 Panel_Welding_1 应继续忽略 B/D 信号。");
    }

    static void CheckDisconnect()
    {
        foreach (var process in new[] { Robot_Process_Int_Enum.Spot_Surround_1, Robot_Process_Int_Enum.R_Side_7 })
        {
            var model = CreateModel();
            model.Robot_Info_Data = Packet(process, a: true);
            Thread.Sleep(20);
            model.Socket_Robot_Connect_State = Socket_Robot_Connect_State_Enum.Disconnected;
            var work = model.Robot_Work_Time.Timer.Elapsed;
            Thread.Sleep(25);
            Check(!model.Robot_Work_A_Cycle.Timer.IsRunning && model.Robot_Work_Time.Timer.Elapsed == work,
                "断线期间继续累计工位或作业时间。");
            model.Socket_Robot_Connect_State = Socket_Robot_Connect_State_Enum.Connected;
            model.Robot_Info_Data = Packet(process, b: process == Robot_Process_Int_Enum.R_Side_7);
            model.Robot_Info_Data = Packet(process);
            Check(model.Robot_Work_ABCD_Number == 0, "重连后首帧把断线前的半件计入产量。");
            model.Robot_Info_Data = Packet(process, a: true);
            if (process == Robot_Process_Int_Enum.R_Side_7) model.Robot_Info_Data = Packet(process, b: true);
            model.Robot_Info_Data = Packet(process);
            Check(model.Robot_Work_ABCD_Number == 1, "断线重连后的正常产品不能恢复计件。");
        }
    }

    static void CheckShortIdleAndWork()
    {
        const Robot_Process_Int_Enum process = Robot_Process_Int_Enum.Spot_Surround_1;
        var model = CreateModel();
        model.Robot_Info_Data = Packet(process, a: true);
        Thread.Sleep(25);
        model.Robot_Info_Data = Packet(process);
        Check(model.Robot_Work_Time.Timer_UI > TimeSpan.Zero, "短作业未采样实际用时。");
        Thread.Sleep(30);
        model.Robot_Info_Data = Packet(process, a: true);
        Check(model.Robot_Robot_Time_Outside_List.ElementAtOrDefault(1) > 0,
            "两件之间的短空闲被记为零秒。");
        model.CancelActiveCycles();
    }

    static void CheckLoadFactors()
    {
        var factors = new Work_Factor_Seried_Model();
        Check(factors.Get_Work_Availability_Factor(10, 0) == 0
              && factors.Get_Work_Availability_Factor(-1, 10) == 0
              && factors.Get_Work_Availability_Factor(double.NaN, 10) == 0,
            "无效时间稼动率应显示零。");
        Check(factors.Get_Work_Performance_Factor(30, 1, 0) == 0
              && factors.Get_Work_Performance_Factor(0, 1, 30) == 0
              && factors.Get_Work_Performance_Factor(double.PositiveInfinity, 1, 30) == 0,
            "无效性能稼动率应显示零。");
        Check(factors.Get_Work_Availability_Factor(50, 100) == 50
              && factors.Get_Work_Performance_Factor(30, 1, 60) == 50,
            "有效OEE样本计算被改变。");
        var model = CreateModel();
        model.Robot_Info_Data = Packet(Robot_Process_Int_Enum.Spot_Surround_2, a: true);
        model.Robot_Work_A_Cycle.Timer_UI = TimeSpan.FromSeconds(15);
        var value = factors.Get_Work_Cycle_Load_Factor(Robot_Process_Int_Enum.Spot_Surround_2,
            ref model.Robot_Work_A_Cycle, ref model.Robot_Work_B_Cycle,
            ref model.Robot_Work_C_Cycle, ref model.Robot_Work_D_Cycle, 30);
        Check(value == 50, "光华激光围边的实时负荷没有使用当前节拍。");
        value = factors.Get_Work_Cycle_Load_Factor(Robot_Process_Int_Enum.Spot_Surround_2,
            ref model.Robot_Work_A_Cycle, ref model.Robot_Work_B_Cycle,
            ref model.Robot_Work_C_Cycle, ref model.Robot_Work_D_Cycle, 0);
        Check(value == 0, "零标准节拍错误显示为满负荷。");
        model.CancelActiveCycles();
    }

    static void CheckModeTimers()
    {
        foreach (var previousMode in new[] { KUKA_Mode_OP_Enum.T1, KUKA_Mode_OP_Enum.Error })
        foreach (var nextMode in Enum.GetValues<KUKA_Mode_OP_Enum>())
        {
            if (previousMode == nextMode) continue;
            var model = CreateModel();
            model.Robot_Run_Time.Start();
            model.Robot_Info_Data = Packet(Robot_Process_Int_Enum.R_Side_7, mode: previousMode);
            Thread.Sleep(20);
            model.Robot_Info_Data = Packet(Robot_Process_Int_Enum.R_Side_7, mode: nextMode);

            var stopped = previousMode == KUKA_Mode_OP_Enum.T1 ? model.Robot_Debug_Time : model.Robot_Error_Time;
            var stoppedTotal = previousMode == KUKA_Mode_OP_Enum.T1 ? model.Robot_Debug_All_Time : model.Robot_Error_All_Time;
            Check(stopped.Timer_UI > TimeSpan.Zero && stopped.Timer_UI == stopped.Timer.Elapsed
                  && stoppedTotal.Timer_UI > TimeSpan.Zero && stoppedTotal.Timer_UI == stoppedTotal.Timer.Elapsed,
                $"{previousMode}切到{nextMode}时丢失最后一段模式时长。");
            var elapsed = stopped.Timer.Elapsed;
            Thread.Sleep(20);
            Check(stopped.Timer.Elapsed == elapsed && !stopped.Timer.IsRunning,
                $"{previousMode}切到{nextMode}后仍在累计上一模式。");
            Check(model.Robot_Debug_Time.Timer.IsRunning == (nextMode == KUKA_Mode_OP_Enum.T1)
                  && model.Robot_Error_Time.Timer.IsRunning == (nextMode == KUKA_Mode_OP_Enum.Error),
                $"{nextMode}的调试与故障计时状态错误。");
            Check(model.Robot_Run_Time.Timer.IsRunning && model.Robot_Work_ABCD_Number == 0,
                "模式切换影响软件运行时间或产生了产量。");
            model.CancelActiveCycles();
            model.Robot_Run_Time.Stop();
        }
    }

    static Mes_Robot_Info_Model CreateModel() => new()
    {
        Socket_Robot_Connect_State = Socket_Robot_Connect_State_Enum.Connected
    };

    static Robot_Mes_Info_Data_Receive Packet(Robot_Process_Int_Enum process, bool a = false, bool b = false,
        bool c = false, bool d = false, KUKA_Mode_OP_Enum mode = KUKA_Mode_OP_Enum.Run) => new()
    {
        Mes_Robot_Mode = mode,
        Robot_Process_Int = process,
        Mes_Work_A_State = a,
        Mes_Work_B_State = b,
        Mes_Work_C_State = c,
        Mes_Work_D_State = d
    };

    static void CheckRecorded(Mes_Robot_Info_Model model, TimeSpan elapsed, string station)
    {
        // 同步发送边沿，Dispatcher 没有机会刷新，结果必须来自实际计时而非界面缓存。
        if (model.Robot_Work_ABCD_Number != 1
            || elapsed <= TimeSpan.Zero
            || model.Robot_Work_AB_Cycle.Timer_UI != elapsed
            || model.Robot_Work_ABCD_Cycle_List.ElementAtOrDefault(1) != elapsed.TotalSeconds)
        {
            throw new InvalidOperationException($"{station}未按实际经过时间记录并显示节拍。");
        }
    }

    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
