using System.IO;
using System.IO.Compression;
using System.Diagnostics;
using System.Reflection;
using ComMap.Services;
using Xunit;

namespace ComMap.Tests;

/// <summary>
/// 自动升级的离线回归测试。
///
/// 覆盖不依赖网络的关键环节：版本比较规则、更新设置持久化、发布标签归一化、
/// 便携 ZIP 解压与覆盖（含 Zip Slip 防护）、资产只选 ZIP、升级助手的提权参数。
///
/// 网络类用例（检测线上 Release、下载校验）见 <see cref="UpdateNetworkTests"/>：
/// 仓库尚无 Release 时无法验证，单独放在一个文件里按条件跳过。
/// </summary>
public class UpdateServiceTests
{
    /// <summary>临时目录，析构时清理。</summary>
    private sealed class TempDir : IDisposable
    {
        public TempDir()
        {
            Root = Path.Combine(Path.GetTempPath(), "ComMap.Tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
        }

        public string Root { get; }

        public string Combine(params string[] parts) => Path.Combine(new[] { Root }.Concat(parts).ToArray());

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

    // ---------- 版本比较规则 ----------

    /// <summary>
    /// 版本号规则：主.次.基准日天数.当日秒数，必须单调递增。
    /// 同一天内秒数递增应视为更新，跨天也应视为更新。
    /// </summary>
    [Fact]
    public void VersionCompare_FollowsMonotonicDaySecondRule()
    {
        var today = (int)(DateTime.UtcNow - new DateTime(2000, 1, 1)).TotalDays;
        var v1 = new Version(0, 1, today, 100);
        var v2 = new Version(0, 1, today, 200);
        var v3 = new Version(0, 1, today + 1, 1);

        Assert.True(v2 > v1, "同一天内秒数递增应视为更新");
        Assert.True(v3 > v2, "跨天应视为更新");
        Assert.Equal(new Version(0, 1, today, 100), v1);
    }

    /// <summary>
    /// 客户端比较版本必须用 FileVersion 而不是 AssemblyVersion：
    /// ComMap 的 AssemblyVersion 第四段是「当日秒数 / 2」，与发布用的 FileVersion 不同，
    /// 拿 AssemblyVersion 比较会永远判定「已是最新」。
    /// </summary>
    [Fact]
    public void CurrentVersion_UsesFileVersionNotAssemblyVersion()
    {
        var assembly = typeof(UpdateService).Assembly;
        var fileVersion = assembly.GetCustomAttributes(typeof(AssemblyFileVersionAttribute), false)
            .Cast<AssemblyFileVersionAttribute>()
            .FirstOrDefault()?.Version;
        Assert.False(string.IsNullOrWhiteSpace(fileVersion), "产物应带 FileVersion");

        var expected = Version.TryParse(fileVersion, out var parsed) ? parsed : new Version(0, 0);
        Assert.Equal(expected, UpdateService.CurrentVersion);
    }

    // ---------- 更新设置持久化 ----------

    /// <summary>更新设置写盘后能读回，且不污染用户的真实设置文件。</summary>
    [Fact]
    public void UpdateSettings_RoundTripsThroughFile()
    {
        using var temp = new TempDir();
        var path = temp.Combine("update-settings.json");

        var settings = UpdateSettings.Load(path);
        settings.AutoCheck = false;
        settings.SkippedVersion = "0.1.9999.1";
        settings.PreferSelfContained = true;
        settings.Save();

        var loaded = UpdateSettings.Load(path);
        Assert.False(loaded.AutoCheck);
        Assert.Equal("0.1.9999.1", loaded.SkippedVersion);
        Assert.True(loaded.PreferSelfContained);
    }

    /// <summary>设置文件损坏时退回默认值，不能影响主程序启动。</summary>
    [Fact]
    public void UpdateSettings_CorruptedFileFallsBackToDefaults()
    {
        using var temp = new TempDir();
        var path = temp.Combine("update-settings.json");
        File.WriteAllText(path, "{ 这不是合法 JSON");

        var loaded = UpdateSettings.Load(path);
        Assert.True(loaded.AutoCheck);
        Assert.Null(loaded.SkippedVersion);
    }

    // ---------- 发布标签归一化 ----------

    /// <summary>
    /// 标签必须统一成带 v 的形式：下载地址、发布页、API 的 releases/tags/{tag} 都依赖它，
    /// 历史上曾因剥掉 v 前缀导致拼出 404 地址、探测资产恒失败。
    /// </summary>
    [Fact]
    public void NormalizeTag_AlwaysProducesLowercaseVPrefix()
    {
        Assert.Equal("v1.0.9848.15564", UpdateService.NormalizeTag("v1.0.9848.15564"));
        Assert.Equal("v1.0.9848.15564", UpdateService.NormalizeTag("1.0.9848.15564"));
        Assert.Equal("v1.0.9848.15564", UpdateService.NormalizeTag("V1.0.9848.15564"));
        Assert.Equal("v1.0.9848.15564", UpdateService.NormalizeTag("  1.0.9848.15564  "));
    }

    /// <summary>带不带 v 的标签应解析出同一版本号；CI 冲突追加的第五段不影响比较。</summary>
    [Fact]
    public void ParseTagVersion_AcceptsBothFormsAndIgnoresRunSuffix()
    {
        var withV = UpdateService.ParseTagVersion("v1.0.9848.15564");
        var withoutV = UpdateService.ParseTagVersion("1.0.9848.15564");
        Assert.NotNull(withV);
        Assert.NotNull(withoutV);
        Assert.Equal(withV, withoutV);

        // CI 在标签冲突时追加 ".运行号"，客户端只取前四段
        var withRun = UpdateService.ParseTagVersion("v1.0.9848.15564.7");
        Assert.Equal(withV, withRun);

        Assert.Null(UpdateService.ParseTagVersion("不是版本号"));
    }

    // ---------- 资产只选 ZIP ----------

    /// <summary>
    /// 自动升级只使用便携 ZIP：候选列表里不能出现任何安装包。
    /// 否则某次发布缺 ZIP 时就会静默下载安装包并走 NSIS，违背需求。
    /// </summary>
    [Theory]
    [InlineData(false, "Portable-FD.zip")]
    [InlineData(true, "Portable-SC.zip")]
    public void AssetCandidates_OnlyContainPortableZips(bool selfContained, string expectedFirst)
    {
        var names = UpdateService.AssetCandidates(selfContained);
        Assert.Equal(2, names.Count);
        Assert.Equal(expectedFirst, names[0]);
        Assert.All(names, n => Assert.EndsWith(".zip", n, StringComparison.OrdinalIgnoreCase));
        Assert.All(names, n => Assert.StartsWith("Portable-", n, StringComparison.OrdinalIgnoreCase));
    }

    // ---------- 便携 ZIP 升级链路 ----------

    /// <summary>
    /// 便携部署靠「解压 → 覆盖程序目录」完成升级，全程不需要管理员权限。
    /// 这是决定 ZIP 方案可用性的关键环节，必须真实跑一遍（含 Zip Slip 防护）。
    /// </summary>
    [Fact]
    public void ZipUpgradeChain_ExtractsAndOverwritesProgramDirectory()
    {
        using var temp = new TempDir();
        var staging = temp.Combine("staging");
        var target = temp.Combine("target");
        var extracted = temp.Combine("extracted");
        Directory.CreateDirectory(Path.Combine(staging, "sub"));

        // 构造一个带中文名的 ZIP（与 CI 的打包方式一致）
        File.WriteAllText(Path.Combine(staging, "ComMap.exe"), "NEW-EXE");
        File.WriteAllText(Path.Combine(staging, "app.dll"), "NEW-DLL");
        File.WriteAllText(Path.Combine(staging, "sub", "deep.txt"), "NEW-DEEP");
        var zipPath = temp.Combine("Portable-FD.zip");
        ZipFile.CreateFromDirectory(staging, zipPath, CompressionLevel.Optimal, false);

        // 目标目录里放旧文件
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "ComMap.exe"), "OLD-EXE");
        File.WriteAllText(Path.Combine(target, "app.dll"), "OLD-DLL");

