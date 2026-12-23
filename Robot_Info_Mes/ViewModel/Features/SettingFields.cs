using System.Collections.Concurrent;
using System.Reflection;

namespace Robot_Info_Mes.ViewModel;

/// <summary>设置弹层通用表单行基类，集中封装反射属性绑定与源属性变更监听。</summary>
public abstract class SettingFieldBase : ObservableObject
{
    private static readonly ConcurrentDictionary<(Type Type, string Name), PropertyInfo> PropCache = new();
    private INotifyPropertyChanged? _source;
    private string? _sourcePropertyName;

    /// <summary>初始化表单行首标签文本。</summary>
    protected SettingFieldBase(string label) => Label = label;

    /// <summary>行首标签文本。</summary>
    public string Label { get; }

    /// <summary>按类型与属性名解析并缓存反射属性信息。</summary>
    protected static PropertyInfo ResolveProperty<TSource>(string propertyName) => PropCache.GetOrAdd((typeof(TSource), propertyName), static k => k.Type.GetProperty(k.Name)!);

    /// <summary>从底层数据源重新读取当前值并刷新显示状态。</summary>
    public abstract void Refresh();

    /// <summary>更换监听的属性通知源并立即刷新当前显示。</summary>
    public void RebindSource(object? source, string? sourcePropertyName)
    {
        if (_source is not null) _source.PropertyChanged -= HandleSourceChanged;
        _source = source as INotifyPropertyChanged;
        _sourcePropertyName = sourcePropertyName;
        if (_source is not null) _source.PropertyChanged += HandleSourceChanged;
        Refresh();
    }

    /// <summary>源模型对应属性变化时按需触发当前表单行刷新。</summary>
    private void HandleSourceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName) || string.IsNullOrEmpty(_sourcePropertyName) || e.PropertyName == _sourcePropertyName) Refresh();
    }
}

/// <summary>表示“标签 + 滑块 + 文本数值 + 单位”的单行配置项视图模型。</summary>
public sealed class SliderSettingField : SettingFieldBase
{
    private readonly Func<double> _getter;
    private readonly Action<double> _setter;
    private readonly string _valueFormat;
    private double _value;
    private string _valueText = string.Empty;

    /// <summary>创建滑块数值配置行模型并同步初始值与可选属性变更通知源。</summary>
    public SliderSettingField(string label, string unit, double minimum, double maximum, double step, Func<double> getter, Action<double> setter, object? source = null, string? sourcePropertyName = null, string valueFormat = "{0:F0}", double labelColumnWidth = 85) : base(label)
    {
        (Unit, Minimum, Maximum, Step, _getter, _setter) = (unit, minimum, maximum, step, getter, setter);
        _valueFormat = string.IsNullOrEmpty(valueFormat) ? "{0:F0}" : valueFormat;
        LabelColumnWidth = new GridLength(labelColumnWidth);
        RebindSource(source, sourcePropertyName);
    }

    /// <summary>通过缓存反射将源对象的数值属性直接绑定为滑块配置行。</summary>
    public static SliderSettingField Bind<TSource>(TSource source, string propertyName, string label, string unit, double minimum, double maximum, double step, string valueFormat = "{0:F0}", double labelColumnWidth = 85) where TSource : class
    {
        PropertyInfo prop = ResolveProperty<TSource>(propertyName);
        bool isInt = prop.PropertyType == typeof(int);
        return new SliderSettingField(label, unit, minimum, maximum, step, () => Convert.ToDouble(prop.GetValue(source), CultureInfo.InvariantCulture), v => prop.SetValue(source, isInt ? (int)Math.Round(v) : v), source, propertyName, valueFormat, labelColumnWidth);
    }

    /// <summary>行尾单位文本。</summary>
    public string Unit { get; }
    /// <summary>滑块与输入允许的最小值。</summary>
    public double Minimum { get; }
    /// <summary>滑块与输入允许的最大值。</summary>
    public double Maximum { get; }
    /// <summary>小步长与刻度吸附间距。</summary>
    public double Step { get; }
    /// <summary>标签列宽度。</summary>
    public GridLength LabelColumnWidth { get; }

