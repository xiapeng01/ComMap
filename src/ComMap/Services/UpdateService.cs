using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32;

namespace ComMap.Services;

/// <summary>版本检查的结果。</summary>
public sealed class UpdateInfo
{
    /// <summary>发布标签，如 v0.1.9848.14499（带 v 前缀，拼 URL 时直接可用）。</summary>
    public string Tag { get; init; } = "";

    /// <summary>解析出的版本号。</summary>
    public Version Version { get; init; } = new(0, 0);

    /// <summary>便携包下载地址；为空表示没定位到便携包（只能提示手动下载）。</summary>
    public string AssetUrl { get; init; } = "";

    /// <summary>便携包文件名。</summary>
    public string AssetName { get; init; } = "";

    /// <summary>便携包大小（字节），未知为 0。</summary>
    public long AssetSize { get; init; }

    /// <summary>期望的 SHA-256（小写十六进制）；为空表示没有可用的校验和。</summary>
    public string? Sha256 { get; init; }

    /// <summary>发布说明页面。</summary>
    public string ReleaseUrl { get; init; } = "";

    /// <summary>更新说明（纯文本，可能为空）。</summary>
    public string Notes { get; init; } = "";

    /// <summary>是否使用自带运行时的便携包。</summary>
    public bool SelfContained { get; init; }
}

/// <summary>版本检查的状态。</summary>
public enum UpdateCheckState
{
    /// <summary>尚未检查。</summary>
    Unknown,

    /// <summary>未联网（或无法访问 GitHub）。</summary>
    Offline,

    /// <summary>已是最新版本。</summary>
    UpToDate,

    /// <summary>发现新版本。</summary>
    UpdateAvailable,

    /// <summary>检查过程出错。</summary>
    Failed
}

/// <summary>无法访问 GitHub（多半是没联网）。</summary>
internal sealed class UpdateOfflineException : Exception
{
    public UpdateOfflineException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>权限不足导致升级无法执行（如 UAC 被拒、被安全策略拦截）。</summary>
public sealed class UpdatePermissionException : Exception
{
    public UpdatePermissionException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>
/// 自动升级服务：从 GitHub Releases 检测新版本、下载便携包、校验后由升级助手覆盖程序目录完成升级。
///
/// 版本检测刻意不走 GitHub API（未认证配额只有 60 次/小时且按出口 IP 计，
/// 共享出口的办公网很容易被打满），而是请求 releases/latest 并读取 302 跳转里的标签，
/// 该路径不限流；API 只作为取发布说明与旧版资产列表的补充，取不到也不影响升级。
/// </summary>
internal static class UpdateService
{
    private const string Owner = "xiapeng01";
    private const string Repo = "ComMap";
    private const string UserAgent = "ComMap";

    /// <summary>便携包名：解压即用，不写注册表（CI 固定命名）。</summary>
    private const string FdZip = "Portable-FD.zip";

    /// <summary>自带运行时的便携包名（CI 固定命名）。</summary>
    private const string ScZip = "Portable-SC.zip";

    /// <summary>校验和文件（CI 固定命名）。</summary>
    private const string SumsAsset = "SHA256SUMS.txt";

    /// <summary>程序主文件名（发布产物与安装包内一致）。</summary>
    public const string AppExeName = "ComMap.exe";

    private static readonly string ReleasesBase = $"https://github.com/{Owner}/{Repo}/releases";

    /// <summary>发布订阅源：携带发布说明正文，且不受 GitHub API 的每小时配额限制。</summary>
    private static readonly string AtomFeed = $"https://github.com/{Owner}/{Repo}/releases.atom";

    /// <summary>
    /// 卸载注册表键（HKCU，用户级安装）。ComMap 有 FD / SC 两个变体，各写一个键；
    /// 这里两个都列出来，读取时按「安装目录是否等于当前程序目录」来判定命中哪一个。
    /// </summary>
    private static readonly string[] UninstallKeys =
    {
        @"Software\Microsoft\Windows\CurrentVersion\Uninstall\ComMap-FrameworkDependent",
        @"Software\Microsoft\Windows\CurrentVersion\Uninstall\ComMap-SelfContained",
    };

    /// <summary>检测版本用：不跟随重定向，靠 302 的 Location 拿到最新标签。</summary>
    private static readonly HttpClient TagClient =
        CreateClient(allowRedirect: false, timeout: TimeSpan.FromSeconds(15));

