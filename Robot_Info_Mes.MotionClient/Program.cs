using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using System.Xml.Linq;

namespace Robot_Info_Mes.MotionClient;

/// <summary>向本机 MES 发送 KUKA/ABB/FANUC/川崎 六轴测试报文的命令行客户端入口。</summary>
internal static class Program
{
    /// <summary>解析命令行或本地 MES 配置并启动 KUKA/ABB/FANUC/川崎 六轴测试报文发送。</summary>
    static async Task<int> Main(string[] args)
    {
        if (args is ["--help"] or ["-h"])
        {
            Console.WriteLine("用法：Robot_Info_Mes.MotionClient [端口] [秒数] [MES 地址] [协议: KUKA|ABB|FANUC|KAWASAKI]");
            Console.WriteLine("默认连接本机 MES，自动读取配置中的端口与协议（KUKA、ABB、FANUC 或 川崎），发送 20 秒。");
            return 0;
        }

        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cancellation.Cancel();
        };

        try
        {
            var (configPort, configProtocol) = GetLocalMesSettings();
            var port = args.Length > 0 ? int.Parse(args[0], CultureInfo.InvariantCulture) : configPort;
            var seconds = args.Length > 1 ? int.Parse(args[1], CultureInfo.InvariantCulture) : 20;
            var host = args.Length > 2 ? args[2] : "127.0.0.1";
            var protocol = args.Length > 3 ? NormalizeProtocol(args[3]) : configProtocol;
            if (args.Length > 4 || port is < 1 or > 65535 || seconds is < 1 or > 600
                || string.IsNullOrWhiteSpace(host) || protocol is not ("KUKA" or "ABB" or "FANUC" or "KAWASAKI"))
            {
                throw new ArgumentException("请指定有效端口（1～65535）、测试秒数（1～600）、MES 地址和协议（KUKA、ABB、FANUC 或 KAWASAKI）。");
            }

            if (protocol == "ABB")
                await MesJointSender.RunAbbAsync(host, port, TimeSpan.FromSeconds(seconds), Console.WriteLine, cancellation.Token);
            else if (protocol == "FANUC")
                await MesJointSender.RunFanucAsync(host, port, TimeSpan.FromSeconds(seconds), Console.WriteLine, cancellation.Token);
            else if (protocol == "KAWASAKI")
                await MesJointSender.RunKawasakiAsync(host, port, TimeSpan.FromSeconds(seconds), Console.WriteLine, cancellation.Token);
            else
                await MesJointSender.RunAsync(host, port, TimeSpan.FromSeconds(seconds), Console.WriteLine, cancellation.Token);

            return 0;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            Console.WriteLine("已停止发送。");
            return 0;
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("连接或等待 MES 确认超时，请检查采集端和端口。");
            return 1;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"MES 测试失败：{error.Message}");
            return 1;
        }
    }

    /// <summary>从 ProgramData 中的 MES 配置文件读取监听端口及当前启用的机器人协议。</summary>
    static (int Port, string Protocol) GetLocalMesSettings()
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "HanGao", "Robot_Info_Mes", "Configs", "Configs_Data.Xml");
        if (!File.Exists(path)) return (6000, "KUKA");

        var config = XDocument.Load(path).Root;
        var parameters = config?.Element("Mes_Run_Parameters");
        var protocol = NormalizeProtocol((string?)parameters?.Element("Socket_Robot_Model") ?? "KUKA");
        if ((string?)config?.Element("Window_Startup_Type") is "Server"
            || protocol is not ("KUKA" or "ABB" or "FANUC" or "KAWASAKI"))
            throw new InvalidOperationException("请在 MES 中启用采集端以及 KUKA、ABB、FANUC 或 川崎 机器人通讯。");
        return ((int?)parameters?.Element("Sever_Socket_Port") ?? 6000, protocol);
    }

    /// <summary>将配置枚举名（如“川崎”）与命令行别名统一归一化为大写协议标识。</summary>
    private static string NormalizeProtocol(string value)
    {
        var trimmed = value.Trim();
        return string.Equals(trimmed, "川崎", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "KAWASAKI", StringComparison.OrdinalIgnoreCase)
            ? "KAWASAKI"
            : trimmed.ToUpperInvariant();
    }
}

