using System;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using TKCode.Arc;

namespace Suwayomi.Client.Services;

/// <summary>
/// 把界面上的「操作结果」统一发成窗口右下角的 Arc Toast，替掉原先嵌在页面里的提示条。
/// Toast 由 Arc 自己在窗口的 overlay 层创建容器，不需要在 XAML 里放 ToastHost。
/// </summary>
public static class ToastNotifier
{
    /// <summary>
    /// 阅读界面网页渲染时的专用通道。内嵌网页是独立的原生表面，Arc Toast 画在窗口右下角会被它整块盖住，
    /// 所以由阅读界面把消息转成页面里的提示块；返回 true 表示已经处理，不再走常规 Toast。
    /// </summary>
    public static Func<string, ToastKind, bool>? WebSink { get; set; }

    /// <summary>成功/失败/提示三种语气的结果消息。</summary>
    public static void Show(string? message, ToastKind kind = ToastKind.Info, string? id = null)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        var text = message.Trim();
        if (WebSink?.Invoke(text, kind) == true)
        {
            return;
        }

        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
        {
            return;
        }

        var owner = desktop.MainWindow;
        if (owner is null)
        {
            return;
        }

        // 进行中的消息常驻，等同一个 id 的结果消息把它原位改写；结果消息 4.5 秒后自行消失。
        var duration = kind == ToastKind.Loading ? TimeSpan.Zero : TimeSpan.FromSeconds(4.5);
        PlaceStackCenter(owner);
        Toast.Show(owner, text, kind, null, null, duration, id);
        PlaceStackCenter(owner);
    }

    /// <summary>把 Arc 自动创建的 Toast 栈从右下角挪到窗口下方居中。</summary>
    private static void PlaceStackCenter(Visual owner)
    {
        try
        {
            if (ToastHost.GetStack(owner) is { } stack && stack.Position != ToastStackPosition.BottomCenter)
            {
                stack.Position = ToastStackPosition.BottomCenter;
            }
        }
        catch
        {
            // 栈还没创建时忽略，等 Toast.Show 创建后下一次调用再校正。
        }
    }

    /// <summary>按文案判语气：进行中用 Loading，失败用 Error，其余算成功。</summary>
    public static void ShowStatus(string? message, string? id = null)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        var text = message.Trim();
        var kind = text.Contains("正在", StringComparison.Ordinal)
            ? ToastKind.Loading
            : LooksLikeFailure(text)
                ? ToastKind.Error
                : ToastKind.Success;
        Show(text, kind, id);
    }

    private static bool LooksLikeFailure(string text) =>
        text.Contains("失败", StringComparison.Ordinal) ||
        text.Contains("错误", StringComparison.Ordinal) ||
        text.Contains("异常", StringComparison.Ordinal) ||
        text.Contains("未生效", StringComparison.Ordinal) ||
        text.Contains("无法", StringComparison.Ordinal) ||
        text.Contains("没有完成", StringComparison.Ordinal);
}
