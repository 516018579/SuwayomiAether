using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Suwayomi.Client.ViewModels;

namespace Suwayomi.Client.Views;

public partial class HistoryView : UserControl
{
    private HistoryViewModel? _vm;
    private ScrollViewer? _scroll;

    /// <summary>列表仍能一屏容纳时，自动续填的页数上限，避免静止的界面无限下载。</summary>
    private const int MaxAutoFillPages = 20;

    private int _autoFillLeft = MaxAutoFillPages;

    public HistoryView()
    {
        InitializeComponent();

        // 现在滚动由列表自身负责，所以它的 ScrollViewer 只有应用模板之后才能拿到。
        // ScrollChanged 会冒泡到 ListBox，而首轮渲染要靠 LayoutUpdated 捕获——
        // 那时列表还比视口短，根本不会发生滚动。
        HistoryList.AddHandler(ScrollViewer.ScrollChangedEvent, OnScrolled, RoutingStrategies.Bubble, handledEventsToo: true);
        HistoryList.LayoutUpdated += (_, _) => MaybeLoadMore();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);

        if (_vm is not null)
        {
            _vm.PageLoaded -= OnPageLoaded;
        }

        _vm = DataContext as HistoryViewModel;
        if (_vm is not null)
        {
            _vm.PageLoaded += OnPageLoaded;
        }

        _scroll = null;
        _autoFillLeft = MaxAutoFillPages;
        Dispatcher.UIThread.Post(MaybeLoadMore, DispatcherPriority.Background);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        // 视图模型是常驻单例：视图被换掉时必须摘掉事件，否则处理器会一层层累积。
        if (_vm is not null)
        {
            _vm.PageLoaded -= OnPageLoaded;
            _vm = null;
        }

        _scroll = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnScrolled(object? sender, ScrollChangedEventArgs e)
    {
        var sc = Scroller;
        MaybeLoadMore();
    }

    /// <summary>
    /// 每追加一页就重新评估一次能否再取：新一页可能整页都折进已有作品行里（同一部漫画的
    /// 多条记录），界面高度毫无变化，LayoutUpdated 与 ScrollChanged 都不会再来——
    /// 只靠布局事件续填，就会出现「没有滚动条就再也加载不出下一页」。
    /// </summary>
    private void OnPageLoaded()
    {
        Dispatcher.UIThread.Post(MaybeLoadMore, DispatcherPriority.Background);
    }

    private bool _autoFilling;


    /// <summary>
    /// 列表还装不满一屏时连续补页，直到出现滚动条或用完续填额度。
    /// 这里刻意做成自驱动的循环而不是靠布局事件重入：新追加的一页往往整页都折进已有作品行，
    /// 界面高度一点没变，LayoutUpdated 与 ScrollChanged 都不会再触发，串联就会断在半途。
    /// </summary>
    private async Task AutoFillAsync()
    {
        if (_autoFilling)
        {
            return;
        }

        _autoFilling = true;
        try
        {
            while (true)
            {
                if (_vm is not { HasMore: true } vm || _autoFillLeft <= 0)
                {
                    return;
                }

                // 搜索只在已加载的行里过滤，结果少并不代表服务端没有更多数据：
                // 这时续填只会白拉几页，把用户想找的东西挤在外面的历史里。
                if (vm.IsFiltering)
                {
                    return;
                }

                var scroll = Scroller;
                if (scroll is null || scroll.Viewport.Height <= 0)
                {
                    // 布局还没跑出来：交给 LayoutUpdated 再调一次，不在这里空转。
                    return;
                }

                if (scroll.Extent.Height > scroll.Viewport.Height + 4)
                {
                    // 已经能滚动了，剩下的交给常规的无限滚动。
                    return;
                }

                // 重建列表的瞬间容器会被回收，extent 会短暂塌回视口高度。
                // 若不是真的装不下，这一等就能看到高度恢复，无需再取一页。
                await Task.Delay(180);

                scroll = Scroller;
                if (scroll is null || scroll.Extent.Height > scroll.Viewport.Height + 4)
                {
                    return;
                }

                _autoFillLeft--;
                _ = await vm.LoadMoreAsync();

                // 让渡一次，等新卡片完成布局后再判断高度。
                await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);
            }
        }
        finally
        {
            _autoFilling = false;
        }
    }

    /// <summary>点弹窗外的蒙层关掉「全部阅读记录」。</summary>
    private void OnRecordsVeilPressed(object? sender, Avalonia.Input.PointerPressedEventArgs e)
    {
        _vm?.CloseRecordsCommand.Execute(null);
        e.Handled = true;
    }

    /// <summary>默认情况下 TextBox.Text 只在失去焦点时才同步到视图模型。</summary>
    private void OnSearchTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (sender is TextBox box)
        {
            _vm?.UpdateSearch(box.Text);
        }
    }

    /// <summary>
    /// 虚拟化面板只实例化可见的卡片，所以封面真正被加载就在这里发生——
    /// 让长时间历史记录的滚动依然轻量。
    /// </summary>
    private void OnCardAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is Control { DataContext: HistoryMangaRow row })
        {
            _ = row.EnsureCoverAsync();

        }
    }


    private ScrollViewer? Scroller => _scroll ??=
        HistoryList.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();

    /// <summary>
    /// 列表滚动接近末尾时加载下一页，并在列表仍短于视口时持续加载——
    /// 这样一屏装得下的首页会自动续填，直到出现滚动条。
    /// </summary>
    private void MaybeLoadMore()
    {
        if (_vm is null || _vm.IsLoadingMore || !_vm.HasMore)
        {
            return;
        }

        var scroll = Scroller;
        if (scroll is null)
        {
            return;
        }

        var viewport = scroll.Viewport.Height;
        if (viewport <= 0)
        {
            return;
        }

        var extent = scroll.Extent.Height;
        var fillsViewport = extent > viewport + 4;
        var nearBottom = scroll.Offset.Y + viewport >= extent - 420;

        if (fillsViewport)
        {
            // 常规无限滚动：仅在用户真正滚动过之后才触发——
            // 只是刚打开就恰好结束在视口底部附近时，不应继续串联加载。
            if (nearBottom && scroll.Offset.Y > 8)
            {
                _autoFillLeft = MaxAutoFillPages;
                _ = _vm.LoadMoreAsync();
            }

            return;
        }

        // 还无可滚动内容：连续补页直到出现滚动条。
        _ = AutoFillAsync();
    }
}