/// <summary>ABB 二进制 MES 报文编码与 8 字节回执读取工具，与 ABB HG_Socket.sys 保持逐字节一致。</summary>
public static class AbbMesFrameCodec
{
    /// <summary>组装 ABB 长度前缀二进制 MES 帧；weldState 为 null 时生成旧版 9 字段帧。</summary>
    public static byte[] BuildMesInfoFrame(
        string mode = "Unknown",
        string programName = "T_ROB1",
        string processName = "R_Side_7",
        bool workA = false,
        bool workB = false,
        bool workC = false,
        bool workD = false,
        bool? weldState = false,
        float[]? joints = null,
        string visionModel = "Mes_Info_Data",
        string robotType = "ABB")
    {
        using var payload = new MemoryStream(160);

        WriteAsciiField(payload, visionModel);
        WriteAsciiField(payload, robotType);
        WriteAsciiField(payload, mode);
        WriteAsciiField(payload, programName);
        WriteAsciiField(payload, workA ? "TRUE" : "FALSE");
        WriteAsciiField(payload, workB ? "TRUE" : "FALSE");
        WriteAsciiField(payload, workC ? "TRUE" : "FALSE");
        WriteAsciiField(payload, workD ? "TRUE" : "FALSE");
        WriteAsciiField(payload, processName);

        if (weldState.HasValue)
        {
            WriteAsciiField(payload, weldState.Value ? "TRUE" : "FALSE");
            if (joints is not null)
            {
                Span<byte> floatBytes = stackalloc byte[4];
                foreach (float angle in joints)
                {
                    BinaryPrimitives.WriteSingleLittleEndian(floatBytes, angle);
                    payload.Write(floatBytes);
                }
            }
        }

        int totalLength = checked((int)payload.Length + 2);
        if (totalLength > ushort.MaxValue)
            throw new InvalidOperationException($"ABB 帧长度超出 UInt16 上限：{totalLength}。");

        byte[] frame = new byte[totalLength];
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(0, 2), (ushort)totalLength);
        payload.Position = 0;
        payload.ReadExactly(frame, 2, (int)payload.Length);
        return frame;
    }

    /// <summary>读取服务端返回的固定 8 字节 ABB 回执（IsStatus DINT + Socket_Polling_Time DINT）。</summary>
    public static async Task<(bool IsStatus, int PollingSeconds)> ReadAckAsync(
        NetworkStream stream, CancellationToken cancellation)
    {
        byte[] ack = new byte[8];
        int received = 0;
        while (received < ack.Length)
        {
            int count = await stream.ReadAsync(ack.AsMemory(received, ack.Length - received), cancellation);
            if (count == 0) throw new IOException("MES 在返回 ABB 确认前关闭了连接。");
            received += count;
        }

        int status = BinaryPrimitives.ReadInt32LittleEndian(ack.AsSpan(0, 4));
        int pollingSeconds = BinaryPrimitives.ReadInt32LittleEndian(ack.AsSpan(4, 4));
        return (status == 1, pollingSeconds);
    }

    /// <summary>按 UInt16 小端长度前缀编码写入单个 ASCII 字段。</summary>
    private static void WriteAsciiField(Stream target, string value)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(value);
        Span<byte> lengthBytes = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(lengthBytes, checked((ushort)bytes.Length));
        target.Write(lengthBytes);
        if (bytes.Length > 0) target.Write(bytes);
    }
}

