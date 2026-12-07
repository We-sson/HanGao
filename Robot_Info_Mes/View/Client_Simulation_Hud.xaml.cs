using System.Windows.Controls;

namespace Robot_Info_Mes.View
{
    /// <summary>三维仿真视口左上（设备信息）与右上（生产数量/节拍）悬浮 HUD 视图；交互与视口穿透保护全部由绑定与附加属性承载。</summary>
    public partial class Client_Simulation_Hud : UserControl
    {
        /// <summary>初始化仿真视口内悬浮 HUD 控件。</summary>
        public Client_Simulation_Hud()
        {
            InitializeComponent();
        }
    }
}
