using ComMap.Models;
using ComMap.Services;
using Xunit;

namespace ComMap.Tests;

/// <summary>帧历史环形缓冲的单元测试。</summary>
public class FrameHistoryTests
{
    private static LogEntry Entry(long sequence) => new()
    {
        Sequence = sequence,
        Direction = LogDirection.AToB,
        Data = [0x01]
    };

    [Fact]
    public void Add_未满容量时计数递增且不淘汰()
    {
        var history = new FrameHistory(4);

        Assert.Null(history.Add(Entry(1)));
        Assert.Null(history.Add(Entry(2)));

        Assert.Equal(2, history.Count);
    }

    [Fact]
    public void Add_超出容量时淘汰最旧的一帧()
    {
        var history = new FrameHistory(3);
        history.Add(Entry(1));
        history.Add(Entry(2));
        history.Add(Entry(3));

        var evicted = history.Add(Entry(4));

        Assert.NotNull(evicted);
        Assert.Equal(1, evicted!.Sequence);
        Assert.Equal(3, history.Count);
    }

    [Fact]
    public void GetRange_按序号游标返回之后的帧()
    {
        var history = new FrameHistory(8);
        history.Add(Entry(1));
        history.Add(Entry(2));
        history.Add(Entry(3));

        var all = history.GetRange(0, 10);
        Assert.Equal(new long[] { 1, 2, 3 }, all.Select(e => e.Sequence));

        var afterFirst = history.GetRange(1, 10);
        Assert.Equal(new long[] { 2, 3 }, afterFirst.Select(e => e.Sequence));

        Assert.Empty(history.GetRange(3, 10));
    }

    [Fact]
    public void GetRange_数量上限生效()
    {
        var history = new FrameHistory(8);
        for (long i = 1; i <= 5; i++) history.Add(Entry(i));

        var page = history.GetRange(0, 2);

        Assert.Equal(2, page.Count);
        Assert.Equal(new long[] { 1, 2 }, page.Select(e => e.Sequence));
    }

    [Fact]
    public void GetRange_环形回绕后仍按序号升序()
    {
        var history = new FrameHistory(3);
        for (long i = 1; i <= 5; i++) history.Add(Entry(i));

        // 此时缓冲里是 3、4、5，且物理起点已经绕回
        var all = history.GetRange(0, 10);
        Assert.Equal(new long[] { 3, 4, 5 }, all.Select(e => e.Sequence));

        var afterThree = history.GetRange(3, 10);
        Assert.Equal(new long[] { 4, 5 }, afterThree.Select(e => e.Sequence));

        var onlyFive = history.GetRange(4, 10);
        Assert.Equal(new long[] { 5 }, onlyFive.Select(e => e.Sequence));
    }

    [Fact]
    public void Contains_判断指定序号是否存在()
    {
        var history = new FrameHistory(4);
        history.Add(Entry(10));
        history.Add(Entry(11));

        Assert.True(history.Contains(10));
        Assert.True(history.Contains(11));
        Assert.False(history.Contains(12));
        Assert.False(history.Contains(9));
    }

    [Fact]
    public void Clear_清空全部内容()
    {
        var history = new FrameHistory(4);
        history.Add(Entry(1));
        history.Add(Entry(2));

        history.Clear();

        Assert.Equal(0, history.Count);
        Assert.Empty(history.GetRange(0, 10));
        Assert.False(history.Contains(1));
    }

    [Fact]
    public void Capacity_返回配置容量()
    {
        Assert.Equal(16, new FrameHistory(16).Capacity);
    }
}
