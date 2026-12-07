using System.Runtime.CompilerServices;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PropertyChanged;

namespace Robot_Info_Mes.ViewModel
{
    /// <summary>客户端顶部单行导航栏可展开的二级设定或监视弹层标识。</summary>
    public enum ClientTopbarPopup
    {
        CommunicationSettings,
        ModbusSettings,
        ProcessSettings,
        SimulationSettings,
        ReceiveMonitor,
        SendMonitor,
        LogMonitor,
    }

    /// <summary>采集端顶部单行菜单与二级弹层状态协调器，替代窗口代码后置完成互斥切换与延迟打开。</summary>
    [DoNotNotify]
    public sealed class ClientTopbarFeature : ObservableObject
    {
        private bool _isSettingsMenuOpen;
        private bool _isMonitorMenuOpen;
        private bool _isStatusDetailOpen;
        private bool _isCommunicationSettingsOpen;
        private bool _isModbusSettingsOpen;
        private bool _isProcessSettingsOpen;
        private bool _isSimulationSettingsOpen;
        private bool _isReceiveMonitorOpen;
        private bool _isSendMonitorOpen;
        private bool _isLogMonitorOpen;
        private int _openSequence;

        /// <summary>初始化顶部弹层打开命令与互斥状态管理。</summary>
        public ClientTopbarFeature()
        {
            OpenPopupCommand = new RelayCommand<ClientTopbarPopup>(OpenSecondaryPopup);
        }

        /// <summary>点击顶部下拉菜单项后收起一级菜单并打开对应的设置或监视弹层。</summary>
        public IRelayCommand<ClientTopbarPopup> OpenPopupCommand { get; }

        /// <summary>顶部“参数配置”下拉菜单展开状态。</summary>
        public bool IsSettingsMenuOpen
        {
            get => _isSettingsMenuOpen;
            set => SetMenuOpen(ref _isSettingsMenuOpen, value);
        }

        /// <summary>顶部“运行监视”下拉菜单展开状态。</summary>
        public bool IsMonitorMenuOpen
        {
            get => _isMonitorMenuOpen;
            set => SetMenuOpen(ref _isMonitorMenuOpen, value);
        }

        /// <summary>顶部右上角 S1 通讯状态明细胶囊弹层展开状态。</summary>
        public bool IsStatusDetailOpen
        {
            get => _isStatusDetailOpen;
            set => SetMenuOpen(ref _isStatusDetailOpen, value);
        }

        /// <summary>通信设置弹层展开状态。</summary>
        public bool IsCommunicationSettingsOpen
        {
            get => _isCommunicationSettingsOpen;
            set => SetMenuOpen(ref _isCommunicationSettingsOpen, value);
        }

        /// <summary>Modbus 服务端设置弹层展开状态。</summary>
        public bool IsModbusSettingsOpen
        {
            get => _isModbusSettingsOpen;
            set => SetMenuOpen(ref _isModbusSettingsOpen, value);
        }

        /// <summary>工艺设置弹层展开状态。</summary>
        public bool IsProcessSettingsOpen
        {
            get => _isProcessSettingsOpen;
            set => SetMenuOpen(ref _isProcessSettingsOpen, value);
        }

        /// <summary>仿真设置弹层展开状态。</summary>
        public bool IsSimulationSettingsOpen
        {
            get => _isSimulationSettingsOpen;
            set => SetMenuOpen(ref _isSimulationSettingsOpen, value);
        }

        /// <summary>通信接收监视弹层展开状态。</summary>
        public bool IsReceiveMonitorOpen
        {
            get => _isReceiveMonitorOpen;
            set => SetMenuOpen(ref _isReceiveMonitorOpen, value);
        }

        /// <summary>通信发送监视弹层展开状态。</summary>
        public bool IsSendMonitorOpen
        {
            get => _isSendMonitorOpen;
            set => SetMenuOpen(ref _isSendMonitorOpen, value);
        }

        /// <summary>运行日志监视弹层展开状态。</summary>
        public bool IsLogMonitorOpen
        {
            get => _isLogMonitorOpen;
            set => SetMenuOpen(ref _isLogMonitorOpen, value);
        }

