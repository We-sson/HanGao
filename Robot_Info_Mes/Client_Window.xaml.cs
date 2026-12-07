using System.Windows;

namespace Robot_Info_Mes
{
    /// <summary>采集端主窗口；加载、菜单弹层协调、关节推送与关闭释放全部由绑定与 ViewModel 承载，代码后置保持纯净。</summary>
    public partial class Client_Window : Window
    {
        /// <summary>初始化客户端页面及其资源、绑定和行为触发器。</summary>
        public Client_Window()
        {
            InitializeComponent();
        }
    }
}
