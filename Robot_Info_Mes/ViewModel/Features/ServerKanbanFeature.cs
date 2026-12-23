using System.Windows.Input;
using static Roboto_Socket_Library.Model.Roboto_Socket_Model;
using Application = System.Windows.Application;
using ListBox = System.Windows.Controls.ListBox;

namespace Robot_Info_Mes.ViewModel;

/// <summary>Server 看板汇总端监听、多设备快照合并、在线排前排序、离线判定与整页轮播功能对象。</summary>
public sealed partial class ServerKanbanFeature : ObservableObject
{
    private readonly File_Int_Model _configuration;
    private readonly Socket_Robot_Info_Parameters_Model _socketParameters;
    private readonly MonitorFeature _monitor;
    private readonly Action<string, Socket?> _connectLogHandler;
    private readonly DispatcherTimer _healthTimer = new();
    private readonly DispatcherTimer _saveTimer = new(DispatcherPriority.Normal, Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher);
    private DispatcherTimer? _scrollTimer;
    private ICommand? _autoScrollCommand;

    /// <summary>初始化看板功能对象及其列表自动滚动命令。</summary>
    public ServerKanbanFeature(File_Int_Model configuration, Socket_Robot_Info_Parameters_Model socketParameters, MonitorFeature monitor, Action<string, Socket?> connectLogHandler)
        => (_configuration, _socketParameters, _monitor, _connectLogHandler) = (configuration, socketParameters, monitor, connectLogHandler);

    /// <summary>Server 端所有设备的月度汇总快照。</summary>
    [ObservableProperty] public partial Mes_Server_Info_Data BoardData { get; private set; } = new();
    /// <summary>Server 列表当前选中的设备项。</summary>
    [ObservableProperty] public partial Mes_Server_Info_List_Model SelectedBoard { get; set; } = new();
    /// <summary>Server 总设备列表自动滚动时的当前零基索引。</summary>
    [ObservableProperty] public partial int CurrentScrollIndex { get; set; }
    /// <summary>在 Server 设备列表加载后启动整页自动滚动的命令。</summary>
    public ICommand StartAutoScrollCommand => _autoScrollCommand ??= new RelayCommand<RoutedEventArgs>(StartAutoScroll);

    /// <summary>启动看板角色：开启端口监听、恢复月度汇总、启动离线健康检查与图表轮播。</summary>
    public void Start()
    {
        _configuration.Mes_Run_Parameters.Socket_Robot_Model = Socket_Robot_Protocols_Enum.KUKA;
        SocketListenerUtility.StartListeners(_socketParameters, _configuration.Mes_Run_Parameters.Sever_Mes_Info_Port, "看板", Socket_Robot_Protocols_Enum.KUKA, _connectLogHandler, _monitor.AddLog, l =>
        {
            l.Mes_Server_Info_Data_Delegate = ReceiveBoardSnapshot;
            l.Socket_ErrorInfo_delegate = HandleConnectionError;
        });
        BoardData = File_Xml_Model.Read_Xml_File_Or_Default<Mes_Server_Info_Data>(_monitor.LogXmlRecovery);
        RemoveDuplicateBoards();
        foreach (Mes_Server_Info_List_Model item in BoardData.Mes_Server_Model_List)
        {
            item.Work_Factor_Seried.Mes_Date_Int();
            item.Work_Factor_Seried.KanBan_List_Cycle_View_Time = _configuration.Mes_Run_Parameters.KanBan_List_Cycle_View_Time;
            item.Work_Factor_Seried.Mes_Data_View_Int();
        }
        _saveTimer.Interval = TimeSpan.FromSeconds(_configuration.Mes_Run_Parameters.File_Save_Cycle_Time);
        _saveTimer.Tick += OnSaveTimerTick;
        _saveTimer.Start();
        _healthTimer.Interval = TimeSpan.FromSeconds(1);
        _healthTimer.Tick += (_, _) => UpdateOfflineBoards(DateTime.Now);
        _healthTimer.Start();
    }

    /// <summary>停止看板保存、健康检查及列表自动滚动定时器。</summary>
    public void Stop()
    {
        _saveTimer.Stop();
        _healthTimer.Stop();
        _scrollTimer?.Stop();
    }

    /// <summary>接收一个 Client 的完整 MES 快照，按工艺更新设备卡片并将在线设备排前。</summary>
    public Mes_Server_Info_Data_Send ReceiveBoardSnapshot(Mes_Server_Info_Data_Receive receive, Socket? socket)
    {
        Dispatcher dispatcher = SocketListenerUtility.AppDispatcher ?? throw new InvalidOperationException("看板调度器已关闭。");
        DateTime receivedAt = DateTime.Now;
        var endpoint = socket?.RemoteEndPoint as IPEndPoint;
        dispatcher.Invoke(() =>
        {
            if (SocketListenerUtility.IsClosedSocket(socket)) throw new ObjectDisposedException(nameof(socket));
            var items = BoardData.Mes_Server_Model_List;
            Robot_Process_Int_Enum process = receive.Robot_Mes_Info_Data.Robot_Process_Int;
            Mes_Server_Info_List_Model? item = items.FirstOrDefault(b => b.Mes_Robot_Info_Model_Data.Robot_Info_Data.Robot_Process_Int == process);
            bool isNew = item is null;
            item ??= new Mes_Server_Info_List_Model();
            ApplySnapshot(item, receive, endpoint, receivedAt);
            if (isNew)
            {
                item.Work_Factor_Seried.KanBan_List_Cycle_View_Time = _configuration.Mes_Run_Parameters.KanBan_List_Cycle_View_Time;
                item.Work_Factor_Seried.Mes_Data_View_Int();
                items.Add(item);
            }
            MoveOnlineBoardsToFront();
        });
        return new Mes_Server_Info_Data_Send();
    }