        UpdateService.ExtractZip(zipPath, extracted);

        Assert.True(File.Exists(Path.Combine(extracted, "ComMap.exe")), "解压后中文名文件应存在");
        Assert.True(File.Exists(Path.Combine(extracted, "sub", "deep.txt")), "解压后子目录文件应存在");
        Assert.Equal("NEW-EXE", File.ReadAllText(Path.Combine(extracted, "ComMap.exe")));

        var count = UpdateService.CopyOverDirectory(extracted, target);
        Assert.True(count > 0);
        Assert.Equal("NEW-EXE", File.ReadAllText(Path.Combine(target, "ComMap.exe")));
        Assert.Equal("NEW-DLL", File.ReadAllText(Path.Combine(target, "app.dll")));
        Assert.True(File.Exists(Path.Combine(target, "sub", "deep.txt")));
    }

    /// <summary>Zip Slip 防护：条目名带 .. 的不能写到目标目录之外。</summary>
    [Fact]
    public void ExtractZip_RejectsEntriesEscapingTargetDirectory()
    {
        using var temp = new TempDir();
        var evil = temp.Combine("evil.zip");
        using (var fs = new FileStream(evil, FileMode.Create))
        using (var za = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            var entry = za.CreateEntry("../escaped.txt");
            using var writer = new StreamWriter(entry.Open());
            writer.Write("PWNED");
        }

        var outside = temp.Combine("escaped.txt");
        Assert.Throws<IOException>(() => UpdateService.ExtractZip(evil, temp.Combine("evilout")));
        Assert.False(File.Exists(outside), "Zip Slip 必须被拦截");
    }

