using TextBox = System.Windows.Controls.TextBox;
using UserControl = System.Windows.Controls.UserControl;

namespace Robot_Info_Mes.View;

/// <summary>无外观用户控件基类：在构造阶段完成初始化以触发应用级隐式样式解析。</summary>
public abstract class LooklessUserControl : UserControl
{
    /// <summary>触发初始化完成通知，使纯代码构造的控件立即解析应用资源字典样式。</summary>
    protected LooklessUserControl()
    {
        BeginInit();
        EndInit();
    }
}

/// <summary>设备 OEE 看板主视图；组合顶部实时汇总与底部月度趋势。</summary>
public class OEE_UI : LooklessUserControl
{
    /// <summary>绑定默认隐式样式键。</summary>
    static OEE_UI() => DefaultStyleKeyProperty.OverrideMetadata(typeof(OEE_UI), new FrameworkPropertyMetadata(typeof(OEE_UI)));
}

/// <summary>参数弹层滑块表单行视图；状态与交互由 <see cref="SliderSettingField"/> 提供。</summary>
public class Slider_Field_Row : LooklessUserControl
{
    /// <summary>绑定默认隐式样式键。</summary>
    static Slider_Field_Row() => DefaultStyleKeyProperty.OverrideMetadata(typeof(Slider_Field_Row), new FrameworkPropertyMetadata(typeof(Slider_Field_Row)));
}

/// <summary>参数弹层开关表单行视图；状态与交互由 <see cref="ToggleSettingField"/> 提供。</summary>
public class Toggle_Field_Row : LooklessUserControl
{
    /// <summary>绑定默认隐式样式键。</summary>
    static Toggle_Field_Row() => DefaultStyleKeyProperty.OverrideMetadata(typeof(Toggle_Field_Row), new FrameworkPropertyMetadata(typeof(Toggle_Field_Row)));
}

/// <summary>工艺设置弹层视图；绑定 <see cref="ProcessSettingsFeature"/>。</summary>
public class Client_Process_Settings_View : LooklessUserControl
{
    /// <summary>绑定默认隐式样式键。</summary>
    static Client_Process_Settings_View() => DefaultStyleKeyProperty.OverrideMetadata(typeof(Client_Process_Settings_View), new FrameworkPropertyMetadata(typeof(Client_Process_Settings_View)));
}

/// <summary>通用只读文本监视弹层视图；自动在文本变化时将滚动条定位到末尾。</summary>
public class Client_Text_Monitor_View : LooklessUserControl
{
    private TextBox? _textBox;
    private ScrollViewer? _scrollViewer;

    /// <summary>绑定默认隐式样式键。</summary>
    static Client_Text_Monitor_View() => DefaultStyleKeyProperty.OverrideMetadata(typeof(Client_Text_Monitor_View), new FrameworkPropertyMetadata(typeof(Client_Text_Monitor_View)));

    /// <summary>挂接模板中的滚动容器与只读文本框，并在文本更新时触发自动滚动。</summary>
    public override void OnApplyTemplate()
    {
        if (_textBox is { } oldTextBox) oldTextBox.TextChanged -= OnTextChanged;
        base.OnApplyTemplate();
        _scrollViewer = GetTemplateChild("PART_ScrollViewer") as ScrollViewer;
        _textBox = GetTemplateChild("PART_TextBox") as TextBox;
        if (_textBox is { } newTextBox) newTextBox.TextChanged += OnTextChanged;
    }

    /// <summary>通知绑定的监视面板模型将滚动区域滚动至底部。</summary>
    private void OnTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_scrollViewer is not null && DataContext is TextMonitorPanel panel) panel.AutoScrollCommand?.Execute(_scrollViewer);
    }
}
