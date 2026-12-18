using ComMap.Models;
using ComMap.Services;
using Xunit;

namespace ComMap.Tests;

/// <summary>
/// 日志服务的单元测试：帧历史、通知、摘要与「暂停后恢复补显示」。
/// </summary>
public class LogServiceTests
{
    private static LogEntry Frame(byte value = 0x01, string source = "A → B") => new()
    {
        Direction = LogDirection.AToB,
        Source = source,
        Data = [value]
    };

    [Fact]
    public void Add_数据帧进入帧历史并分配序号()
    {
        var log = new LogService();
        log.Clear();

        log.Add(Frame());

        Assert.Equal(1, log.FrameCount);
        var frames = log.GetFrames(0, 10);
        Assert.Single(frames);
        Assert.Equal(1, frames[0].Sequence);
        Assert.Equal("A → B", frames[0].Source);
    }

    [Fact]
    public void Add_系统与错误日志不进入帧历史但进入通知列表()
    {
        var log = new LogService();
        log.Clear();

        log.AddSystem("转发已启动");
        log.AddError("端口被占用");

        Assert.Equal(0, log.FrameCount);
        var notices = log.GetNotices(0, 10);
        Assert.Equal(2, notices.Count);
        Assert.Contains(notices, n => n.Message == "转发已启动");
        Assert.Contains(notices, n => n.Message == "端口被占用");
    }

    [Fact]
    public void 序号在数据帧与系统日志之间单调递增()
    {
        var log = new LogService();
        log.Clear();

        log.Add(Frame());
        log.AddSystem("中间");
        log.Add(Frame());

        var frames = log.GetFrames(0, 10);
        Assert.Equal(2, frames.Count);
        Assert.True(frames[0].Sequence < frames[1].Sequence);
        Assert.True(frames[1].Sequence > log.GetNotices(0, 10)[0].Sequence);
    }

    [Fact]
    public void GetFrames_按游标分页()
    {
        var log = new LogService();
        log.Clear();
        for (var i = 0; i < 5; i++) log.Add(Frame((byte)i));

        var firstPage = log.GetFrames(0, 2);
        var secondPage = log.GetFrames(firstPage[^1].Sequence, 2);

        Assert.Equal(2, firstPage.Count);
        Assert.Equal(2, secondPage.Count);
        Assert.True(secondPage[0].Sequence > firstPage[^1].Sequence);
    }

    [Fact]
    public void GetFrame_按序号取单帧_不存在时返回null()
    {
        var log = new LogService();
        log.Clear();
        log.Add(Frame());

        Assert.NotNull(log.GetFrame(1));
        Assert.Null(log.GetFrame(999));
    }

    [Fact]
    public void HasFrame_判断序号是否存在()
    {
        var log = new LogService();
        log.Clear();
        log.Add(Frame());

        Assert.True(log.HasFrame(1));
        Assert.False(log.HasFrame(2));
    }

    [Fact]
    public void SetSummary_写入摘要并可按游标读取()
    {
        var log = new LogService();
        log.Clear();
        log.Add(Frame());

        log.SetSummary(1, "这是一个解析摘要");

        Assert.Equal("这是一个解析摘要", log.Summaries[1]);
        var list = log.GetSummaryList(0, 10);
        Assert.Single(list);
        Assert.Equal(1, list[0].Sequence);
    }

    [Fact]
    public void SetSummary_超长摘要被截断()
    {
        var log = new LogService();
        log.Clear();
        log.Add(Frame());

        log.SetSummary(1, new string('x', 800));

        var text = log.Summaries[1];
        Assert.Equal(501, text.Length);
        Assert.EndsWith("…", text);
    }

    [Fact]
    public void SetSummary_非法入参被忽略()
    {
        var log = new LogService();
        log.Clear();
        log.Add(Frame());

        log.SetSummary(0, "无效序号");
        log.SetSummary(1, "   ");

        Assert.Empty(log.Summaries);
    }

    [Fact]
    public void Clear_清空帧历史通知与摘要()
    {
        var log = new LogService();
        log.Clear();
        log.Add(Frame());
        log.AddSystem("提示");
        log.SetSummary(1, "摘要");

        log.Clear();

        Assert.Equal(0, log.FrameCount);
        Assert.Empty(log.GetNotices(0, 10));
        Assert.Empty(log.Summaries);
        Assert.Empty(log.Entries);
    }

    [Fact]
    public void 暂停期间采集的数据不丢失_恢复后补进界面集合()
    {
        var log = new LogService();
        log.Clear();

        log.Pause();
        Assert.True(log.IsPaused);

        log.Add(Frame(0x11));
        log.Add(Frame(0x22));

        // 暂停期间不进入界面集合，但数据仍保留在缓冲区里
        Assert.Empty(log.Entries);
        Assert.Equal(2, log.FrameCount);

        log.Resume();

        Assert.False(log.IsPaused);
        Assert.Equal(2, log.Entries.Count);
    }

    [Fact]
    public void 暂停期间帧历史照常累积()
    {
        var log = new LogService();
        log.Clear();

        log.Pause();
        for (var i = 0; i < 3; i++) log.Add(Frame((byte)i));

        Assert.Equal(3, log.FrameCount);
    }

    [Fact]
    public void 恢复时合并的顺序是最新在前()
    {
        var log = new LogService();
        log.Clear();

        log.Pause();
        log.Add(Frame(0x11));
        log.Add(Frame(0x22));

        log.Resume();

        // Entries 按「新 → 旧」排列
        Assert.Equal(0x22, log.Entries[0].Data[0]);
        Assert.Equal(0x11, log.Entries[1].Data[0]);
    }

    [Fact]
    public void 高频写入时界面采样按每秒上限截断_但帧历史完整()
    {
        var log = new LogService();
        log.Clear();

        for (var i = 0; i < 200; i++) log.Add(Frame((byte)i));

        // 帧历史不受采样限制
        Assert.Equal(200, log.FrameCount);

        // 界面采样每秒最多 60 条，Resume 会把缓冲区里剩下的内容合并进来
        log.Resume();
        Assert.True(log.Entries.Count <= 60, $"界面采样应受每秒上限约束，实际 {log.Entries.Count}");
    }
}
