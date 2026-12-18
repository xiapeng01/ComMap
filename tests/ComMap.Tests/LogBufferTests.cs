using ComMap.Models;
using ComMap.Services;
using Xunit;

namespace ComMap.Tests;

/// <summary>后台日志缓冲区的单元测试。</summary>
public class LogBufferTests
{
    private static LogEntry Entry(string message) => new()
    {
        Direction = LogDirection.AToB,
        Message = message,
        Data = [0x01]
    };

    [Fact]
    public void Add_写入后计数增加()
    {
        var buffer = new LogBuffer();

        buffer.Add(Entry("a"));

        Assert.Equal(1, buffer.Count);
    }

    [Fact]
    public void Add_超过容量时丢弃最旧的数据()
    {
        var buffer = new LogBuffer();
        for (var i = 0; i < 5100; i++) buffer.Add(Entry($"m{i}"));

        Assert.Equal(5000, buffer.Count);

        var first = buffer.Drain(1);
        Assert.Equal("m100", first[0].Message);
    }

    [Fact]
    public void Drain_按条数取走并从计数中扣除()
    {
        var buffer = new LogBuffer();
        buffer.Add(Entry("a"));
        buffer.Add(Entry("b"));
        buffer.Add(Entry("c"));

        var batch = buffer.Drain(2);

        Assert.Equal(2, batch.Count);
        Assert.Equal("a", batch[0].Message);
        Assert.Equal("b", batch[1].Message);
        Assert.Equal(1, buffer.Count);
    }

    [Fact]
    public void Drain_缓冲区为空时返回空集合()
    {
        var buffer = new LogBuffer();

        Assert.Empty(buffer.Drain(10));
    }

    [Fact]
    public void DrainAll_一次性取走全部条目()
    {
        var buffer = new LogBuffer();
        buffer.Add(Entry("a"));
        buffer.Add(Entry("b"));

        var batch = buffer.DrainAll();

        Assert.Equal(2, batch.Count);
        Assert.Equal(0, buffer.Count);
    }

    [Fact]
    public void Clear_清空缓冲区()
    {
        var buffer = new LogBuffer();
        buffer.Add(Entry("a"));
        buffer.Add(Entry("b"));

        buffer.Clear();

        Assert.Equal(0, buffer.Count);
        Assert.Empty(buffer.Drain(10));
    }

    [Fact]
    public void Add_并发写入后计数与实际条数一致()
    {
        var buffer = new LogBuffer();

        Parallel.For(0, 500, i => buffer.Add(Entry($"m{i}")));

        Assert.Equal(500, buffer.Count);
        Assert.Equal(500, buffer.DrainAll().Count);
    }
}
