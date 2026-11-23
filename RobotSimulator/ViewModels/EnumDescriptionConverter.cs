using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using System.Windows.Data;
using RobotSimulator.Models;

namespace RobotSimulator.ViewModels;

/// <summary>用 [Description] 或内置模型目录名称显示枚举中文名；没有描述时退回枚举名。</summary>
public sealed class EnumDescriptionConverter : IValueConverter
{
    /// <summary>依次从 [Description] 特性、内置模型显示名称目录读取友好文本，缺失时退回枚举或对象字符串。</summary>
    public static string GetDescription(object? value)
    {
        if (value is null) return string.Empty;
        if (value is not Enum item) return value.ToString() ?? string.Empty;

        var description = item.GetType().GetField(item.ToString())
            ?.GetCustomAttribute<DescriptionAttribute>()?.Description;
        if (!string.IsNullOrEmpty(description)) return description;

        if (RobotModelCatalog.TryGetDisplayName(item, out var displayName)) return displayName;
        return item.ToString();
    }

    /// <summary>将枚举或值转换为界面展示文本。</summary>
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        GetDescription(value);

    /// <summary>该转换器只用于显示文本格式化，不支持反向写回源值。</summary>
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
