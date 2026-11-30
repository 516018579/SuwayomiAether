using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace Suwayomi.Client.Controls;

/// <summary>
/// 轻量的圆点绕转加载指示器。全部手绘，因此不需要 XAML 动画
/// （Avalonia 11 没有针对 RenderTransform 的动画器，见 README）。
/// </summary>
public class BusyIndicator : Control
{
    private const int DotCount = 8;
    private static readonly DispatcherTimer SharedTimer = new() { Interval = TimeSpan.FromMilliseconds(40) };
    private static readonly System.Collections.Generic.List<WeakReference<BusyIndicator>> Live = [];
    private static double _phase;
    private static bool _running;

    private static readonly IBrush TrackBrush = new SolidColorBrush(Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF));
    private static readonly IBrush DotBrush = new SolidColorBrush(Color.FromArgb(0xFF, 0x8B, 0x7B, 0xFF));

    public static readonly StyledProperty<double> SizeProperty =
        AvaloniaProperty.Register<BusyIndicator, double>(nameof(Size), 26);

    public static readonly StyledProperty<IBrush?> ForegroundProperty =
        AvaloniaProperty.Register<BusyIndicator, IBrush?>(nameof(Foreground));

    static BusyIndicator()
    {
        AffectsRender<BusyIndicator>(SizeProperty, ForegroundProperty);
    }

    public double Size
    {
        get => GetValue(SizeProperty);
        set => SetValue(SizeProperty, value);
    }

    public IBrush? Foreground
    {
        get => GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    public BusyIndicator()
    {
        IsHitTestVisible = false;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Live.Add(new WeakReference<BusyIndicator>(this));
        StartTimer();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Live.RemoveAll(w => !w.TryGetTarget(out _));
        base.OnDetachedFromVisualTree(e);
    }

    private static void StartTimer()
    {
        if (_running)
        {
            return;
        }

        _running = true;
        SharedTimer.Tick += OnTick;
        SharedTimer.Start();
    }

    private static void OnTick(object? sender, EventArgs e)
    {
        _phase = (_phase + 0.045) % 1.0;

        var alive = false;
        foreach (var weak in Live)
        {
            if (weak.TryGetTarget(out var target))
            {
                alive = true;
                target.InvalidateVisual();
            }
        }

        if (!alive)
        {
            SharedTimer.Stop();
            SharedTimer.Tick -= OnTick;
            _running = false;
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var size = Math.Max(10, Size);
        return new Size(size, size);
    }

    public override void Render(DrawingContext context)
    {
        var box = Math.Min(Bounds.Width, Bounds.Height);
        if (box <= 1)
        {
            return;
        }

        var center = new Point(Bounds.Width / 2, Bounds.Height / 2);
        var orbit = box / 2 - box * 0.08;
        var dotRadius = Math.Max(1.1, box * 0.055);

        context.DrawEllipse(null, new Pen(TrackBrush, Math.Max(1, box * 0.035)), center, orbit, orbit);

        var accent = Foreground ?? DotBrush;
        for (var i = 0; i < DotCount; i++)
        {
            var t = (i / (double)DotCount + _phase) % 1.0;
            var angle = t * Math.PI * 2 - Math.PI / 2;
            var p = new Point(center.X + Math.Cos(angle) * orbit, center.Y + Math.Sin(angle) * orbit);
            var opacity = 0.18 + 0.82 * (i / (double)(DotCount - 1));

            using (context.PushOpacity(opacity))
            {
                context.DrawEllipse(accent, null, p, dotRadius, dotRadius);
            }
        }
    }
}
