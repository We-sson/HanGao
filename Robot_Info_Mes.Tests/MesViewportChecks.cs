using System.Globalization;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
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
using Roboto_Socket_Library.Model;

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
                var joints = viewer.ActiveJoints;
                await WaitAsync(() => joints.Select((joint, index) => Math.Abs(joint.Angle - angles[index]) < 0.1).All(matches => matches),
                    () => $"MES 三维模型没有到达通信角度，当前角度：{string.Join(", ", joints.Select(joint => joint.Angle))}。");
                var expected = cycle.ToString("F0", CultureInfo.CurrentCulture);
                await WaitAsync(() =>
                {
                    var hudRoot = viewer.OverlayContent as DependencyObject;
                    var textBlocks = Descendants(window)
                        .Concat(hudRoot is null ? [] : Descendants(hudRoot))
                        .OfType<TextBlock>();
                    return textBlocks.Any(text =>
                        text.GetBindingExpression(TextBlock.TextProperty)?.ParentBinding.Path?.Path
                            == "Mes_Robot_Info_Model_Data.Robot_Work_AB_Cycle.Timer_Sec" && text.Text == expected);
                },
                    () => $"MES 节拍显示未更新到 {expected} 秒。");
            });

            var movedImage = Path.Combine(output, "mes-robot-moved.png");
            view.Redraw();
            Check(view.Dump(movedImage) && !File.ReadAllBytes(homeImage).AsSpan().SequenceEqual(File.ReadAllBytes(movedImage)),
                "MES 视口的运动截图与初始画面相同。");
            tab.SelectedIndex = 0;
            await WaitAsync(() => !viewer.IsVisible, () => "切回当月数据后三维视口仍显示。");
            // 验证重构后的单行极简顶栏、S1 通讯胶囊、左上原风格设备卡、右上产量节拍浮卡、自适应淡出与当月数据完整页。
            await CheckClientRefactoredLayoutAndHudAsync(window, vm, viewer, view, output);

            // 三个监视弹层共用一个控件，经由“运行监视”下拉菜单逐个打开确认状态条、正文绑定和 DataContext 继承。
            await CheckMonitorPopupsAsync(window, vm);
            var consolasBlocks = Descendants(window).OfType<TextBlock>()
                .Concat(viewer.OverlayContent is DependencyObject hudObj ? Descendants(hudObj).OfType<TextBlock>() : [])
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
            await WaitAsync(() => viewer.LoadedOptions?.Work == WorkKind.PanelWelding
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

        await WaitAsync(() => viewer.LoadedOptions?.Robot == targetRobot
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
        var config = vm.Simulation.Config;
        var options = vm.Simulation.Model!.Options;

        // 显式开启三组参考坐标轴（默认配置为隐藏），并关闭焊接光，避免 WeldSparkEffect 每帧闪烁干扰像素对比。
        toggles[0].IsChecked = true;
        toggles[1].IsChecked = true;
        toggles[2].IsChecked = true;
        toggles[3].IsChecked = false;
        options = vm.Simulation.Model!.Options;
        Check(config.Show_Base_Axes && config.Show_Flange_Axes && config.Show_Tcp_Axes
              && options.ShowBaseCoordinates && options.ShowFlangeCoordinates && options.ShowTcpCoordinates,
            "开启 MES 坐标开关后配置或视口 Options 未同步为 true。");
        await Task.Delay(250);
        view.Redraw();
        var axesOnImage = Path.Combine(output, "mes-axes-on.png");
        Check(view.Dump(axesOnImage), "MES 坐标轴开启截图生成失败。");

        toggles[0].IsChecked = false;
        toggles[1].IsChecked = false;
        toggles[2].IsChecked = false;
        options = vm.Simulation.Model!.Options;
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
        var joints = viewer.ActiveJoints;
        var scene = (RobotSceneService)viewer.ActiveScene!;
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
            (typeof(Client_Communication_Settings_View), vm.Communication, 660, 5),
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

        // 受 MaxHeight=480 约束时，固定默认高度弹层应自动收缩中部滚动/表格区并保持底部按钮完整可见。
        foreach (var (viewType, context, footerButtonText) in new (Type View, object Context, string FooterButtonText)[]
        {
            (typeof(Client_Modbus_Settings_View), vm.Modbus, "保存并重启服务端"),
            (typeof(Client_Simulation_Settings_View), vm.Simulation, "保存参数"),
            (typeof(Client_Communication_Settings_View), vm.Communication, "保存参数"),
        })
        {
            var constrainedView = (UserControl)Activator.CreateInstance(viewType)!;
            constrainedView.DataContext = context;
            constrainedView.MaxHeight = 480;
            constrainedView.Measure(new Size(2000, 2000));
            constrainedView.Arrange(new Rect(0, 0, constrainedView.DesiredSize.Width, constrainedView.DesiredSize.Height));
            constrainedView.UpdateLayout();
            Check(constrainedView.ActualHeight <= 480.5,
                $"{viewType.Name} 设置 MaxHeight=480 后实际高度仍为 {constrainedView.ActualHeight:F1}。");
            var footerButton = Descendants(constrainedView).OfType<Button>()
                .FirstOrDefault(b => Equals(b.Content, footerButtonText));
            Check(footerButton is not null && footerButton.ActualHeight > 0,
                $"{viewType.Name} 约束高度后未找到页脚按钮“{footerButtonText}”。");
            var buttonBounds = footerButton!.TransformToAncestor(constrainedView)
                .TransformBounds(new Rect(0, 0, footerButton.ActualWidth, footerButton.ActualHeight));
            Check(buttonBounds.Bottom <= constrainedView.ActualHeight + 0.5,
                $"{viewType.Name} 约束高度后页脚按钮底部 {buttonBounds.Bottom:F1} 超出弹层高度 {constrainedView.ActualHeight:F1}。");
        }

        CheckSimulationSettingsMenuAndApplyBehavior();
        CheckCommunicationSettingsMenuAndWifiSection(vm);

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
            int[] expectedSlidersPerSection = [0, 6, 0, 1, 4];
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
                if (section == 3)
                {
                    int cameraToggles = Descendants(panels[3]).OfType<Toggle_Field_Row>().Count();
                    Check(cameraToggles == 1, $"相机视角分组开关行为 {cameraToggles} 条，期望 1 条（长焦透视）。");
                }
            }

            int totalSliders = Descendants(view).OfType<Slider_Field_Row>().Count();
            Check(totalSliders == 11, $"遍历全部二级菜单后仿真设置总滑块行为 {totalSliders} 条，期望 11 条。");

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

            // 验证获取当前视角（仅更新内存，不落盘）、恢复已设视角、保存参数（统一写入本地）、XML 往返持久化以及重置默认视角（不落盘）。
            var fakeCamera = new CameraViewState(2100, -1600, 1450, 95, -40, 310, 0, 0, 1, 1380);
            int defaultResetCount = 0;
            int savedRestoreCount = 0;
            var viewerModel = feature.Model!;
            viewerModel.CameraViewReader = () => fakeCamera;
            viewerModel.DefaultCameraResetRequested += (_, _) => defaultResetCount++;
            viewerModel.SavedCameraRestoreRequested += (_, _) => savedRestoreCount++;

            var captureButton = (Button)view.FindName("CaptureCurrentCameraViewButton")!;
            var restoreButton = (Button)view.FindName("RestoreSavedCameraViewButton")!;
            var resetButton = (Button)view.FindName("ResetCameraViewButton")!;
            Check(ReferenceEquals(captureButton.Command, feature.CaptureCurrentCameraViewCommand)
                  && ReferenceEquals(restoreButton.Command, feature.RestoreSavedCameraViewCommand)
                  && ReferenceEquals(resetButton.Command, feature.ResetCameraViewCommand),
                "相机视角设置卡片中的三个操作按钮未绑定到预期命令。");

            Check(!feature.RestoreSavedCameraViewCommand.CanExecute(null),
                "尚未设置自定义视角前，恢复已设视角按钮应处于禁用状态。");

            feature.CaptureCurrentCameraViewCommand.Execute(null);
            Check(saveCount == 1
                  && feature.HasSavedCameraView
                  && feature.HasUnsavedCameraViewChanges
                  && feature.HasCameraViewIndicator
                  && feature.RestoreSavedCameraViewCommand.CanExecute(null)
                  && feature.Config.Camera_View is { } capturedCam
                  && viewerModel.Options.CameraView == fakeCamera
                  && Math.Abs(capturedCam.Scale - 1380) < 1e-6,
                "获取当前视角命令未仅在内存中采集视角数据或错误触发了本地存盘。");

            feature.RestoreSavedCameraViewCommand.Execute(null);
            Check(saveCount == 1
                  && savedRestoreCount == 1
                  && feature.Config.Camera_View is not null
                  && viewerModel.Options.CameraView == fakeCamera,
                "恢复已设视角命令应触发重置回已设视角事件且不应清空配置或落盘。");

            feature.SaveCommand.Execute(null);
            Check(saveCount == 2
                  && !feature.HasUnsavedCameraViewChanges
                  && feature.HasSavedCameraView,
                "点击保存参数后应写入本地配置并清除视角未保存状态标记。");

            feature.Config.Use_Perspective_Camera = true;
            Check(viewerModel.Options.CameraProjection == CameraProjectionMode.Perspective,
                "开启长焦透视开关未实时更新 RobotViewerOptions.CameraProjection。");

            var serializer = new System.Xml.Serialization.XmlSerializer(typeof(File_Int_Model));
            using var xmlWriter = new StringWriter();
            serializer.Serialize(xmlWriter, isolatedConfig);
            using var xmlReader = new StringReader(xmlWriter.ToString());
            var roundTripped = (File_Int_Model)serializer.Deserialize(xmlReader)!;
            var restoredState = roundTripped.Mes_Digital_Simulation.Camera_View?.ToState();
            Check(restoredState == fakeCamera && roundTripped.Mes_Digital_Simulation.Use_Perspective_Camera,
                "SavedCameraViewConfiguration 或 Use_Perspective_Camera XML 序列化往返后与原配置不一致。");
            feature.Config.Use_Perspective_Camera = false;

            feature.ResetCameraViewCommand.Execute(null);
            Check(saveCount == 2
                  && defaultResetCount == 1
                  && !feature.HasSavedCameraView
                  && feature.HasUnsavedCameraViewChanges
                  && feature.HasCameraViewIndicator
                  && !feature.RestoreSavedCameraViewCommand.CanExecute(null)
                  && feature.Config.Camera_View is null
                  && viewerModel.Options.CameraView is null,
                "重置默认视角命令应在内存中清除视角配置、触发默认视角重置且不应直接落盘。");

            feature.SaveCommand.Execute(null);
            Check(saveCount == 3
                  && !feature.HasUnsavedCameraViewChanges
                  && !feature.HasCameraViewIndicator,
                "重置默认视角后点击保存参数应完成落盘并清除未保存指示。");
        }
        finally
        {
            feature.Detach();
        }
    }

    /// <summary>验证通信设置左侧三级分类菜单切换、各分组滑块数及 Wi-Fi 保活控制入口统一归纳在通信设置内。</summary>
    private static void CheckCommunicationSettingsMenuAndWifiSection(Robot_Info_VM vm)
    {
        var comm = vm.Communication;
        int originalSection = comm.SelectedSectionIndex;
        bool originalWeldDisplayEnabled = comm.RunParameters.Mes_Weld_Display_Enabled;
        bool originalWeldActive = vm.Simulation.Model?.WeldActive ?? true;
        try
        {
            var view = new Client_Communication_Settings_View { DataContext = comm };
            view.Measure(new Size(2000, 2000));
            view.Arrange(new Rect(0, 0, view.DesiredSize.Width, view.DesiredSize.Height));
            view.UpdateLayout();

            var menuButtons = Descendants(view).OfType<RadioButton>()
                .Where(button => button.GroupName == "CommunicationSettingsMenu")
                .ToArray();
            Check(menuButtons.Length == 3, $"通信设置左侧二级菜单数量应为 3，实际为 {menuButtons.Length}。");

            string[] sectionNames = ["RobotSectionPanel", "KanbanSectionPanel", "WifiSectionPanel"];
            var panels = sectionNames.Select(name => (StackPanel)view.FindName(name)!).ToArray();
            int[] expectedSlidersPerSection = [1, 3, 1];
            string output = Path.Combine(AppContext.BaseDirectory, "mes-smoke");
            Directory.CreateDirectory(output);

            for (int section = 0; section < panels.Length; section++)
            {
                comm.SelectedSectionIndex = section;
                view.UpdateLayout();
                for (int index = 0; index < panels.Length; index++)
                {
                    Visibility expectedVisibility = index == section ? Visibility.Visible : Visibility.Collapsed;
                    Check(panels[index].Visibility == expectedVisibility,
                        $"通信设置切换到分类 {section} 时，分组 {sectionNames[index]} 可见性应为 {expectedVisibility}，实际为 {panels[index].Visibility}。");
                }

                int sectionSliders = Descendants(panels[section]).OfType<Slider_Field_Row>().Count();
                Check(sectionSliders == expectedSlidersPerSection[section],
                    $"通信设置分组 {sectionNames[section]} 滑块行为 {sectionSliders} 条，期望 {expectedSlidersPerSection[section]} 条。");
                var bodyScroll = (ScrollViewer)view.FindName("CommunicationBodyScrollViewer")!;
                Check(bodyScroll.ScrollableHeight < 0.5,
                    $"通信设置默认高度下分组 {sectionNames[section]} 不应出现垂直滚动条，当前 ScrollableHeight={bodyScroll.ScrollableHeight:F1}。");
                SaveElementPng(view, Path.Combine(output, $"client-comm-section-{section}.png"));
            }

            var manualButton = (Button)view.FindName("WifiManualReconnectButton")!;
            Check(ReferenceEquals(manualButton.Command, comm.Wifi.ManualReconnectCommand),
                "通信设置 Wi-Fi 分组中的手动重连按钮未绑定到 ManualReconnectCommand。");
            var refreshButton = (Button)view.FindName("WifiRefreshDiscoveryButton")!;
            Check(Equals(refreshButton.Content, "刷新 Wi-Fi"),
                "Wi-Fi 分组刷新按钮文案应明确表示为“刷新 Wi-Fi”。");
            var restartAdminButton = (Button)view.FindName("WifiRestartAsAdminButton")!;
            Check(ReferenceEquals(restartAdminButton.Command, comm.Wifi.RestartAsAdministratorCommand),
                "Wi-Fi 分组“管理员重启”按钮未绑定到 RestartAsAdministratorCommand。");
            Visibility expectedAdminBtnVisibility = comm.Wifi.NeedsElevation ? Visibility.Visible : Visibility.Collapsed;
            Check(restartAdminButton.Visibility == expectedAdminBtnVisibility,
                $"“管理员重启”按钮可见性应与 NeedsElevation={comm.Wifi.NeedsElevation} 一致，实际为 {restartAdminButton.Visibility}。");
            Check(view.FindName("WifiTargetSsidComboBox") is ComboBox
                  && view.FindName("WifiAdapterComboBox") is ComboBox
                  && view.FindName("WifiPingTargetTextBox") is null,
                "通信设置 Wi-Fi 分组应包含目标 SSID 与无线网卡下拉，且不应出现多余的 Ping 目标输入框。");
            Check(Descendants(panels[0]).OfType<CheckBox>().Any(cb => cb.Name == "RobotServerToggleButton"),
                "开启/关闭机器人监听服务按钮应归类到“机器人通信”分组内。");

            comm.SelectedSectionIndex = 0;
            view.UpdateLayout();
            var weldRow = Descendants(panels[0]).OfType<Toggle_Field_Row>()
                .FirstOrDefault(row => ReferenceEquals(row.DataContext, comm.WeldState));
            Check(weldRow is not null, "通信设置“机器人通信”分组缺少焊接开关行。");
            var weldToggle = Descendants(weldRow!).OfType<ToggleButton>().Single();
            Check(!comm.WeldState.IsReadOnly && comm.WeldState.IsInteractive && weldToggle.IsHitTestVisible && weldToggle.Focusable,
                "通信设置中的焊接开关应支持点击交互且非只读。");
            weldToggle.IsChecked = false;
            view.UpdateLayout();
            Check(!comm.WeldState.IsChecked && !comm.RunParameters.Mes_Weld_Display_Enabled,
                "点击关闭通信设置焊接开关后未同步到 WeldState 与 Mes_Weld_Display_Enabled。");
            weldToggle.IsChecked = true;
            view.UpdateLayout();
            Check(comm.WeldState.IsChecked && comm.RunParameters.Mes_Weld_Display_Enabled,
                "点击开启通信设置焊接开关后未同步到 WeldState 与 Mes_Weld_Display_Enabled。");

            comm.SelectedSectionIndex = 99;
            Check(comm.SelectedSectionIndex == 2, "通信设置菜单索引上限未正确限幅到 2。");
            comm.SelectedSectionIndex = -1;
            Check(comm.SelectedSectionIndex == 0, "通信设置菜单索引下限未正确限幅到 0。");
        }
        finally
        {
            comm.RunParameters.Mes_Weld_Display_Enabled = originalWeldDisplayEnabled;
            if (vm.Simulation.Model is not null)
            {
                vm.Simulation.Model.WeldActive = originalWeldActive;
            }
            comm.SelectedSectionIndex = originalSection;
        }
    }

    private static async Task CheckMonitorPopupsAsync(Window window, Robot_Info_VM vm)
    {
        var menuButton = (ToggleButton)window.FindName("MonitorMenuButton")!;
        var menuPopup = (Popup)window.FindName("MonitorMenuPopup")!;
        var expectations = new (string Button, string Popup, TextMonitorPanel Panel)[]
        {
            ("ReceiveMonitorButton", "ReceiveMonitorPopup", vm.Monitor.Receive),
            ("SendMonitorButton", "SendMonitorPopup", vm.Monitor.Send),
            ("LogMonitorButton", "LogMonitorPopup", vm.Monitor.Log)
        };
        foreach (var (buttonName, popupName, expectedPanel) in expectations)
        {
            menuButton.IsChecked = true;
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            Check(menuPopup.IsOpen, "点击运行监视下拉按钮后菜单未展开。");

            var itemButton = (Button)window.FindName(buttonName)!;
            InvokeButtonClick(itemButton);
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);

            var popup = (Popup)window.FindName(popupName)!;
            Check(popup.IsOpen && !menuPopup.IsOpen, $"点击 {buttonName} 后弹层 {popupName} 未展开或菜单未收起。");

            var monitor = (Client_Text_Monitor_View)popup.Child;
            monitor.ApplyTemplate();
            monitor.UpdateLayout();
            var text = Descendants(monitor).OfType<TextBox>().Single();
            Check(ReferenceEquals(monitor.DataContext, expectedPanel), $"监视弹层 {buttonName} 未绑定到预期监控面板模型。");
            Check(text.FontFamily.Source.Contains("Microsoft YaHei UI", StringComparison.OrdinalIgnoreCase),
                $"监视弹层 {buttonName} 的字体未包含 Microsoft YaHei UI 回退：{text.FontFamily.Source}。");
            Check(string.Equals(text.Language.IetfLanguageTag, "zh-cn", StringComparison.OrdinalIgnoreCase),
                $"监视弹层 {buttonName} 的语言应为 zh-cn，实际为 {text.Language.IetfLanguageTag}。");
            Check(text.GetBindingExpression(TextBox.TextProperty)?.ParentBinding.Path?.Path == nameof(TextMonitorPanel.ContentText),
                $"监视弹层 {buttonName} 的正文绑定路径不是 {nameof(TextMonitorPanel.ContentText)}。");
            Check(text.Text == (expectedPanel.ContentText ?? string.Empty), $"监视弹层 {buttonName} 的正文没有传入只读文本框。");
            popup.IsOpen = false;
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        }
    }

    /// <summary>验证单行极简顶栏、S1 通讯明细弹层、仿真视口内 HUD 浮卡、自适应淡出及当月数据完整视图。</summary>
    private static async Task CheckClientRefactoredLayoutAndHudAsync(
        Client_Window window,
        Robot_Info_VM vm,
        RobotViewer viewer,
        V3d_View view,
        string output)
    {
        var tab = (TabControl)window.FindName("WorkspaceTabControl")!;
        tab.SelectedIndex = 1;
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);

        // 1. 三维仿真页下视口铺满主工作区，且视口外无常驻 OEE_Top_Summary 挤压高度。
        double clientHeight = (window.Content as FrameworkElement)?.ActualHeight ?? window.ActualHeight;
        double minExpectedHeight = Math.Min(850, Math.Max(0, clientHeight - 80));
        Check(viewer.ActualHeight >= minExpectedHeight,
            $"精简顶栏后三维仿真控件实际高度应 >= {minExpectedHeight:F0}px（客户区实际高 {clientHeight:F0}px），当前仅 {viewer.ActualHeight:F1}px。");
        Check(!Descendants(window).OfType<OEE_Top_Summary>().Any(),
            "切换到三维仿真页时不应在主窗口中渲染 OEE_Top_Summary。");

        // 2. 验证「参数配置」下拉菜单可正常打开全部四个既有设置弹层。
        var settingsMenuBtn = (ToggleButton)window.FindName("SettingsMenuButton")!;
        var settingsMenuPopup = (Popup)window.FindName("SettingsMenuPopup")!;
        var settingExpectations = new (string Button, string Popup, Type ViewType, object? ExpectedContext)[]
        {
            ("CommunicationSettingsButton", "CommunicationSettingsPopup", typeof(Client_Communication_Settings_View), vm.Communication),
            ("ModbusSettingsButton", "ModbusSettingsPopup", typeof(Client_Modbus_Settings_View), vm.Modbus),
            ("ProcessSettingsButton", "ProcessSettingsPopup", typeof(Client_Process_Settings_View), vm.Process),
            ("SimulationSettingsButton", "SimulationSettingsPopup", typeof(Client_Simulation_Settings_View), vm.Simulation),
        };
        foreach (var (buttonName, popupName, viewType, expectedContext) in settingExpectations)
        {
            settingsMenuBtn.IsChecked = true;
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            Check(settingsMenuPopup.IsOpen, "点击参数配置下拉按钮后菜单未展开。");

            InvokeButtonClick((Button)window.FindName(buttonName)!);
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);

            var popup = (Popup)window.FindName(popupName)!;
            Check(popup.IsOpen && !settingsMenuPopup.IsOpen, $"点击 {buttonName} 后弹层 {popupName} 未打开或下拉未收起。");
            Check(viewType.IsInstanceOfType(popup.Child), $"{popupName} 子控件类型应为 {viewType.Name}。");
            Check(ReferenceEquals(((FrameworkElement)popup.Child).DataContext, expectedContext),
                $"{popupName} 未绑定预期的特性视图模型。");
            popup.IsOpen = false;
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        }

        // 3. 验证 S1 精简通讯状态胶囊（含 Wi-Fi 状态段）点击展开全部 7 项通讯与 Wi-Fi 明细。
        var wifiCapsuleText = (TextBlock)window.FindName("WifiCapsuleTextBlock")!;
        Check(!string.IsNullOrWhiteSpace(wifiCapsuleText.Text), "顶栏 S1 状态胶囊缺少 Wi-Fi 状态文案。");
        Check(window.FindName("WifiAlertPopup") is Popup, "Client_Window 缺少非阻塞 Wi-Fi 告警提示浮层 WifiAlertPopup。");

        var statusBtn = (ToggleButton)window.FindName("StatusCapsuleButton")!;
        var statusPopup = (Popup)window.FindName("StatusDetailPopup")!;
        statusBtn.IsChecked = true;
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        Check(statusPopup.IsOpen, "点击 S1 状态胶囊后未弹出完整通讯明细弹层。");
        var detailTexts = Descendants((DependencyObject)statusPopup.Child)
            .OfType<TextBlock>()
            .Select(tb => tb.Text)
            .ToArray();
        foreach (var requiredTitle in new[] { "看板连接状态", "网络 Ping", "OEE 看板服务器信息", "Modbus服务端", "SCADA 客户端", "本机监听地址", "Wi-Fi 强关联状态" })
        {
            Check(detailTexts.Contains(requiredTitle), $"S1 通讯明细弹层缺少关键字段：{requiredTitle}。");
        }
        Check(!Descendants((DependencyObject)statusPopup.Child).OfType<ButtonBase>().Any(),
            "S1 右上角通讯明细弹层应保持纯只读展示，操作控件应统一归纳到通信设置内。");
        SaveElementPng((FrameworkElement)statusPopup.Child, Path.Combine(output, "client-status-detail-popup.png"));
        var detailConsolas = Descendants((DependencyObject)statusPopup.Child).OfType<TextBlock>()
            .Where(tb => tb.FontFamily.Source.Contains("Consolas", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        Check(detailConsolas.Length > 0 && detailConsolas.All(tb => tb.FontFamily.Source.Contains("Microsoft YaHei UI", StringComparison.OrdinalIgnoreCase)),
            "S1 通讯明细弹层使用 Consolas 的 TextBlock 未包含 Microsoft YaHei UI 回退。");
        statusBtn.IsChecked = false;
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);

        // 4. 验证三维视口内部 HUD 浮卡上下文、空白区域鼠标透传、设备图与离线遮罩、栈板清零及常驻可见。
        Check(viewer.OverlayContent is Client_Simulation_Hud hud, "SimulationViewer.OverlayContent 应为 Client_Simulation_Hud。");
        hud = (Client_Simulation_Hud)viewer.OverlayContent!;
        Check(ReferenceEquals(hud.DataContext, vm.Production), "Client_Simulation_Hud 应绑定 vm.Production。");
        Check(((Grid)hud.Content).Background is null, "Client_Simulation_Hud 根 Grid 不应设置 Background，以免遮挡三维拖拽。");
        Check(hud.ActualWidth >= 1000 && hud.ActualHeight >= 600,
            $"Client_Simulation_Hud 未跟随三维视口铺开：实际 {hud.ActualWidth:F0}×{hud.ActualHeight:F0}。");

        // 准备样本业务数据以便检查展示和渲染截图。
        vm.Production.SetRobotInfoData(new Roboto_Socket_Model.Robot_Mes_Info_Data_Receive
        {
            Mes_Robot_Mode = KUKA_Mode_OP_Enum.Run,
            Robot_Process_Int = Robot_Process_Int_Enum.R_Side_9,
            Mes_Programs_Name = "T_ROB1",
            Mes_Work_A_State = true,
            Robot_Axis = new Roboto_Socket_Model.Robot_Axis_Model { J1 = 14.4, J2 = 28.8, J3 = 7.0, J4 = 5.2, J5 = 44.7, J6 = -24.4 }
        });
        vm.Production.Mes_Robot_Info_Model_Data.Robot_Work_ABCD_Number = 1286;
        vm.Production.Mes_Robot_Info_Model_Data.Robot_Work_ABCD_Cycle_Mean = 42;
        vm.Production.Mes_Robot_Info_Model_Data.Work_Number_Pallets = 9;
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);

        Check(!string.IsNullOrEmpty(vm.Production.Mes_Robot_Info_Model_Data.Image_Source),
            "设置 9线激光R边 工艺后 Image_Source 不应为空。");
        var hudTexts = Descendants(hud).OfType<TextBlock>().Select(t => t.Text).ToArray();
        Check(hudTexts.Any(t => t.Contains("9线激光R边", StringComparison.Ordinal)), "左上设备浮卡未显示设备名称。");
        Check(hudTexts.Any(t => t.Contains("T_ROB1", StringComparison.Ordinal)), "左上设备浮卡未显示当前生产程序。");
        Check(hudTexts.Any(t => t.Contains("1,286", StringComparison.Ordinal)), "右上浮卡未显示生产数量。");

        // 保存在线状态仿真视图与真实渲染截图，供视觉检查。
        view.Redraw();
        await SaveClientCompositeScreenshotAsync(window, viewer, hud, view, Path.Combine(output, "client-sim-tab.png"), Path.Combine(output, "client-hud-overlay.png"));
        view = await CheckCompactDisplayAdaptationAsync(window, vm, viewer, view, output);

        // 栈板清零按钮绑定 ClearPalletsCommand，且真实点击路径 OnClick 可清空计数。
        var clearPalletsButton = (Button)hud.FindName("HudClearPalletsButton")!;
        Check(ReferenceEquals(clearPalletsButton.Command, vm.Production.ClearPalletsCommand),
            "HudClearPalletsButton 未绑定 vm.Production.ClearPalletsCommand。");
        InvokeButtonClick(clearPalletsButton);
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        Check(vm.Production.Mes_Robot_Info_Model_Data.Work_Number_Pallets == 0,
            "点击右上浮卡栈板清零按钮后 Work_Number_Pallets 应清零。");

        // 验证左上设备信息卡与右上产量节拍卡常驻可见。
        Check(((Border)hud.FindName("DeviceCardExpanded")!).IsVisible
              && ((Border)hud.FindName("ProductionCardExpanded")!).IsVisible,
            "左上设备信息卡与右上产量节拍卡应常驻可见。");

        // 验证离线切换时左上设备卡显示离线遮罩与倒计时文字。
        vm.Production.DisconnectAllSenders();
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        var offlineLabel = Descendants(hud).OfType<TextBlock>()
            .FirstOrDefault(t => t.Text.StartsWith("离线时间....", StringComparison.Ordinal));
        Check(offlineLabel is not null && offlineLabel.IsVisible,
            "设备断开时左上原风格设备卡未显示离线遮罩计时。");

        // 5. 模拟用户拖拽三维视口：浮层进入 Adjusting（自动淡出且禁用命中），松手冷却后自动恢复。
        var scene = (RobotSceneService)viewer.ActiveScene!;
        var onPointerMethod = typeof(RobotSceneService).GetMethod("OnPointerInteraction", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var hostPresenter = Descendants(viewer.OverlayRootElement!).OfType<ContentPresenter>().First(p => ReferenceEquals(p.Content, hud));
        onPointerMethod.Invoke(scene, [true]);
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        Check(viewer.IsOverlayAdjusting && !hostPresenter.IsHitTestVisible,
            "操作三维视角时浮层应进入淡出状态并禁用鼠标命中。");

        onPointerMethod.Invoke(scene, [false]);
        await WaitAsync(() => !viewer.IsOverlayAdjusting && hostPresenter.IsHitTestVisible,
            () => "停止操作三维视角冷却后，浮层未自动恢复可见与交互。");

        // 5b. 验证真实三维画布交互调整后「获取当前视角」→「保存参数」→移开画面→「恢复已设视角」及跨标签页/重启后像素与参数一致。
        double[] hudTargetAxes = [14.4, 28.8, 7.0, 5.2, 44.7, -24.4];
        await WaitAsync(
            () => viewer.ActiveJoints.Count == 6
                  && viewer.ActiveJoints.Select((joint, index) => Math.Abs(joint.Angle - hudTargetAxes[index]) < 0.05).All(done => done),
            () => $"等待在线样例六轴平滑到位超时，当前角度：{string.Join(", ", viewer.ActiveJoints.Select(j => j.Angle.ToString("F2")))}。");
        scene.SetOrbitSpeed(0);
        scene.OrbitByPointer(-32, -10);
        view.Pan(36, -24, 1.0, true);
        view.SetZoom(1.35, true);
        view.Redraw();
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);

        var adjustedCam = scene.CaptureCameraView()
            ?? throw new InvalidOperationException("交互调整后 CaptureCameraView 不应返回 null。");
        double targetCenterX = adjustedCam.CenterX;
        double targetCenterY = adjustedCam.CenterY;
        double targetCenterZ = adjustedCam.CenterZ;
        double zoomedScale = adjustedCam.Scale;
        var beforeCameraSaveDump = Path.Combine(output, "client-camera-before-restore.png");
        Check(view.Dump(beforeCameraSaveDump) && File.Exists(beforeCameraSaveDump), "保存视角前三维基准截图生成失败。");

        vm.Simulation.CaptureCurrentCameraViewCommand.Execute(null);
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        var savedCamera = vm.Simulation.Config.Camera_View?.ToState();
        Check(vm.Simulation.HasSavedCameraView
              && vm.Simulation.HasUnsavedCameraViewChanges
              && savedCamera is not null
              && Math.Abs(savedCamera.Scale - zoomedScale) < 1e-3
              && Math.Abs(savedCamera.CenterX - targetCenterX) < 1e-3
              && Math.Abs(savedCamera.CenterY - targetCenterY) < 1e-3
              && Math.Abs(savedCamera.CenterZ - targetCenterZ) < 1e-3,
            "真实三维画布获取当前视角后，未正确记录缩放尺度、观察焦点或未保存状态。");

        vm.Simulation.SaveCommand.Execute(null);
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        Check(!vm.Simulation.HasUnsavedCameraViewChanges && vm.Simulation.HasSavedCameraView,
            "保存参数后 HasUnsavedCameraViewChanges 应清零。");

        vm.Simulation.SelectedSectionIndex = 3;
        var simSettingsPreview = new Client_Simulation_Settings_View { DataContext = vm.Simulation };
        simSettingsPreview.Measure(new Size(660, 520));
        simSettingsPreview.Arrange(new Rect(0, 0, 660, 520));
        simSettingsPreview.UpdateLayout();
        SaveElementPng(simSettingsPreview, Path.Combine(output, "client-sim-settings-camera.png"));
        vm.Simulation.SelectedSectionIndex = 0;

        // 故意大幅旋转、平移并缩放移开当前画面，再点击「恢复已设视角」验证画面与参数精准还原。
        scene.OrbitByPointer(48, 16);
        view.Pan(-75, 55, 1.0, true);
        view.SetZoom(1.0 / 1.45, true);
        view.Redraw();
        var movedAwayCam = scene.CaptureCameraView()!;
        Check(Math.Abs(movedAwayCam.Scale - zoomedScale) > 10.0, "移开视角后测试前置条件未生效。");

        vm.Simulation.RestoreSavedCameraViewCommand.Execute(null);
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        var afterManualRestore = viewer.CaptureCameraView()!;
        var expectedDir = new Vec(savedCamera!.EyeX - savedCamera.CenterX, savedCamera.EyeY - savedCamera.CenterY, savedCamera.EyeZ - savedCamera.CenterZ).ToDir();
        var actualDir = new Vec(afterManualRestore.EyeX - afterManualRestore.CenterX, afterManualRestore.EyeY - afterManualRestore.CenterY, afterManualRestore.EyeZ - afterManualRestore.CenterZ).ToDir();
        Check(Math.Abs(afterManualRestore.Scale - zoomedScale) < 1e-3
              && Math.Abs(afterManualRestore.CenterX - targetCenterX) < 1e-3
              && Math.Abs(afterManualRestore.CenterY - targetCenterY) < 1e-3
              && Math.Abs(afterManualRestore.CenterZ - targetCenterZ) < 1e-3
              && expectedDir.Angle(actualDir) < 1e-4,
            "点击恢复已设视角后三维视图未精确还原已设置的方向、焦点或缩放尺度。");
        var afterCameraRestoreDump = Path.Combine(output, "client-camera-after-restore.png");
        view.Redraw();
        Check(view.Dump(afterCameraRestoreDump) && File.Exists(afterCameraRestoreDump), "恢复视角后三维截图生成失败。");
        AssertImagesMatch(beforeCameraSaveDump, afterCameraRestoreDump, maxChannelDelta: 1,
            "点击恢复已设视角后真实三维视口像素与设置前不一致");

        vm.Simulation.Config.Orbit_Speed = 12;
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        vm.Simulation.Config.Orbit_Speed = 0;
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        var afterOrbitSpeed = viewer.CaptureCameraView()!;
        Check(Math.Abs(afterOrbitSpeed.Scale - zoomedScale) < 1e-3
              && Math.Abs(afterOrbitSpeed.CenterX - targetCenterX) < 1e-3,
            "调整自转速度后丢失了已保存的视角缩放与位置。");

        tab.SelectedIndex = 0;
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        tab.SelectedIndex = 1;
        await WaitAsync(() => viewer.ZoomAllCommand.CanExecute(null) && InteractiveContext.Current?.ViewportController?.V3dView?.Window()?.IsMapped() == true,
            () => "从当月数据切回三维仿真后视口未恢复就绪。");
        var viewAfterTabReturn = InteractiveContext.Current!.ViewportController!.V3dView!;
        await WaitAsync(() => viewer.CaptureCameraView() is { } c
                              && Math.Abs(c.Scale - zoomedScale) < 1e-2
                              && Math.Abs(c.CenterX - targetCenterX) < 1e-1,
            () => "切换当月数据标签页再返回三维仿真后，未能恢复已调整的视角缩放与焦点。");

        var camSerializer = new System.Xml.Serialization.XmlSerializer(typeof(File_Int_Model));
        using var camWriter = new StringWriter();
        camSerializer.Serialize(camWriter, vm.File_Int_Parameters);
        using var camReader = new StringReader(camWriter.ToString());
        var reloadedConfig = (File_Int_Model)camSerializer.Deserialize(camReader)!;
        var reloadedCamera = reloadedConfig.Mes_Digital_Simulation.Camera_View!.ToState()!;

        vm.Simulation.ResetCameraViewCommand.Execute(null);
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        Check(!vm.Simulation.HasSavedCameraView && vm.Simulation.Config.Camera_View is null,
            "重置默认视角后 Config.Camera_View 应为空。");

        scene.SetCameraView(reloadedCamera);
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        var restoredLive = scene.CaptureCameraView()!;
        Check(Math.Abs(restoredLive.Scale - zoomedScale) < 1e-3
              && Math.Abs(restoredLive.CenterX - targetCenterX) < 1e-3
              && Math.Abs(restoredLive.CenterY - targetCenterY) < 1e-3
              && Math.Abs(restoredLive.CenterZ - targetCenterZ) < 1e-3,
            "模拟软件重启反序列化后 SetCameraView 未能精准恢复视角位置与缩放。");

        vm.Simulation.ResetCameraViewCommand.Execute(null);
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        view = viewAfterTabReturn;

        // 6. 验证「当月数据」页完整保留 OEE_Top_Summary 与 OEE_Monthly_Trend，且 Server_Window 未受影响。
        tab.SelectedIndex = 0;
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        Check(Descendants(window).OfType<OEE_Top_Summary>().Count() == 1
              && Descendants(window).OfType<OEE_Monthly_Trend>().Count() == 1,
            "当月数据页应完整包含 OEE_Top_Summary 与 OEE_Monthly_Trend。");
        SaveElementPng(window, Path.Combine(output, "client-monthly-tab.png"));

        var serverWindow = new Server_Window
        {
            WindowStartupLocation = WindowStartupLocation.Manual,
            WindowState = WindowState.Normal,
            ShowInTaskbar = false,
            Width = 1440,
            Height = 900,
            Left = -4000,
            Top = -2000
        };
        serverWindow.Measure(new Size(1440, 900));
        serverWindow.Arrange(new Rect(0, 0, 1440, 900));
        serverWindow.UpdateLayout();
        serverWindow.DataContext = null;
        serverWindow.Close();

        tab.SelectedIndex = 1;
        vm.Production.ClearLatestAxes();
        vm.Production.Mes_Robot_Info_Model_Data.Robot_Work_ABCD_Number = 0;
        vm.Production.Mes_Robot_Info_Model_Data.Robot_Work_ABCD_Cycle_Mean = 0;
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        Console.WriteLine("PASS: Client single-row topbar, S1 capsule, full-bleed 3D viewport, HUD auto-fade/clear and monthly OEE preserved");
    }

    /// <summary>验证 1440×860 与 1152×688 紧凑工作区下 Client_Window、二级弹层、当月数据滚动及 Server_Window 布局适配。</summary>
    private static async Task<V3d_View> CheckCompactDisplayAdaptationAsync(
        Client_Window window,
        Robot_Info_VM vm,
        RobotViewer viewer,
        V3d_View view,
        string output)
    {
        Check(window.MinWidth <= 960 && window.MinHeight <= 640,
            $"Client_Window 最小尺寸不应阻挡小屏显示：实际 {window.MinWidth}×{window.MinHeight}。");

        var tab = (TabControl)window.FindName("WorkspaceTabControl")!;
        var monthlyScroll = (ScrollViewer)window.FindName("MonthlyTrendScrollViewer")!;
        var hud = (Client_Simulation_Hud)viewer.OverlayContent!;
        var settingsMenuBtn = (ToggleButton)window.FindName("SettingsMenuButton")!;
        V3d_View restoredView;

        try
        {
            // 1. 1440×860（模拟 1440×900 含任务栏最大化工作区）：三维视口与底部状态条完整可见，当月数据无滚动条。
            window.Width = 1440;
            window.Height = 860;
            tab.SelectedIndex = 1;
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();

            Check(window.ActualWidth <= 1440.5 && window.ActualHeight <= 860.5,
                $"1440×860 下 Client_Window 实际尺寸溢出：{window.ActualWidth:F1}×{window.ActualHeight:F1}。");

            var rootGrid = (Grid)window.Content;
            Check(viewer.ActualHeight > 0, $"1440×860 下三维视口高度无效：{viewer.ActualHeight:F1}。");
            var viewerBounds = viewer.TransformToAncestor(rootGrid)
                .TransformBounds(new Rect(0, 0, viewer.ActualWidth, viewer.ActualHeight));
            Check(viewerBounds.Bottom <= rootGrid.ActualHeight + 0.5,
                $"1440×860 下三维视口底部 {viewerBounds.Bottom:F1} 超出根容器高度 {rootGrid.ActualHeight:F1}。");

            var overlayRoot = viewer.OverlayRootElement!;
            var bottomStatusBorder = Enumerable.Range(0, VisualTreeHelper.GetChildrenCount(overlayRoot))
                .Select(index => VisualTreeHelper.GetChild(overlayRoot, index))
                .OfType<Border>()
                .Single(border => border.VerticalAlignment == VerticalAlignment.Bottom);
            Check(bottomStatusBorder.IsVisible && bottomStatusBorder.ActualHeight > 0,
                "1440×860 下三维视口底部状态条不可见。");
            var statusBounds = bottomStatusBorder.TransformToAncestor(overlayRoot)
                .TransformBounds(new Rect(0, 0, bottomStatusBorder.ActualWidth, bottomStatusBorder.ActualHeight));
            Check(statusBounds.Bottom <= overlayRoot.ActualHeight + 0.5,
                $"1440×860 下底部状态条底边 {statusBounds.Bottom:F1} 超出视口浮层高度 {overlayRoot.ActualHeight:F1}。");

            await WaitAsync(() => viewer.IsVisible && InteractiveContext.Current?.ViewportController?.V3dView?.Window()?.IsMapped() == true,
                () => "1440×860 下三维视口原生窗口未就绪。");
            view = InteractiveContext.Current!.ViewportController!.V3dView!;
            await SaveClientCompositeScreenshotAsync(
                window,
                viewer,
                hud,
                view,
                Path.Combine(output, "client-sim-1440x860.png"),
                Path.Combine(output, "client-hud-1440x860.png"));

            tab.SelectedIndex = 0;
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();
            Check(monthlyScroll.ScrollableWidth < 0.5 && monthlyScroll.ScrollableHeight < 0.5,
                $"1440×860 下当月数据页不应出现多余滚动条：Scrollable={monthlyScroll.ScrollableWidth:F1}×{monthlyScroll.ScrollableHeight:F1}。");
            SaveElementPng(window, Path.Combine(output, "client-monthly-1440x860.png"));

            // 2. 1152×688（模拟 1440×900 @ 125% DPI 含任务栏工作区）：弹层自动收缩不裁切页脚，当月数据可横向滚动。
            window.Width = 1152;
            window.Height = 688;
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();

            Check(window.ActualWidth <= 1152.5 && window.ActualHeight <= 688.5,
                $"1152×688 下 Client_Window 实际尺寸溢出：{window.ActualWidth:F1}×{window.ActualHeight:F1}。");

            foreach (var (buttonName, popupName, footerButtonText) in new[]
            {
                ("ModbusSettingsButton", "ModbusSettingsPopup", "保存并重启服务端"),
                ("CommunicationSettingsButton", "CommunicationSettingsPopup", "保存参数"),
            })
            {
                settingsMenuBtn.IsChecked = true;
                await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                InvokeButtonClick((Button)window.FindName(buttonName)!);
                await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);

                var popup = (Popup)window.FindName(popupName)!;
                Check(popup.IsOpen, $"1152×688 下点击 {buttonName} 后弹层 {popupName} 未打开。");
                var child = (FrameworkElement)popup.Child;
                child.UpdateLayout();
                Check(child.ActualHeight >= 320 && child.ActualHeight <= tab.ActualHeight + 0.5,
                    $"1152×688 下 {popupName} 实际高度 {child.ActualHeight:F1} 未被限制在工作区高度 {tab.ActualHeight:F1} 内。");
                var footerBtn = Descendants(child).OfType<Button>()
                    .FirstOrDefault(b => Equals(b.Content, footerButtonText));
                Check(footerBtn is not null && footerBtn.ActualHeight > 0,
                    $"1152×688 下 {popupName} 未找到页脚按钮“{footerButtonText}”。");
                var btnBounds = footerBtn!.TransformToAncestor(child)
                    .TransformBounds(new Rect(0, 0, footerBtn.ActualWidth, footerBtn.ActualHeight));
                Check(btnBounds.Bottom <= child.ActualHeight + 0.5,
                    $"1152×688 下 {popupName} 页脚按钮底边 {btnBounds.Bottom:F1} 超出弹层高度 {child.ActualHeight:F1}。");

                popup.IsOpen = false;
                await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            }

            tab.SelectedIndex = 0;
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();
            Check(monthlyScroll.ScrollableWidth > 0,
                $"1152×688 下当月数据页应启用横向滚动条，当前 ScrollableWidth={monthlyScroll.ScrollableWidth:F1}。");
        }
        finally
        {
            window.Width = 1440;
            window.Height = 1000;
            tab.SelectedIndex = 1;
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            await WaitAsync(() => viewer.ZoomAllCommand.CanExecute(null) && InteractiveContext.Current?.ViewportController?.V3dView?.Window()?.IsMapped() == true,
                () => "紧凑尺寸验收后恢复三维仿真视口超时。");
            restoredView = InteractiveContext.Current!.ViewportController!.V3dView!;
        }

        // 3. 验证 Server_Window 最小尺寸放宽、1440×860 不溢出及 1920×1080 满宽拉伸无多余横向滚动。
        var isolatedServerConfig = new File_Int_Model();
        var serverVm = new Robot_Info_VM(isolatedServerConfig);
        var sampleBoard = new Mes_Server_Info_List_Model();
        sampleBoard.Work_Factor_Seried.Mes_Date_Int();
        sampleBoard.Work_Factor_Seried.Mes_Data_View_Int();
        serverVm.ServerKanban.BoardData.Mes_Server_Model_List.Add(sampleBoard);

        var compactServerWindow = new Server_Window
        {
            WindowStartupLocation = WindowStartupLocation.Manual,
            WindowState = WindowState.Normal,
            ShowInTaskbar = false,
            Width = 1440,
            Height = 860,
            Left = -4000,
            Top = -2000,
            DataContext = serverVm,
        };
        try
        {
            Check(compactServerWindow.MinWidth <= 960 && compactServerWindow.MinHeight <= 640,
                $"Server_Window 最小尺寸不应阻挡小屏显示：实际 {compactServerWindow.MinWidth}×{compactServerWindow.MinHeight}。");
            compactServerWindow.Show();
            await compactServerWindow.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            compactServerWindow.UpdateLayout();
            Check(compactServerWindow.ActualWidth <= 1440.5 && compactServerWindow.ActualHeight <= 860.5,
                $"1440×860 下 Server_Window 实际尺寸溢出：{compactServerWindow.ActualWidth:F1}×{compactServerWindow.ActualHeight:F1}。");
        }
        finally
        {
            compactServerWindow.DataContext = null;
            compactServerWindow.Close();
        }

        var wideServerWindow = new Server_Window
        {
            WindowStartupLocation = WindowStartupLocation.Manual,
            WindowState = WindowState.Normal,
            ShowInTaskbar = false,
            Width = 1920,
            Height = 1080,
            Left = -4000,
            Top = -2000,
            DataContext = serverVm,
        };
        var dpi = VisualTreeHelper.GetDpi(window);
        var wideContent = (FrameworkElement)wideServerWindow.Content;
        wideServerWindow.Content = null;
        wideContent.DataContext = serverVm;
        using var wideHost = new System.Windows.Interop.HwndSource(new System.Windows.Interop.HwndSourceParameters("WideServerPreview")
        {
            WindowStyle = unchecked((int)0x80000000),
            PositionX = -4000,
            PositionY = -2000,
            Width = (int)Math.Ceiling(1920 * dpi.DpiScaleX),
            Height = (int)Math.Ceiling(1080 * dpi.DpiScaleY),
        });
        try
        {
            wideHost.RootVisual = wideContent;
            await wideContent.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            wideContent.UpdateLayout();

            var oeeUi = Descendants(wideContent).OfType<OEE_UI>().FirstOrDefault();
            Check(oeeUi is not null && oeeUi.ActualWidth >= 1800,
                $"1920×1080 下 Server_Window 中 OEE_UI 应拉伸至满宽（>= 1800），实际为 {oeeUi?.ActualWidth ?? 0:F1}。");
            var listBox = Descendants(wideContent).OfType<ListBox>().Single();
            var listScroll = Descendants(listBox).OfType<ScrollViewer>().FirstOrDefault();
            Check(listScroll is null || listScroll.ScrollableWidth < 0.5,
                $"1920×1080 下 Server_Window 列表不应出现横向滚动：ScrollableWidth={listScroll?.ScrollableWidth ?? 0:F1}。");
        }
        finally
        {
            wideHost.RootVisual = null;
            wideContent.DataContext = null;
            wideServerWindow.DataContext = null;
            wideServerWindow.Close();
            serverVm.ServerKanban.Stop();
            serverVm.Simulation.Detach();
        }

        Console.WriteLine("PASS: compact display adaptation (1440x860 and 1152x688) verified for Client_Window, popups, OEE scroll and Server_Window");
        return restoredView;
    }

    private static void InvokeButtonClick(Button button)
        => typeof(Button).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(button, null);

    private static async Task SaveClientCompositeScreenshotAsync(
        Window window,
        RobotViewer viewer,
        Client_Simulation_Hud hud,
        V3d_View view,
        string compositePath,
        string hudOnlyPath)
    {
        SaveElementPng(hud, hudOnlyPath);

        var rawVpPath = Path.Combine(Path.GetDirectoryName(compositePath)!, "client-vp-raw.png");
        view.Redraw();
        await Task.Delay(120);
        Check(view.Dump(rawVpPath), "导出三维视口帧失败。");

        int winW = Math.Max(1, (int)Math.Ceiling(window.ActualWidth));
        int winH = Math.Max(1, (int)Math.Ceiling(window.ActualHeight));
        var winBmp = new RenderTargetBitmap(winW, winH, 96, 96, PixelFormats.Pbgra32);
        winBmp.Render(window);

        var vpRect = viewer.TransformToAncestor(window).TransformBounds(new Rect(0, 0, viewer.ActualWidth, viewer.ActualHeight));
        var vpFrame = BitmapFrame.Create(new Uri(rawVpPath), BitmapCreateOptions.IgnoreImageCache, BitmapCacheOption.OnLoad);

        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawImage(winBmp, new Rect(0, 0, winW, winH));
            dc.DrawImage(vpFrame, vpRect);
            if (viewer.OverlayRootElement is { ActualWidth: > 0, ActualHeight: > 0 } overlayRoot)
            {
                var overlayBmp = new RenderTargetBitmap(
                    Math.Max(1, (int)Math.Ceiling(overlayRoot.ActualWidth)),
                    Math.Max(1, (int)Math.Ceiling(overlayRoot.ActualHeight)),
                    96, 96, PixelFormats.Pbgra32);
                overlayBmp.Render(overlayRoot);
                dc.DrawImage(overlayBmp, vpRect);
            }
            else
            {
                var hudBmp = new RenderTargetBitmap(
                    Math.Max(1, (int)Math.Ceiling(hud.ActualWidth)),
                    Math.Max(1, (int)Math.Ceiling(hud.ActualHeight)),
                    96, 96, PixelFormats.Pbgra32);
                hudBmp.Render(hud);
                dc.DrawImage(hudBmp, vpRect);
            }
        }
        var composite = new RenderTargetBitmap(winW, winH, 96, 96, PixelFormats.Pbgra32);
        composite.Render(visual);
        EncodePng(composite, compositePath);
    }

    private static void SaveElementPng(FrameworkElement element, string path)
    {
        int w = Math.Max(1, (int)Math.Ceiling(element.ActualWidth));
        int h = Math.Max(1, (int)Math.Ceiling(element.ActualHeight));
        var bmp = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(element);
        EncodePng(bmp, path);
    }

    private static void EncodePng(BitmapSource bmp, string path)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(path);
        encoder.Save(fs);
    }

    private static void AssertImagesMatch(string expectedPath, string actualPath, int maxChannelDelta, string reasonPrefix)
    {
        static (int Width, int Height, int Stride, byte[] Pixels) LoadBgra32(string path)
        {
            var decoder = BitmapDecoder.Create(new Uri(path), BitmapCreateOptions.IgnoreImageCache, BitmapCacheOption.OnLoad);
            var formatted = new FormatConvertedBitmap(decoder.Frames[0], PixelFormats.Bgra32, null, 0);
            int width = formatted.PixelWidth;
            int height = formatted.PixelHeight;
            int stride = width * 4;
            var pixels = new byte[stride * height];
            formatted.CopyPixels(pixels, stride, 0);
            return (width, height, stride, pixels);
        }

        var (ew, eh, eStride, ePixels) = LoadBgra32(expectedPath);
        var (aw, ah, aStride, aPixels) = LoadBgra32(actualPath);
        Check(ew == aw && eh == ah, $"{reasonPrefix}：图像尺寸不一致（{ew}x{eh} vs {aw}x{ah}）。");

        int changedPixels = 0;
        int maxObserved = 0;
        for (int y = 0; y < eh; y++)
        {
            int eRow = y * eStride;
            int aRow = y * aStride;
            for (int x = 0; x < ew; x++)
            {
                int eo = eRow + x * 4;
                int ao = aRow + x * 4;
                int delta = Math.Max(
                    Math.Abs(ePixels[eo + 2] - aPixels[ao + 2]),
                    Math.Max(Math.Abs(ePixels[eo + 1] - aPixels[ao + 1]), Math.Abs(ePixels[eo] - aPixels[ao])));
                if (delta > maxChannelDelta)
                {
                    changedPixels++;
                    if (delta > maxObserved) maxObserved = delta;
                }
            }
        }

        Check(changedPixels == 0,
            $"{reasonPrefix}：{changedPixels} 个像素偏差超过 {maxChannelDelta}（最大 {maxObserved}）。");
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
