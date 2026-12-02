using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Media;
using Avalonia.Threading;

namespace Suwayomi.Client.Controls;

/// <summary>
/// 缓慢飘移的彩色光斑——「沉浸式阅读室」的背景。
/// 由 4 个 <see cref="Ellipse"/> 组成，交给合成器直接画形状；飘移只改各自的
/// <see cref="Visual.RenderTransform"/>，不触发重新排版。
/// </summary>
/// <remarks>
/// 这里刻意不用 <c>Render(DrawingContext)</c> 每帧重画整窗径向渐变：实测在 macOS + Skia 上，
/// 自定义绘制会让窗口走 GPU 合成路径并长期攥住约 172MB 的窗口级离屏表面（应用首页
/// physical footprint 约 460MB 的大头），而同样观感的 XAML 椭圆只有约 123MB。
/// 光斑本身是极低频的柔和渐变，换成椭圆后肉眼无差异。
/// </remarks>
public class AuroraBackdrop : Canvas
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

    // （相位、基准X、基准Y、半径系数、速度）
    private static readonly double[] Cfg =
    [
        0, 0.26, 0.18, 0.52, 0.55,
        1.9, 0.78, 0.30, 0.44, 0.42,
        3.6, 0.62, 0.76, 0.38, 0.61,
        5.2, 0.18, 0.62, 0.34, 0.33
    ];

    private readonly Ellipse[] _blobs;
    private readonly DispatcherTimer _timer;
    private double _t;
    private bool _running;

    static AuroraBackdrop()
    {
        AffectsArrange<AuroraBackdrop>(IntensityProperty);
    }

    public AuroraBackdrop()
    {
        IsHitTestVisible = false;
        ClipToBounds = true;

        _blobs = new Ellipse[Palette.Length];
        for (var i = 0; i < _blobs.Length; i++)
        {
            // 注意：不要在这里就挂 RenderTransform —— 哪怕矩阵是单位矩阵，挂上也会让
            // 椭圆各自进离屏层，实测多出约 50MB GPU 表面。只有真的要飘移时才懒创建。
            var blob = new Ellipse { IsHitTestVisible = false };
            _blobs[i] = blob;
            Children.Add(blob);
        }

        ApplyIntensity();

        // 20fps 足够让光斑缓慢飘移（它们本来就走得很慢）。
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
        if (change.Property == IntensityProperty)
        {
            ApplyIntensity();
            SyncTimer();
        }
        else if (change.Property == AnimateProperty)
        {
            SyncTimer();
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

        Drift(_t);
    }

    private static Color WithAlpha(Color color, float alpha) =>
        Color.FromArgb((byte)Math.Clamp(alpha * 255f, 0, 255), color.R, color.G, color.B);

    private void ApplyIntensity()
    {
        var k = (float)Math.Clamp(Intensity, 0, 1);
        for (var i = 0; i < _blobs.Length; i++)
        {
            // 强度为 0 时必须真的不画：哪怕填充是全透明的径向渐变，合成器仍会为这层
            // 分配窗口级离屏表面（实测首页多出约 170MB GPU 堆）。所以这里直接清空。
            if (k <= 0.005)
            {
                _blobs[i].Fill = null;
                _blobs[i].IsVisible = false;
                continue;
            }

            _blobs[i].IsVisible = true;
            var color = Palette[i];
            _blobs[i].Fill = new RadialGradientBrush
            {
                Center = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
                GradientOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
                RadiusX = new RelativeScalar(0.5, RelativeUnit.Relative),
                RadiusY = new RelativeScalar(0.5, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(WithAlpha(color, 0.24f * k), 0),
                    new GradientStop(WithAlpha(color, 0.11f * k), 0.38),
                    new GradientStop(WithAlpha(color, 0.04f * k), 0.72),
                    new GradientStop(WithAlpha(color, 0f), 1)
                }
            };
        }

        InvalidateVisual();
    }

    private void Drift(double t)
    {
        var w = Bounds.Width;
        var h = Bounds.Height;
        for (var i = 0; i < _blobs.Length; i++)
        {
            var phase = Cfg[i * 5];
            var speed = Cfg[i * 5 + 4];
            var dx = w * 0.085 * Math.Sin(t * 0.45 * speed + phase);
            var dy = h * 0.07 * Math.Cos(t * 0.33 * speed + phase * 1.7);
            if (_blobs[i].RenderTransform is not TranslateTransform translate)
            {
                translate = new TranslateTransform();
                _blobs[i].RenderTransform = translate;
            }

            translate.X = dx;
            translate.Y = dy;
        }
    }



    protected override Size ArrangeOverride(Size finalSize)
    {
        var w = finalSize.Width;
        var h = finalSize.Height;
        if (w <= 1 || h <= 1)
        {
            return finalSize;
        }

        var baseSize = Math.Max(w, h);
        for (var i = 0; i < _blobs.Length; i++)
        {
            var centerX = w * Cfg[i * 5 + 1];
            var centerY = h * Cfg[i * 5 + 2];
            var radius = baseSize * Cfg[i * 5 + 3];
            var blob = _blobs[i];
            blob.Width = radius * 2;
            blob.Height = radius * 2;
            SetLeft(blob, centerX - radius);
            SetTop(blob, centerY - radius);
        }

        Drift(Animate ? _t : 0);
        return base.ArrangeOverride(finalSize);
    }
}