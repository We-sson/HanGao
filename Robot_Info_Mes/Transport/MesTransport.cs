using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Xml;
using static Roboto_Socket_Library.Model.Roboto_Socket_Model;

namespace Roboto_Socket_Library;

/// <summary>Socket 原始报文在监视面板中的解码展示格式。</summary>
public enum Socket_Data_Type_Enum
{
    /// <summary>按协议解析文本。</summary>
    ASCII,
    /// <summary>按十六进制字节展示。</summary>
    HEX,
}

/// <summary>将 Socket 原始报文字节转换为适合监视界面显示的文本，并提供属性变更通知。</summary>
public partial class Socket_Data_Converts : ObservableObject
{
    /// <summary>当前监视文本解码格式（文本协议或十六进制）。</summary>
    [ObservableProperty] public partial Socket_Data_Type_Enum Socket_Data_Type { get; set; } = Socket_Data_Type_Enum.ASCII;

    /// <summary>最近一次转换得到的可读文本内容。</summary>
    [ObservableProperty] public partial string Data_Converts_Str { get; set; } = "....";

    /// <summary>按默认通用协议转换原始字节数组并更新显示文本。</summary>
    public void Data_Converts_Str_Method(byte[] rawData) => Data_Converts_Str_Method(rawData, Socket_Robot_Protocols_Enum.通用);

    /// <summary>按指定协议族与当前显示格式转换原始报文字节并更新显示文本。</summary>
    public void Data_Converts_Str_Method(byte[] rawData, Socket_Robot_Protocols_Enum protocol)
    {
        if (rawData.Length > 0) Data_Converts_Str = Socket_Data_Type == Socket_Data_Type_Enum.HEX ? BitConverter.ToString(rawData).Replace('-', ' ') + " " : Robot_Socket_Protocol.FormatMonitorData(protocol, rawData);
    }
}

/// <summary>提供机器人与看板 XML 报文的无命名空间序列化与反序列化工具，内部集中缓存 <see cref="XmlSerializer"/>。</summary>
public class KUKA_Send_Receive_Xml
{
    private static readonly ConcurrentDictionary<Type, XmlSerializer> SerializerCache = new();
    private static readonly XmlSerializerNamespaces EmptyNamespaces = new([XmlQualifiedName.Empty]);

    /// <summary>获取并缓存指定类型的 <see cref="XmlSerializer"/> 实例，供通信层与配置持久化复用。</summary>
    internal static XmlSerializer GetSerializer(Type type) => SerializerCache.GetOrAdd(type, static t => new XmlSerializer(t));

    /// <summary>将业务对象序列化为无 XML 声明及无命名空间的紧凑 XML 文本。</summary>
    public string Property_Xml<T>(T value)
    {
        var sb = new StringBuilder();
        using (var writer = XmlWriter.Create(sb, new XmlWriterSettings { OmitXmlDeclaration = true, Encoding = Encoding.UTF8, Indent = false }))
            GetSerializer(typeof(T)).Serialize(writer, value, EmptyNamespaces);
        return sb.ToString();
    }

    /// <summary>将完整 XML 文本反序列化为强类型业务对象。</summary>
    public static T String_Xml<T>(string xml) where T : class
    {
        using var sr = new StringReader(xml);
        using var reader = XmlReader.Create(sr);
        return (T)GetSerializer(typeof(T)).Deserialize(reader)!;
    }
}

/// <summary>封装 KUKA XML、ABB 二进制、FANUC ASCII 与川崎 ASCII 的帧切分、功能码识别、编解码及监视格式化逻辑。</summary>
public class Robot_Socket_Protocol
{
    private static readonly string[] AbbCoreFields = ["Robot_Type", "Mes_Robot_Mode", "Mes_Programs_Name", "Mes_Work_A_State", "Mes_Work_B_State", "Mes_Work_C_State", "Mes_Work_D_State", "Robot_Process_Int"];
    private string? _cachedUtf8Text;

    /// <summary>从已切分单帧构造协议解码上下文，并从报文头提取功能码。</summary>
    public Robot_Socket_Protocol(Socket_Robot_Protocols_Enum protocol, byte[] receive)
    {
        Socket_Robot = protocol;
        Receice_byte = new List<byte>(receive);
        Vision_Model = ExtractVisionModel();
    }

    /// <summary>构造发送方向的协议编码上下文。</summary>
    public Robot_Socket_Protocol(Socket_Robot_Protocols_Enum protocol, Vision_Model_Enum model) => (Socket_Robot, Vision_Model) = (protocol, model);

    /// <summary>当前消息所使用的厂商协议族。</summary>
    public Socket_Robot_Protocols_Enum Socket_Robot { get; set; }

    /// <summary>当前报文的业务功能码。</summary>
    public Vision_Model_Enum Vision_Model { get; set; }

    /// <summary>接收方向的完整原始报文字节缓冲。</summary>
    public List<byte> Receice_byte { get; } = [];

    /// <summary>惰性按 UTF-8 解码并缓存接收帧文本。</summary>
    private string GetUtf8Text() => _cachedUtf8Text ??= Encoding.UTF8.GetString(CollectionsMarshal.AsSpan(Receice_byte));

    /// <summary>将任意对象序列化为 UTF-8 XML 字节序列。</summary>
    private static byte[] ToUtf8Xml<T>(T value) => Encoding.UTF8.GetBytes(new KUKA_Send_Receive_Xml().Property_Xml(value));

    /// <summary>按厂商协议从报文头提取功能码枚举。</summary>
    private Vision_Model_Enum ExtractVisionModel()
    {
        switch (Socket_Robot)
        {
            case Socket_Robot_Protocols_Enum.KUKA:
                try
                {
                    using var sr = new StringReader(GetUtf8Text());
                    using var reader = XmlReader.Create(sr);
                    if (reader.MoveToContent() != XmlNodeType.Element) return Vision_Model_Enum.Unknown;
                    string? attr = reader.GetAttribute("Vision_Model");
                    return string.IsNullOrEmpty(attr) ? Vision_Model_Enum.Unknown : Enum.Parse<Vision_Model_Enum>(attr);
                }
                catch { return Vision_Model_Enum.Unknown; }
            case Socket_Robot_Protocols_Enum.ABB:
                ReadOnlySpan<byte> frame = CollectionsMarshal.AsSpan(Receice_byte);
                if (frame.Length < 4 || BinaryPrimitives.ReadUInt16LittleEndian(frame[..2]) != frame.Length)
                {
                    Receice_byte.Clear();
                    throw new Exception("通讯协议存在丢包，请检查网络！");
                }
                int offset = 2;
                return ParseEnumOrThrow<Vision_Model_Enum>(ReadAbbField(frame, ref offset, "Vision_Model"), "通讯协议无该功能码，请联系开发者！");
            case Socket_Robot_Protocols_Enum.FANUC or Socket_Robot_Protocols_Enum.川崎:
                string text = Encoding.ASCII.GetString(CollectionsMarshal.AsSpan(Receice_byte));
                int colon = text.IndexOf(':');
                return colon > 0 ? ParseEnumOrThrow<Vision_Model_Enum>(text[..colon].Trim(), "通讯协议无该功能码，请联系开发者！") : throw new InvalidDataException("FANUC/川崎 报文缺少功能码分隔符 ':'。");
            default:
                return Vision_Model_Enum.Calibration_New;
        }
    }

