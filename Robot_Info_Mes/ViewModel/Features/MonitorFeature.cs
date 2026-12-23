using System.Windows.Input;
using static Roboto_Socket_Library.Model.Roboto_Socket_Model;

namespace Robot_Info_Mes.ViewModel;

/// <summary>通用只读文本监视弹层面板的视图模型。</summary>
public sealed partial class TextMonitorPanel : ObservableObject
{
    private readonly Func<string> _getText;
    private readonly string? _sourcePropertyName;

    /// <summary>创建文本监视面板视图模型并连接可选的属性变更监听源。</summary>
    public TextMonitorPanel(string statusText, Func<string> getText, object? source = null, string? sourcePropertyName = null, ICommand? autoScrollCommand = null)
    {
        StatusText = statusText;
        _getText = getText;
        AutoScrollCommand = autoScrollCommand;
        _sourcePropertyName = sourcePropertyName;
        if (source is INotifyPropertyChanged notify)
            notify.PropertyChanged += OnSourcePropertyChanged;
        Refresh();
    }

    /// <summary>弹层顶部状态栏显示文本。</summary>
    public string StatusText { get; }

    /// <summary>只读文本框绑定显示的正文内容。</summary>
    [ObservableProperty] public partial string ContentText { get; private set; } = string.Empty;

    /// <summary>文本追加后驱动 ScrollViewer 自动滚底的可选命令。</summary>
    public ICommand? AutoScrollCommand { get; }

    /// <summary>主动拉取底层缓冲区文本并在变化时通知界面更新。</summary>
    public void Refresh() => ContentText = _getText();

    /// <summary>源文本属性变更时同步刷新面板正文。</summary>
    private void OnSourcePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName) || string.IsNullOrEmpty(_sourcePropertyName) || e.PropertyName == _sourcePropertyName)
            Refresh();
    }
}

/// <summary>通信报文监视、Xml 恢复记录与全局运行日志聚合功能对象。</summary>
public sealed class MonitorFeature : ObservableObject
{
    private readonly object _userLogLock = new();
    private readonly MonitorUpdateChannel _receiveChannel;
    private readonly MonitorUpdateChannel _sendChannel;

    /// <summary>初始化日志模型以及接收/发送/日志三个只读监视面板。</summary>
    public MonitorFeature(Socket_Robot_Info_Parameters_Model robotSocketParameters, Func<Socket_Robot_Protocols_Enum> protocolAccessor)
    {
        Receive = new TextMonitorPanel("只读模式", () => robotSocketParameters.Receive_information.Data_Converts_Str, robotSocketParameters.Receive_information, nameof(Socket_Data_Converts.Data_Converts_Str));
        Send = new TextMonitorPanel("只读模式", () => robotSocketParameters.Send_information.Data_Converts_Str, robotSocketParameters.Send_information, nameof(Socket_Data_Converts.Data_Converts_Str));
        Log = new TextMonitorPanel("记录持续更新", () => UserLog.User_Log, UserLog, nameof(User_Log_Models.User_Log), UserLog.Update_Log_Comm);
        _receiveChannel = new MonitorUpdateChannel(() => robotSocketParameters.Receive_information, protocolAccessor, Receive.Refresh);
        _sendChannel = new MonitorUpdateChannel(() => robotSocketParameters.Send_information, protocolAccessor, Send.Refresh);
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
        catch { }
    }

    /// <summary>将 XML 文件损坏恢复信息写入运行日志。</summary>
    public void LogXmlRecovery(string message) => AddLog(message);

    /// <summary>以最低空闲优先级合并接收报文格式化。</summary>
    public void QueueReceive(byte[] rawData) => _receiveChannel.Enqueue(rawData);

    /// <summary>以最低空闲优先级合并发送报文格式化。</summary>
    public void QueueSend(byte[] rawData) => _sendChannel.Enqueue(rawData);

    /// <summary>按 ContextIdle 合并高频 Socket 原始帧文本格式化的内部通道。</summary>
    private sealed class MonitorUpdateChannel(Func<Socket_Data_Converts> targetAccessor, Func<Socket_Robot_Protocols_Enum> protocolAccessor, Action afterFlush)
    {
        private byte[]? _pendingBytes;
        private int _queued;

        /// <summary>暂存最新原始字节并在未排队时按低优先级调度 UI 刷新。</summary>
        public void Enqueue(byte[] rawData)
        {
            Volatile.Write(ref _pendingBytes, rawData);
            if (Interlocked.Exchange(ref _queued, 1) != 0)
                return;
            Dispatcher? d = SocketListenerUtility.AppDispatcher;
            if (d is null || d.CheckAccess())
                Flush();
            else
                d.BeginInvoke(DispatcherPriority.ContextIdle, new Action(Flush));
        }

        /// <summary>消费最近一帧原始字节并格式化写入监视缓冲区。</summary>
        private void Flush()
        {
            Interlocked.Exchange(ref _queued, 0);
            if (Interlocked.Exchange(ref _pendingBytes, null) is { } latest)
            {
                targetAccessor().Data_Converts_Str_Method(latest, protocolAccessor());
                afterFlush();
            }
        }
    }
}