        /// <summary>在任一弹层打开时保证其余全部顶部下拉、状态卡片与二级弹层处于收起状态。</summary>
        private void SetMenuOpen(ref bool storage, bool value, [CallerMemberName] string? propertyName = null)
        {
            if (!SetProperty(ref storage, value, propertyName)) return;
            if (value)
            {
                _openSequence++;
                CloseAllExcept(propertyName);
            }
        }

        /// <summary>先收起一级下拉菜单与已有弹层，待鼠标事件释放捕获后再打开目标二级弹层。</summary>
        private void OpenSecondaryPopup(ClientTopbarPopup target)
        {
            int sequence = ++_openSequence;
            CloseAllExcept(activePropertyName: null);

            Action open = () =>
            {
                if (_openSequence == sequence)
                {
                    SetSecondaryPopupOpen(target, true);
                }
            };

            if (SocketListenerUtility.AppDispatcher is { } dispatcher)
            {
                dispatcher.BeginInvoke(DispatcherPriority.Normal, open);
            }
            else
            {
                open();
            }
        }

        /// <summary>关闭除指定属性以外的全部顶部菜单与二级弹层。</summary>
        private void CloseAllExcept(string? activePropertyName)
        {
            if (activePropertyName != nameof(IsSettingsMenuOpen)) SetProperty(ref _isSettingsMenuOpen, false, nameof(IsSettingsMenuOpen));
            if (activePropertyName != nameof(IsMonitorMenuOpen)) SetProperty(ref _isMonitorMenuOpen, false, nameof(IsMonitorMenuOpen));
            if (activePropertyName != nameof(IsStatusDetailOpen)) SetProperty(ref _isStatusDetailOpen, false, nameof(IsStatusDetailOpen));
            if (activePropertyName != nameof(IsCommunicationSettingsOpen)) SetProperty(ref _isCommunicationSettingsOpen, false, nameof(IsCommunicationSettingsOpen));
            if (activePropertyName != nameof(IsModbusSettingsOpen)) SetProperty(ref _isModbusSettingsOpen, false, nameof(IsModbusSettingsOpen));
            if (activePropertyName != nameof(IsProcessSettingsOpen)) SetProperty(ref _isProcessSettingsOpen, false, nameof(IsProcessSettingsOpen));
            if (activePropertyName != nameof(IsSimulationSettingsOpen)) SetProperty(ref _isSimulationSettingsOpen, false, nameof(IsSimulationSettingsOpen));
            if (activePropertyName != nameof(IsReceiveMonitorOpen)) SetProperty(ref _isReceiveMonitorOpen, false, nameof(IsReceiveMonitorOpen));
            if (activePropertyName != nameof(IsSendMonitorOpen)) SetProperty(ref _isSendMonitorOpen, false, nameof(IsSendMonitorOpen));
            if (activePropertyName != nameof(IsLogMonitorOpen)) SetProperty(ref _isLogMonitorOpen, false, nameof(IsLogMonitorOpen));
        }

        /// <summary>按枚举标识更新对应的二级弹层展开状态。</summary>
        private void SetSecondaryPopupOpen(ClientTopbarPopup target, bool isOpen)
        {
            switch (target)
            {
                case ClientTopbarPopup.CommunicationSettings:
                    IsCommunicationSettingsOpen = isOpen;
                    break;
                case ClientTopbarPopup.ModbusSettings:
                    IsModbusSettingsOpen = isOpen;
                    break;
                case ClientTopbarPopup.ProcessSettings:
                    IsProcessSettingsOpen = isOpen;
                    break;
                case ClientTopbarPopup.SimulationSettings:
                    IsSimulationSettingsOpen = isOpen;
                    break;
                case ClientTopbarPopup.ReceiveMonitor:
                    IsReceiveMonitorOpen = isOpen;
                    break;
                case ClientTopbarPopup.SendMonitor:
                    IsSendMonitorOpen = isOpen;
                    break;
                case ClientTopbarPopup.LogMonitor:
                    IsLogMonitorOpen = isOpen;
                    break;
            }
        }
    }
}
