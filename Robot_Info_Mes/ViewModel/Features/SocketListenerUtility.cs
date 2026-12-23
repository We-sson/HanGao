using static Roboto_Socket_Library.Model.Roboto_Socket_Model;

namespace Robot_Info_Mes.ViewModel;

/// <summary>提供 Socket 监听器构建、超时折算与 UI 安全调度的基础设施工具。</summary>
internal static class SocketListenerUtility
{
    /// <summary>获取应用级 WPF 调度器；退出或未初始化阶段返回 null。</summary>
    internal static Dispatcher? AppDispatcher => Application.Current is { } app && !app.Dispatcher.HasShutdownStarted ? app.Dispatcher : null;

    /// <summary>安全调度动作到应用 UI 线程执行。</summary>
    internal static void InvokeOnUi(Action action)
    {
        if (AppDispatcher is not { } d)
            return;
        if (d.CheckAccess())
            action();
        else
            d.BeginInvoke(action);
    }

    /// <summary>判断 Socket 句柄是否已释放或关闭。</summary>
    internal static bool IsClosedSocket(Socket? socket)
    {
        try { return socket?.SafeHandle.IsClosed ?? false; }
        catch (ObjectDisposedException) { return true; }
    }

    /// <summary>将秒数安全折算为毫秒，无效值返回默认值。</summary>
    internal static int SecondsToMilliseconds(double seconds, int fallbackMs)
        => double.IsFinite(seconds) && seconds > 0 ? (int)Math.Clamp(seconds * 1000, 100, int.MaxValue) : fallbackMs;

    /// <summary>遍历本机 IPv4 地址建立并启动流式切帧 TCP 监听器。</summary>
    internal static void StartListeners(
        Socket_Robot_Info_Parameters_Model parameters,
        string port,
        string name,
        Socket_Robot_Protocols_Enum protocol,
        Action<string, Socket?> connectLog,
        Action<string> addLog,
        Action<Socket_Receive> configure)
    {
        parameters.Server_List_End();
        List<string> addresses = [];
        if (!Socket_Receive.GetLocalIP(ref addresses))
            return;

        parameters.Local_IP_UI = new ObservableCollection<string>(addresses);
        bool anyStarted = false;
        foreach (string address in parameters.Local_IP_UI)
        {
            var listener = new Socket_Receive
            {
                Socket_Robot = protocol,
                UseFramedReceive = true,
                Socket_ConnectInfo_delegate = (msg, s) => connectLog(msg, s),
            };
            configure(listener);
            listener.Server_Strat(address, port);
            parameters.Receive_List.Add(listener);
            if (listener.ServerStarted)
                anyStarted = true;
            else
                addLog($"开启{name}监听失败（{address}:{port}）：{listener.ServerStartError}");
        }
        parameters.Sever_IsRuning = anyStarted;
    }
}
