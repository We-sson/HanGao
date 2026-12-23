using System.Diagnostics;
using System.Windows.Input;
using LiveChartsCore;
using LiveChartsCore.Defaults;
using LiveChartsCore.Drawing;
using LiveChartsCore.Kernel;
using LiveChartsCore.Kernel.Sketches;
using LiveChartsCore.Measure;
using LiveChartsCore.SkiaSharpView;
using LiveChartsCore.SkiaSharpView.Painting;
using LiveChartsCore.SkiaSharpView.Painting.Effects;
using SkiaSharp;
using static Roboto_Socket_Library.Model.Roboto_Socket_Model;

namespace Robot_Info_Mes.Model;

/// <summary>单台设备的 OEE 指标、月度趋势数据以及 LiveCharts 展示配置。</summary>
[Serializable]
public partial class Work_Factor_Seried_Model : ObservableObject
{
    private static readonly SKColor BlueColor = new(75, 101, 135), GrayColor = new(221, 221, 221), DarkBlueColor = new(62, 71, 86), TealColor = new(38, 138, 131);
    private static readonly SKColor GreenColor = new(48, 112, 69), RedColor = new(200, 58, 58), BrownRedColor = new(144, 83, 59), BlackColor = new(71, 71, 71);

    private readonly DispatcherTimer _cycleTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly Stopwatch _cycleStopwatch = new();
    private bool _isPaused;
    private int _selectedIndex;
    private double _cycleViewSeconds;

    /// <summary>按固定轮播索引构造 6 条趋势曲线、对应参考线及坐标轴。</summary>
    public Work_Factor_Seried_Model()
    {
        Mes_Data_View_List_Series =
        [
            CreateSeries("时间稼动率", Work_Availability_Factor_List, BlueColor, 0, string.Empty, "%", 14, smoothness: 1, visible: true),
            CreateSeries("性能稼动率", Work_Performance_Factor_List, GreenColor, 0, string.Empty, "%", 14, smoothness: 1),
            CreateSeries("生产数量", Robot_Work_ABCD_Number_List, BrownRedColor, 1, string.Empty, "Psc", 13, smoothness: 1),
            CreateSeries("平均节拍", Robot_Work_ABCD_Cycle_Mean_List, TealColor, 2, "F0", "秒", 14, smoothness: 1),
            CreateSeries("作业时间", Robot_Work_Time_List, BlackColor, 3, "F1", "时", 14),
            CreateSeries("节拍外时间", Robot_Robot_Time_Outside_List, DarkBlueColor, 4, "F0", string.Empty, 12, geometrySize: 8, scalesXAt: 1),
        ];
        Mes_Data_View_List_Sections =
        [
            CreateSection("合格线", Work_Availability_Factor_Max, 0, visible: true),
            CreateSection("合格线", Work_Performance_Factor_Max, 0),
            CreateSection("合格线", Robot_Work_ABCD_Number_Max, 1),
            CreateSection("合格线", Work_Standard_Time_Max, 2),
            CreateSection("合格线", Robot_Work_Time_Max, 3),
            CreateSection("平均线", 0, 4, scalesXAt: 1),
        ];
        YAxes =
        [
            CreateYAxis("达成率", BlueColor, 10, p => $"{p:0.##} %", true, 140),
            CreateYAxis("生产数量", BrownRedColor, 50, p => $"{p:0.##} Psc"),
            CreateYAxis("平均节拍", TealColor, 5, p => $"{p:0.##} 秒"),
            CreateYAxis("作业时间", BlackColor, 0.5, p => $"{p:F1} 小时"),
            CreateYAxis("节拍外时间", DarkBlueColor, 5, p => $"{p:0.##} 秒"),
        ];
        XAxes = [CreateXAxis(true, p => $"{p + 1}号", true, 31), CreateXAxis(false, p => $"{p:0.##}个", false)];
        Mes_Data_View_Pause_Comm = new RelayCommand(() => TogglePause(true));
        Mes_Data_View_Resume_Comm = new RelayCommand(() => TogglePause(false));
    }

    /// <summary>是否在鼠标进入图表时暂停自动轮播。</summary>
    [ObservableProperty] public partial bool KanBan_Chart_Data_Scroll { get; set; }

    /// <summary>采集线程写集合与图表读取共用的同步锁。</summary>
    [XmlIgnore] public object Sync { get; } = new();

    /// <summary>当前展示的趋势图指标索引（0..5）。</summary>
    [XmlIgnore] public int Mes_Data_View_Selected_Index
    {
        get => _selectedIndex;
        set
        {
            if (value < 0 || value >= Mes_Data_View_List_Series.Count || value >= Mes_Data_View_List_Sections.Count || !SetProperty(ref _selectedIndex, value)) return;
            Apply_Mes_Data_View(value);
            RestartCycleProgress();
        }
    }