    /// <summary>将接收到的完整报文反序列化为强类型业务 DTO。</summary>
    public T? Socket_Receive_Get_Date<T>() => Vision_Model switch
    {
        Vision_Model_Enum.Mes_Info_Data => (T)(object)DecodeMesRobotInfo(),
        Vision_Model_Enum.Mes_Server_Info_Send_Data => (T)(object)DecodeServerXml<Mes_Server_Info_Data_Receive>(),
        Vision_Model_Enum.Mes_Server_Info_Rece_Data => (T)(object)DecodeServerXml<Mes_Server_Info_Data_Send>(),
        Vision_Model_Enum.Calibration_New or Vision_Model_Enum.Calibration_Text or Vision_Model_Enum.Calibration_Add => default,
        _ => throw new Exception("现有通讯协议无法解析，请联系开发者！")
    };

    /// <summary>将业务应答 DTO 编码为目标协议在线发送的原始字节数组。</summary>
    public byte[]? Socket_Send_Set_Data<T>(T value) => Vision_Model switch
    {
        Vision_Model_Enum.Mes_Info_Data => EncodeMesRobotAck((value as Robot_Mes_Info_Data_Send)!),
        Vision_Model_Enum.Mes_Server_Info_Send_Data => Socket_Robot == Socket_Robot_Protocols_Enum.KUKA ? ToUtf8Xml((value as Mes_Server_Info_Data_Send)!)
            : Socket_Robot is Socket_Robot_Protocols_Enum.ABB or Socket_Robot_Protocols_Enum.川崎 or Socket_Robot_Protocols_Enum.通用 ? Array.Empty<byte>() : throw new Exception("标定发送协议错误！"),
        Vision_Model_Enum.Mes_Server_Info_Rece_Data => ToUtf8Xml((value as Mes_Server_Info_Data_Receive)!),
        Vision_Model_Enum.Calibration_New or Vision_Model_Enum.Calibration_Text or Vision_Model_Enum.Calibration_Add => null,
        _ => throw new Exception("现有通讯协议无法解析，请联系开发者！")
    };

    /// <summary>按当前协议解码机器人上报的生产与运动状态报文。</summary>
    private Robot_Mes_Info_Data_Receive DecodeMesRobotInfo() => Socket_Robot switch
    {
        Socket_Robot_Protocols_Enum.KUKA => KUKA_Send_Receive_Xml.String_Xml<Robot_Mes_Info_Data_Receive>(GetUtf8Text()),
        Socket_Robot_Protocols_Enum.ABB => ParseAbbMesRobotInfo(CollectionsMarshal.AsSpan(Receice_byte)),
        Socket_Robot_Protocols_Enum.FANUC or Socket_Robot_Protocols_Enum.川崎 => ParseDelimitedMesRobotInfo(CollectionsMarshal.AsSpan(Receice_byte)),
        Socket_Robot_Protocols_Enum.通用 => new Robot_Mes_Info_Data_Receive(),
        _ => throw new Exception("发送协议错误！"),
    };

    /// <summary>解码上位机看板链路之间的 XML 数据报文。</summary>
    private T DecodeServerXml<T>() where T : class, new() => Socket_Robot switch
    {
        Socket_Robot_Protocols_Enum.KUKA => KUKA_Send_Receive_Xml.String_Xml<T>(GetUtf8Text()),
        Socket_Robot_Protocols_Enum.ABB or Socket_Robot_Protocols_Enum.川崎 => new T(),
        _ => throw new Exception("发送协议错误！")
    };

    /// <summary>编码返回给机器人端的确认应答帧（KUKA XML 或 8 字节小端定长二进制回执）。</summary>
    private byte[] EncodeMesRobotAck(Robot_Mes_Info_Data_Send reply) => Socket_Robot switch
    {
        Socket_Robot_Protocols_Enum.KUKA => ToUtf8Xml(reply),
        Socket_Robot_Protocols_Enum.ABB or Socket_Robot_Protocols_Enum.FANUC or Socket_Robot_Protocols_Enum.川崎 => BuildBinaryAck(reply),
        Socket_Robot_Protocols_Enum.通用 => Array.Empty<byte>(),
        _ => throw new Exception("标定发送协议错误！")
    };

    /// <summary>构造 8 字节小端二进制机器人状态回执。</summary>
    private static byte[] BuildBinaryAck(Robot_Mes_Info_Data_Send reply)
    {
        byte[] ack = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(ack.AsSpan(0, 4), reply.IsStatus ? 1 : 0);
        BinaryPrimitives.WriteInt32LittleEndian(ack.AsSpan(4, 4), reply.Socket_Polling_Time / 1000);
        return ack;
    }

    /// <summary>解析枚举字符串，未定义时抛出指定异常文本。</summary>
    private static T ParseEnumOrThrow<T>(string value, string errorMessage) where T : struct, Enum => Enum.IsDefined(typeof(T), value) ? Enum.Parse<T>(value) : throw new Exception(errorMessage);

    /// <summary>读取 ABB 二进制帧中带 2 字节小端长度前缀的 ASCII 字段并推进偏移量。</summary>
    private static string ReadAbbField(ReadOnlySpan<byte> frame, ref int offset, string fieldName)
    {
        if (offset + 2 > frame.Length) throw new InvalidDataException($"ABB 报文缺少字段 {fieldName} 的长度头。");
        int length = BinaryPrimitives.ReadUInt16LittleEndian(frame.Slice(offset, 2));
        offset += 2;
        if (offset + length > frame.Length) throw new InvalidDataException($"ABB 报文字段 {fieldName} 长度越界（声明 {length} 字节）。");
        string value = Encoding.ASCII.GetString(frame.Slice(offset, length));
        offset += length;
        return value;
    }

