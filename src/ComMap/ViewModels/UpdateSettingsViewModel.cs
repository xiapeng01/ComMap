using System.Windows.Input;
using ComMap.Models;
using ComMap.Services;

namespace ComMap.ViewModels;

/// <summary>
/// 自动更新设置的配置面板：自动检查开关、发现新版本时是否自动弹窗、
/// 以及下载哪种便携包。
///
/// 这三项此前只能手改 update-settings.json，界面上看不到也改不了，
/// 导致「为什么它没弹提示」这类问题无从查起。
/// </summary>
public sealed class UpdateSettingsViewModel : ObservableObject
{
    private readonly UpdateSettings _settings;

    private bool _autoCheck;
    private bool _autoPrompt;
    private int _preferSelfContained;

    public UpdateSettingsViewModel(UpdateSettings settings)
    {
        _settings = settings;
        _autoCheck = settings.AutoCheck;
        _autoPrompt = settings.AutoPrompt;
        // 用 -1/0/1 表示「跟随当前安装」/「不含运行时」/「自带运行时」，
        // 对应 UpdateSettings.PreferSelfContained 的可空布尔。
        _preferSelfContained = settings.PreferSelfContained switch
        {
            true => 1,
            false => 0,
            _ => -1,
        };
    }

    /// <summary>启动后自动检查新版本。</summary>
    public bool AutoCheck
    {
        get => _autoCheck;
        set
        {
            if (!SetProperty(ref _autoCheck, value)) return;
            _settings.AutoCheck = value;
            _settings.Save();
        }
    }

    /// <summary>发现新版本时自动弹出升级对话框；关闭后只在状态栏显示提示。</summary>
    public bool AutoPrompt
    {
        get => _autoPrompt;
        set
        {
            if (!SetProperty(ref _autoPrompt, value)) return;
            _settings.AutoPrompt = value;
            _settings.Save();
        }
    }

    /// <summary>
    /// 下载哪种便携包：-1 = 跟随当前运行的版本，0 = 不含运行时，1 = 自带运行时。
    /// </summary>
    public int PreferSelfContained
    {
        get => _preferSelfContained;
        set
        {
            if (!SetProperty(ref _preferSelfContained, value)) return;
            _settings.PreferSelfContained = value switch
            {
                1 => true,
                0 => false,
                _ => null,
            };
            _settings.Save();
        }
    }

    /// <summary>下拉框的可选项。</summary>
    public IReadOnlyList<PortableKindOption> PortableKindOptions { get; } =
    [
        new PortableKindOption(-1, "跟随当前安装（推荐）"),
        new PortableKindOption(0, "不含运行时（需已装 .NET 10 桌面运行时）"),
        new PortableKindOption(1, "自带运行时（无需安装 .NET）"),
    ];

    /// <summary>当前版本与上次检查时间的可读描述。</summary>
    public string StatusText
    {
        get
        {
            var current = UpdateService.CurrentVersion;
            var last = _settings.LastCheckTime;
            if (last == default) return $"当前版本 v{current} · 尚未检查过更新";
            return $"当前版本 v{current} · 上次检查 {last:yyyy-MM-dd HH:mm}";
        }
    }

    /// <summary>升级日志的位置提示。</summary>
    public string LogHint => "升级过程日志：%LOCALAPPDATA%\\ComMap\\Logs\\update.log";
}
