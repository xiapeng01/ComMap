using System.ComponentModel;
using ComMap.Models;
using ComMap.Services;
using ComMap.ViewModels;
using Xunit;

namespace ComMap.Tests;

/// <summary>
/// 监视区视图模型的单元测试：两个视图共享同一份状态、暂停恢复语义、释放后不再响应事件。
/// </summary>
public class MonitorViewModelTests
{
    private static (MonitorViewModel A, MonitorViewModel B, FakeWindowService Windows) CreatePair(
        LogService log, SettingsService settings, MonitorState state)
    {
        var windows = new FakeWindowService();
        var a = new MonitorViewModel(log, windows, settings, state);
        var b = new MonitorViewModel(log, windows, settings, state);
        return (a, b, windows);
    }

    [Fact]
    public void 两个监视视图_共享同一份显示状态()
    {
        using var temp = new TempSettings();
        var log = new LogService();
        var settings = temp.CreateService();
        var state = new MonitorState();
        var (a, b, _) = CreatePair(log, settings, state);
        using (a)
        using (b)
        {
            a.DisplayMode = DisplayMode.Hex;
            Assert.Equal(DisplayMode.Hex, b.DisplayMode);

            b.Encoding = TextEncodingKind.Gbk;
            Assert.Equal(TextEncodingKind.Gbk, a.Encoding);

            a.FilterText = "abc";
            Assert.Equal("abc", b.FilterText);

            a.Protocol = ProtocolKind.Mcp;
            Assert.Equal(ProtocolKind.Mcp, b.Protocol);

            b.Color1Hex = "#FF0000";
            Assert.Equal("#FF0000", a.Color1Hex);

            a.Color2Hex = "#0000FF";
            Assert.Equal("#0000FF", b.Color2Hex);
        }
    }

    [Fact]
    public void 一个视图改动_另一个视图收到属性变更通知()
    {
        using var temp = new TempSettings();
        var log = new LogService();
        var settings = temp.CreateService();
        var state = new MonitorState();
        var (a, b, _) = CreatePair(log, settings, state);
        using (a)
        using (b)
        {
            var changed = new List<string?>();
            b.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

            a.Encoding = TextEncodingKind.Big5;
            a.DisplayMode = DisplayMode.Text;

            Assert.Contains(nameof(MonitorViewModel.Encoding), changed);
            Assert.Contains(nameof(MonitorViewModel.DisplayMode), changed);
        }
    }

    [Fact]
    public void 暂停开关_两个视图与日志服务状态一致()
    {
        using var temp = new TempSettings();
        var log = new LogService();
        var settings = temp.CreateService();
        var state = new MonitorState();
        var (a, b, _) = CreatePair(log, settings, state);
        using (a)
        using (b)
        {
            a.IsPaused = true;
            Assert.True(log.IsPaused);
            Assert.True(b.IsPaused);
            Assert.Contains("已暂停", b.CountText);

            b.IsPaused = false;
            Assert.False(log.IsPaused);
            Assert.False(a.IsPaused);
            Assert.DoesNotContain("已暂停", a.CountText);
        }
    }

    [Fact]
    public void 恢复后积压的数据补显示到文档()
    {
        using var temp = new TempSettings();
        var log = new LogService();
        var settings = temp.CreateService();
        var state = new MonitorState();
        var (a, b, _) = CreatePair(log, settings, state);
        using (a)
        using (b)
        {
            a.IsPaused = true;
            log.Add(new LogEntry { Direction = LogDirection.AToB, Source = "A → B", Data = [0x01, 0x02] });

            // 暂停期间数据留在缓冲区，两个视图的文档都还是空的
            Assert.Empty(a.Document.Blocks);
            Assert.Empty(b.Document.Blocks);

            b.IsPaused = false;

            Assert.Single(log.Entries);
            Assert.Single(a.Document.Blocks);
            Assert.Single(b.Document.Blocks);
        }
    }

