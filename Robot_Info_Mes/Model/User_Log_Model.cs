using System.Windows.Input;

namespace Robot_Info_Mes.Model;

/// <summary>维护界面运行日志缓冲区、递增序号与 ScrollViewer 自动滚底行为。</summary>
public partial class User_Log_Models : ObservableObject
{
    private double _lastExtentHeight;
    private ICommand? _updateLogCommand;

    /// <summary>文本变化时检查高度并滚动日志视口到底部。</summary>
    public ICommand Update_Log_Comm => _updateLogCommand ??= new RelayCommand<ScrollViewer>(sm =>
    {
        if (sm is null || sm.ExtentHeight == _lastExtentHeight)
            return;
        _lastExtentHeight = sm.ExtentHeight;
        sm.ScrollToEnd();
    });

    /// <summary>当前日志累计条数序号。</summary>
    [ObservableProperty] public partial int User_Log_Number { get; set; }

    /// <summary>日志正文缓冲区；写入消息自动附加序号与时间戳并在满 500 条时轮转。</summary>
    public string User_Log
    {
        get;
        set
        {
            if (User_Log_Number >= 500)
            {
                field = string.Empty;
                User_Log_Number = 0;
            }
            SetProperty(ref field, $"{field}{User_Log_Number:D3} | {DateTime.Now.ToLongTimeString()}——{value}\n");
            User_Log_Number++;
        }
    } = "系统初始化完成！\n";
}
