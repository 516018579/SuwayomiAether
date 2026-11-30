using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Suwayomi.Client.Services.Ai;

namespace Suwayomi.Client.Controls;

/// <summary>
/// 在漫画页面上绘制 AI 翻译气泡。气泡位置以归一化的页面坐标存储，
/// 因此浮层在任何缩放级别下都能保持对齐。
/// </summary>
public class TranslationOverlay : Control
{
    public static readonly StyledProperty<PageTranslation?> TranslationProperty =
        AvaloniaProperty.Register<TranslationOverlay, PageTranslation?>(nameof(Translation));

    public static readonly StyledProperty<bool> ShowOriginalProperty =
        AvaloniaProperty.Register<TranslationOverlay, bool>(nameof(ShowOriginal));

    public static readonly StyledProperty<bool> AnimateProperty =
        AvaloniaProperty.Register<TranslationOverlay, bool>(nameof(Animate), true);

    public static readonly StyledProperty<double> BubbleOpacityProperty =
        AvaloniaProperty.Register<TranslationOverlay, double>(nameof(BubbleOpacity), 0.94);

    public static readonly StyledProperty<double> FontScaleProperty =
        AvaloniaProperty.Register<TranslationOverlay, double>(nameof(FontScale), 1.0);

    public static readonly StyledProperty<FontFamily> FontFamilyProperty =
        AvaloniaProperty.Register<TranslationOverlay, FontFamily>(nameof(FontFamily), FontFamily.Default);

    /// <summary>
    /// 整块画成一个气泡：不再按块摆小气泡，而是铺满整层、把这一层的译文连成一段。
    /// 截图翻译要的就是这个效果——框选一次出一块遮罩，里面放整段译文。
    /// </summary>
    public static readonly StyledProperty<bool> MergedProperty =
        AvaloniaProperty.Register<TranslationOverlay, bool>(nameof(Merged));

    /// <summary>
    /// 这一层浮层对应的页面对象（<see cref="ViewModels.StripPage"/> 或 <see cref="ViewModels.ReaderPage"/>）。
    /// 右键菜单要知道自己是在哪一页上打开的，才能重新翻译或删除这一页的遮罩。
    /// </summary>
    public static readonly StyledProperty<object?> PageProperty =
        AvaloniaProperty.Register<TranslationOverlay, object?>(nameof(Page));

