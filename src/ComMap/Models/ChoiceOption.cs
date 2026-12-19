namespace ComMap.Models;

/// <summary>
/// 下拉选项：显示文本 + 实际值（配合 SelectedValuePath 使用）。
/// 升级对话框用它在「不含运行时 / 自带运行时」之间切换。
/// </summary>
public sealed class ChoiceOption
{
    public string Text { get; init; } = "";

    public object Value { get; init; } = null!;

    public override string ToString() => Text;
}

/// <summary>
/// 自动更新面板里的「下载哪种便携包」选项。
/// Tag 为 -1 / 0 / 1，分别表示跟随当前安装 / 不含运行时 / 自带运行时。
/// </summary>
public sealed record PortableKindOption(int Tag, string Label)
{
    public override string ToString() => Label;
}
