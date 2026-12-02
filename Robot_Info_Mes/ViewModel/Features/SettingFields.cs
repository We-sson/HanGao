using System.ComponentModel;
using System.Globalization;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using PropertyChanged;

namespace Robot_Info_Mes.ViewModel
{
    /// <summary>表示“标签 + 滑块 + 文本数值 + 单位”的单行配置项视图模型，消除 UserControl 依赖属性。</summary>
    [DoNotNotify]
    public sealed class SliderSettingField : ObservableObject
    {
        private readonly Func<double> _getter;
        private readonly Action<double> _setter;
        private readonly string _valueFormat;
        private INotifyPropertyChanged? _source;
        private string? _sourcePropertyName;
        private double _value;
        private string _valueText = string.Empty;

        /// <summary>创建滑块数值配置行模型，并同步初始值与可选属性变更通知源。</summary>
        public SliderSettingField(
            string label,
            string unit,
            double minimum,
            double maximum,
            double step,
            Func<double> getter,
            Action<double> setter,
            object? source = null,
            string? sourcePropertyName = null,
            string valueFormat = "{0:F0}",
            double labelColumnWidth = 85)
        {
            Label = label;
            Unit = unit;
            Minimum = minimum;
            Maximum = maximum;
            Step = step;
            _getter = getter;
            _setter = setter;
            _valueFormat = string.IsNullOrEmpty(valueFormat) ? "{0:F0}" : valueFormat;
            LabelColumnWidth = new GridLength(labelColumnWidth);

            RebindSource(source, sourcePropertyName);
        }

        /// <summary>行首标签文本。</summary>
        public string Label { get; }

        /// <summary>行尾单位文本。</summary>
        public string Unit { get; }

        /// <summary>滑块与输入允许的最小值。</summary>
        public double Minimum { get; }

        /// <summary>滑块与输入允许的最大值。</summary>
        public double Maximum { get; }

        /// <summary>小步长与刻度吸附间距。</summary>
        public double Step { get; }

        /// <summary>标签列宽度；直接对应 WPF 网格列宽。</summary>
        public GridLength LabelColumnWidth { get; }

        /// <summary>当前数值；写入时限幅到区间内并同步到源配置及格式化文本。</summary>
        public double Value
        {
            get => _value;
            set
            {
                if (!double.IsFinite(value))
                {
                    return;
                }

                double clamped = Math.Clamp(value, Minimum, Maximum);
                if (!SetProperty(ref _value, clamped))
                {
                    return;
                }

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
                if (TryParseFinite(value, out double parsed))
                {
                    Value = parsed;
                }

                // 即使底层有效值未变，用户输入的非法或超限文本也需要通过属性通知弹回格式化显示。
                _valueText = string.Format(CultureInfo.CurrentCulture, _valueFormat, _value);
                OnPropertyChanged(nameof(ValueText));
            }
        }

        /// <summary>从底层配置重新读取数值并刷新显示文本，不触发写回。</summary>
        public void Refresh()
        {
            double raw = _getter();
            double next = double.IsFinite(raw) ? Math.Clamp(raw, Minimum, Maximum) : Minimum;
            if (SetProperty(ref _value, next, nameof(Value)) || string.IsNullOrEmpty(_valueText))
            {
                UpdateFormattedText(next);
            }
        }

        /// <summary>更换监听的属性通知源（如配置模型重载后）并刷新当前显示。</summary>
        public void RebindSource(object? source, string? sourcePropertyName)
        {
            if (_source is not null)
            {
                _source.PropertyChanged -= HandleSourcePropertyChanged;
            }

            _source = source as INotifyPropertyChanged;
            _sourcePropertyName = sourcePropertyName;
            if (_source is not null)
            {
                _source.PropertyChanged += HandleSourcePropertyChanged;
            }

            Refresh();
        }

