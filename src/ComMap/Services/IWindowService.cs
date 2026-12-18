using ComMap.Models;

namespace ComMap.Services;

public interface IWindowService
{
    /// <summary>
    /// 监视区共享显示状态：主窗口内嵌区与独立监视器窗口是同一监视会话的两个视图，
    /// 共用这一份状态，保证显示设置与暂停开关始终一致。
    /// </summary>
    MonitorState MonitorState { get; }

    void ShowMonitor();
    string? SaveLogFile(string defaultFileName, string content);
}
