using System.Net;
using System.Net.Sockets;
using System.Text;
using ComMap.Models;
using ComMap.Services;
using Xunit;

namespace ComMap.Tests;

/// <summary>
/// 转发引擎的端到端单元测试：用回环 TCP 搭出「对象 1 ⇄ 对象 2」，验证双向转发与方向开关。
/// </summary>
public class ForwardingServiceTests
{
    private static async Task<string> ReadAsync(NetworkStream stream, int count, CancellationToken token)
    {
        var buffer = new byte[count];
        var read = 0;
        while (read < count)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(read), token);
            if (n == 0) break;
            read += n;
        }
        return Encoding.UTF8.GetString(buffer, 0, read);
    }

    /// <summary>搭出一条真实链路：对象 1 监听，对端设备监听另一端口供对象 2 连接。</summary>
    private static async Task<(ForwardingService Forwarder, TcpListener Peer, Task<TcpClient> PeerAccepted, int PortA)>
        StartChainAsync(LogService log, bool forwardAToB = true, bool forwardBToA = true)
    {
        var forwarder = new ForwardingService(log, new EndpointFactory());
        var portA = TestSupport.FreePort();
        var portB = TestSupport.FreePort();

        var peer = new TcpListener(IPAddress.Loopback, portB);
        peer.Start();
        var peerAccepted = peer.AcceptTcpClientAsync();

        await forwarder.StartAsync(
            new EndpointConfig { Kind = EndpointKind.TcpServer, LocalAddress = "127.0.0.1", LocalPort = portA },
            new EndpointConfig { Kind = EndpointKind.TcpClient, Host = "127.0.0.1", Port = portB },
            forwardAToB,
            forwardBToA);

        return (forwarder, peer, peerAccepted, portA);
    }

    [Fact]
    public async Task 双向转发_数据在两端之间互通()
    {
        var log = new LogService();
        var (forwarder, peer, peerAccepted, portA) = await StartChainAsync(log);
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, portA);
            using var peerClient = await peerAccepted;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

            // 对象 1 → 对象 2
            var payload = Encoding.UTF8.GetBytes("hello-from-A");
            await client.GetStream().WriteAsync(payload, cts.Token);
            await client.GetStream().FlushAsync(cts.Token);
            Assert.Equal("hello-from-A", await ReadAsync(peerClient.GetStream(), payload.Length, cts.Token));

            // 对象 2 → 对象 1
            var back = Encoding.UTF8.GetBytes("hello-from-B");
            await peerClient.GetStream().WriteAsync(back, cts.Token);
            await peerClient.GetStream().FlushAsync(cts.Token);
            Assert.Equal("hello-from-B", await ReadAsync(client.GetStream(), back.Length, cts.Token));

            Assert.True(forwarder.IsRunning);
            // 统计在发送完成后才累加，等它追上再断言
            Assert.True(await TestSupport.WaitUntilAsync(() => forwarder.BytesAToB == payload.Length, TimeSpan.FromSeconds(5)));
            Assert.True(await TestSupport.WaitUntilAsync(() => forwarder.BytesBToA == back.Length, TimeSpan.FromSeconds(5)));
            Assert.Equal(1, forwarder.PacketsAToB);
            Assert.Equal(1, forwarder.PacketsBToA);
            Assert.Equal(0, forwarder.ErrorCount);
        }
        finally
        {
            await forwarder.StopAsync();
            peer.Stop();
        }
    }

    [Fact]
    public async Task 关闭一个方向_数据不再转发但留下提示()
    {
        var log = new LogService();
        var (forwarder, peer, peerAccepted, portA) = await StartChainAsync(log, forwardAToB: false, forwardBToA: true);
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, portA);
            using var peerClient = await peerAccepted;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

            var payload = Encoding.UTF8.GetBytes("blocked");
            await client.GetStream().WriteAsync(payload, cts.Token);
            await client.GetStream().FlushAsync(cts.Token);

            var noticed = await TestSupport.WaitUntilAsync(
                () => log.GetNotices(0, 50).Any(n => n.Message.Contains("未转发", StringComparison.Ordinal)),
                TimeSpan.FromSeconds(10));

            Assert.True(noticed, "关闭方向后应记录未转发的提示");
            Assert.Equal(0, forwarder.BytesAToB);
            Assert.Equal(0, forwarder.PacketsAToB);
        }
        finally
        {
            await forwarder.StopAsync();
            peer.Stop();
        }
    }

    [Fact]
    public async Task 停止转发_状态复位且端口释放()
    {
        var log = new LogService();
        var (forwarder, peer, peerAccepted, portA) = await StartChainAsync(log);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, portA);
        using var peerClient = await peerAccepted;

        Assert.True(forwarder.IsRunning);
        Assert.NotNull(forwarder.StartedAt);

        await forwarder.StopAsync();

        Assert.False(forwarder.IsRunning);
        Assert.Null(forwarder.StartedAt);
        Assert.Equal("—", forwarder.EndpointAName);
        Assert.False(TestSupport.IsPortListening(portA));
        peer.Stop();
    }

    [Fact]
    public async Task 重复启动_抛出异常()
    {
        var log = new LogService();
        var (forwarder, peer, peerAccepted, portA) = await StartChainAsync(log);
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, portA);
            using var peerClient = await peerAccepted;

            await Assert.ThrowsAsync<InvalidOperationException>(() => forwarder.StartAsync(
                new EndpointConfig { Kind = EndpointKind.TcpServer, LocalAddress = "127.0.0.1", LocalPort = TestSupport.FreePort() },
                new EndpointConfig { Kind = EndpointKind.TcpClient, Host = "127.0.0.1", Port = TestSupport.FreePort() },
                true, true));
        }
        finally
        {
            await forwarder.StopAsync();
            peer.Stop();
        }
    }

    [Fact]
    public async Task 启动失败_不会留下运行状态()
    {
        var log = new LogService();
        var forwarder = new ForwardingService(log, new EndpointFactory());

        // 对象 2 连接一个没有监听的端口，启动必然失败
        await Assert.ThrowsAnyAsync<Exception>(() => forwarder.StartAsync(
            new EndpointConfig { Kind = EndpointKind.TcpServer, LocalAddress = "127.0.0.1", LocalPort = TestSupport.FreePort() },
            new EndpointConfig { Kind = EndpointKind.TcpClient, Host = "127.0.0.1", Port = TestSupport.FreePort() },
            true, true));

        Assert.False(forwarder.IsRunning);
        Assert.Null(forwarder.StartedAt);
    }
}