    /// <summary>当前指标轮播进度百分比（0~100）。</summary>
    [ObservableProperty, XmlIgnore] public partial double Mes_Data_View_Progress { get; private set; }

    /// <summary>单个指标停留秒数。</summary>
    [XmlIgnore] public double KanBan_List_Cycle_View_Time
    {
        get => _cycleViewSeconds;
        set
        {
            if (SetProperty(ref _cycleViewSeconds, value)) RestartCycleProgress();
        }
    }

    /// <summary>节拍负荷率仪表值。</summary>
    [ObservableProperty, XmlIgnore] public partial ObservableValue Work_Cycle_Load_Factor { get; set; } = new() { Value = 0 };

    /// <summary>时间稼动率仪表值。</summary>
    [ObservableProperty, XmlIgnore] public partial ObservableValue Work_Availability_Factor { get; set; } = new() { Value = 0 };

    /// <summary>性能稼动率仪表值。</summary>
    [ObservableProperty, XmlIgnore] public partial ObservableValue Work_Performance_Factor { get; set; } = new() { Value = 0 };

    /// <summary>通用图表数据点标签格式器。</summary>
    [XmlIgnore] public Func<ChartPoint, string> LabelFormatter { get; } = static p => $"{p.Coordinate.PrimaryValue}{p.Context.Series.Name}";

    /// <summary>每日目标最大产量。</summary>
    [ObservableProperty, XmlIgnore] public partial int Robot_Work_ABCD_Number_Max { get; set; }

    /// <summary>标准单件节拍目标参考值（秒）。</summary>
    [ObservableProperty, XmlIgnore] public partial double Work_Standard_Time_Max { get; set; }

    /// <summary>每日计划作业时长参考值（小时）。</summary>
    [ObservableProperty, XmlIgnore] public partial double Robot_Work_Time_Max { get; set; }

    /// <summary>时间稼动率参考值（%）。</summary>
    [ObservableProperty, XmlIgnore] public partial double Work_Availability_Factor_Max { get; set; }

    /// <summary>性能稼动率参考值（%）。</summary>
    [ObservableProperty, XmlIgnore] public partial double Work_Performance_Factor_Max { get; set; }

    /// <summary>当月每日产量集合。</summary>
    [ObservableProperty] public partial ObservableCollection<double?> Robot_Work_ABCD_Number_List { get; set; } = [];

    /// <summary>当月每日时间稼动率集合。</summary>
    [ObservableProperty] public partial ObservableCollection<double?> Work_Availability_Factor_List { get; set; } = [];

    /// <summary>当月每日性能稼动率集合。</summary>
    [ObservableProperty] public partial ObservableCollection<double?> Work_Performance_Factor_List { get; set; } = [];

    /// <summary>当月每日作业小时数集合。</summary>
    [ObservableProperty] public partial ObservableCollection<double?> Robot_Work_Time_List { get; set; } = [];

    /// <summary>当月每日平均节拍集合。</summary>
    [ObservableProperty] public partial ObservableCollection<double?> Robot_Work_ABCD_Cycle_Mean_List { get; set; } = [];

    /// <summary>逐件生产节拍集合。</summary>
    [ObservableProperty] public partial ObservableCollection<double?> Robot_Work_ABCD_Cycle_List { get; set; } = [];

    /// <summary>逐件节拍外耗时集合。</summary>
    [ObservableProperty] public partial ObservableCollection<double?> Robot_Robot_Time_Outside_List { get; set; } = [];

    /// <summary>六条可轮播趋势曲线集合。</summary>
    [ObservableProperty, XmlIgnore] public partial ObservableCollection<ISeries> Mes_Data_View_List_Series { get; set; }

    /// <summary>六条参考合格线/平均线集合。</summary>
    [ObservableProperty, XmlIgnore] public partial ObservableCollection<RectangularSection> Mes_Data_View_List_Sections { get; set; }

    /// <summary>五组独立量纲的数值 Y 轴。</summary>
    [ObservableProperty, XmlIgnore] public partial ObservableCollection<ICartesianAxis> YAxes { get; set; }

    /// <summary>按日期或按序号显示的 X 轴。</summary>
    [ObservableProperty, XmlIgnore] public partial ObservableCollection<ICartesianAxis> XAxes { get; set; }

    /// <summary>图例文字画笔。</summary>
    [ObservableProperty, XmlIgnore] public partial SolidColorPaint LegendTextPaint { get; set; } = new() { Color = BlueColor };

