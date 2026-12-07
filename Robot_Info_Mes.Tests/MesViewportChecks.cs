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
using RobotSimulator.Services;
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

        Check(((FontFamily)app.Resources["全局_文字_中文字体"]).Source.Contains("Microsoft YaHei UI", StringComparison.OrdinalIgnoreCase),
            "全局_文字_中文字体 未包含 Microsoft YaHei UI 回退。");
        Check(((FontFamily)app.Resources["全局_文字_数字字体"]).Source.Contains("Microsoft YaHei UI", StringComparison.OrdinalIgnoreCase),
            "全局_文字_数字字体 未包含 Microsoft YaHei UI 回退。");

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
            var consolasBlocks = Descendants(window).OfType<TextBlock>()
                .Where(text => text.FontFamily.Source.Contains("Consolas", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            Check(consolasBlocks.Length > 0, "Client_Window 中未找到使用 Consolas 字体的 TextBlock。");
            Check(consolasBlocks.All(text => text.FontFamily.Source.Contains("Microsoft YaHei UI", StringComparison.OrdinalIgnoreCase)),
                "Client_Window 中使用 Consolas 的 TextBlock 未包含 Microsoft YaHei UI 回退。");
            tab.SelectedIndex = 1;
            await WaitAsync(() => viewer.IsVisible && InteractiveContext.Current?.ViewportController?.V3dView?.Window()?.IsMapped() == true,
                () => "重新打开三维标签后模型窗口未恢复。");
            Console.WriteLine($"PASS: MES client rendered model, moved on TCP input, displayed cycle and restored its viewport: {output}");
            await CheckWeldTrailToggleAndAutoExpireAsync(vm, viewer, view, output);

            var verifiedModels = new HashSet<RobotModelKind>();

            // 1. 初始 KUKA KR 10 R1440-2 完整边缘测试，随后逐一验证其余内置 KUKA 机型。
            await MesClientEdgeChecks.RunAsync(vm, viewer);
            verifiedModels.Add(RobotModelKind.KR_10_R1440_2);

            foreach (var (kukaModel, snapshotFile) in new[]
            {
                (RobotModelKind.KR_10_R1420_HP, "mes-kr10-r1420-home.png"),
                (RobotModelKind.KR_20_R1810_2, "mes-kr20-r1810-home.png"),
                (RobotModelKind.KR_35_R1820_2, "mes-kr35-r1820-home.png"),
            })
            {
                await SwitchRobotModelAsync(vm, viewer, view, output, kukaModel, snapshotFile);
                await MesRobotCommunicationChecks.RunModelFollowCheckAsync(vm, viewer, kukaModel);
                verifiedModels.Add(kukaModel);
            }

            // 2. 切换到内置 ABB IRB 2600-20/1.65 模型，验证增量加载与 ABB 二进制通讯全流程。
            await SwitchRobotModelAsync(vm, viewer, view, output, RobotModelKind.IRB2600_20_165, "mes-abb-home.png");
            await AbbMesCommunicationChecks.RunLoopbackAsync(vm, viewer);
            await AbbMesCommunicationChecks.RunEdgeChecksAsync(vm, viewer);
            verifiedModels.Add(RobotModelKind.IRB2600_20_165);

            // 3. 切换到内置 FANUC M-20iB/25 模型，验证增量加载与 FANUC ASCII 通讯全流程。
            await SwitchRobotModelAsync(vm, viewer, view, output, RobotModelKind.M_20iB_25, "mes-fanuc-home.png");
            await FanucMesCommunicationChecks.RunLoopbackAsync(vm, viewer);
            await FanucMesCommunicationChecks.RunEdgeChecksAsync(vm, viewer);
            verifiedModels.Add(RobotModelKind.M_20iB_25);

            // 4. 切换到内置 Kawasaki BA013N-AC01 模型，验证增量加载与川崎 ASCII 通讯全流程。
            await SwitchRobotModelAsync(vm, viewer, view, output, RobotModelKind.BA013N_AC01, "mes-kawasaki-home.png");
            await KawasakiMesCommunicationChecks.RunLoopbackAsync(vm, viewer);
            await KawasakiMesCommunicationChecks.RunEdgeChecksAsync(vm, viewer);
            verifiedModels.Add(RobotModelKind.BA013N_AC01);

            var missingModels = Enum.GetValues<RobotModelKind>().Except(verifiedModels).ToArray();
            Check(missingModels.Length == 0,
                $"存在未纳入真实 MES 通讯与三维视口联动校验的内置机型：{string.Join(", ", missingModels)}。");
            Console.WriteLine($"PASS: all {verifiedModels.Count} built-in robot models verified in live MES TCP communication and 3D viewport");

            // 5. 增量切换到内置面板焊接工装（搭配 Kawasaki BA013N-AC01），验证加载与实况渲染。
            vm.Simulation.Config.Work_Model = WorkKind.PanelWelding;
            vm.Simulation.Model!.CommitAssembly();
            var loadedOptionsField = typeof(RobotViewer)
                .GetField("_loadedOptions", BindingFlags.Instance | BindingFlags.NonPublic)!;
            await WaitAsync(() => (loadedOptionsField.GetValue(viewer) as RobotViewerOptions)?.Work == WorkKind.PanelWelding
                    && vm.Simulation.Model?.StatusMessage == "模型已加载",
                () => $"MES 切换到面板焊接工装失败：{vm.Simulation.Model?.StatusMessage}");
            var panelWorkImage = Path.Combine(output, "mes-panel-welding-work.png");
            view.Redraw();
            Check(view.Dump(panelWorkImage) && new FileInfo(panelWorkImage).Length > 10_000,
                "MES 三维视口没有渲染面板焊接工装。");
            Console.WriteLine("PASS: MES viewport incrementally loaded PanelWelding work fixture");

            await MesBoardCommunicationChecks.RunAsync();
            await SocketLifecycleChecks.RunAsync();
        }
        finally
        {
            window.DataContext = null;
            window.Close();
        }
    }

    /// <summary>增量切换三维仿真机器人型号并等待视口完成装配加载与首帧截图。</summary>
    private static async Task SwitchRobotModelAsync(
        Robot_Info_VM vm,
        RobotViewer viewer,
        V3d_View view,
        string output,
        RobotModelKind targetRobot,
        string snapshotFileName)
    {
        vm.Production.DisconnectAllSenders();
        vm.Production.ClearLatestAxes();
        vm.Simulation.Config.Robot_Model = targetRobot;
        vm.Simulation.Model!.CommitAssembly();

        var loadedOptionsField = typeof(RobotViewer)
            .GetField("_loadedOptions", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await WaitAsync(() => (loadedOptionsField.GetValue(viewer) as RobotViewerOptions)?.Robot == targetRobot
                && vm.Simulation.Model?.StatusMessage == "模型已加载",
            () => $"MES 切换到 {targetRobot} 模型失败：{vm.Simulation.Model?.StatusMessage}");

        var snapshotPath = Path.Combine(output, snapshotFileName);
        view.Redraw();
        Check(view.Dump(snapshotPath) && new FileInfo(snapshotPath).Length > 10_000,
            $"{targetRobot} 三维视口没有渲染模型。");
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

        for (int i = 0; i < toggles.Count; i++)
        {
            toggles[i].IsChecked = true;
        }
        view.Redraw();
        Console.WriteLine("PASS: MES simulation toggles show/hide coordinate axes in live viewport");
    }

    /// <summary>验证 MES 焊接痕迹开关可实时隐藏/恢复 3D 焊道，工位周期、工艺切换与断线不提前清痕，仅在固定时长后自动消失。</summary>
    private static async Task CheckWeldTrailToggleAndAutoExpireAsync(
        Robot_Info_VM vm,
        RobotViewer viewer,
        V3d_View view,
        string output)
    {
        var toggles = vm.Simulation.Toggles;
        var joints = (IReadOnlyList<JointViewModel>)typeof(RobotViewer)
            .GetField("_joints", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(viewer)!;
        var scene = (RobotSceneService)typeof(RobotViewer)
            .GetField("_scene", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(viewer)!;
        var content = typeof(RobotSceneService)
            .GetField("_content", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(scene)!;
        var weldTrail = content.GetType()
            .GetField("_weldTrail", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(content)!;
        var pointCountProp = weldTrail.GetType().GetProperty("PointCount", BindingFlags.Instance | BindingFlags.Public)!;
        var advanceMethod = weldTrail.GetType().GetMethod("Advance", BindingFlags.Instance | BindingFlags.Public)!;
        int GetTrailPointCount() => (int)pointCountProp.GetValue(weldTrail)!;

        // 仅保留焊接痕迹开启，排除坐标轴与闪烁焊接光干扰像素比对。
        toggles[0].IsChecked = false;
        toggles[1].IsChecked = false;
        toggles[2].IsChecked = false;
        toggles[3].IsChecked = false;
        toggles[4].IsChecked = true;

        var idleHome = new Roboto_Socket_Library.Model.Roboto_Socket_Model.Robot_Mes_Info_Data_Receive
        {
            Mes_Robot_Mode = Roboto_Socket_Library.Model.KUKA_Mode_OP_Enum.Run,
            Robot_Process_Int = Roboto_Socket_Library.Model.Robot_Process_Int_Enum.Spot_Surround_1,
            Mes_Work_A_State = false,
            Mes_Weld_State = false,
            Robot_Axis = new Roboto_Socket_Library.Model.Roboto_Socket_Model.Robot_Axis_Model
            {
                J1 = 0, J2 = -90, J3 = 90, J4 = 0, J5 = 0, J6 = 0
            },
        };
        vm.Production.SetRobotInfoData(idleHome);
        await WaitAsync(() =>
                Math.Abs(joints[0].Angle) < 0.05
                && Math.Abs(joints[1].Angle + 90) < 0.05
                && Math.Abs(joints[2].Angle - 90) < 0.05
                && Math.Abs(joints[3].Angle) < 0.05
                && Math.Abs(joints[4].Angle) < 0.05
                && Math.Abs(joints[5].Angle) < 0.05,
            () => $"等待机器人回到零位超时，当前 J1={joints[0].Angle:F2}。");

        var weldingSweep = new Roboto_Socket_Library.Model.Roboto_Socket_Model.Robot_Mes_Info_Data_Receive(idleHome)
        {
            Mes_Work_A_State = true,
            Mes_Weld_State = true,
            Robot_Axis = new Roboto_Socket_Library.Model.Roboto_Socket_Model.Robot_Axis_Model
            {
                J1 = 30, J2 = -90, J3 = 90, J4 = 0, J5 = 0, J6 = 0
            },
        };
        vm.Production.SetRobotInfoData(weldingSweep);
        await WaitAsync(() => Math.Abs(joints[0].Angle - 30) < 0.03,
            () => $"等待机器人扫描焊接轨迹超时，当前 J1={joints[0].Angle:F2}。");
        await Task.Delay(250);
        Check(GetTrailPointCount() > 0, "出光移动扫描后应生成 3D 焊接痕迹采样点。");
        var trailOnImage = Path.Combine(output, "mes-weld-trail-on.png");
        Check(view.Dump(trailOnImage), "MES 焊接痕迹开启截图生成失败。");

        toggles[4].IsChecked = false;
        Check(!vm.Simulation.Config.Show_Weld_Trail && !vm.Simulation.Model!.Options.ShowWeldTrail,
            "关闭 MES 焊接痕迹开关后配置或 Options 未同步为 false。");
        await Task.Delay(250);
        var trailOffImage = Path.Combine(output, "mes-weld-trail-off.png");
        Check(view.Dump(trailOffImage), "MES 焊接痕迹关闭截图生成失败。");
        Check(!File.ReadAllBytes(trailOnImage).AsSpan().SequenceEqual(File.ReadAllBytes(trailOffImage)),
            "强制关闭 MES 焊接痕迹开关后三维视口未隐藏焊道。");

        toggles[4].IsChecked = true;
        await Task.Delay(250);
        var trailRestoredImage = Path.Combine(output, "mes-weld-trail-restored.png");
        Check(view.Dump(trailRestoredImage), "MES 焊接痕迹重开截图生成失败。");
        Check(!File.ReadAllBytes(trailOffImage).AsSpan().SequenceEqual(File.ReadAllBytes(trailRestoredImage)),
            "重新开启 MES 焊接痕迹开关后三维视口未恢复焊道。");

        var cycleDone = new Roboto_Socket_Library.Model.Roboto_Socket_Model.Robot_Mes_Info_Data_Receive(weldingSweep)
        {
            Mes_Work_A_State = false,
            Mes_Weld_State = false,
        };
        vm.Production.SetRobotInfoData(cycleDone);
        var processSwitched = new Roboto_Socket_Library.Model.Roboto_Socket_Model.Robot_Mes_Info_Data_Receive(cycleDone)
        {
            Robot_Process_Int = Roboto_Socket_Library.Model.Robot_Process_Int_Enum.R_Side_7,
        };
        vm.Production.SetRobotInfoData(processSwitched);
        vm.Production.DisconnectAllSenders();
        vm.Production.GetType()
            .GetMethod("SetRobotDisconnected", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(vm.Production, null);
        await Task.Delay(250);
        Check(GetTrailPointCount() > 0, "工位周期完成、工艺切换或断线不应提前清除 3D 焊接痕迹。");
        var trailStillVisibleImage = Path.Combine(output, "mes-weld-trail-still-visible.png");
        Check(view.Dump(trailStillVisibleImage), "MES 工位周期/工艺切换/断线后焊道保留截图生成失败。");
        Check(!File.ReadAllBytes(trailOffImage).AsSpan().SequenceEqual(File.ReadAllBytes(trailStillVisibleImage)),
            "工位周期完成、工艺切换或断线后三维视口焊道被提前清空。");

        advanceMethod.Invoke(weldTrail, new object[] { 16.0 });
        Check(GetTrailPointCount() == 0, "固定时长到期后立体焊道采样点未全部自动清空。");
        view.Redraw();
        await Task.Delay(100);
        view.Redraw();
        var trailExpiredImage = Path.Combine(output, "mes-weld-trail-expired.png");
        Check(view.Dump(trailExpiredImage), "MES 焊道固定时长过期消失截图生成失败。");
        Check(File.ReadAllBytes(trailOffImage).AsSpan().SequenceEqual(File.ReadAllBytes(trailExpiredImage)),
            "固定时长到期后三维视口焊道未自动消失。");

        for (int i = 0; i < toggles.Count; i++)
        {
            toggles[i].IsChecked = true;
        }
        vm.Production.SetRobotInfoData(idleHome);
        vm.Production.DisconnectAllSenders();
        vm.Simulation.Model!.ResetJointsToHome();
        vm.Simulation.Model!.WeldActive = true;
        await WaitAsync(() => Math.Abs(joints[0].Angle) < 0.5, () => "焊接痕迹测试后恢复零位超时。");
        view.Redraw();
        Console.WriteLine("PASS: MES 3D weld trail renders on weld sweep, hides when disabled, ignores cycle/process/disconnect, and auto-expires after fixed lifetime");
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
                    var qualityCombo = Descendants(panels[2]).OfType<ComboBox>().Single();
                    var qualityItems = qualityCombo.ItemsSource.Cast<RenderQuality>().ToArray();
                    Check(qualityItems.SequenceEqual([RenderQuality.Performance, RenderQuality.Balanced, RenderQuality.High, RenderQuality.Realistic]),
                        $"MES 画面显示画质下拉选项与预期不符：{string.Join(", ", qualityItems)}。");
                    int displayToggles = Descendants(panels[2]).OfType<Toggle_Field_Row>().Count();
                    Check(displayToggles == 5, $"画面显示分组开关行为 {displayToggles} 条，期望 5 条。");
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
            Check(text.FontFamily.Source.Contains("Microsoft YaHei UI", StringComparison.OrdinalIgnoreCase),
                $"监视弹层 {name} 的字体未包含 Microsoft YaHei UI 回退：{text.FontFamily.Source}。");
            Check(string.Equals(text.Language.IetfLanguageTag, "zh-cn", StringComparison.OrdinalIgnoreCase),
                $"监视弹层 {name} 的语言应为 zh-cn，实际为 {text.Language.IetfLanguageTag}。");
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
