using UserControl = System.Windows.Controls.UserControl;

namespace RobotSimulator.Views;

/// <summary>右侧运动控制头部：开发向导入口、坐标/焊痕开关、画质档位及相机环绕设置。</summary>
public partial class ViewportControlsHeaderView : UserControl
{
    /// <summary>初始化视口控制头部视图组件。</summary>
    public ViewportControlsHeaderView()
    {
        InitializeComponent();
    }
}