        /// <summary>源模型对应属性变化时刷新滑块与文本。</summary>
        private void HandleSourcePropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (string.IsNullOrEmpty(e.PropertyName)
                || string.IsNullOrEmpty(_sourcePropertyName)
                || e.PropertyName == _sourcePropertyName)
            {
                Refresh();
            }
        }

        /// <summary>按配置格式生成文本框显示字符串并通知绑定更新。</summary>
        private void UpdateFormattedText(double value)
        {
            string formatted = string.Format(CultureInfo.CurrentCulture, _valueFormat, value);
            if (!string.Equals(_valueText, formatted, StringComparison.Ordinal))
            {
                _valueText = formatted;
                OnPropertyChanged(nameof(ValueText));
            }
        }

        /// <summary>依次按当前区域性与不变区域性解析有限浮点数。</summary>
        private static bool TryParseFinite(string? text, out double value)
        {
            if ((double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value)
                || double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
                && double.IsFinite(value))
            {
                return true;
            }

            value = 0;
            return false;
        }
    }

    /// <summary>表示“标签 + 开关状态”的单行配置或只读指示视图模型，消除 UserControl 依赖属性。</summary>
    [DoNotNotify]
    public sealed class ToggleSettingField : ObservableObject
    {
        private readonly Func<bool> _getter;
        private readonly Action<bool>? _setter;
        private INotifyPropertyChanged? _source;
        private string? _sourcePropertyName;
        private bool _isChecked;

        /// <summary>创建开关配置或只读指示行视图模型。</summary>
        public ToggleSettingField(
            string label,
            Func<bool> getter,
            Action<bool>? setter = null,
            object? source = null,
            string? sourcePropertyName = null,
            string onText = "开启",
            string offText = "关闭",
            bool isReadOnly = false,
            string? toolTip = null)
        {
            Label = label;
            _getter = getter;
            _setter = setter;
            OnText = onText;
            OffText = offText;
            IsReadOnly = isReadOnly;
            ToolTip = toolTip;

            RebindSource(source, sourcePropertyName);
        }

        /// <summary>行首标签文本。</summary>
        public string Label { get; }

        /// <summary>开启状态文案。</summary>
        public string OnText { get; }

        /// <summary>关闭状态文案。</summary>
        public string OffText { get; }

        /// <summary>是否仅用于只读状态展示（禁止用户点击或获取焦点）。</summary>
        public bool IsReadOnly { get; }

        /// <summary>控件是否允许点击命中及键盘焦点。</summary>
        public bool IsInteractive => !IsReadOnly;

        /// <summary>行控件鼠标悬停提示。</summary>
        public string? ToolTip { get; }

        /// <summary>当前开关状态；只读模式下忽略来自视图的写入。</summary>
        public bool IsChecked
        {
            get => _isChecked;
            set
            {
                if (IsReadOnly || !SetProperty(ref _isChecked, value))
                {
                    return;
                }

                _setter?.Invoke(value);
            }
        }

        /// <summary>从底层模型重新读取布尔状态并刷新界面绑定。</summary>
        public void Refresh()
        {
            bool next = _getter();
            SetProperty(ref _isChecked, next, nameof(IsChecked));
        }

        /// <summary>更换监听的属性通知源（如快照或状态模型切换时）并刷新开关状态。</summary>
        public void RebindSource(object? source, string? sourcePropertyName)
        {
            if (_source is not null)
            {
                _source.PropertyChanged -= HandleSourcePropertyChanged;
            }

            _source = source as INotifyPropertyChanged;
            _sourcePropertyName = sourcePropertyName;
            if (_source is not null)
            {
                _source.PropertyChanged += HandleSourcePropertyChanged;
            }

            Refresh();
        }

        /// <summary>源模型属性变化时同步刷新开关展示状态。</summary>
        private void HandleSourcePropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (string.IsNullOrEmpty(e.PropertyName)
                || string.IsNullOrEmpty(_sourcePropertyName)
                || e.PropertyName == _sourcePropertyName)
            {
                Refresh();
            }
        }
    }
}
