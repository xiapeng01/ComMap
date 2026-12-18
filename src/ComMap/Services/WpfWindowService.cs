using System.IO;
using System.Text;
using ComMap.Models;
using ComMap.ViewModels;
using ComMap.Views;
using Microsoft.Win32;

namespace ComMap.Services;

public sealed class WpfWindowService : IWindowService
{
    private readonly LogService _log;
    private readonly SettingsService _settings;
    private readonly MonitorState _monitorState;
    private MonitorWindow? _monitor;

    public WpfWindowService(LogService log, SettingsService settings)
    {
        _log = log;
        _settings = settings;

        // 共享状态以已保存的设置为初值：颜色与编码在两个监视视图之间保持一致。
        _monitorState = new MonitorState
        {
            Color1 = settings.Color1,
            Color2 = settings.Color2,
            Encoding = settings.TextEncoding
        };
    }

    public MonitorState MonitorState => _monitorState;

    public void ShowMonitor()
    {
        if (_monitor is { IsLoaded: true })
        {
            _monitor.Activate();
            return;
        }

        var viewModel = new MonitorViewModel(_log, this, _settings, _monitorState);
        var window = new MonitorWindow(viewModel);
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_monitor, window)) _monitor = null;
            // 独立窗口的视图模型由窗口服务创建，窗口关闭即释放：
            // 否则每次开关窗口都会残留一个 200ms 定时器与两处事件订阅。
            viewModel.Dispose();
        };
        _monitor = window;
        window.Show();
    }

    public string? SaveLogFile(string defaultFileName, string content)
    {
        var dialog = new SaveFileDialog
        {
            Filter = "文本文件 (*.txt)|*.txt|所有文件 (*.*)|*.*",
            FileName = defaultFileName,
            AddExtension = true
        };

        if (dialog.ShowDialog() != true) return null;
        File.WriteAllText(dialog.FileName, content, Encoding.UTF8);
        return dialog.FileName;
    }
}