    /// <summary>同一工艺保留最近更新的设备卡片。</summary>
    internal void RemoveDuplicateBoards()
    {
        var items = BoardData.Mes_Server_Model_List;
        foreach (var group in items.GroupBy(i => i.Mes_Robot_Info_Model_Data.Robot_Info_Data.Robot_Process_Int).ToArray())
        {
            Mes_Server_Info_List_Model newest = group.OrderByDescending(i => i.Mes_Robot_Info_Model_Data.File_Update_Time).First();
            foreach (Mes_Server_Info_List_Model dup in group.Where(i => !ReferenceEquals(i, newest)))
            {
                dup.Mes_Robot_Info_Model_Data.Robot_Offline_Time.Stop();
                items.Remove(dup);
            }
        }
    }

    /// <summary>在 UI 线程检查离线宽限时间并重排状态变化后的看板。</summary>
    internal void UpdateOfflineBoards(DateTime now, IPEndPoint? endpoint = null)
    {
        double cycle = _configuration.Mes_Run_Parameters.Sever_Cycle_Update_Time;
        double timeoutSeconds = double.IsFinite(cycle) && cycle > 0 ? Math.Max(15, cycle * 3) : 15;
        bool changed = false;
        foreach (Mes_Server_Info_List_Model item in BoardData.Mes_Server_Model_List)
        {
            if (endpoint is not null && !endpoint.Equals(item.Connetc_Mes_IP)) continue;
            Mes_Robot_Info_Model robot = item.Mes_Robot_Info_Model_Data;
            if (robot.Socket_Robot_Connect_State == Socket_Robot_Connect_State_Enum.Connected && (now - robot.Socket_Last_Update_Time).TotalSeconds > timeoutSeconds)
            {
                robot.Socket_Robot_Connect_State = Socket_Robot_Connect_State_Enum.Disconnected;
                changed = true;
            }
        }
        if (changed) MoveOnlineBoardsToFront();
    }

    /// <summary>Server 端连接错误回调。</summary>
    public void HandleConnectionError(string log, Socket? socket)
    {
        IPEndPoint? ep = null;
        try { ep = socket?.RemoteEndPoint as IPEndPoint; } catch { }
        if (ep is not null) SocketListenerUtility.InvokeOnUi(() => UpdateOfflineBoards(DateTime.Now, ep));
        _monitor.AddLog(log);
    }

