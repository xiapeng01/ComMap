using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ComMap.ViewModels;

namespace ComMap.Views;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private bool _scrollPending;

    public MainWindow()
    {
        InitializeComponent();
        _viewModel = new MainViewModel(App.Forwarder, App.Log, App.WindowService, App.Settings);
        DataContext = _viewModel;
        // 暴露给 MCP 工具：读取界面状态、执行受控修改。
        App.MainViewModel = _viewModel;
        MainLogText.Document = _viewModel.Monitor.Document;
        _viewModel.Monitor.PropertyChanged += OnMonitorPropertyChanged;
        // 关闭时立即落盘，避免防抖定时器来不及写盘。
        Closing += (_, _) => _viewModel.SaveEndpointSettings();
        MainLogText.LayoutUpdated += (_, _) =>
        {
            if (!_scrollPending) return;
            _scrollPending = false;
            MainLogText.ScrollToEnd();
        };
    }

    private void OnMonitorPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MonitorViewModel.Document)) return;
        if (!_viewModel.Monitor.FollowLatest || _scrollPending) return;
        _scrollPending = true;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _scrollPending = false;
            MainLogText.ScrollToEnd();
        }), DispatcherPriority.ContextIdle);
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && IsInsideButton(source)) return;

        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            return;
        }

        DragMove();
    }

    private void ToggleMaximize()
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        MaximizeButton.Content = WindowState == WindowState.Maximized ? "❐" : "□";
    }

    private static bool IsInsideButton(DependencyObject element)
    {
        DependencyObject? current = element;
        while (current is not null)
        {
            if (current is Button) return true;
            current = VisualTreeHelper.GetParent(current);
        }
        return false;
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void MaximizeButton_Click(object sender, RoutedEventArgs e) => ToggleMaximize();

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
