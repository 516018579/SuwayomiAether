using System;
using System.Collections.Generic;
using System.Linq;
using System.ComponentModel;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Transformation;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Suwayomi.Client.Models;
using Suwayomi.Client.Services;
using Suwayomi.Client.ViewModels;

namespace Suwayomi.Client.Views;

public partial class LibraryView : UserControl
{
    public LibraryView()
    {
        InitializeComponent();


        // 书架每行几张卡片由宽度决定（卡片 164 + 右间距 20 = 184）：
        // 行数变了要重建 Rows，否则虚拟化列表的行宽和实际列数对不上。
        // SizeChanged 在首次布局后触发，所以不用另外给初值。

        // 以隧道方式并开启 handledEventsToo：SelectableTextBlock 会为自身的文本选择吞掉指针按下事件，
        // 因此标题上普通的 XAML 事件处理器永远不会被触发。
        AddHandler(PointerPressedEvent, OnTitlePointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);

        // 双保险：对我们自己处理的标题，屏蔽其右键菜单请求。
        AddHandler(ContextRequestedEvent, OnTitleContextRequested, RoutingStrategies.Tunnel, handledEventsToo: true);

        // 悬停暂停轮换：用冒泡的 PointerMoved 自己判定指针是否落在扇形上。
        // PointerEntered/Exited 是 Direct 事件、只在该元素自身命中时触发，配对不可靠（曾出现轮换被永久冻住）。
        AddHandler(PointerMovedEvent, OnHeroPointerMoved, RoutingStrategies.Bubble, handledEventsToo: true);

        // 换位动画要挂在 ViewModel 的属性变化上。
        DataContextChanged += OnLibraryDataContextChanged;
    }

    /// <summary>指针是否停在封面扇形上（决定自动轮换是否暂停）。</summary>
    private bool _heroHovering;

    // 三种姿态，数值必须和样式里 herofan 的 RenderTransform 一致，动画才是原地洗牌而不是乱飘。
    private static readonly HeroPose LeftPose = new(-94, 12, -9, 0.83);
    private static readonly HeroPose RightPose = new(94, 12, 9, 0.83);
    private static readonly HeroPose CenterPose = new(0, -6, 0, 1);

    /// <summary>封面卡片的三段姿态：平移、旋转角度、缩放，外加卡片中心作为旋转/缩放原点。</summary>
    private readonly record struct HeroPose(double TranslateX, double TranslateY, double Rotate, double Scale);

    private const double ShuffleMilliseconds = 340;

    private LibraryViewModel? _heroViewModel;

    // 计时器必须用字段持有：只存在局部变量里、仅由 Tick 自己的闭包引用时会被 GC 回收，
    // 表现为动画停在半路（三张封面僵在中间态再也不动），很难从画面上看出原因。
    private DispatcherTimer? _shuffleTimer;

    /// <summary>换位时让三张封面从上一格的位置滑到新位置（以前槽位绑定的动画，改成手动补回来）。</summary>
    private void OnLibraryDataContextChanged(object? sender, System.EventArgs e)
    {
        if (_heroViewModel is not null)
        {
            _heroViewModel.PropertyChanged -= OnHeroViewModelPropertyChanged;
        }

        _heroViewModel = DataContext as LibraryViewModel;

        if (_heroViewModel is not null)
        {
            _heroViewModel.PropertyChanged += OnHeroViewModelPropertyChanged;
        }
    }

    private void OnHeroViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // 一次换位会依次更新中间、右边、左边，等最后一个（HeroLeft）到位再放动画，不然会放三遍。
        if (e.PropertyName != nameof(LibraryViewModel.HeroLeft))
        {
            return;
        }