    /// <summary>悬停提示文字画笔。</summary>
    [ObservableProperty, XmlIgnore] public partial SolidColorPaint TooltipTextPaint { get; set; } = new() { Color = BlueColor };

    /// <summary>图例背景画笔。</summary>
    [ObservableProperty, XmlIgnore] public partial SolidColorPaint LedgendBackgroundPaint { get; set; } = new();

    /// <summary>鼠标悬停暂停图表轮播命令。</summary>
    [XmlIgnore] public ICommand Mes_Data_View_Pause_Comm { get; }

    /// <summary>鼠标离开恢复图表轮播命令。</summary>
    [XmlIgnore] public ICommand Mes_Data_View_Resume_Comm { get; }

    /// <summary>计算时间稼动率（实际作业时长 ÷ 运行时长，限幅 0~120%）。</summary>
    public double Get_Work_Availability_Factor(double workTime, double runTime)
        => double.IsFinite(workTime) && double.IsFinite(runTime) && workTime >= 0 && runTime > 0 ? ClampPct(workTime / runTime * 100) : 0;

    /// <summary>根据工艺信号定义计算当前周期相对标准节拍的负荷百分比。</summary>
    public double Get_Work_Cycle_Load_Factor(Robot_Process_Int_Enum process, ref Time_Model a, ref Time_Model b, ref Time_Model c, ref Time_Model d, double stdTime)
    {
        if (!double.IsFinite(stdTime) || stdTime <= 0) return 0;
        double factor = Work_Cycle_Load_Factor.Value ?? 0;
        if (Mes_Robot_Info_Model.IsPairedCycleProcess(process))
        {
            if (a.Timer.IsRunning || b.Timer.IsRunning) factor = (a.Timer_Sec + b.Timer_Sec) / stdTime * 100;
            if (c.Timer.IsRunning || d.Timer.IsRunning) factor = (c.Timer_Sec + d.Timer_Sec) / stdTime * 100;
        }
        else if (Mes_Robot_Info_Model.IsSurroundCycleProcess(process))
        {
            if (a.Timer.IsRunning) factor = a.Timer_Sec / stdTime * 100;
            if (b.Timer.IsRunning) factor = b.Timer_Sec / stdTime * 100;
            if (c.Timer.IsRunning) factor = c.Timer_Sec / stdTime * 100;
            if (d.Timer.IsRunning) factor = d.Timer_Sec / stdTime * 100;
        }
        else if (Mes_Robot_Info_Model.IsSingleCycleProcess(process))
        {
            if (a.Timer.IsRunning) factor = a.Timer_Sec / stdTime * 100;
            if (c.Timer.IsRunning) factor = c.Timer_Sec / stdTime * 100;
        }
        return ClampPct(factor);
    }

    /// <summary>计算性能稼动率（标准节拍 × 当日产量 ÷ 当日作业秒数，限幅 0~120%）。</summary>
    public double Get_Work_Performance_Factor(double stdTime, double number, double workSec)
        => double.IsFinite(stdTime) && double.IsFinite(number) && double.IsFinite(workSec) && stdTime > 0 && number >= 0 && workSec > 0 ? ClampPct(stdTime * number / workSec * 100) : 0;

    /// <summary>初始化并启动趋势指标自动轮播。</summary>
    public void Mes_Data_View_Int()
    {
        _cycleTimer.Stop();
        _cycleStopwatch.Stop();
        _isPaused = false;
        _cycleTimer.Tick -= OnCycleTick;
        _cycleTimer.Tick += OnCycleTick;
        if (Mes_Data_View_Selected_Index == 0) Apply_Mes_Data_View(0);
        else Mes_Data_View_Selected_Index = 0;
        RestartCycleProgress();
        _cycleTimer.Start();
    }

    /// <summary>按当月总天数对齐五组每日趋势集合的长度。</summary>
    public void Mes_Date_Int()
    {
        int days = DateTime.DaysInMonth(DateTime.Now.Year, DateTime.Now.Month);
        foreach (var list in MonthlyLists())
        {
            while (list.Count < days) list.Add(null);
            while (list.Count > days) list.RemoveAt(list.Count - 1);
        }
    }

    /// <summary>清空跨月每日趋势集合槽位值（保留集合实例引用）。</summary>
    public void Mes_Data_Clear()
    {
        foreach (var list in MonthlyLists())
            for (int i = 0; i < list.Count; i++)
                list[i] = null;
    }

