using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HanGao.RobotInfo.Modbus;
using PropertyChanged;
using Robot_Info_Mes.Model;
using Roboto_Socket_Library;
using Roboto_Socket_Library.Model;
using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using Application = System.Windows.Application;

namespace Robot_Info_Mes.ViewModel
{
    /// <summary>
    /// Client 与 Server 两种运行角色共用的主视图模型协调器。
    /// </summary>
    /// <remarks>
    /// 本类型只负责配置装入、角色分派、窗口退出清理，并将全部业务功能归属到各自独立的功能属性上：
    /// <see cref="Production"/>、<see cref="Communication"/>、<see cref="Process"/>、
    /// <see cref="Simulation"/>、<see cref="Modbus"/>、<see cref="Monitor"/> 与 <see cref="ServerKanban"/>。
    /// </remarks>
    [AddINotifyPropertyChangedInterface]
    public class Robot_Info_VM : ObservableRecipient
    {
        private bool _shutdownCompleted;
        private bool _shutdownInProgress;

        /// <summary>
        /// 读取配置并按启动角色建立对应的通信、计时、持久化和图表流程。
        /// </summary>
        public Robot_Info_VM() : this(null)
        {
        }

        /// <summary>使用传入配置创建隔离的采集端状态，供本机回环和界面验证。</summary>
        internal Robot_Info_VM(File_Int_Model? offlineConfiguration)
        {
            bool offline = offlineConfiguration is not null;
            string? recoveryMessage = null;
            if (offline)
            {
                File_Int_Parameters = offlineConfiguration!;
            }
            else if (!IsInDesignMode)
            {
                // 版本号显示在窗口标题中，便于现场确认当前部署版本。
                Window_Version = Application.ResourceAssembly.GetName().Version!.ToString();

                // 全局配置决定本机角色以及后续所有端口、周期和工艺目标；优先复用启动页已读配置，避免重复读盘。
                if (App.StartupConfiguration is { } startupConfig)
                {
                    File_Int_Parameters = startupConfig;
                    if (!string.IsNullOrEmpty(App.StartupRecoveryMessage))
                    {
                        recoveryMessage = App.StartupRecoveryMessage;
                    }
                }
                else
                {
                    File_Int_Parameters = File_Xml_Model.Read_Xml_File_Or_Default<File_Int_Model>(
                        message => recoveryMessage = message);
                }
            }

            // 按职责构造并组装所有功能子模块；各功能模块在构造阶段保持无副作用。
            var robotSocket = new Socket_Robot_Info_Parameters_Model();
            Monitor = new MonitorFeature(robotSocket, () => File_Int_Parameters.Mes_Run_Parameters.Socket_Robot_Model);
            ProductionFeature? production = null;
            Topbar = new ClientTopbarFeature();
            Simulation = new SimulationFeature(
                File_Int_Parameters,
                Monitor,
                () => production?.ClearLatestAxes(),
                offline ? static _ => { } : null);
            production = new ProductionFeature(File_Int_Parameters, Simulation, Monitor);
            Production = production;
            Communication = new CommunicationFeature(File_Int_Parameters, robotSocket, Production, Monitor, SaveGlobalSettings, RequestGracefulShutdown);
            Process = new ProcessSettingsFeature(File_Int_Parameters, Production, SaveGlobalSettings);
            ServerKanban = new ServerKanbanFeature(File_Int_Parameters, robotSocket, Monitor, Communication.HandleConnectLog);

            if (!string.IsNullOrEmpty(recoveryMessage))
            {
                Monitor.LogXmlRecovery(recoveryMessage);
            }

            if (offline)
            {
                Simulation.Initialize();
                Production.SyncWeldDisplayState();
            }
            else if (!IsInDesignMode)
            {
                switch (File_Int_Parameters.Window_Startup_Type)
                {
                    case Window_Startup_Type_Enum.Server:
                        ServerKanban.Start();
                        break;

                    case Window_Startup_Type_Enum.Client:
                        InitializeClientRole();
                        break;
                }
            }

            // 窗口关闭前由主 VM 取消本次关闭、清理各功能，再重新关闭窗口。
            WindowClosingCommand = new RelayCommand<CancelEventArgs>(OnWindowClosing);
        }

        /// <summary>当前实例是否由 Visual Studio/Blend 设计器创建。</summary>
        private static bool IsInDesignMode => DesignerProperties.GetIsInDesignMode(new DependencyObject());

        /// <summary>当前程序集版本，显示在主窗口标题中。</summary>
        public string Window_Version { set; get; } = string.Empty;

        /// <summary>从 Configs_Data.Xml 读取的启动、通信与工艺参数。</summary>
        public File_Int_Model File_Int_Parameters { set; get; } = new();

        /// <summary>窗口 Closing 事件命令；取消关闭并在清理完成后重新关闭。</summary>
        public IRelayCommand<CancelEventArgs> WindowClosingCommand { get; }

        /// <summary>采集端顶部菜单、状态细节与设置/监视弹层交互状态协调器。</summary>
        public ClientTopbarFeature Topbar { get; }

        /// <summary>客户端生产节拍、OEE 曲线、产量统计与设备状态功能。</summary>
        public ProductionFeature Production { get; }

