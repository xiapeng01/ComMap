using System.Windows.Controls;

namespace ComMap.Views;

/// <summary>自动更新设置面板。视图模型由主视图模型注入，本类不自行创建。</summary>
public partial class UpdatePanel : UserControl
{
    public UpdatePanel()
    {
        InitializeComponent();
    }
}