/// <summary>FANUC ASCII 文本 MES 报文编码与 8 字节回执读取工具，与 Roboto_Socket_Library/Fanuc_Socket/HIGOLD_MES.KL 保持一致。</summary>
public static class FanucMesFrameCodec
{
    /// <summary>组装 FANUC 分号结束 ASCII MES 帧；weldState 为 null 时生成旧版 8 字段帧。</summary>
    public static byte[] BuildMesInfoFrame(
        string mode = "Unknown",
        string programName = "MAIN",
        string processName = "R_Side_7",
        bool workA = false,
        bool workB = false,
        bool workC = false,
        bool workD = false,
        bool? weldState = false,
        double[]? joints = null,
        string visionModel = "Mes_Info_Data",
        string robotType = "FANUC")
    {
        var sb = new StringBuilder(160);
        sb.Append(visionModel).Append(':');
        sb.Append(robotType).Append(',');
        sb.Append(mode).Append(',');
        sb.Append(programName).Append(',');
        sb.Append(processName).Append(',');
        sb.Append(workA ? "TRUE" : "FALSE").Append(',');
        sb.Append(workB ? "TRUE" : "FALSE").Append(',');
        sb.Append(workC ? "TRUE" : "FALSE").Append(',');
        sb.Append(workD ? "TRUE" : "FALSE");

        if (weldState.HasValue)
        {
            sb.Append(',').Append(weldState.Value ? "TRUE" : "FALSE");
            if (joints is not null)
            {
                foreach (double angle in joints)
                {
                    sb.Append(',');
                    if (double.IsFinite(angle))
                        sb.Append(angle.ToString("F2", CultureInfo.InvariantCulture));
                    else
                        sb.Append(angle.ToString(CultureInfo.InvariantCulture));
                }
            }
        }

        sb.Append(';');
        return Encoding.ASCII.GetBytes(sb.ToString());
    }

    /// <summary>读取服务端返回的固定 8 字节 FANUC 回执（IsStatus DINT LE + Socket_Polling_Time DINT LE）。</summary>
    public static Task<(bool IsStatus, int PollingSeconds)> ReadAckAsync(
        NetworkStream stream, CancellationToken cancellation)
        => AbbMesFrameCodec.ReadAckAsync(stream, cancellation);
}

/// <summary>川崎 ASCII 文本 MES 报文编码与 8 字节回执读取工具，与 Roboto_Socket_Library/Kawasaki_Socket/HG_Mes.as 保持一致。</summary>
public static class KawasakiMesFrameCodec
{
    /// <summary>组装川崎分号结束 ASCII MES 帧；weldState 为 null 时生成旧版 8 字段帧。</summary>
    public static byte[] BuildMesInfoFrame(
        string mode = "Unknown",
        string programName = "Main",
        string processName = "Panel_Welding_1",
        bool workA = false,
        bool workB = false,
        bool workC = false,
        bool workD = false,
        bool? weldState = false,
        double[]? joints = null,
        string visionModel = "Mes_Info_Data",
        string robotType = "Kawasaki")
        => FanucMesFrameCodec.BuildMesInfoFrame(
            mode, programName, processName, workA, workB, workC, workD, weldState, joints, visionModel, robotType);

    /// <summary>读取服务端返回的固定 8 字节川崎回执（IsStatus DINT LE + Socket_Polling_Time DINT LE）。</summary>
    public static Task<(bool IsStatus, int PollingSeconds)> ReadAckAsync(
        NetworkStream stream, CancellationToken cancellation)
        => AbbMesFrameCodec.ReadAckAsync(stream, cancellation);
}

/// <summary>用 KUKA XML、ABB 二进制或 FANUC/川崎 文本报文持续上报六轴，仅用于测试 MES 三维跟随。</summary>
public static class MesJointSender
{
    private enum DemoProtocol { Kuka, Abb, Fanuc, Kawasaki }

    /// <summary>根据各自零位参考和轴向符号生成一致物理摆动轨迹的 J1～J6 测试角度。</summary>
    private static double[] ComputeDemoJoints(double elapsedSeconds, DemoProtocol protocol)
    {
        double wave = Math.Sin(elapsedSeconds * Math.Tau / 8);
        return protocol switch
        {
            // ABB 零位即 L 型 [0,0,0,0,0,0] 且 J1/J4/J6 正方向与 KUKA 相反。
            DemoProtocol.Abb => [-45 * wave, 30 + 15 * wave, -35 + 15 * wave, -30 * wave, 25 * wave, -60 * wave],
            // FANUC M-20iB/25 零位即 L 型，且 J3 含 J2 耦合；沿各轴正方向摆动。
            DemoProtocol.Fanuc => [-45 * wave, 25 + 15 * wave, 10 + 15 * wave, -30 * wave, -25 * wave, -60 * wave],
            // 川崎 BA013N-AC01 在模型行程内围绕工作姿摆动，各关节无 J2/J3 机械耦合。
            DemoProtocol.Kawasaki => [45 * wave, 20 + 15 * wave, -15 + 15 * wave, 30 * wave, -25 * wave, 60 * wave],
            _ => [45 * wave, -60 + 15 * wave, 55 + 15 * wave, 30 * wave, 25 * wave, 60 * wave],
        };
    }