    /// <summary>统一写入 ABB 与 FANUC/川崎共享的 8 个核心生产状态字段。</summary>
    private static void AssignCommonFields(Robot_Mes_Info_Data_Receive target, string robotType, string mode, string progName, string process, string workA, string workB, string workC, string workD)
    {
        target.Robot_Type = Enum.Parse<Robot_Type_Enum>(robotType);
        target.Mes_Robot_Mode = Enum.Parse<KUKA_Mode_OP_Enum>(mode);
        target.Mes_Programs_Name = progName;
        target.Robot_Process_Int = Enum.Parse<Robot_Process_Int_Enum>(process);
        target.Mes_Work_A_State = bool.Parse(workA);
        target.Mes_Work_B_State = bool.Parse(workB);
        target.Mes_Work_C_State = bool.Parse(workC);
        target.Mes_Work_D_State = bool.Parse(workD);
    }

    /// <summary>解析 ABB 二进制机器人报文，兼容 9 字段旧包、焊接状态与 6×Float4 轴角。</summary>
    private static Robot_Mes_Info_Data_Receive ParseAbbMesRobotInfo(ReadOnlySpan<byte> frame)
    {
        const int axisPayloadBytes = 6 * sizeof(float);
        var target = new Robot_Mes_Info_Data_Receive();
        int offset = 2;
        target.Vision_Model = Enum.Parse<Vision_Model_Enum>(ReadAbbField(frame, ref offset, "Vision_Model"));
        string[] core = new string[8];
        for (int i = 0; i < 8; i++)
            core[i] = ReadAbbField(frame, ref offset, AbbCoreFields[i]);
        AssignCommonFields(target, core[0], core[1], core[2], core[7], core[3], core[4], core[5], core[6]);
        if (offset == frame.Length) return target;
        target.Mes_Weld_State = bool.Parse(ReadAbbField(frame, ref offset, "Mes_Weld_State"));
        int remaining = frame.Length - offset;
        if (remaining == 0) return target;
        if (remaining < axisPayloadBytes)
        {
            target.Robot_Axis = new Robot_Axis_Model();
            return target;
        }
        if (remaining > axisPayloadBytes) throw new InvalidDataException($"ABB MES 报文包含未识别的尾部数据（剩余 {remaining} 字节）。");
        var axis = new Robot_Axis_Model();
        for (int i = 0; i < 6; i++)
            axis.SetAxis(i, BinaryPrimitives.ReadSingleLittleEndian(frame.Slice(offset + i * 4, 4)));
        target.Robot_Axis = axis;
        return target;
    }

    /// <summary>解析 FANUC/川崎以逗号分隔、分号结尾的 ASCII 文本报文。</summary>
    private static Robot_Mes_Info_Data_Receive ParseDelimitedMesRobotInfo(ReadOnlySpan<byte> frame)
    {
        var target = new Robot_Mes_Info_Data_Receive();
        string text = Encoding.ASCII.GetString(frame);
        int colon = text.IndexOf(':'), semicolon = colon >= 0 ? text.IndexOf(';', colon + 1) : -1;
        if (colon <= 0 || semicolon < 0) throw new InvalidDataException("FANUC/川崎 MES 报文缺少 ':' 或 ';' 分隔符。");
        target.Vision_Model = Enum.Parse<Vision_Model_Enum>(text[..colon].Trim());
        string[] fields = text[(colon + 1)..semicolon].Split(',');
        for (int i = 0; i < fields.Length; i++)
            fields[i] = fields[i].Trim();
        if (fields.Length < 8) throw new InvalidDataException("协议内容缺失！");
        AssignCommonFields(target, fields[0], fields[1], fields[2], fields[3], fields[4], fields[5], fields[6], fields[7]);
        if (fields.Length == 8) return target;
        target.Mes_Weld_State = bool.Parse(fields[8]);
        if (fields.Length == 9) return target;
        if (fields.Length < 15)
        {
            target.Robot_Axis = new Robot_Axis_Model();
            return target;
        }
        if (fields.Length > 15) throw new InvalidDataException($"FANUC/川崎 MES 报文包含未识别的多余字段（共 {fields.Length} 段）。");
        var axis = new Robot_Axis_Model();
        for (int i = 0; i < 6; i++)
            if (double.TryParse(fields[9 + i], NumberStyles.Float, CultureInfo.InvariantCulture, out double angle)) axis.SetAxis(i, angle);
        target.Robot_Axis = axis;
        return target;
    }

    /// <summary>将收发监视窗口的原始字节按协议解码为可读明文，ABB 二进制帧解码后逐行展示并在异常时回退 HEX。</summary>
    public static string FormatMonitorData(Socket_Robot_Protocols_Enum protocol, byte[]? rawData)
    {
        if (rawData is null || rawData.Length == 0) return string.Empty;
        if (rawData.Length == 8 && protocol is Socket_Robot_Protocols_Enum.ABB or Socket_Robot_Protocols_Enum.FANUC or Socket_Robot_Protocols_Enum.川崎)
            return string.Create(CultureInfo.InvariantCulture, $"IsStatus: {BinaryPrimitives.ReadInt32LittleEndian(rawData.AsSpan(0, 4))}\r\nSocket_Polling_Time: {BinaryPrimitives.ReadInt32LittleEndian(rawData.AsSpan(4, 4))}");
        if (protocol != Socket_Robot_Protocols_Enum.ABB) return Encoding.UTF8.GetString(rawData);
        try
        {
            var parsed = new Robot_Socket_Protocol(Socket_Robot_Protocols_Enum.ABB, rawData);
            if (parsed.Vision_Model == Vision_Model_Enum.Mes_Info_Data && parsed.Socket_Receive_Get_Date<Robot_Mes_Info_Data_Receive>() is { } d)
            {
                var sb = new StringBuilder(256).Append($"Vision_Model: {d.Vision_Model}\r\nRobot_Type: {d.Robot_Type}\r\nMes_Robot_Mode: {d.Mes_Robot_Mode}\r\nMes_Programs_Name: {d.Mes_Programs_Name}\r\nMes_Work_A_State: {d.Mes_Work_A_State}\r\nMes_Work_B_State: {d.Mes_Work_B_State}\r\nMes_Work_C_State: {d.Mes_Work_C_State}\r\nMes_Work_D_State: {d.Mes_Work_D_State}\r\nRobot_Process_Int: {d.Robot_Process_Int}\r\nMes_Weld_State: {d.Mes_Weld_State}");
                if (d.Robot_Axis is { } ax)
                {
                    if (ax.HasCompleteFiniteAxes())
                    {
                        double[] vals = [ax.J1, ax.J2, ax.J3, ax.J4, ax.J5, ax.J6];
                        for (int i = 0; i < 6; i++)
                            sb.Append(string.Create(CultureInfo.InvariantCulture, $"\r\nJ{i + 1}: {vals[i]:F2}"));
                    }
                    else sb.Append("\r\nRobot_Axis: Invalid");
                }
                return sb.ToString();
            }
        }
        catch { }
        return BitConverter.ToString(rawData).Replace('-', ' ');
    }

