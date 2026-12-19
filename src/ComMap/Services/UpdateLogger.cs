using System.IO;
using System.Text;

namespace ComMap.Services;

/// <summary>
/// 自动升级专用的轻量文件日志。
///
/// 升级助手是一个不弹界面的独立进程，此时 ComMap 的界面日志服务不可用；
/// 而升级过程（检测、下载、校验、覆盖）又必须留痕，否则出问题无从追溯。
/// 因此这里单独写一份文件日志，不与界面日志混在一起。
///
/// 日志文件：%LOCALAPPDATA%\ComMap\Logs\update.log
/// </summary>
internal static class UpdateLogger
{
    private static readonly object Gate = new();
    private static string? _filePath;

    /// <summary>当前日志文件路径。</summary>
    public static string CurrentLogFile => _filePath ??= ResolveFilePath();

    private static string ResolveFilePath()
    {
        var directory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ComMap", "Logs");
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, "update.log");
    }

    public static void Info(string message, string? caller = null) => Write("INFO", message, caller);

    public static void Warning(string message, string? caller = null) => Write("WARN", message, caller);

    public static void Error(string message, string? caller = null) => Write("ERROR", message, caller);

    public static void Exception(string message, Exception ex, string? caller = null)
        => Write("ERROR", $"{message}：{ex}", caller);

    private static void Write(string level, string message, string? caller)
    {
        var prefix = caller is null ? string.Empty : caller + "：";
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {prefix}{message}";
        lock (Gate)
        {
            try
            {
                File.AppendAllText(CurrentLogFile, line + Environment.NewLine, Encoding.UTF8);
            }
            catch
            {
                // 写日志失败不能影响升级流程本身
            }
        }
    }
}