        /// <summary>机器人通信监听、看板上报、Ping 状态及通信参数设置功能。</summary>
        public CommunicationFeature Communication { get; }

        /// <summary>工艺节拍、标准产量、OEE 阈值与图表滚动控制功能。</summary>
        public ProcessSettingsFeature Process { get; }

        /// <summary>三维数字仿真模型、协议一致性检查与仿真参数功能。</summary>
        public SimulationFeature Simulation { get; }

        /// <summary>Modbus TCP 的配置、状态、命令和点位编辑。</summary>
        public RobotModbusFeature Modbus { get; private set; } = null!;

        /// <summary>通信收发报文监视与全局系统日志功能。</summary>
        public MonitorFeature Monitor { get; }

        /// <summary>看板端设备快照接收、归并排序、离线检查及轮播滚动功能。</summary>
        public ServerKanbanFeature ServerKanban { get; }

        /// <summary>按采集端角色恢复历史状态、构建三维模型与 Modbus 服务，并启动监听和看板上报。</summary>
        private void InitializeClientRole()
        {
            Production.LoadPersistedData();
            Simulation.Initialize();
            Production.SyncWeldDisplayState();

            // Modbus 使用独立 XML；配置、状态和命令统一放在一个功能对象里。
            string modbusConfigurationPath =
                File_Xml_Model.GetXml_Path<RobotInfoModbusConfiguration>(Get_Xml_File_Enum.File_Path);
            Modbus = new RobotModbusFeature(
                modbusConfigurationPath,
                () =>
                {
                    RobotInfoModbusConfiguration configuration =
                        File_Xml_Model.Read_Xml_File_Or_Default<RobotInfoModbusConfiguration>(Monitor.LogXmlRecovery);
                    configuration.ConfigurationFilePath = modbusConfigurationPath;
                    return configuration;
                },
                configuration => File_Xml_Model.Save_Xml(configuration),
                () =>
                {
                    var addresses = new List<string>();
                    Socket_Receive.GetLocalIP(ref addresses);
                    return addresses;
                },
                // Modbus 功能库的日志回调仍带图标参数；统一只写日志，不弹窗。
                (message, _) => Monitor.AddLog(message),
                Production.CreateLiveModbusRegisterData);
            Modbus.Initialize();

            // 上次保存若不属于今天，先清理只属于“当日”的指标。
            Production.EnsureStatisticsDate(DateTime.Now);

            // 对本机所有 IPv4 地址监听机器人连接，再恢复计时、无线网卡发现和看板/Wi-Fi 联动上报链路。
            Communication.StartRobotListeners();
            Production.StartTimersAndPersistence();
            Communication.Wifi.RefreshWirelessDiscovery();
            Communication.StartKanbanSync();

            // 等主窗口消息循环就绪后再监听端口，启动失败只进入日志和右上角状态，不阻塞界面加载。
            SocketListenerUtility.AppDispatcher?.BeginInvoke(
                DispatcherPriority.ApplicationIdle,
                new Action(async () => await Modbus.StartIfEnabledAsync()));
        }

        /// <summary>保存全局通信与工艺配置到 Configs_Data.Xml，并同步运行态参考目标、Wi-Fi 保活参数与品牌校验。</summary>
        private void SaveGlobalSettings()
        {
            try
            {
                // 统一持久化整个配置对象，双向绑定值一并保存。
                File_Xml_Model.Save_Xml(File_Int_Parameters);
                Production?.ApplyStandardAndCycleSettings();
                Communication?.Wifi.ApplyConfigurationChanges();
                Simulation?.RefreshProtocolMismatchWarning(logWarning: true);
                Monitor.AddLog("保存设置参数成功！焊接开关与 Wi-Fi 重连参数已生效，端口等通信参数重启软件生效。");
            }
            catch (Exception exception)
            {
                Monitor.AddLog("保存设置参数失败！原因：" + exception.Message);
            }
        }

        /// <summary>由子功能（如普通权限下发起“管理员重启”）请求有序关闭主窗口，触发完整清理并释放端口。</summary>
        private void RequestGracefulShutdown()
        {
            SocketListenerUtility.InvokeOnUi(() => Application.Current?.MainWindow?.Close());
        }

        /// <summary>第一次关闭先取消并启动清理；完成后由 Dispatcher 再次关闭。</summary>
        private void OnWindowClosing(CancelEventArgs? eventArgs)
        {
            if (eventArgs is null || _shutdownCompleted) return;

            eventArgs.Cancel = true;
            if (_shutdownInProgress) return;

            _shutdownInProgress = true;
            _ = ShutdownAndCloseAsync();
        }

        /// <summary>释放定时器、Modbus 等后台服务，然后把最终关闭排回 UI 队列。</summary>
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
            catch
            {
                // 清理失败不能阻止窗口关闭。
            }

            _shutdownCompleted = true;
            _shutdownInProgress = false;

            // 退出阶段 Application.Current 可能已为空；没有 Dispatcher 时无需再关闭窗口。
            SocketListenerUtility.AppDispatcher?.BeginInvoke(
                DispatcherPriority.ApplicationIdle,
                new Action(() => Application.Current?.MainWindow?.Close()));
        }
    }
}
