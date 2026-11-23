using System.ComponentModel;
using System.Windows.Input;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Robot_Info_Mes.Model;
using Roboto_Socket_Library;
using Roboto_Socket_Library.Model;
using static Roboto_Socket_Library.Model.Roboto_Socket_Model;

namespace Robot_Info_Mes.ViewModel
{
    /// <summary>通用只读文本监视弹层面板的视图模型，供通信接收、发送与运行日志共用。</summary>
    public sealed class TextMonitorPanel : ObservableObject
    {
        private readonly Func<string> _getText;
        private INotifyPropertyChanged? _source;
        private string? _sourcePropertyName;
        private string _contentText = string.Empty;

        /// <summary>创建文本监视面板视图模型并连接可选的属性变更监听源。</summary>
        public TextMonitorPanel(
            string statusText,
            Func<string> getText,
            object? source = null,
            string? sourcePropertyName = null,
            ICommand? autoScrollCommand = null)
        {
            StatusText = statusText;
            _getText = getText;
            AutoScrollCommand = autoScrollCommand;

            _source = source as INotifyPropertyChanged;
            _sourcePropertyName = sourcePropertyName;
            if (_source is not null)
            {
                _source.PropertyChanged += HandleSourcePropertyChanged;
            }

            Refresh();
        }

        /// <summary>弹层顶部状态栏显示文本。</summary>
        public string StatusText { get; }

        /// <summary>只读文本框绑定显示的正文内容。</summary>
        public string ContentText
        {
            get => _contentText;
            private set => SetProperty(ref _contentText, value);
        }

        /// <summary>文本追加后驱动内部 ScrollViewer 自动跟随到底部的可选命令。</summary>
        public ICommand? AutoScrollCommand { get; }

        /// <summary>主动拉取底层缓冲区文本并在内容变化时通知界面更新。</summary>
        public void Refresh() => ContentText = _getText();

        /// <summary>源文本缓冲区属性更新时同步刷新本面板正文。</summary>
        private void HandleSourcePropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (string.IsNullOrEmpty(e.PropertyName)
                || string.IsNullOrEmpty(_sourcePropertyName)
                || e.PropertyName == _sourcePropertyName)
            {
                Refresh();
            }
        }
    }

    /// <summary>通信报文监视、Xml 恢复记录与全局运行日志聚合功能对象。</summary>
    public sealed class MonitorFeature : ObservableObject
    {
        private readonly object _userLogLock = new();
        private readonly Func<Socket_Robot_Protocols_Enum> _protocolAccessor;
        private readonly MonitorUpdateChannel _receiveChannel;
        private readonly MonitorUpdateChannel _sendChannel;

        /// <summary>初始化日志模型以及接收/发送/日志三个只读监视面板。</summary>
        public MonitorFeature(
            Socket_Robot_Info_Parameters_Model robotSocketParameters,
            Func<Socket_Robot_Protocols_Enum> protocolAccessor)
        {
            _protocolAccessor = protocolAccessor;

            Receive = new TextMonitorPanel(
                "只读模式",
                () => robotSocketParameters.Receive_information.Data_Converts_Str,
                robotSocketParameters.Receive_information,
                nameof(Socket_Data_Converts.Data_Converts_Str));
            Send = new TextMonitorPanel(
                "只读模式",
                () => robotSocketParameters.Send_information.Data_Converts_Str,
                robotSocketParameters.Send_information,
                nameof(Socket_Data_Converts.Data_Converts_Str));
            Log = new TextMonitorPanel(
                "记录持续更新",
                () => UserLog.User_Log,
                UserLog,
                nameof(User_Log_Models.User_Log),
                UserLog.Update_Log_Comm);

            _receiveChannel = new MonitorUpdateChannel(
                () => robotSocketParameters.Receive_information,
                _protocolAccessor,
                Receive.Refresh);
            _sendChannel = new MonitorUpdateChannel(
                () => robotSocketParameters.Send_information,
                _protocolAccessor,
                Send.Refresh);
        }

        /// <summary>全局应用级日志缓冲区模型。</summary>
        public User_Log_Models UserLog { get; } = new();

        /// <summary>通信接收原始报文监视面板。</summary>
        public TextMonitorPanel Receive { get; }

        /// <summary>通信发送原始报文监视面板。</summary>
        public TextMonitorPanel Send { get; }

        /// <summary>系统运行日志监视面板。</summary>
        public TextMonitorPanel Log { get; }

        /// <summary>从任意线程安全追加全局日志；关闭阶段 Dispatcher 不可用时安全忽略。</summary>
        public void AddLog(string log)
        {
            try
            {
                SocketListenerUtility.InvokeOnUi(() =>
                {
                    lock (_userLogLock)
                    {
                        UserLog.User_Log = log;
                        Log.Refresh();
                    }
                });
            }
            catch (Exception)
            {
                // 应用关闭期间 Dispatcher 可能已不可用；日志失败不能反过来中断退出或通信清理。
            }
        }

        /// <summary>将 XML 文件损坏恢复信息写入运行日志。</summary>
        public void LogXmlRecovery(string message) => AddLog(message);

        /// <summary>以最低空闲优先级合并接收报文格式化，不阻塞机器人采集线程。</summary>
        public void QueueReceive(byte[] rawData) => _receiveChannel.Enqueue(rawData);

        /// <summary>以最低空闲优先级合并发送报文格式化，只保留最新一帧原始字节。</summary>
        public void QueueSend(byte[] rawData) => _sendChannel.Enqueue(rawData);

        /// <summary>按 DispatcherPriority.ContextIdle 合并高频 Socket 原始帧的监视文本格式化。</summary>
        private sealed class MonitorUpdateChannel(
            Func<Socket_Data_Converts> targetAccessor,
            Func<Socket_Robot_Protocols_Enum> protocolAccessor,
            Action afterFlush)
        {
            private byte[]? _pendingBytes;
            private int _queued;

            /// <summary>暂存最新原始报文字节并在未排队时按低优先级调度 UI 刷新。</summary>
            public void Enqueue(byte[] rawData)
            {
                Volatile.Write(ref _pendingBytes, rawData);
                if (Interlocked.Exchange(ref _queued, 1) != 0)
                {
                    return;
                }

                Dispatcher? dispatcher = SocketListenerUtility.AppDispatcher;
                if (dispatcher is null || dispatcher.CheckAccess())
                {
                    Flush();
                    return;
                }

                dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(Flush));
            }

            /// <summary>消费最近一帧原始字节并格式化写入监视缓冲区。</summary>
            private void Flush()
            {
                Interlocked.Exchange(ref _queued, 0);
                byte[]? latest = Interlocked.Exchange(ref _pendingBytes, null);
                if (latest is not null)
                {
                    targetAccessor().Data_Converts_Str_Method(latest, protocolAccessor());
                    afterFlush();
                }
            }
        }
    }
}
