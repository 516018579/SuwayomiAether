using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;

namespace Suwayomi.Client.Controls;

/// <summary>
/// 把子元素排布到固定宽高比下最大矩形的面板。
/// 它保证了翻译浮层与页面图像像素级对齐。
/// </summary>
public class PageSurface : Panel
{
    public static readonly StyledProperty<double> AspectProperty =
        AvaloniaProperty.Register<PageSurface, double>(nameof(Aspect), 0.695);

    static PageSurface()
    {
        AffectsMeasure<PageSurface>(AspectProperty);
        AffectsArrange<PageSurface>(AspectProperty);
    }

    /// <summary>宽除以高。</summary>
    public double Aspect
    {
        get => GetValue(AspectProperty);
        set => SetValue(AspectProperty, value);
    }

    private Rect Fit(Size available)
    {
        var aspect = Aspect;
        if (aspect <= 0.01)
        {
            return new Rect(available);
        }

        var width = available.Width;
        var height = available.Height;

        if (double.IsInfinity(width) && double.IsInfinity(height))
        {
            width = 800;
            height = width / aspect;
        }
        else if (double.IsInfinity(width))
        {
            width = height * aspect;
        }
        else if (double.IsInfinity(height) || height <= 0)
        {
            height = width / aspect;
        }
        else if (width / height > aspect)
        {
            width = height * aspect;
        }
        else
        {
            height = width / aspect;
        }

        return new Rect(0, 0, width, height);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var rect = Fit(availableSize);
        foreach (var child in Children)
        {
            child.Measure(rect.Size);
        }

        return rect.Size;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var aspect = Aspect;
        Rect target;

        if (aspect <= 0.01)
        {
            target = new Rect(finalSize);
        }
        else
        {
            var width = finalSize.Width;
            var height = finalSize.Height;

            if (height <= 0 || double.IsInfinity(height))
            {
                height = width / aspect;
            }
            else if (width <= 0 || double.IsInfinity(width))
            {
                width = height * aspect;
            }
            else if (width / height > aspect)
            {
                width = height * aspect;
            }
            else
            {
                height = width / aspect;
            }

            target = new Rect(
                (finalSize.Width - width) / 2,
                (finalSize.Height - height) / 2,
                width,
                height);
        }

        foreach (var child in Children)
        {
            child.Arrange(target);
        }

        return finalSize;
    }
}
