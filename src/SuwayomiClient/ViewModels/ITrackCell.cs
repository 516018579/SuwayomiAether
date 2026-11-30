using System.ComponentModel;
using Avalonia.Media.Imaging;

namespace Suwayomi.Client.ViewModels;

/// <summary>
/// 页面轨道所需的最小契约：一个在页面加载期间可能仍为 null 的位图，
/// 以及该页是否已缓存在本机。由 <see cref="ReaderPage"/>（翻页模式）
/// 与 <see cref="StripPage"/>（无缝条漫流）共同实现。
/// </summary>
public interface ITrackCell : INotifyPropertyChanged
{
    Bitmap? Image { get; }

    /// <summary>图像已缓存（内存或磁盘）时为 true，即使位图对象已被释放。</summary>
    bool IsCached { get; }
}