    /// <summary>同步五项 OEE 目标显示属性及水平参考线位置。</summary>
    public void ApplyStandardTargets(double availMax, double perfMax, int numberMax, double stdTime, double workHours)
    {
        double[] targets = [Work_Availability_Factor_Max = availMax, Work_Performance_Factor_Max = perfMax, Robot_Work_ABCD_Number_Max = numberMax, Work_Standard_Time_Max = stdTime, Robot_Work_Time_Max = workHours];
        for (int i = 0; i < targets.Length; i++) SetSectionTarget(i, targets[i]);
    }

    /// <summary>在 XML 反序列化或快照替换集合后将曲线重新绑定到最新集合。</summary>
    public void RebindSeriesValues(IReadOnlyCollection<double?>? timeOutside = null)
    {
        IReadOnlyCollection<double?>[] collections = [Work_Availability_Factor_List, Work_Performance_Factor_List, Robot_Work_ABCD_Number_List, Robot_Work_ABCD_Cycle_Mean_List, Robot_Work_Time_List, timeOutside ?? Robot_Robot_Time_Outside_List];
        for (int i = 0; i < collections.Length && i < Mes_Data_View_List_Series.Count; i++) ((LineSeries<double?>)Mes_Data_View_List_Series[i]).Values = collections[i];
    }

    /// <summary>更新第六条“节拍外时间”平均参考线位置。</summary>
    public void SetTimeOutsideMean(double value) => SetSectionTarget(5, value);

    /// <summary>应用上报报文中的工艺标准值到服务端参考线。</summary>
    public void Mes_Data_View_Max_Add(Mes_Server_Info_Data_Receive receive) => ApplyStandardTargets(receive.Mes_Server_Date.Work_Availability_Factor_Max, receive.Mes_Server_Date.Work_Performance_Factor_Max, receive.Mes_Server_Date.Robot_Work_ABCD_Number_Max, receive.Mes_Server_Date.Work_Standard_Time, receive.Mes_Server_Date.Robot_Work_Time_Max);

    /// <summary>按当前轮播进度自动切换下一个可见趋势指标。</summary>
    private void OnCycleTick(object? sender, EventArgs e)
    {
        int count = Math.Min(Mes_Data_View_List_Series.Count, Mes_Data_View_List_Sections.Count);
        if (count == 0)
        {
            Mes_Data_View_Progress = 0;
            return;
        }
        if (!double.IsFinite(KanBan_List_Cycle_View_Time) || KanBan_List_Cycle_View_Time <= 0)
        {
            RestartCycleProgress();
            return;
        }
        Mes_Data_View_Progress = Math.Min(100, _cycleStopwatch.Elapsed.TotalSeconds / KanBan_List_Cycle_View_Time * 100);
        if (Mes_Data_View_Progress < 100) return;
        int next = (Mes_Data_View_Selected_Index + 1) % count;
        if (next == Mes_Data_View_Selected_Index) RestartCycleProgress();
        else Mes_Data_View_Selected_Index = next;
    }

    /// <summary>从零复位当前展示周期计时，暂停状态不主动恢复。</summary>
    private void RestartCycleProgress()
    {
        Mes_Data_View_Progress = 0;
        _cycleStopwatch.Reset();
        if (!_isPaused) _cycleStopwatch.Start();
    }

    /// <summary>鼠标悬停控制启停轮播计时。</summary>
    private void TogglePause(bool pause)
    {
        if (!KanBan_Chart_Data_Scroll) return;
        _isPaused = pause;
        if (pause)
        {
            _cycleTimer.Stop();
            _cycleStopwatch.Stop();
        }
        else
        {
            _cycleStopwatch.Start();
            _cycleTimer.Start();
        }
    }

    /// <summary>同步切换指定索引曲线、参考线与关联坐标轴可见性。</summary>
    private void Apply_Mes_Data_View(int index)
    {
        if (index < 0 || index >= Mes_Data_View_List_Series.Count || index >= Mes_Data_View_List_Sections.Count) return;
        lock (Mes_Data_View_List_Series)
        {
            for (int i = 0; i < Mes_Data_View_List_Series.Count; i++) Mes_Data_View_List_Series[i].IsVisible = i == index;
            for (int i = 0; i < Mes_Data_View_List_Sections.Count; i++) Mes_Data_View_List_Sections[i].IsVisible = i == index;
            int yIdx = Mes_Data_View_List_Series[index] is ICartesianSeries cs ? cs.ScalesYAt : Mes_Data_View_List_Sections[index].ScalesYAt;
            int xIdx = Mes_Data_View_List_Series[index] is ICartesianSeries cs2 ? cs2.ScalesXAt : Mes_Data_View_List_Sections[index].ScalesXAt;
            for (int i = 0; i < YAxes.Count; i++) YAxes[i].IsVisible = i == yIdx;
            for (int i = 0; i < XAxes.Count; i++) XAxes[i].IsVisible = i == xIdx;
        }
    }