    /// <summary>用 KUKA XML 报文持续上报六轴，测试 MES 接收链路与三维跟随。</summary>
    public static Task<int> RunAsync(
        string host, int port, TimeSpan duration, Action<string> report, CancellationToken cancellation)
        => RunCoreAsync(host, port, duration, report, cancellation, DemoProtocol.Kuka,
            protocolLabel: "KUKA XML", ackLabel: "MES 已确认", endLabel: "测试结束", SendKukaAsync);

    /// <summary>用 ABB 二进制报文持续上报六轴，测试 MES ABB 接收链路与三维跟随。</summary>
    public static Task<int> RunAbbAsync(
        string host, int port, TimeSpan duration, Action<string> report, CancellationToken cancellation)
        => RunCoreAsync(host, port, duration, report, cancellation, DemoProtocol.Abb,
            protocolLabel: "ABB 二进制", ackLabel: "MES 已确认 ABB", endLabel: "ABB 测试结束", SendAbbAsync);

    /// <summary>用 FANUC 文本报文持续上报六轴，测试 MES FANUC 接收链路与三维跟随。</summary>
    public static Task<int> RunFanucAsync(
        string host, int port, TimeSpan duration, Action<string> report, CancellationToken cancellation)
        => RunCoreAsync(host, port, duration, report, cancellation, DemoProtocol.Fanuc,
            protocolLabel: "FANUC ASCII", ackLabel: "MES 已确认 FANUC", endLabel: "FANUC 测试结束", SendFanucAsync);

    /// <summary>用川崎文本报文持续上报六轴，测试 MES 川崎接收链路与三维跟随。</summary>
    public static Task<int> RunKawasakiAsync(
        string host, int port, TimeSpan duration, Action<string> report, CancellationToken cancellation)
        => RunCoreAsync(host, port, duration, report, cancellation, DemoProtocol.Kawasaki,
            protocolLabel: "Kawasaki ASCII", ackLabel: "MES 已确认 川崎", endLabel: "川崎 测试结束", SendKawasakiAsync);

