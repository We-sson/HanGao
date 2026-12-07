using RobotSimulator.Models;
using RobotSimulator.Services;

namespace RobotSimulator.ViewModels;

/// <summary>主窗口 ViewModel 向各功能子模块暴露的最小宿主协调接口，替代零散构造回调委托。</summary>
internal interface ISimulatorCoordinator
{
    /// <summary>当前是否允许执行关节调节、附件位姿写入或示例动作。</summary>
    bool CanOperate { get; }

    /// <summary>三维视口控件是否已完成初次加载挂接。</summary>
    bool IsViewerReady { get; }

    /// <summary>宿主窗口是否已进入关闭流程。</summary>
    bool IsClosing { get; }

    /// <summary>当前机器人的六轴 UI 包装集合。</summary>
    IReadOnlyList<JointViewModel> Joints { get; }

    /// <summary>与当前六轴共享同一批角度状态的纯领域状态集合。</summary>
    IReadOnlyList<RobotJointState> JointStates { get; }

    /// <summary>在宿主忙碌态与延迟关闭保护下异步执行加载操作。</summary>
    Task RunBusyAsync(Func<Task> loadAndAssign, Action postUpdate);

    /// <summary>创建向主界面汇报加载进度的进度对象。</summary>
    IProgress<RobotLoadProgress> CreateProgress();

    /// <summary>更新底部状态栏文本。</summary>
    void SetStatusMessage(string message);

    /// <summary>记录错误日志、更新状态栏并弹出错误提示。</summary>
    void ReportError(Exception exception, string title);

    /// <summary>重新同步视口坐标轴、焊接光与焊痕可见性。</summary>
    void SyncCoordinateVisibility();
}