    /// <summary>按当前协议规则从接收缓冲尝试切分单条完整帧。</summary>
    internal static bool TryExtractFrame(Socket_Robot_Protocols_Enum protocol, List<byte> buffer, out byte[] frame, out int bytesConsumed) => protocol switch
    {
        Socket_Robot_Protocols_Enum.KUKA => TryExtractXmlFrame(buffer, out frame, out bytesConsumed),
        Socket_Robot_Protocols_Enum.ABB => TryExtractAbbFrame(buffer, out frame, out bytesConsumed),
        Socket_Robot_Protocols_Enum.FANUC or Socket_Robot_Protocols_Enum.川崎 => TryExtractDelimitedFrame(buffer, (byte)';', out frame, out bytesConsumed),
        _ => TryExtractRawFrame(buffer, out frame, out bytesConsumed)
    };

    /// <summary>连接优雅关闭前检查缓冲区是否遗留半截未完成帧。</summary>
    internal static void EnsureNoIncompleteFrameOnClose(Socket_Robot_Protocols_Enum protocol, List<byte> pending)
    {
        switch (protocol)
        {
            case Socket_Robot_Protocols_Enum.KUKA when pending.Any(static b => !IsWhitespace(b)): throw new XmlException("连接关闭时仍有未完成的 XML 报文。");
            case Socket_Robot_Protocols_Enum.ABB when pending.Count > 0: throw new InvalidDataException("连接关闭时仍有未完成的 ABB 报文。");
            case Socket_Robot_Protocols_Enum.FANUC or Socket_Robot_Protocols_Enum.川崎 when pending.Any(static b => !IsWhitespace(b)): throw new InvalidDataException($"连接关闭时仍有未完成的 {protocol} 报文。");
        }
    }

    /// <summary>返回半包等待状态并记录可提前丢弃的前导字节数。</summary>
    private static bool NeedMore(int consumed, out byte[] frame, out int bytesConsumed)
    {
        frame = Array.Empty<byte>();
        bytesConsumed = consumed;
        return false;
    }

    /// <summary>切出已提取的完整协议帧并输出已消费的缓冲长度。</summary>
    private static bool EmitFrame(ReadOnlySpan<byte> span, int start, int endExclusive, out byte[] frame, out int bytesConsumed)
    {
        frame = span[start..endExclusive].ToArray();
        bytesConsumed = endExclusive;
        return true;
    }

    /// <summary>从指定偏移起跳过连续空白字符。</summary>
    private static int SkipWs(ReadOnlySpan<byte> span, int index)
    {
        while (index < span.Length && IsWhitespace(span[index])) index++;
        return index;
    }

    /// <summary>按首部 2 字节小端总长度提取 ABB 二进制完整帧。</summary>
    private static bool TryExtractAbbFrame(List<byte> buffer, out byte[] frame, out int bytesConsumed)
    {
        if (buffer.Count < 2) return NeedMore(0, out frame, out bytesConsumed);
        ReadOnlySpan<byte> span = CollectionsMarshal.AsSpan(buffer);
        int len = BinaryPrimitives.ReadUInt16LittleEndian(span[..2]);
        if (len < 4) throw new InvalidDataException($"ABB 报文总长度非法：{len}。");
        return buffer.Count < len ? NeedMore(0, out frame, out bytesConsumed) : EmitFrame(span, 0, len, out frame, out bytesConsumed);
    }

    /// <summary>跳过前导空白并按终止分号提取 FANUC/川崎文本帧。</summary>
    private static bool TryExtractDelimitedFrame(List<byte> buffer, byte delimiter, out byte[] frame, out int bytesConsumed)
    {
        ReadOnlySpan<byte> span = CollectionsMarshal.AsSpan(buffer);
        int start = SkipWs(span, 0);
        int relEnd = start < span.Length ? span[start..].IndexOf(delimiter) : -1;
        return relEnd < 0 ? NeedMore(start, out frame, out bytesConsumed) : EmitFrame(span, start, start + relEnd + 1, out frame, out bytesConsumed);
    }

    /// <summary>通用无边界协议直接提取当前所有可用字节。</summary>
    private static bool TryExtractRawFrame(List<byte> buffer, out byte[] frame, out int bytesConsumed)
    {
        bytesConsumed = buffer.Count;
        frame = bytesConsumed == 0 ? Array.Empty<byte>() : buffer.ToArray();
        return bytesConsumed > 0;
    }

