using System;
using System.Diagnostics;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Suwayomi.Client.Controls;

/// <summary>
/// 长列表 / 长文滚动容器上的「回到顶部」浮标：滚过 <see cref="Threshold"/> 后淡入，点击缓动回顶。
/// <para>
/// 为什么不直接用 Arc 的 BackToTop：它把平滑滚动交给自己的动画，而虚拟化列表在回滚途中会
/// 不断修正自身的 Extent（上下滚动的瞬间量出来的高度会小幅变化），Arc 把由此产生的滚动
/// 当作用户打断，动画停在半路——按钮于是「点了像没点，或者只滚一小段」。这里自己驱动
/// Offset 的缓动曲线，容器的 Extent 抖不抖都不影响回顶。
/// </para>
/// </summary>
public class ScrollToTopButton : Button
{
    /// <summary>要回顶的容器：ScrollViewer 本身，或模板里含 ScrollViewer 的控件（如 ListBox）。</summary>
    public static readonly StyledProperty<Control?> TargetProperty =
        AvaloniaProperty.Register<ScrollToTopButton, Control?>(nameof(Target));

    /// <summary>滚过多少像素后才出现。</summary>
    public static readonly StyledProperty<double> ThresholdProperty =
        AvaloniaProperty.Register<ScrollToTopButton, double>(nameof(Threshold), 200d);

    private const string ShownPseudoClass = ":shown";
    private static readonly TimeSpan Duration = TimeSpan.FromMilliseconds(260);

    private ScrollViewer? _viewer;
    private Control? _watched;
    private EventHandler<ScrollChangedEventArgs>? _targetScrollHandler;
    private EventHandler<PointerWheelEventArgs>? _wheelHandler;
    private DispatcherTimer? _timer;
    private bool _animating;
    private double _from;
    private long _startedAt;

    public ScrollToTopButton()
    {
        IsHitTestVisible = false;
        Click += OnClick;
        TargetProperty.Changed.AddClassHandler<ScrollToTopButton>((button, _) => button.Rewatch());
        DetachedFromVisualTree += (_, _) =>
        {
            StopAnimation();
            Unwatch();
        };
    }

    public Control? Target
    {
        get => GetValue(TargetProperty);
        set => SetValue(TargetProperty, value);
    }

    public double Threshold
    {
        get => GetValue(ThresholdProperty);
        set => SetValue(ThresholdProperty, value);
    }

    /// <summary>立刻开始一次回顶（也供外部按钮调用）。</summary>
    public void ScrollToTop()
    {
        EnsureViewer();
        var viewer = _viewer;
        if (viewer is null || viewer.Offset.Y <= 0.5)
        {
            return;
        }

        _from = viewer.Offset.Y;
        _startedAt = Stopwatch.GetTimestamp();
        _animating = true;
        _timer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(16), DispatcherPriority.Render, OnTick);
        if (!_timer.IsEnabled)
        {
            _timer.Start();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Rewatch();
    }

    private void Rewatch()
    {
        Unwatch();
        var target = Target;
        if (target is null)
        {
            return;
        }

        // ListBox 的 ScrollViewer 要等模板套上去才存在，而「滚动」本身不会触发 LayoutUpdated
        // （那只是渲染期的位移），所以不能在布局事件里等它出现。直接在 Target 上听冒泡的
        // ScrollChanged：模板里的 ScrollViewer 一滚，事件必然冒到 ListBox 这里，
        // 此时再从可视化树里把 ScrollViewer 找出来挂上。
        _watched = target;
        _targetScrollHandler ??= OnTargetScrollChanged;
        target.AddHandler(
            ScrollViewer.ScrollChangedEvent, _targetScrollHandler, RoutingStrategies.Bubble, handledEventsToo: true);

        EnsureViewer();
        UpdateShown();
    }

    private void OnTargetScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        EnsureViewer();
        UpdateShown();
    }

    /// <summary>把 ScrollViewer 找出来并挂上监听；找不到（模板还没套上）就下次再试。</summary>
    private void EnsureViewer()
    {
        if (_viewer is not null)
        {
            if (_viewer.IsAttachedToVisualTree())
            {
                return;
            }

            // 列表模板被重建过（换页、换 ItemsSource）：旧 ScrollViewer 已经不在树上，换新的继续跟。
            _viewer.ScrollChanged -= OnViewerScrolled;
            if (_wheelHandler is not null)
            {
                _viewer.RemoveHandler(InputElement.PointerWheelChangedEvent, _wheelHandler);
            }

            _viewer = null;
        }

        var viewer = ResolveViewer();
        if (viewer is null)
        {
            return;
        }

        _viewer = viewer;
        _viewer.ScrollChanged += OnViewerScrolled;

        // 位移动画进行中用户自己滚轮：让用户优先，动画直接收手。
        _wheelHandler ??= (_, _) => StopAnimation();
        _viewer.AddHandler(InputElement.PointerWheelChangedEvent, _wheelHandler, RoutingStrategies.Tunnel);
    }

    private ScrollViewer? ResolveViewer()
    {
        if (_viewer is not null)
        {
            return _viewer;
        }

        var target = Target;
        if (target is null)
        {
            return null;
        }

        return target as ScrollViewer
               ?? target.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
    }

    private void Unwatch()
    {
        if (_watched is not null)
        {
            if (_targetScrollHandler is not null)
            {
                _watched.RemoveHandler(ScrollViewer.ScrollChangedEvent, _targetScrollHandler);
            }

            _watched = null;
        }

        if (_viewer is not null)
        {
            _viewer.ScrollChanged -= OnViewerScrolled;
            if (_wheelHandler is not null)
            {
                _viewer.RemoveHandler(InputElement.PointerWheelChangedEvent, _wheelHandler);
            }

            _viewer = null;
        }
    }

    private void OnViewerScrolled(object? sender, ScrollChangedEventArgs e) => UpdateShown();

    private void OnClick(object? sender, RoutedEventArgs e) => ScrollToTop();

    private void OnTick(object? sender, EventArgs e)
    {
        var viewer = _viewer;
        if (!_animating || viewer is null)
        {
            StopAnimation();
            return;
        }

        var elapsed = Stopwatch.GetElapsedTime(_startedAt).TotalMilliseconds;
        var progress = Math.Clamp(elapsed / Duration.TotalMilliseconds, 0, 1);

        // ease-out cubic：一开始就把大部分距离走完，收尾自然停住。
        var eased = 1 - Math.Pow(1 - progress, 3);
        var offset = progress >= 1 ? 0 : _from * (1 - eased);
        viewer.Offset = new Vector(viewer.Offset.X, offset);

        if (progress >= 1)
        {
            StopAnimation();
        }
    }

    private void StopAnimation()
    {
        _animating = false;
        _timer?.Stop();
    }

    /// <summary>显示判定带一段滞回：回滚到阈值附近时不会来回闪。</summary>
    private void UpdateShown()
    {
        var viewer = _viewer;
        var limit = Math.Max(0, Threshold);
        var shown = viewer is not null && viewer.Offset.Y > (IsShown ? limit * 0.5 : limit);
        SetShown(shown);
    }

    private bool IsShown => PseudoClasses.Contains(ShownPseudoClass);

    private void SetShown(bool value)
    {
        if (value == IsShown)
        {
            return;
        }

        PseudoClasses.Set(ShownPseudoClass, value);
        IsHitTestVisible = value;
    }
}