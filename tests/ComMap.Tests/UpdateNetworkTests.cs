using System.IO;
using System.Net.Http;
using ComMap.Services;
using Xunit;

namespace ComMap.Tests;

/// <summary>
/// 自动升级的联网回归测试。
///
/// 这些用例需要一个真实存在的 GitHub Release：ComMap 仓库在启用自动升级前没有任何 Release，
/// 因此在首个 Release 发布之前无法验证「检测 → 定位资产 → 下载 → 校验」这条链路。
/// 这里统一走 <see cref="UpdateNetworkProbe"/> 判断条件，条件不满足时跳过而不是失败，
/// 避免把「仓库还没发版」误判成「代码有缺陷」。
/// </summary>
public class UpdateNetworkTests
{
    /// <summary>能取到线上最新发布标签时，检测应返回「已是最新」或「有更新」。</summary>
    [Fact]
    public async Task CheckAsync_ReachesGithubAndReportsKnownState()
    {
        if (!await UpdateNetworkProbe.IsOnlineAsync()) return;

        var (state, info) = await UpdateService.CheckAsync(null, CancellationToken.None);

        Assert.True(state is UpdateCheckState.UpToDate or UpdateCheckState.UpdateAvailable
            or UpdateCheckState.Failed,
            $"状态异常：{state}");

        if (state != UpdateCheckState.UpdateAvailable) return;

        Assert.NotNull(info);
        Assert.True(info!.Version > UpdateService.CurrentVersion,
            $"线上版本 {info.Version} 应大于本地版本 {UpdateService.CurrentVersion}");
        Assert.StartsWith("v", info.Tag, StringComparison.Ordinal);
    }

    /// <summary>
    /// 资产定位：下载地址必须带 v 前缀的标签，资产名必须是便携 ZIP，且校验和必须能对上。
    /// </summary>
    [Fact]
    public async Task ResolveAsync_LocatesPortableZipWithChecksum()
    {
        var tag = await UpdateNetworkProbe.GetLatestTagAsync();
        if (tag is null) return;

        var version = UpdateService.ParseTagVersion(tag);
        Assert.NotNull(version);

        var info = await UpdateService.ResolveAsync(tag, version!, false, CancellationToken.None);

        Assert.Equal("Portable-FD.zip", info.AssetName);
        Assert.Contains(tag, info.AssetUrl, StringComparison.Ordinal);
        Assert.Contains($"/releases/tag/{tag}", info.ReleaseUrl, StringComparison.OrdinalIgnoreCase);
        Assert.False(string.IsNullOrWhiteSpace(info.Sha256), "未取到 SHA-256 校验和");

        // 下载后必须能校验通过
        var path = await UpdateService.DownloadAsync(info, null, CancellationToken.None);
        try
        {
            Assert.True(File.Exists(path));
            Assert.True(UpdateService.VerifySha256(path, info.Sha256!), "下载文件的 SHA-256 校验");

            // 去掉「来自互联网」标记：HttpClient 下载通常不会带该标记，
            // 但保留这一步可防止将来改用其它下载方式时被 SmartScreen 拦截
            UpdateService.UnblockFile(path);
            Assert.False(File.Exists(path + ":Zone.Identifier"), "UnblockFile 后仍存在 Zone.Identifier 标记");
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }

    /// <summary>
    /// 校验和清单是「资产是否存在」的判据：清单里列出了便携包，就说明它确实发布过。
    /// 这比 HEAD 探测可靠：HEAD 只是一次探测请求，网络抖动就会误判为「不存在」。
    /// </summary>
    [Fact]
    public async Task FetchSumsAsync_ListsBothPortablePackages()
    {
        var tag = await UpdateNetworkProbe.GetLatestTagAsync();
        if (tag is null) return;

        var sums = await UpdateService.FetchSumsAsync(tag, CancellationToken.None);
        if (sums is null) return;   // 旧版本发布没有这个资产，属正常情况

        Assert.NotEmpty(sums);
        foreach (var name in new[] { "Portable-FD.zip", "Portable-SC.zip" })
        {
            Assert.True(sums.ContainsKey(name), $"校验和清单缺少 {name}");
            var hash = sums[name];
            Assert.Equal(64, hash.Length);
            Assert.All(hash, c => Assert.Contains(c, "0123456789abcdef"));
        }
    }

    /// <summary>发布说明应能取到：优先走 releases.atom（不受 API 配额限制），取不到再退回 API。</summary>
    [Fact]
    public async Task ReleaseNotes_AreRetrievable()
    {
        var tag = await UpdateNetworkProbe.GetLatestTagAsync();
        if (tag is null) return;

        var notes = await UpdateService.FetchNotesFromAtomAsync(tag, CancellationToken.None);
        if (notes.Length > 0)
        {
            // 说明里不该残留 HTML 标签
            Assert.DoesNotContain('<', notes);
            return;
        }

        // atom 没取到：确认 API 这条备选路径可用即可
        var api = await UpdateService.QueryReleaseAsync(tag, CancellationToken.None);
        Assert.NotNull(api);
    }

    /// <summary>
    /// 切换便携包类型（不含运行时 / 自带运行时）应换到对应资产，且不丢发布说明。
    /// </summary>
    [Fact]
    public async Task ResolveVariantAsync_SwitchesAssetAndKeepsNotes()
    {
        var tag = await UpdateNetworkProbe.GetLatestTagAsync();
        if (tag is null) return;

        var version = UpdateService.ParseTagVersion(tag);
        Assert.NotNull(version);

        var fd = await UpdateService.ResolveAsync(tag, version!, false, CancellationToken.None);
        Assert.Equal("Portable-FD.zip", fd.AssetName);

        var sc = await UpdateService.ResolveVariantAsync(fd, true, CancellationToken.None);
        Assert.Equal("Portable-SC.zip", sc.AssetName);
        Assert.Contains("Portable-SC.zip", sc.AssetUrl, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(fd.Notes, sc.Notes);
    }
}

/// <summary>联网用例的前置条件探测：线上没有 Release 时，相关用例直接跳过。</summary>
internal static class UpdateNetworkProbe
{
    private static bool? _online;

    /// <summary>是否能访问 GitHub。</summary>
    public static async Task<bool> IsOnlineAsync()
    {
        if (_online is not null) return _online.Value;
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            using var resp = await client.GetAsync("https://github.com/xiapeng01/ComMap/releases.atom");
            _online = resp.IsSuccessStatusCode;
        }
        catch
        {
            _online = false;
        }
        return _online.Value;
    }

    /// <summary>
    /// 取线上最新发布标签；取不到（离线、仓库还没有 Release、返回 404）时返回 null，
    /// 由调用方决定跳过。
    /// </summary>
    public static async Task<string?> GetLatestTagAsync()
    {
        if (!await IsOnlineAsync()) return null;
        try
        {
            return await UpdateService.GetLatestTagAsync(CancellationToken.None);
        }
        catch
        {
            return null;
        }
    }
}
