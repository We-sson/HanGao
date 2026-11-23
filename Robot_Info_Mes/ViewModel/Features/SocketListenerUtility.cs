using Roboto_Socket_Library;
using Roboto_Socket_Library.Model;
using System.Collections.ObjectModel;
using System.Net.Sockets;
using System.Windows.Threading;
using static Roboto_Socket_Library.Model.Roboto_Socket_Model;
using Application = System.Windows.Application;

namespace Robot_Info_Mes.ViewModel
{
    /// <summary>提供 Socket 监听器构建、超时折算及 UI 调度等基础设施辅助方法。</summary>
    internal static class SocketListenerUtility
    {
        /// <summary>获取 WPF 应用级调度器；退出阶段或尚未初始化时返回 null。</summary>
        internal static Dispatcher? AppDispatcher
        {
            get
            {
                Application? app = Application.Current;
                if (app is null || app.Dispatcher.HasShutdownStarted)
                {
                    return null;
                }

                return app.Dispatcher;
            }
        }

        /// <summary>将动作安全调度到应用 UI 线程执行；退出阶段 Dispatcher 不可用时安全忽略。</summary>
        internal static void InvokeOnUi(Action action)
        {
            Dispatcher? dispatcher = AppDispatcher;
            if (dispatcher is null)
            {
                return;
            }

            if (dispatcher.CheckAccess())
            {
                action();
            }
            else
            {
                dispatcher.BeginInvoke(action);
            }
        }

        /// <summary>停止或重启监听后判断连接句柄是否已关闭，避免在途旧回调改写业务状态。</summary>
        internal static bool IsClosedSocket(Socket? socket)
        {
            try { return socket?.SafeHandle.IsClosed ?? false; }
            catch (ObjectDisposedException) { return true; }
        }

        /// <summary>将配置中的秒数安全折算为毫秒，非正数或非有限值时退回默认值。</summary>
        internal static int SecondsToMilliseconds(double seconds, int fallbackMilliseconds)
        {
            if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds <= 0)
            {
                return fallbackMilliseconds;
            }

            return (int)Math.Clamp(seconds * 1000, 100, int.MaxValue);
        }

        /// <summary>逐本机 IPv4 地址建立并启动流式切帧监听器。</summary>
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
            {
                return;
            }

            parameters.Local_IP_UI = new ObservableCollection<string>(addresses);
            bool anyStarted = false;
            foreach (var address in parameters.Local_IP_UI)
            {
                // 统一启用按厂商协议的流式切帧（KUKA 按 XML、ABB 按总长度前缀、FANUC/川崎按分号），避免拆包/粘包断线。
                Socket_Receive listener = new()
                {
                    Socket_Robot = protocol,
                    UseFramedReceive = true,
                    Socket_ConnectInfo_delegate = (message, socket) => connectLog(message, socket),
                };
                configure(listener);
                listener.Server_Strat(address, port);
                parameters.Receive_List.Add(listener);

                if (listener.ServerStarted)
                {
                    anyStarted = true;
                }
                else
                {
                    addLog($"开启{name}监听失败（{address}:{port}）：{listener.ServerStartError}");
                }
            }

            parameters.Sever_IsRuning = anyStarted;
        }
    }
}
