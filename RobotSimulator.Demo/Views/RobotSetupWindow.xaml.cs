using System.Windows;
using Microsoft.Win32;
using RobotSimulator.ViewModels;

namespace RobotSimulator.Views;

/// <summary>开发用配置页视图；仅负责窗口尺寸适配、滚动焦点同步和对话框呈现。</summary>
public partial class RobotSetupWindow : Window
{
    /// <summary>初始化向导窗口，连接纯界面对话框提示并在切步/切轴时同步滚动条与焦点。</summary>
    public RobotSetupWindow()
    {
        InitializeComponent();
        MinWidth = Math.Min(MinWidth, SystemParameters.WorkArea.Width);
        MinHeight = Math.Min(MinHeight, SystemParameters.WorkArea.Height);
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);

        var viewModel = new RobotSetupViewModel
        {
            PickDirectoryRequested = () =>
            {
                var picker = new OpenFolderDialog { Title = "选择含基座及 J1～J6 的机器人 STEP 源目录", Multiselect = false };
                return picker.ShowDialog(this) == true ? picker.FolderName : null;
            },
            ConfirmRequested = (message, title) =>
                System.Windows.MessageBox.Show(this, message, title, MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes,
            ErrorOccurred = (message, title) =>
                System.Windows.MessageBox.Show(this, message, title, MessageBoxButton.OK, MessageBoxImage.Error)
        };
        DataContext = viewModel;
        viewModel.PropertyChanged += (_, e) =>
        {
            if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName is nameof(viewModel.StepIndex) or nameof(viewModel.SelectedJoint))
            {
                SourceGuideScroll.ScrollToTop();
                ParameterScroll.ScrollToTop();
            }
            if (e.PropertyName == nameof(viewModel.ValidationMessage)
                && !string.IsNullOrEmpty(viewModel.ValidationMessage)) ValidationSummary.Focus();
        };
    }
}
