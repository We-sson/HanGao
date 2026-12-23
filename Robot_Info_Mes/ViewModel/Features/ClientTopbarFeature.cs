using System.Runtime.CompilerServices;

namespace Robot_Info_Mes.ViewModel;

/// <summary>客户端顶部单行导航栏可展开的二级设定或监视弹层标识。</summary>
public enum ClientTopbarPopup
{
    /// <summary>通信参数与 Wi-Fi 保活设置弹层。</summary>
    CommunicationSettings,
    /// <summary>Modbus TCP 服务端设置弹层。</summary>
    ModbusSettings,
    /// <summary>工艺节拍与 OEE 目标设置弹层。</summary>
    ProcessSettings,
    /// <summary>三维数字仿真设置弹层。</summary>
    SimulationSettings,
    /// <summary>通信原始接收报文监视弹层。</summary>
    ReceiveMonitor,
    /// <summary>通信原始发送报文监视弹层。</summary>
    SendMonitor,
    /// <summary>系统运行日志监视弹层。</summary>
    LogMonitor,
}

/// <summary>采集端顶部单行菜单与二级弹层状态协调器，统一管理互斥展开与延迟打开。</summary>
public sealed class ClientTopbarFeature : ObservableObject
{
    private string? _openProperty;
    private int _openSequence;

    /// <summary>初始化顶部弹层打开命令。</summary>
    public ClientTopbarFeature() => OpenPopupCommand = new RelayCommand<ClientTopbarPopup>(OpenSecondaryPopup);

    /// <summary>点击顶部下拉菜单项后收起一级菜单并打开对应二级弹层的命令。</summary>
    public IRelayCommand<ClientTopbarPopup> OpenPopupCommand { get; }

    /// <summary>顶部“参数配置”下拉菜单展开状态。</summary>
    public bool IsSettingsMenuOpen { get => GetOpen(); set => SetOpen(value); }

    /// <summary>顶部“运行监视”下拉菜单展开状态。</summary>
    public bool IsMonitorMenuOpen { get => GetOpen(); set => SetOpen(value); }

    /// <summary>顶部右上角 S1 通讯状态明细胶囊弹层展开状态。</summary>
    public bool IsStatusDetailOpen { get => GetOpen(); set => SetOpen(value); }

    /// <summary>通信设置弹层展开状态。</summary>
    public bool IsCommunicationSettingsOpen { get => GetOpen(); set => SetOpen(value); }

    /// <summary>Modbus 服务端设置弹层展开状态。</summary>
    public bool IsModbusSettingsOpen { get => GetOpen(); set => SetOpen(value); }

    /// <summary>工艺设置弹层展开状态。</summary>
    public bool IsProcessSettingsOpen { get => GetOpen(); set => SetOpen(value); }

    /// <summary>仿真设置弹层展开状态。</summary>
    public bool IsSimulationSettingsOpen { get => GetOpen(); set => SetOpen(value); }

    /// <summary>通信接收监视弹层展开状态。</summary>
    public bool IsReceiveMonitorOpen { get => GetOpen(); set => SetOpen(value); }

    /// <summary>通信发送监视弹层展开状态。</summary>
    public bool IsSendMonitorOpen { get => GetOpen(); set => SetOpen(value); }

    /// <summary>运行日志监视弹层展开状态。</summary>
    public bool IsLogMonitorOpen { get => GetOpen(); set => SetOpen(value); }

    /// <summary>判断给定属性名对应的弹层当前是否处于唯一展开态。</summary>
    private bool GetOpen([CallerMemberName] string name = "") => string.Equals(_openProperty, name, StringComparison.Ordinal);

    /// <summary>互斥切换任一顶部菜单或二级弹层的展开状态。</summary>
    private void SetOpen(bool value, [CallerMemberName] string name = "")
    {
        if (value)
        {
            if (string.Equals(_openProperty, name, StringComparison.Ordinal))
                return;
            string? previous = _openProperty;
            _openProperty = name;
            _openSequence++;
            if (previous is not null)
                OnPropertyChanged(previous);
            OnPropertyChanged(name);
        }
        else if (string.Equals(_openProperty, name, StringComparison.Ordinal))
        {
            _openProperty = null;
            OnPropertyChanged(name);
        }
    }

    /// <summary>先收起已有下拉菜单与弹层，待鼠标捕获释放后再展开目标二级弹层。</summary>
    private void OpenSecondaryPopup(ClientTopbarPopup target)
    {
        int sequence = ++_openSequence;
        if (_openProperty is { } prev)
        {
            _openProperty = null;
            OnPropertyChanged(prev);
        }

        void Open()
        {
            if (_openSequence == sequence)
                SetOpen(true, $"Is{target}Open");
        }

        if (SocketListenerUtility.AppDispatcher is { } dispatcher)
            dispatcher.BeginInvoke(DispatcherPriority.Normal, (Action)Open);
        else
            Open();
    }
}
