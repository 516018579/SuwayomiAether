using System;
using Avalonia;
using CommunityToolkit.Mvvm.ComponentModel;
using Suwayomi.Client.Services.Ai;

namespace Suwayomi.Client.ViewModels;

/// <summary>
/// 定格画面上的一块截图遮罩：矩形就是框选的位置，块坐标在这块矩形里归一化，
/// 因此直接复用页面遮罩控件就能画出气泡。
///
/// 每框一次就多一块，各自常驻在画面上，只有右键「删除这块遮罩」或者
/// 「关闭截图翻译」才会消失 —— 和普通翻译的遮罩一样不会自己跑掉。
/// </summary>
public partial class ShotOverlay : ObservableObject
{
    public ShotOverlay(int id, double left, double top, double width, double height)
    {
        Id = id;
        _left = left;
        _top = top;
        _width = width;
        _height = height;
        ContentTop = top;
        _isBusy = true;
    }

    /// <summary>这一块的稳定编号。网页路径要拿它当键，增删别人时不至于错位。</summary>
    public int Id { get; }

    /// <summary>
    /// 这一块属于条带里的哪一页。>= 0 时矩形用「页面内归一化坐标」，气泡由网页自己画、
    /// 跟着网页滚动；-1 表示原生条带的屏幕坐标，由宿主按滚动偏移重算落点。
    /// </summary>
    public int PageIndex { get; init; } = -1;

    /// <summary>
    /// 网页路径专用：这一块在「那一页」里的归一化矩形（0..1）。
    /// 网页那边的气泡要按页面坐标摆放，才能跟着网页一起滚。
    /// </summary>
    public Rect? PageRect { get; set; }

    /// <summary>
    /// 框选时裁下来的那一块原始像素。右键「重新翻译」选了别的语种时要拿它重跑 OCR：
    /// 换语种意味着换识别模型，光把已有原文再翻一遍是没用的（原文本来就是错的）。
    /// </summary>
    public byte[]? Image { get; set; }

    /// <summary>这一块当前译文用的 OCR 模型语言标记（zh / ko），换了语种重译时要对比它。</summary>
    public string OcrTag { get; set; } = string.Empty;

    [ObservableProperty]
    private double _left;

    [ObservableProperty]
    private double _top;

    [ObservableProperty]
    private double _width;

    [ObservableProperty]
    private double _height;

    /// <summary>
    /// 画布里的落点。列表的每一项都摆在原点，靠这个边距把矩形挪到框选的位置：
    /// 比给列表容器挂附加属性稳妥，也不依赖列表模板的容器类型。
    /// </summary>
    public Thickness Offset => new(Left, Top, 0, 0);

    partial void OnLeftChanged(double value) => OnPropertyChanged(nameof(Offset));

    partial void OnTopChanged(double value) => OnPropertyChanged(nameof(Offset));

    /// <summary>
    /// 这一块在「内容坐标系」里的纵向位置：框选时滚轮的偏移加进 Top 得到它。
    ///
    /// 遮罩必须跟着内容走，而不是钉在屏幕上：读者往下滚一屏，原本框住的那句台词
    /// 也往上走一屏，译文得跟过去，否则它就和上下文脱节了。滚动时
    /// <see cref="ApplyScrollOffset"/> 把 Top 重算成「内容位置 − 当前偏移」，
    /// 这样往返回滚也能精确回到原位，不会越滚越偏。
    /// </summary>
    public double ContentTop { get; set; }

    /// <summary>按当前滚动偏移重新算出屏幕上的 Top。<paramref name="offset"/> 为内容顶部到视口顶部的距离。</summary>
    public void ApplyScrollOffset(double offset)
    {
        var top = ContentTop - offset;
        if (Math.Abs(top - Top) > 0.01)
        {
            Top = top;
        }
    }

    /// <summary>识别/翻译中：这块矩形里盖一层忙碌框。</summary>
    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private PageTranslation? _translation;

    /// <summary>已经拿到译文：这时才显示气泡，之前只显示忙碌框。</summary>
    public bool HasTranslation => Translation is { IsEmpty: false };

    partial void OnTranslationChanged(PageTranslation? value)
    {
        OnPropertyChanged(nameof(HasTranslation));
    }

    /// <summary>这一块的所有译文，供右键「复制译文」。</summary>
    public string CopyableText() => Translation is not { } translation
        ? string.Empty
        : string.Join(
            Environment.NewLine,
            translation.Blocks
                .Select(block => block.Translated)
                .Where(text => !string.IsNullOrWhiteSpace(text)));
}
