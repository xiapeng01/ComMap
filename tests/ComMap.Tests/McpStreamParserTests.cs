using System.Text;
using ComMap.Services;
using Xunit;

namespace ComMap.Tests;

/// <summary>
/// MCP 流解析器的单元测试：按行/按完整 JSON 对象提取 JSON-RPC 消息并生成摘要。
/// </summary>
public class McpStreamParserTests
{
    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    [Fact]
    public void 解析请求消息_给出方法标识与参数()
    {
        var parser = new McpStreamParser();

        var messages = parser.Push(Utf8("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2024-11-05\"}}\n"));

        Assert.Single(messages);
        Assert.StartsWith("MCP initialize · id=1 · params=", messages[0]);
        Assert.Contains("2024-11-05", messages[0]);
    }

    [Fact]
    public void 解析通知消息_没有id时标记为通知()
    {
        var parser = new McpStreamParser();

        var messages = parser.Push(Utf8("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}\n"));

        Assert.Single(messages);
        Assert.StartsWith("MCP notifications/initialized · 通知", messages[0]);
    }

    [Fact]
    public void 解析响应消息_给出结果摘要()
    {
        var parser = new McpStreamParser();

        var messages = parser.Push(Utf8("{\"jsonrpc\":\"2.0\",\"id\":7,\"result\":{\"ok\":true}}\n"));

        Assert.Single(messages);
        Assert.StartsWith("MCP 响应 · id=7 · result=", messages[0]);
        Assert.Contains("\"ok\":true", messages[0]);
    }

    [Fact]
    public void 解析错误消息_给出错误摘要()
    {
        var parser = new McpStreamParser();

        var messages = parser.Push(Utf8("{\"jsonrpc\":\"2.0\",\"id\":9,\"error\":{\"code\":-32601,\"message\":\"Method not found\"}}\n"));

        Assert.Single(messages);
        Assert.StartsWith("MCP 错误 · id=9 · ", messages[0]);
        Assert.Contains("Method not found", messages[0]);
    }

    [Fact]
    public void 非对象JSON_给出类型说明()
    {
        var parser = new McpStreamParser();

        var messages = parser.Push(Utf8("[1,2,3]\n"));

        Assert.Single(messages);
        Assert.Equal("MCP JSON (Array)", messages[0]);
    }

    [Fact]
    public void 跨帧半包_补齐后解析出消息()
    {
        var parser = new McpStreamParser();

        var first = parser.Push(Utf8("{\"jsonrpc\":\"2.0\",\"id\":2,\"meth"));
        var second = parser.Push(Utf8("od\":\"ping\"}\n"));

        Assert.Empty(first);
        Assert.Single(second);
        Assert.StartsWith("MCP ping · id=2", second[0]);
    }

    [Fact]
    public void 没有换行的完整JSON对象_也能被提取()
    {
        var parser = new McpStreamParser();

        var messages = parser.Push(Utf8("{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"ping\"}"));

        Assert.Single(messages);
        Assert.StartsWith("MCP ping · id=3", messages[0]);
    }

    [Fact]
    public void 普通文本_不产生摘要()
    {
        var parser = new McpStreamParser();

        var messages = parser.Push(Utf8("hello world\n"));

        Assert.Empty(messages);
    }

    [Fact]
    public void 带BOM的行_仍能解析()
    {
        var parser = new McpStreamParser();

        var messages = parser.Push(Utf8("﻿{\"jsonrpc\":\"2.0\",\"id\":4,\"method\":\"ping\"}\n"));

        Assert.Single(messages);
        Assert.StartsWith("MCP ping · id=4", messages[0]);
    }

    [Fact]
    public void 超长结果_摘要被截断()
    {
        var parser = new McpStreamParser();
        var payload = new string('x', 300);

        var messages = parser.Push(Utf8($"{{\"jsonrpc\":\"2.0\",\"id\":5,\"result\":\"{payload}\"}}\n"));

        Assert.Single(messages);
        Assert.EndsWith("…", messages[0]);
        Assert.True(messages[0].Length < 200);
    }

    [Fact]
    public void Reset_清掉未完成的半包()
    {
        var parser = new McpStreamParser();
        parser.Push(Utf8("{\"jsonrpc\":\"2.0\",\"id\":6,\"meth"));
        parser.Reset();

        var messages = parser.Push(Utf8("{\"jsonrpc\":\"2.0\",\"id\":8,\"method\":\"ping\"}\n"));

        Assert.Single(messages);
        Assert.StartsWith("MCP ping · id=8", messages[0]);
    }

    [Fact]
    public void 缓冲区溢出_丢弃残留内容后仍能解析新消息()
    {
        var parser = new McpStreamParser();
        parser.Push(new byte[70 * 1024]);

        var messages = parser.Push(Utf8("{\"jsonrpc\":\"2.0\",\"id\":10,\"method\":\"ping\"}\n"));

        Assert.Single(messages);
        Assert.StartsWith("MCP ping · id=10", messages[0]);
    }

    [Fact]
    public void 字符串中的花括号与转义不影响配对()
    {
        var parser = new McpStreamParser();

        var messages = parser.Push(Utf8("{\"jsonrpc\":\"2.0\",\"id\":11,\"method\":\"say\",\"params\":{\"text\":\"a \\\"} b\"}}\n"));

        Assert.Single(messages);
        Assert.StartsWith("MCP say · id=11", messages[0]);
    }
}
