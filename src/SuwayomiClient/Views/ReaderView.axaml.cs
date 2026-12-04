using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.VisualTree;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using SkiaSharp;
using Suwayomi.Client;
using Suwayomi.Client.Controls;
using Suwayomi.Client.Services;
using Suwayomi.Client.Services.Ai;
using Suwayomi.Client.ViewModels;

namespace Suwayomi.Client.Views;

public partial class ReaderView : UserControl
{
    private readonly DispatcherTimer _idleTimer;

    /// <summary>最后一次状态变化三秒后隐藏底部的提示胶囊。</summary>
    private readonly DispatcherTimer _noticeTimer;
    /// <summary>鼠标离开超分按钮后稍等再收菜单，给指针挪进弹出层留时间。</summary>
    private readonly DispatcherTimer _srMenuCloseTimer;
    private readonly DispatcherTimer _srMenuOpenTimer;
    private bool _srMenuContentHover;
    private readonly DispatcherTimer _srHoverPollTimer;
    private ReaderViewModel? _vm;
    private DateTime _scrollIdleUntil = DateTime.MinValue;
    private bool _extendingStrip;
    private DateTime _lastUserInput = DateTime.MinValue;
    private double _lastOffset;

    /// <summary>
    /// Arc 的 <c>ArcGlyph</c> 只会描边，图标没法直接填色；已收藏时在按钮里叠一层同色的填充 Path，
    /// 线框加内部填充就是实心心形，而且颜色跟着按钮的 Foreground 走（未收藏仍是线框）。
    /// </summary>
    private void InjectFavoriteFill()
    {
        foreach (var item in this.GetVisualDescendants().OfType<TKCode.Arc.FloatingButtonGroupItem>())
        {
            if (!item.Classes.Contains("fav") || item.Classes.Contains("fav-filled"))
            {
                continue;
            }

            var grid = item.GetVisualDescendants().OfType<Grid>().FirstOrDefault();
            var glyph = item.GetVisualDescendants().OfType<TKCode.Arc.ArcGlyph>().FirstOrDefault();
            if (grid is null || glyph is null || glyph.Data is null)
            {
                continue;
            }

            item.Classes.Add("fav-filled");
            var fill = new Avalonia.Controls.Shapes.Path
            {
                Data = glyph.Data,
                Width = glyph.Size,
                Height = glyph.Size,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                IsHitTestVisible = false,
            };
            void Sync()
            {
                fill.Fill = item.Foreground;
                fill.IsVisible = item.IsChecked == true;
            }

            Sync();
            item.PropertyChanged += (_, e) =>
            {
                if (e.Property == Avalonia.Controls.Primitives.TemplatedControl.ForegroundProperty ||
                    e.Property == TKCode.Arc.FloatingButtonGroupItem.IsCheckedProperty)
                {
                    Sync();
                }
            };
            grid.Children.Add(fill);
        }
    }

    /// <summary>UpdateStripWindow 上次执行的索引/预加载刷新记录，用于限流。</summary>
    // 换话时条带被整体替换，滚动偏移量要等下一轮布局才归零；这段时间挂起窗口计算。
    private bool _stripResetPending;

    private int _stripWindowIndex = -1;
    private DateTime _stripWindowStamp = DateTime.MinValue;
    private int _stripWindowFirst;
    private int _stripWindowLast;
    private readonly DispatcherTimer _stripWindowTimer;
    private bool _stripImagesLoading;
    private bool _stripImagesPending;
    private int _pendingStripFrom;
    private int _pendingStripTo = -1;
    private int _windowLayoutRetries;
    private DispatcherTimer? _windowLayoutTimer;

    /// <summary>网页自绘轨道正盯着的格子：换话时整条换掉，订阅要跟着搬。</summary>
    private readonly List<ITrackCell> _webTrackObserved = [];
    private bool _webTrackPushPending;

    /// <summary>上一次报告给页面的可见范围，用来判断哪些页刚进入/刚离开视口。</summary>
    private int _stripVisibleFirst = -1;
    private int _stripVisibleLast = -1;

    /// <summary>补偿过程簿记：让读者正看着的那一页保持不动，同时上方各页落定到真实高度。</summary>
    private bool _anchorWriting;

    // ======================= 条带：按视口实例化 =======================
    // 一条条带能连着几十话、上千页。全部实例化成控件会凭空吃出几百 MB 的框架对象，
    // 而真正需要同时存在的只有视口附近那十几页，所以这里按可视范围自己增删控件：
    // 每页的位置一律由 WebtoonStripPanel 按「显示宽度 ÷ 宽高比」算出来，不依赖容器是否已创建。

    /// <summary>当前已实例化的页：条带索引 → 控件。</summary>
    private readonly Dictionary<int, Control> _stripViews = [];
    private IDataTemplate? _stripTemplate;

    /// <summary>上一次实例化的范围，没变化就不重新同步。</summary>
    private int _stripRealFirst = -1;
    private int _stripRealLast = -1;
    private int _stripRealCount = -1;

    private IDataTemplate StripTemplate =>
        _stripTemplate ??= this.FindResource("StripItemTemplate") as IDataTemplate
            ?? throw new InvalidOperationException("StripItemTemplate 缺失");

    /// <summary>
    /// 把 [from, to] 之外已经建好的控件摘掉、把范围内缺的补上。范围由调用方按视口算；
    /// 这里只保证「范围内每一页都有一个挂好数据上下文的控件」。
    /// </summary>
    private void RealizeStripRange(ReaderViewModel vm, int from, int to, bool force = false)
    {
        var count = vm.Strip.Count;
        if (count == 0)
        {
            ReleaseStripViews(vm);
            return;
        }

        from = Math.Clamp(from, 0, count - 1);
        to = Math.Clamp(to, from, count - 1);

        if (!force && from == _stripRealFirst && to == _stripRealLast && count == _stripRealCount)
        {
            return;
        }

        if (_stripViews.Count > 0)
        {
            var outside = new List<int>();
            foreach (var index in _stripViews.Keys)
            {
                if (index < from || index > to)
                {
                    outside.Add(index);
                }
            }

            foreach (var index in outside)
            {
                var view = _stripViews[index];
                _stripViews.Remove(index);
                StripPanel.DetachView(index);
                if (index < vm.Strip.Count)
                {
                    vm.Strip[index].ImageView = null;
                }

                // 控件离开可视树后就不再被引用，交给 GC 收掉。不跨页复用：
                // 图片控件的 Loaded 只在挂上树时触发一次，复用会让页面与图片失去关联。
                (view as IDisposable)?.Dispose();
            }
        }

        for (var i = from; i <= to; i++)
        {
            if (_stripViews.ContainsKey(i))
            {
                continue;
            }

            if (StripTemplate.Build(vm.Strip[i]) is not Control view)
            {
                continue;
            }

            view.DataContext = vm.Strip[i];
            _stripViews[i] = view;
            StripPanel.AddView(i, view);
        }

        _stripRealFirst = from;
        _stripRealLast = to;
        _stripRealCount = count;
        StripPanel.InvalidateGeometry();
    }

    /// <summary>按视口算出该实例化哪几页：视口内、上方一页、下方三页（首屏也要够一屏）。</summary>
    private void RealizeStripAroundViewport(ReaderViewModel vm, double offset, double viewport)
    {
        if (!vm.IsNativeStrip)
        {
            return;
        }

        var count = vm.Strip.Count;
        if (count == 0 || viewport <= 1)
        {
            return;
        }

        var top = Math.Max(0, offset);
        var first = StripPanel.IndexAt(top);
        var last = StripPanel.IndexAt(Math.Max(top, top + viewport - 1));
        var from = Math.Max(0, first - 1);
        var to = Math.Min(count - 1, Math.Max(last + 2, from + 3));
        RealizeStripRange(vm, from, to);
    }

    /// <summary>条带重建（换话）时把控件全部摘掉：索引已经对不上新的页面集合了。</summary>
    private void ReleaseStripViews(ReaderViewModel? vm)
    {
        foreach (var pair in _stripViews)
        {
            StripPanel.DetachView(pair.Key);
            if (vm is not null && pair.Key < vm.Strip.Count)
            {
                vm.Strip[pair.Key].ImageView = null;
            }

            (pair.Value as IDisposable)?.Dispose();
        }

        _stripViews.Clear();
        StripPanel.ClearViews();
        _stripRealFirst = -1;
        _stripRealLast = -1;
        _stripRealCount = -1;
        StripPanel.InvalidateGeometry();
    }

    /// <summary>把当前窗口内各页的高度记进表里，作为下一次布局用来量高差的基准。</summary>
    private void CacheVisibleHeights(ReaderViewModel vm)
    {
        var from = Math.Max(0, _stripWindowFirst - 14);
        var to = Math.Min(vm.Strip.Count - 1, _stripWindowLast + 4);
        for (var i = from; i <= to; i++)
        {
            // 高度由条带的几何算出，不再读控件：控件只在视口附近才存在。
            _pageHeights[i] = StripPanel.HeightOf(i);
        }
    }

    /// <summary>正在探测尺寸的图片地址，避免同一次滚动里重复发请求。</summary>
    private readonly HashSet<string> _aspectProbes = new(StringComparer.Ordinal);

    private bool _trackHover;

    /// <summary>条带逐页加入时的合并计时器：一批页面加完再让网页重新排一次，
    /// 免得每加一页就重建一次文档。</summary>
    private readonly DispatcherTimer _stripSyncTimer;

    // 鼠标拖拽平移：按住正文上下拖动即可滚动条漫（类似触屏滑动）。
    private bool _dragging;
    private bool _dragMoved;
    private double _dragStartY;
    private double _dragStartOffset;
    private IPointer? _dragPointer;

    public ReaderView()
    {
        InitializeComponent();

        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        AddHandler(PointerWheelChangedEvent, OnWheel, RoutingStrategies.Tunnel);
        AddHandler(PointerMovedEvent, OnPointerMoved, RoutingStrategies.Tunnel);
        AddHandler(PointerPressedEvent, OnPointerPressed, RoutingStrategies.Tunnel);
        AddHandler(PointerReleasedEvent, OnPointerReleasedDrag, RoutingStrategies.Tunnel);
        AddHandler(PointerCaptureLostEvent, OnPointerCaptureLostDrag, RoutingStrategies.Tunnel);
        AddHandler(PointerPressedEvent, OnHeaderPressed);

        _idleTimer = new DispatcherTimer(TimeSpan.FromSeconds(2.6), DispatcherPriority.Background, OnIdle);
        _stripWindowTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(120), DispatcherPriority.Background, OnStripWindowSettled);
        _noticeTimer = new DispatcherTimer(TimeSpan.FromSeconds(3), DispatcherPriority.Background, OnNoticeTimeout);
        _stripSyncTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(650), DispatcherPriority.Background, OnStripSyncSettled);
        _srMenuOpenTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background, (sender, _) =>
        {
            if (sender is DispatcherTimer openTimer)
            {
                openTimer.Stop();
            }


            if (SuperResolutionMenu is { IsOpen: false } hoveredMenu)
            {
                hoveredMenu.Open(false);
            }
        });
        _srMenuCloseTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(260), DispatcherPriority.Background, (sender, _) =>
        {
            if (sender is DispatcherTimer timer)
            {
                timer.Stop();
            }

            SuperResolutionMenu?.Close();
        });
        if (SuperResolutionMenu is { } srMenu)
        {
            srMenu.Opened += OnSuperResolutionMenuOpened;
            srMenu.Closed += OnSuperResolutionMenuClosed;

        }

        // 菜单是独立弹出层：它开着时主窗口收不到 PointerMoved，靠事件挂不住的悬停改用定时轮询。
        _srHoverPollTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(120), DispatcherPriority.Background, OnSuperResolutionHoverPoll);
        _srHoverPollTimer.Start();
        Track.PageClicked += OnTrackPageClicked;

        // 明暗切换时网页里那颗自绘进度条与按钮组要换配色（两套 CSS 变量在 body 的类上）。
        ActualThemeVariantChanged += (_, _) =>
        {
            if (_vm is { IsWebStrip: true })
            {
                PushWebTrack();
            }
        };

        // 条带一重新布局就修正偏移：上方有页面落定时锚点会被推走，这里把位移补回去。
        StripPanel.LayoutUpdated += (_, _) => CompensateLayout();

        Focusable = true;

        AttachedToVisualTree += (_, _) =>
        {
            // 顶部工具栏右侧的三连按钮不要悬停提示（Arc 用本地值挂文案，只能挂树之后清）。
            CaptionHints.Suppress(this);
            ApplyChrome(forceShow: true);
            ToastNotifier.WebSink = OnWebToastSink;
            // 模板要等一次布局才实例化完，晚一点再给收藏按钮补实心心形。
            Dispatcher.UIThread.Post(async () => { await Task.Delay(600); InjectFavoriteFill(); }, DispatcherPriority.Background);
            Dispatcher.UIThread.Post(() => Focus(), DispatcherPriority.Loaded);
            if (Vm is { } entered)
            {
                Services.ImageCache.Trace($"reader attach webtoon={entered.IsWebtoon} strip={entered.Strip.Count} pages={entered.Pages.Count}");
                Dispatcher.UIThread.Post(
                    () =>
                    {
                        if (!ReferenceEquals(Vm, entered))
                        {
                            return;
                        }

                        RealizeStripAroundViewport(
                            entered,
                            WebtoonScroll.Offset.Y,
                            Math.Max(1, WebtoonScroll.Viewport.Height));
                    },
                    DispatcherPriority.Loaded);
            }
        };

        DetachedFromVisualTree += (_, _) =>
        {
            _idleTimer.Stop();
            _noticeTimer.Stop();
            _stripSyncTimer.Stop();
            // 只清自己挂上去的通道：新阅读界面可能已经先挂上了，晚到的卸载不该把它清掉。
            if (ToastNotifier.WebSink == OnWebToastSink)
            {
                ToastNotifier.WebSink = null;
            }
            ReleaseWebTrackCells();
            _ = StopWebStripAsync();
            var leaving = Vm;
            if (leaving is not null)
            {
                Services.ImageCache.Trace($"reader detach webtoon={leaving.IsWebtoon} strip={leaving.Strip.Count} pages={leaving.Pages.Count}");
            }

            // 退出阅读器：条带控件、位图、章节缓存都不该跟着走到书架。
            ReleaseStripViews(leaving);
            StripPanel.Items = null;

            // 把条漫页那批十几 MB 的位图从全局缓存里放掉（封面留着重用）。
            Services.ImageCache.TrimLarge();
            ScheduleCollect();
        };
    }

    private static DispatcherTimer? _collectTimer;

    /// <summary>
    /// 退出阅读器后做一次彻底的回收。这一步不是「顺手 GC」：阅读器的视觉树里有一两千个
    /// 页面控件和它们生成的样式/渲染对象，导航回书架之后它们立刻就是垃圾，但默认的
    /// 分代回收只会在下次分配压力上来时慢慢扫，进程的常驻内存会一直挂着那一坨。
    /// 这里等页面切换动画走完（1.2 秒）再收一次，顺带把 GC 已经空出来的段还给系统。
    /// </summary>
    private static void ScheduleCollect()
    {
        _collectTimer?.Stop();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.2) };
        _collectTimer = timer;
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (ReferenceEquals(_collectTimer, timer))
            {
                _collectTimer = null;
            }

            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            ReleaseMallocPages();
        };
        timer.Start();
    }

    /// <summary>
    /// Skia 的位图缓冲和 Avalonia 的原生对象走的是系统 malloc。GC 收掉托管对象之后，
    /// 这些页还在 malloc 的空闲表里，进程的常驻内存也就一直挂着。macOS 提供了
    /// malloc_zone_pressure_relief，让空闲页真的还给系统；别的平台没有这个入口。
    /// </summary>
    private static void ReleaseMallocPages()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        try
        {
            malloc_zone_pressure_relief(IntPtr.Zero, 0);
        }
        catch (Exception)
        {
            // 释放失败不影响功能，下次导航还有机会。
        }
    }

    [System.Runtime.InteropServices.DllImport("libsystem_malloc.dylib", EntryPoint = "malloc_zone_pressure_relief")]
    private static extern UIntPtr malloc_zone_pressure_relief(IntPtr zone, UIntPtr goal);

    /// <summary>当指针靠近底边时就把格子放粗，让它们更容易瞄准。之所以按位置
    /// 判断而不是靠事件，是因为这条栏位于页面浮层之下，并不能可靠地收到指针进入事件
    /// （连悬浮提示都会抢走指针）。
    /// </summary>
    private void SetTrackHover(bool hover)
    {
        if (_trackHover == hover)
        {
            return;
        }

        _trackHover = hover;
        // 只放粗格子，不动轨道条本身：轨道条上边已经顶到网页宿主底边（22 DIP），
        // 再长高会被网页子窗口（独立 HWND，整块盖住自己的矩形）挡成中间缺一段。
        Track.Height = hover ? 10 : 6;
    }

    /// <summary>点击页数轨道中的单元格：分页模式按索引跳转，条漫模式则滚动到对应页面。</summary>
    private async void OnTrackPageClicked(object? sender, int index)
    {
        if (Vm is not { IsWebtoon: true } vm)
        {
            return;
        }

        // 网页渲染时「跳页」就是把浏览器滚到那一页，遮罩和解码都不需要。
        if (vm.IsWebStrip)
        {
            // 轨道给的是「这一话内的第几页」，网页文档的索引是条带索引：
            // 读着追加进来的下一话时两者不再相等，必须换算一次。
            var stripTarget = vm.StripIndexForChapterPage(index);
            await ScrollWebToPageAsync(stripTarget >= 0 ? stripTarget : index);
            return;
        }

        // 如果目标页已在缓存中，跳转会立即完成，无需显示遮罩。
        var stripIndex = vm.StripIndexForChapterPage(index);
        var alreadyCached = stripIndex >= 0
            && stripIndex < vm.Strip.Count
            && vm.Strip[stripIndex].IsCached;

        if (alreadyCached)
        {
            await JumpToTrackPageAsync(vm, index);
            return;
        }

        vm.IsJumping = true;
        try
        {
            // 还需解码目标页之前的那一页，否则它稍后突然显示时会把目标页向下挤动。
            await JumpToTrackPageAsync(vm, index);
        }
        finally
        {
            vm.IsJumping = false;
        }
    }

    /// <summary>
    /// 将条漫滚动到轨道上选中的页面。新加入页面的容器要经过一次布局才会创建，
    /// 位图也可能仍在解码，因此先在遮罩下加载页面，再将其定位到视口顶部。
    /// </summary>
    private async Task JumpToTrackPageAsync(ReaderViewModel vm, int index)
    {
        var stripIndex = vm.StripIndexForChapterPage(index);
        if (stripIndex < 0)
        {
            return;
        }

        // 跳页前先丢掉上一轮测量：跳页之前排着的高度补偿若在跳完之后才结算，
        // 会把偏移写回跳页之前的位置，画面先闪到别处再被贴合拉回来——读者看到的就是跳。
        DropHeightChanges();

        // 只解码目标页本身，不预加载它前面的页：遮罩只持续到这一页就绪。
        await vm.EnsureStripImagesAsync(stripIndex, stripIndex).ConfigureAwait(true);

        if (!await PrepareStripJumpAsync(vm, stripIndex).ConfigureAwait(true))
        {
            return;
        }

        // 位置由条带几何直接给出：目标页之前的页面不必逐个建出容器再量高度。
        var jumpMax = Math.Max(0, StripPanel.TotalHeight - Math.Max(1, WebtoonScroll.Viewport.Height));
        WebtoonScroll.Offset = new Avalonia.Vector(
            WebtoonScroll.Offset.X,
            Math.Clamp(StripPanel.OffsetOf(stripIndex), 0, jumpMax));
        HoldPageAtTop(stripIndex);
        vm.IsChromeVisible = true;
        RefreshStripWindowAfterJump(vm);
        ArmIdleTimer(vm);
    }

    private void RefreshStripWindowAfterJump(ReaderViewModel vm)
    {
        void Refresh()
        {
            if (!vm.IsWebtoon || WebtoonScroll.Viewport.Height < 80)
            {
                return;
            }

            UpdateStripWindow(vm, WebtoonScroll.Offset.Y, WebtoonScroll.Viewport.Height);
        }

        Dispatcher.UIThread.Post(Refresh, DispatcherPriority.Loaded);
        Dispatcher.UIThread.Post(Refresh, DispatcherPriority.Background);
    }

    /// <summary>
    /// 偏移量可能由程序直接设置（跳页、翻页键、恢复进度），此时滚动条带的新容器
    /// 还没有参与布局：高度为 0 的容器会被跳过，算出来的可见范围就会漏掉读者
    /// 正对着的那几页，界面因此保持空白，直到下一次滚动才补上。这里在布局完成之后
    /// 重算一次窗口；容器数量有限，因此重试次数也受限。
    /// </summary>
    private void ArmWindowLayoutRetry(ReaderViewModel vm)
    {
        if (_windowLayoutRetries >= 6)
        {
            return;
        }

        _windowLayoutRetries++;
        _windowLayoutTimer ??= new DispatcherTimer(
            TimeSpan.FromMilliseconds(90),
            DispatcherPriority.Background,
            (_, _) => OnWindowLayoutRetry());
        _windowLayoutTimer.Stop();
        _windowLayoutTimer.Start();
    }

    private void OnWindowLayoutRetry()
    {
        _windowLayoutTimer?.Stop();
        if (Vm is { IsWebtoon: true } vm && WebtoonScroll.Viewport.Height >= 80)
        {
            UpdateStripWindow(vm, WebtoonScroll.Offset.Y, WebtoonScroll.Viewport.Height);
        }
    }

    /// <summary>
    /// 将刚构建的条漫定位到上次阅读页。在加载遮罩仍显示时完成定位，
    /// 避免先闪现第一页再跳到目标页。
    /// </summary>
    private async Task ResumeToPageAsync(int pageIndex)
    {
        if (Vm is not { IsWebtoon: true } vm)
        {
            return;
        }

        // 网页渲染时恢复进度同样只需滚动浏览器：页面已经由网页排版好。
        if (vm.IsWebStrip)
        {
            await ScrollWebToPageAsync(pageIndex);
            return;
        }

        var stripIndex = vm.StripIndexForChapterPage(pageIndex);
        if (stripIndex < 0)
        {
            return;
        }

        // 即将进行的滚动会让视口经过许多页面；若不暂停进度回写，途中经过的页面可能会
        // 被误存为阅读位置，而不是最终目标页。
        vm.SuppressAutoProgress = true;

        // 与跳页同理：不能在恢复进度之后结算恢复之前的补偿。
        DropHeightChanges();

        // 同样只解码目标页，不额外预加载前一页。
        await vm.EnsureStripImagesAsync(stripIndex, stripIndex).ConfigureAwait(true);

        if (!await PrepareStripJumpAsync(vm, stripIndex).ConfigureAwait(true))
        {
            return;
        }

        // 位置由条带几何直接给出：目标页之前的页面不必逐个建出容器再量高度。
        var jumpMax = Math.Max(0, StripPanel.TotalHeight - Math.Max(1, WebtoonScroll.Viewport.Height));
        WebtoonScroll.Offset = new Avalonia.Vector(
            WebtoonScroll.Offset.X,
            Math.Clamp(StripPanel.OffsetOf(stripIndex), 0, jumpMax));
        HoldPageAtTop(stripIndex);

        RefreshStripWindowAfterJump(vm);
    }

    // ======================= 条漫：内嵌网页渲染 =======================

    /// <summary>网页渲染用的本地服务，切回原生控件时释放。</summary>
    private WebtoonWebHost? _webHost;
    private NativeWebView? _webView;

    /// <summary>是否允许在内嵌网页里打开开发者工具：调试版开着，发布版关掉。</summary>
