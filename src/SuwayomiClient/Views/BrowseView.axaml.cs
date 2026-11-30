using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Suwayomi.Client.Models;
using Suwayomi.Client.ViewModels;

namespace Suwayomi.Client.Views;

public partial class BrowseView : UserControl
{
    public BrowseView()
    {
        InitializeComponent();

        // Arc 的 Combobox 用选择器取标签（它是 AOT 安全的 DisplayMemberBinding 替身）与过滤谓词；
        // 谓词放在视图模型里，因为它要用与搜索同一套拼音首字母匹配。
        SourceBox.TextSelector = static item => item switch
        {
            SourceInfo source => source.DisplayName,
            _ => item?.ToString()
        };
        SourceBox.FilterPredicate = static (item, query) =>
            item is not SourceInfo source
            || string.IsNullOrWhiteSpace(query)
            || BrowseViewModel.MatchesSource(source, query.Trim());

        // 最近搜索弹层靠系统上报的外部点击来关闭，而不依赖弹层自带的轻触关闭——
        // 后者会在本应用来重新打开它的那一次点击里就把弹层拆掉。
        AddHandler(PointerPressedEvent, OnAnyPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);

        // 输入框为了放置光标会把按下事件标记为已处理，因此 XAML 里的处理器
        // 永远不会执行——改用 handledEventsToo 挂接。
        QueryBox.AddHandler(PointerPressedEvent, OnQueryPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    private BrowseViewModel? Vm => DataContext as BrowseViewModel;

    /// <summary>给输入框聚焦，正是把历史搜索词拿出来展示的时机。</summary>
    private void OnQueryFocus(object? sender, FocusChangedEventArgs e) => Vm?.OpenRecent();

    /// <summary>
    /// 对已聚焦的输入框再点一次不会触发 GotFocus，而关掉的下拉框必须能重新弹出——
    /// 所以每次按下都重新确认一次。
    /// </summary>
    private void OnQueryPressed(object? sender, PointerPressedEventArgs e)
    {
        if (Vm?.HasRecentSearches != true)
        {
            return;
        }

        RecentPopup.IsOpen = true;
        Vm.OpenRecentPanel();
    }

    /// <summary>关闭已展开的最近搜索弹层，除非点击落在触发控件或弹层内部。</summary>
    private void OnAnyPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is not Visual source)
        {
            return;
        }

        if (RecentPopup.IsOpen && !Hits(RecentPopup, QueryBox, source))
        {
            RecentPopup.IsOpen = false;
            Vm?.CloseRecent();
        }
    }

    /// <summary>当按下来自弹层内容或其触发控件时为 true。</summary>
    private static bool Hits(Popup popup, Control trigger, Visual source) =>
        ReferenceEquals(source, trigger)
        || trigger.IsVisualAncestorOf(source)
        || (popup.Child is Visual child &&
            (ReferenceEquals(source, child) || child.IsVisualAncestorOf(source)));
}