        Dispatcher.UIThread.Post(PlayHeroShuffle, DispatcherPriority.Render);
    }

    private void PlayHeroShuffle()
    {
        // 洗牌方向：中间的新书从右边滑进来，右边的从左边过来，左边的这本是从中间退过去的。
        var moves = new (Button? Card, HeroPose From, HeroPose To)[]
        {
            (HeroCenterCard, RightPose, CenterPose),
            (HeroRightCard, LeftPose, RightPose),
            (HeroLeftCard, CenterPose, LeftPose),
        };

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };

        // 上一段动画还没播完就要换位时，先停掉旧的，避免两段动画抢同一张卡。
        _shuffleTimer?.Stop();
        _shuffleTimer = timer;

        timer.Tick += (_, _) =>
        {
            var progress = Math.Clamp(stopwatch.Elapsed.TotalMilliseconds / ShuffleMilliseconds, 0d, 1d);

            // 三次方缓出：起步快、到位稳，跟原来过渡的手感接近。
            var eased = 1d - Math.Pow(1d - progress, 3d);

            foreach (var move in moves)
            {
                var card = move.Card;

                if (card is null || !card.IsVisible)
                {
                    continue;
                }

                ApplyPose(card, Interpolate(move.From, move.To, eased));
            }

            if (progress < 1d)
            {
                return;
            }

            timer.Stop();

            if (ReferenceEquals(_shuffleTimer, timer))
            {
                _shuffleTimer = null;
            }

            foreach (var move in moves)
            {
                if (move.Card is not null)
                {
                    // 收尾时把本地值写成目标姿态，而不是 ClearValue：
                    // 清掉本地值后样式里的槽位姿态并没有重新落地，三张封面会一起塌回未变换的居中位置。
                    ApplyPose(move.Card, move.To);
                }
            }
        };

        timer.Start();
    }

    private static HeroPose Interpolate(HeroPose from, HeroPose to, double t) => new(
        from.TranslateX + ((to.TranslateX - from.TranslateX) * t),
        from.TranslateY + ((to.TranslateY - from.TranslateY) * t),
        from.Rotate + ((to.Rotate - from.Rotate) * t),
        from.Scale + ((to.Scale - from.Scale) * t));

    /// <summary>把姿态写成本地值（本地值优先级高于样式，动画才不会被样式里的 RenderTransform 压掉）。</summary>
    private static void ApplyPose(Button card, HeroPose pose)
    {
        // 必须写成 TransformOperations 而不是 TransformGroup/MatrixTransform：
        // 样式里的 RenderTransform 是 TransformOperations（字符串解析出来的），两边类型不一致时
        // 属性系统无法合成，渲染会退化为恒等变换——三张封面会全塌在中间、只看得见最上面那张。
        card.RenderTransform = PoseToTransform(pose);
    }

    private static TransformOperations PoseToTransform(HeroPose pose)
    {
        // 顺序与样式里的写法保持一致：translate → rotate → scale，旋转/缩放原点由 RenderTransformOrigin 决定。
        return TransformOperations.Parse(FormattableString.Invariant(
            $"translate({pose.TranslateX:0.##}px,{pose.TranslateY:0.##}px) rotate({pose.Rotate:0.##}deg) scale({pose.Scale:0.###})"));
    }

    /// <summary>右键点击书架标题（或主卡片任意位置）会复制该标题。</summary>

    private async void OnTitlePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsRightButtonPressed)
        {
            return;
        }

        var title = FindTitle(e.Source as Visual);
        var text = title?.DataContext switch
        {
            Manga manga => manga.Title,
            _ => null
        };

        // 主卡片：按下事件可能落在它的装饰层上，而不是文字本身。
        if (string.IsNullOrWhiteSpace(text) && e.Source is Visual source && IsInside(source, HeroCard))
        {
            text = (DataContext as LibraryViewModel)?.Featured?.Title;
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        e.Handled = true;
        await CopyAsync(text);
    }

    private void OnTitleContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (FindTitle(e.Source as Visual) is not null ||
            (e.Source is Visual source && IsInside(source, HeroCard)))
        {
            e.Handled = true;
        }
    }

    /// <summary>鼠标停在封面上暂停 6 秒自动轮换，移到扇形之外再恢复。</summary>
    private void OnHeroPointerMoved(object? sender, PointerEventArgs e)
    {
        if (DataContext is not LibraryViewModel vm || HeroFan is null)
        {
            return;
        }

        // 两侧的封面带着旋转斜出画布，判定范围在画布之外再放宽一圈。
        var position = e.GetPosition(HeroFan);
        var inside = position.X >= -60 && position.Y >= -60 &&
                     position.X <= HeroFan.Bounds.Width + 60 && position.Y <= HeroFan.Bounds.Height + 60;

        if (inside == _heroHovering)
        {
            return;
        }

        _heroHovering = inside;
        vm.IsHeroHovered = inside;

        if (inside)
        {
            vm.PauseHeroRotation();
        }
        else
        {
            vm.ResumeHeroRotation();
        }
    }

    /// <summary>从被按下的元素向上查找，直到找到带标记的标题。</summary>
    private static Control? FindTitle(Visual? visual)
    {
        for (var current = visual; current is not null; current = current.GetVisualParent())
        {
            if (current is Control control && control.Classes.Contains("copy-title"))
            {
                return control;
            }
        }

        return null;
    }

    private static bool IsInside(Visual? visual, Visual? container)
    {
        for (var current = visual; current is not null; current = current.GetVisualParent())
        {
            if (ReferenceEquals(current, container))
            {
                return true;
            }
        }

        return false;
    }

    private async Task CopyAsync(string text)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            // Avalonia 12 把剪贴板迁移到了数据传输对象（data-transfer objects）。
            var transfer = new DataTransfer();
            transfer.Add(DataTransferItem.CreateText(text));
            await clipboard.SetDataAsync(transfer);
        }

        if (DataContext is LibraryViewModel vm)
        {
            vm.ShowCopied(text);
        }
    }

    private void OnCardsGridSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (DataContext is not LibraryViewModel vm || e.NewSize.Width <= 0)
        {
            return;
        }

        var columns = Math.Max(2, (int)(e.NewSize.Width / 184));
        if (columns == vm.Columns)
        {
            return;
        }

        // 旧位置不能靠「上一帧量到的坐标」：列数一变，行会被整批重建，重建前后的坐标分属两套
        // 排版，还随滚动偏移漂移。这里只记下旧列数，旧位置由「卡片序号 + 旧列数」算出来，
        // 既不受滚动影响，也不会被重建途中的中间排版污染。
        var from = vm.Columns;
        _reflowFromColumns = from;
        vm.Columns = columns;
        ScheduleReflow(0);
    }

    /// <summary>卡片重排过渡的时长（毫秒）。</summary>
    private const double ReflowMilliseconds = 280;

    private DispatcherTimer? _reflowTimer;

    private DispatcherTimer? _reflowRetry;

    /// <summary>挂在 CardsGrid.LayoutUpdated 上的一次性回调。</summary>
    private EventHandler? _reflowLayoutHook;

    /// <summary>每张卡片的水平步进：卡片 164 + 间距 20。</summary>
    private const double CardPitch = 184;

    /// <summary>列数变化前的列数；null 表示这次尺寸变化不需要重排过渡。</summary>
    private int? _reflowFromColumns;

    /// <summary>
    /// 立刻挂到下一次布局收尾：SizeChanged 是先 Arrange 后发，此时若隔一帧再动，屏幕上会先闪一帧
    /// 「已经排好」的画面，再跳回去重播。LayoutUpdated 在布局结束时、画面提交前触发，赶得上这一帧。
    /// 计时器只做兜底（布局没有再次发生的时候）。
    /// </summary>
    private void ScheduleReflow(int attempt)
    {
        _reflowRetry?.Stop();
        _reflowRetry = null;

        if (_reflowLayoutHook is { } previous)
        {
            CardsGrid.LayoutUpdated -= previous;
            _reflowLayoutHook = null;
        }

        EventHandler? hook = null;
        hook = (_, _) =>
        {
            CardsGrid.LayoutUpdated -= hook!;
            _reflowLayoutHook = null;
            _reflowRetry?.Stop();
            _reflowRetry = null;
            RunReflow(attempt);
        };
        _reflowLayoutHook = hook;
        CardsGrid.LayoutUpdated += hook;

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _reflowRetry = timer;
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (ReferenceEquals(_reflowRetry, timer))
            {
                _reflowRetry = null;
            }

            if (_reflowLayoutHook is { } pending)
            {
                CardsGrid.LayoutUpdated -= pending;
                _reflowLayoutHook = null;
            }

            RunReflow(attempt);
        };
        timer.Start();
    }

    /// <summary>布局落定后按「序号 × 列数」算出每张卡片的旧位置，从这里滑到新位置。</summary>
    private void RunReflow(int attempt)
    {
        if (DataContext is not LibraryViewModel vm || _reflowFromColumns is not { } from)
        {
            return;
        }

        var cards = new Dictionary<Manga, Control>();
        foreach (var visual in CardsGrid.GetVisualDescendants())
        {
            if (visual is Control { DataContext: Manga manga } card && card.Classes.Contains("cardroot"))
            {
                cards[manga] = card;
            }
        }

        if (cards.Count == 0)
        {
            if (attempt < 6)
            {
                ScheduleReflow(attempt + 1);
            }
            else
            {
                _reflowFromColumns = null;
            }

            return;
        }

        var indexOf = new Dictionary<Manga, int>();
        var slotIndex = 0;
        foreach (var row in vm.Rows)
        {
            foreach (var manga in row.Cards)
            {
                indexOf[manga] = slotIndex++;
            }
        }

        var pitch = MeasureRowPitch(cards);
        var columns = vm.Columns;
        var moves = new List<(Control Card, double Dx, double Dy)>();
        foreach (var (manga, card) in cards)
        {
            if (!indexOf.TryGetValue(manga, out var slot))
            {
                continue;
            }

            var dx = (slot % from - slot % columns) * CardPitch;
            var dy = (slot / from - slot / columns) * pitch;
            if (Math.Abs(dx) < 1 && Math.Abs(dy) < 1)
            {
                continue;
            }

            // 跨太多行的卡片飞过去只会看着乱，直接让它落到新位置。
            if (Math.Abs(dy) > pitch * 3 || Math.Abs(dx) > CardPitch * 8)
            {
                continue;
            }

            moves.Add((card, dx, dy));
        }

        _reflowFromColumns = null;
        if (moves.Count == 0)
        {
            return;
        }

        AnimateReflow(moves);
    }

    /// <summary>行距：同列相邻两行的 Y 差；量不出来就按卡片高度加 26 的外边距兜底。</summary>
    private double MeasureRowPitch(Dictionary<Manga, Control> cards)
    {
        var ys = new List<double>();
        foreach (var card in cards.Values)
        {
            if (card.TranslatePoint(new Point(0, 0), CardsGrid) is { } position)
            {
                ys.Add(Math.Round(position.Y));
            }
        }

        ys.Sort();
        var gaps = new List<double>();
        for (var i = 1; i < ys.Count; i++)
        {
            var gap = ys[i] - ys[i - 1];
            if (gap > 40)
            {
                gaps.Add(gap);
            }
        }

        if (gaps.Count > 0)
        {
            gaps.Sort();
            return gaps[gaps.Count / 2];
        }

        var fallback = cards.Values.FirstOrDefault();
        return fallback is null ? 322 : Math.Max(160, fallback.Bounds.Height + 26);
    }

    /// <summary>
    /// FLIP：先让卡片停在旧位置，再一起缓动滑到新位置。窗口尺寸变化本身交给系统一次完成，
    /// 用户看到的是「窗口落定后卡片各自归位」，比逐帧改窗口几何便宜得多。
    /// </summary>
    private void AnimateReflow(List<(Control Card, double Dx, double Dy)> moves)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };

        _reflowTimer?.Stop();
        _reflowTimer = timer;

        timer.Tick += (_, _) =>
        {
            var progress = Math.Clamp(stopwatch.Elapsed.TotalMilliseconds / ReflowMilliseconds, 0d, 1d);

            // 三次方缓出，和封面换位用的是同一条曲线。
            var remain = Math.Pow(1d - progress, 3d);

            foreach (var move in moves)
            {
                if (move.Card.IsVisible)
                {
                    move.Card.RenderTransform = OffsetToTransform(move.Dx * remain, move.Dy * remain);
                }
            }

            if (progress < 1d)
            {
                return;
            }

            timer.Stop();

            if (ReferenceEquals(_reflowTimer, timer))
            {
                _reflowTimer = null;
            }

            foreach (var move in moves)
            {
                // 卡片的外壳是普通 Panel，样式里没有给它垫变换，所以收尾直接清本地值即可。
                move.Card.ClearValue(RenderTransformProperty);
            }
        };

        // 起跑前先摆到旧位置：不等第一帧就把位移写进去，才不会看到卡片先跳到新位置再滑回来。
        foreach (var move in moves)
        {
            move.Card.RenderTransform = OffsetToTransform(move.Dx, move.Dy);
        }

        timer.Start();
    }

    private static TransformOperations OffsetToTransform(double dx, double dy)
    {
        return TransformOperations.Parse(FormattableString.Invariant($"translate({dx:0.##}px,{dy:0.##}px)"));
    }

    /// <summary>
    /// 书架卡片挂到可视树时才去加载封面：外层是虚拟化行列表，滚动到哪儿才实例化哪一行，
    /// 所以这里天然只会抓屏幕上真正出现的那些封面，不再像以前那样一进页面就抓满 139 本。
    /// </summary>
    private void OnCardAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is Control { DataContext: Manga manga })
        {
            _ = manga.EnsureCoverAsync();
        }
    }
}