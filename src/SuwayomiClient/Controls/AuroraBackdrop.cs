using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace Suwayomi.Client.Controls;

/// <summary>
/// 缓慢飘移的彩色光斑——「沉浸式阅读室」的背景。
/// 使用相对径向渐变绘制，因此每帧开销几乎可以忽略。
/// </summary>
public class AuroraBackdrop : Control
{
    public static readonly StyledProperty<double> IntensityProperty =
        AvaloniaProperty.Register<AuroraBackdrop, double>(nameof(Intensity), 0.62);

    public static readonly StyledProperty<bool> AnimateProperty =
        AvaloniaProperty.Register<AuroraBackdrop, bool>(nameof(Animate), true);

    private static readonly Color[] Palette =
    [
        Color.Parse("#7C6BFF"),
        Color.Parse("#FF6FA5"),
        Color.Parse("#4ADEC0"),
        Color.Parse("#5B6CFF")
    ];

    private static RadialGradientBrush[]? _brushes;
    private readonly DispatcherTimer _timer;
    private double _t;
    private bool _running;

    static AuroraBackdrop()
    {
        AffectsRender<AuroraBackdrop>(IntensityProperty);
    }

    public AuroraBackdrop()
    {
        IsHitTestVisible = false;
        ClipToBounds = true;
        // 20fps 足够让光斑缓慢飘移（它们本来就走得很慢），而玻璃背板要跟着这个节拍
        // 重新采样整窗背景再磨砂——把节拍放慢一半，等于把背板的重采样开销也砍掉一半。
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(50), DispatcherPriority.Render, OnTick);
        AttachedToVisualTree += (_, _) => SyncTimer();
        DetachedFromVisualTree += (_, _) => _timer.Stop();
    }

    public double Intensity
    {
        get => GetValue(IntensityProperty);
        set => SetValue(IntensityProperty, value);
    }

    public bool Animate
    {
        get => GetValue(AnimateProperty);
        set => SetValue(AnimateProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == AnimateProperty)
        {
            SyncTimer();
            InvalidateVisual();
        }
    }

    private void SyncTimer()
    {
        var shouldRun = Animate && VisualRoot is not null && Intensity > 0.01;
        if (shouldRun && !_running)
        {
            _running = true;
            _timer.Start();
        }
        else if (!shouldRun && _running)
        {
            _running = false;
            _timer.Stop();
        }
    }

    private void OnTick(object? sender, EventArgs e)
    {
        _t += 0.05;
        if (_t > 1000)
        {
            _t = 0;
        }

        InvalidateVisual();
    }

    private static RadialGradientBrush[] Brushes()
    {
        if (_brushes is not null)
        {
            return _brushes;
        }

        var array = new RadialGradientBrush[Palette.Length];
        for (var i = 0; i < Palette.Length; i++)
        {
            var color = Palette[i];
            var brush = new RadialGradientBrush
            {
                Center = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
                GradientOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
                RadiusX = new RelativeScalar(0.5, RelativeUnit.Relative),
                RadiusY = new RelativeScalar(0.5, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(WithAlpha(color, 0.24f), 0),
                    new GradientStop(WithAlpha(color, 0.11f), 0.38),
                    new GradientStop(WithAlpha(color, 0.04f), 0.72),
                    new GradientStop(WithAlpha(color, 0f), 1)
                }
            };
            array[i] = brush;
        }

        _brushes = array;
        return array;
    }

    private static Color WithAlpha(Color color, float alpha) =>
        Color.FromArgb((byte)Math.Clamp(alpha * 255f, 0, 255), color.R, color.G, color.B);

    public override void Render(DrawingContext context)
    {
        var w = Bounds.Width;
        var h = Bounds.Height;
        if (w <= 1 || h <= 1)
        {
            return;
        }

        var intensity = Math.Clamp(Intensity, 0, 2);
        if (intensity <= 0.01)
        {
            return;
        }

        var brushes = Brushes();
        var t = Animate ? _t : 0;
        var baseSize = Math.Max(w, h);

        // （相位、基准X、基准Y、半径系数、速度）
        Span<double> cfg = [0, 0.26, 0.18, 0.52, 0.55, 1.9, 0.78, 0.30, 0.44, 0.42, 3.6, 0.62, 0.76, 0.38, 0.61, 5.2, 0.18, 0.62, 0.34, 0.33];

        using (context.PushOpacity(Math.Min(1.0, intensity)))
        {
            for (var i = 0; i < 4; i++)
            {
                var phase = cfg[i * 5];
                var baseX = cfg[i * 5 + 1];
                var baseY = cfg[i * 5 + 2];
                var radiusFactor = cfg[i * 5 + 3];
                var speed = cfg[i * 5 + 4];

                var cx = w * (baseX + 0.085 * Math.Sin(t * 0.45 * speed + phase));
                var cy = h * (baseY + 0.07 * Math.Cos(t * 0.33 * speed + phase * 1.7));
                var radius = baseSize * radiusFactor * (0.94 + 0.06 * Math.Sin(t * 0.28 + phase));

                context.DrawEllipse(brushes[i], null, new Point(cx, cy), radius, radius);
            }
        }
    }
}
