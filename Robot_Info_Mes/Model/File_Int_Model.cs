using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Xml;
using HanGao.RobotInfo.Modbus;
using static Roboto_Socket_Library.Model.Roboto_Socket_Model;

namespace Robot_Info_Mes.Model;

/// <summary>应用配置文件根模型，集中保存启动角色、运行参数、工艺标准、数字仿真及 Wi-Fi 配置。</summary>
[Serializable]
public partial class File_Int_Model : ObservableObject
{
    /// <summary>本机启动角色（采集端或汇总看板）。</summary>
    [ObservableProperty] public partial Window_Startup_Type_Enum Window_Startup_Type { get; set; } = Window_Startup_Type_Enum.Client;
    /// <summary>通信与运行周期参数。</summary>
    [ObservableProperty] public partial Mes_Run_Parameters_Model Mes_Run_Parameters { get; set; } = new();
    /// <summary>OEE 与工艺标准目标值。</summary>
    [ObservableProperty] public partial Mes_Standard_Time_Model Mes_Standard_Time { get; set; } = new();
    /// <summary>三维数字仿真装配与视口参数。</summary>
    [ObservableProperty] public partial DigitalSimulationConfiguration Mes_Digital_Simulation { get; set; } = new();
    /// <summary>客户端 Wi-Fi 强关联检测与阶梯重连配置。</summary>
    public WifiReconnectConfiguration Mes_Wifi_Reconnect { get; set => SetProperty(ref field, value ?? new WifiReconnectConfiguration()); } = new();
}

/// <summary>单台设备的班次与 OEE 目标基准模型。</summary>
[Serializable]
public partial class Mes_Standard_Time_Model : ObservableObject
{
    /// <summary>单件标准节拍（秒）。</summary>
    [ObservableProperty] public partial double Work_Standard_Time { get; set; } = 60;
    /// <summary>每日计划作业时长（小时）。</summary>
    [ObservableProperty] public partial double Work_Standard_Hours { get; set; } = 8;
    /// <summary>每日目标最大产量（件）。</summary>
    [ObservableProperty] public partial int Robot_Work_ABCD_Number_Max { get; set; } = 350;
    /// <summary>时间稼动率目标（%）。</summary>
    [ObservableProperty] public partial int Work_Availability_Factor_Max { get; set; } = 60;
    /// <summary>性能稼动率目标（%）。</summary>
    [ObservableProperty] public partial int Work_Performance_Factor_Max { get; set; } = 90;
}

/// <summary>基于固定 ProgramData 路径、Users 共享权限与原子替换的 XML 持久化工具。</summary>
public class File_Xml_Model
{
    private static readonly ConcurrentDictionary<string, object> FileWriteLocks = new(StringComparer.OrdinalIgnoreCase);
    private static readonly SecurityIdentifier BuiltinUsersSid = new(WellKnownSidType.BuiltinUsersSid, null);
    private static readonly ConcurrentDictionary<string, byte> EnsuredDirs = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Robot_Process_Int_Enum[] DefaultServerProcesses =
    [
        Robot_Process_Int_Enum.R_Side_7, Robot_Process_Int_Enum.R_Side_8, Robot_Process_Int_Enum.R_Side_9,
        Robot_Process_Int_Enum.Panel_Surround_7, Robot_Process_Int_Enum.Panel_Surround_8, Robot_Process_Int_Enum.Panel_Surround_9,
        Robot_Process_Int_Enum.Panel_Welding_1, Robot_Process_Int_Enum.Panel_Welding_2,
        Robot_Process_Int_Enum.LaserCutting_1, Robot_Process_Int_Enum.Spot_Surround_1,
    ];

    /// <summary>读取指定模型 XML；文件不存在时写入并返默认实例。</summary>
    public static T1 Read_Xml_File<T1>() where T1 : new()
    {
        string path = GetXml_Path<T1>(Get_Xml_File_Enum.File_Path);
        if (File.Exists(path)) return Read_Xml<T1>(rejectUnknownMembers: typeof(T1) == typeof(RobotInfoModbusConfiguration));
        T1 model = CreateDefaultXmlModel<T1>();
        Save_Xml(model);
        return model;
    }

