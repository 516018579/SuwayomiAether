using System.Collections.Specialized;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Suwayomi.Client.ViewModels;

namespace Suwayomi.Client.Controls;

/// <summary>
/// WebUI 风格的页面轨道：每页一个格子。格子在其图像被缓存（内存或磁盘）前呈暗色，
/// 当前页高亮，点击格子即跳转到该页。
/// </summary>
public class PageTrack : Control
{
    public static readonly StyledProperty<IReadOnlyList<ITrackCell>?> PagesProperty =
        AvaloniaProperty.Register<PageTrack, IReadOnlyList<ITrackCell>?>(nameof(Pages));

    public static readonly StyledProperty<int> CurrentIndexProperty =
        AvaloniaProperty.Register<PageTrack, int>(nameof(CurrentIndex), -1);

    public static readonly StyledProperty<ICommand?> CommandProperty =
        AvaloniaProperty.Register<PageTrack, ICommand?>(nameof(Command));

    // 已缓存 / 未缓存的格子：深色主题是白色叠加，浅色主题必须换成深色叠加，
    // 否则白条画在白底上等于隐形。
    private static readonly IBrush DarkLoadedBrush = new SolidColorBrush(Color.FromArgb(0x8C, 0xFF, 0xFF, 0xFF));
    private static readonly IBrush DarkPendingBrush = new SolidColorBrush(Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF));
    private static readonly IBrush LightLoadedBrush = new SolidColorBrush(Color.FromArgb(0xB3, 0x3B, 0x42, 0x58));
    private static readonly IBrush LightPendingBrush = new SolidColorBrush(Color.FromArgb(0x1F, 0x1B, 0x20, 0x30));
    private static readonly IBrush HitSurfaceBrush = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));

    private static readonly IBrush CurrentBrush = new SolidColorBrush(Color.FromArgb(0xFF, 0x8B, 0x7B, 0xFF));
    private static readonly IBrush HoverBrush = new SolidColorBrush(Color.FromArgb(0xE6, 0xA8, 0x9C, 0xFF));
    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);

    private readonly List<ITrackCell> _observed = [];
    private INotifyCollectionChanged? _collection;
    private int _hover = -1;

    public event EventHandler<int>? PageClicked;

    static PageTrack()
    {
        AffectsRender<PageTrack>(PagesProperty, CurrentIndexProperty);
    }

    public PageTrack()
    {
        ClipToBounds = true;
        Cursor = HandCursor;

        // 主题切换会改变格子配色，必须重绘。
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    private bool IsDark => ActualThemeVariant != ThemeVariant.Light;

    private IBrush LoadedBrush => IsDark ? DarkLoadedBrush : LightLoadedBrush;

    private IBrush PendingBrush => IsDark ? DarkPendingBrush : LightPendingBrush;

    public IReadOnlyList<ITrackCell>? Pages
    {
        get => GetValue(PagesProperty);
        set => SetValue(PagesProperty, value);
    }

    public int CurrentIndex
    {
        get => GetValue(CurrentIndexProperty);
        set => SetValue(CurrentIndexProperty, value);
    }

    public ICommand? Command
    {
        get => GetValue(CommandProperty);
        set => SetValue(CommandProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == PagesProperty)
        {
            UpdateSubscriptions();
            InvalidateVisual();
        }
        else if (change.Property == CurrentIndexProperty)
        {
            InvalidateVisual();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        UpdateSubscriptions();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Unsubscribe();
        base.OnDetachedFromVisualTree(e);
    }

    private void UpdateSubscriptions()
    {
        Unsubscribe();

        if (Pages is INotifyCollectionChanged collection)
        {
            _collection = collection;
            _collection.CollectionChanged += OnPagesChanged;
        }

        if (Pages is { } pages)
        {
            foreach (var page in pages)
            {
                page.PropertyChanged += OnPageChanged;
                _observed.Add(page);
            }
        }
    }

    private void Unsubscribe()
    {
        if (_collection is not null)
        {
            _collection.CollectionChanged -= OnPagesChanged;
            _collection = null;
        }

        foreach (var page in _observed)
        {
            page.PropertyChanged -= OnPageChanged;
        }

        _observed.Clear();
    }

    private void OnPagesChanged(object? sender, NotifyCollectionChangedEventArgs e) => UpdateSubscriptions();

    private void OnPageChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ITrackCell.IsCached) or nameof(ITrackCell.Image))
        {
            InvalidateVisual();
        }
    }

    private (double Cell, double Gap, int Count) Metrics()
    {
        var count = Pages?.Count ?? 0;
        if (count == 0 || Bounds.Width <= 0)
        {
            return (0, 0, count);
        }

        var gap = count <= 40 ? 3d : count <= 120 ? 2d : 1.4d;
        var cell = (Bounds.Width - (gap * (count - 1))) / count;

        if (cell < 1.2)
        {
            gap = 0;
            cell = Bounds.Width / count;
        }

        return (Math.Max(0.6, cell), gap, count);
    }

    private int IndexAt(double x)
    {
        var (cell, gap, count) = Metrics();
        if (count == 0 || cell <= 0)
        {
            return -1;
        }

        var index = (int)Math.Floor(x / (cell + gap));
        return Math.Clamp(index, 0, count - 1);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);

        // 点击命中的基底：完全透明的填充无法参与命中测试，
        // 因此用 alpha=1 的薄涂覆盖整个控件（不可见，但让空隙也可点击）。
        context.FillRectangle(HitSurfaceBrush, new Rect(0, 0, Bounds.Width, Bounds.Height));

        var (cell, gap, count) = Metrics();
        if (count == 0 || cell <= 0)
        {
            return;
        }

        var height = Bounds.Height;
        var pages = Pages!;
        var radius = Math.Min(2.5, height / 2);

        for (var i = 0; i < count; i++)
        {
            var x = i * (cell + gap);
            var rect = new Rect(x, 0, cell, height);

            IBrush brush;
            if (i == _hover)
            {
                brush = HoverBrush;
            }
            else if (i == CurrentIndex)
            {
                brush = CurrentBrush;
            }
            else if (i < pages.Count && pages[i].IsCached)
            {
                brush = LoadedBrush;
            }
            else
            {
                brush = PendingBrush;
            }

            context.DrawRectangle(brush, null, rect, radius, radius);
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);

        var index = IndexAt(e.GetPosition(this).X);
        if (index == _hover)
        {
            return;
        }

        _hover = index;
        if (index >= 0 && Pages is { } pages && index < pages.Count)
        {
            ToolTip.SetTip(this, $"{index + 1} / {pages.Count}");
        }

        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);

        if (_hover == -1)
        {
            return;
        }

        _hover = -1;
        InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);

        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed)
        {
            return;
        }

        var index = IndexAt(point.Position.X);
        if (index < 0 || Pages is not { } pages || index >= pages.Count)
        {
            return;
        }

        e.Handled = true;

        if (Command is { } command && command.CanExecute(index))
        {
            command.Execute(index);
        }

        PageClicked?.Invoke(this, index);
    }
}