    [Fact]
    public void 过滤条件变化_文档按过滤结果重建()
    {
        using var temp = new TempSettings();
        var log = new LogService();
        var settings = temp.CreateService();
        var state = new MonitorState();
        var (a, _, _) = CreatePair(log, settings, state);
        using (a)
        {
            log.Entries.Add(new LogEntry { Direction = LogDirection.AToB, Source = "A → B", Message = "alpha" });
            log.Entries.Add(new LogEntry { Direction = LogDirection.BToA, Source = "B → A", Message = "beta" });

            a.FilterText = "alpha";
            Assert.Single(a.Document.Blocks);

            a.FilterText = "";
            Assert.Equal(2, a.Document.Blocks.Count);
        }
    }

    [Fact]
    public void 释放后不再响应日志与共享状态事件()
    {
        using var temp = new TempSettings();
        var log = new LogService();
        var settings = temp.CreateService();
        var state = new MonitorState();
        var (a, b, _) = CreatePair(log, settings, state);
        using (b)
        {
            Assert.Equal(2, TestSupport.SubscriberCount(log, "EntriesChanged"));
            Assert.Equal(2, TestSupport.SubscriberCount(log, "SummariesChanged"));
            Assert.Equal(2, TestSupport.SubscriberCount(state, "Changed"));

            a.Dispose();

            Assert.Equal(1, TestSupport.SubscriberCount(log, "EntriesChanged"));
            Assert.Equal(1, TestSupport.SubscriberCount(log, "SummariesChanged"));
            Assert.Equal(1, TestSupport.SubscriberCount(state, "Changed"));

            // 重复释放不应抛异常
            a.Dispose();
        }
    }

    [Fact]
    public void 释放后日志变化不再改动文档()
    {
        using var temp = new TempSettings();
        var log = new LogService();
        var settings = temp.CreateService();
        var state = new MonitorState();
        var (a, _, _) = CreatePair(log, settings, state);
        a.Dispose();

        log.Entries.Add(new LogEntry { Direction = LogDirection.AToB, Source = "A → B", Message = "late" });
        a.FilterText = "late";

        Assert.Empty(a.Document.Blocks);
    }

    [Fact]
    public void 颜色与编码的修改会写入配置()
    {
        using var temp = new TempSettings();
        var log = new LogService();
        var settings = temp.CreateService();
        var state = new MonitorState();
        var (a, _, _) = CreatePair(log, settings, state);
        using (a)
        {
            a.Color1Hex = "#123456";
            a.Encoding = TextEncodingKind.Gbk;
            settings.Flush();

            var reloaded = temp.CreateService();
            Assert.Equal("#123456", reloaded.Color1);
            Assert.Equal(TextEncodingKind.Gbk, reloaded.TextEncoding);
        }
    }

    [Fact]
    public void 导出命令_把日志内容交给窗口服务()
    {
        using var temp = new TempSettings();
        var log = new LogService();
        var settings = temp.CreateService();
        var state = new MonitorState();
        var (a, _, windows) = CreatePair(log, settings, state);
        using (a)
        {
            log.Entries.Add(new LogEntry { Direction = LogDirection.AToB, Source = "A → B", Message = "内容" });

            a.ExportCommand.Execute(null);

            Assert.Single(windows.SavedFiles);
        }
    }

    [Fact]
    public void 属性变更事件_携带正确的属性名()
    {
        using var temp = new TempSettings();
        var log = new LogService();
        var settings = temp.CreateService();
        var state = new MonitorState();
        var (a, _, _) = CreatePair(log, settings, state);
        using (a)
        {
            var changed = new List<string?>();
            a.PropertyChanged += OnChanged;

            void OnChanged(object? sender, PropertyChangedEventArgs e) => changed.Add(e.PropertyName);

            a.IsPaused = true;

            Assert.Contains(nameof(MonitorViewModel.IsPaused), changed);
        }
    }
}
