using System.ComponentModel;
using RobotSimulator.Models;

namespace RobotSimulator.Controls;

/// <summary>三维控件所需的宿主数据：固定搭配、关节角度和加载状态。</summary>
public interface IRobotViewerModel : INotifyPropertyChanged
{
    /// <summary>固定机器人、Tool 和工装组合。</summary>
    RobotViewerOptions? Options { get; }

    /// <summary>J1～J6 角度，单位度。</summary>
    IReadOnlyList<double>? Joints { get; }

    /// <summary>加载状态文本，由控件更新。</summary>
    string StatusMessage { get; set; }

    /// <summary>提交装配切换时触发，通知已挂载控件执行增量更新而无需替换整个 Model。</summary>
    event EventHandler<RobotViewerOptions>? AssemblyCommitRequested;

    /// <summary>由已挂载的 <see cref="RobotViewer"/> 注入，用于在不引用控件实例的前提下读取当前相机位置与缩放。</summary>
    Func<CameraViewState?>? CameraViewReader { get; set; }

    /// <summary>宿主请求清除自定义视角并恢复默认自动适配视角时触发。</summary>
    event EventHandler? DefaultCameraResetRequested;

    /// <summary>宿主请求将三维视口重新恢复到当前已设置的自定义视角时触发。</summary>
    event EventHandler? SavedCameraRestoreRequested;
}