    /// <summary>增量切分 KUKA XML 完整根元素，处理空白/BOM/注释/CDATA/PI 并禁用 DOCTYPE 声明。</summary>
    private static bool TryExtractXmlFrame(List<byte> buffer, out byte[] frame, out int bytesConsumed)
    {
        ReadOnlySpan<byte> span = CollectionsMarshal.AsSpan(buffer);
        int index = SkipWs(span, 0), rem = span.Length - index;
        if (index == span.Length || (span[index] == 0xEF && rem < 3 && (rem == 1 || span[index + 1] == 0xBB))) return NeedMore(index, out frame, out bytesConsumed);
        if (rem >= 3 && span[index..].StartsWith(Encoding.UTF8.Preamble))
        {
            index = SkipWs(span, index + 3);
            if (index == span.Length) return NeedMore(index, out frame, out bytesConsumed);
        }
        int frameStart = index;
        bool rootStarted = false;
        Stack<(int Start, int Length)> openTags = new();
        while (index < span.Length)
        {
            if (span[index] != (byte)'<')
            {
                int relNext = span[(index + 1)..].IndexOf((byte)'<'), nextTag = relNext >= 0 ? index + 1 + relNext : -1;
                if (!rootStarted)
                {
                    int textEnd = nextTag >= 0 ? nextTag : span.Length;
                    for (int i = index; i < textEnd; i++)
                        if (!IsWhitespace(span[i])) throw new XmlException("XML 根元素前包含无效文本。");
                }
                if (nextTag < 0) return NeedMore(rootStarted ? 0 : index, out frame, out bytesConsumed);
                index = nextTag;
                continue;
            }
            ReadOnlySpan<byte> tail = span[index..];
            if (TrySkipSection(tail, "<!--"u8, "-->"u8, ref index, out bool waitEnd) || TrySkipSection(tail, "<![CDATA["u8, "]]>"u8, ref index, out waitEnd, requireRoot: true, rootStarted) || TrySkipSection(tail, "<?"u8, "?>"u8, ref index, out waitEnd))
            {
                if (waitEnd) return NeedMore(0, out frame, out bytesConsumed);
                continue;
            }
            if (tail.StartsWith("<!"u8))
                return IsPrefix(tail, "<!--"u8) || IsPrefix(tail, "<![CDATA["u8) || IsPrefix(tail, "<!DOCTYPE"u8) ? NeedMore(0, out frame, out bytesConsumed) : throw new XmlException("XML 声明节点不受支持（DTD 已禁用）。");
            bool isClosing = tail.StartsWith("</"u8);
            int nameStart = SkipWs(span, index + (isClosing ? 2 : 1)), tagEnd = FindXmlTagEnd(span, nameStart);
            if (tagEnd < 0) return NeedMore(0, out frame, out bytesConsumed);
            nameStart = SkipWs(span, nameStart);
            int nameEnd = nameStart;
            while (nameEnd < tagEnd && !IsWhitespace(span[nameEnd]) && span[nameEnd] is not ((byte)'/' or (byte)'>'))
                nameEnd++;
            if (nameEnd == nameStart) throw new XmlException("XML 标签名称为空。");
            var tagName = (Start: nameStart, Length: nameEnd - nameStart);
            if (isClosing)
            {
                if (!rootStarted || openTags.Count == 0) throw new XmlException("XML 结束标签没有对应的开始标签。");
                var expected = openTags.Pop();
                if (!span.Slice(expected.Start, expected.Length).SequenceEqual(span.Slice(tagName.Start, tagName.Length))) throw new XmlException("XML 开始标签与结束标签不匹配。");
                index = tagEnd + 1;
                if (openTags.Count == 0) return EmitFrame(span, frameStart, index, out frame, out bytesConsumed);
                continue;
            }
            rootStarted = true;
            int tailPos = tagEnd - 1;
            while (tailPos > index && IsWhitespace(span[tailPos]))
                tailPos--;
            bool selfClosing = tailPos > index && span[tailPos] == (byte)'/';
            index = tagEnd + 1;
            if (selfClosing && openTags.Count == 0) return EmitFrame(span, frameStart, index, out frame, out bytesConsumed);
            if (!selfClosing) openTags.Push(tagName);
        }
        return NeedMore(0, out frame, out bytesConsumed);
    }

    /// <summary>跳过 XML 注释、CDATA 或处理指令区段。</summary>
    private static bool TrySkipSection(ReadOnlySpan<byte> tail, ReadOnlySpan<byte> prefix, ReadOnlySpan<byte> suffix, ref int index, out bool waitEnd, bool requireRoot = false, bool rootStarted = true)
    {
        waitEnd = false;
        if (!tail.StartsWith(prefix)) return false;
        if (requireRoot && !rootStarted) throw new XmlException("CDATA 不能位于 XML 根元素外部。");
        int relEnd = tail[prefix.Length..].IndexOf(suffix);
        if (relEnd < 0)
        {
            waitEnd = true;
            return true;
        }
        index += prefix.Length + relEnd + suffix.Length;
        return true;
    }

    /// <summary>判断字节是否为空白字符。</summary>
    private static bool IsWhitespace(byte b) => b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n';

    /// <summary>判断缓冲末尾是否为指定 XML 前导标记的未完前缀。</summary>
    private static bool IsPrefix(ReadOnlySpan<byte> tail, ReadOnlySpan<byte> token) => tail.Length > 0 && tail.Length < token.Length && token.StartsWith(tail);

    /// <summary>忽略引号内字符并在缓冲中查找 XML 标签闭合右尖括号的位置。</summary>
    private static int FindXmlTagEnd(ReadOnlySpan<byte> buf, int start)
    {
        byte quote = 0;
        for (int i = start; i < buf.Length; i++)
        {
            byte c = buf[i];
            if (quote != 0)
            {
                if (c == quote) quote = 0;
                continue;
            }
            if (c is (byte)'\'' or (byte)'"') quote = c;
            else if (c == (byte)'>') return i;
        }
        return -1;
    }
}

/// <summary>面向 MES 机器人通信与看板数据同步的轻量级 TCP 服务端/客户端门面，支持流式成帧与定长接收两种模式。</summary>
public class Socket_Receive
{
    /// <summary>非分帧模式默认单次接收缓冲区大小（256 KB）。</summary>
    public const int Receive_Buffer_Size = 256 * 1024;
    /// <summary>流式成帧模式下每次从套接字读取的临时块大小（16 KB）。</summary>
    private const int StreamReadChunkSize = 16 * 1024;
    /// <summary>单条流式报文允许缓存的最大字节上限（16 MB）。</summary>
    private const int MaxStreamFrameSize = 16 * 1024 * 1024;

    /// <summary>服务端请求处理委托：接收请求 DTO 与来源 Socket，返回应答 DTO。</summary>
    public delegate T2 ReceiveMessage_delegate<T1, T2>(T1 request, Socket? socket = null);

    /// <summary>客户端异步接收回执通知委托。</summary>
    public delegate void ClientMessage_delegate<T1>(T1 response);

    /// <summary>原始收发报文字节监视委托。</summary>
    public delegate void Message_Byte_delegate<T1>(T1 rawFrame);

    private readonly object _serverSync = new();
    private readonly HashSet<Socket> _serverClients = [];
    private CancellationTokenSource? _acceptCts;

    /// <summary>构造未启动监听或连接的通信实例。</summary>
    public Socket_Receive() { }

    /// <summary>构造并立即使用非分帧模式监听指定 IP 与端口。</summary>
    public Socket_Receive(string ip, string port) => Server_Strat(ip, port);

    /// <summary>构造并立即按参数选择分帧模式监听指定 IP 与端口。</summary>
    public Socket_Receive(string ip, string port, bool useFramedReceive)
    {
        UseFramedReceive = useFramedReceive;
        Server_Strat(ip, port);
    }

