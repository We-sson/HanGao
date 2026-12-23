using System.Diagnostics;
using System.Windows.Markup;
using LiveChartsCore;
using LiveChartsCore.SkiaSharpView;
using SkiaSharp;

namespace Robot_Info_Mes;

/// <summary>WPF 应用入口：配置全局语言与图表渲染引擎并按持久化角色启动窗口。</summary>
public sealed partial class App : Application
{
    private static int _langConfigured;

    /// <summary>静态初始化：在任何资源加载前配置默认简体中文语言环境。</summary>
    static App() => ConfigureDefaultLanguage();

    /// <summary>配置 LiveCharts 渲染参数与资源字典初始化。</summary>
    public App()
    {
        LiveCharts.Configure(c => c
            .HasRenderingSettings(s =>
            {
                s.UseGPU = false;
                s.TryUseVSync = false;
            })
            .HasTextSettings(new TextSettings { DefaultTypeface = SKFontManager.Default.MatchCharacter('汉') }));
        InitializeComponent();
    }

    /// <summary>启动时已读取的全局配置实例。</summary>
    internal static File_Int_Model? StartupConfiguration { get; private set; }

    /// <summary>配置损坏自动恢复日志提示。</summary>
    internal static string? StartupRecoveryMessage { get; private set; }

    /// <summary>将 WPF 默认语言设置为简体中文以保障全局字体回退。</summary>
    internal static void ConfigureDefaultLanguage()
    {
        if (Interlocked.Exchange(ref _langConfigured, 1) == 0)
            FrameworkElement.LanguageProperty.OverrideMetadata(typeof(FrameworkElement), new FrameworkPropertyMetadata(XmlLanguage.GetLanguage("zh-CN")));
    }

    /// <summary>若命令行携带 --wait-pid 参数则等待旧进程退出并释放端口。</summary>
    internal static void WaitForPreviousInstanceExitIfRequested(string[]? args, int timeoutMilliseconds = 5000)
    {
        if (args is null || args.Length < 2)
            return;
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (!string.Equals(args[i], "--wait-pid", StringComparison.OrdinalIgnoreCase))
                continue;
            if (int.TryParse(args[i + 1], out int pid) && pid > 0 && pid != Environment.ProcessId)
                try
                {
                    using Process p = Process.GetProcessById(pid);
                    if (!p.HasExited)
                        p.WaitForExit(Math.Clamp(timeoutMilliseconds, 200, 15_000));
                }
                catch { }
            break;
        }
    }

    /// <summary>读取启动角色并导航至 Server 看板或 Client 采集窗口。</summary>
    private void Application_Startup(object sender, StartupEventArgs e)
    {
        WaitForPreviousInstanceExitIfRequested(e.Args);
        string? recovery = null;
        File_Int_Model cfg = File_Xml_Model.Read_Xml_File_Or_Default<File_Int_Model>(m => recovery = m);
        StartupConfiguration = cfg;
        StartupRecoveryMessage = recovery;
        Current.StartupUri = new Uri(cfg.Window_Startup_Type == Window_Startup_Type_Enum.Server ? "Server_Window.xaml" : "Client_Window.xaml", UriKind.RelativeOrAbsolute);
    }
}