    /// <summary>在气泡上按下右键：冒泡给阅读器，由它现挂菜单。</summary>
    public static readonly RoutedEvent<OverlayMenuRequestedEventArgs> MenuRequestedEvent =
        RoutedEvent.Register<TranslationOverlay, OverlayMenuRequestedEventArgs>(
            "MenuRequested", RoutingStrategies.Bubble);

    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);
    private readonly HashSet<int> _flipped = [];
    private readonly DispatcherTimer _animTimer;
    private double _appear = 1;

    static TranslationOverlay()
    {
        AffectsRender<TranslationOverlay>(
            TranslationProperty, ShowOriginalProperty, BubbleOpacityProperty, FontScaleProperty, FontFamilyProperty,
            MergedProperty);
    }

    public TranslationOverlay()
    {
        IsHitTestVisible = true;
        ClipToBounds = true;
        _animTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(16), DispatcherPriority.Render, OnAnimTick);
    }

    /// <summary>本层浮层所属的页面对象。</summary>
    public object? Page
    {
        get => GetValue(PageProperty);
        set => SetValue(PageProperty, value);
    }

    public PageTranslation? Translation
    {
        get => GetValue(TranslationProperty);
        set => SetValue(TranslationProperty, value);
    }

    public bool ShowOriginal
    {
        get => GetValue(ShowOriginalProperty);
        set => SetValue(ShowOriginalProperty, value);
    }

    public bool Animate
    {
        get => GetValue(AnimateProperty);
        set => SetValue(AnimateProperty, value);
    }

    public double BubbleOpacity
    {
        get => GetValue(BubbleOpacityProperty);
        set => SetValue(BubbleOpacityProperty, value);
    }

    public double FontScale
    {
        get => GetValue(FontScaleProperty);
        set => SetValue(FontScaleProperty, value);
    }

    public FontFamily FontFamily
    {
        get => GetValue(FontFamilyProperty);
        set => SetValue(FontFamilyProperty, value);
    }

    /// <summary>整层画成一块遮罩，内容为这一层译文的整段。</summary>
    public bool Merged
    {
        get => GetValue(MergedProperty);
        set => SetValue(MergedProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TranslationProperty)
        {
            _flipped.Clear();
            if (Animate && Translation is { Blocks.Count: > 0 })
            {
                _appear = 0;
                _animTimer.Start();
            }
            else
            {
                _appear = 1;
            }
        }
    }

    private void OnAnimTick(object? sender, EventArgs e)
    {
        _appear += 0.05;
        if (_appear >= 1)
        {
            _appear = 1;
            _animTimer.Stop();
        }

        InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var translation = Translation;
        if (translation is null || Bounds.Width <= 0)
        {
            return;
        }

        var point = e.GetPosition(this);
        var rightButton = e.GetCurrentPoint(this).Properties.IsRightButtonPressed;

        // 整块遮罩：整层一颗气泡，右键落在哪儿都是「这一块」。
        if (Merged)
        {
            if (!new Rect(0, 0, Bounds.Width, Bounds.Height).Contains(point))
            {
                return;
            }

            if (rightButton)
            {
                RaiseEvent(new OverlayMenuRequestedEventArgs(MenuRequestedEvent, this)
                {
                    Position = point,
                    Page = Page,
                    BlockIndex = -1
                });
                e.Handled = true;
                return;
            }

            if (!_flipped.Remove(0))
            {
                _flipped.Add(0);
            }

            InvalidateVisual();
            e.Handled = true;
            return;
        }

        for (var i = 0; i < translation.Blocks.Count; i++)
        {
            if (!GetRect(translation.Blocks[i]).Contains(point))
            {
                continue;
            }

            if (rightButton)
            {
                // 右键落在气泡上：把这一页交出去，由阅读器在指针处弹菜单。
                RaiseEvent(new OverlayMenuRequestedEventArgs(MenuRequestedEvent, this)
                {
                    Position = point,
                    Page = Page,
                    BlockIndex = i
                });
                e.Handled = true;
                return;
            }

            if (!_flipped.Remove(i))
            {
                _flipped.Add(i);
            }

            InvalidateVisual();
            e.Handled = true;
            return;
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var translation = Translation;
        if (translation is null || Bounds.Width <= 0)
        {
            return;
        }

        var point = e.GetPosition(this);
        if (Merged)
        {
            Cursor = HandCursor;
            return;
        }

        var over = false;
        foreach (var block in translation.Blocks)
        {
            if (GetRect(block).Contains(point))
            {
                over = true;
                break;
            }
        }

        var cursor = over ? HandCursor : Cursor.Default;
        if (!Equals(Cursor, cursor))
        {
            Cursor = cursor;
        }
    }

    private Rect GetRect(TranslationBlock block)
    {
        var w = Bounds.Width;
        var h = Bounds.Height;
        return new Rect(block.X * w, block.Y * h, Math.Max(2, block.W * w), Math.Max(2, block.H * h));
    }

    public override void Render(DrawingContext context)
    {
        var translation = Translation;
        if (translation is null || translation.Blocks.Count == 0)
        {
            return;
        }

        var width = Bounds.Width;
        var height = Bounds.Height;
        if (width <= 4 || height <= 4)
        {
            return;
        }

        var opacity = Math.Clamp(BubbleOpacity, 0.2, 1.0);
        var alpha = (byte)(opacity * 255);
        var typeface = new Typeface(FontFamily, FontStyle.Normal, FontWeight.SemiBold);
        var typefaceOriginal = new Typeface(FontFamily, FontStyle.Italic, FontWeight.Normal);

        var mergedText = Merged ? MergedText(translation, ShowOriginal || _flipped.Contains(0)) : string.Empty;
        var count = Merged ? 1 : translation.Blocks.Count;
        for (var i = 0; i < count; i++)
        {
            var block = translation.Blocks[Merged ? 0 : i];
            // 整块遮罩铺满整层，块坐标不再参与定位。
            var rect = Merged ? new Rect(0, 0, width, height) : GetRect(block);

            // 错峰弹出。
            double p = 1;
            if (Animate)
            {
                p = Math.Clamp((_appear - i * 0.045) / 0.24, 0, 1);
                if (p <= 0)
                {
                    continue;
                }
            }

            var eased = 1 - Math.Pow(1 - p, 3);
            var scale = 0.90 + 0.10 * eased;

            var scaled = new Rect(
                rect.Center.X - rect.Width * scale / 2,
                rect.Center.Y - rect.Height * scale / 2,
                rect.Width * scale,
                rect.Height * scale);

            var radius = Math.Min(14, Math.Min(scaled.Width, scaled.Height) * 0.28);

            var fillColor = block.Kind switch
            {
                "narration" => Color.FromArgb(alpha, 16, 18, 27),
                "sfx" => Color.FromArgb(alpha, 24, 18, 26),
                "note" => Color.FromArgb(alpha, 18, 20, 26),
                _ => Color.FromArgb(alpha, 11, 13, 19)
            };

            var borderColor = block.Kind switch
            {
                "narration" => Color.FromArgb(150, 74, 222, 192),
                "sfx" => Color.FromArgb(150, 255, 111, 165),
                _ => Color.FromArgb(70, 255, 255, 255)
            };

            using (context.PushOpacity(eased))
            {
                context.DrawRectangle(
                    new SolidColorBrush(fillColor),
                    new Pen(new SolidColorBrush(borderColor), 1),
                    new RoundedRect(scaled, radius));

                // 顶部 1px 内高光，营造玻璃质感。
                var highlight = new Rect(scaled.X + radius, scaled.Y + 0.5, Math.Max(0, scaled.Width - radius * 2), 1);
                context.DrawRectangle(
                    new SolidColorBrush(Color.FromArgb(48, 255, 255, 255)), null, highlight);

                var showOriginal = ShowOriginal || _flipped.Contains(i);
                var text = showOriginal ? block.Original : block.Translated;
                if (Merged)
                {
                    // 整块遮罩：原文/译文都按整段取，翻过来看原文时也是整段。
                    showOriginal = ShowOriginal || _flipped.Contains(0);
                    text = mergedText;
                }

                if (string.IsNullOrWhiteSpace(text))
                {
                    text = block.Translated;
                    showOriginal = false;
                }

                var brush = showOriginal
                    ? new SolidColorBrush(Color.FromArgb(255, 196, 203, 220))
                    : new SolidColorBrush(Color.FromArgb(255, 255, 255, 255));

                DrawFittedText(context, text, scaled, radius, showOriginal ? typefaceOriginal : typeface, brush);
            }
        }
    }

    /// <summary>
    /// 把整层的译文连成一段：截图遮罩只显示一段文字，块之间的换行按句子隔开。
    /// 取原文时同样整段取，没有原文的块退回译文，免得出现空行。
    /// </summary>
    private static string MergedText(PageTranslation translation, bool original)
    {
        var lines = new List<string>(translation.Blocks.Count);
        foreach (var block in translation.Blocks)
        {
            var line = (original ? block.Original : block.Translated)?.Trim();
            if (string.IsNullOrEmpty(line))
            {
                line = block.Translated?.Trim();
            }

            if (!string.IsNullOrEmpty(line))
            {
                lines.Add(line);
            }
        }

        return string.Join('\n', lines);
    }

    private void DrawFittedText(
        DrawingContext context,
        string text,
        Rect rect,
        double radius,
        Typeface typeface,
        IBrush brush)
    {
        var pad = Math.Max(3, Math.Min(rect.Width, rect.Height) * 0.09);
        var maxWidth = Math.Max(4, rect.Width - pad * 2);
        var maxHeight = Math.Max(4, rect.Height - pad * 2);

        var size = Math.Clamp(rect.Height * 0.36, 9.0, 30.0) * Math.Clamp(FontScale, 0.5, 2.5);
        size = Math.Min(size, maxWidth * 0.42);

        FormattedText? formatted = null;
        var overflow = false;

        for (var attempt = 0; attempt < 60; attempt++)
        {
            // 注意：测量期间必须不设置 MaxTextHeight —— 一旦设置，Avalonia 上报的是
            // *被裁剪后*的高度，会让收缩循环立刻结束，并把译文画成省略号。
            formatted = new FormattedText(
                text,
                CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                typeface,
                Math.Max(7.5, size),
                brush)
            {
                TextAlignment = TextAlignment.Center,
                MaxTextWidth = maxWidth
            };

            if (formatted.Height <= maxHeight)
            {
                break;
            }

            if (size <= 7.6)
            {
                overflow = true;
                break;
            }

            size -= 0.6;
        }

        if (formatted is null)
        {
            return;
        }

        if (overflow)
        {
            // 最后手段：宁可裁剪，也不让文字溢出气泡。
            formatted.MaxTextHeight = maxHeight;
        }

        var origin = new Point(
            rect.X + (rect.Width - maxWidth) / 2,
            rect.Y + (rect.Height - formatted.Height) / 2);

        context.DrawText(formatted, origin);
    }
}

/// <summary>
/// 翻译浮层的右键请求：指针落在某一枚气泡上，阅读器据此在指针处弹出菜单。
/// </summary>
public class OverlayMenuRequestedEventArgs : RoutedEventArgs
{
    public OverlayMenuRequestedEventArgs(RoutedEvent routedEvent, object source) : base(routedEvent, source)
    {
    }

    /// <summary>右键位置，坐标属于浮层本身（浮层与页面矩形同尺寸，也就是页面坐标）。</summary>
    public Point Position { get; init; }

    /// <summary>这一层浮层所属的页面对象；条带页是 StripPage，单页/跨页是 ReaderPage。</summary>
    public object? Page { get; init; }

    /// <summary>右键落在第几个气泡（从 0 起）；删除遮罩只删这一个，所以要知道是哪一枚。</summary>
    public int BlockIndex { get; init; } = -1;
}