    /// <summary>当前端使用的机器人或看板协议族。</summary>
    public Socket_Robot_Protocols_Enum Socket_Robot { get; set; } = Socket_Robot_Protocols_Enum.KUKA;
    /// <summary>是否启用流式成帧读取以自动拆解 TCP 粘包与半包。</summary>
    public bool UseFramedReceive { get; set; }
    /// <summary>自启动以来累计接入的客户端总数。</summary>
    public int ConnectNumber { get; set; }
    /// <summary>服务端允许同时保持的并发客户端连接数上限。</summary>
    public int MaxServerConnections { get; set; } = 64;
    /// <summary>分帧接收模式下单个连接的空闲超时毫秒数。</summary>
    public int ServerReceiveTimeoutMilliseconds { get; set; } = 120_000;
    /// <summary>发送回执帧超时毫秒数。</summary>
    public int ServerSendTimeoutMilliseconds { get; set; } = 10_000;
    /// <summary>最近一次服务端监听是否成功启动。</summary>
    public bool ServerStarted { get; private set; }
    /// <summary>最近一次监听启动失败原因。</summary>
    public string ServerStartError { get; private set; } = string.Empty;
    /// <summary>服务端监听套接字。</summary>
    public Socket? Socket_Sever { get; set; }
    /// <summary>客户端主动连接套接字。</summary>
    public Socket? Socket_Client { get; set; }
    /// <summary>机器人实时状态上报处理委托。</summary>
    public ReceiveMessage_delegate<Robot_Mes_Info_Data_Receive, Robot_Mes_Info_Data_Send>? Robot_Info_Model_Data_Delegate { get; set; }
    /// <summary>看板上传快照业务处理委托。</summary>
    public ReceiveMessage_delegate<Mes_Server_Info_Data_Receive, Mes_Server_Info_Data_Send>? Mes_Server_Info_Data_Delegate { get; set; }
    /// <summary>看板客户端收到回执通知委托。</summary>
    public ClientMessage_delegate<Mes_Server_Info_Data_Send>? Mes_Receive_Info_Data_Delegate { get; set; }
    /// <summary>完整接收帧原始字节监视通知委托。</summary>
    public Message_Byte_delegate<byte[]>? Socket_Receive_Meg { get; set; }
    /// <summary>发送帧原始字节监视通知委托。</summary>
    public Message_Byte_delegate<byte[]>? Socket_Send_Meg { get; set; }
    /// <summary>异常及断开连接通知委托。</summary>
    public Socket_T_delegate<string>? Socket_ErrorInfo_delegate { get; set; }
    /// <summary>连接成功或接入事件通知委托。</summary>
    public Socket_T_delegate<string>? Socket_ConnectInfo_delegate { get; set; }

    /// <summary>探测客户端当前 TCP 会话是否仍处于连通可用状态。</summary>
    public bool IsClientConnected
    {
        get
        {
            if (Socket_Client is not { } s || !s.Connected) return false;
            try { return !(s.Poll(0, SelectMode.SelectRead) && s.Available == 0); }
            catch { return false; }
        }
    }

    /// <summary>枚举本机全部 IPv4 地址并追加回环地址 127.0.0.1。</summary>
    public static bool GetLocalIP(ref List<string> addresses)
    {
        try
        {
            addresses = [.. Dns.GetHostAddresses(Dns.GetHostName()).Where(static ip => ip.AddressFamily == AddressFamily.InterNetwork).Select(static ip => ip.ToString()), "127.0.0.1"];
            return true;
        }
        catch (Exception e) { throw new Exception("Error:-8,本地IP获取失败！，请检查网络配置。原因：" + e.Message); }
    }

    /// <summary>按指定超时以客户端模式连接远端 TCP 服务器。</summary>
    public bool Connect(string ip, string port, int timeout = 3000)
    {
        Socket? candidate = null;
        try
        {
            if (timeout <= 0) throw new ArgumentOutOfRangeException(nameof(timeout), "连接超时必须大于 0 毫秒。");
            DisconnectClient();
            candidate = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            using CancellationTokenSource cts = new(TimeSpan.FromMilliseconds(timeout));
            candidate.ConnectAsync(new IPEndPoint(IPAddress.Parse(ip), int.Parse(port)), cts.Token).AsTask().GetAwaiter().GetResult();
            if (!candidate.Connected) throw new SocketException((int)SocketError.NotConnected);
            DisconnectClient();
            Socket_Client = candidate;
            candidate = null;
            Socket_ConnectInfo_delegate?.Invoke($"IP：{ip}，Port：{port}，TCP 连接服务器成功！", Socket_Client);
            return true;
        }
        catch (OperationCanceledException) { return FailConnect(Socket_ConnectInfo_delegate, $"Error:CONNECT_TIMEOUT,IP：{ip}，Port：{port}，TCP 连接超过 {timeout}ms，准备重试。", candidate); }
        catch (SocketException e) { return FailConnect(Socket_ErrorInfo_delegate, $"Error:CONNECT_FAILED,IP：{ip}，Port：{port}，SocketError={e.SocketErrorCode}，原因：{e.Message}", candidate); }
        catch (Exception e) { return FailConnect(Socket_ErrorInfo_delegate, $"Error:CONNECT_SETUP,IP：{ip}，Port：{port}，连接参数或初始化失败，原因：{e.Message}", candidate); }
        finally { CloseSocket(candidate); }
    }

    /// <summary>通知连接失败事件并统一返回 <see langword="false"/>。</summary>
    private static bool FailConnect(Socket_T_delegate<string>? callback, string message, Socket? candidate)
    {
        callback?.Invoke(message, candidate);
        return false;
    }

    /// <summary>关闭并清理主动客户端 Socket。</summary>
    public void DisconnectClient()
    {
        Socket? s = Socket_Client;
        Socket_Client = null;
        CloseSocket(s);
    }

