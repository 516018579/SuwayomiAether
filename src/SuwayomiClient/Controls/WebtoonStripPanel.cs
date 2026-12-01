using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Suwayomi.Client.ViewModels;

namespace Suwayomi.Client.Controls;

/// <summary>
/// 条漫条带的排版容器。
///
/// 一条条带可能连着几十话、上千页，全部实例化成控件会带来几百 MB 的框架对象开销，
/// 而阅读时真正需要的只有视口附近的十几页。所以这个面板自己做两层事：
///
/// 一、几何：每一页的高度都能解析算出（显示宽 / 宽高比），所以总高度、任意一页的
///     纵向偏移、任意纵坐标落在哪一页，都不必等容器创建出来。
/// 二、实例化：子控件由 ReaderView 按可视范围手动增删，面板只负责把
///     当前已实例化的那几个排到各自算好的位置上。
///
/// 这样条带的总长度是稳定的，滚动、跳页、恢复进度都按几何计算，不会因为
/// 控件的增删而跳动。
/// </summary>
public class WebtoonStripPanel : Panel
{
    /// <summary>章节缝标签的固定总高度：上边距 18 + 标签 33 + 下边距 18。</summary>
    public const double HeaderHeight = 69;

    /// <summary>页面最大显示宽度，与 ReaderView.axaml 里 PageSurface 的 MaxWidth 一致。</summary>
    public const double MaxPageWidth = 920;

    private const double DefaultAspect = 0.695;
    private const double MinAspect = 0.05;

    private readonly Dictionary<Control, int> _indexOf = [];
    private IReadOnlyList<StripPage>? _items;
    private double[] _heights = [];
    private double[] _offsets = [];
    private double _width = 800;
    private bool _geometryDirty = true;

    /// <summary>条带数据源。换成新集合（切章、续接下一话）时会重算几何。</summary>
    public IReadOnlyList<StripPage>? Items
    {
        get => _items;
        set
        {
            if (ReferenceEquals(_items, value)) return;
            _items = value;
            _geometryDirty = true;
            InvalidateMeasure();
        }
    }

    public int Count => _items?.Count ?? 0;

    /// <summary>条带总高。视口更高时用它撑开滚动范围。</summary>
    public double TotalHeight
    {
        get
        {
            EnsureGeometry();
            return _offsets.Length == 0 ? 0 : _offsets[^1] + _heights[^1];
        }
    }

    /// <summary>面板当前使用的排版宽度（取不到时会沿用上一次的值）。</summary>
    public double ContentWidth
    {
        get
        {
            EnsureGeometry();
            return _width;
        }
    }

    /// <summary>某一页的排版高度（含章节缝）。</summary>
    public double HeightOf(int index)
    {
        EnsureGeometry();
        return index >= 0 && index < _heights.Length ? _heights[index] : 0;
    }

    /// <summary>某一页顶部的纵向偏移。</summary>
    public double OffsetOf(int index)
    {
        EnsureGeometry();
        if (_offsets.Length == 0 || index <= 0) return 0;
        return index >= _offsets.Length ? TotalHeight : _offsets[index];
    }

    /// <summary>纵坐标落在哪一页。scrollOffset 用。</summary>
    public int IndexAt(double y)
    {
        EnsureGeometry();
        var n = _offsets.Length;
        if (n == 0) return 0;
        if (y <= 0) return 0;
        if (y >= TotalHeight) return n - 1;

        var lo = 0;
        var hi = n - 1;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) / 2;
            if (_offsets[mid] <= y) lo = mid;
            else hi = mid - 1;
        }
        return lo;
    }

    /// <summary>宽高比变了（图片解码完、预读拿到真实尺寸）之后调用，下一轮布局重算高度。</summary>
    public void InvalidateGeometry()
    {
        _geometryDirty = true;
        InvalidateMeasure();
    }

    public bool Contains(int index) => _indexOf.ContainsValue(index);

    public void AddView(int index, Control view)
    {
        _indexOf[view] = index;
        Children.Add(view);
    }

    /// <summary>摘掉某一页的控件并返回它，方便调用方回收复用。这里不会 Dispose。</summary>
    public Control? DetachView(int index)
    {
        foreach (var pair in _indexOf)
        {
            if (pair.Value != index) continue;
            _indexOf.Remove(pair.Key);
            Children.Remove(pair.Key);
            return pair.Key;
        }
        return null;
    }

    public void ClearViews()
    {
        _indexOf.Clear();
        Children.Clear();
    }

    /// <summary>加载窗口这类按页查询，可能需要临时把尚未实例化的页拉进来。</summary>
    public int IndexOfView(Control view) => _indexOf.TryGetValue(view, out var i) ? i : -1;

    protected override Size MeasureOverride(Size availableSize)
    {
        EnsureGeometry(availableSize.Width);

        foreach (var child in Children)
        {
            if (_indexOf.TryGetValue(child, out var index))
                child.Measure(new Size(_width, _heights[index]));
            else
                child.Measure(availableSize);
        }

        return new Size(_width, TotalHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Math.Abs(finalSize.Width - _width) > 0.5) EnsureGeometry(finalSize.Width);
        EnsureGeometry();

        foreach (var child in Children)
        {
            if (!_indexOf.TryGetValue(child, out var index)) continue;
            child.Arrange(new Rect(0, _offsets[index], finalSize.Width, _heights[index]));
        }

        return finalSize;
    }

    /// <summary>按宽算好每一页的高度与偏移。宽度取不到时沿用上一次算过的宽度。</summary>
    private void EnsureGeometry(double width = double.NaN)
    {
        var target = width;
        if (double.IsNaN(target) || double.IsInfinity(target) || target <= 0) target = _width;
        if (!_geometryDirty && Math.Abs(target - _width) < 0.5) return;

        _width = target;
        _geometryDirty = false;

        var count = Count;
        if (_heights.Length != count)
        {
            _heights = new double[count];
            _offsets = new double[count];
        }

        var pageWidth = Math.Min(_width, MaxPageWidth);
        double y = 0;
        for (var i = 0; i < count; i++)
        {
            var page = _items![i];
            var aspect = page.Aspect;
            if (!(aspect > MinAspect)) aspect = DefaultAspect;

            var height = (page.IsChapterStart ? HeaderHeight : 0) + pageWidth / aspect;
            _heights[i] = height;
            _offsets[i] = y;
            y += height;
        }
    }
}