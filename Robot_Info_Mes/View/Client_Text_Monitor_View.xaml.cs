using UserControl = System.Windows.Controls.UserControl;

namespace Robot_Info_Mes.View
{
    /// <summary>通用只读文本监视弹层视图；统一承载通信接收报文、通信发送报文与运行日志。</summary>
    public partial class Client_Text_Monitor_View : UserControl
    {
        /// <summary>初始化文本监视弹层控件；数据上下文由宿主传入 <c>TextMonitorPanel</c>。</summary>
        public Client_Text_Monitor_View()
        {
            InitializeComponent();
        }
    }
}
