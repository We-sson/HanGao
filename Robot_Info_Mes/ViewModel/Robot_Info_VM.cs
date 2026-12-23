using HanGao.RobotInfo.Modbus;
using Application = System.Windows.Application;

namespace Robot_Info_Mes.ViewModel;

/// <summary>Client 与 Server 两种运行角色共用的主视图模型协调器。</summary>
public partial class Robot_Info_VM : ObservableRecipient
{
    private bool _shutdownCompleted, _shutdownInProgress;

    /// <summary>读取全局配置并按启动角色组装通信、生产、仿真与看板功能模块。</summary>
    public Robot_Info_VM() : this(null) { }

    /// <summary>使用传入配置创建隔离采集端实例，供本机回环测试与视口验证。</summary>
    internal Robot_Info_VM(File_Int_Model? offlineConfiguration)
    {
        bool offline = offlineConfiguration is not null;
        string? recoveryMessage = null;
        if (offline) File_Int_Parameters = offlineConfiguration!;
        else if (!DesignerProperties.GetIsInDesignMode(new DependencyObject()))
        {
            Window_Version = Application.ResourceAssembly.GetName().Version!.ToString();
            if (App.StartupConfiguration is { } startup)
            {
                File_Int_Parameters = startup;
                recoveryMessage = App.StartupRecoveryMessage;
            }
            else File_Int_Parameters = File_Xml_Model.Read_Xml_File_Or_Default<File_Int_Model>(m => recoveryMessage = m);
        }
        var robotSocket = new Socket_Robot_Info_Parameters_Model();
        Monitor = new MonitorFeature(robotSocket, () => File_Int_Parameters.Mes_Run_Parameters.Socket_Robot_Model);
        ProductionFeature? production = null;
        Topbar = new ClientTopbarFeature();
        Simulation = new SimulationFeature(File_Int_Parameters, Monitor, () => production?.ClearLatestAxes(), offline ? static _ => { } : null);
        Production = production = new ProductionFeature(File_Int_Parameters, Simulation, Monitor);
        Communication = new CommunicationFeature(File_Int_Parameters, robotSocket, Production, Monitor, SaveGlobalSettings, RequestGracefulShutdown);
        Process = new ProcessSettingsFeature(File_Int_Parameters, Production, SaveGlobalSettings);
        ServerKanban = new ServerKanbanFeature(File_Int_Parameters, robotSocket, Monitor, Communication.HandleConnectLog);
        if (!string.IsNullOrEmpty(recoveryMessage)) Monitor.LogXmlRecovery(recoveryMessage);
        if (offline)
        {
            Simulation.Initialize();
            Production.SyncWeldDisplayState();
        }
        else if (!DesignerProperties.GetIsInDesignMode(new DependencyObject()))
        {
            if (File_Int_Parameters.Window_Startup_Type == Window_Startup_Type_Enum.Server) ServerKanban.Start();
            else InitializeClientRole();
        }
        WindowClosingCommand = new RelayCommand<CancelEventArgs>(OnWindowClosing);
    }

    /// <summary>当前程序集版本号。</summary>
    [ObservableProperty] public partial string Window_Version { get; set; } = string.Empty;
    /// <summary>应用全局启动、通信与工艺配置模型。</summary>
    [ObservableProperty] public partial File_Int_Model File_Int_Parameters { get; set; } = new();
    /// <summary>窗口关闭清理命令。</summary>
    public IRelayCommand<CancelEventArgs> WindowClosingCommand { get; }
    /// <summary>顶部单行导航与二级弹层状态协调器。</summary>
    public ClientTopbarFeature Topbar { get; }
    /// <summary>客户端生产节拍、OEE 曲线与设备状态功能对象。</summary>
    public ProductionFeature Production { get; }
    /// <summary>机器人监听、看板上报、Ping 与 Wi-Fi 保活功能对象。</summary>
    public CommunicationFeature Communication { get; }
    /// <summary>工艺标准节拍与 OEE 阈值设置功能对象。</summary>
    public ProcessSettingsFeature Process { get; }
    /// <summary>三维数字仿真模型与视口配置功能对象。</summary>
    public SimulationFeature Simulation { get; }
    /// <summary>Modbus TCP 配置、服务端与寄存器状态功能对象。</summary>
    [ObservableProperty] public partial RobotModbusFeature Modbus { get; private set; } = null!;
    /// <summary>原始报文与运行日志监视功能对象。</summary>
    public MonitorFeature Monitor { get; }
    /// <summary>看板端多设备快照汇总与滚动功能对象。</summary>
    public ServerKanbanFeature ServerKanban { get; }