    /// <summary>同步发送一帧业务数据并按协议等待接收确认回执。</summary>
    public bool TrySend_Val<T>(Socket_Robot_Protocols_Enum protocol, Vision_Model_Enum model, T value, int timeout = 1000)
    {
        string stage = "准备请求";
        try
        {
            Socket socket = Socket_Client ?? throw new SocketException((int)SocketError.NotConnected);
            if (!IsClientConnected) throw new SocketException((int)SocketError.NotConnected);
            socket.ReceiveTimeout = socket.SendTimeout = timeout;
            stage = "编码请求";
            byte[] sendBytes = new Robot_Socket_Protocol(protocol, model).Socket_Send_Set_Data(value ?? new object()) ?? Array.Empty<byte>();
            if (sendBytes.Length == 0) throw new Exception("Error:-3,现有通讯协议无法解析，请联系开发者！");
            stage = "发送请求";
            SendAll(socket, sendBytes);
            Socket_Send_Meg?.Invoke(sendBytes);
            stage = "等待回执";
            byte[] replyBytes = ReceiveSingleFramedResponse(socket, Socket_Robot, timeout);
            stage = "解析回执";
            var parsed = new Robot_Socket_Protocol(Socket_Robot, replyBytes);
            if (parsed.Vision_Model != Vision_Model_Enum.Mes_Server_Info_Rece_Data) throw new InvalidDataException($"收到非看板回执功能码：{parsed.Vision_Model}。");
            Mes_Server_Info_Data_Send? ack = parsed.Socket_Receive_Get_Date<Mes_Server_Info_Data_Send>();
            if (ack is null || Mes_Receive_Info_Data_Delegate is null) throw new InvalidDataException("看板回执为空或未注册回执处理器。");
            Mes_Receive_Info_Data_Delegate.Invoke(ack);
            Socket_Receive_Meg?.Invoke(replyBytes);
            return true;
        }
        catch (SocketException e) { return FailKanban($"Error:KANBAN_SOCKET,阶段={stage}，SocketError={e.SocketErrorCode}，原因：{e.Message}"); }
        catch (Exception e) { return FailKanban($"Error:KANBAN_PROTOCOL,阶段={stage}，原因：{e.Message}"); }
    }

    /// <summary>上报看板通信故障并主动断开当前客户端会话。</summary>
    private bool FailKanban(string message)
    {
        Socket_ErrorInfo_delegate?.Invoke(message, Socket_Client);
        DisconnectClient();
        return false;
    }

    /// <summary>绑定地址端口并启动客户端监听循环；如已在运行则先行停止旧服务。</summary>
    public void Server_Strat(string ip, string port)
    {
        Exception? failure = null;
        Socket? listener = null;
        lock (_serverSync)
        {
            Sever_End();
            ServerStartError = string.Empty;
            try
            {
                listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                listener.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                listener.Bind(new IPEndPoint(IPAddress.Parse(ip), int.Parse(port)));
                listener.Listen(100);
                Socket_Sever = listener;
                ServerStarted = true;
                _acceptCts = new CancellationTokenSource();
                CancellationToken token = _acceptCts.Token;
                _ = Task.Run(() => AcceptLoopAsync(listener, token), CancellationToken.None);
            }
            catch (Exception error)
            {
                failure = error;
                ServerStartError = error.Message;
                CloseSocket(listener);
            }
        }
        if (failure is not null) Socket_ErrorInfo_delegate?.Invoke($"Error:-7,IP：{ip}，Port：{port}，开启服务失败！原因：{failure.Message}", listener);
    }

    /// <summary>停止服务端监听并立即关闭释放所有活动客户端会话。</summary>
    public void Sever_End()
    {
        lock (_serverSync)
        {
            ServerStarted = false;
            CancellationTokenSource? cts = _acceptCts;
            _acceptCts = null;
            if (cts is not null) TryIgnore(cts.Cancel);
            cts?.Dispose();
            Socket? listener = Socket_Sever;
            Socket_Sever = null;
            Socket[] clients = [.. _serverClients];
            _serverClients.Clear();
            foreach (Socket sock in clients) CloseSocket(sock);
            CloseSocket(listener);
        }
    }

