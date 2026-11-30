using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Suwayomi.Client.Models;

namespace Suwayomi.Client.Views;

public partial class ExtensionsView : UserControl
{
    public ExtensionsView() => InitializeComponent();

    /// <summary>
    /// 列表是虚拟化的，行只有滚动进入视野时才会存在——
    /// 那才是值得为它的图标发一次请求的时机。
    /// </summary>
    private void OnRowAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is Control { DataContext: ExtensionInfo info })
        {
            _ = info.EnsureIconAsync();
        }
    }
}
