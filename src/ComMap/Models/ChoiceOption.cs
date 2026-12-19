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