    /// <summary>按采集端角色恢复持久化数据、构建三维视口与 Modbus 服务并启动通信链路。</summary>
    private void InitializeClientRole()
    {
        Production.LoadPersistedData();
        Simulation.Initialize();
        Production.SyncWeldDisplayState();
        string modbusPath = File_Xml_Model.GetXml_Path<RobotInfoModbusConfiguration>(Get_Xml_File_Enum.File_Path);
        Modbus = new RobotModbusFeature(modbusPath, () => LoadModbusConfig(modbusPath), File_Xml_Model.Save_Xml, ReadLocalIps, (msg, _) => Monitor.AddLog(msg), Production.CreateLiveModbusRegisterData);
        Modbus.Initialize();
        Production.EnsureStatisticsDate(DateTime.Now);
        Communication.StartRobotListeners();
        Production.StartTimersAndPersistence();
        Communication.Wifi.RefreshWirelessDiscovery();
        Communication.StartKanbanSync();
        SocketListenerUtility.AppDispatcher?.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(async () => await Modbus.StartIfEnabledAsync()));
    }

    /// <summary>读取 Modbus 配置并在内存补充当前文件路径。</summary>
    private RobotInfoModbusConfiguration LoadModbusConfig(string modbusPath)
    {
        RobotInfoModbusConfiguration cfg = File_Xml_Model.Read_Xml_File_Or_Default<RobotInfoModbusConfiguration>(Monitor.LogXmlRecovery);
        cfg.ConfigurationFilePath = modbusPath;
        return cfg;
    }

    /// <summary>查询本机所有可用 IPv4 地址。</summary>
    private static List<string> ReadLocalIps()
    {
        List<string> addrs = [];
        Socket_Receive.GetLocalIP(ref addrs);
        return addrs;
    }

    /// <summary>保存全局通信与工艺配置到磁盘并热同步关联运行参数。</summary>
    private void SaveGlobalSettings()
    {
        try
        {
            File_Xml_Model.Save_Xml(File_Int_Parameters);
            Production?.ApplyStandardAndCycleSettings();
            Communication?.Wifi.ApplyConfigurationChanges();
            Simulation?.RefreshProtocolMismatchWarning(true);
            Monitor.AddLog("保存设置参数成功！焊接开关与 Wi-Fi 重连参数已生效，端口等通信参数重启软件生效。");
        }
        catch (Exception ex) { Monitor.AddLog("保存设置参数失败！原因：" + ex.Message); }
    }

    /// <summary>请求在 UI 线程有序关闭主窗口。</summary>
    private static void RequestGracefulShutdown() => SocketListenerUtility.InvokeOnUi(() => Application.Current?.MainWindow?.Close());

    /// <summary>拦截首次关闭以异步释放网络与定时器资源。</summary>
    private void OnWindowClosing(CancelEventArgs? e)
    {
        if (e is null || _shutdownCompleted) return;
        e.Cancel = true;
        if (_shutdownInProgress) return;
        _shutdownInProgress = true;
        _ = ShutdownAndCloseAsync();
    }

    /// <summary>停止所有后台服务并安排最终关闭窗口。</summary>
    private async Task ShutdownAndCloseAsync()
    {
        try
        {
            Communication.Stop();
            Production.Stop();
            ServerKanban.Stop();
            Simulation.Detach();
            if (Modbus is not null) await Modbus.DisposeAsync();
        }
        catch { }
        _shutdownCompleted = true;
        _shutdownInProgress = false;
        SocketListenerUtility.AppDispatcher?.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => Application.Current?.MainWindow?.Close()));
    }
}
