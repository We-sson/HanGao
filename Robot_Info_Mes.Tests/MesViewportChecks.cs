using System.Globalization;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;
using Macad.Interaction;
using Robot_Info_Mes;
using Robot_Info_Mes.Model;
using Robot_Info_Mes.View;
using Robot_Info_Mes.ViewModel;
using RobotSimulator.Controls;
using RobotSimulator.Models;
using RobotSimulator.ViewModels;

/// <summary>用真实采集端 XAML、Macad 视口和本机回环验证模型、动作与节拍。</summary>
internal static class MesViewportChecks
{
    public static void Run()
    {
        var dispatcher = Dispatcher.CurrentDispatcher;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
        var frame = new DispatcherFrame();
        var task = RunAsync();
        _ = task.ContinueWith(_ => dispatcher.BeginInvoke(() => frame.Continue = false), TaskScheduler.Default);
        Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();
    }

    private static async Task RunAsync()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        foreach (var name in new[] { "Global_Color", "UserControl_Style", "LiveCharts2_Style" })
        {
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri($"/Robot_Info_Mes;component/View/{name}.xaml", UriKind.Relative)
            });
        }

        var config = new File_Int_Model();
        config.Mes_Digital_Simulation.Robot_Model = RobotModelKind.KR_10_R1440_2;
        config.Mes_Digital_Simulation.Work_Model = WorkKind.DoubleSpotWelding;
        config.Mes_Digital_Simulation.Orbit_Speed = 0;
        var vm = new Robot_Info_VM(config);
        app.Resources["ViewModelLocator"] = new OfflineLocator(vm);
        // 四个设置弹层在真实窗口加载时就会解析；这里先独立布局，锁定外壳尺寸与复用行数量。
        CheckSettingsPanels(vm);

        var window = new Client_Window
        {
            WindowStartupLocation = WindowStartupLocation.Manual,
            WindowState = WindowState.Normal,
            ShowInTaskbar = false,
            Width = 1440,
            Height = 1000,
            Left = -4000,
            Top = -2000
        };
        app.MainWindow = window;
        var tab = (TabControl)window.FindName("WorkspaceTabControl");
        var viewer = (RobotViewer)window.FindName("SimulationViewer");
        // 第一次打开三维后立即切走，覆盖视口还未加入可视树的时机。
        var interrupted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void LeaveBeforeViewportAttach(object sender, RoutedEventArgs e)
        {
            viewer.Loaded -= LeaveBeforeViewportAttach;
            window.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                tab.SelectedIndex = 0;
                interrupted.TrySetResult();
            }));
        }
        viewer.Loaded += LeaveBeforeViewportAttach;
        window.Show();
        try
        {
            if (tab.SelectedIndex != 1) tab.SelectedIndex = 1;
            await interrupted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            Check(!viewer.IsLoaded, "快速切回当月数据后，三维控件尚未离开可视树。");
            tab.SelectedIndex = 1;
            await WaitAsync(() => viewer.ZoomAllCommand.CanExecute(null),
                () => $"MES 三维模型未加载：{vm.Simulation.Model?.StatusMessage}，控件可见 {viewer.IsVisible}，绑定 {viewer.Model is not null}。");
            await WaitAsync(() => InteractiveContext.Current?.ViewportController?.V3dView?.Window()?.IsMapped() == true,
                () => "MES 三维视口的原生窗口未显示。");
            var view = InteractiveContext.Current!.ViewportController!.V3dView!;
            var output = Path.Combine(AppContext.BaseDirectory, "mes-smoke");
            Directory.CreateDirectory(output);
            var homeImage = Path.Combine(output, "mes-robot-home.png");
            view.Redraw();
            Check(view.Dump(homeImage) && new FileInfo(homeImage).Length > 10_000, "MES 三维视口没有渲染模型。");

            await MesRobotCommunicationChecks.RunAsync(vm, async (angles, cycle) =>
            {
                var joints = (IReadOnlyList<JointViewModel>)typeof(RobotViewer)
                    .GetField("_joints", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(viewer)!;
                await WaitAsync(() => joints.Select((joint, index) => Math.Abs(joint.Angle - angles[index]) < 0.1).All(matches => matches),
                    () => $"MES 三维模型没有到达通信角度，当前角度：{string.Join(", ", joints.Select(joint => joint.Angle))}。");
                var expected = cycle.ToString("F0", CultureInfo.CurrentCulture);
                await WaitAsync(() => Descendants(window).OfType<TextBlock>().Any(text =>
                    text.GetBindingExpression(TextBlock.TextProperty)?.ParentBinding.Path?.Path
                        == "Mes_Robot_Info_Model_Data.Robot_Work_AB_Cycle.Timer_Sec" && text.Text == expected),
                    () => $"MES 节拍显示未更新到 {expected} 秒。");
            });

            var movedImage = Path.Combine(output, "mes-robot-moved.png");
            view.Redraw();
            Check(view.Dump(movedImage) && !File.ReadAllBytes(homeImage).AsSpan().SequenceEqual(File.ReadAllBytes(movedImage)),
                "MES 视口的运动截图与初始画面相同。");
            tab.SelectedIndex = 0;
            await WaitAsync(() => !viewer.IsVisible, () => "切回当月数据后三维视口仍显示。");
            // 三个监视弹层共用一个控件，逐个打开确认状态条、正文绑定和 DataContext 继承。
            await CheckMonitorPopupsAsync(window, vm);
            tab.SelectedIndex = 1;
            await WaitAsync(() => viewer.IsVisible && InteractiveContext.Current?.ViewportController?.V3dView?.Window()?.IsMapped() == true,
                () => "重新打开三维标签后模型窗口未恢复。");
            Console.WriteLine($"PASS: MES client rendered model, moved on TCP input, displayed cycle and restored its viewport: {output}");
            await AbbMesCommunicationChecks.RunLoopbackAsync(vm, viewer);
            await AbbMesCommunicationChecks.RunEdgeChecksAsync(vm, viewer);
            await MesClientEdgeChecks.RunAsync(vm, viewer);
            await MesBoardCommunicationChecks.RunAsync();
            await SocketLifecycleChecks.RunAsync();

            // 切换到内置 FANUC M-20iB/25 模型，验证增量加载渲染并跑通 FANUC 视口联动测试。
            vm.Simulation.Config.Robot_Model = RobotModelKind.M_20iB_25;
            vm.Production.ClearLatestAxes();
            vm.Simulation.Model!.CommitAssembly();
            var loadedOptionsField = typeof(RobotViewer)
                .GetField("_loadedOptions", BindingFlags.Instance | BindingFlags.NonPublic)!;
            await WaitAsync(() => (loadedOptionsField.GetValue(viewer) as RobotViewerOptions)?.Robot == RobotModelKind.M_20iB_25
                    && vm.Simulation.Model?.StatusMessage == "模型已加载",
                () => $"MES 切换到 FANUC M-20iB/25 模型失败：{vm.Simulation.Model?.StatusMessage}");
            var fanucHomeImage = Path.Combine(output, "mes-fanuc-home.png");
            view.Redraw();
            Check(view.Dump(fanucHomeImage) && new FileInfo(fanucHomeImage).Length > 10_000,
                "FANUC M-20iB/25 三维视口没有渲染模型。");
            await FanucMesCommunicationChecks.RunLoopbackAsync(vm, viewer);
            await FanucMesCommunicationChecks.RunEdgeChecksAsync(vm, viewer);
        }
        finally
        {
            window.DataContext = null;
            window.Close();
        }
    }

    private static void CheckSettingsPanels(Robot_Info_VM vm)
    {
        var expectations = new (Type View, object Context, double Width, int SliderRows)[]
        {
            (typeof(Client_Simulation_Settings_View), vm.Simulation, 500, 7),
            (typeof(Client_Communication_Settings_View), vm.Communication, 500, 4),
            (typeof(Client_Process_Settings_View), vm.Process, 500, 5),
            (typeof(Client_Modbus_Settings_View), vm.Modbus, 940, 0)
        };
        foreach (var (viewType, context, width, sliderRows) in expectations)
        {
            var view = (UserControl)Activator.CreateInstance(viewType)!;
            view.DataContext = context;
            view.Measure(new Size(2000, 2000));
            view.Arrange(new Rect(0, 0, view.DesiredSize.Width, view.DesiredSize.Height));
            view.UpdateLayout();
            Check(Math.Abs(view.ActualWidth - width) < 0.5,
                $"{viewType.Name} 弹层宽度为 {view.ActualWidth}，期望 {width}。");
            int rows = Descendants(view).OfType<Slider_Field_Row>().Count();
            Check(rows == sliderRows, $"{viewType.Name} 滑块行为 {rows} 条，期望 {sliderRows} 条。");
        }

        // 验证 SliderSettingField 的双向绑定与非法/超限输入文本回弹。
        SliderSettingField standardTimeField = vm.Process.Sliders[0];
        double originalStandardTime = vm.File_Int_Parameters.Mes_Standard_Time.Work_Standard_Time;
        try
        {
            standardTimeField.ValueText = "12.5";
            Check(Math.Abs(standardTimeField.Value - 12.5) < 0.001
                && Math.Abs(vm.File_Int_Parameters.Mes_Standard_Time.Work_Standard_Time - 12.5) < 0.001,
                "SliderSettingField 有效文本输入未能写回底层配置。");

            int valueTextNotifications = 0;
            standardTimeField.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(SliderSettingField.ValueText))
                {
                    valueTextNotifications++;
                }
            };

            standardTimeField.ValueText = "99999";
            Check(Math.Abs(standardTimeField.Value - standardTimeField.Maximum) < 0.001
                && standardTimeField.ValueText == standardTimeField.Maximum.ToString("F1", CultureInfo.CurrentCulture),
                "SliderSettingField 超限文本应被限幅并回显上限格式。");

            int beforeInvalid = valueTextNotifications;
            standardTimeField.ValueText = "invalid-number";
            Check(valueTextNotifications > beforeInvalid
                && Math.Abs(standardTimeField.Value - standardTimeField.Maximum) < 0.001
                && standardTimeField.ValueText == standardTimeField.Maximum.ToString("F1", CultureInfo.CurrentCulture),
                "SliderSettingField 非法文本输入应在保持有效值不变时仍触发 ValueText 回弹通知。");
        }
        finally
        {
            vm.File_Int_Parameters.Mes_Standard_Time.Work_Standard_Time = originalStandardTime;
        }
    }

    private static async Task CheckMonitorPopupsAsync(Window window, Robot_Info_VM vm)
    {
        var expectations = new (string Button, TextMonitorPanel Panel)[]
        {
            ("ReceiveMonitorButton", vm.Monitor.Receive),
            ("SendMonitorButton", vm.Monitor.Send),
            ("LogMonitorButton", vm.Monitor.Log)
        };
        foreach (var (name, expectedPanel) in expectations)
        {
            var button = (ToggleButton)window.FindName(name)!;
            button.IsChecked = true;
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
            var popup = ((StackPanel)button.Parent).Children.OfType<Popup>().Single(item => ReferenceEquals(item.PlacementTarget, button));
            var monitor = (Client_Text_Monitor_View)popup.Child;
            monitor.ApplyTemplate();
            monitor.UpdateLayout();
            var text = Descendants(monitor).OfType<TextBox>().Single();
            Check(ReferenceEquals(monitor.DataContext, expectedPanel), $"监视弹层 {name} 未绑定到预期监控面板模型。");
            Check(text.GetBindingExpression(TextBox.TextProperty)?.ParentBinding.Path?.Path == nameof(TextMonitorPanel.ContentText),
                $"监视弹层 {name} 的正文绑定路径不是 {nameof(TextMonitorPanel.ContentText)}。");
            Check(text.Text == (expectedPanel.ContentText ?? string.Empty), $"监视弹层 {name} 的正文没有传入只读文本框。");
            button.IsChecked = false;
            popup.IsOpen = false;
        }
    }

    private static async Task WaitAsync(Func<bool> condition, Func<string> failure)
    {
        var deadline = DateTime.UtcNow.AddSeconds(45);
        while (!condition() && DateTime.UtcNow < deadline) await Task.Delay(50);
        Check(condition(), failure());
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            yield return child;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    public sealed record OfflineLocator(Robot_Info_VM Robot_Info_VM);
}
