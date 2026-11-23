using CommunityToolkit.Mvvm.Input;
using PropertyChanged;
using System;
using System.Windows.Controls;
using System.Windows.Input;

namespace Robot_Info_Mes.Model
{
    /// <summary>
    /// 维护界面日志缓冲区、递增序号和 ScrollViewer 自动跟随行为。
    /// </summary>
    /// <remarks>
    /// PropertyChanged.Fody 会为可写属性织入变更通知，使追加日志后 XAML 能立即刷新。
    /// </remarks>
    [AddINotifyPropertyChangedInterface]
    public class User_Log_Models
    {
        /// <summary>
        /// 创建带默认“系统初始化完成”消息的日志模型。
        /// </summary>
        public User_Log_Models()
        {
        }

        /// <summary>
        /// 记录上一次内容高度，只在高度确实变化时滚动，避免重复布局和无意义跳转。
        /// </summary>
        private double ScrollViewer_Contrn { get; set; } = 0;

        private ICommand? _updateLogCommand;

        /// <summary>
        /// 由日志 ScrollViewer 的文本变化事件调用，尝试把视口跟随到最新一条记录。
        /// </summary>
        public ICommand Update_Log_Comm => _updateLogCommand ??= new RelayCommand<ScrollViewer>(Update_Log);

        /// <summary>
        /// 比较内容高度；新增日志使高度变化时才滚动到底部。
        /// </summary>
        private void Update_Log(ScrollViewer? Sm)
        {
            // 高度未变化或控件尚未绑定时保持当前阅读位置，并避免空引用。
            if (Sm is null || Sm.ExtentHeight == ScrollViewer_Contrn) return;
            ScrollViewer_Contrn = Sm.ExtentHeight;
            Sm.ScrollToEnd();
        }

        /// <summary>
        /// 当前日志序号；在写入新日志后递增，并在达到容量上限后归零。
        /// </summary>
        private int _User_Log_Number = 0;

        /// <summary>
        /// 当前已记录的日志编号；赋值主要用于在测试或特殊场景下手动复位。
        /// </summary>
        public int User_Log_Number
        {
            set => _User_Log_Number = value;
            get => _User_Log_Number;
        }

        // 使用显式 `\n` 与 XAML 文本控件保持一致，不依赖平台行结束符。
        private string _User_Log = "系统初始化完成！\n";

        /// <summary>
        /// 日志显示缓冲区；写入一条消息时自动补充三位序号、当前时间和换行。
        /// </summary>
        public string User_Log
        {
            get => _User_Log;
            set
            {
                // 满 500 条先清空再写入第 501 条。
                if (_User_Log_Number >= 500)
                {
                    _User_Log = string.Empty;
                    _User_Log_Number = 0;
                }
                _User_Log += _User_Log_Number.ToString("D3") + " | " + DateTime.Now.ToLongTimeString().ToString() + "——" + value + "\n";
                _User_Log_Number++;
            }
        }
    }
}
