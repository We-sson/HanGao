
using System.Diagnostics;
using LiveChartsCore;
using LiveChartsCore.SkiaSharpView;
using Robot_Info_Mes.Model;
using SkiaSharp;
using System.Windows;
using System.Windows.Markup;
using Application = System.Windows.Application;

namespace Robot_Info_Mes
{
    /// <summary>
    /// WPF 应用入口：先建立全局图表渲染规则，再根据持久化配置选择客户端或看板端窗口。
    /// </summary>
    public sealed partial class App : Application
    {
        private static int _defaultLanguageConfigured;

        static App() => ConfigureDefaultLanguage();

        /// <summary>
        /// 将 WPF 控件默认语言设为简体中文，确保全局字体回退命中简体中文字体而非默认日文表；
        /// 重复调用幂等安全，供应用启动与测试进程共用。
        /// </summary>
        internal static void ConfigureDefaultLanguage()
        {
            if (Interlocked.Exchange(ref _defaultLanguageConfigured, 1) != 0)
            {
                return;
            }

            FrameworkElement.LanguageProperty.OverrideMetadata(
                typeof(FrameworkElement),
                new FrameworkPropertyMetadata(XmlLanguage.GetLanguage("zh-CN")));
        }

        /// <summary>
        /// 在任何页面创建图表前完成 LiveCharts 全局配置，并装载 App.xaml 中的共享资源。
        /// </summary>
        public App()
        {

            Configure_LiveCharts();
            this.InitializeComponent();
        }


        /// <summary>启动时已读取的应用配置，供首个 ViewModel 直接复用，避免重复读盘。</summary>
        internal static File_Int_Model? StartupConfiguration { get; private set; }

        /// <summary>若启动读取配置发生损坏恢复，保存告警文本供 ViewModel 记录日志。</summary>
        internal static string? StartupRecoveryMessage { get; private set; }

        /// <summary>
        /// 若启动参数包含 <c>--wait-pid &lt;pid&gt;</c>（由普通权限实例发起“管理员重启”时传入），
        /// 先等待旧进程完成配置落盘并释放机器人/Modbus 监听端口，再继续初始化新实例。
        /// </summary>
        internal static void WaitForPreviousInstanceExitIfRequested(string[]? args, int timeoutMilliseconds = 5000)
        {
            if (args is null || args.Length < 2)
            {
                return;
            }

            for (int i = 0; i < args.Length - 1; i++)
            {
                if (!string.Equals(args[i], "--wait-pid", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (int.TryParse(args[i + 1], out int previousPid)
                    && previousPid > 0
                    && previousPid != Environment.ProcessId)
                {
                    try
                    {
                        using Process previous = Process.GetProcessById(previousPid);
                        if (!previous.HasExited)
                        {
                            previous.WaitForExit(Math.Clamp(timeoutMilliseconds, 200, 15_000));
                        }
                    }
                    catch
                    {
                        // 旧进程已退出或权限边界导致无法句柄等待时直接继续启动。
                    }
                }

                break;
            }
        }

        /// <summary>
        /// 读取公共配置目录中的启动角色，并把对应窗口设为本次进程的启动页。
        /// </summary>
        private void Application_Startup(object sender, StartupEventArgs e)

        {
            WaitForPreviousInstanceExitIfRequested(e.Args);

            // 配置损坏时自动改名并用默认值继续启动，避免程序在创建窗口前退出。
            string? recoveryMessage = null;
            File_Int_Model File_Int = File_Xml_Model.Read_Xml_File_Or_Default<File_Int_Model>(
                message => recoveryMessage = message);
            StartupConfiguration = File_Int;
            StartupRecoveryMessage = recoveryMessage;
            Application currApp = Application.Current;


            // 同一份程序通过配置切换角色：Server 汇总展示，Client 采集机器人并上报。
            switch (File_Int.Window_Startup_Type)
            {
                case Window_Startup_Type_Enum.Server:
                    currApp.StartupUri = new Uri("Server_Window.xaml", UriKind.RelativeOrAbsolute);

                    break;
                case Window_Startup_Type_Enum.Client:
                    currApp.StartupUri = new Uri("Client_Window.xaml", UriKind.RelativeOrAbsolute);

                    break;

            }


        }
       
        
        
        
        /// <summary>
        /// 配置 LiveCharts 的渲染后端和中文字体回退，确保现场终端能稳定显示中文标签。
        /// </summary>
        private static void Configure_LiveCharts()
        {

            LiveCharts.Configure(config =>
         config
             .HasRenderingSettings(settings =>
             {
                 // 关闭 GPU/VSync，避免不同工控机显卡驱动导致渲染差异或刷新阻塞。
                 settings.UseGPU = false;
                 settings.TryUseVSync = false;
             })
             .HasTextSettings(new TextSettings
             {
                 // 以“汉”字匹配系统字体，让图例、坐标轴等 Skia 文本具备中文字符集。
                 DefaultTypeface =
                     SKFontManager.Default.MatchCharacter('汉')
             }));



        }

    }

}