    /// <summary>建连后按 100 ms 节拍连续上报，直到走完测试时长；协议差异只由 exchange 决定。</summary>
    private static async Task<int> RunCoreAsync(
        string host, int port, TimeSpan duration, Action<string> report, CancellationToken cancellation,
        DemoProtocol protocol, string protocolLabel, string ackLabel, string endLabel,
        Func<NetworkStream, double[], CancellationToken, Task> exchange)
    {
        using var client = new TcpClient { NoDelay = true };
        using (var connectDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
        {
            connectDeadline.CancelAfter(TimeSpan.FromSeconds(3));
            await client.ConnectAsync(host, port, connectDeadline.Token);
        }

        using var stream = client.GetStream();
        report($"已连接 {host}:{port}（{protocolLabel}）。请打开 MES 的「三维仿真」页。");
        var watch = Stopwatch.StartNew();
        var confirmed = 0;
        var lastSecond = -1;
        while (watch.Elapsed < duration)
        {
            var joints = ComputeDemoJoints(watch.Elapsed.TotalSeconds, protocol);
            await exchange(stream, joints, cancellation);

            confirmed++;
            var second = (int)watch.Elapsed.TotalSeconds;
            if (second != lastSecond)
            {
                lastSecond = second;
                report(FormattableString.Invariant(
                    $"{ackLabel} {confirmed} 帧 | J1={joints[0]:F1} J2={joints[1]:F1} J3={joints[2]:F1} J4={joints[3]:F1} J5={joints[4]:F1} J6={joints[5]:F1}"));
            }
            await Task.Delay(100, cancellation);
        }
        report($"{endLabel}，MES 共确认 {confirmed} 帧。");
        return confirmed;
    }

    /// <summary>发送一帧 KUKA XML，并等到 MES 回 Robot_Send 确认。</summary>
    private static async Task SendKukaAsync(NetworkStream stream, double[] joints, CancellationToken cancellation)
    {
        var packet = FormattableString.Invariant($"""
            <Robot_Receive Robot_Type="KUKA" Vision_Model="Mes_Info_Data">
                <Mes_Programs_Name>MES_MOTION_TEST</Mes_Programs_Name>
                <Mes_Robot_Mode>Unknown</Mes_Robot_Mode>
                <Robot_Axis J1="{joints[0]:F2}" J2="{joints[1]:F2}" J3="{joints[2]:F2}" J4="{joints[3]:F2}" J5="{joints[4]:F2}" J6="{joints[5]:F2}" />
            </Robot_Receive>
            """);
        const string endTag = "</Robot_Send>";
        var replyBuffer = new byte[8192];

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        await stream.WriteAsync(Encoding.UTF8.GetBytes(packet), deadline.Token);
        var received = 0;
        while (true)
        {
            var count = await stream.ReadAsync(replyBuffer.AsMemory(received), deadline.Token);
            if (count == 0) throw new IOException("MES 在返回确认前关闭了连接。");
            received += count;
            var reply = Encoding.UTF8.GetString(replyBuffer, 0, received);
            var end = reply.IndexOf(endTag, StringComparison.Ordinal);
            if (end >= 0)
            {
                var ack = XElement.Parse(reply[..(end + endTag.Length)].TrimStart('\uFEFF'));
                if (ack.Name.LocalName != "Robot_Send" || (bool?)ack.Attribute("IsStatus") != true)
                    throw new IOException("MES 没有确认该角度报文。");
                return;
            }
            if (received == replyBuffer.Length) throw new IOException("MES 没有返回有效的 Robot_Send。");
        }
    }

    /// <summary>发送一帧 ABB 二进制报文，并读取 8 字节回执。</summary>
    private static async Task SendAbbAsync(NetworkStream stream, double[] joints, CancellationToken cancellation)
    {
        byte[] packet = AbbMesFrameCodec.BuildMesInfoFrame(
            mode: "Unknown",
            programName: "T_ROB1",
            processName: "R_Side_7",
            weldState: false,
            joints: [(float)joints[0], (float)joints[1], (float)joints[2], (float)joints[3], (float)joints[4], (float)joints[5]]);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        await stream.WriteAsync(packet, deadline.Token);
        var (isStatus, _) = await AbbMesFrameCodec.ReadAckAsync(stream, deadline.Token);
        if (!isStatus) throw new IOException("MES 没有确认该 ABB 角度报文。");
    }

    /// <summary>发送一帧 FANUC ASCII 文本报文，并读取 8 字节回执。</summary>
    private static async Task SendFanucAsync(NetworkStream stream, double[] joints, CancellationToken cancellation)
    {
        byte[] packet = FanucMesFrameCodec.BuildMesInfoFrame(
            mode: "Unknown",
            programName: "MAIN",
            processName: "R_Side_7",
            weldState: false,
            joints: joints);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        await stream.WriteAsync(packet, deadline.Token);
        var (isStatus, _) = await FanucMesFrameCodec.ReadAckAsync(stream, deadline.Token);
        if (!isStatus) throw new IOException("MES 没有确认该 FANUC 角度报文。");
    }

    /// <summary>发送一帧川崎 ASCII 文本报文，并读取 8 字节回执。</summary>
    private static async Task SendKawasakiAsync(NetworkStream stream, double[] joints, CancellationToken cancellation)
    {
        byte[] packet = KawasakiMesFrameCodec.BuildMesInfoFrame(
            mode: "Unknown",
            programName: "Main",
            processName: "Panel_Welding_1",
            weldState: false,
            joints: joints);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        await stream.WriteAsync(packet, deadline.Token);
        var (isStatus, _) = await KawasakiMesFrameCodec.ReadAckAsync(stream, deadline.Token);
        if (!isStatus) throw new IOException("MES 没有确认该川崎角度报文。");
    }
}