    /// <summary>异步接收新连接、实施上限拦截，并为有效会话派生高优先级接收线程。</summary>
    private async Task AcceptLoopAsync(Socket listener, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            Socket? accepted = null;
            bool registered = false;
            try
            {
                accepted = await listener.AcceptAsync(token).ConfigureAwait(false);
                accepted.NoDelay = true;
                bool rejected = false;
                lock (_serverSync)
                {
                    if (!ServerStarted || !ReferenceEquals(listener, Socket_Sever) || token.IsCancellationRequested)
                    {
                        CloseSocket(accepted);
                        return;
                    }
                    if (_serverClients.Count >= MaxServerConnections) rejected = true;
                    else
                    {
                        _serverClients.Add(accepted);
                        ConnectNumber++;
                        registered = true;
                    }
                }
                if (rejected)
                {
                    Socket_ErrorInfo_delegate?.Invoke($"Error:-17,连接数超过上限 {MaxServerConnections}，拒绝新连接。", accepted);
                    CloseSocket(accepted);
                    continue;
                }
                Socket_ConnectInfo_delegate?.Invoke($"{listener.LocalEndPoint}:连接进来了", accepted);
                Socket client = accepted;
                accepted = null;
                Thread worker = new(() => ClientReceiveLoop(client)) { IsBackground = true, Name = "HanGao.MesSocketReceive" };
                TryIgnore(() => worker.Priority = ThreadPriority.Highest);
                worker.Start();
            }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException)
            {
                CloseSocket(accepted);
                return;
            }
            catch (Exception e)
            {
                if (registered && accepted is not null) CloseClientWithError(accepted, "Error:-16" + e.Message);
                else if (ServerStarted && ReferenceEquals(listener, Socket_Sever)) Socket_ErrorInfo_delegate?.Invoke("Error:-16" + e.Message);
                CloseSocket(accepted);
            }
        }
    }

    /// <summary>服务端单客户端持续读取线程：支持协议成帧与定长块模式，并在异常时回收会话。</summary>
    private void ClientReceiveLoop(Socket socket)
    {
        EndPoint? remote = null;
        TryIgnore(() => remote = socket.RemoteEndPoint);
        try
        {
            if (!UseFramedReceive)
            {
                byte[] buf = ArrayPool<byte>.Shared.Rent(Receive_Buffer_Size);
                try
                {
                    while (true)
                    {
                        int n = socket.Receive(buf, 0, Receive_Buffer_Size, SocketFlags.None);
                        if (!IsClientActive(socket)) return;
                        if (n == 0)
                        {
                            CloseClientWithError(socket, $"Error:-9,{remote}: 断开连接! ");
                            return;
                        }
                        ProcessReceivedMessage(socket, buf.AsSpan(0, n).ToArray());
                    }
                }
                finally { ArrayPool<byte>.Shared.Return(buf); }
            }
            socket.ReceiveTimeout = ServerReceiveTimeoutMilliseconds;
            try { PumpFramedBytes(socket, Socket_Robot, ServerReceiveTimeoutMilliseconds, false, () => IsClientActive(socket), frame => ProcessReceivedMessage(socket, frame)); }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.TimedOut) { throw new TimeoutException($"客户端连接空闲超过 {ServerReceiveTimeoutMilliseconds}ms，已释放。", ex); }
            catch (EndOfStreamException) { if (IsClientActive(socket)) CloseClientWithError(socket, "Error:-9,客户端断开连接！"); }
        }
        catch (XmlException ex) { CloseClientWithError(socket, "Error:-11,XML 报文不完整或格式错误：" + ex.Message); }
        catch (Exception ex) { CloseClientWithError(socket, "Error:-11," + ex.Message); }
    }

    /// <summary>读取客户端单条回执帧并在退出时恢复套接字原始超时。</summary>
    private static byte[] ReceiveSingleFramedResponse(Socket socket, Socket_Robot_Protocols_Enum protocol, int totalTimeoutMs)
    {
        int origTimeout = socket.ReceiveTimeout;
        byte[]? result = null;
        try
        {
            PumpFramedBytes(socket, protocol, totalTimeoutMs, true, static () => true, frame => result = frame);
            return result ?? throw new SocketException((int)SocketError.ConnectionReset);
        }
        catch (EndOfStreamException) { throw new SocketException((int)SocketError.ConnectionReset); }
        finally { TryIgnore(() => socket.ReceiveTimeout = origTimeout); }
    }

    /// <summary>共享协议流式读帧泵：统筹超时预算、缓冲上限与增量帧提取，供服务端与客户端共用。</summary>
    private static void PumpFramedBytes(Socket socket, Socket_Robot_Protocols_Enum protocol, int totalTimeoutMs, bool stopAtFirstFrame, Func<bool> shouldContinue, Action<byte[]> onFrame)
    {
        byte[] chunk = ArrayPool<byte>.Shared.Rent(StreamReadChunkSize);
        List<byte> pending = new(StreamReadChunkSize);
        Stopwatch watch = Stopwatch.StartNew();
        try
        {
            while (true)
            {
                if (stopAtFirstFrame && totalTimeoutMs > 0)
                {
                    long remaining = totalTimeoutMs - watch.ElapsedMilliseconds;
                    if (remaining <= 0) throw new SocketException((int)SocketError.TimedOut);
                    socket.ReceiveTimeout = (int)remaining;
                }
                int length = socket.Receive(chunk, 0, StreamReadChunkSize, SocketFlags.None);
                if (!shouldContinue()) return;
                if (length == 0)
                {
                    if (!stopAtFirstFrame) Robot_Socket_Protocol.EnsureNoIncompleteFrameOnClose(protocol, pending);
                    throw new EndOfStreamException();
                }
                pending.AddRange(chunk.AsSpan(0, length));
                if (pending.Count > MaxStreamFrameSize) throw new InvalidDataException($"协议报文超过 {MaxStreamFrameSize} 字节上限。");
                while (true)
                {
                    bool hasFrame = Robot_Socket_Protocol.TryExtractFrame(protocol, pending, out byte[] frame, out int consumed);
                    if (consumed > 0) pending.RemoveRange(0, consumed);
                    if (!hasFrame) break;
                    onFrame(frame);
                    if (stopAtFirstFrame) return;
                }
            }
        }
        finally { ArrayPool<byte>.Shared.Return(chunk); }
    }

    /// <summary>解码完整入站帧、调用对应业务回调并回传应答，完成后触发原始报文监视事件。</summary>
    private void ProcessReceivedMessage(Socket socket, byte[] rawFrame)
    {
        if (!IsClientActive(socket)) return;
        var protocol = new Robot_Socket_Protocol(Socket_Robot, rawFrame);
        byte[] reply = protocol.Vision_Model switch
        {
            Vision_Model_Enum.Mes_Info_Data => protocol.Socket_Send_Set_Data(Robot_Info_Model_Data_Delegate?.Invoke(protocol.Socket_Receive_Get_Date<Robot_Mes_Info_Data_Receive>()!, socket) ?? new Robot_Mes_Info_Data_Send()) ?? Array.Empty<byte>(),
            Vision_Model_Enum.Mes_Server_Info_Send_Data => protocol.Socket_Send_Set_Data(Mes_Server_Info_Data_Delegate?.Invoke(protocol.Socket_Receive_Get_Date<Mes_Server_Info_Data_Receive>()!, socket) ?? new Mes_Server_Info_Data_Send()) ?? Array.Empty<byte>(),
            Vision_Model_Enum.Unknown => throw new Exception("Error:-9,现有通讯协议无法解析，请联系开发者！"),
            _ => Array.Empty<byte>()
        };
        if (reply.Length == 0) throw new Exception("Error:-10,现有通讯协议无法解析，请联系开发者！");
        if (!IsClientActive(socket)) return;
        socket.SendTimeout = ServerSendTimeoutMilliseconds;
        SendAll(socket, reply);
        Socket_Send_Meg?.Invoke(reply);
        Socket_Receive_Meg?.Invoke(rawFrame);
    }

    /// <summary>线程安全判断套接字是否仍属于当前活动会话。</summary>
    private bool IsClientActive(Socket socket) { lock (_serverSync) return _serverClients.Contains(socket); }

    /// <summary>移除指定客户端会话、触发错误通知并关闭关联套接字。</summary>
    private void CloseClientWithError(Socket socket, string message)
    {
        lock (_serverSync) if (!_serverClients.Remove(socket)) return;
        try { Socket_ErrorInfo_delegate?.Invoke(message, socket); }
        finally { CloseSocket(socket); }
    }

    /// <summary>循环将全部字节完整发送至阻塞 TCP 套接字。</summary>
    private static void SendAll(Socket socket, byte[] data)
    {
        int offset = 0;
        while (offset < data.Length)
        {
            int sent = socket.Send(data, offset, data.Length - offset, SocketFlags.None);
            if (sent <= 0) throw new SocketException((int)SocketError.ConnectionReset);
            offset += sent;
        }
    }

    /// <summary>优雅关闭并释放指定套接字句柄。</summary>
    private static void CloseSocket(Socket? socket)
    {
        if (socket is null) return;
        TryIgnore(() => socket.Shutdown(SocketShutdown.Both));
        TryIgnore(socket.Close);
        TryIgnore(socket.Dispose);
    }

    /// <summary>执行清理性质的操作并忽略非关键释放异常。</summary>
    private static void TryIgnore(Action action) { try { action(); } catch { } }
}