    /// <summary>下载用：跟随重定向（GitHub 资产地址会 302 到对象存储），超时给足。</summary>
    private static readonly HttpClient DownloadClient =
        CreateClient(allowRedirect: true, timeout: TimeSpan.FromMinutes(15));

    private static HttpClient CreateClient(bool allowRedirect, TimeSpan timeout) => new(new HttpClientHandler
    {
        AllowAutoRedirect = allowRedirect,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
    })
    { Timeout = timeout };

    /// <summary>
    /// 当前程序版本。
    ///
    /// 必须取 FileVersion（发布版本）而不是程序集版本：ComMap 的 AssemblyVersion 第四段是
    /// 「当日秒数 / 2」（.NET 程序集版本段上限 65535），与安装包、Release 标签用的
    /// FileVersion 不是同一个数。拿 AssemblyVersion 比较会永远判定「已是最新」。
    /// </summary>
    public static Version CurrentVersion { get; } = ResolveCurrentVersion();

    private static Version ResolveCurrentVersion()
    {
        var assembly = typeof(UpdateService).Assembly;
        var text = assembly.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version;
        if (string.IsNullOrWhiteSpace(text))
            text = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (string.IsNullOrWhiteSpace(text)) text = assembly.GetName().Version?.ToString();
        if (string.IsNullOrWhiteSpace(text)) return new Version(0, 0);

        // 去掉 SourceLink 之类的附加后缀，只保留纯版本号
        var cut = text.IndexOfAny(['+', '-']);
        if (cut > 0) text = text[..cut];
        return Version.TryParse(text, out var version) ? version : new Version(0, 0);
    }

    /// <summary>本机安装信息。</summary>
    private sealed class InstallInfo
    {
        public string? Location;
        public bool SelfContained;
        public bool Installed;
    }

    private static InstallInfo? installInfo;

    /// <summary>读取本机安装信息（注册表 → 目录内容）；读取失败时按「未安装」处理。</summary>
    private static InstallInfo GetInstallInfo()
    {
        if (installInfo is not null) return installInfo;
        var info = new InstallInfo();
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            try
            {
                using var hk = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, view);
                foreach (var keyName in UninstallKeys)
                {
                    using var sub = hk.OpenSubKey(keyName);
                    if (sub is null) continue;
                    var location = sub.GetValue("InstallLocation") as string;
                    if (string.IsNullOrWhiteSpace(location) || !Directory.Exists(location)) continue;
                    info.Location = location;
                    info.Installed = true;
                    // 安装程序写入的种类标记（FD=不含运行时 / SC=自带运行时）
                    var kind = sub.GetValue("InstallKind") as string;
                    info.SelfContained = !string.IsNullOrWhiteSpace(kind)
                        ? kind.Trim().Equals("SC", StringComparison.OrdinalIgnoreCase)
                        // 旧版本没有标记：按目录内容判断（自带运行时会多出 System.Private.CoreLib.dll）
                        : File.Exists(Path.Combine(location, "System.Private.CoreLib.dll"));
                    break;
                }
                if (info.Installed) break;
            }
            catch (Exception ex)
            {
                UpdateLogger.Warning($"读取安装信息失败：{ex.Message}", nameof(GetInstallInfo));
            }
        }
        installInfo = info;
        return info;
    }