#if DEBUG
    private static readonly bool WebDevToolsEnabled = true;
#else
    private static readonly bool WebDevToolsEnabled = false;
#endif

    /// <summary>
    /// 文档建好时的条带指纹（首尾两页身份 + 页数）。条带重建（换话）会让指纹变掉，
    /// 这时才需要重建文档；只是往末尾接新一话时指纹不变，读者不会被打断。
    /// </summary>
    private string? _webDocStamp;

    /// <summary>关掉网页、再让原生条带定位到网页里正读着的那一页。</summary>
    private async Task ResumeNativeStripAsync(ReaderViewModel vm, int pageIndex)
    {
        await SyncWebStripAsync().ConfigureAwait(true);

        // 切回原生后条带容器要重新参与布局、目标页也要解码，等一帧再定位。
        await Task.Yield();
        await JumpToTrackPageAsync(vm, Math.Clamp(pageIndex, 0, Math.Max(0, vm.Pages.Count - 1))).ConfigureAwait(true);
    }

    /// <summary>网页渲染是否该起来/收起。条漫模式下切到网页就启动本地图片服务并把整话页面
    /// 交给浏览器排版；切回原生控件则关掉服务，由原生条带接着显示。
    /// </summary>
    /// <param name="desired">要落到的文档索引；跳页/恢复进度时直接给，省得按当前页反推。</param>
    private async Task SyncWebStripAsync(int? desired = null)
    {
        if (Vm is not { } vm)
        {
            return;
        }

        if (!vm.IsWebStrip)
        {
            await StopWebStripAsync().ConfigureAwait(true);
            return;
        }

        if (WebStripHost is null || vm.Strip.Count == 0)
        {
            return;
        }

        var view = EnsureWebView();
        if (view is null)
        {
            return;
        }

        if (_webHost is null)
        {
            _webHost = new WebtoonWebHost();
            _webHost.PageServed += OnWebPageServed;
        }

        if (!_webHost.IsRunning)
        {
            await _webHost.StartAsync().ConfigureAwait(true);
        }

        // 整条条带都要真实宽高比：网页靠 aspect-ratio 预留每页高度，条带里预热的
        // 下一话也一起排好，滚到那里时图片落地才不会把画面顶走。
        // 只读本地缓存：没有缓存的页先用占位比例，等浏览器加载到位再把真实尺寸报回来。
        await vm.PrepareStripAspectsAsync(0, vm.Strip.Count - 1, allowNetwork: false).ConfigureAwait(true);

        if (!WebDocStillValid(vm))
        {
            // 文档页序＝条带顺序：轨道、页码、跳页都用同一套索引，不用来回换算。
            var pages = new List<WebtoonWebPage>(vm.Strip.Count);
            foreach (var page in vm.Strip)
            {
                pages.Add(new WebtoonWebPage(page.Source, page.Aspect));
            }

            // 进度条与按钮组的种子必须在 SetDocument 之前写好：文档 HTML 里的
            // window.__trackSeed 是生成那一刻取值的，晚于 SetDocument 再 SetTrack 只改到
            // 宿主字段，网页拿到的仍是 0 页、0 个格子的空种子（进度条空白、页码 0 / 0）。
            // 文档打开的位置先定下来：轨道种子必须和它对齐，否则换话重建条带时
            // 会拿上一话的页码去播种，底部高亮就停在新一话的半途。
            var stripIndex = vm.StripIndexForChapterPage(vm.ActivePageIndex);
            var index = Math.Clamp(
                desired ?? (stripIndex >= 0 ? stripIndex : vm.ActivePageIndex),
                0,
                Math.Max(0, pages.Count - 1));
            // 正在滚动时追加/重建条带，条带里可能同时躺着两话：截图这一刻的活跃页还停在
            // 上一话，按它算出来的文档页码会让新一话从上一话的页码处打开（底部进度条就
            // 「从当前页继续往下」）。轨道所属的那一话才是当前章节，以它为准重新定位。
            var trackChapter = vm.TrackPages.Count > 0 && vm.TrackPages[0] is StripPage trackFirst
                ? trackFirst.ChapterIndex
                : -1;
            if (trackChapter >= 0 && index < vm.Strip.Count)
            {
                if (vm.Strip[index].ChapterIndex != trackChapter)
                {
                    // 轨道可能还属于上一话（换话时条带先换、轨道后重建）：
                    // 这时在条带里找不到那一话，就退回本章第 1 页，
                    // 绝不把上一话的页码当成本话的开章位置。
                    var aligned = -1;
                    for (var pageIndex = 0; pageIndex < vm.Strip.Count; pageIndex++)
                    {
                        if (vm.Strip[pageIndex].ChapterIndex == trackChapter)
                        {
                            aligned = pageIndex;
                            break;
                        }
                    }

                    index = aligned >= 0 ? aligned : 0;
                }
            }

            var openPage = index < vm.Strip.Count ? vm.Strip[index] : null;
            var seedTrackIndex = openPage is null ? vm.TrackIndex : -1;
            if (openPage is not null)
            {
                for (var cellIndex = 0; cellIndex < vm.TrackPages.Count; cellIndex++)
                {
                    if (ReferenceEquals(vm.TrackPages[cellIndex], openPage))
                    {
                        seedTrackIndex = cellIndex;
                        break;
                    }
                }

                if (seedTrackIndex < 0)
                {
                    seedTrackIndex = 0;
                }
            }

            var seedCells = vm.TrackPages;
            var seedCached = new bool[seedCells.Count];
            for (var seedIndex = 0; seedIndex < seedCells.Count; seedIndex++)
            {
                seedCached[seedIndex] = seedCells[seedIndex].IsCached;
            }

            _webHost.SetTrack(
                ActualThemeVariant != Avalonia.Styling.ThemeVariant.Light,
                seedTrackIndex,
                seedCells.Count,
                seedCached,
                vm.CanGoPrevChapter,
                vm.CanGoNextChapter);

            // 网页文档一换就把提示通道重新挂一次：旧阅读界面的卸载可能晚于这里发生。
            ToastNotifier.WebSink = OnWebToastSink;
            _webHost.SetModelChoices(vm.ModelChoices, vm.ActiveModelId);
            _webHost.SetDocument(new WebtoonWebDocument(pages, ReaderStageColor()));

            // 换文档会把宿主里的气泡全清掉，这里按条带现状重新灌一遍：
            // 已经翻译过的页在重新打开网页时要立刻带着译文，不能等下一次翻译。
            _webHost.SetTranslationOptions(vm.ShowOverlay, vm.ShowOriginal, vm.Ai.BubbleOpacity, vm.Ai.FontScale);
            _webHost.SetStatus(vm is { ShowNotice: true } ? vm.NoticeText : string.Empty, vm.IsTranslating);
            _webHost.SetFavorite(vm.IsFavorite, vm.CanFavorite);
            _webHost.SetSuperResolution(vm.CanSuperResolution, Services.SuperResolution.Tier);
            _webHost.SetImageWidth(vm.ImageWidthPercent);
            for (var i = 0; i < vm.Strip.Count; i++)
            {
                _webHost.SetPageTranslation(i, BuildWebBlocks(vm.Strip[i].Translation));
            }

            _webDocStamp = WebDocStamp(vm, pages.Count);

            // 换文档只能靠一次导航生效：地址里带页码，网页一打开就落在读者停下的那一页。
            // 查询串带文档指纹：只改 # 片段的话 WebView 不会重新加载文档，会一直用旧比例排版。
            view.Source = new Uri($"{_webHost.BaseUrl}?d={Uri.EscapeDataString(_webDocStamp)}#p={index}");

            // 新文档里网页自己的 SHOTMAP 是空的：框选位置随文档一起没了，
            // 得由宿主按磁盘记录再灌一遍，__shotSet 才认得出这些编号。
            _ = PushWebShotMapAsync(vm);
            return;
        }

        if (view.Source is null)
        {
            view.Source = new Uri($"{_webHost.BaseUrl}#p={Math.Clamp(vm.WebPageIndex, 0, vm.Strip.Count - 1)}");
        }

        // 文档没换（视图被复用到同一话）时，网页里的轨道与页码可能是上一次留下的：
        // 立刻再推一次，进入界面时就不用等滚动回报才显示正确。
        PushWebTrack();
    }

    /// <summary>条带指纹：首尾两页的身份加页数，条带被重建（换话）时才变。</summary>
    private static string WebDocStamp(ReaderViewModel vm, int count)
    {
        if (count <= 0 || count > vm.Strip.Count)
        {
            return "0";
        }

        var first = vm.Strip[0];
        var last = vm.Strip[count - 1];
        return $"{first.ChapterIndex}:{first.PageIndex}|{last.ChapterIndex}:{last.PageIndex}|{count}";
    }

    /// <summary>网页当前那份文档是否还对应着条带（没有因为换话被重建过）。</summary>
    private bool WebDocStillValid(ReaderViewModel vm)
    {
        if (_webHost is null || _webDocStamp is null)
        {
            return false;
        }

        var count = _webHost.DocumentPageCount;
        if (count <= 0 || count > vm.Strip.Count)
        {
            return false;
        }

        return string.Equals(_webDocStamp, WebDocStamp(vm, count), StringComparison.Ordinal);
    }

    /// <summary>
    /// 网页控件按需创建：窗口布局稳定之后再建，能避开 WebView2 按启动时的旧尺寸
    /// 合成导致整片内容缩在中间的问题（XAML 里声明会在布局还没稳时就建好）。
    /// </summary>
    private NativeWebView? EnsureWebView()
    {
        if (_webView is not null)
        {
            return _webView;
        }

        if (WebStripHost is null)
        {
            return null;
        }

        var view = new NativeWebView();
        view.EnvironmentRequested += OnWebEnvironmentRequested;
        view.WebMessageReceived += OnWebStripMessage;
        WebStripHost.Children.Add(view);
        _webView = view;
        return view;
    }

    /// <summary>
    /// 网页控件的运行环境选项：开发者工具只在调试版打开，这样内嵌网页排版出问题时
    /// 能直接看控制台和元素尺寸；发布版保持关闭，读者手里不会多出一个调试口子。
    /// </summary>
    private void OnWebEnvironmentRequested(object? sender, WebViewEnvironmentRequestedEventArgs e)
    {
        e.EnableDevTools = WebDevToolsEnabled;
        if (!WebDevToolsEnabled)
        {
            return;
        }

        // WebView2 内建了 F12 / Ctrl+Shift+I 打开开发者工具窗口的快捷键，
        // 这里打开开关即可；再给一个可选的回环调试端口，方便用浏览器直连同一个现场。
        if (e is WindowsWebView2EnvironmentRequestedEventArgs win)
        {
            var port = Environment.GetEnvironmentVariable("SUW_CDP");
            if (!string.IsNullOrWhiteSpace(port))
            {
                win.AdditionalBrowserArguments = $"--remote-debugging-port={port}";
            }
        }
    }

    /// <summary>
    /// 调网页脚本，容忍「文档还没加载完」：WebView2 这时会抛
    /// 「Unable to invoke script before any page was loaded」。
    /// 这不是错误——页面自己会按地址里的页码定位，宿主该补的状态等 ready 消息后再推。
    /// 放任它上抛的话，异常会沿换话链路冒到 LoadChapterAsync 的 catch，
    /// 把整话内容清空成失败遮罩（表现就是刚进阅读器先看到重试界面、进度条空白、页码归零）。
    /// </summary>
    private async Task<bool> TryInvokeWebAsync(string script, NativeWebView? view = null)
    {
        var target = view ?? _webView;
        if (target is null)
        {
            return false;
        }

        try
        {
            await target.InvokeScript(script).ConfigureAwait(true);
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>把网页滚到指定页：跳页、恢复进度、点击轨道都走这里。</summary>
    private async Task ScrollWebToPageAsync(int pageIndex)
    {
        if (Vm is not { IsWebStrip: true } vm)
        {
            return;
        }

        // 换文档时直接带上目标页：否则新文档会按「当前页」反推，把刚恢复的进度打回第 1 页。
        await SyncWebStripAsync(pageIndex).ConfigureAwait(true);

        // 文档里只有已经接上去的页：条带预热出来的下一话要等到滚到底部才追加进文档。
        var reachable = _webHost?.DocumentPageCount ?? 0;
        if (reachable <= 0)
        {
            reachable = vm.Strip.Count;
        }

        var target = Math.Clamp(pageIndex, 0, Math.Max(0, Math.Min(reachable, vm.Strip.Count) - 1));
        vm.SetWebPageIndex(target, 0);
        if (_webView is not null)
        {
            await TryInvokeWebAsync($"window.__go && window.__go({target});").ConfigureAwait(true);
        }
    }

    /// <summary>关掉本地图片服务并清掉文档记忆，下次进入网页模式会重新导航。</summary>
    private async Task StopWebStripAsync()
    {
        _webDocStamp = null;

        var host = _webHost;
        _webHost = null;
        if (host is not null)
        {
            try
            {
                await host.DisposeAsync().ConfigureAwait(true);
            }
            catch
            {
                // 关服务失败不影响界面。
            }
        }

        var view = _webView;
        _webView = null;
        if (view is null)
        {
            return;
        }

        try
        {
            view.Stop();
        }
        catch
        {
            // 后端已经失联时忽略。
        }

        view.WebMessageReceived -= OnWebStripMessage;
        WebStripHost?.Children.Remove(view);
    }

    /// <summary>翻译遮罩的右键菜单：只建一份，每次打开前按点击到的页面重建行。</summary>
    private TKCode.Arc.MenuSurface? _overlayMenu;

    /// <summary>菜单当前指向的页面对象（条带页是 <see cref="StripPage"/>，单页/跨页是 <see cref="ReaderPage"/>）。</summary>
    private object? _overlayMenuPage;

    /// <summary>菜单当前指向的那一枚气泡在整页译文里的下标；-1 表示没有具体气泡。</summary>
    private int _overlayMenuBlock = -1;

    /// <summary>
    /// 原生浮层在气泡上按下右键：在指针处弹出这一页的菜单。
    /// 网页路径的气泡由页面脚本另发一条 menu 消息，走同一套菜单。
    /// </summary>
    private void OnOverlayMenuRequested(object? sender, OverlayMenuRequestedEventArgs e)
    {
        if (sender is not Control anchor)
        {
            return;
        }

        // 截图翻译的遮罩没有页码，Page 直接就是那块 ShotOverlay：菜单换成截图专用的那几条。
        if (e.Page is ViewModels.ShotOverlay shot)
        {
            ShowShotMenu(anchor, e.Position, shot);
            return;
        }

        ShowOverlayMenu(anchor, e.Position, e.Page, e.BlockIndex);
    }

    /// <summary>
    /// 弹出翻译遮罩的右键菜单：重新翻译（子菜单为五种目标语言）与删除这一页遮罩。
    /// 语言列表与设置页共用 <see cref="Models.AiSettings.TargetLanguages"/>。
    /// </summary>
    private void ShowOverlayMenu(Control anchor, Point position, object? page, int blockIndex = -1)
    {
        if (Vm is null || page is null)
        {
            return;
        }

        var menu = _overlayMenu ??= CreateOverlayMenu();
        _overlayMenuPage = page;
        _overlayMenuBlock = blockIndex;

        var retranslate = new TKCode.Arc.MenuEntry
        {
            Header = "重新翻译",
            Icon = TKCode.Arc.ArcIcons.RefreshCw
        };

        foreach (var language in Models.AiSettings.RetranslateSourceLanguages)
        {
            retranslate.Items.Add(new TKCode.Arc.MenuEntry
            {
                Header = language,
                CommandParameter = "lang:" + language
            });
        }

        AppendModelChoices(retranslate, Vm);

        menu.Items.Clear();
        menu.Items.Add(retranslate);
        menu.Items.Add(new TKCode.Arc.MenuEntry
        {
            Header = "删除这个遮罩",
            Icon = TKCode.Arc.ArcIcons.Trash2,
            IsDestructive = true,
            HasSeparatorBefore = true,
            CommandParameter = "delete"
        });

        menu.OpenAt(anchor, position, TKCode.Arc.MenuOpenFocus.Surface);
    }

    private TKCode.Arc.MenuSurface CreateOverlayMenu()
    {
        var menu = new TKCode.Arc.MenuSurface
        {
            Variant = TKCode.Arc.MenuSurfaceVariant.Context
        };
        menu.ItemClicked += OnOverlayMenuItemClicked;
        return menu;
    }

    /// <summary>
    /// 在「重新翻译」子菜单里追加「用其他模型重译」：每个不是当前使用的配置一行。
    /// 只配了一个模型就不加——只剩它自己，翻出来和直接重译没区别。
    /// 选中后这次重译临时用那份配置，不改全局当前模型。
    /// </summary>
    private static void AppendModelChoices(TKCode.Arc.MenuEntry retranslate, ReaderViewModel vm)
    {
        if (vm.ModelChoices.Count < 2)
        {
            return;
        }

        var first = true;
        foreach (var model in vm.ModelChoices)
        {
            if (string.Equals(model.Id, vm.ActiveModelId, StringComparison.Ordinal))
            {
                continue;
            }

            retranslate.Items.Add(new TKCode.Arc.MenuEntry
            {
                Header = $"用「{model.DisplayName}」重译",
                HasSeparatorBefore = first,
                CommandParameter = "model:" + model.Id
            });
            first = false;
        }
    }

    /// <summary>菜单行被选中：子菜单的语言行也被报到这里，所以用 CommandParameter 区分动作。</summary>
    private async void OnOverlayMenuItemClicked(object? sender, TKCode.Arc.MenuEntryClickedEventArgs e)
    {
        var parameter = e.Entry.CommandParameter as string;
        var page = _overlayMenuPage;
        var blockIndex = _overlayMenuBlock;
        _overlayMenuPage = null;
        _overlayMenuBlock = -1;
        if (parameter is null || page is null || Vm is not { } vm)
        {
            return;
        }

        if (parameter == "delete")
        {
            vm.DeleteOverlayBlock(page, blockIndex);
            return;
        }

        const string prefix = "lang:";
        if (parameter.StartsWith(prefix, StringComparison.Ordinal))
        {
            await vm.RetranslateOverlayAsync(page, parameter[prefix.Length..], blockIndex).ConfigureAwait(true);
        }

        const string modelPrefix = "model:";
        if (parameter.StartsWith(modelPrefix, StringComparison.Ordinal)
            && vm.FindModel(parameter[modelPrefix.Length..]) is { } profile)
        {
            await vm.RetranslateOverlayWithModelAsync(page, profile, blockIndex).ConfigureAwait(true);
        }
    }

    // ======================= 截图翻译的右键菜单 =======================

    private TKCode.Arc.MenuSurface? _shotMenu;

    /// <summary>菜单当前指向的那一块截图遮罩；null 表示在定格图空白处右键。</summary>
    private ShotOverlay? _shotMenuTarget;

    /// <summary>
    /// 截图遮罩的右键菜单。条目与页面遮罩的右键菜单完全一致：
    /// 「重新翻译」子菜单（按源语言重译这一块）与「删除这个遮罩」。
    /// 统一菜单是刻意的——读者不该因为遮罩来源不同而记两套操作。
    /// target 为 null 表示右键落在遮罩之外，这时不出菜单。
    /// </summary>
    private void ShowShotMenu(Control anchor, Point position, ShotOverlay? target)
    {
        if (Vm is not { IsShotActive: true } || target is null)
        {
            return;
        }

        _shotMenuTarget = target;

        var menu = _shotMenu ??= CreateShotMenu();
        menu.Items.Clear();

        var retranslate = new TKCode.Arc.MenuEntry
        {
            Header = "重新翻译",
            Icon = TKCode.Arc.ArcIcons.RefreshCw
        };

        foreach (var language in Models.AiSettings.RetranslateSourceLanguages)
        {
            retranslate.Items.Add(new TKCode.Arc.MenuEntry
            {
                Header = language,
                CommandParameter = "lang:" + language
            });
        }

        AppendModelChoices(retranslate, Vm);

        menu.Items.Add(retranslate);
        menu.Items.Add(new TKCode.Arc.MenuEntry
        {
            Header = "删除这个遮罩",
            Icon = TKCode.Arc.ArcIcons.Trash2,
            IsDestructive = true,
            HasSeparatorBefore = true,
            CommandParameter = "shot:delete"
        });

        menu.OpenAt(anchor, position, TKCode.Arc.MenuOpenFocus.Surface);
    }

    private TKCode.Arc.MenuSurface CreateShotMenu()
    {
        var menu = new TKCode.Arc.MenuSurface
        {
            Variant = TKCode.Arc.MenuSurfaceVariant.Context
        };
        menu.ItemClicked += OnShotMenuItemClicked;
        return menu;
    }

    /// <summary>截图遮罩菜单行被选中：语言行报 "lang:xx"，删除行报 "shot:delete"。</summary>
    private async void OnShotMenuItemClicked(object? sender, TKCode.Arc.MenuEntryClickedEventArgs e)
    {
        if (e.Entry.CommandParameter is not string parameter || Vm is not { } vm)
        {
            return;
        }

        var target = _shotMenuTarget;
        _shotMenuTarget = null;

        if (parameter == "shot:delete")
        {
            if (target is not null)
            {
                vm.RemoveShotOverlay(target);
            }

            return;
        }

        const string prefix = "lang:";
        if (parameter.StartsWith(prefix, StringComparison.Ordinal))
        {
            await vm.RetranslateShotOverlayAsync(target, parameter[prefix.Length..]).ConfigureAwait(true);
            if (vm.IsWebStrip)
            {
                SyncWebShotOverlays(vm);
            }
        }

        const string modelPrefix = "model:";
        if (parameter.StartsWith(modelPrefix, StringComparison.Ordinal)
            && vm.FindModel(parameter[modelPrefix.Length..]) is { } profile)
        {
            await vm.RetranslateShotOverlayWithModelAsync(target, profile).ConfigureAwait(true);
            if (vm.IsWebStrip)
            {
                SyncWebShotOverlays(vm);
            }
        }
    }

    /// <summary>网页里滚动/失败/重试的回调；level 由页面脚本 via invokeCSharpAction 送来。</summary>
    private void OnWebStripMessage(object? sender, WebMessageReceivedEventArgs e)
    {
        var body = e.Body;
        if (string.IsNullOrWhiteSpace(body) || Vm is not { IsWebStrip: true } vm)
        {
            return;
        }

        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(body);
            var root = document.RootElement;
            if (!root.TryGetProperty("t", out var kindElement) || kindElement.GetString() is not { } kind)
            {
                return;
            }


            // 换章/换文档的瞬间，旧文档排队的滚动回报会晚到：它带的是上一份页表的索引，
            // 套到刚重建的条带上会被 clamp 到末尾，底部轨道的高亮就跳到最后一格。
            // 消息里带着文档代号，对不上的直接丢；新文档自己会补一次 pos。
            if (root.TryGetProperty("g", out var generationElement)
                && generationElement.TryGetInt64(out var messageGeneration)
                && _webHost is { } documentHost
                && messageGeneration != documentHost.DocumentGeneration)
            {
                return;
            }

            // 条带已换成新一话、网页还没换文档的窗口里，旧文档排队的 pos 会晚到：
            // 它的页码在新条带里照样「合法」，套上去就把读者送到新一话的中途。
            // 文档指纹（首尾页 + 页数）对不上就整条丢弃，新文档打开后自己会补一次 pos。
            if (!WebDocStillValid(vm))
            {
                return;
            }

            var index = root.TryGetProperty("i", out var indexElement) ? indexElement.GetInt32() : 0;
            // 网页文档就是一份页表：页码超出文档页数的回报一定来自上一份文档
            // （刚换话、条带已重建但文档还没换），套到新条带上会被 clamp 到末尾，
            // 读者就被拽到新一话的最后一页，底部进度条也停在那里。
            if (_webHost is { } messageHost && (index < 0 || index >= messageHost.DocumentPageCount))
            {
                return;
            }

            if (kind == "pos")
            {
                var fraction = root.TryGetProperty("f", out var fractionElement) ? fractionElement.GetDouble() : 0;
                vm.SetWebPageIndex(index, fraction);

                // 每翻一页都核对一次：视口后方的图片没攒够设置里的预加载页数就继续补，
                // 不等到读者已经滚到那一页才开始取图。
                // 至少按 12 页窗口预热磁盘缓存：网页里一次快速滚动常常跨过十几页，
                // 只按设置里的预加载页数追，滚得快的读者会先看到空白。
                vm.RequestWebAhead(index, Math.Max(vm.Reader.PreloadCount, 12));

                // 预读窗口已经延伸到下一话的开头时就把下一话接上来，
                // 不等读者滚动到文档最后一行——那样会在末尾空出一屏、
                // 并且还要等一次网络取图才继续。
                MaybeAppendWebChapter(vm, index);
            }
            else if (kind == "ready")
            {
                // 网页文档加载完成：这时宿主侧的轨道与页码才是准的（建文档那一刻条带可能
                // 还没建好轨道），补推一次，进入界面不用等第一次滚动才显示正确。
                PushWebTrack();
            }
            else if (kind == "nav")
            {
                // 网页自绘的底部进度条被点了：i 是话内页号，换算成条带索引再滚过去。
                var target = vm.StripIndexForChapterPage(index);
                if (target >= 0)
                {
                    _ = ScrollWebToPageAsync(target);
                }
            }
            else if (kind == "picker")
            {
                // 网页里点了「章节」：原生浮层在网页模式下会被整块盖住，改由页面自己弹。
                PushWebPicker();
            }
            else if (kind == "pickmode")
            {
                // 网页弹层里切了方块 / 列表：写回同一个视图模式属性，下次再打开还是这个视图。
                vm.IsChapterGridMode = root.TryGetProperty("g", out var gridElement)
                    && gridElement.ValueKind == System.Text.Json.JsonValueKind.Number
                    && gridElement.GetInt32() == 1;
            }
            else if (kind == "sr")
            {
                // 网页自绘的超分挡位组：v 是 auto/balanced/low，走和原生浮动按钮同一条命令，
                // 由 ViewModel 统一改设置、重排队，再推回网页让图按新挡位重拉。
                var srTier = root.TryGetProperty("v", out var srTierElement) ? srTierElement.GetString() : null;
                vm.UseSuperResolutionCommand.Execute(srTier);
            }
            else if (kind == "imgw")
            {
                // 网页里 Ctrl+滚轮临时缩放列宽：v 是新的百分比，同样只改本次阅读。
                if (root.TryGetProperty("v", out var widthElement) && widthElement.TryGetDouble(out var widthPercent))
                {
                    vm.ImageWidthPercent = Math.Clamp(widthPercent, 20, 150);
                }
            }
            else if (kind == "chapter")
            {
                // 网页弹层里选了一话：i 是 Chapters 里的原始索引，走和原生列表同一条换话命令。
                if (index >= 0 && index < vm.Chapters.Count)
                {
                    vm.OpenChapterCommand.Execute(vm.Chapters[index]);
                }
            }
            else if (kind == "key")
            {                // 焦点在网页里时，快捷键由页面转发回来，走和原生一样的命令。
                var key = root.TryGetProperty("k", out var keyElement) ? keyElement.GetString() : null;

                // 章节浮层是宿主自己的界面：它开着的时候网页不该再抢键，
                // 否则 Esc 会一路走到 CloseCommand，把刚打开浮层的读者直接踢回详情页。
                if (vm.IsChapterPickerOpen)
                {
                    if (key is "escape" or "picker")
                    {
                        vm.IsChapterPickerOpen = false;
                    }

                    return;
                }

                switch (key)
                {
                    case "escape":
                        vm.CloseCommand.Execute(null);
                        break;
                    case "prevchapter":
                        vm.PreviousChapterCommand.Execute(null);
                        break;
                    case "nextchapter":
                        vm.NextChapterCommand.Execute(null);
                        break;
                    case "chrome":
                        vm.ToggleChromeCommand.Execute(null);
                        break;
                    case "picker":
                        vm.ToggleChapterPickerCommand.Execute(null);
                        break;
                    case "translate":
                        vm.TranslateChapterCommand.Execute(null);
                        break;
                    case "fav":
                        vm.ToggleFavoriteCommand.Execute(null);
                        break;
                }
            }
            else if (kind == "cancel")
            {
                // 网页状态胶囊上的「停止」：和宿主胶囊的按钮共用同一条命令。
                vm.CancelTranslationCommand.Execute(null);
            }
            else if (kind == "fail" && index >= 0 && index < vm.Strip.Count)
            {
                // 网页里的失败只影响这一张图：在模型上标出来，切回原生时重试按钮依旧可用。
                vm.Strip[index].MarkWebFailed();
            }
            else if (kind == "ok" && index >= 0 && index < vm.Strip.Count)
            {
                // 网页侧自己补试成功（或者读者又滚回视口补试成功）：把宿主的失败标记撤掉。
                vm.Strip[index].MarkWebLoaded();
            }
            else if (kind == "size" && index >= 0 && index < vm.Strip.Count)
            {
                // 浏览器把自己量到的真实尺寸报回来：记进条带，后续重建文档/JUMP 都用得上。
                var width = root.TryGetProperty("w", out var we) ? we.GetDouble() : 0;
                var height = root.TryGetProperty("h", out var he) ? he.GetDouble() : 0;
                if (width > 1 && height > 1)
                {
                    vm.Strip[index].LearnAspect(width / height);
                }
            }
            else if (kind == "action" && index >= 0 && index < vm.Strip.Count)
            {
                // 网页自绘右键菜单的动作：页号就是条带索引，重新翻译/删除都走与原生菜单同一对方法。
                var action = root.TryGetProperty("a", out var actionElement) ? actionElement.GetString() : null;
                var blockIndex = root.TryGetProperty("b", out var blockElement) ? blockElement.GetInt32() : -1;
                if (action == "delete")
                {
                    vm.DeleteOverlayBlock(vm.Strip[index], blockIndex);
                }
                else if (action is not null && action.StartsWith("lang:", StringComparison.Ordinal))
                {
                    _ = vm.RetranslateOverlayAsync(vm.Strip[index], action["lang:".Length..], blockIndex);
                }
                else if (action is { } picked && picked.StartsWith("model:", StringComparison.Ordinal)
                    && vm.FindModel(picked["model:".Length..]) is { } profile)
                {
                    // 网页菜单里选的「用其他模型重译」：这一次临时换模型，不改全局当前模型。
                    _ = vm.RetranslateOverlayWithModelAsync(vm.Strip[index], profile, blockIndex);
                }
            }
            else if (kind == "end")
            {
                        // 读者滚到了文档最后一页：把条带里已经有的下一话接到文档末尾。
                _ = AppendWebChapterAsync(vm);
            }
            else if (kind == "shot")
            {
                // 网页里框选完成的矩形：坐标是阅读区 DIP，换算成整屏像素后裁图。
                _ = OnWebShotSelectedAsync(vm, root);
            }
            else if (kind == "shotCancel")
            {
                // 网页里按右键或 Esc 取消了这一轮框选：已经译好的遮罩继续留着。
                vm.IsShotSelecting = false;
            }
            else if (kind == "shotAction")
            {
                // 网页里点截图遮罩的右键菜单：与原生侧同一套动作（重译这一块 / 删除这个遮罩）。
                var action = root.TryGetProperty("a", out var shotAction) ? shotAction.GetString() : null;
                var id = root.TryGetProperty("id", out var shotId) ? shotId.GetInt32() : 0;
                var target = vm.ShotOverlays.FirstOrDefault(overlay => overlay.Id == id);
                if (action == "delete")
                {
                    if (target is not null)
                    {
                        vm.RemoveShotOverlay(target);
                    }
                }
                else if (action == "close")
                {
                    vm.CloseShot();
                }
                else if (action is { } lang && lang.StartsWith("lang:", StringComparison.Ordinal))
                {
                    _ = vm.RetranslateShotOverlayAsync(target, lang["lang:".Length..]);
                }
                else if (action is { } picked && picked.StartsWith("model:", StringComparison.Ordinal)
                    && vm.FindModel(picked["model:".Length..]) is { } profile)
                {
                    _ = vm.RetranslateShotOverlayWithModelAsync(target, profile);
                }
            }
        }
        catch (Exception)
        {
            // 消息格式不对就当没收到：网页脚本不该把阅读器带崩。
        }
    }

    /// <summary>网页浏览器是否正在把下一话接到当前文档上，避免重复追加。</summary>
    private bool _webAppending;

    /// <summary>
    /// 网页里读着的页再加预加载页数就已经越过文档末尾时，提前把下一话接上。
    /// 以前只在网页报「到底了」时才追加，结果读者读到我们预读的范围尽头时文档刚好用完，
    /// 末尾空出一屏、还要再等一次取图才继续滚。
    /// </summary>
    private void MaybeAppendWebChapter(ReaderViewModel vm, int index)
    {
        if (_webAppending || _webHost is not { } host)
        {
            return;
        }

        var count = host.DocumentPageCount;
        if (count <= 0 || count > vm.Strip.Count || index < 0)
        {
            return;
        }

        // 预加载页数为 0 就没有「提前」可言，交给网页到底时的消息。
        var ahead = vm.Reader.PreloadCount;
        if (ahead <= 0)
        {
            return;
        }

        // 还够读：视口所在的页之后仍有整整一个预读窗口的页面。
        if (index + ahead < count)
        {
            return;
        }

        _ = AppendWebChapterAsync(vm);
    }

    /// <summary>
    /// 滚到网页最后一页时把下一话的页面接到文档末尾。条带在打开这一话时就已经预热了
    /// 下一话，这里多数情况只是把已有的页面发过去；只有确实已经是最后一话时才现取，
    /// 并顺手再预热再下一话，读者继续往下滚时就不会停住。
    /// </summary>
    private async Task AppendWebChapterAsync(ReaderViewModel vm)
    {
        if (_webAppending || _webHost is not { } host || _webView is not { } view)
        {
            return;
        }

        _webAppending = true;
        try
        {
            // 文档和条带对不上（换过话/还没建好）时不能追加：交给正常导航重建文档。
            if (!WebDocStillValid(vm))
            {
                await SyncWebStripAsync().ConfigureAwait(true);
                return;
            }

            var from = host.DocumentPageCount;
            if (from >= vm.Strip.Count)
            {
                // 条带里没有多余页面：要么下一话还在获取，要么已经是最后一话。
                await vm.ExtendStripAsync(1).ConfigureAwait(true);
            }

            from = host.DocumentPageCount;
            if (from >= vm.Strip.Count)
            {
                // 已经是最后一话：文档保持现状，读者就停在这里。
                return;
            }

            var to = vm.Strip.Count - 1;

            // 先补真实比例：网页靠 aspect-ratio 预留高度，用占位比例接上去的话
            // 图片落地时会把读者正在看的地方顶走。
            // 只是尽量提前拿到真实比例：超过 2.5 秒就先按占位比例排上，浏览器加载到位后
            // 自己会按真实比例改正（见 HtmlScript 的 reportSize）。
            await vm.PrepareStripAspectsAsync(from, to, TimeSpan.FromMilliseconds(2500)).ConfigureAwait(true);

            // 探测期间读者可能换过话（条带被整条重建）：那时文档和条带已经对不上，
            // 再拿老的 from 去追加会把旧文档的页序和新条带混在一起，指纹还会被写成
            // 「自身一致」，于是同步逻辑认为文档仍然有效、不重新导航，网页就卡在上一话。
            if (!WebDocStillValid(vm) || from >= vm.Strip.Count)
            {
                await SyncWebStripAsync().ConfigureAwait(true);
                return;
            }

            to = vm.Strip.Count - 1;

            var payload = new List<object>(to - from + 1);
            var pages = new List<WebtoonWebPage>(to - from + 1);
            for (var i = from; i <= to; i++)
            {
                var page = vm.Strip[i];
                payload.Add(JsonText.Obj(("s", page.Source), ("a", page.Aspect)));
                pages.Add(new WebtoonWebPage(page.Source, page.Aspect));
            }

            host.AppendPages(pages);
            _webDocStamp = WebDocStamp(vm, host.DocumentPageCount);

            // 这些页里可能已经有译文（同一话重进过或者提前翻译过），和页面一起补进去。
            var translations = new List<string>(to - from + 1);
            for (var i = from; i <= to; i++)
            {
                var blocks = BuildWebBlocks(vm.Strip[i].Translation);
                host.SetPageTranslation(i, blocks);
                translations.Add(blocks is null ? "null" : WebtoonWebHost.BlocksJson(blocks));
            }

            var json = JsonText.Serialize(payload);
            await TryInvokeWebAsync($"window.__append && window.__append({json});", view).ConfigureAwait(true);

            var trJson = "[" + string.Join(",", translations) + "]";
            await TryInvokeWebAsync($"window.__trAdd && window.__trAdd({from}, {trJson});", view).ConfigureAwait(true);

            // 继续预热再下一话：读者滚到底的速度通常比取页面快。
            _ = vm.ExtendStripAsync(1);
        }
        catch (Exception)
        {
            // 追加失败就把读者停在当前末尾：下一次滚动会再试。
        }
        finally
        {
            _webAppending = false;
        }
    }

    /// <summary>浏览器取走了一页的字节：底部轨道把这一格点亮成「已加载」。</summary>
    /// <summary>
    /// 预加载阶段从文件头量出的真实宽高比：网页排版立刻用它撑高度。
    /// 这样读者滚到这一页时，图片解码不会再改一次盒子高度。
    /// </summary>
    private void OnWebPageAspectKnown(int stripIndex, double aspect)
    {
        if (!Vm?.IsWebtoon ?? true || aspect <= 0.01)
        {
            return;
        }

        var text = aspect.ToString("0.#####", System.Globalization.CultureInfo.InvariantCulture);
        _ = TryInvokeWebAsync($"window.__aspect && window.__aspect({stripIndex}, {text});");
    }

    private void OnWebPageServed(int index, long generation, string source)
    {
        // 这个回调在 HTTP 处理线程上触发，不能直接读 Vm（Avalonia 属性跨线程访问会抛
        // InvalidOperationException），只能把索引丢回 UI 线程再取视图模型。
        Dispatcher.UIThread.Post(
            () =>
            {
                if (Vm is not { IsWebStrip: true } vm)
                {
                    return;
                }

                // 换文档之后才到的旧请求（浏览器排队的那批）不能算成新文档的已加载：
                // 索引虽然一样，指向的却是别的一页。代号对不上的直接丢。
                if (_webHost is not { } servedHost || generation != servedHost.DocumentGeneration)
                {
                    return;
                }

                // 代号还没来得及变（条带已经换、文档还没重建）时，索引同样不可信：
                // 一律按页面地址找回当前条带里真正的那一格，找不到就当这条请求已经作废。
                for (var stripIndex = 0; stripIndex < vm.Strip.Count; stripIndex++)
                {
                    if (string.Equals(vm.Strip[stripIndex].Source, source, StringComparison.Ordinal))
                    {
                        vm.MarkWebPageLoaded(stripIndex);
                        break;
                    }
                }
            },
            DispatcherPriority.Background);
    }

    /// <summary>
    /// 把翻译状态提示推给网页，由网页自己画在底部。
    /// 内嵌网页是独立原生表面，宿主那边的提示胶囊整块被它盖住，既看不见也点不到。
    /// </summary>
    private void PushWebStatus()
    {
        if (_webHost is not { } host)
        {
            return;
        }

        var vm = _vm;
        var text = vm is { ShowNotice: true } ? vm.NoticeText : string.Empty;
        var spin = vm?.IsTranslating == true;
        host.SetStatus(text, spin);

        if (_webView is null)
        {
            return;
        }

        var json = JsonText.Str(text);
        _ = _webView.InvokeScript(
            $"window.__status && window.__status({json}, {(spin ? "true" : "false")});");
    }

    /// <summary>
    /// 章节选择弹层在网页渲染时交给页面自己画：原生浮层压不到 WebView2 上，
    /// 读者既看不见也点不到。这里把整份章节清单（编号、进度行、是否当前）推过去，
    /// 页面里的搜索与点选都在网页内完成，选中的原始索引再送回宿主换话。
    /// </summary>
    private void PushWebPicker()
    {
        if (_vm is not { } vm || _webView is null || vm.Chapters.Count == 0)
        {
            return;
        }

        var current = 0;
        for (var i = 0; i < vm.Chapters.Count; i++)
        {
            if (ReferenceEquals(vm.Chapters[i], vm.Chapter))
            {
                current = i;
                break;
            }
        }

        var builder = new System.Text.StringBuilder(vm.Chapters.Count * 72 + 128);
        builder.Append("window.__picker && window.__picker({s:")
            .Append(JsonText.Str($"共 {vm.Chapters.Count} 话"))
            .Append(",i:").Append(current)
            .Append(",g:").Append(vm.IsChapterGridMode ? "1" : "0")
            .Append(",list:[");
        for (var i = 0; i < vm.Chapters.Count; i++)
        {
            var chapter = vm.Chapters[i];
            if (i > 0)
            {
                builder.Append(',');
            }

            var line = string.IsNullOrWhiteSpace(chapter.PickerLine) ? chapter.TitleLabel : chapter.PickerLine;
            builder.Append("{i:").Append(i)
                .Append(",n:").Append(JsonText.Str(chapter.PickerNumberLabel))
                .Append(",t:").Append(JsonText.Str(line))
                .Append(",s:").Append(JsonText.Str(chapter.PickerNumber))
                .Append(",h:").Append(JsonText.Str(chapter.FullTitleHint))
                .Append(",r:").Append(chapter.HasProgress ? "1" : "0")
                .Append(",c:").Append(ReferenceEquals(chapter, vm.Chapter) ? "1" : "0")
                .Append('}');
        }

        builder.Append("]});");
        _ = TryInvokeWebAsync(builder.ToString());
    }

    /// <summary>
    /// 底部进度条与右下角按钮组在网页渲染时交给页面自己画：内嵌网页是独立原生表面，
    /// 宿主画在这个位置的控件会被整块盖住。这里把页码、格子缓存标记与导航可用性推过去。
    /// </summary>
    private void PushWebTrack()
    {
        if (_webHost is not { } host || _vm is not { } vm)
        {
            return;
        }

        var cells = vm.TrackPages;
        var cached = new bool[cells.Count];
        for (var i = 0; i < cells.Count; i++)
        {
            cached[i] = cells[i].IsCached;
        }

        var dark = ActualThemeVariant != Avalonia.Styling.ThemeVariant.Light;
        host.SetTrack(dark, vm.TrackIndex, cells.Count, cached, vm.CanGoPrevChapter, vm.CanGoNextChapter);

        // 格子会在预加载完成时逐个变成「已加载」，订阅它们才能让轨道实时重画。
        ObserveWebTrackCells(cells);

        if (_webView is null)
        {
            return;
        }

        var builder = new System.Text.StringBuilder(cached.Length * 2 + 112);
        builder.Append("window.__track && window.__track({d:").Append(dark ? "true" : "false")
            .Append(",i:").Append(Math.Max(0, vm.TrackIndex))
            .Append(",n:").Append(cells.Count)
            .Append(",p:").Append(vm.CanGoPrevChapter ? "true" : "false")
            .Append(",x:").Append(vm.CanGoNextChapter ? "true" : "false")
            .Append(",c:[");
        for (var i = 0; i < cached.Length; i++)
        {
            if (i > 0)
            {
                builder.Append(',');
            }

            builder.Append(cached[i] ? '1' : '0');
        }

        builder.Append("]});");
        _ = _webView.InvokeScript(builder.ToString());
    }

    /// <summary>
    /// 网页的进度条由页面自己画，只有宿主推送才会重画。预加载把某一页的字节取回来时
    /// 页码并不变，光靠 TrackIndex 推送，「已加载」的格子要等到下次翻页才亮起来。
    /// 这里盯住每一格的 IsCached，攒一次再整条推给网页。
    /// </summary>
    private void ObserveWebTrackCells(IReadOnlyList<ITrackCell> cells)
    {
        if (_webTrackObserved.Count == cells.Count)
        {
            var same = true;
            for (var i = 0; i < cells.Count; i++)
            {
                if (ReferenceEquals(_webTrackObserved[i], cells[i]))
                {
                    continue;
                }

                same = false;
                break;
            }

            if (same)
            {
                return;
            }
        }

        ReleaseWebTrackCells();
        foreach (var cell in cells)
        {
            cell.PropertyChanged += OnWebTrackCellChanged;
            _webTrackObserved.Add(cell);
        }
    }

    private void ReleaseWebTrackCells()
    {
        foreach (var cell in _webTrackObserved)
        {
            cell.PropertyChanged -= OnWebTrackCellChanged;
        }

        _webTrackObserved.Clear();
    }

    private void OnWebTrackCellChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ITrackCell.IsCached) || _webTrackPushPending)
        {
            return;
        }

        // 一话几十页会连着触发几十次（有的还来自解码线程），合并成一次推送；
        // Dispatcher.Post 本身线程安全，所以不用关心事件从哪条线程来。
        _webTrackPushPending = true;
        Dispatcher.UIThread.Post(
            () =>
            {
                _webTrackPushPending = false;
                if (_vm is { IsWebStrip: true })
                {
                    PushWebTrack();
                }
            },
            DispatcherPriority.Background);
    }

    /// <summary>
    /// 结果提示在网页渲染时也交给网页自己画。Arc 的 Toast 落在窗口右下角，
    /// 内嵌网页是独立原生表面，会把它整块盖住，读者看不见任何反馈。
    /// </summary>
    private bool OnWebToastSink(string text, TKCode.Arc.ToastKind kind)
    {
        if (_vm is not { IsWebStrip: true } || _webView is not { } webView)
        {
            return false;
        }

        var json = JsonText.Str(text ?? string.Empty);
        _ = webView.InvokeScript(
            $"window.__toast && window.__toast({json}, {(kind == TKCode.Arc.ToastKind.Error ? "true" : "false")});");
        return true;
    }

    /// <summary>
    /// 翻译层的显示开关与外观推给网页。网页里的气泡是 HTML 画的，光靠数据绑定不会自己变。
    /// </summary>
    private void PushWebTranslationOptions()
    {
        if (_webHost is not { } host || _vm is not { } vm)
        {
            return;
        }

        host.SetTranslationOptions(vm.ShowOverlay, vm.ShowOriginal, vm.Ai.BubbleOpacity, vm.Ai.FontScale);
        if (_webView is null)
        {
            return;
        }

        // 「重新翻译 → 用其他模型重译」的候选也跟着设置走：模型页改完回到阅读器，
        // 网页菜单不必等下次换章重建文档就能看到新模型。
        host.SetModelChoices(vm.ModelChoices, vm.ActiveModelId);
        var models = JsonText.Serialize(
            vm.ModelChoices.Select(model => JsonText.Obj(("id", model.Id), ("name", model.DisplayName))));
        var activeModel = JsonText.Str(vm.ActiveModelId);
        _ = _webView.InvokeScript($"window.__models={models};window.__actmodel={activeModel};");

        var json = JsonText.Serialize(JsonText.Obj(
            ("o", vm.ShowOriginal),
            ("a", vm.Ai.BubbleOpacity),
            ("s", vm.Ai.FontScale)));

        var on = vm.ShowOverlay ? "true" : "false";
        _ = _webView.InvokeScript(
            $"window.__trToggle && window.__trToggle({on});window.__trOpts && window.__trOpts({json});");
    }

    /// <summary>
    /// 网页底色取阅读区主题色，让浏览器那块表面和周围的舞台同色。
    /// 这里只能给 CSS 的 #RRGGBB：Avalonia 的 Color.ToString() 是 #AARRGGBB，
    /// 八位十六进制在 CSS 里按 #RRGGBBAA 解析，会被当成几乎全透明。
    /// </summary>
    private string ReaderStageColor()
    {
        if (this.TryFindResource("ReaderStageBrush", ActualThemeVariant, out var resource)
            && resource is Avalonia.Media.ISolidColorBrush brush)
        {
            var color = brush.Color;
            return $"#{color.R:X2}{color.G:X2}{color.B:X2}";
        }

        return "#111111";
    }

    /// <summary>
    /// 重新启用阅读进度回写。在恢复进度后首次收到真实用户输入时调用；此前页面变化来自自动滚动，
    /// 若记录这些变化，会把已保存的位置从读者上次停留的页面移开。
    /// </summary>
    private void ReleaseResumeSuppression()
    {
        if (Vm is { SuppressAutoProgress: true } vm)
        {
            vm.SuppressAutoProgress = false;
        }
    }

    /// <summary>
    /// 跳页/恢复进度前准备条带：把目标页附近的控件建出来，并等首次布局量出条带宽度
    /// （每页高度按「宽度 ÷ 宽高比」算，宽度为零时位置只是估算值）。
    /// </summary>
    private async Task<bool> PrepareStripJumpAsync(ReaderViewModel vm, int stripIndex)
    {
        var count = vm.Strip.Count;
        if (stripIndex < 0 || count == 0)
        {
            return false;
        }

        RealizeStripRange(
            vm,
            Math.Max(0, stripIndex - 1),
            Math.Min(count - 1, stripIndex + 3),
            force: true);

        for (var attempt = 0; attempt < 40; attempt++)
        {
            if (StripPanel.Bounds.Width > 1 && StripPanel.Bounds.Height > 1)
            {
                return true;
            }

            await Task.Delay(25);
        }

        return StripPanel.Bounds.Width > 1;
    }

    private ReaderViewModel? Vm => DataContext as ReaderViewModel;

    protected override void OnDataContextChanged(EventArgs e)
    {
        if (_vm is not null)
        {
            _vm.PropertyChanged -= OnViewModelPropertyChanged;
            _vm.ChapterPickerOpening -= CaptureWebStillBeforePickerAsync;
            _vm.WebPickerRequested -= PushWebPicker;
            _vm.Strip.CollectionChanged -= OnStripChanged;
            _vm.ShotOverlays.CollectionChanged -= OnShotOverlaysChanged;
            _vm.PageAspectKnown -= OnWebPageAspectKnown;
            foreach (var page in _hookedPages)
            {
                page.ImageLoaded -= OnStripPageImageLoaded;
                page.PropertyChanged -= OnStripPagePropertyChanged;
            }

            _hookedPages.Clear();
        }

        _vm = Vm;
        if (_vm is not null)
        {
            _vm.PropertyChanged += OnViewModelPropertyChanged;
            _vm.ChapterPickerOpening += CaptureWebStillBeforePickerAsync;
            _vm.WebPickerRequested += PushWebPicker;
            _vm.Strip.CollectionChanged += OnStripChanged;
            _vm.ShotOverlays.CollectionChanged += OnShotOverlaysChanged;
            _vm.PageAspectKnown += OnWebPageAspectKnown;
            _vm.ResumeHandler = ResumeToPageAsync;
        }

        StripPanel.Items = _vm?.Strip;
        SyncStripPageHooks();
        ApplyChrome(forceShow: true);
        base.OnDataContextChanged(e);
    }

    /// <summary>
    /// 章节浮层打开前先拍一张网页画面。浮层一开 <c>WebStripHost</c> 就会被收起，
    /// 不先拍下来，浮层背后只剩一片空舞台色，看起来像网页被拿走了。
    /// </summary>
    private async Task CaptureWebStillBeforePickerAsync()
    {
        // 网页模式下的章节弹层由页面自己画，背后就是活的网页，不需要定格截图。
        if (_vm is null || _vm.IsWebStrip || !_vm.IsWebStripLive)
        {
            WebStill.Source = null;
            return;
        }

        if (WebStripHost.Bounds.Width < 2 || WebStripHost.Bounds.Height < 2)
        {
            WebStill.Source = null;
            return;
        }

        var top = TopLevel.GetTopLevel(this);
        if (top is null || WebStripHost.TranslatePoint(new Point(0, 0), top) is not { } origin)
        {
            WebStill.Source = null;
            return;
        }

        var scale = top.RenderScaling;
        var size = new PixelSize(
            Math.Max(1, (int)Math.Round(WebStripHost.Bounds.Width * scale)),
            Math.Max(1, (int)Math.Round(WebStripHost.Bounds.Height * scale)));
        var rect = new PixelRect(top.PointToScreen(origin), size);

        // 抓屏是纯 GDI 拷贝 + 编码，和 UI 线程无关：丢到线程池去，浮层不必等它。
        // 垫底图只用来充当「压暗的网页」，缩小一半再编码，几十毫秒就能回来。
        var shot = await Task.Run(() => ScreenCapture.Capture(rect, 0.55)).ConfigureAwait(true);

        // 抓不到（非 Windows / DC 失败）就留空：浮层依旧能用，只是背景变回空色。
        WebStill.Source = shot;
    }

    /// <summary>
    /// 让条带里的每一页都把 <see cref="StripPage.ImageLoaded"/> 接到
    /// <see cref="OnStripPageImageLoaded"/> 上，并退订已经离开条带的页面。
    /// </summary>
    private void SyncStripPageHooks()
    {
        if (_vm is null)
        {
            return;
        }

        foreach (var page in _vm.Strip)
        {
            if (_hookedPages.Add(page))
            {
                page.ImageLoaded += OnStripPageImageLoaded;
                page.PropertyChanged += OnStripPagePropertyChanged;
            }
        }

        if (_hookedPages.Count == _vm.Strip.Count)
        {
            return;
        }

        var live = new HashSet<StripPage>(_vm.Strip);
        List<StripPage>? dead = null;
        foreach (var page in _hookedPages)
        {
            if (!live.Contains(page))
            {
                (dead ??= new List<StripPage>()).Add(page);
            }
        }

        if (dead is null)
        {
            return;
        }

        foreach (var page in dead)
        {
            page.ImageLoaded -= OnStripPageImageLoaded;
            page.PropertyChanged -= OnStripPagePropertyChanged;
            _hookedPages.Remove(page);
        }
    }

    /// <summary>
    /// 截图遮罩增删或译好一块之后，把最新状态推给网页（网页模式），
    /// 或者让原生那条路径在删空时自动退出截图态（VM 自己通知属性）。
    /// </summary>
    private void OnShotOverlaysChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (_vm is { IsWebStrip: true } vm)
        {
            SyncWebShotOverlays(vm);
        }
    }

    private void OnStripChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        SyncStripPageHooks();

        // 追加进来的页面也要进几何表，否则它们会被当成 0 高挤在末尾。
        StripPanel.InvalidateGeometry();

        // 条带刚建好（逐页加入）时网页还没拿到真实宽高比，那一次同步拿到的
        // 是全 0.695 的占位比例。等这一批页面加完再同步一次，页面才会按真实比例排版。
        if (e.Action != System.Collections.Specialized.NotifyCollectionChangedAction.Reset
            && _vm is { IsWebStrip: true })
        {
            _stripSyncTimer.Stop();
            _stripSyncTimer.Start();
        }

        // reset 意味着条带已为另一话重建：清空滚动记忆，
        // 免得新一话立刻把上一话拉进来，并从它的顶部开始，
        // 而不是沿用上一话的偏移量。
        if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
        {
            // 换了新的一话：旧控件绑着的是上一话的页面对象，索引也不再对应。
            ReleaseStripViews(_vm);
            StripPanel.Items = _vm?.Strip;
            _lastOffset = 0;
            DropHeightChanges();
            _stripWindowIndex = -1;
            _stripWindowTimer.Stop();

            // 新一话的布局还没排出来之前，滚动容器里仍是上一话的偏移量；这时候让窗口计算
            // 跑一轮，就会按旧进度去解析新章节的页、把预加载派发到章节尾部去。先挂起，
            // 等偏移量真正归零、布局出来之后再补跑一次。
            _stripResetPending = true;
            _predictShiftSum = 0;
            _stripWindowFirst = 0;
            _stripWindowLast = 0;

            // 网页模式换了文档（另一话）：重新导航到这一话的页面清单。
            _ = SyncWebStripAsync();

            // 从已保存进度恢复的这一话绝不能被拖回第一页：
            // 恢复滚动就在这次 reset 之后紧跟着执行，并以它为准。
            var resuming = Vm is { StartPage: > 0 };

            Dispatcher.UIThread.Post(
                () =>
                {
                    if (!resuming)
                    {
                        WebtoonScroll.Offset = new Avalonia.Vector(0, 0);

                        // 新的一话总是从第一页开始。
                        Vm?.ResetToFirstPage();
                    }

                    // 章节按钮点击后仍会保持焦点，会吞掉阅读器的键盘处理——
                    // 把焦点收回来。
                    Focus();

                    if (_stripResetPending)
                    {
                        _lastOffset = WebtoonScroll.Offset.Y;
                        _stripResetPending = false;
                        if (Vm is { } ready)
                        {
                            UpdateStripWindow(ready, _lastOffset, WebtoonScroll.Viewport.Height);
                        }
                    }
                },
                DispatcherPriority.Loaded);
        }
    }

    /// <summary>
    /// 挂接在模板的 <c>Image Loaded</c> 上：绘制页面的控件已进入可视化树，
    /// 于是页面与它的图片建立了关联。
    /// </summary>
    private void OnStripImageLoaded(object? sender, RoutedEventArgs e)
    {
        if (sender is Image image && image.DataContext is StripPage page)
        {
            page.ImageView = image;
        }
    }

    /// <summary>
    /// 某一页的比例变了（位图到达，或文件头探测出了真实比例）。这里不等布局跑完再按
    /// 实测高差补：那时新高度已经排好、画面可能已经渲染过一帧，读者会看到内容先跳一下
    /// 再被拉回来。改成按「宽度 ÷ 新比例」预先把偏移写下去，比例变化与偏移修正落在
    /// 同一次布局里，画面上不会出现那一帧错位。
    ///
    /// 只有整页都位于视口顶边之上才会影响下方内容；正被顶边切着的那一页按切掉的比例折算，
    /// 与布局之后按实测高差补的规则保持一致。
    /// </summary>
    private void OnStripPageImageLoaded(object? sender, EventArgs e)
    {
        if (sender is StripPage page)
        {
            OnStripPageAspectChanged(page);
        }
    }

    /// <summary>
    /// 某一页拿到了译文（或译文被清掉）。原生条带由 TranslationOverlay 自己重绘，
    /// 这里只负责把网页路径也接上：气泡必须画进 HTML，网页是独立原生表面，
    /// 任何 Avalonia 浮层都压不到它上面。
    /// </summary>
    private void OnStripPagePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(StripPage.Translation) || sender is not StripPage page)
        {
            return;
        }

        if (_vm is not { IsWebStrip: true } vm)
        {
            return;
        }

        var index = vm.Strip.IndexOf(page);
        if (index < 0)
        {
            return;
        }

        var blocks = BuildWebBlocks(page.Translation);
        _webHost?.SetPageTranslation(index, blocks);
        if (_webView is null || _webHost is null)
        {
            return;
        }

        // 已经打开着的网页：就地补上这一页的气泡，不必重建文档。
        var json = blocks is null ? "null" : WebtoonWebHost.BlocksJson(blocks);
        _ = _webView.InvokeScript($"window.__trSet && window.__trSet({index}, {json});");
    }

    /// <summary>把一页的翻译换成网页用的最小气泡表示；没有任何译文时返回 null。</summary>
    private static List<WebtoonWebBlock>? BuildWebBlocks(PageTranslation? translation)
    {
        if (translation is not { IsEmpty: false })
        {
            return null;
        }

        var blocks = new List<WebtoonWebBlock>(translation.Blocks.Count);
        for (var index = 0; index < translation.Blocks.Count; index++)
        {
            var block = translation.Blocks[index];
            var original = block.Original ?? string.Empty;
            var translated = string.IsNullOrWhiteSpace(block.Translated) ? original : block.Translated;
            if (string.IsNullOrWhiteSpace(translated) && string.IsNullOrWhiteSpace(original))
            {
                continue;
            }

            blocks.Add(new WebtoonWebBlock(
                Math.Clamp(block.X, 0, 1),
                Math.Clamp(block.Y, 0, 1),
                Math.Clamp(block.W, 0.002, 1),
                Math.Clamp(block.H, 0.002, 1),
                original,
                translated,
                block.Kind,
                index));
        }

        return blocks.Count > 0 ? blocks : null;
    }

    private void OnStripPageAspectChanged(StripPage page)
    {
        // 网页渲染不参与高度补偿：它的预排版与滚动都由浏览器负责。
        if (_vm is not { IsNativeStrip: true } vm || _dragging)
        {
            return;
        }

        var viewportHeight = WebtoonScroll.Viewport.Height;
        if (viewportHeight < 80)
        {
            return;
        }

        var index = vm.Strip.IndexOf(page);
        if (index < 0 || index >= vm.Strip.Count)
        {
            return;
        }

        var aspect = page.Aspect;
        var previous = page.PreviousAspect;
        if (aspect <= 0.01 || previous <= 0.01)
        {
            StripPanel.InvalidateGeometry();
            return;
        }

        // 页面显示宽度：面板宽度被「最大页宽」夹住，和 PageSurface 的 MaxWidth 一致。
        var panelWidth = StripPanel.Bounds.Width;
        if (panelWidth <= 1)
        {
            panelWidth = StripPanel.ContentWidth;
        }

        var pageWidth = Math.Min(Math.Max(1, panelWidth), WebtoonStripPanel.MaxPageWidth);
        var header = page.IsChapterStart ? WebtoonStripPanel.HeaderHeight : 0;
        var oldHeight = header + pageWidth / previous;
        var newHeight = header + pageWidth / aspect;
        var heightDelta = newHeight - oldHeight;
        if (Math.Abs(heightDelta) < 0.5)
        {
            StripPanel.InvalidateGeometry();
            return;
        }

        // 面板的几何还没重算（比例刚变），OffsetOf 拿到的是变化之前的位置，
        // 正好用来判断这一页是否整个位于视口顶边之下。
        var offset = WebtoonScroll.Offset.Y;
        var pageTop = StripPanel.OffsetOf(index);
        var nominalOffset = offset - _predictShiftSum;
        var above = nominalOffset - pageTop;
        if (above < -1)
        {
            // 整页都在视口下方：高度变长只把它自己往下推，读者眼前的内容不动。
            StripPanel.InvalidateGeometry();
            return;
        }

        var fraction = Math.Clamp(above / Math.Max(1, oldHeight), 0, 1);
        var shift = heightDelta * fraction;

        // 跨度太大时不认为是「一页落定」：整章重排、页面换身份都可能让它跳一下。
        if (Math.Abs(shift) > 4000)
        {
            StripPanel.InvalidateGeometry();
            return;
        }

        if (Math.Abs(shift) >= 0.5)
        {
            var max = Math.Max(0, StripPanel.TotalHeight - Math.Max(1, viewportHeight));
            var target = Math.Clamp(offset + shift, 0, max);
            Dbg($"[P] idx={index} old={oldHeight:0.#} new={newHeight:0.#} frac={fraction:0.###} shift={shift:0.#} off={offset:0.#} tgt={target:0.#}");

            WriteOffsetKeepingWheel(target);
            _lastOffset = target;
            _predictShiftSum += shift;
        }

        // 记下新高度：布局跑完后的第二次补偿不会再为这一页补一遍。
        _pageHeights[index] = newHeight;
        StripPanel.InvalidateGeometry();
    }

    /// <summary>
    /// 最近一次布局里各页的真实高度。视口顶边之上的页面从占位高度换成真实高度时，
    /// 视口下方的内容会整段平移；有了这张表就能直接量出净高差，把偏移补回去。
    /// 读者滚动不会改变任何一页的高度，所以它不会把滚动当成高度变化。
    /// </summary>
    private readonly Dictionary<int, double> _pageHeights = new();

    /// <summary>
    /// 恢复进度、跳页之后要钉在视口顶边的那一页。条带是虚拟化列表，视口上方的页面
    /// 尚未真实测量，先按平均页高估算；它们陆续落定时，目标页在内容坐标里的位置会
    /// 整段偏移，只靠「视口下方第一页」当锚点会跟着换页，于是落点越跑越远。
    /// 这里在读者没有输入期间直接把偏移写回目标页的真实位置（读者一滚就撤掉），
    /// 页面因此始终贴在顶边。
    /// </summary>
    private int _holdIndex = -1;
    private DateTime _holdUntil = DateTime.MinValue;

    /// <summary>
    /// 图片到达时按「预测高度」先写下的偏移总和。写的时候布局还是旧的，若同一轮里
    /// 又有第二页落定，必须用减掉这笔之后的偏移去算它被顶边切掉多少，否则第二页会少补。
    /// 每次布局跑完（<see cref="CompensateLayout"/>）归零。
    /// </summary>
    private double _predictShiftSum;

    /// <summary>已经挂上 <see cref="StripPage.ImageLoaded"/> 的页面，条带变化时据此增删订阅。</summary>
    private readonly HashSet<StripPage> _hookedPages = new();

    /// <summary>
    /// 条带重新布局后修正偏移：视口顶边之上各页的高差之和，就是视口下方内容被推走的距离，
    /// 把这笔距离补回偏移，读者正在看的内容因此原地不动。
    ///
    /// 用实测高差而不是「宽度 ÷ 比例」估算，是因为前者天然覆盖所有会改变排版的来源：
    /// 文件头探测出的比例、解码后的真实比例、甚至上一话前置进来的整章内容，只要布局
    /// 真的变了，补的就是真实像素数，不会因为页面宽度或比例判断偏差而补多补少。
    /// </summary>
    private void CompensateLayout()
    {
        // 布局已经按新高度做完了：图片到达时预写的那笔偏移不再「还悬着」。
        _predictShiftSum = 0;

        // 网页渲染的排版不归我们管：高度补偿只服务原生条带。
        if (_vm is not { IsNativeStrip: true } vm || _dragging)
        {
            _pageHeights.Clear();
            return;
        }

        var viewportHeight = WebtoonScroll.Viewport.Height;
        if (viewportHeight < 80)
        {
            return;
        }

        var offset = WebtoonScroll.Offset.Y;

        if (_holdIndex >= 0)
        {
            // 只在读者没有任何输入时钉住：一旦滚轮/按键/拖拽发生，立刻交回常规锚点，
            // 否则「每次布局都把页面贴回顶边」就成了与读者抢滚动的手。
            if (DateTime.UtcNow > _holdUntil)
            {
                // 钉住期间上方页面落定的位移已由写入的绝对位置承担，表里的高度
                // 也是落定之后的：松手时必须丢掉，否则下一次布局会把同一笔高差
                // 再补一遍，落点被拉走好几页。
                _holdIndex = -1;
                _pageHeights.Clear();
            }
            else
            {
                // 直接改写到目标页的几何位置，而不是按差值补：它上方的页从「估算高度」
                // 换成真实高度时，差值补法会把换锚点的那一次位移当成无关变化丢掉，
                // 落点于是越跑越偏（恢复进度时实测能偏五六页）。
                var holdMax = Math.Max(0, StripPanel.TotalHeight - Math.Max(1, viewportHeight));
                var holdTarget = Math.Clamp(StripPanel.OffsetOf(_holdIndex), 0, holdMax);

                // 钉住期间偏移由目标页的位置决定，上方各页的高度变化不再单独补偿；
                // 这里只把它们的新高度记进表里，免得松手后把已经补过的差再补一遍。
                CacheVisibleHeights(vm);
                if (Math.Abs(holdTarget - offset) >= 0.5)
                {
                    Dbg($"HOLD idx={_holdIndex} y={StripPanel.OffsetOf(_holdIndex):0.#} off={offset:0.#} tgt={holdTarget:0.#}");
                    WriteOffsetKeepingWheel(holdTarget);
                    _lastOffset = holdTarget;
                }

                return;
            }
        }

        // 补偿按「视口顶边之上各页的净高差」算，而不是按锚点页的位置差：
        // 视口上方某页从占位高度换成真实高度时，视口下方的内容会整段平移，读者正在
        // 滚动时也必须照样补，否则每落定一页画面就往前跳一次（上滚时表现为「自动向下跳」）。
        var from = Math.Max(0, _stripWindowFirst - 14);
        var to = Math.Min(vm.Strip.Count - 1, _stripWindowLast + 4);
        var shift = 0.0;
        var changed = 0;
        for (var i = from; i <= to; i++)
        {
            var height = StripPanel.HeightOf(i);
            if (height <= 1)
            {
                continue;
            }

            if (!_pageHeights.TryGetValue(i, out var oldHeight))
            {
                _pageHeights[i] = height;
                continue;
            }

            _pageHeights[i] = height;
            // 容差 1px：预测补偿（OnStripPageAspectChanged）已按比例预写过偏移，这里再按
            // 几何高度补一次时亚像素差异会让两条路径来回写、互相推翻。
            if (oldHeight <= 1 || Math.Abs(height - oldHeight) < 1)
            {
                continue;
            }

            // 只有位于视口顶边之上的页会把整段内容推走。正被顶边切着的那一页按
            // 「顶边落在它里面的比例」折算：它的图片本身在缩放，读者看到的相对位置不变。
            var top = StripPanel.OffsetOf(i);
            var above = offset - top;
            if (above <= 0)
            {
                continue;
            }

            var fraction = Math.Clamp(above / height, 0, 1);
            Dbg($"PAGE i={i} old={oldHeight:0.#} new={height:0.#} y={top:0.#} off={offset:0.#} frac={fraction:0.###}");
            shift += (height - oldHeight) * fraction;
            changed++;
        }

        if (changed == 0 || Math.Abs(shift) < 0.5)
        {
            return;
        }

        // 跨度太大时不认为是「页面落定」：整章重排、页面换身份都可能让它跳一下，这时只重取基准。
        if (Math.Abs(shift) > 4000)
        {
            Dbg($"DROP changed={changed} shift={shift:0.#} off={offset:0.#} first={_stripWindowFirst} last={_stripWindowLast} ext={WebtoonScroll.Extent.Height:0.#}");
            return;
        }

        var max = Math.Max(0, WebtoonScroll.Extent.Height - Math.Max(1, viewportHeight));
        var target = Math.Clamp(offset + shift, 0, max);
        Dbg($"SHIFT changed={changed} shift={shift:0.#} off={offset:0.#} tgt={target:0.#} first={_stripWindowFirst} last={_stripWindowLast} ext={WebtoonScroll.Extent.Height:0.#}");

        // 这次调整不是读者在滚动：进度回写、边缘检测都不应对它做出反应。
        WriteOffsetKeepingWheel(target);
        _lastOffset = target;
    }

    /// <summary>
    /// 视图被重置（切章、跳页、滚轮、拖拽）：旧布局的锚点不再描述任何东西，
    /// 必须丢掉，否则下一次布局会把重置前后的差当成位移补进偏移。
    /// </summary>
    private void DropHeightChanges()
    {
        _holdIndex = -1;
        _pageHeights.Clear();
    }

    /// <summary>读者一有输入就撤掉钉住的页面，让补偿回到「跟着视口顶边走」的常规行为。</summary>
    private void ReleaseHold()
    {
        // 同上：钉住期间的高度变化已经算进偏移，松手后不能重新补一次。
        _holdIndex = -1;
        _pageHeights.Clear();
    }

    /// <summary>把某一页钉在视口顶边：跳页与恢复进度之后，等上方页面落定再交回常规补偿。</summary>
    private void HoldPageAtTop(int stripIndex)
    {
        _holdIndex = stripIndex;
        _holdUntil = DateTime.UtcNow.AddSeconds(60);
        _pageHeights.Clear();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // 超分挡位切换：原生那边已经由 ViewModel 重新排队，网页这边要让每张图按新挡位重拉。
        if (e.PropertyName is nameof(ReaderViewModel.IsSuperResolutionOff)
                or nameof(ReaderViewModel.IsSuperResolutionAuto)
                or nameof(ReaderViewModel.IsSuperResolutionBalanced)
                or nameof(ReaderViewModel.IsSuperResolutionLow)
            && _vm is { } srVm
            && _webView is { } srWeb)
        {
            var enabled = !srVm.IsSuperResolutionOff;
            var on = enabled ? "true" : "false";
            var tier = Services.SuperResolution.Tier;
            _webHost?.SetSuperResolution(enabled, tier);
            _ = srWeb.InvokeScript($"window.__sr && window.__sr({on}, '{tier}');");
            return;
        }

        // 收藏状态变了：网页按钮跟原生那颗心共用一个开关，网页模式下要把颜色和提示同步过去。
        if (e.PropertyName == nameof(ReaderViewModel.IsFavorite) && _vm is { } favVm && _webView is { } favWeb)
        {
            var on = favVm.IsFavorite ? "true" : "false";
            var can = favVm.CanFavorite ? "true" : "false";
            _ = favWeb.InvokeScript($"window.__fav && window.__fav({on}, {can});");
            return;
        }

        // 图片宽度变了：网页文档的列宽由页面脚本按百分比自己算，宿主只把值推过去。
        if (e.PropertyName == nameof(ReaderViewModel.ImageWidthPercent) && _vm is { } widthVm && _webView is { } widthWeb)
        {
            var pct = widthVm.ImageWidthPercent.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);
            _ = widthWeb.InvokeScript($"window.__imgW && window.__imgW({pct});");
            return;
        }

        // 换话时立刻让网页立起加载遮罩：页面列表还要等网络，这段时间旧文档若停在原地，
        // 读者看到的就是「按了下一话没反应」，过几秒才突然跳过去。
        if (e.PropertyName == nameof(ReaderViewModel.IsJumping) && _vm is { IsJumping: true } && _webView is { } loadingWeb)
        {
            _ = TryInvokeWebAsync("window.__load && window.__load(true, '正在载入章节…');", loadingWeb);
            return;
        }

        // 进入阅读器（或切换章节）时总是从顶栏可见的状态开始，
        // 空闲计时器只有在加载遮罩消失之后才开始计时。

        if (e.PropertyName == nameof(ReaderViewModel.IsJumping) && _vm is { IsJumping: false } ready)
        {
            // 章节数据已经落地：网页里那张遮罩不管是被 forced 钉住的还是卡在没图可加载的
            // 空文档上，都在这里无条件收回，避免「加载动画一直转」。
            if (_webView is { } readyWeb)
            {
                _ = TryInvokeWebAsync("window.__loadOff && window.__loadOff();", readyWeb);
            }

            ready.IsChromeVisible = true;
            ApplyChrome(forceShow: true);
            ArmIdleTimer(ready);

            // 加载完成（重进阅读器 / 换话）后把这一话存下的截图译文摆回画面。
            // 放这里而不是 DataContextChanged：换话时 DataContext 不变，只有加载完成
            // 这个信号每次都会来；而且这时续读滚动已经就位，落点才算得准。
            ready.RestoreShotOverlays(WebtoonScroll.Offset.Y);
            if (ready.IsWebStrip)
            {
                SyncWebShotOverlays(ready);
            }

            return;
        }

        if (e.PropertyName == nameof(ReaderViewModel.IsChromeVisible))
        {
            ApplyChrome(forceShow: false);
            return;
        }

        // 切换条漫的渲染实现：网页起服务并把页面清单交出去，原生控件接着自己滚动。
        if (e.PropertyName == nameof(ReaderViewModel.IsWebStrip))
        {
            if (_vm is { IsWebtoon: true, IsWebStrip: false } back && _webView is not null)
            {
                // 从网页切回原生：网页里读到第几页，原生条带就定位到那一页。
                var page = back.WebPageIndex;
                _ = ResumeNativeStripAsync(back, page);
                return;
            }

            _ = SyncWebStripAsync();
            return;
        }

        if (e.PropertyName is nameof(ReaderViewModel.NoticeText) or nameof(ReaderViewModel.IsTranslating))
        {
            _noticeTimer.Stop();
            if (_vm is { ShowNotice: true })
            {
                _noticeTimer.Start();
            }

            PushWebStatus();
            return;
        }

        // 进度条格子、当前页与上下话可用性变了：网页自绘的轨道要跟着重画。
        if (e.PropertyName is nameof(ReaderViewModel.TrackIndex) or nameof(ReaderViewModel.TrackPages)
            or nameof(ReaderViewModel.CanGoPrevChapter) or nameof(ReaderViewModel.CanGoNextChapter))
        {
            if (_vm is { IsWebStrip: true })
            {
                PushWebTrack();
            }

            return;
        }

        // 翻译层的三个开关与外观：原生浮层自己会跟着绑定刷新，
        // 网页里的气泡是 HTML 画的，必须显式推给浏览器。
        if (e.PropertyName is nameof(ReaderViewModel.ShowOverlay) or nameof(ReaderViewModel.ShowOriginal))
        {
            PushWebTranslationOptions();
            return;
        }

        if (e.PropertyName == nameof(ReaderViewModel.IsChapterPickerOpen))
        {
            var open = _vm is { IsChapterPickerOpen: true };
            ApplyPickerBackdropBlur(open);

            if (open)
            {
                // 焦点落在搜索框上，打字即可立即过滤；面板布局完成后
                // 再把缩放原点挪到点击处、把当前章节滚动到可见位置。
                Dispatcher.UIThread.Post(
                    () =>
                    {
                        ApplyPickerOrigin();
                        ChapterSearchBox.Focus();
                        ScrollPickerToCurrentChapter();
                    },
                    DispatcherPriority.Loaded);
            }

            return;
        }

        // 切换章节时不能继承上一话的滚动状态：
        // 否则停在新一话顶部时会立刻把上一话拉进来。
        if (e.PropertyName == nameof(ReaderViewModel.Chapter))
        {
            _lastOffset = 0;
            DropHeightChanges();
        }
    }

    /// <summary>最近一次按下的位置（控件坐标），章节浮层用它当缩放原点。</summary>
    private Point _lastPressPoint;

    /// <summary>浮层打开时把背后的阅读画面模糊掉，做出毛玻璃底；关闭时立刻还原。</summary>
    private void ApplyPickerBackdropBlur(bool blur)
    {
        var effect = blur ? new BlurEffect { Radius = 18 } : null;
        WebtoonScroll.Effect = effect;
        WebStill.Effect = effect;
    }

    /// <summary>把缩放原点挪到这次点击的位置，浮层就像从按钮处长出来。</summary>
    private void ApplyPickerOrigin()
    {
        var width = ChapterPicker.Bounds.Width;
        var height = ChapterPicker.Bounds.Height;
        if (width <= 0 || height <= 0)
        {
            return;
        }

        if (this.TranslatePoint(_lastPressPoint, ChapterPicker) is not { } local)
        {
            return;
        }

        ChapterPicker.RenderTransformOrigin = new RelativePoint(
            Math.Clamp(local.X / width, 0.0, 1.0),
            Math.Clamp(local.Y / height, 0.0, 1.0),
            RelativeUnit.Relative);
    }

    private void OnStripSyncSettled(object? sender, EventArgs e)
    {
        _stripSyncTimer.Stop();

        if (_vm is { IsWebStrip: true })
        {
            _ = SyncWebStripAsync();
        }
    }

    private void ApplyChrome(bool forceShow)
    {
        // 顶部工具栏现在是常驻的（没有自动隐藏），所以这里只是让它显示出来。
        TopChrome.Opacity = 1;
        TopChrome.IsHitTestVisible = true;
    }

    private void OnNoticeTimeout(object? sender, EventArgs e)
    {
        _noticeTimer.Stop();
        if (Vm is not { } vm)
        {
            return;
        }

        // 翻译进行中会一直保留转圈；只有已经结束的消息才会过期消失。
        if (vm.IsTranslating)
        {
            _noticeTimer.Start();
            return;
        }

        vm.DismissNotice();
    }

    private void OnIdle(object? sender, EventArgs e)
    {
        _idleTimer.Stop();
    }

    private void ArmIdleTimer(ReaderViewModel vm)
    {
        // 自动隐藏已取消：工具栏常驻，因此空闲计时器从不启动。
        _idleTimer.Stop();
    }

    private void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_dragging)
        {
            DragScrollTo(e);
            return;
        }

        if (Vm is not { } vm)
        {
            return;
        }

        var position = e.GetPosition(this);
        // 指针一靠近底边就放大这条栏，而不是必须正好压在栏上。
        SetTrackHover(position.Y >= Bounds.Height - 84 && position.Y <= Bounds.Height);

        if (!vm.IsChromeVisible)
        {
            vm.IsChromeVisible = true;
        }

        ArmIdleTimer(vm);
    }

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _lastPressPoint = e.GetPosition(this);
        ReleaseResumeSuppression();
        Focus();
        OnPointerMoved(sender, e);
        BeginDragScroll(e);
    }

    /// <summary>按住条漫正文左键即进入拖拽平移；顶部窗口拖动区、底部刻度条、
    /// 章节面板与正文里的按钮各自有自己的命中目标，不参与拖拽。</summary>
    private void BeginDragScroll(PointerPressedEventArgs e)
    {
        if (Vm is not { IsWebtoon: true } vm || !WebtoonScroll.IsVisible)
        {
            return;
        }

        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed || point.Position.Y <= 64)
        {
            return;
        }

        if (e.Source is not Visual source || !WebtoonScroll.IsVisualAncestorOf(source) || IsInsideButton(source))
        {
            return;
        }

        _dragging = true;
        _dragMoved = false;
        _dragStartY = point.Position.Y;
        _dragStartOffset = WebtoonScroll.Offset.Y;
        _dragPointer = e.Pointer;
        e.Pointer.Capture(this);

        // 拖拽期间由指针位置说了算，跳页锁定与高度补偿都必须先让位。
        DropHeightChanges();

        // 拖拽平移期间截图遮罩保持原样：它们浮在定格画面上，
        // 只要不手动删除就一直留着（这一层下面是静止的图，滚动不影响它们）。
        _lastUserInput = DateTime.UtcNow;
        ReleaseResumeSuppression();
        vm.IsChromeVisible = true;
        ArmIdleTimer(vm);
    }

    /// <summary>拖拽平移的位移 = 指针纵向位移的相反数，超出内容范围时夹住。</summary>
    private void DragScrollTo(PointerEventArgs e)
    {
        if (e.Pointer != _dragPointer)
        {
            return;
        }

        var dy = e.GetPosition(this).Y - _dragStartY;
        if (!_dragMoved && Math.Abs(dy) >= 3)
        {
            _dragMoved = true;
        }

        var max = Math.Max(0, WebtoonScroll.Extent.Height - WebtoonScroll.Viewport.Height);
        if (max > 0)
        {
            var target = Math.Clamp(_dragStartOffset - dy, 0, max);
            WebtoonScroll.Offset = new Avalonia.Vector(WebtoonScroll.Offset.X, target);
        }

        _lastUserInput = DateTime.UtcNow;
        e.Handled = true;
    }

    private void OnPointerReleasedDrag(object? sender, PointerReleasedEventArgs e)
    {
        if (!_dragging)
        {
            return;
        }

        // 真正拖动过就吞掉这次抬起，避免顺带触发点击（例如切换工具栏）。
        var moved = _dragMoved;
        EndDragScroll();
        if (moved)
        {
            e.Handled = true;
        }
    }

    private void OnPointerCaptureLostDrag(object? sender, PointerCaptureLostEventArgs e) => EndDragScroll();

    private void EndDragScroll()
    {
        var pointer = _dragPointer;
        _dragging = false;
        _dragMoved = false;
        _dragPointer = null;
        if (pointer is not null && pointer.Captured == this)
        {
            pointer.Capture(null);
        }
    }

    private static bool IsInsideButton(Visual source)
    {
        for (Visual? visual = source; visual is not null; visual = visual.GetVisualParent())
        {
            if (visual is Button)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>在顶部条区域拖动可以移动窗口，因为阅读器是全沉浸的，
    /// 本身没有标题栏。</summary>
    private void OnHeaderPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Handled)
        {
            return;
        }

        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed || point.Position.Y > 64)
        {
            return;
        }

        // 在 Avalonia 12 中 VisualRoot 是内部的 TopLevelHost 而不是窗口，
        // 因此拖动请求必须通过 TopLevel.GetTopLevel 中转。
        if (HostWindow(this) is { } window)
        {
            try
            {
                window.BeginMoveDrag(e);
                e.Handled = true;
            }
            catch (InvalidOperationException)
            {
                // 平台拒绝启动移动循环；忽略。
            }
        }
    }

    private void ScrollPickerToCurrentChapter()
    {
        if (_vm is not { } vm)
        {
            return;
        }

        var items = vm.IsChapterGridMode ? ChapterPickerGrid : ChapterPickerList;

        for (var i = 0; i < vm.ChapterList.Count; i++)
        {
            if (vm.ChapterList[i].IsCurrent && items.ContainerFromIndex(i) is { } container)
            {
                container.BringIntoView();
                return;
            }
        }
    }
    private static Window? HostWindow(Control control) =>
        TopLevel.GetTopLevel(control) as Window;

    private void OnPickerScrimTapped(object? sender, Avalonia.Input.TappedEventArgs e)
    {
        if (Vm is { } picker)
        {
            picker.IsChapterPickerOpen = false;
        }
    }

    // ======================= 截图翻译：框选与截屏 =======================

    /// <summary>框选起点（阅读区坐标）；null 表示没在拖。</summary>
    private Point? _shotStart;

    private void OnShotSelectPressed(object? sender, PointerPressedEventArgs e)
    {
        var point = e.GetCurrentPoint(ShotSelectCanvas);

        // 右键取消这一轮框选：已经译好的遮罩继续留着，只退出框选。
        if (point.Properties.IsRightButtonPressed)
        {
            if (Vm is { } cancel)
            {
                cancel.IsShotSelecting = false;
            }

            _shotStart = null;
            ShotSelectRect.IsVisible = false;
            e.Handled = true;
            return;
        }

        if (!point.Properties.IsLeftButtonPressed)
        {
            return;
        }

        _shotStart = point.Position;
        DrawShotRect(point.Position, point.Position);
        e.Pointer.Capture(ShotSelectLayer);
        e.Handled = true;
    }

    private void OnShotSelectMoved(object? sender, PointerEventArgs e)
    {
        if (_shotStart is not { } start)
        {
            return;
        }

        DrawShotRect(start, e.GetPosition(ShotSelectCanvas));
        e.Handled = true;
    }

    private async void OnShotSelectReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_shotStart is not { } start)
        {
            return;
        }

        _shotStart = null;
        e.Pointer.Capture(null);
        e.Handled = true;

        var rect = ShotRectOf(start, e.GetPosition(ShotSelectCanvas));
        ShotSelectRect.IsVisible = false;
        if (Vm is not { } vm)
        {
            return;
        }

        // 太小的拖动当误触处理：留在框选模式，等用户重新拖一次。
        if (rect.Width < 24 || rect.Height < 24)
        {
            return;
        }

        await TranslateShotRectAsync(vm, rect);
    }

    private void DrawShotRect(Point a, Point b)
    {
        var rect = ShotRectOf(a, b);
        Canvas.SetLeft(ShotSelectRect, rect.X);
        Canvas.SetTop(ShotSelectRect, rect.Y);
        ShotSelectRect.Width = rect.Width;
        ShotSelectRect.Height = rect.Height;
        ShotSelectRect.IsVisible = rect.Width > 0 && rect.Height > 0;
    }

    private static Rect ShotRectOf(Point a, Point b) => new(
        Math.Min(a.X, b.X),
        Math.Min(a.Y, b.Y),
        Math.Abs(a.X - b.X),
        Math.Abs(a.Y - b.Y));

    /// <summary>按下「截图翻译」那一刻的整屏 PNG：之后按框选矩形裁剪，不必再去读一次屏幕。</summary>
    private byte[]? _shotPng;

    /// <summary>
    /// 工具栏「截图翻译」：拍一张当前画面并进入框选模式。
    /// 已经有过遮罩时再按就再框一块（之前的遮罩全部留着，只有手动删除才会消失）。
    ///
    /// 为什么每次都要重拍：译文不再钉在定格图上，而是跟着内容滚动。
    /// 定格图只用来裁出「框选那一块」的像素交给 OCR，拍完就不再显示了。
    /// 拍照本身分两条路（见 <see cref="CaptureShotAsync"/>）：原生渲染画位图，
    /// 网页渲染读屏幕像素。
    /// </summary>
    private async void OnShotCaptureClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm)
        {
            return;
        }

        if (!await CaptureShotAsync())
        {
            return;
        }

        _shotStart = null;
        ShotSelectRect.IsVisible = false;

        // 网页模式的框选必须由网页自己做：WebView2 压在所有 Avalonia 内容之上，
        // 宿主的框选层收不到它上面的鼠标。
        if (vm.IsWebStrip)
        {
            vm.IsShotSelecting = true;
            _ = BeginWebShotSelectAsync();
            return;
        }

        vm.IsShotSelecting = true;
    }

    /// <summary>
    /// 拍一张阅读区，作为这一轮截图翻译的取样源。两条路分工不同：
    ///
    /// 原生渲染：直接把这个控件画到 RenderTargetBitmap 上，跨平台、免权限，
    /// 也不受窗口遮挡影响。
    /// 网页渲染：内嵌 WebView2 是独立原生表面，渲染树里没有它的像素，只能读屏幕；
    /// 所以仍旧用最早的抓屏办法（<see cref="ScreenShot.CaptureScreen"/>），
    /// 且只支持 Windows，其它平台提示不支持。
    /// </summary>
    private async Task<bool> CaptureShotAsync()
    {
        if (Vm is not { } vm)
        {
            return false;
        }

        var scale = HostWindow(this)?.RenderScaling ?? 1.0;
        byte[]? png;

        if (vm.IsWebStrip)
        {
            // 网页是独立原生表面，只能读屏幕像素；抓屏只有 Windows 的实现，
            // 别的平台直接说清楚「不支持」，别让用户以为是权限问题。
            if (!ScreenShot.IsScreenCaptureSupported)
            {
                ToastNotifier.Show("当前平台不支持网页模式截图翻译", TKCode.Arc.ToastKind.Error);
                return false;
            }

            // 网页模式拍的是「屏幕上这一块」：用 TopLevel.PointToScreen 拿物理像素原点。
            var top = TopLevel.GetTopLevel(this);
            if (top is null || this.TranslatePoint(new Point(0, 0), top) is not { } origin)
            {
                ToastNotifier.Show("截屏失败：拿不到当前画面", TKCode.Arc.ToastKind.Error);
                return false;
            }

            var rect = new PixelRect(
                top.PointToScreen(origin),
                new PixelSize(
                    Math.Max(1, (int)Math.Round(Bounds.Width * scale)),
                    Math.Max(1, (int)Math.Round(Bounds.Height * scale))));

            // 抓屏要走系统调用（Windows 的 GDI、macOS 的 screencapture 进程），
            // 放到后台线程，别让按下按钮的那一刻界面卡住。
            png = await Task.Run(() => ScreenShot.CaptureScreen(rect)).ConfigureAwait(true);
        }
        else
        {
            png = ScreenShot.Capture(this, Bounds.Size, scale);
        }

        if (png is null)
        {
            ToastNotifier.Show("截屏失败：拿不到当前画面", TKCode.Arc.ToastKind.Error);
            return false;
        }

        _shotPng = png;
        return true;
    }

    /// <summary>让网页自己接管框选：注入一层蒙版，拖出的矩形由网页报回宿主。</summary>
    private async Task BeginWebShotSelectAsync()
    {
        if (_webView is null)
        {
            return;
        }

        try
        {
            await _webView.InvokeScript("window.__shotStart && window.__shotStart();").ConfigureAwait(true);
        }
        catch
        {
            // 网页还没加载好：这一轮框选落空，用户再按一次即可。
        }
    }

    /// <summary>
    /// 右键落在遮罩矩形里但没落在气泡上（空白处）：也弹截图菜单，目标取这一块。
    /// 气泡上的右键由 <see cref="OnOverlayMenuRequested"/> 处理。
    /// </summary>
    private void OnShotOverlaysPressed(object? sender, PointerPressedEventArgs e)
    {
        if (Vm is not { IsShotActive: true } || sender is not Control anchor)
        {
            return;
        }

        var point = e.GetCurrentPoint(anchor);
        if (!point.Properties.IsRightButtonPressed)
        {
            return;
        }

        var target = (e.Source as Control)?.DataContext as ShotOverlay;
        ShowShotMenu(anchor, point.Position, target);
        e.Handled = true;
    }

    /// <summary>框选结束：只把矩形那一块从定格图里裁出来送 OCR。</summary>
    private async Task TranslateShotRectAsync(ReaderViewModel vm, Rect rect)
    {
        vm.IsShotSelecting = false;
        ShotSelectRect.IsVisible = false;

        if (_shotPng is not { } png)
        {
            return;
        }

        var scale = HostWindow(this)?.RenderScaling ?? 1.0;
        var crop = CropPng(png, rect, scale);
        if (crop is null)
        {
            vm.IsShotSelecting = false;
            ToastNotifier.Show("截屏失败：拿不到这一块画面", TKCode.Arc.ToastKind.Error);
            return;
        }

        // 遮罩要跟着内容滚动，所以这里记下的是「内容坐标」：当前的滚动偏移加进顶边。
        // 原生条带没有内容层可挂，只能存下来在滚动时重算屏幕落点。
        var contentTop = rect.Y + (vm.IsWebtoon ? WebtoonScroll.Offset.Y : 0);
        await vm.TranslateShotAsync(crop, rect.X, rect.Y, rect.Width, rect.Height, -1, contentTop).ConfigureAwait(true);

        // 识别期间读者可能已经滚走了：译文落到画面上之前再对一次滚动偏移，
        // 否则新译好的这一块会停在「框选那一刻」的位置上。
        if (vm.IsWebtoon)
        {
            vm.SyncShotScroll(WebtoonScroll.Offset.Y);
        }
    }

    /// <summary>
    /// 网页里拖完框：网页报回阅读区 DIP 坐标的矩形，宿主换算成整屏像素后裁图送 OCR。
    /// 网页是独立原生表面，宿主压不上去，所以框选得由网页自己画。
    /// </summary>
    private async Task OnWebShotSelectedAsync(ReaderViewModel vm, JsonElement root)
    {
        vm.IsShotSelecting = false;

        if (!root.TryGetProperty("x", out var jx) || !root.TryGetProperty("y", out var jy) ||
            !root.TryGetProperty("w", out var jw) || !root.TryGetProperty("h", out var jh))
        {
            return;
        }

        // 网页坐标是 WebStripHost 内的 DIP：先换算到本控件坐标系，再落到整屏。
        var hostOffset = WebStripHost is not null
            ? WebStripHost.TranslatePoint(new Point(0, 0), this) ?? new Point(0, 0)
            : new Point(0, 0);

        var rect = new Rect(
            hostOffset.X + jx.GetDouble(),
            hostOffset.Y + jy.GetDouble(),
            Math.Max(1, jw.GetDouble()),
            Math.Max(1, jh.GetDouble()));

        var id = root.TryGetProperty("id", out var jid) ? jid.GetInt32() : 0;
        var page = root.TryGetProperty("page", out var jpage) ? jpage.GetInt32() : -1;
        var pageRect = new Rect(
            root.TryGetProperty("nx", out var jnx) ? jnx.GetDouble() : 0,
            root.TryGetProperty("ny", out var jny) ? jny.GetDouble() : 0,
            root.TryGetProperty("nw", out var jnw) ? jnw.GetDouble() : 0,
            root.TryGetProperty("nh", out var jnh) ? jnh.GetDouble() : 0);

        if (_shotPng is not { } png)
        {
            return;
        }

        var scale = HostWindow(this)?.RenderScaling ?? 1.0;
        var crop = CropPng(png, rect, scale);
        if (crop is null)
        {
            ToastNotifier.Show("截屏失败：拿不到这一块画面", TKCode.Arc.ToastKind.Error);
            return;
        }

        // 网页那条路径的遮罩由网页自己按页面坐标画：这里只负责拿到译文，
        // 译好之后把结果推回网页（见 PushWebShotOverlaysAsync），位置仍是网页记下的那一块。
        await vm.TranslateShotAsync(crop, rect.X, rect.Y, rect.Width, rect.Height, page, rect.Y, id, pageRect)
            .ConfigureAwait(true);
        SyncWebShotOverlays(vm);
    }

    /// <summary>
    /// 把截图遮罩的当前样子推给网页。网页拿不到宿主的控件树，只能由宿主把
    /// 「哪一块、在哪一页、相对页面多大的比例、译出来什么」一次性发过去。
    /// </summary>
    private void SyncWebShotOverlays(ReaderViewModel vm)
    {
        if (_webView is null || !vm.IsWebStrip)
        {
            return;
        }

        if (_webShotSyncQueued)
        {
            return;
        }

        _webShotSyncQueued = true;
        Dispatcher.UIThread.Post(async () =>
        {
            _webShotSyncQueued = false;
            try
            {
                await PushWebShotOverlaysAsync(vm).ConfigureAwait(true);
            }
            catch
            {
                // 网页刚好在换文档：下一轮同步会补上。
            }
        }, DispatcherPriority.Background);
    }

    /// <summary>
    /// 把这一话的截图遮罩「落在哪一页、页面内多大」告诉网页。网页换文档后自己的
    /// SHOTMAP 是空的，<c>__shotSet</c> 会因为查不到编号把气泡整块丢掉，
    /// 所以每次重建文档都要先补这一份。
    /// </summary>
    private async Task PushWebShotMapAsync(ReaderViewModel vm)
    {
        if (_webView is null || !vm.IsWebStrip || vm.ShotOverlays.Count == 0)
        {
            return;
        }

        var map = new List<object>();
        foreach (var overlay in vm.ShotOverlays)
        {
            if (overlay.PageIndex < 0 || overlay.PageRect is not { } rect)
            {
                continue;
            }

            map.Add(JsonText.Obj(
                ("id", overlay.Id),
                ("page", overlay.PageIndex),
                ("x", rect.X),
                ("y", rect.Y),
                ("w", rect.Width),
                ("h", rect.Height)));
        }

        if (map.Count == 0)
        {
            return;
        }

        var json = JsonText.Serialize(map);
        try
        {
            await _webView.InvokeScript($"window.__shotMap && window.__shotMap({json});").ConfigureAwait(true);
        }
        catch
        {
            // 文档还没加载完：__shotSet 会迟到，但下一次同步还会再灌一遍。
        }

        await PushWebShotOverlaysAsync(vm).ConfigureAwait(true);
    }

    private async Task PushWebShotOverlaysAsync(ReaderViewModel vm)
    {
        if (_webView is null)
        {
            return;
        }

        var payload = new List<object>();
        foreach (var overlay in vm.ShotOverlays)
        {
            // 还在识别的块也要发过去：网页那边靠这一项重新摆「正在识别文字…」的占位。
            // 位置与框选矩形都由网页自己记着（SHOTMAP），这里只回编号与气泡内容。
            var blocks = overlay.Translation?.Blocks;

            var blockPayload = new List<object>();
            if (blocks is not null)
            {
                foreach (var block in blocks)
                {
                    blockPayload.Add(JsonText.Obj(
                        ("x", block.X),
                        ("y", block.Y),
                        ("w", block.W),
                        ("h", block.H),
                        ("o", block.Original),
                        ("t", block.Translated),
                        ("k", block.Kind)));
                }
            }

            payload.Add(JsonText.Obj(
                ("id", overlay.Id),
                ("x", overlay.Left),
                ("y", overlay.Top),
                ("w", overlay.Width),
                ("h", overlay.Height),
                ("busy", overlay.IsBusy),
                ("b", blockPayload)));
        }

        var json = JsonText.Serialize(payload);
        await TryInvokeWebAsync($"window.__shotSet && window.__shotSet({json});").ConfigureAwait(true);
    }

    private bool _webShotSyncQueued;

    /// <summary>把定格图按 DIP 矩形裁成一小块 PNG；矩形落在图外时返回 null。</summary>
    private static byte[]? CropPng(byte[] png, Rect rect, double scale)
    {
        using var source = SKBitmap.Decode(png);
        if (source is null)
        {
            return null;
        }

        if (scale <= 0 || double.IsNaN(scale))
        {
            scale = 1;
        }

        var left = (int)Math.Round(rect.X * scale);
        var top = (int)Math.Round(rect.Y * scale);
        var width = (int)Math.Round(rect.Width * scale);
        var height = (int)Math.Round(rect.Height * scale);
        left = Math.Clamp(left, 0, Math.Max(0, source.Width - 1));
        top = Math.Clamp(top, 0, Math.Max(0, source.Height - 1));
        width = Math.Clamp(width, 1, source.Width - left);
        height = Math.Clamp(height, 1, source.Height - top);

        using var subset = new SKBitmap();
        if (!source.ExtractSubset(subset, new SKRectI(left, top, left + width, top + height)))
        {
            return null;
        }

        using var image = SKImage.FromBitmap(subset);
        using var data = image.Encode(SKEncodedImageFormat.Png, 92);
        return data?.ToArray();
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (Vm is not { } vm)
        {
            return;
        }

        // 框选模式是一个独占状态：Esc 只退出框选，已经翻好的遮罩继续留着。
        if (vm.IsShotSelecting)
        {
            if (e.Key == Key.Escape)
            {
                vm.IsShotSelecting = false;
                _shotStart = null;
                ShotSelectRect.IsVisible = false;
                e.Handled = true;
            }

            return;
        }

        // 结果态按 Esc 先关掉截图翻译，而不是直接退出阅读器。
        if (e.Key == Key.Escape && vm.IsShotActive)
        {
            vm.CloseShot();
            e.Handled = true;
            return;
        }

        ReleaseResumeSuppression();
        ReleaseHold();

        // 章节选择器打开时，Escape 和方向键由它接管。
        if (vm.IsChapterPickerOpen)
        {
            switch (e.Key)
            {
                case Key.Escape:
                    vm.IsChapterPickerOpen = false;
                    e.Handled = true;
                    return;
                case Key.Down:
                case Key.Up:
                    return;
            }
        }

        _lastUserInput = DateTime.UtcNow;
        vm.IsChromeVisible = true;
        ArmIdleTimer(vm);

        // 条漫模式滚动条带而不是按页索引跳转，因此进度条
        // 和页码标签要与屏幕上的实际内容保持同步。
        if (vm.IsWebtoon)
        {
            switch (e.Key)
            {
                case Key.Right or Key.Down or Key.PageDown or Key.Space:
                    ScrollWebtoon(0.85);
                    e.Handled = true;
                    return;
                case Key.Left or Key.Up or Key.PageUp:
                    ScrollWebtoon(-0.85);
                    e.Handled = true;
                    return;
            }
        }

        // 从右到左阅读时，水平方向键需要镜像。
        switch (e.Key)
        {
            case Key.Right or Key.Down or Key.PageDown or Key.Space:
                vm.NextCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Left or Key.Up or Key.PageUp:
                vm.PreviousCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.OemOpenBrackets:
                vm.PreviousChapterCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.OemCloseBrackets:
                vm.NextChapterCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.T:
                vm.TranslateChapterCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.O:
                vm.ToggleOverlayCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.C:
                vm.ToggleChromeCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.L:
                vm.ToggleChapterPickerCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Escape:
                vm.CloseCommand.Execute(null);
                e.Handled = true;
                break;
        }
    }

    private void OnWheel(object? sender, PointerWheelEventArgs e)
    {
        if (Vm is not { } vm)
        {
            return;
        }

        // Ctrl+滚轮：临时缩放列宽，只影响本次阅读，不写回设置里的默认值。
        if (vm.IsWebtoon && e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            vm.NudgeImageWidth(e.Delta.Y > 0 ? 5 : -5);
            e.Handled = true;
            return;
        }

        // 截图翻译期间滚轮照常滚动：译文跟着内容走，读者可以一边滚一边对照原文。
        if (vm.IsShotActive && vm.IsShotSelecting)
        {
            // 框选蒙版盖在内容上，滚轮仍要能滚动下面的条带。
            if (!vm.IsWebtoon)
            {
                e.Handled = true;
                return;
            }
        }

        // 章节选择器有自己的滚动器：在这里吞掉滚轮会让它的列表无法滚动，
        // 因为这个处理器是隧道阶段执行，早于选择器收到事件。
        if (e.Source is Visual source && ChapterPicker.IsVisualAncestorOf(source))
        {
            return;
        }

        // 条漫模式下位移交给滚动器，这里只做状态复位。
        if (vm.IsWebtoon)
        {
            Dbg($"WHEEL dy={e.Delta.Y:0.###} dx={e.Delta.X:0.###} off={WebtoonScroll.Offset.Y:0.#} src={e.Source?.GetType().Name} ptr={e.Pointer?.Type} handled={e.Handled}");
                _lastUserInput = DateTime.UtcNow;
            vm.IsChromeVisible = true;
            ReleaseResumeSuppression();
            // 滚轮就是读者在移动视图：钉住的页面必须立刻松开，否则每次布局都把它写回顶边，
            // 滚轮位移会被一格一格吃掉（实测上滚 40 格只前进了一页）。
            ReleaseHold();

            return;
        }

        if (e.Delta.Y < 0)
        {
            vm.NextCommand.Execute(null);
        }
        else if (e.Delta.Y > 0)
        {
            vm.PreviousCommand.Execute(null);
        }

        vm.IsChromeVisible = true;
        ArmIdleTimer(vm);
        e.Handled = true;
    }

    /// <summary>
    /// WebUI 式的无缝章节：接近底部时追加下一话，接近顶部时前置上一话，
    /// 并修正滚动偏移，使读者正在看的页面不会跳动。
    /// </summary>
    private async Task ExtendStripAsync(ReaderViewModel vm, int direction)
    {
        if (_extendingStrip)
        {
            return;
        }

        _extendingStrip = true;
        try
        {
            var offsetBefore = WebtoonScroll.Offset.Y;
            var extentBefore = WebtoonScroll.Extent.Height;

            if (!await vm.ExtendStripAsync(direction))
            {
                return;
            }

            if (direction < 0)
            {
                // 条目落在了视口上方：等列表范围稳定下来，再精确补偿一次。
                // 若在虚拟化容器陆续出现的过程中反复写入 offsetBefore + 部分和，
                // 视口就会在几个不完整的高度之间来回弹跳。
                var stableExtentSamples = 0;
                var previousExtent = WebtoonScroll.Extent.Height;
                for (var attempt = 0; attempt < 24 && stableExtentSamples < 3; attempt++)
                {
                    await Task.Delay(50);
                    var currentExtent = WebtoonScroll.Extent.Height;
                    if (Math.Abs(currentExtent - previousExtent) < 0.5)
                    {
                        stableExtentSamples++;
                    }
                    else
                    {
                        stableExtentSamples = 0;
                    }

                    previousExtent = currentExtent;
                }

                var addedHeight = WebtoonScroll.Extent.Height - extentBefore;
                if (addedHeight > 0.5)
                {
        WebtoonScroll.Offset = new Avalonia.Vector(WebtoonScroll.Offset.X, offsetBefore + addedHeight);
                }

                Dispatcher.UIThread.Post(
                    () => UpdateStripWindow(vm, WebtoonScroll.Offset.Y, Math.Max(1, WebtoonScroll.Viewport.Height)),
                    DispatcherPriority.Background);
            }
            else
            {
                // 追加之后仍然贴着条带末尾：再叫一次。必须排到本次追加收尾之后，
                // 直接递归会被 _extendingStrip 挡掉（等于什么都没做）。
                var viewport = Math.Max(1, WebtoonScroll.Viewport.Height);
                var extent = WebtoonScroll.Extent.Height;
                if (vm.IsNativeStrip && extent - viewport < WebtoonScroll.Offset.Y + viewport * 1.3)
                {
                    Dispatcher.UIThread.Post(
                        () =>
                        {
                            if (Vm is { IsWebtoon: true } next)
                            {
                                _ = ExtendStripAsync(next, 1);
                            }
                        },
                        DispatcherPriority.Background);
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[strip] extend failed: {ex.Message}");
        }
        finally
        {
            _extendingStrip = false;
        }
    }

    /// <summary>
    /// 只加载视口附近的位图（图像级虚拟化），并把位于顶边的那一页/哪一话
    /// 告知视图模型。
    /// </summary>
    private void UpdateStripWindow(ReaderViewModel vm, double offset, double viewport)
    {
        if (_stripResetPending)
        {
            // 刚换了话、偏移量还没归零：见 OnStripChanged 的 Reset 分支。
            return;
        }

        var count = vm.Strip.Count;
        if (count == 0 || viewport < 80)
        {
            // 首次布局之前视口尺寸为零；此时做窗口化会把所有页面一次性加载。
            return;
        }

        // 窗口严格等于当前视口：不向上多留一屏，也不朝下方提前加载。
        // 边缘只露出极小一条的页面按「不在视口内」处理，避免出现「还在加载上一页/下一页」的观感。
        const double SliverPixels = 6;
        var top = offset;
        var bottom = offset + viewport;
        var first = -1;
        var last = -1;

        // 每页的位置由条带几何给出，从视口顶部所在的那一页往后走即可。
        for (var i = Math.Max(0, StripPanel.IndexAt(top)); i < count; i++)
        {
            var y = StripPanel.OffsetOf(i);
            var h = StripPanel.HeightOf(i);
            if (h <= 1)
            {
                continue;
            }

            // 顶部只露出几像素的页面不算「读者正在看」：不设这个下限的话，
            // 跳页后紧挨着视口上沿的上一页会被算进窗口，看起来就像仍在预加载上一页。
            if (y + h - top < SliverPixels)
            {
                continue;
            }

            // 底部同理：刚探出一点点的下一页也不提前解码。
            if (bottom - y < SliverPixels)
            {
                break;
            }

            if (first < 0)
            {
                first = i;
            }

            last = i;
        }

        if (first < 0)
        {
            // 视口落在条带之外（换话、条带刚重建）：等布局完成再算，否则界面会一直空着。
            ArmWindowLayoutRetry(vm);
            return;
        }

        _windowLayoutRetries = 0;

        // 先把视口附近的控件建出来：它们才是真正画出页面的东西。
        RealizeStripRange(vm, Math.Max(0, first - 1), Math.Min(count - 1, last + 3));

        // 标签必须描述位于视口顶部的页面，而不是预加载窗口的第一页
        // （那一页在屏幕上方还差一屏多，导致计数延迟）。
        var visible = first;
        var visibleHeight = Math.Max(1, StripPanel.HeightOf(first));
        var intra = Math.Clamp((offset - StripPanel.OffsetOf(first)) / visibleHeight, 0, 1);

        vm.SetStripPosition(visible, intra);

        // 解码是本方法中昂贵的那一半。在每一帧 ScrollChanged 上都跑一次
        // 会排起十几次互相重叠的加载过程（每个 await 都回到 UI 线程），
        // 挤占了渲染器，使由 ScrollView 自身动画驱动的平滑滚动显得迟钝。
        // 改为以约 10 Hz 的频率刷新预加载窗口。
        var stamp = DateTime.UtcNow;
        if (visible != _stripWindowIndex || (stamp - _stripWindowStamp) >= TimeSpan.FromMilliseconds(100))
        {
            _stripWindowIndex = visible;
            _stripWindowStamp = stamp;
            LoadStripWindow(vm, first, last);
            return;
        }

        // 滚动可能停在被限流跳过的那一帧上，所以记住窗口，
        // 等偏移稳定后再由一个延迟执行的过程补齐。
        _stripWindowFirst = first;
        _stripWindowLast = last;
        _stripWindowTimer.Stop();
        _stripWindowTimer.Start();
    }

    /// <summary>
    /// 把「哪些页刚进入/刚离开视口」告诉条带里的页面。
    /// 进入视口的失败页会自己补试一次；离开视口的页清掉标记，好让下次进入还能再补。
    /// 条带窗口每次刷新都会调到这里，所以用范围差集算新进入的那几页，
    /// 不是每刷新一次就把整屏失败页都重试一遍。
    /// </summary>
    private void NotifyStripVisibility(ReaderViewModel vm, int first, int last)
    {
        var prevFirst = _stripVisibleFirst;
        var prevLast = _stripVisibleLast;
        _stripVisibleFirst = first;
        _stripVisibleLast = last;

        if (first < 0 || last < first)
        {
            return;
        }

        for (var i = Math.Max(0, first); i <= last && i < vm.Strip.Count; i++)
        {
            var wasVisible = prevFirst >= 0 && i >= prevFirst && i <= prevLast;
            if (!wasVisible)
            {
                vm.Strip[i].OnBecameVisible();
            }
        }

        // 离开视口：只为上一次在、这次不在的那几页清标记。
        if (prevFirst < 0)
        {
            return;
        }

        for (var i = Math.Max(0, prevFirst); i <= prevLast && i < vm.Strip.Count; i++)
        {
            if (i < first || i > last)
            {
                vm.Strip[i].OnLeftViewport();
            }
        }
    }

    private void OnStripWindowSettled(object? sender, EventArgs e)
    {
        _stripWindowTimer.Stop();
        if (Vm is { IsWebtoon: true } vm)
        {
            LoadStripWindow(vm, _stripWindowFirst, _stripWindowLast);
        }
    }

    /// <summary>加载可解码窗口内的位图（视口内 + 下方预加载 + 顶边上方一页），并释放窗口之外所有远处的位图。</summary>
    /// <summary>
    /// 提前取回视口上方几页的真实宽高比。占位比例是 0.695，长条页往往只有 0.2 出头，
    /// 等位图解码才改高度，读者正在看的内容就会被整页抽走；文件头探测只要几百 KB，
    /// 不加解码、不占内存，足以让排版提前落定。
    /// </summary>
    private void ProbeAboveAspects(ReaderViewModel vm, int first)
    {
        if (first <= 0)
        {
            return;
        }

        // 深度 12 页：读者快速上滚时，一页从「上方三页」到进入视口可能只有几百毫秒，
        // 探测来不及；放宽到十来页，等真实比例在还没被看见时就排好版。
        for (var index = Math.Max(first - 12, 0); index < first && index < vm.Strip.Count; index++)
        {
            var page = vm.Strip[index];
            if (page.HasKnownAspect || page.HasImage || !_aspectProbes.Add(page.Source))
            {
                continue;
            }

            _ = ProbeAspectAsync(page);
        }
    }

    private async Task ProbeAspectAsync(StripPage page)
    {
        try
        {
            var aspect = await ImageCache.PeekAspectAsync(page.Source).ConfigureAwait(true);
            if (aspect is > 0.01)
            {
                page.ApplyKnownAspect(aspect.Value);
            }
        }
        finally
        {
            _aspectProbes.Remove(page.Source);
        }
    }

    /// <summary>
    /// 视口最后一页之后剩下的页面是否已经不足一个预读窗口。
    /// 等于「预加载的数量已经到了下一话」：窗口里再没有本话的页面可排，
    /// 下一次往下滚就只能是下一话了。
    /// </summary>
    private static bool StripEndWithinPreload(ReaderViewModel vm, int last, int ahead)
    {
        var remaining = vm.Strip.Count - 1 - last;
        return remaining < ahead;
    }

    private void LoadStripWindow(ReaderViewModel vm, int first, int last)
    {
        // 高度补偿要判断「这一页是否在当前显示页之上」，所以窗口首末页必须以最后一次
        // 计算的结果为准，不能只在限流分支里更新。
        _stripWindowFirst = first;
        _stripWindowLast = last;

        // 向下按设置预加载视线之外的页；向上只多解码「紧挨视口顶边之上」的那一页：
        // 这一页正被顶边切着看，等它变成可见才解码，位图一到位它的高度就变，
        // 向上滚动时读者正在看的行会被整页抽走——这就是来回跳的根源。
        // 只取一页，不会像整段向上预加载那样凭空堆出几十页缓存。
        var ahead = vm.Reader.PreloadCount;
        if (ahead < 0)
        {
            ahead = 0;
        }

        // 预读窗口同时就是要常驻内存的解码页数：一页 1100x2800 的条漫位图约 12MB，
        // 预读 20 页就是 240MB，滚动时再叠上进来的页，RSS 会被顶到几百 MB。
        // 12 页足够覆盖一次快速下滑，同时把阅读器的常驻上限压在 150MB 上下。
        if (ahead > 12)
        {
            ahead = 12;
        }

        var loadFrom = Math.Max(first - 1, 0);
        var loadTo = Math.Min(last + ahead, vm.Strip.Count - 1);

        // 失败过的页面重新进入视口：这里补一次。取图失败往往只是源站那阵子抖了，
        // 读者滚走再滚回来时多半已经恢复，不该还要他们手动点右上角那枚按钮。
        NotifyStripVisibility(vm, first, last);

        // 预读窗口已经把条带里剩下的页面全装下了（视口末页下方不足一个预读窗口）：
        // 说明预加载已经走到了下一话的边界，这时就把下一话接进条带。
        // 以前要等读者真的滚到条带最后一行才去取，那会儿界面上已经空出一屏，
        // 还要再等一次网络往返才继续往下。
        if (vm.IsNativeStrip && ahead > 0 && last >= 0 && last < vm.Strip.Count && StripEndWithinPreload(vm, last, ahead))
        {
            _ = ExtendStripAsync(vm, 1);
        }

        // 每次窗口刷新都检查一遍：下一话的图片不该等到读者滚到本话末尾才开始取。
        vm.RequestPrewarmNextChapter();

        // 读者向上滚之前，先把视口上方那几页的真实宽高比取回来（只读文件头，不解码），
        // 让高度变化发生在他们还没看到的地方。
        ProbeAboveAspects(vm, first);

        vm.ReleaseStripImagesOutside(loadFrom, loadTo);

        _pendingStripFrom = loadFrom;
        _pendingStripTo = loadTo;

        // 网页渲染模式：像素由 WebView 自己从 /p/ 取，宿主条带根本不显示，
        // 在这里解码只会凭空常驻十几页位图（每页十几 MB）。
        // 它需要的只是磁盘缓存，那条路走 RequestWebAhead → PrefetchStripBytesAsync。
        if (vm.IsWebStrip)
        {
            vm.ReleaseAllStripImages();
            return;
        }

        // 同一时刻只跑一次解码：每次通知都新起一次，会在 UI 线程上堆积几十个
        // 互相重叠的 Bitmap 解码，这正是平滑滚动进行时条带卡顿的原因。

        if (_stripImagesLoading)
        {
            _stripImagesPending = true;
            return;
        }

        _ = PumpStripImagesAsync(vm);
    }

    private async Task PumpStripImagesAsync(ReaderViewModel vm)
    {
        _stripImagesLoading = true;
        try
        {
            while (true)
            {
                _stripImagesPending = false;
                var from = _pendingStripFrom;
                var to = _pendingStripTo;
                if (to < from)
                {
                    return;
                }

                await vm.EnsureStripImagesAsync(from, to);

                if (!_stripImagesPending)
                {
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[strip] image pass failed: {ex.Message}");
        }
        finally
        {
            _stripImagesLoading = false;
        }
    }

    /// <summary>按视口高度的一个比例滚动条漫（翻页键与键盘导航用）。</summary>
    private void ScrollWebtoon(double fraction)
    {
        var viewport = Math.Max(1, WebtoonScroll.Viewport.Height);
        var max = Math.Max(0, WebtoonScroll.Extent.Height - viewport);
        var target = Math.Clamp(WebtoonScroll.Offset.Y + viewport * fraction, 0, max);
        WebtoonScroll.Offset = new Avalonia.Vector(WebtoonScroll.Offset.X, target);

        // 程序性滚动之后立刻到达的 ScrollChanged 读到的还是旧布局，算出的可见范围会漏掉
        // 读者正对着的页面：这些页不会被解码，界面停在骨架上，直到下一次滚动才补上。
        if (Vm is { IsWebtoon: true } vm)
        {
            RefreshStripWindowAfterJump(vm);
        }
    }

    private void WebtoonScroll_ScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (Vm is not { IsWebtoon: true } vm || vm.Strip.Count == 0)
        {
            return;
        }

        var offset = WebtoonScroll.Offset.Y;
        var viewport = Math.Max(1, WebtoonScroll.Viewport.Height);
        var extent = WebtoonScroll.Extent.Height;
        Dbg($"SC off={offset:0.#} last={_lastOffset:0.#} ext={extent:0.#} vp={viewport:0.#}");
        // 为补偿新解码页面而做的偏移调整不是读者在滚动：
        // 把它当成输入会触发章节边缘检测并改写阅读进度。
        if (_anchorWriting)
        {
            _lastOffset = offset;
            return;
        }

        // 记录器：读者往上滚时偏移只该变小，变大就是画面往回跳的现场。
        if (offset > _lastOffset + 4)
        {
            var idt = DateTime.UtcNow - _lastUserInput;
            Dbg($"INC off={offset:0.#} last={_lastOffset:0.#} d=+{offset - _lastOffset:0.#} ext={extent:0.#} vp={viewport:0.#} first={_stripWindowFirst} input={idt.TotalMilliseconds:0}ms");
        }

        // 向上不再前置上一话：条带只朝下生长，读者滚过本话顶部就停在第一页，
        // 想读上一话从章节列表或键盘左键进去，免得连续滚动时把几十话堆进内存。
        _lastOffset = offset;

        // 截图遮罩跟着内容走：读者滚到哪，被框住的那句台词的译文就挪到哪。
        vm.SyncShotScroll(offset);

        UpdateStripWindow(vm, offset, viewport);
    }

    /// <summary>
    /// 高度补偿写偏移的唯一入口。补偿修的是「上方页面落定」造成的位移，
    /// 它必须与读者的输入各管一段时间，避免两边交替写同一个偏移而抖动。
    /// </summary>
    /// <summary>滚动现场记录器：默认开启，写到 %TEMP%\suw-scroll.log。
    /// 只在阅读器里记几类布局/偏移事件，每次启动覆盖，单次会话最多几百 KB；
    /// 设环境变量 SUW_DBG=0 可关掉。用来抓「滚动时画面往回跳」这种只在读者手上出现的现场。</summary>
    private static readonly bool _dbg = Environment.GetEnvironmentVariable("SUW_DBG") != "0";
    private static StreamWriter? _dbgWriter;
    private static readonly object _dbgLock = new();
    private static bool _dbgBroken;

    private static void Dbg(string text)
    {
        if (!_dbg || _dbgBroken)
        {
            return;
        }

        try
        {
            lock (_dbgLock)
            {
                if (_dbgWriter is null)
                {
                    var path = Path.Combine(Path.GetTempPath(), "suw-scroll.log");
                    var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
                    _dbgWriter = new StreamWriter(stream) { AutoFlush = true };
                    _dbgWriter.WriteLine($"{DateTime.Now:HH:mm:ss.fff} ---- session {DateTime.Now:yyyy-MM-dd HH:mm:ss} ----");
                }

                _dbgWriter.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {text}");
            }
        }
        catch
        {
            _dbgBroken = true;
        }
    }

    private void WriteOffsetKeepingWheel(double target)
    {
        Dbg($"WRITE cur={WebtoonScroll.Offset.Y:0.#} tgt={target:0.#}");
        _anchorWriting = true;
        try
        {
            WebtoonScroll.Offset = new Vector(WebtoonScroll.Offset.X, target);
        }
        finally
        {
            _anchorWriting = false;
        }

        // 补偿目标由调用方按「写入这一刻的偏移 + 本次高差」一次算好并夹进条带范围，
        // 这里不再二次夹取：否则同一份高差会被多补一次。
    }

    /// <summary>指针压在超分按钮上停一会儿就展开菜单（点击也仍然可用）。
    /// 菜单弹出后指针事件不再回到主窗口，所以这里用 IsPointerOver 轮询，而不是 PointerMoved。</summary>
    private void OnSuperResolutionHoverPoll(object? sender, EventArgs e)
    {
        if (SuperResolutionMenu is not { } menu)
        {
            return;
        }

        var overTrigger = menu.IsPointerOver;
        var overMenu = _srMenuContentHover;

        if (overTrigger || overMenu)
        {
            _srMenuCloseTimer.Stop();
            if (overTrigger && !menu.IsOpen && !_srMenuOpenTimer.IsEnabled)
            {
                _srMenuOpenTimer.Start();
            }

            return;
        }

        _srMenuOpenTimer.Stop();
        ScheduleSuperResolutionMenuClose();
    }

    private void ScheduleSuperResolutionMenuClose()
    {
        if (SuperResolutionMenu is not { IsOpen: true })
        {
            return;
        }

        _srMenuCloseTimer.Stop();
        _srMenuCloseTimer.Start();
    }

    /// <summary>弹出层不在按钮的视觉树里，指针进去时得单独取消关闭计时。</summary>
    private void OnSuperResolutionMenuOpened(object? sender, EventArgs e)
    {
        // 菜单刚点开时，指针若恰好离开过按钮，挂起的收起计时会把刚开的菜单又关掉。
        _srMenuCloseTimer.Stop();

        // 弹出层不在按钮的视觉树里：指针进出菜单要单独记，否则「移出按钮」会立刻把菜单关掉。
        if (SuperResolutionMenu.Menu is { } surface)
        {
            surface.PointerEntered -= OnSuperResolutionMenuContentEnter;
            surface.PointerExited -= OnSuperResolutionMenuContentLeave;
            surface.PointerEntered += OnSuperResolutionMenuContentEnter;
            surface.PointerExited += OnSuperResolutionMenuContentLeave;
        }


    }

    private void OnSuperResolutionMenuClosed(object? sender, EventArgs e)
    {
        _srMenuContentHover = false;
        _srMenuOpenTimer.Stop();
        _srMenuCloseTimer.Stop();

    }


    private void OnSuperResolutionMenuContentEnter(object? sender, PointerEventArgs e)
    {
        _srMenuContentHover = true;
        _srMenuCloseTimer.Stop();
    }

    private void OnSuperResolutionMenuContentLeave(object? sender, PointerEventArgs e)
    {
        _srMenuContentHover = false;
        ScheduleSuperResolutionMenuClose();
    }
}
