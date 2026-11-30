using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace Suwayomi.Client.Controls;

/// <summary>
/// 带扫光高亮的占位块，图片加载期间使用（列表与阅读页共用）。
/// </summary>
public class Skeleton : Control
{
    private static readonly DispatcherTimer SharedTimer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private static readonly List<WeakReference<Skeleton>> Live = [];
    private static double _phase;
    private static bool _running;

    public static readonly StyledProperty<CornerRadius> CornerProperty =
        AvaloniaProperty.Register<Skeleton, CornerRadius>(nameof(Corner), new CornerRadius(12));

    /// <summary>占位块底色（含透明度）。阅读页把它换成页面里层颜色，浅色主题才不会泛白。</summary>
    public static readonly StyledProperty<Color> BaseColorProperty =
        AvaloniaProperty.Register<Skeleton, Color>(
            nameof(BaseColor), Color.FromArgb(0x0F, 0xFF, 0xFF, 0xFF));

    /// <summary>扫光高光的颜色（含透明度）。深色主题用白色，浅色主题用淡黑。</summary>
    public static readonly StyledProperty<Color> SheenColorProperty =
        AvaloniaProperty.Register<Skeleton, Color>(
            nameof(SheenColor), Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF));

    static Skeleton()
    {
        AffectsRender<Skeleton>(CornerProperty, BaseColorProperty, SheenColorProperty);
    }

    public CornerRadius Corner
    {
        get => GetValue(CornerProperty);
        set => SetValue(CornerProperty, value);
    }

    public Color BaseColor
    {
        get => GetValue(BaseColorProperty);
        set => SetValue(BaseColorProperty, value);
    }

    public Color SheenColor
    {
        get => GetValue(SheenColorProperty);
        set => SetValue(SheenColorProperty, value);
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
        var baseColor = BaseColor;
        var sheen = SheenColor;
        var clear = Color.FromArgb(0, sheen.R, sheen.G, sheen.B);
        context.DrawRectangle(new SolidColorBrush(baseColor), null, rect, radius, radius);

        var band = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(clear, Math.Max(0, _phase - 0.35)),
                new GradientStop(sheen, Math.Max(0, Math.Min(1, _phase))),
                new GradientStop(clear, Math.Min(1, _phase + 0.35))
            }
        };

        context.DrawRectangle(band, null, rect, radius, radius);
    }
}