    /// <summary>容错读取配置；失败时保留加时间戳 `.bad-` 备份并使用默认参数。</summary>
    public static T1 Read_Xml_File_Or_Default<T1>(Action<string>? onError = null) where T1 : new()
    {
        try { return Read_Xml_File<T1>(); }
        catch (Exception ex)
        {
            string path;
            try { path = GetXml_Path<T1>(Get_Xml_File_Enum.File_Path); } catch { path = "（路径未知）"; }
            string damaged = path;
            if (path != "（路径未知）")
            {
                damaged = $"{path}.bad-{DateTime.Now:yyyyMMddHHmmssfff}";
                try { File.Move(path, damaged); } catch { damaged = path; }
            }
            onError?.Invoke($"读取 {typeof(T1).Name} 失败，本次使用默认参数。原文件已保留为：{damaged}；原因：{ex.GetBaseException().Message}");
            return new T1();
        }
    }

    /// <summary>返回公共应用数据目录下本软件根目录。</summary>
    internal static string GetAppDataRootPath() => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "HanGao", "Robot_Info_Mes");

    /// <summary>获取指定模型对应的 XML 目录或完整文件路径。</summary>
    public static string GetXml_Path<T1>(Get_Xml_File_Enum targetKind)
    {
        string root = GetAppDataRootPath();
        (string folderName, string fileName) = typeof(T1) switch
        {
            Type t when t == typeof(File_Int_Model) => ("Configs", "Configs_Data.Xml"),
            Type t when t == typeof(RobotInfoModbusConfiguration) => ("Configs", "ModbusTcp_Config.Xml"),
            Type t when t == typeof(Mes_Robot_Info_Model) => ("Mes_Info", "Mes_Robot_Info.Xml"),
            Type t when t == typeof(Work_Factor_Seried_Model) => ("Mes_Info", $"{DateTime.Now:yyyy-MM}_Work_Data.Xml"),
            Type t when t == typeof(Mes_Server_Info_Data) => ("Server_Date", $"{DateTime.Now:yyyy-MM}.Xml"),
            _ => throw new Exception("读取文件地址类型错误！"),
        };
        string folder = Path.Combine(root, folderName);
        EnsureSharedDirectory(root);
        EnsureSharedDirectory(folder);
        return targetKind switch
        {
            Get_Xml_File_Enum.Folder_Path => folder,
            Get_Xml_File_Enum.File_Path => Path.Combine(folder, fileName),
            _ => throw new Exception("读取文件地址类型错误！"),
        };
    }

    /// <summary>将模型序列化为无命名空间 UTF-8 XML 字节。</summary>
    internal static byte[] Serialize_Xml<T1>(T1 data)
    {
        try
        {
            var settings = new XmlWriterSettings { OmitXmlDeclaration = true, Encoding = new UTF8Encoding(false), Indent = true, WriteEndDocumentOnClose = false };
            var ns = new XmlSerializerNamespaces();
            ns.Add(string.Empty, string.Empty);
            using var ms = new MemoryStream(16 * 1024);
            using (var writer = XmlWriter.Create(ms, settings)) KUKA_Send_Receive_Xml.GetSerializer(typeof(T1)).Serialize(writer, data, ns);
            return ms.ToArray();
        }
        catch (Exception e) { throw new Exception("保存文件失败！,原因：" + e.Message); }
    }

    /// <summary>原子保存已序列化 XML 字节到模型对应路径。</summary>
    internal static void Write_Xml_Bytes<T1>(byte[] bytes) => Write_Xml_Bytes_To_Path(GetXml_Path<T1>(Get_Xml_File_Enum.File_Path), bytes);

    /// <summary>带互斥锁、只读清理、Users 权限继承与原位覆写回退的文件写入。</summary>
    internal static void Write_Xml_Bytes_To_Path(string filePath, byte[] bytes)
    {
        string fullPath = Path.GetFullPath(filePath);
        string? folder = Path.GetDirectoryName(fullPath);
        lock (FileWriteLocks.GetOrAdd(fullPath, static _ => new object()))
        {
            try
            {
                if (!string.IsNullOrEmpty(folder)) EnsureSharedDirectory(folder);
                ClearBlockingAttributes(fullPath);
                string temp = $"{fullPath}.{Guid.NewGuid():N}.tmp";
                try
                {
                    using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                        fs.Write(bytes, 0, bytes.Length);
                    var fi = new FileInfo(temp);
                    TryGrantUsersModify(fi.GetAccessControl, fi.SetAccessControl, InheritanceFlags.None);
                    ReplaceTargetFile(temp, fullPath, bytes);
                }
                finally
                {
                    if (File.Exists(temp)) try { File.Delete(temp); } catch { }
                }
            }
            catch (UnauthorizedAccessException e) { throw new Exception(BuildAccessDeniedMessage(fullPath, e), e); }
            catch (Exception e) { throw new Exception("保存文件失败！,原因：" + e.Message, e); }
        }
    }

    /// <summary>确保共享目录存在并为本机 Users 组授予修改权限。</summary>
    internal static void EnsureSharedDirectory(string directoryPath)
    {
        string dir = Path.GetFullPath(directoryPath);
        bool existed = Directory.Exists(dir);
        Directory.CreateDirectory(dir);
        if (existed && !EnsuredDirs.TryAdd(dir, 0)) return;
        var di = new DirectoryInfo(dir);
        TryGrantUsersModify(di.GetAccessControl, di.SetAccessControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit);
        EnsuredDirs.TryAdd(dir, 0);
    }

    /// <summary>将模型序列化并原子保存到对应 XML 文件。</summary>
    public static void Save_Xml<T1>(T1 data) => Write_Xml_Bytes<T1>(Serialize_Xml(data));

    /// <summary>从 XML 文件反序列化完整模型并可选校验未知成员。</summary>
    public static T1 Read_Xml<T1>(bool rejectUnknownMembers = false) where T1 : new()
    {
        try
        {
            string path = GetXml_Path<T1>(Get_Xml_File_Enum.File_Path);
            XmlSerializer serializer = rejectUnknownMembers ? new XmlSerializer(typeof(T1)) : KUKA_Send_Receive_Xml.GetSerializer(typeof(T1));
            if (rejectUnknownMembers)
            {
                serializer.UnknownElement += (_, e) => throw new InvalidOperationException($"XML 包含未知元素 <{e.Element.Name}>，位置：第 {e.LineNumber} 行，第 {e.LinePosition} 列。");
                serializer.UnknownAttribute += (_, e) => throw new InvalidOperationException($"XML 包含未知属性 {e.Attr.Name}，位置：第 {e.LineNumber} 行，第 {e.LinePosition} 列。");
            }
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(fs);
            return (T1)serializer.Deserialize(reader)!;
        }
        catch (Exception e) { throw new Exception($"读取“{typeof(T1).Name}”文件失败！原因：{e.GetBaseException().Message}", e); }
    }

    /// <summary>首次建档时为特定模型生成带默认设备列表或点位的实例。</summary>
    private static T1 CreateDefaultXmlModel<T1>() where T1 : new()
    {
        if (typeof(T1) == typeof(RobotInfoModbusConfiguration)) return (T1)(object)RobotInfoModbusConfiguration.CreateDefault();
        if (typeof(T1) != typeof(Mes_Server_Info_Data)) return new T1();
        ObservableCollection<Mes_Server_Info_List_Model> items = [.. DefaultServerProcesses.Select(p => new Mes_Server_Info_List_Model { Mes_Robot_Info_Model_Data = new Mes_Robot_Info_Model { Robot_Info_Data = new() { Robot_Process_Int = p } } })];
        return (T1)(object)new Mes_Server_Info_Data { Mes_Server_Model_List = items, File_Update_Time = DateTime.Now };
    }

    /// <summary>清除阻碍写入替换的只读、隐藏和系统文件属性。</summary>
    private static void ClearBlockingAttributes(string filePath)
    {
        if (!File.Exists(filePath)) return;
        const FileAttributes blocking = FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System;
        FileAttributes attrs = File.GetAttributes(filePath);
        if ((attrs & blocking) != 0) File.SetAttributes(filePath, (attrs & ~blocking) == 0 ? FileAttributes.Normal : attrs & ~blocking);
    }

    /// <summary>优先原子重命名替换；仅有写权限无删除权限时原位覆写。</summary>
    private static void ReplaceTargetFile(string tempPath, string fullPath, byte[] bytes)
    {
        try { File.Move(tempPath, fullPath, true); }
        catch (UnauthorizedAccessException moveEx) when (File.Exists(fullPath))
        {
            try
            {
                using (var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Write, FileShare.Read, 4096, FileOptions.WriteThrough))
                {
                    fs.Write(bytes, 0, bytes.Length);
                    fs.SetLength(bytes.Length);
                }
                var fi = new FileInfo(fullPath);
                TryGrantUsersModify(fi.GetAccessControl, fi.SetAccessControl, InheritanceFlags.None);
            }
            catch (UnauthorizedAccessException) { ExceptionDispatchInfo.Capture(moveEx).Throw(); }
        }
    }

    /// <summary>构建带目录修复命令指引的权限异常说明。</summary>
    private static string BuildAccessDeniedMessage(string fullPath, UnauthorizedAccessException ex)
    {
        string root = GetAppDataRootPath(), dir = fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? root : Path.GetDirectoryName(fullPath) ?? fullPath;
        return $"保存文件失败！,原因：{ex.Message}（可能由管理员或其他 Windows 账号创建导致无写入权限，请以管理员身份运行一次软件，或执行 icacls \"{dir}\" /grant \"*S-1-5-32-545:(OI)(CI)M\" /T 修复目录权限）";
    }

    /// <summary>为本机 Users 组授予目录或文件修改权限。</summary>
    private static void TryGrantUsersModify<TSec>(Func<TSec> getSec, Action<TSec> setSec, InheritanceFlags inheritance) where TSec : FileSystemSecurity
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            TSec sec = getSec();
            bool has = sec.GetAccessRules(true, true, typeof(SecurityIdentifier)).OfType<FileSystemAccessRule>().Any(r =>
                r.AccessControlType == AccessControlType.Allow && BuiltinUsersSid.Equals(r.IdentityReference) && (r.FileSystemRights & FileSystemRights.Modify) == FileSystemRights.Modify
                && (inheritance == InheritanceFlags.None || ((r.InheritanceFlags & (InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit)) == (InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit) && (r.PropagationFlags & (PropagationFlags.InheritOnly | PropagationFlags.NoPropagateInherit)) == 0)));
            if (has) return;
            sec.AddAccessRule(new FileSystemAccessRule(BuiltinUsersSid, FileSystemRights.Modify, inheritance, PropagationFlags.None, AccessControlType.Allow));
            setSec(sec);
        }
        catch (UnauthorizedAccessException) { }
        catch (PlatformNotSupportedException) { }
    }
}

/// <summary>持久化路径解析目标种类。</summary>
public enum Get_Xml_File_Enum
{
    /// <summary>包含文件名的完整路径。</summary>
    File_Path,
    /// <summary>父目录路径。</summary>
    Folder_Path,
}

/// <summary>决定同一可执行程序的启动页面角色。</summary>
public enum Window_Startup_Type_Enum
{
    /// <summary>多设备汇总看板窗口。</summary>
    Server,
    /// <summary>单设备采集与三维仿真窗口。</summary>
    Client,
}
