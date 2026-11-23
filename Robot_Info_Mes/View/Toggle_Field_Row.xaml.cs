using UserControl = System.Windows.Controls.UserControl;

namespace Robot_Info_Mes.View
{
    /// <summary>参数弹层开关表单行视图；全部状态与交互由绑定的 <c>ToggleSettingField</c> 提供。</summary>
    public partial class Toggle_Field_Row : UserControl
    {
        /// <summary>初始化组件；数据上下文由外部条目模板直接传入。</summary>
        public Toggle_Field_Row()
        {
            InitializeComponent();
        }
    }
}
