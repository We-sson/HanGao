using System.Collections.Concurrent;
using System.Windows.Markup;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;

namespace Robot_Info_Mes.View;

/// <summary>单向只读值转换器基类，统一处理 <see cref="ConvertBack"/> 为 <see cref="Binding.DoNothing"/>。</summary>
public abstract class OneWayConverterBase : IValueConverter
{
    /// <summary>将源绑定值转换为界面展示值。</summary>
    public abstract object Convert(object? value, Type targetType, object? parameter, CultureInfo culture);

    /// <summary>单向只读转换器统一忽略界面回写。</summary>
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>XAML 标记扩展：展开枚举类型的全部成员，供下拉框直接绑定。</summary>
public class EnumBindingSourceExtension : MarkupExtension
{
    /// <summary>要展开的枚举类型。</summary>
    public Type? Enum_List { get; set; }

    /// <summary>校验并记录待展开的枚举类型。</summary>
    public EnumBindingSourceExtension(Type enumType) => Enum_List = enumType is { IsEnum: true } ? enumType : throw new Exception("类型必须是枚举类型");

    /// <summary>在 XAML 解析阶段返回枚举成员序列。</summary>
    public override object ProvideValue(IServiceProvider serviceProvider) => Enum.GetValues(Enum_List!).Cast<Enum>();
}

/// <summary>将整型索引与字符串参数进行双向相等转换，用于单选导航按钮绑定。</summary>
public class IndexEqualsConverter : IValueConverter
{
    /// <summary>当前索引等于目标参数时返回 <see langword="true"/>。</summary>
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is int current && int.TryParse(parameter?.ToString(), out int target) && current == target;

    /// <summary>仅在单选按钮选中时回写对应整数索引，防止取消选中覆盖新值。</summary>
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => value is true && int.TryParse(parameter?.ToString(), out int target) ? target : Binding.DoNothing;
}

/// <summary>多值相等比较器：支持整数索引与枚举/字符串标签对比。</summary>
public class MultiIndexEqualsConverter : IMultiValueConverter
{
    /// <summary>当前值与目标标签一致时返回 <see langword="true"/>。</summary>
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values is not [{ } current, { } tag]) return false;
        return current is int index && int.TryParse(tag.ToString(), out int target) ? index == target : string.Equals(current.ToString(), tag.ToString(), StringComparison.Ordinal);
    }

    /// <summary>多值只读比较器不支持反向回写。</summary>
    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) => targetTypes.Select(static _ => Binding.DoNothing).ToArray();
}

/// <summary>静态字符串键值映射辅助器（格式：<c>Key1:Val1;Key2:Val2|DefaultVal</c>）。</summary>
internal static class ConverterMapHelper
{
    /// <summary>按键名查找映射结果，未命中时返回管道符后的默认值。</summary>
    internal static string Lookup(object? value, object? parameter)
    {
        if (parameter is not string spec) return string.Empty;
        int fallbackSep = spec.IndexOf('|');
        string fallback = fallbackSep >= 0 ? spec[(fallbackSep + 1)..] : string.Empty, pairs = fallbackSep >= 0 ? spec[..fallbackSep] : spec;
        string? key = value?.ToString();
        if (string.IsNullOrEmpty(key)) return fallback;
        foreach (string entry in pairs.Split(';'))
        {
            int colon = entry.IndexOf(':');
            if (colon > 0 && string.Equals(entry[..colon], key, StringComparison.Ordinal)) return entry[(colon + 1)..];
        }
        return fallback;
    }
}

/// <summary>按键值映射表返回冻结画刷，消除 XAML 状态颜色触发器。</summary>
public class MapBrushConverter : OneWayConverterBase
{
    private static readonly ConcurrentDictionary<string, Brush> Cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>查找颜色十六进制串并返回缓存画刷。</summary>
    public override object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        string hex = ConverterMapHelper.Lookup(value, parameter);
        if (string.IsNullOrWhiteSpace(hex)) return Brushes.Transparent;
        return Cache.GetOrAdd(hex, static h =>
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(h));
            brush.Freeze();
            return brush;
        });
    }
}

/// <summary>按键值映射表返回显示文本，消除 XAML 状态文本触发器。</summary>
public class MapTextConverter : OneWayConverterBase
{
    /// <summary>查找状态键值并返回对应的中文状态文案。</summary>
    public override object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => ConverterMapHelper.Lookup(value, parameter);
}

/// <summary>按键值映射表返回控件可见性（如 <c>Disconnected:Collapsed|Visible</c>）。</summary>
public class MapVisibilityConverter : OneWayConverterBase
{
    /// <summary>查找可见性名称，未配置时默认返回 <see cref="Visibility.Visible"/>。</summary>
    public override object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => string.Equals(ConverterMapHelper.Lookup(value, parameter), nameof(Visibility.Collapsed), StringComparison.OrdinalIgnoreCase) ? Visibility.Collapsed : Visibility.Visible;
}

/// <summary>按键值映射表返回布尔值（如反转服务端运行状态到控件可用性）。</summary>
public class MapBoolConverter : OneWayConverterBase
{
    /// <summary>将映射字符串解析为布尔值（不区分大小写）。</summary>
    public override object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => bool.TryParse(ConverterMapHelper.Lookup(value, parameter), out bool flag) && flag;
}

/// <summary>字符串非空转可见性转换器，空串时折叠提示文本。</summary>
public class NonEmptyToVisibilityConverter : OneWayConverterBase
{
    /// <summary>非空返回 <see cref="Visibility.Visible"/>，空或 null 返回 <see cref="Visibility.Collapsed"/>。</summary>
    public override object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => string.IsNullOrEmpty(value?.ToString()) ? Visibility.Collapsed : Visibility.Visible;
}

/// <summary>根据工作区可用高度限制设置弹层最大高度，避免低分辨率下页脚被裁切。</summary>
public class PopupMaxHeightConverter : OneWayConverterBase
{
    /// <summary>保留底部留白并设置 320px 下限；无效高度返回正无穷。</summary>
    public override object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is double h && double.IsFinite(h) && h > 0 ? Math.Max(320.0, h - 12.0) : double.PositiveInfinity;
}

/// <summary>协调非阻塞 Wi-Fi 告警浮层显示：仅在有提示、未开详情且主窗体激活可见时打开。</summary>
public class WifiAlertPopupOpenConverter : IMultiValueConverter
{
    /// <summary>按 [有提示, 明细已开, 窗口状态, 窗口可见, 窗口激活] 计算浮层开关。</summary>
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) => values is [true, not true, not WindowState.Minimized, true, true];

    /// <summary>多值只读转换器不回写源绑定。</summary>
    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) => targetTypes.Select(static _ => Binding.DoNothing).ToArray();
}
