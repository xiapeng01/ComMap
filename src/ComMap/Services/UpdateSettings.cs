using System.IO;
using System.Text.Json;

namespace ComMap.Services;

/// <summary>
/// 自动更新相关的持久化设置。
///
/// 单独存 update-settings.json，不混进 settings.json：
/// 一是避免导出配置时把更新偏好一起带出去，二是配置损坏时不会牵连到更新功能。
/// </summary>
public sealed class UpdateSettings
{
    /// <summary>启动后自动检查新版本。</summary>
    public bool AutoCheck { get; set; } = true;

    /// <summary>发现新版本时自动弹出提示窗口（关闭后只在状态栏显示）。</summary>
    public bool AutoPrompt { get; set; } = true;

    /// <summary>用户选择跳过的版本号；为空表示不跳过任何版本。</summary>
    public string? SkippedVersion { get; set; }

    /// <summary>上次检查时间：一段时间内不重复请求，避免频繁访问外网。</summary>
    public DateTime LastCheckTime { get; set; }

    /// <summary>
    /// 期望的便携包类型：null = 按当前运行的版本自动判断；
    /// true = 自带运行时；false = 不含运行时。
    /// </summary>
    public bool? PreferSelfContained { get; set; }

    /// <summary>两次自动检查之间的最小间隔。</summary>
    public static readonly TimeSpan CheckInterval = TimeSpan.FromHours(24);

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    /// <summary>配置文件路径；为 null 时用默认路径。</summary>
    private readonly string? _path;

    public UpdateSettings()
    {
    }

    /// <summary>指定配置文件路径；供测试使用，避免污染用户的真实设置。</summary>
    internal UpdateSettings(string path)
    {
        _path = path;
    }

    private static string DefaultSettingsFilePath => Path.Combine(
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ComMap"),
        "update-settings.json");

    private string SettingsFilePath => _path ?? DefaultSettingsFilePath;

    public UpdateSettings Clone() => (UpdateSettings)MemberwiseClone();

    public static UpdateSettings Load()
    {
        return Load(DefaultSettingsFilePath);
    }

    /// <summary>从指定文件读取设置；文件不存在或损坏时返回默认设置。</summary>
    public static UpdateSettings Load(string path)
    {
        try
        {
            if (!File.Exists(path)) return new UpdateSettings(path);
            var settings = JsonSerializer.Deserialize<UpdateSettings>(File.ReadAllText(path), JsonOptions);
            return settings ?? new UpdateSettings(path);
        }
        catch (Exception ex)
        {
            // 设置损坏只影响更新功能，不能影响主程序启动
            UpdateLogger.Exception("加载更新设置失败", ex, nameof(UpdateSettings));
            return new UpdateSettings(path);
        }
    }

    public void Save()
    {
        try
        {
            var path = SettingsFilePath;
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            // 先写临时文件再替换：避免写到一半崩溃留下半截 JSON
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(this, JsonOptions));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            UpdateLogger.Exception("保存更新设置失败", ex, nameof(UpdateSettings));
        }
    }
}