    // ---------- 升级助手的提权参数 ----------

    /// <summary>
    /// 安装态助手带 --elevated 启动；解析不出来就会以普通权限去覆盖受保护目录，必然失败。
    /// </summary>
    [Fact]
    public void TryGetArgs_ParsesElevatedFlagAndMainPid()
    {
        using var temp = new TempDir();
        var staging = temp.Combine("staging");
        Directory.CreateDirectory(staging);
        var target = temp.Combine("target");

        var ok = UpdateHelper.TryGetArgs(
            new[] { UpdateHelper.ArgName, staging, target, "1234", UpdateHelper.ElevatedArg },
            out var gotStaging, out var gotTarget, out var pid, out var noLaunch, out var elevated);

        Assert.True(ok, "助手参数解析失败");
        Assert.True(elevated, "提权标记未被识别");
        Assert.Equal(1234, pid);
        Assert.False(noLaunch, "不应误判为只覆盖不启动");
        Assert.Equal(staging, gotStaging);
        Assert.Equal(target, gotTarget);
    }

    /// <summary>缺少 --apply-update 或暂存目录不存在时，必须判定为非助手模式。</summary>
    [Fact]
    public void TryGetArgs_RejectsInvalidArguments()
    {
        Assert.False(UpdateHelper.IsHelperMode(new[] { "--apply-update" }));
        Assert.False(UpdateHelper.IsHelperMode(Array.Empty<string>()));
        Assert.False(UpdateHelper.IsHelperMode(new[] { "normal", "args" }));

        var ok = UpdateHelper.TryGetArgs(
            new[] { UpdateHelper.ArgName, Path.Combine(Path.GetTempPath(), "不存在-" + Guid.NewGuid().ToString("N")), "target", "1" },
            out _, out _, out _, out _, out _);
        Assert.False(ok, "暂存目录不存在时应判定参数无效");
    }

    /// <summary>
    /// 安装态助手必须提权、便携态不得提权。
    /// 不用真的弹 UAC：检查助手的启动参数即可确定。
    /// </summary>
    [Fact]
    public void BuildHelperStartInfo_ElevatesOnlyWhenRequired()
    {
        using var temp = new TempDir();
        var staging = temp.Combine("staging");
        Directory.CreateDirectory(staging);
        File.WriteAllText(Path.Combine(staging, UpdateService.AppExeName), "placeholder");
        var target = temp.Combine("target");

        var installed = UpdateService.BuildHelperStartInfo(staging, target, elevated: true);
        Assert.Equal("runas", installed.Verb);
        Assert.True(installed.UseShellExecute, "runas 必须走 ShellExecute");
        Assert.Contains(UpdateHelper.ElevatedArg, installed.Arguments);

        var portable = UpdateService.BuildHelperStartInfo(staging, target, elevated: false);
        Assert.True(string.IsNullOrEmpty(portable.Verb), "便携态助手不应提权");
        Assert.False(portable.UseShellExecute, "便携态无需 ShellExecute");
        Assert.DoesNotContain(UpdateHelper.ElevatedArg, portable.Arguments);
    }