    /// <summary>枚举五项按日存储的月度趋势集合。</summary>
    private ObservableCollection<double?>[] MonthlyLists() => [Robot_Work_ABCD_Number_List, Work_Availability_Factor_List, Work_Performance_Factor_List, Robot_Work_Time_List, Robot_Work_ABCD_Cycle_Mean_List];

    /// <summary>更新指定参考线上下沿坐标。</summary>
    private void SetSectionTarget(int index, double value) => Mes_Data_View_List_Sections[index].Yi = Mes_Data_View_List_Sections[index].Yj = value;

    /// <summary>将百分比限幅至 0~120 并四舍五入。</summary>
    private static double ClampPct(double v) => double.IsFinite(v) ? Math.Round(Math.Clamp(v, 0, 120), 0) : 0;

    /// <summary>创建样式统一的趋势折线序列。</summary>
    private static LineSeries<double?> CreateSeries(string name, IReadOnlyCollection<double?> values, SKColor color, int scalesYAt, string fmt, string unit, int labelSize, double geometrySize = 10, int scalesXAt = 0, bool visible = false, double? smoothness = null)
    {
        var s = new LineSeries<double?>
        {
            IsVisible = visible, Name = name, DataPadding = new LvcPoint(2, 2), Values = values,
            Stroke = new SolidColorPaint(color, 2), GeometrySize = geometrySize, GeometryStroke = new SolidColorPaint(color, 2), Fill = null,
            DataLabelsSize = labelSize, DataLabelsPaint = new SolidColorPaint(color), DataLabelsPosition = DataLabelsPosition.Top,
            DataLabelsFormatter = p => (fmt.Length == 0 ? p.Coordinate.PrimaryValue.ToString(CultureInfo.CurrentCulture) : p.Coordinate.PrimaryValue.ToString(fmt, CultureInfo.CurrentCulture)) + unit,
            ScalesXAt = scalesXAt, ScalesYAt = scalesYAt,
        };
        if (smoothness is { } sm) s.LineSmoothness = sm;
        return s;
    }

    /// <summary>创建统一样式的红色虚线目标参考线。</summary>
    private static RectangularSection CreateSection(string label, double value, int scalesYAt, bool visible = false, int scalesXAt = 0) => new()
    {
        IsVisible = visible, Label = label, LabelSize = 15, LabelPaint = new SolidColorPaint(RedColor), ZIndex = 0, Yi = value, Yj = value,
        Stroke = new SolidColorPaint { Color = RedColor, StrokeThickness = 2, PathEffect = new DashEffect([10, 20]) },
        ScalesXAt = scalesXAt, ScalesYAt = scalesYAt,
    };

    /// <summary>创建自适应大跨度且带最小步长保护的数值 Y 轴。</summary>
    private static Axis CreateYAxis(string name, SKColor color, double minStep, Func<double, string> labeler, bool visible = false, double? maxLimit = null) => new()
    {
        IsVisible = visible, Name = name, NameTextSize = 16, MinLimit = 0, MinStep = minStep, ForceStepToMin = false, MaxLimit = maxLimit,
        SeparatorsPaint = new SolidColorPaint(GrayColor, 2), NamePaint = new SolidColorPaint(color), Labeler = labeler, LabelsPaint = new SolidColorPaint(color),
        NamePadding = new LiveChartsCore.Drawing.Padding(0, 10), Padding = new LiveChartsCore.Drawing.Padding(0, 0, 20, 0), TextSize = 16, Position = AxisPosition.Start,
    };

    /// <summary>创建样式统一的 X 轴。</summary>
    private static Axis CreateXAxis(bool isVisible, Func<double, string> labeler, bool forceStepToMin, double? maxLimit = null) => new()
    {
        IsVisible = isVisible, NameTextSize = 16, MinLimit = -1, MinStep = 2, ForceStepToMin = forceStepToMin, MaxLimit = maxLimit,
        NamePaint = new SolidColorPaint(BlueColor), Labeler = labeler, NamePadding = new LiveChartsCore.Drawing.Padding(0, 20),
        Padding = new LiveChartsCore.Drawing.Padding(10), TextSize = 16, LabelsPaint = new SolidColorPaint(BlueColor),
        TicksPaint = new SolidColorPaint(BlueColor), TicksAtCenter = true, Position = AxisPosition.Start,
    };
}