    /// <summary>
    /// 当前运行的这个实例是否就是「注册表记录的那份安装」。
    ///
    /// 只看「本机装过没有」是不够的：装过安装包的用户再下载便携包解压使用，
    /// 那个便携副本并不是安装态。因此要比对当前 exe 所在目录。
    /// </summary>
    private static bool RunningFromInstallLocation()
    {
        var info = GetInstallInfo();
        if (!info.Installed || string.IsNullOrEmpty(info.Location)) return false;
        try
        {
            var app = Path.GetFullPath(AppDirectory).TrimEnd(Path.DirectorySeparatorChar);
            var location = Path.GetFullPath(info.Location).TrimEnd(Path.DirectorySeparatorChar);
            return string.Equals(app, location, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            UpdateLogger.Warning($"判断部署方式失败：{ex.Message}", nameof(RunningFromInstallLocation));
            return false;
        }
    }

    /// <summary>当前运行的这个实例是否处于安装态（即从注册表记录的安装目录启动）。</summary>
    public static bool IsInstalled => RunningFromInstallLocation();

    /// <summary>
    /// 当前运行的这个实例是否自带运行时。
    /// 按程序目录内容判断最准确：自包含发布会带上 System.Private.CoreLib.dll，框架依赖版不会。
    /// </summary>
    public static bool UsesSelfContained =>
        File.Exists(Path.Combine(AppDirectory, "System.Private.CoreLib.dll"));

    /// <summary>程序所在目录（便携部署时，用户解压出来的那个目录）。</summary>
    public static string AppDirectory
    {
        get
        {
            var dir = Path.GetDirectoryName(Environment.ProcessPath);
            return string.IsNullOrEmpty(dir) ? AppContext.BaseDirectory : dir;
        }
    }

    /// <summary>程序目录是否可写（便携部署的特征）。</summary>
    public static bool AppDirectoryWritable
    {
        get
        {
            try
            {
                var dir = AppDirectory;
                if (!Directory.Exists(dir)) return false;
                // 实际建一个临时文件比读 ACL 可靠：只读 ACL 也可能放行新建
                var probe = Path.Combine(dir, $".wtest-{Environment.ProcessId}.tmp");
                using var fs = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1,
                    FileOptions.DeleteOnClose);
                fs.WriteByte(0);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>升级时的操作方式。无论哪种方式，下载的资产都是便携 ZIP；区别只在于覆盖程序目录时需要不需要管理员权限。</summary>
    public enum UpgradeMethod
    {
        /// <summary>无法自动升级（程序目录不可写，且无法提权）。</summary>
        None,

        /// <summary>安装态：用 ZIP 解压覆盖，助手需提权（弹一次 UAC）。</summary>
        Installer,

        /// <summary>便携态：用 ZIP 解压覆盖，目录可写，不需要管理员权限。</summary>
        Portable,
    }

    /// <summary>当前可用的升级方式。</summary>
    public static UpgradeMethod CurrentUpgradeMethod
    {
        get
        {
            // 目录可写 → 直接覆盖即可，全程免 UAC。
            // ComMap 默认装在 %LOCALAPPDATA%，属于这一类（用户级安装，不该弹 UAC）。
            if (AppDirectoryWritable) return UpgradeMethod.Portable;
            // 目录不可写，但确实是注册表记录的安装目录 → 提权覆盖（弹一次 UAC）
            if (IsInstalled) return UpgradeMethod.Installer;
            return UpgradeMethod.None;
        }
    }

    /// <summary>
    /// 检查是否有新版本。
    /// preferSelfContained 为 null 时按本机安装情况自动判断。
    /// </summary>
    public static async Task<(UpdateCheckState State, UpdateInfo? Info)> CheckAsync(
        bool? preferSelfContained, CancellationToken ct)
    {
        try
        {
            var tag = await GetLatestTagAsync(ct).ConfigureAwait(false);
            // 仓库还没有任何 Release 时取不到标签：这属于「没有新版本」，不是错误。
            if (tag is null) return (UpdateCheckState.UpToDate, null);
            var version = ParseTagVersion(tag);
            if (version is null)
            {
                UpdateLogger.Warning($"无法解析发布标签：{tag}", nameof(CheckAsync));
                return (UpdateCheckState.Failed, null);
            }
            // 已是最新也要留痕：否则「没检查」与「检查了但无更新」在日志里无法区分
            if (version <= CurrentVersion)
            {
                UpdateLogger.Info($"检查新版本：已是最新（当前 {CurrentVersion}，线上 {version}）", nameof(CheckAsync));
                return (UpdateCheckState.UpToDate, null);
            }

            var selfContained = preferSelfContained ?? UsesSelfContained;
            var info = await ResolveAsync(tag, version, selfContained, ct).ConfigureAwait(false);
            UpdateLogger.Info($"发现新版本 {version}（当前 {CurrentVersion}）", nameof(CheckAsync));
            return (UpdateCheckState.UpdateAvailable, info);
        }
        catch (UpdateOfflineException ex)
        {
            UpdateLogger.Info($"检查新版本失败（可能未联网）：{ex.Message}", nameof(CheckAsync));
            return (UpdateCheckState.Offline, null);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            UpdateLogger.Exception("检查新版本失败", ex, nameof(CheckAsync));
            return (UpdateCheckState.Failed, null);
        }
    }

    /// <summary>
    /// 取最新发布标签：请求 releases/latest 并读取 302 跳转目标。
    /// 该接口不限流，且比 API 轻得多。
    /// </summary>
    internal static async Task<string?> GetLatestTagAsync(CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Head, $"{ReleasesBase}/latest");
            req.Headers.UserAgent.ParseAdd(UserAgent);
            using var resp = await TagClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            if (resp.StatusCode != HttpStatusCode.Found && resp.StatusCode != HttpStatusCode.MovedPermanently)
            {
                UpdateLogger.Warning($"获取最新版本失败：HTTP {(int)resp.StatusCode}", nameof(GetLatestTagAsync));
                return null;
            }
            var location = resp.Headers.Location;
            if (location is null) return null;
            var segments = location.Segments;
            if (segments.Length == 0) return null;

            // 只有跳到 /releases/tag/{tag} 才说明存在正式发布。
            // 仓库还没有任何 Release 时，GitHub 会把 /releases/latest 重定向到 /releases 列表页，
            // 此时取到的最后一段是 "releases"，把它当标签会拼出 "vreleases" 这样的假地址。
            // 注意 Uri.Segments 里每一段都带尾部斜杠（"tag/" 而非 "tag"），比较时要去掉。
            var tagIndex = Array.FindIndex(segments, s =>
                s.TrimEnd('/').Equals("tag", StringComparison.OrdinalIgnoreCase));
            if (tagIndex < 0 || tagIndex + 1 >= segments.Length)
            {
                UpdateLogger.Info("仓库当前没有正式发布（releases/latest 未跳转到具体标签）", nameof(GetLatestTagAsync));
                return null;
            }

            var last = segments[tagIndex + 1].TrimEnd('/');
            if (last.Length == 0) return null;
            // 必须保留 v 前缀：下载地址、发布页地址、API 的 releases/tags/{tag} 都以它为准，剥掉会 404
            var tag = NormalizeTag(last);
            UpdateLogger.Info($"获取最新发布标签：{tag}", nameof(GetLatestTagAsync));
            return tag;
        }
        catch (HttpRequestException ex)
        {
            throw new UpdateOfflineException(ex.Message, ex);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new UpdateOfflineException("连接 GitHub 超时", new TimeoutException());
        }
    }

    /// <summary>归一化发布标签：统一带 v 前缀（小写）。各处拼 URL 都依赖这个形式，混用会导致地址 404。</summary>
    internal static string NormalizeTag(string tag)
    {
        var text = tag.Trim();
        if (text.Length == 0) return text;
        return text.StartsWith("v", StringComparison.OrdinalIgnoreCase) ? "v" + text[1..] : "v" + text;
    }

    /// <summary>
    /// 把发布标签解析成版本号（标签形如 v0.1.9848.14499，也可不带 v）。
    /// CI 在标签冲突时会追加 ".运行号"（五段），这里只取前四段。
    /// </summary>
    internal static Version? ParseTagVersion(string tag)
    {
        var text = tag.Trim();
        if (text.StartsWith("v", StringComparison.OrdinalIgnoreCase)) text = text[1..];
        var parts = text.Split('.');
        if (parts.Length > 4) text = string.Join('.', parts[..4]);
        return Version.TryParse(text, out var version) ? version : null;
    }

    /// <summary>自动升级统一使用便携 ZIP：无论安装态还是便携态，都下载同一份便携包。</summary>
    private static string PreferredAssetName(bool selfContained) => selfContained ? ScZip : FdZip;

    /// <summary>
    /// 候选资产顺序：只包含便携 ZIP，绝不回退到安装包。
    /// 先取用户选定的运行时类型，再退到另一种类型的 ZIP。
    /// </summary>
    internal static List<string> AssetCandidates(bool selfContained)
    {
        return new List<string>(selfContained
            ? new[] { ScZip, FdZip }
            : new[] { FdZip, ScZip });
    }

    /// <summary>定位便携包并收集校验和与发布说明。</summary>
    internal static async Task<UpdateInfo> ResolveAsync(string tag, Version version, bool selfContained, CancellationToken ct)
    {
        // 统一成带 v 前缀的形式：调用方可能传入不带 v 的标签，拼出的地址会 404
        tag = NormalizeTag(tag);
        var assetName = PreferredAssetName(selfContained);
        var url = $"{ReleasesBase}/download/{tag}/{assetName}";
        long size = 0;
        string? digest = null;
        var notes = "";
        var apiQueried = false;

        // 校验和清单同时回答两个问题：资产是否存在、校验和是多少。
        // 它与发布资产同目录发布，取它不受 GitHub API 限流影响，
        // 也不像 HEAD 探测那样会因为一次网络抖动就误判「资产不存在」。
        var sums = await FetchSumsAsync(tag, ct).ConfigureAwait(false);

        var candidates = AssetCandidates(selfContained);
        var listed = false;
        foreach (var name in candidates)
        {
            if (sums is not null && sums.TryGetValue(name, out var hash))
            {
                assetName = name;
                url = $"{ReleasesBase}/download/{tag}/{name}";
                digest = hash;
                listed = true;
                break;
            }
        }

        if (listed)
        {
            // 清单里有这个资产，说明它确实发布过：地址可以直接用。
            // 文件大小只影响界面显示，取不到不影响升级
            var (_, probeSize) = await ProbeAssetAsync(url, ct).ConfigureAwait(false);
            size = probeSize;
        }
        else
        {
            // 清单里没有（多为旧版本发布）：退回 API 查资产列表
            var api = await QueryReleaseAsync(tag, ct).ConfigureAwait(false);
            apiQueried = true;
            notes = api?.Notes ?? "";
            var asset = api is null ? null : PickAsset(api.Assets, selfContained);
            if (asset is null)
            {
                UpdateLogger.Warning($"未能定位便携包：{tag}", nameof(ResolveAsync));
                url = "";
                assetName = "";
            }
            else
            {
                url = asset.Url;
                assetName = asset.Name;
                size = asset.Size;
                digest = asset.Digest;
            }
        }

        // 发布说明：优先取订阅源（不受 API 配额限制），取不到再问 API
        if (notes.Length == 0)
        {
            notes = await FetchNotesFromAtomAsync(tag, ct).ConfigureAwait(false);
            if (notes.Length == 0 && !apiQueried)
            {
                var api2 = await QueryReleaseAsync(tag, ct).ConfigureAwait(false);
                notes = api2?.Notes ?? "";
            }
        }

        return new UpdateInfo
        {
            Tag = tag,
            Version = version,
            AssetUrl = url,
            AssetName = assetName,
            AssetSize = size,
            Sha256 = digest,
            ReleaseUrl = $"{ReleasesBase}/tag/{tag}",
            Notes = notes,
            SelfContained = selfContained,
        };
    }

    /// <summary>探测资产是否存在，并取回文件大小。</summary>
    private static async Task<(bool Exists, long Size)> ProbeAssetAsync(string url, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Head, url);
            req.Headers.UserAgent.ParseAdd(UserAgent);
            using var resp = await DownloadClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                // 记录状态码与地址：地址拼错（如少了 v 前缀）时只有这两条能定位问题
                UpdateLogger.Warning($"探测便携包失败：HTTP {(int)resp.StatusCode} {url}", nameof(ProbeAssetAsync));
                return (false, 0);
            }
            return (true, resp.Content.Headers.ContentLength ?? 0);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            UpdateLogger.Warning($"探测便携包失败：{ex.Message} {url}", nameof(ProbeAssetAsync));
            return (false, 0);
        }
    }

    internal sealed class AssetApi
    {
        public string Name = "";
        public string Url = "";
        public long Size;
        public string? Digest;
    }

    internal sealed class ReleaseApi
    {
        public List<AssetApi> Assets = new();
        public string Notes = "";
    }

    /// <summary>
    /// 从 releases.atom 取指定标签的发布说明。
    /// 订阅源不受 GitHub API 的每小时配额限制（未认证 API 只有 60 次/小时，
    /// 共享出口的办公网很容易被打满），因此作为 API 之外的补充来源。
    /// </summary>
    internal static async Task<string> FetchNotesFromAtomAsync(string tag, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, AtomFeed);
            req.Headers.UserAgent.ParseAdd(UserAgent);
            using var resp = await TagClient.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return "";
            var xml = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            // 用 XML 解析而不是正则：发布说明是 HTML 转义后的正文，正则容易拆错
            var doc = System.Xml.Linq.XDocument.Parse(xml);
            System.Xml.Linq.XNamespace atom = "http://www.w3.org/2005/Atom";
            foreach (var entry in doc.Descendants(atom + "entry"))
            {
                var link = entry.Element(atom + "link")?.Attribute("href")?.Value;
                if (link is null) continue;
                // 链接形如 .../releases/tag/v0.1.9848.16334
                var linkTag = link.Split('/').LastOrDefault() ?? "";
                if (!linkTag.Equals(NormalizeTag(tag), StringComparison.OrdinalIgnoreCase)) continue;

                var content = entry.Element(atom + "content")?.Value ?? "";
                // 正文是 HTML 转义的，取出后反转义并去掉标签
                return System.Net.WebUtility.HtmlDecode(StripHtml(content)).Trim();
            }
            return "";
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            UpdateLogger.Warning($"获取发布说明失败：{ex.Message}", nameof(FetchNotesFromAtomAsync));
            return "";
        }
    }

    /// <summary>去掉 HTML 标签，只保留可读文本（换行保留为换行）。</summary>
    private static string StripHtml(string html)
    {
        if (string.IsNullOrEmpty(html)) return "";
        var sb = new System.Text.StringBuilder(html.Length);
        var inTag = false;
        foreach (var ch in html)
        {
            if (ch == '<') { inTag = true; continue; }
            if (ch == '>') { inTag = false; sb.Append(' '); continue; }
            if (!inTag) sb.Append(ch);
        }
        return System.Text.RegularExpressions.Regex.Replace(sb.ToString(), @"[ \t]+", " ");
    }

    /// <summary>查询 Release 详情（资产列表 + 发布说明）。失败返回 null，不影响主流程。</summary>
    internal static async Task<ReleaseApi?> QueryReleaseAsync(string tag, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get,
                $"https://api.github.com/repos/{Owner}/{Repo}/releases/tags/{NormalizeTag(tag)}");
            req.Headers.UserAgent.ParseAdd(UserAgent);
            req.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var resp = await TagClient.SendAsync(req, ct).ConfigureAwait(false);
            // 403 = 触发未认证限流；404 = 标签不存在；都按「没有详情」处理
            if (!resp.IsSuccessStatusCode) return null;
            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var result = new ReleaseApi
            {
                Notes = root.TryGetProperty("body", out var body) ? body.GetString() ?? "" : "",
            };
            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in assets.EnumerateArray())
                {
                    var name = item.TryGetProperty("name", out var n) ? n.GetString() : null;
                    var url = item.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
                    if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(url)) continue;
                    var digest = item.TryGetProperty("digest", out var d) ? d.GetString() : null;
                    // GitHub 现在直接给出 "sha256:xxxx"，省得自己算
                    if (!string.IsNullOrEmpty(digest) &&
                        digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                    {
                        digest = digest[7..];
                    }
                    result.Assets.Add(new AssetApi
                    {
                        Name = name,
                        Url = url,
                        Size = item.TryGetProperty("size", out var s) && s.TryGetInt64(out var size) ? size : 0,
                        Digest = digest,
                    });
                }
            }
            return result;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            UpdateLogger.Warning($"查询 Release 详情失败：{ex.Message}", nameof(QueryReleaseAsync));
            return null;
        }
    }

    /// <summary>从资产列表里挑出对应类型的便携包（只认 ZIP，不认安装包）。</summary>
    private static AssetApi? PickAsset(List<AssetApi> assets, bool selfContained)
    {
        foreach (var name in AssetCandidates(selfContained))
        {
            var hit = assets.FirstOrDefault(a =>
                a.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (hit is not null) return hit;
        }
        return null;
    }

    /// <summary>
    /// 取 SHA256SUMS.txt 的全部条目（文件名 → 校验和）。
    /// 该文件与发布资产同目录发布，用它做「资产是否存在」的判据比 HEAD 探测更可靠：
    /// HEAD 只是一次探测请求，网络抖动就会误判为不存在；而 sums 文件里列出了资产，
    /// 就说明资产确实发布过。返回 null 表示取不到（文件不存在或网络失败）。
    /// </summary>
    internal static async Task<Dictionary<string, string>?> FetchSumsAsync(string tag, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{ReleasesBase}/download/{tag}/{SumsAsset}");
            req.Headers.UserAgent.ParseAdd(UserAgent);
            using var resp = await DownloadClient.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                // 404 表示该发布没有 sums 文件（旧版本发布没有这个资产），属正常情况
                if ((int)resp.StatusCode != 404)
                {
                    UpdateLogger.Warning($"获取校验和清单失败：HTTP {(int)resp.StatusCode} {req.RequestUri}",
                        nameof(FetchSumsAsync));
                }
                return null;
            }
            var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in text.Split('\n'))
            {
                var parts = raw.Trim().Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2) continue;
                var hash = parts[0].Trim();
                var name = parts[1].Trim().TrimStart('*');
                if (hash.Length == 0 || name.Length == 0) continue;
                map[name] = hash.ToLowerInvariant();
            }
            return map.Count > 0 ? map : null;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            UpdateLogger.Warning($"获取校验和清单失败：{ex.Message}", nameof(FetchSumsAsync));
            return null;
        }
    }

    /// <summary>
    /// 切换便携包类型时使用：只换包名、地址与校验和，
    /// 不重新查发布说明（说明与包类型无关）。
    /// </summary>
    internal static async Task<UpdateInfo> ResolveVariantAsync(
        UpdateInfo source, bool selfContained, CancellationToken ct)
    {
        var tag = NormalizeTag(source.Tag);
        var assetName = PreferredAssetName(selfContained);
        var url = $"{ReleasesBase}/download/{tag}/{assetName}";
        long size = 0;
        string? digest = null;

        var sums = await FetchSumsAsync(tag, ct).ConfigureAwait(false);
        // 与主流程一致：首选没有就换另一种格式
        var candidates = AssetCandidates(selfContained);
        foreach (var name in candidates)
        {
            if (sums is null || !sums.TryGetValue(name, out var hash)) continue;
            assetName = name;
            url = $"{ReleasesBase}/download/{tag}/{name}";
            digest = hash;
            var (_, probeSize) = await ProbeAssetAsync(url, ct).ConfigureAwait(false);
            size = probeSize;
            break;
        }

        return new UpdateInfo
        {
            Tag = tag,
            Version = source.Version,
            AssetUrl = url,
            AssetName = assetName,
            AssetSize = size,
            Sha256 = digest,
            ReleaseUrl = source.ReleaseUrl,
            Notes = source.Notes,
            SelfContained = selfContained,
        };
    }

    /// <summary>下载便携包到临时目录，返回本地路径。</summary>
    public static async Task<string> DownloadAsync(
        UpdateInfo info, IProgress<double>? progress, CancellationToken ct)
    {
        if (info.AssetUrl.Length == 0) throw new InvalidOperationException("未定位到便携包地址");
        var dir = Path.Combine(Path.GetTempPath(), "ComMap", "update", info.Version.ToString());
        Directory.CreateDirectory(dir);
        var fileName = info.AssetName.Length > 0 ? info.AssetName : "Portable.zip";
        var path = Path.Combine(dir, fileName);

        using var req = new HttpRequestMessage(HttpMethod.Get, info.AssetUrl);
        req.Headers.UserAgent.ParseAdd(UserAgent);
        using var resp = await DownloadClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            throw new IOException($"下载失败：HTTP {(int)resp.StatusCode}");
        }

        var total = resp.Content.Headers.ContentLength ?? 0;
        await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var dst = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);
        var buffer = new byte[81920];
        long done = 0;
        int read;
        while ((read = await src.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
        {
            await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            done += read;
            progress?.Report(total > 0 ? (double)done / total : 0);
        }
        progress?.Report(1);
        return path;
    }

    /// <summary>校验文件 SHA-256。</summary>
    public static bool VerifySha256(string path, string expected)
    {
        using var sha = SHA256.Create();
        using var fs = File.OpenRead(path);
        var hash = sha.ComputeHash(fs);
        var hex = Convert.ToHexString(hash).ToLowerInvariant();
        return string.Equals(hex, expected.Trim().ToLowerInvariant(), StringComparison.Ordinal);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool DeleteFileW(string lpFileName);

    /// <summary>
    /// 去掉下载文件的「来自互联网」标记。
    /// 不去掉的话，运行助手时 Windows 会弹出 SmartScreen 警告甚至直接拦截。
    /// </summary>
    public static void UnblockFile(string path)
    {
        try
        {
            DeleteFileW(path + ":Zone.Identifier");
        }
        catch (Exception ex)
        {
            UpdateLogger.Warning($"去除下载标记失败：{ex.Message}", nameof(UnblockFile));
        }
    }

    /// <summary>
    /// 把便携包解压到暂存目录。
    /// 解压产物不能直接解压到程序目录：运行中的 exe/dll 被占用，会写入失败或写坏文件。
    /// </summary>
    public static string ExtractZip(string zipPath, string targetDir)
    {
        Directory.CreateDirectory(targetDir);
        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries)
        {
            // 防止 Zip Slip：条目名里带 .. 的能写到目标目录之外
            var dest = Path.GetFullPath(Path.Combine(targetDir, entry.FullName));
            var root = Path.GetFullPath(targetDir);
            if (!dest.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException($"压缩包条目路径非法：{entry.FullName}");
            }

            if (string.IsNullOrEmpty(entry.Name))
            {
                // 目录条目
                Directory.CreateDirectory(dest);
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            entry.ExtractToFile(dest, overwrite: true);
        }
        return targetDir;
    }

    /// <summary>
    /// 把暂存目录的文件复制到程序目录（覆盖旧文件）。
    /// 只在主程序退出后执行，由升级助手进程调用。
    /// </summary>
    public static int CopyOverDirectory(string sourceDir, string targetDir)
    {
        if (!Directory.Exists(sourceDir)) throw new DirectoryNotFoundException(sourceDir);
        Directory.CreateDirectory(targetDir);
        var count = 0;
        foreach (var file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(sourceDir, file);
            var dest = Path.Combine(targetDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(file, dest, overwrite: true);
            count++;
        }
        return count;
    }

    /// <summary>
    /// 启动升级助手：它会等待本进程退出后覆盖程序目录，并拉起新版本。
    /// 便携部署目录可写，助手普通启动即可；安装态目录不可写时，
    /// 需要以 runas 启动助手（弹一次 UAC）才能覆盖。
    /// 用户拒绝或被策略拦截时抛出 <see cref="UpdatePermissionException"/>，
    /// 由界面给出中文可操作提示，而不是抛原始 Win32 错误。
    /// </summary>
    public static void LaunchUpdateHelper(string stagingDir, string targetDir)
    {
        var elevated = CurrentUpgradeMethod == UpgradeMethod.Installer;
        var psi = BuildHelperStartInfo(stagingDir, targetDir, elevated);
        try
        {
            using var process = Process.Start(psi);
            UpdateLogger.Info($"已启动升级助手：{psi.FileName}（{stagingDir} -> {targetDir}，提权={elevated}）",
                nameof(LaunchUpdateHelper));
        }
        catch (Win32Exception ex)
        {
            // 1223 = 用户取消了 UAC；5 = 权限不足或被安全策略拦截
            UpdateLogger.Error($"启动升级助手失败：{ex.Message}", nameof(LaunchUpdateHelper));
            throw new UpdatePermissionException(
                ex.NativeErrorCode == 1223
                    ? "已取消管理员授权，升级未执行。程序目录位于受保护位置，覆盖文件需要管理员权限。"
                    : "无法启动升级助手（需要管理员权限）。若被安全软件拦截，请允许其运行后再试。",
                ex);
        }
    }

    /// <summary>
    /// 构造升级助手的启动参数。单独拆出来便于断言「安装态必须 runas、便携态不得提权」，
    /// 这类断言不需要真的弹 UAC。
    /// </summary>
    internal static ProcessStartInfo BuildHelperStartInfo(
        string stagingDir, string targetDir, bool elevated)
    {
        // 助手必须用「暂存目录里的新版 exe」启动，不能用当前程序：
        // 运行中的 exe/dll 会被系统锁定（无法覆盖、无法删除），
        // 助手若也从程序目录启动，它自己就占着那些文件，
        // 等主进程退出后照样覆盖失败。暂存目录里的新版 exe 与目标目录无关，覆盖时不会互相占用。
        var exe = Path.Combine(stagingDir, AppExeName);
        if (!File.Exists(exe))
        {
            throw new IOException($"便携包缺少主程序 {AppExeName}，无法完成升级");
        }

        // 把主进程号一并传过去：助手按 PID 精确等待本进程退出，
        // 比按进程名判断可靠（不会把别的实例算进来）
        var self = Environment.ProcessId;
        var arguments = $"{UpdateHelper.ArgName} \"{stagingDir}\" \"{targetDir}\" {self}";
        if (elevated) arguments += " " + UpdateHelper.ElevatedArg;

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = arguments,
            // runas 必须走 ShellExecute；普通启动则绕开 shell，避免多出一个空窗口
            UseShellExecute = elevated,
            WorkingDirectory = stagingDir,
            CreateNoWindow = true,
        };
        if (elevated) psi.Verb = "runas";
        return psi;
    }
}