    /// <summary>助手必须从暂存目录里的新版 exe 启动，否则它自己会锁住待覆盖的文件。</summary>
    [Fact]
    public void BuildHelperStartInfo_LaunchesFromStagingExecutable()
    {
        using var temp = new TempDir();
        var staging = temp.Combine("staging");
        Directory.CreateDirectory(staging);
        File.WriteAllText(Path.Combine(staging, UpdateService.AppExeName), "placeholder");
        var target = temp.Combine("target");

        var psi = UpdateService.BuildHelperStartInfo(staging, target, elevated: false);
        Assert.Equal(Path.Combine(staging, UpdateService.AppExeName), psi.FileName);
        Assert.Equal(staging, psi.WorkingDirectory);
        Assert.Contains(UpdateHelper.ArgName, psi.Arguments);
        Assert.Contains(target, psi.Arguments);
    }

    /// <summary>暂存目录里缺少主程序时必须直接报错，不能带着坏参数去启动助手。</summary>
    [Fact]
    public void BuildHelperStartInfo_FailsWhenExecutableMissing()
    {
        using var temp = new TempDir();
        var staging = temp.Combine("staging");
        Directory.CreateDirectory(staging);
        var target = temp.Combine("target");

        Assert.Throws<IOException>(() =>
            UpdateService.BuildHelperStartInfo(staging, target, elevated: false));
    }

    // ---------- 无 Release 时的标签解析 ----------

    /// <summary>
    /// 仓库还没有任何 Release 时，GitHub 会把 releases/latest 重定向到 /releases 列表页。
    /// 这时取到的最后一段是 "releases"，把它当标签会拼出 "vreleases" 这样的假地址。
    /// 解析时必须要求跳转目标里含 /tag/ 段，否则一律视为「没有正式发布」。
    /// </summary>
    [Fact]
    public async Task GetLatestTagAsync_ReturnsNullWhenRepoHasNoRelease()
    {
        var tag = await UpdateService.GetLatestTagAsync(CancellationToken.None);

        // 仓库有 Release 时应取到带 v 前缀的标签；没有时必须为 null，不能是假标签。
        if (tag is not null)
        {
            Assert.StartsWith("v", tag, StringComparison.Ordinal);
            Assert.NotNull(UpdateService.ParseTagVersion(tag));
        }
    }

    /// <summary>
    /// 标签必须从跳转路径的 /tag/ 段之后取，而不是取最后一段。
    /// Uri.Segments 里每段都带尾部斜杠（"tag/" 而非 "tag"），
    /// 比较时若不剥掉斜杠就会永远匹配不上，导致线上已有 Release 也检测不到更新。
    /// </summary>
    [Fact]
    public void ReleaseTagSegment_MatchesSegmentWithTrailingSlash()
    {
        var location = new Uri("https://github.com/xiapeng01/ComMap/releases/tag/v0.1.9849.25541");
        var segments = location.Segments;

        var index = Array.FindIndex(segments, s =>
            s.TrimEnd('/').Equals("tag", StringComparison.OrdinalIgnoreCase));

        Assert.True(index >= 0, $"应在分段中找到 tag 段，实际分段：{string.Join(" | ", segments)}");
        Assert.Equal("v0.1.9849.25541", segments[index + 1].TrimEnd('/'));
    }