    /// <summary>当前数值；写入时限幅到区间内并同步到源配置及格式化文本。</summary>
    public double Value
    {
        get => _value;
        set
        {
            if (!double.IsFinite(value)) return;
            double clamped = Math.Clamp(value, Minimum, Maximum);
            if (!SetProperty(ref _value, clamped)) return;
            _setter(clamped);
            UpdateFormattedText(clamped);
        }
    }

    /// <summary>与文本框双向绑定的格式化文本；解析失败或超限时强制通知界面回滚显示。</summary>
    public string ValueText
    {
        get => _valueText;
        set
        {
            if ((double.TryParse(value, NumberStyles.Float, CultureInfo.CurrentCulture, out double parsed) || double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out parsed)) && double.IsFinite(parsed)) Value = parsed;
            _valueText = string.Format(CultureInfo.CurrentCulture, _valueFormat, _value);
            OnPropertyChanged(nameof(ValueText));
        }
    }

    /// <summary>从底层配置重新读取数值并刷新显示文本。</summary>
    public override void Refresh()
    {
        double raw = _getter(), next = double.IsFinite(raw) ? Math.Clamp(raw, Minimum, Maximum) : Minimum;
        if (SetProperty(ref _value, next, nameof(Value)) || string.IsNullOrEmpty(_valueText)) UpdateFormattedText(next);
    }

    /// <summary>按配置格式生成文本框显示字符串并通知绑定更新。</summary>
    private void UpdateFormattedText(double value)
    {
        string formatted = string.Format(CultureInfo.CurrentCulture, _valueFormat, value);
        if (!string.Equals(_valueText, formatted, StringComparison.Ordinal)) SetProperty(ref _valueText, formatted, nameof(ValueText));
    }
}

/// <summary>表示“标签 + 开关状态”的单行配置或只读指示视图模型。</summary>
public sealed class ToggleSettingField : SettingFieldBase
{
    private readonly Func<bool> _getter;
    private readonly Action<bool>? _setter;
    private bool _isChecked;

    /// <summary>创建开关配置或只读指示行视图模型。</summary>
    public ToggleSettingField(string label, Func<bool> getter, Action<bool>? setter = null, object? source = null, string? sourcePropertyName = null, string onText = "开启", string offText = "关闭", bool isReadOnly = false, string? toolTip = null) : base(label)
    {
        (_getter, _setter, OnText, OffText, IsReadOnly, ToolTip) = (getter, setter, onText, offText, isReadOnly, toolTip);
        RebindSource(source, sourcePropertyName);
    }

    /// <summary>通过缓存反射将源对象的布尔属性绑定为开关配置行。</summary>
    public static ToggleSettingField Bind<TSource>(TSource source, string propertyName, string label, string? toolTip = null, string onText = "开启", string offText = "关闭", bool isReadOnly = false) where TSource : class
    {
        PropertyInfo prop = ResolveProperty<TSource>(propertyName);
        return new ToggleSettingField(label, () => (bool)prop.GetValue(source)!, isReadOnly ? null : v => prop.SetValue(source, v), source, propertyName, onText, offText, isReadOnly, toolTip);
    }

    /// <summary>开启状态文案。</summary>
    public string OnText { get; }
    /// <summary>关闭状态文案。</summary>
    public string OffText { get; }
    /// <summary>是否仅用于只读状态展示。</summary>
    public bool IsReadOnly { get; }
    /// <summary>控件是否允许点击命中及键盘焦点。</summary>
    public bool IsInteractive => !IsReadOnly;
    /// <summary>行控件鼠标悬停提示。</summary>
    public string? ToolTip { get; }

    /// <summary>当前开关状态；只读模式下忽略来自视图的写入。</summary>
    public bool IsChecked
    {
        get => _isChecked;
        set { if (!IsReadOnly && SetProperty(ref _isChecked, value)) _setter?.Invoke(value); }
    }

    /// <summary>从底层模型重新读取布尔状态并刷新界面绑定。</summary>
    public override void Refresh() => SetProperty(ref _isChecked, _getter(), nameof(IsChecked));
}
