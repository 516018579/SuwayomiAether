using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using ShapePath = Avalonia.Controls.Shapes.Path;

namespace Suwayomi.Client.Controls;

/// <summary>
/// 线性图标：一个预置为 24x24 设计网格的 Path，描边颜色跟随 Foreground。
/// 未指定颜色时回退到主题的次要文字画刷，保证图标不会悄无声息地消失。
/// </summary>
public class Icon : ShapePath
{
    public static readonly StyledProperty<IBrush?> ForegroundProperty =
        AvaloniaProperty.Register<Icon, IBrush?>(nameof(Foreground));

    public Icon()
    {
        StrokeThickness = 1.6;
        StrokeLineCap = PenLineCap.Round;
        StrokeJoin = PenLineJoin.Round;
        Stretch = Stretch.Uniform;
        Width = 18;
        Height = 18;
        Fill = null;

        // 在 StackPanel 里固定尺寸的 path 默认会贴住上边缘；
        // 这里改为垂直居中，让图标与按钮内相邻的文字对齐。
        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center;
        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center;

        this.Bind(StrokeProperty, this.GetObservable(ForegroundProperty));
    }

    public IBrush? Foreground
    {
        get => GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        if (Foreground is null && Application.Current is { } app && app.TryFindResource("TextSecondaryBrush", out var value))
        {
            Foreground = value as IBrush;
        }
    }
}