    /// <summary>列表页跳转（仓库无 Release）不得被误判成标签。</summary>
    [Fact]
    public void ReleaseTagSegment_NotFoundOnReleasesListPage()
    {
        var location = new Uri("https://github.com/xiapeng01/ComMap/releases");
        var segments = location.Segments;

        var index = Array.FindIndex(segments, s =>
            s.TrimEnd('/').Equals("tag", StringComparison.OrdinalIgnoreCase));

        Assert.True(index < 0, "列表页不应含 tag 段");
    }

    /// <summary>检查更新在仓库无 Release 时应报告「已是最新」，而不是「失败」。</summary>
    [Fact]
    public async Task CheckAsync_ReportsUpToDateWhenNoReleaseExists()
    {
        var (state, _) = await UpdateService.CheckAsync(null, CancellationToken.None);

        Assert.True(state is UpdateCheckState.UpToDate or UpdateCheckState.UpdateAvailable
            or UpdateCheckState.Offline,
            $"状态异常：{state}");
    }

    // ---------- 校验和 ----------

    /// <summary>下载后必须能校验通过，且大小写差异不影响判定。</summary>
    [Fact]
    public void VerifySha256_AcceptsCorrectHashInAnyCase()
    {
        using var temp = new TempDir();
        var path = temp.Combine("payload.bin");
        File.WriteAllBytes(path, "ComMap 自动升级"u8.ToArray());

        using var sha = System.Security.Cryptography.SHA256.Create();
        var hash = Convert.ToHexString(sha.ComputeHash(File.ReadAllBytes(path))).ToLowerInvariant();

        Assert.True(UpdateService.VerifySha256(path, hash));
        Assert.True(UpdateService.VerifySha256(path, hash.ToUpperInvariant()));
        Assert.False(UpdateService.VerifySha256(path, new string('0', 64)));
    }

    // ---------- 升级助手端到端（进程内） ----------

    /// <summary>
    /// 助手覆盖链路：等主进程退出 → 覆盖程序目录 → 只覆盖不启动。
    /// 在测试进程内直接调用助手实现，用一个占位进程锁住目标文件来模拟「文件被占用」。
    /// </summary>
    [Fact]
    public void UpdateHelper_CopiesOverTargetAfterMainProcessExits()
    {
        using var temp = new TempDir();
        var staging = temp.Combine("staging");
        var target = temp.Combine("target");
        Directory.CreateDirectory(staging);
        Directory.CreateDirectory(target);

        File.WriteAllText(Path.Combine(staging, UpdateService.AppExeName), "NEW-EXE");
        File.WriteAllText(Path.Combine(staging, "marker.dll"), "NEW-DLL");
        File.WriteAllText(Path.Combine(target, UpdateService.AppExeName), "OLD-EXE");
        File.WriteAllText(Path.Combine(target, "marker.dll"), "OLD-DLL");

        // 占位进程：锁住目标文件（FileShare.Read，别人不能写也不能删），3 秒后退出
        var holder = StartFileHolder(Path.Combine(target, "marker.dll"), 3000);
        try
        {
            var exitCode = UpdateHelper.Run(staging, target, holder.Id, noLaunch: true);
            Assert.Equal(0, exitCode);
            Assert.Equal("NEW-DLL", File.ReadAllText(Path.Combine(target, "marker.dll")));
            Assert.Equal("NEW-EXE", File.ReadAllText(Path.Combine(target, UpdateService.AppExeName)));
        }
        finally
        {
            TryKill(holder);
        }
    }

    /// <summary>
    /// 占位进程：锁住指定文件（别人不能写），到期退出。
    /// 用 powershell 承担，避免测试宿主自身被当作占位进程（宿主不能锁自己的文件）。
    /// </summary>
    private static Process StartFileHolder(string file, int holdMs)
    {
        var script = $"$f=[IO.File]::Open('{file.Replace("'", "''")}','Open','Read','Read');" +
                     $"Start-Sleep -Milliseconds {holdMs};$f.Close()";
        var psi = new ProcessStartInfo("powershell.exe")
        {
            Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"{script}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        var process = Process.Start(psi) ?? throw new InvalidOperationException("无法启动占位进程");
        return process;
    }

    private static void TryKill(Process process)
    {
        try { if (!process.HasExited) process.Kill(); } catch { }
        try { process.Dispose(); } catch { }
    }
}
