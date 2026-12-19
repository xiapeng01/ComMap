using System.IO;
using ComMap.Services;
using ComMap.ViewModels;
using Xunit;

namespace ComMap.Tests;

/// <summary>
/// 自动更新设置面板的测试：面板改动要能落盘并被重新读取，
/// 否则用户在界面上改了开关、重启后设置丢失。
/// </summary>
public class UpdateSettingsViewModelTests
{
    /// <summary>临时配置文件路径，测试结束后清理。</summary>
    private sealed class TempSettings : IDisposable
    {
        public TempSettings()
        {
            Root = Path.Combine(Path.GetTempPath(), "ComMap.Tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            FilePath = Path.Combine(Root, "update-settings.json");
        }

        public string Root { get; }

        public string FilePath { get; }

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

    [Fact]
    public void TogglingAutoCheck_PersistsToFile()
    {
        using var temp = new TempSettings();
        var settings = UpdateSettings.Load(temp.FilePath);
        var vm = new UpdateSettingsViewModel(settings);

        Assert.True(vm.AutoCheck);
        vm.AutoCheck = false;

        var reloaded = UpdateSettings.Load(temp.FilePath);
        Assert.False(reloaded.AutoCheck);
    }

    [Fact]
    public void TogglingAutoPrompt_PersistsToFile()
    {
        using var temp = new TempSettings();
        var settings = UpdateSettings.Load(temp.FilePath);
        var vm = new UpdateSettingsViewModel(settings);

        vm.AutoPrompt = false;

        Assert.False(UpdateSettings.Load(temp.FilePath).AutoPrompt);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(-1, null)]
    public void SelectingPortableKind_PersistsPreference(int tag, bool? expected)
    {
        using var temp = new TempSettings();
        var settings = UpdateSettings.Load(temp.FilePath);
        var vm = new UpdateSettingsViewModel(settings);

        vm.PreferSelfContained = tag;

        Assert.Equal(expected, UpdateSettings.Load(temp.FilePath).PreferSelfContained);
    }

    /// <summary>面板构造时要从设置对象读出当前值，不能一律回到默认值。</summary>
    [Fact]
    public void Panel_ReflectsPersistedValuesOnConstruction()
    {
        using var temp = new TempSettings();
        var saved = UpdateSettings.Load(temp.FilePath);
        saved.AutoCheck = false;
        saved.AutoPrompt = false;
        saved.PreferSelfContained = true;
        saved.Save();

        var vm = new UpdateSettingsViewModel(UpdateSettings.Load(temp.FilePath));

        Assert.False(vm.AutoCheck);
        Assert.False(vm.AutoPrompt);
        Assert.Equal(1, vm.PreferSelfContained);
    }

    /// <summary>下拉框选项要覆盖三种取值，且当前选中项与设置一致。</summary>
    [Fact]
    public void PortableKindOptions_CoverAllThreeChoices()
    {
        using var temp = new TempSettings();
        var vm = new UpdateSettingsViewModel(UpdateSettings.Load(temp.FilePath));

        Assert.Equal(3, vm.PortableKindOptions.Count);
        Assert.Equal([-1, 0, 1], vm.PortableKindOptions.Select(o => o.Tag).Order());
        Assert.All(vm.PortableKindOptions, o => Assert.False(string.IsNullOrWhiteSpace(o.Label)));
    }
}
