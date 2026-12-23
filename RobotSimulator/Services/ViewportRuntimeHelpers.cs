using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Macad.Core.Topology;
using Macad.Interaction;
using Macad.Interaction.Panels;

namespace RobotSimulator.Services;

/// <summary>记录模型加载、缓存和异常信息，便于定位启动失败或加载缓慢的阶段。</summary>
internal static class AppLog
{
    /// <summary>串行化 UI 线程和后台加载线程的写入，防止同时占用日志文件。</summary>
    private static readonly object SyncRoot = new();

    /// <summary>日志位于程序目录，文件名为 robot-simulator.log。</summary>
    public static string LogPath { get; } = Path.Combine(AppContext.BaseDirectory, "robot-simulator.log");

    /// <summary>追加一条带毫秒时间的 UTF-8 日志；记录失败不阻断正常仿真。</summary>
    public static void Write(string message)
    {
        try
        {
            var line = $"{DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)}  {message}{Environment.NewLine}";
            lock (SyncRoot) File.AppendAllText(LogPath, line, Encoding.UTF8);
        }
        catch { /* 日志不能影响仿真程序运行。 */ }
    }
}

/// <summary>为宿主 WPF 应用准备全局单例 Macad 交互上下文，宿主 App.xaml 无需合并 Macad 资源字典。</summary>
internal static class MacadViewportBootstrap
{
    static SimulatorInteractiveContext? _context;

    /// <summary>确保当前进程已初始化全局 Macad 交互上下文并注册 HUD 所需画刷。</summary>
    internal static InteractiveContext EnsureContext()
    {
        if (_context is not null) return _context;
        var application = Application.Current ?? throw new InvalidOperationException("Macad 三维视口需要 WPF Application。");
        SetBrush(application.Resources, "Macad.Brushes.Window.Background", 0xCB, 0xCB, 0xCB);
        SetBrush(application.Resources, "Macad.Brushes.HudElement.Border", 0x00, 0x00, 0x00);
        SetBrush(application.Resources, "Macad.Brushes.HudElement.Background", 0x3B, 0x42, 0x4F);
        SetBrush(application.Resources, "Macad.Brushes.Accent", 0xFE, 0xCA, 0x34);

        var context = new SimulatorInteractiveContext();
        var parameters = context.Parameters.Get<ViewportParameterSet>();
        parameters.ShowViewCube = false;
        parameters.ShowTrihedron = false;
        context.Document = new Model();
        context.Workspace.GridEnabled = false;
        return _context = context;
    }

    /// <summary>释放共享 Macad 交互上下文，供应用退出清理使用。</summary>
    internal static void Shutdown()
    {
        var context = _context;
        _context = null;
        context?.Dispose();
    }

    /// <summary>若资源键尚未存在则写入一个只读冻结单色画刷。</summary>
    static void SetBrush(ResourceDictionary resources, string key, byte r, byte g, byte b)
    {
        if (resources.Contains(key)) return;
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        resources[key] = brush;
    }

    /// <summary>精简的 Macad 交互上下文实现。</summary>
    sealed class SimulatorInteractiveContext : InteractiveContext;
}

/// <summary>把 Macad 视口面板推迟到宿主窗口显示完成后再挂进可视树，避免首次 Show 期间创建原生子窗口触发调度器暂停异常。</summary>
internal static class DeferredViewportHost
{
    /// <summary>摘下面板，并在宿主加载完成后按空闲优先级挂回；宿主从未加载时面板保持离开可视树。</summary>
    public static void Defer(FrameworkElement owner, Panel host, ViewportPanel panel, Func<bool>? isCancelled = null)
    {
        host.Children.Remove(panel);
        void OnLoaded(object sender, RoutedEventArgs e)
        {
            owner.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                if (isCancelled?.Invoke() == true)
                {
                    owner.Loaded -= OnLoaded;
                    return;
                }
                // 三维标签可能已被切走，保留订阅等下一次显示再挂回面板。
                if (!owner.IsLoaded) return;
                if (!host.Children.Contains(panel)) host.Children.Add(panel);
                owner.Loaded -= OnLoaded;
            }));
        }
        owner.Loaded += OnLoaded;
    }
}
