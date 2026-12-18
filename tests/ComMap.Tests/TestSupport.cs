using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using ComMap.Models;
using ComMap.Services;

namespace ComMap.Tests;

/// <summary>测试用的临时配置目录，析构时清理，避免污染用户真实配置。</summary>
public sealed class TempSettings : IDisposable
{
    public TempSettings()
    {
        Root = Path.Combine(Path.GetTempPath(), "ComMap.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
        FilePath = Path.Combine(Root, "settings.json");
    }

    public string Root { get; }

    public string FilePath { get; }

    /// <summary>按临时路径创建配置服务（internal 构造函数，仅测试可见）。</summary>
    public SettingsService CreateService() => new(FilePath);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Root)) Directory.Delete(Root, true);
        }
        catch
        {
            // 清理失败不影响测试结论
        }
    }
}

/// <summary>窗口服务的测试替身：记录调用，不弹窗、不写文件。</summary>
public sealed class FakeWindowService : IWindowService
{
    public MonitorState MonitorState { get; } = new();

    public int ShowMonitorCount { get; private set; }

    public List<string> SavedFiles { get; } = [];

    public void ShowMonitor() => ShowMonitorCount++;

    public string? SaveLogFile(string defaultFileName, string content)
    {
        SavedFiles.Add(defaultFileName);
        return defaultFileName;
    }
}

/// <summary>测试公共辅助方法。</summary>
public static class TestSupport
{
    /// <summary>取一个当前空闲的本地端口。</summary>
    public static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    /// <summary>端口上是否有服务在监听。</summary>
    public static bool IsPortListening(int port)
    {
        try
        {
            using var client = new TcpClient();
            client.Connect(IPAddress.Loopback, port);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>统计某个事件的订阅者数量（用于验证退订是否生效）。</summary>
    public static int SubscriberCount(object publisher, string eventName)
    {
        // 字段式事件的 backing field：优先用事件名，C# 14 之前是 <Event>k__BackingField。
        var field = publisher.GetType().GetField(eventName, BindingFlags.NonPublic | BindingFlags.Instance)
                    ?? publisher.GetType().GetField($"<{eventName}>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance);
        var handler = field?.GetValue(publisher) as Delegate;
        return handler?.GetInvocationList().Length ?? 0;
    }

    /// <summary>轮询等待条件成立，超时则返回 false。</summary>
    public static async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return true;
            await Task.Delay(25).ConfigureAwait(false);
        }
        return condition();
    }
}