    /// <summary>在看板 ListBox 装载完成后启动定时滚动展示。</summary>
    private void StartAutoScroll(RoutedEventArgs? args)
    {
        if (args?.Source is not ListBox listBox) return;
        try
        {
            var items = BoardData.Mes_Server_Model_List;
            if (items.Count > 0)
            {
                CurrentScrollIndex = Math.Clamp(CurrentScrollIndex, 0, items.Count - 1);
                listBox.ScrollIntoView(items[CurrentScrollIndex]);
                listBox.SelectedIndex = CurrentScrollIndex;
            }
            _scrollTimer?.Stop();
            _scrollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(Math.Max(1.0, _configuration.Mes_Run_Parameters.KanBan_ALLList_Cycle_View_Time)) };
            _scrollTimer.Tick += (_, _) =>
            {
                if (BoardData.Mes_Server_Model_List.Count == 0) return;
                CurrentScrollIndex = CurrentScrollIndex + 1 >= BoardData.Mes_Server_Model_List.Count ? 0 : CurrentScrollIndex + 1;
                listBox.ScrollIntoView(BoardData.Mes_Server_Model_List[CurrentScrollIndex]);
                listBox.SelectedIndex = CurrentScrollIndex;
            };
            _scrollTimer.Start();
        }
        catch (Exception ex) { _monitor.AddLog(ex.Message); }
    }

    /// <summary>按配置周期检查月切并原子保存多设备总快照。</summary>
    private void OnSaveTimerTick(object? sender, EventArgs e)
    {
        try
        {
            DateTime now = DateTime.Now;
            if (BoardData.File_Update_Time.Year != now.Year || BoardData.File_Update_Time.Month != now.Month)
                foreach (Mes_Server_Info_List_Model item in BoardData.Mes_Server_Model_List)
                    lock (item.Work_Factor_Seried.Sync)
                    {
                        item.Work_Factor_Seried.Mes_Date_Int();
                        item.Work_Factor_Seried.Mes_Data_Clear();
                    }
            BoardData.File_Update_Time = now;
            File_Xml_Model.Save_Xml(BoardData);
            _monitor.AddLog($"信息文件定时已到：{_configuration.Mes_Run_Parameters.File_Save_Cycle_Time}s，进行文件保存！");
        }
        catch (Exception ex) { _monitor.AddLog("看板信息文件定时保存失败！原因：" + ex.Message); }
    }

    /// <summary>将在线设备卡片顺移至列表前部并保持相对顺序。</summary>
    private void MoveOnlineBoardsToFront()
    {
        var items = BoardData.Mes_Server_Model_List;
        int onlineIdx = 0;
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i].Mes_Robot_Info_Model_Data.Socket_Robot_Connect_State != Socket_Robot_Connect_State_Enum.Connected) continue;
            if (i != onlineIdx) items.Move(i, onlineIdx);
            onlineIdx++;
        }
    }

    /// <summary>将单个 Client 上报快照写入对应的 Server 设备卡片并重接图表绑定。</summary>
    private static void ApplySnapshot(Mes_Server_Info_List_Model server, Mes_Server_Info_Data_Receive receive, IPEndPoint? endpoint, DateTime receivedAt)
    {
        lock (server.Work_Factor_Seried.Sync)
        {
            server.Connetc_Mes_IP = endpoint;
            Mes_Robot_Info_Model r = server.Mes_Robot_Info_Model_Data;
            Mes_Server_Date_Model sd = receive.Mes_Server_Date;
            Work_Factor_Seried_Model w = server.Work_Factor_Seried;
            DateTime prev = r.Socket_Last_Update_Time;
            r.Socket_Cycle_Time = r.Socket_Robot_Connect_State == Socket_Robot_Connect_State_Enum.Connected && prev != default && receivedAt >= prev ? receivedAt - prev : TimeSpan.Zero;
            r.Socket_Last_Update_Time = r.File_Update_Time = receivedAt;
            r.Robot_Info_Data.CopyFrom(receive.Robot_Mes_Info_Data);
            r.Robot_Work_AB_Cycle.Timer_UI = sd.Robot_Work_AB_Cycle;
            r.Robot_Work_CD_Cycle.Timer_UI = sd.Robot_Work_CD_Cycle;
            r.Robot_Work_ABCD_Number = sd.Robot_Work_ABCD_Number;
            r.Work_Number_Pallets = sd.Work_Number_Pallets;
            r.Robot_Work_ABCD_Cycle_Mean = sd.Robot_Work_ABCD_Cycle_Mean;
            r.Robot_Time_Outside.Timer_UI = sd.Robot_Time_Outside;
            r.Robot_Robot_Time_Outside_List_Mean = sd.Robot_Robot_Time_Outside_List_Mean;
            r.Robot_Work_Time.Timer_UI = sd.Robot_Work_Time;
            r.Robot_Debug_Time.Timer_UI = sd.Robot_Debug_Time;
            r.Robot_Error_Time.Timer_UI = sd.Robot_Error_Time;
            r.Robot_Run_Time.Timer_UI = sd.Robot_Run_Time;
            r.Robot_Work_All_Time.Timer_UI = sd.Robot_Work_All_Time;
            r.Robot_Debug_All_Time.Timer_UI = sd.Robot_Debug_All_Time;
            r.Robot_Error_All_Time.Timer_UI = sd.Robot_Error_All_Time;
            r.Robot_Run_All_Time.Timer_UI = sd.Robot_Run_All_Time;
            r.Robot_Work_ABCD_Cycle_List = sd.Robot_Work_ABCD_Cycle_List;
            r.Robot_Robot_Time_Outside_List = sd.Robot_Robot_Time_Outside_List;
            w.Work_Cycle_Load_Factor.Value = sd.Work_Cycle_Load_Factor;
            w.Work_Availability_Factor.Value = sd.Work_Availability_Factor;
            w.Work_Performance_Factor.Value = sd.Work_Performance_Factor;
            w.Robot_Work_ABCD_Number_List = sd.Robot_Work_ABCD_Number_List;
            w.Work_Availability_Factor_List = sd.Work_Availability_Factor_List;
            w.Work_Performance_Factor_List = sd.Work_Performance_Factor_List;
            w.Robot_Work_Time_List = sd.Robot_Work_Time_List;
            w.Robot_Work_ABCD_Cycle_Mean_List = sd.Robot_Work_ABCD_Cycle_Mean_List;
            w.Robot_Work_ABCD_Cycle_List = sd.Robot_Work_ABCD_Cycle_List;
            w.Robot_Robot_Time_Outside_List = sd.Robot_Robot_Time_Outside_List;
            w.Mes_Data_View_Max_Add(receive);
            w.RebindSeriesValues();
            w.SetTimeOutsideMean(sd.Robot_Robot_Time_Outside_List_Mean);
            r.Socket_Robot_Connect_State = Socket_Robot_Connect_State_Enum.Connected;
        }
    }
}
