using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace Suwayomi.Client.Controls;

/// <summary>
/// 带扫光高亮的占位块，在列表加载期间使用。
/// </summary>
public class Skeleton : Control
{
    private static readonly DispatcherTimer SharedTimer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private static readonly List<WeakReference<Skeleton>> Live = [];
    private static double _phase;
    private static bool _running;

    public static readonly StyledProperty<CornerRadius> CornerProperty =
        AvaloniaProperty.Register<Skeleton, CornerRadius>(nameof(Corner), new CornerRadius(12));

    static Skeleton()
    {
        AffectsRender<Skeleton>(CornerProperty);
    }

    public CornerRadius Corner
    {
        get => GetValue(CornerProperty);
        set => SetValue(CornerProperty, value);
    }

    public Skeleton()
    {
        IsHitTestVisible = false;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Live.Add(new WeakReference<Skeleton>(this));
        if (!_running)
        {
            _running = true;
            SharedTimer.Tick += OnTick;
            SharedTimer.Start();
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Live.RemoveAll(w => !w.TryGetTarget(out _));
        base.OnDetachedFromVisualTree(e);
    }

    private static void OnTick(object? sender, EventArgs e)
    {
        _phase = (_phase + 0.012) % 1.4;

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

    public override void Render(DrawingContext context)
    {
        var rect = new Rect(0, 0, Bounds.Width, Bounds.Height);
        if (rect.Width <= 1 || rect.Height <= 1)
        {
            return;
        }

        var radius = Math.Min(Corner.TopLeft, Math.Min(rect.Width, rect.Height) / 2);
        context.DrawRectangle(new SolidColorBrush(Color.FromArgb(0x0F, 0xFF, 0xFF, 0xFF)), null, rect, radius, radius);

        var band = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), Math.Max(0, _phase - 0.35)),
                new GradientStop(Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF), Math.Max(0, Math.Min(1, _phase))),
                new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), Math.Min(1, _phase + 0.35))
            }
        };

        context.DrawRectangle(band, null, rect, radius, radius);
    }
}
