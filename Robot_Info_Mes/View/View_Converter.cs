using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Data;
using System.Windows.Markup;

namespace Robot_Info_Mes.View
{
    /// <summary>
    /// XAML 标记扩展：把一个枚举类型展开成所有枚举值，供 ComboBox 等 ItemsSource 直接绑定。
    /// </summary>
    public class EnumBindingSourceExtension : MarkupExtension
    {
        /// <summary>
        /// 要展开的枚举类型。
        /// </summary>
        public Type? Enum_List { set; get; }

        /// <summary>
        /// 验证传入类型确为枚举，尽早暴露错误的 XAML 参数。
        /// </summary>
        /// <param name="enumType">需要作为选项来源的枚举类型。</param>
        public EnumBindingSourceExtension(Type enumType)
        {
            if (enumType is null || !enumType.IsEnum)
                throw new Exception("类型必须是枚举类型");
            Enum_List = enumType;
        }

        /// <summary>
        /// 在 XAML 解析阶段返回枚举值集合。
        /// </summary>
        /// <param name="serviceProvider">WPF 提供的标记扩展服务上下文；此实现无需使用。</param>
        /// <returns>按枚举声明值组成的可枚举集合。</returns>
        public override object ProvideValue(IServiceProvider serviceProvider)
        {
            // 返回 Enum 而不是基础整数，使后续 Description 转换器仍能读取字段特性。
            return Enum.GetValues(Enum_List!).Cast<Enum>();
        }
    }

    /// <summary>
    /// 将当前趋势图索引与某个 RadioButton 的固定索引进行双向转换。
    /// </summary>
    public class IndexEqualsConverter : IValueConverter
    {
        /// <summary>
        /// 当前索引等于 ConverterParameter 时选中对应按钮。
        /// </summary>
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            return value is int currentIndex &&
                   TryGetIndex(parameter, out int targetIndex) &&
                   currentIndex == targetIndex;
        }

        /// <summary>
        /// 仅在按钮被选中时把其固定索引写回；取消选中不覆盖其他按钮刚写入的索引。
        /// </summary>
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is true && TryGetIndex(parameter, out int targetIndex))
            {
                return targetIndex;
            }

            return Binding.DoNothing;
        }

        /// <summary>
        /// 统一解析 XAML 中以字符串形式传入的 ConverterParameter。
        /// </summary>
        private static bool TryGetIndex(object parameter, out int index)
        {
            return int.TryParse(parameter?.ToString(), out index);
        }
    }

    /// <summary>
    /// 根据工作区当前可用高度计算顶部二级弹层的最大允许高度，避免小分辨率或高 DPI 下底部页脚被裁切。
    /// </summary>
    public class PopupMaxHeightConverter : IValueConverter
    {
        private const double BottomPadding = 12.0;
        private const double MinimumPopupHeight = 320.0;

        /// <summary>
        /// 将工作区高度减去底部留白后作为弹层 MaxHeight，同时保证不低于最小可读高度；无效高度返回正无穷。
        /// </summary>
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is double workspaceHeight && double.IsFinite(workspaceHeight) && workspaceHeight > 0)
            {
                return Math.Max(MinimumPopupHeight, workspaceHeight - BottomPadding);
            }

            return double.PositiveInfinity;
        }

        /// <summary>
        /// 单向尺寸约束转换器不需要回写源属性。
        /// </summary>
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            return Binding.DoNothing;
        }
    }

    /// <summary>
    /// 协调 Wi-Fi 非阻塞提示浮层的显示条件：仅在存在有效提示、未展开状态明细且主窗口处于可见激活状态时打开，
    /// 避免在切到其他应用或最小化窗口时残留顶置提示，同时跨过三维视口 Win32 宿主空域问题。
    /// </summary>
    public class WifiAlertPopupOpenConverter : IMultiValueConverter
    {
        /// <summary>按 [IsAlertBannerVisible, IsStatusDetailOpen, WindowState, IsVisible, IsActive] 计算是否显示浮层。</summary>
        public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
        {
            if (values is null || values.Length < 5)
            {
                return false;
            }

            bool hasBanner = values[0] is true;
            bool detailOpen = values[1] is true;
            bool minimized = values[2] is WindowState state && state == WindowState.Minimized;
            bool windowVisible = values[3] is true;
            bool windowActive = values[4] is true;

            return hasBanner && !detailOpen && !minimized && windowVisible && windowActive;
        }

        /// <summary>只读计算转换器不需要回写源属性。</summary>
        public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
        {
            return targetTypes.Select(static _ => Binding.DoNothing).ToArray();
        }
    }
}
