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
using Macad.Occt;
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

            await CheckCoordinateTogglesAsync(vm, view, output);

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

    /// <summary>验证 MES 画面显示中的基坐标、法兰、TCP 开关实时驱动三维视口重绘。</summary>
    private static async Task CheckCoordinateTogglesAsync(Robot_Info_VM vm, V3d_View view, string output)
    {
        var toggles = vm.Simulation.Toggles;
        // 先关闭焊接光，避免 WeldSparkEffect 每帧闪烁导致无坐标变化时截图字节也不同。
        toggles[3].IsChecked = false;
        await Task.Delay(250);
        view.Redraw();
        var axesOnImage = Path.Combine(output, "mes-axes-on.png");
        Check(view.Dump(axesOnImage), "MES 坐标轴开启截图生成失败。");

        toggles[0].IsChecked = false;
        toggles[1].IsChecked = false;
        toggles[2].IsChecked = false;
        var config = vm.Simulation.Config;
        var options = vm.Simulation.Model!.Options;
        Check(!config.Show_Base_Axes && !config.Show_Flange_Axes && !config.Show_Tcp_Axes
              && !options.ShowBaseCoordinates && !options.ShowFlangeCoordinates && !options.ShowTcpCoordinates,
            "关闭 MES 坐标开关后配置或视口 Options 未同步为 false。");

        await Task.Delay(250);
        var axesOffImage = Path.Combine(output, "mes-axes-off.png");
        Check(view.Dump(axesOffImage), "MES 坐标轴关闭截图生成失败。");
        Check(!File.ReadAllBytes(axesOnImage).AsSpan().SequenceEqual(File.ReadAllBytes(axesOffImage)),
            "关闭 MES 基坐标/法兰/TCP 开关后三维视口画面未变化。");

        toggles[0].IsChecked = true;
        Check(config.Show_Base_Axes && vm.Simulation.Model.Options.ShowBaseCoordinates,
            "开启 MES 基坐标开关后配置或视口 Options 未同步为 true。");
        await Task.Delay(250);
        var baseOnImage = Path.Combine(output, "mes-base-axis-on.png");
        Check(view.Dump(baseOnImage), "MES 基坐标重新开启截图生成失败。");
        Check(!File.ReadAllBytes(axesOffImage).AsSpan().SequenceEqual(File.ReadAllBytes(baseOnImage)),
            "重新开启 MES 基坐标开关后三维视口画面未更新。");

        for (int i = 0; i < 4; i++)
        {
            toggles[i].IsChecked = true;
        }
        view.Redraw();
        Console.WriteLine("PASS: MES simulation toggles show/hide coordinate axes in live viewport");
    }

    private static void CheckSettingsPanels(Robot_Info_VM vm)
    {
        var expectations = new (Type View, object Context, double Width, int SliderRows)[]
        {
            (typeof(Client_Simulation_Settings_View), vm.Simulation, 660, 0),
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

        CheckSimulationSettingsMenuAndApplyBehavior();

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

    /// <summary>验证仿真设置左侧二级菜单切换、工装偏移跨工装保留，以及“应用(不落盘)”与“保存参数(全部落盘)”语义。</summary>
    private static void CheckSimulationSettingsMenuAndApplyBehavior()
    {
        var isolatedConfig = new File_Int_Model();
        var robotSocket = new Roboto_Socket_Library.Model.Socket_Robot_Info_Parameters_Model();
        var monitor = new MonitorFeature(robotSocket, () => isolatedConfig.Mes_Run_Parameters.Socket_Robot_Model);
        int saveCount = 0;
        int robotCommittedCount = 0;
        var feature = new SimulationFeature(isolatedConfig, monitor, () => robotCommittedCount++, _ => saveCount++);
        feature.Initialize();
        try
        {
            var view = new Client_Simulation_Settings_View { DataContext = feature };
            view.Measure(new Size(2000, 2000));
            view.Arrange(new Rect(0, 0, view.DesiredSize.Width, view.DesiredSize.Height));
            view.UpdateLayout();

            var menuButtons = Descendants(view).OfType<RadioButton>()
                .Where(button => button.GroupName == "SimulationSettingsMenu")
                .ToArray();
            Check(menuButtons.Length == 5, $"仿真设置左侧二级菜单数量应为 5，实际为 {menuButtons.Length}。");

            string[] sectionNames =
            [
                "AssemblySectionPanel",
                "WorkOffsetSectionPanel",
                "DisplaySectionPanel",
                "CameraSectionPanel",
                "MotionSectionPanel"
            ];
            var panels = sectionNames.Select(name => (StackPanel)view.FindName(name)!).ToArray();
            int[] expectedSlidersPerSection = [0, 6, 0, 3, 4];
            for (int section = 0; section < panels.Length; section++)
            {
                feature.SelectedSectionIndex = section;
                view.UpdateLayout();
                for (int index = 0; index < panels.Length; index++)
                {
                    Visibility expectedVisibility = index == section ? Visibility.Visible : Visibility.Collapsed;
                    Check(panels[index].Visibility == expectedVisibility,
                        $"切换到二级菜单 {section} 时，分组 {sectionNames[index]} 可见性应为 {expectedVisibility}，实际为 {panels[index].Visibility}。");
                }

                int sectionSliders = Descendants(panels[section]).OfType<Slider_Field_Row>().Count();
                Check(sectionSliders == expectedSlidersPerSection[section],
                    $"二级菜单分组 {sectionNames[section]} 滑块行为 {sectionSliders} 条，期望 {expectedSlidersPerSection[section]} 条。");
                if (section == 2)
                {
                    int displayToggles = Descendants(panels[2]).OfType<Toggle_Field_Row>().Count();
                    Check(displayToggles == 4, $"画面显示分组开关行为 {displayToggles} 条，期望 4 条。");
                }
            }

            int totalSliders = Descendants(view).OfType<Slider_Field_Row>().Count();
            Check(totalSliders == 13, $"遍历全部二级菜单后仿真设置总滑块行为 {totalSliders} 条，期望 13 条。");

            feature.SelectedSectionIndex = 99;
            Check(feature.SelectedSectionIndex == 4, "二级菜单索引上限未正确限幅到 4。");
            feature.SelectedSectionIndex = -1;
            Check(feature.SelectedSectionIndex == 0, "二级菜单索引下限未正确限幅到 0。");

            feature.Config.Work_Offset_X = 200.0;
            feature.Config.Work_Offset_Y = -50.0;
            feature.Config.Work_Offset_Z = 30.0;
            feature.Config.Work_Offset_A = 15.0;
            feature.Config.Work_Offset_B = -2.0;
            feature.Config.Work_Offset_C = 1.0;
            Check(feature.HasPendingModelChanges && feature.HasNonZeroWorkOffset && saveCount == 0,
                "修改工装偏移后应标记待应用与非零状态，但不应触发保存落盘。");

            feature.ApplyCommand.Execute(null);
            Check(saveCount == 0 && !feature.HasPendingModelChanges
                  && feature.Model!.LoadOptions.WorkPose is { X: 200.0, Y: -50.0, Z: 30.0, A: 15.0, B: -2.0, C: 1.0 },
                "点击应用后应立即更新模型工装位姿而不保存本地配置。");

            feature.Config.Work_Model = WorkKind.SurroundWelding;
            Check(feature.HasPendingModelChanges && saveCount == 0, "切换工装后应存在待应用模型变更。");
            feature.ApplyCommand.Execute(null);
            Check(saveCount == 0 && !feature.HasPendingModelChanges
                  && feature.Model!.LoadOptions.Work == WorkKind.SurroundWelding
                  && feature.Model!.LoadOptions.WorkPose is { X: 200.0, Y: -50.0, Z: 30.0, A: 15.0, B: -2.0, C: 1.0 },
                "切换到其他工装并点击应用后，应更新工装型号并自动沿用工装偏移，且不写盘。");

            feature.ResetWorkOffsetCommand.Execute(null);
            Check(saveCount == 0 && !feature.HasNonZeroWorkOffset && feature.HasPendingModelChanges
                  && feature.Config.Work_Offset_X == 0 && feature.Config.Work_Offset_A == 0,
                "偏移归零应清空内存中的 XYZ 与旋转参数并标记待应用，但不写盘。");

            feature.SaveCommand.Execute(null);
            Check(saveCount == 1 && robotCommittedCount == 0 && !feature.HasPendingModelChanges
                  && feature.Model!.LoadOptions.WorkPose is { X: 0, Y: 0, Z: 0, A: 0, B: 0, C: 0 },
                "点击保存参数后应写入本地配置并同步提交归零后的工装偏移。");
        }
        finally
        {
            feature.Detach();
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
