using System;
using System.IO;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using SkiaSharp;

namespace Suwayomi.Client.Services;

/// <summary>
/// 截图翻译的取样源。两条路径分开，各有各的理由：
///
/// 1. 原生渲染（图片、文字、遮罩）走 <see cref="RenderTargetBitmap"/>：纯托管，跨平台、
///    免屏幕录制权限、不受窗口遮挡影响，画出来就是可控的分辨率。
///
/// 2. 网页渲染时的内嵌 WebView2 是独立原生表面，不在 Avalonia 的渲染树里，
///    <see cref="RenderTargetBitmap"/> 只能画出一块空白。所以这条路读屏幕像素，
///    和最早的做法一致：Windows 走 GDI 的 BitBlt + GetDIBits；其它平台不实现，
///    由调用方提示「不支持网页截图」。
///
/// 所有失败都返回 null，绝不往外抛：早先这里 macOS 上也去打 user32/gdi32，
/// 按一下按钮就 DllNotFoundException 把主线程 abort 掉。现在每个 P/Invoke 入口都
/// 用平台判断挡住，非 Windows 根本不会走到那段代码。
/// </summary>
public static class ScreenShot
{
    /// <summary>
    /// 把 <paramref name="visual"/> 这一块（DIP 尺寸 <paramref name="size"/>）渲染成 PNG。
    ///
    /// 位图按 <paramref name="scale"/> 建物理像素，DPI 也设成同倍率，绘制时坐标仍是 DIP、
    /// 栅格化时按倍率放大，OCR 看到的字号和屏幕上一致（不会先画小再拉糊）。
    /// </summary>
    public static byte[]? Capture(Visual visual, Size size, double scale)
    {
        if (size.Width <= 0 || size.Height <= 0 || visual is not { IsVisible: true })
        {
            return null;
        }

        if (scale <= 0 || double.IsNaN(scale) || double.IsInfinity(scale))
        {
            scale = 1;
        }

        var pixelSize = new PixelSize(
            Math.Max(1, (int)Math.Round(size.Width * scale)),
            Math.Max(1, (int)Math.Round(size.Height * scale)));

        try
        {
            using var bitmap = new RenderTargetBitmap(pixelSize, new Vector(96 * scale, 96 * scale));

            // 必须用 RenderTargetBitmap.Render 走整棵渲染树。早先试过在
            // CreateDrawingContext 里自己调用 visual.Render(context)：那只会画控件自身
            // 那一层（UserControl 自身没有内容），子控件里的图片、文字全是空白，
            // 实测出来一张 2880x1800 的纯白图。
            bitmap.Render(visual);

            using var stream = new MemoryStream();
            bitmap.Save(stream);
            stream.Position = 0;

            // 渲染树里透明的地方 PNG 里是 0 alpha，OCR 会当成白字黑底读不出来：
            // 解出来先垫一层不透明白底，再压上画面。
            using var decoded = SKBitmap.Decode(stream);
            if (decoded is null)
            {
                return null;
            }

            var info = new SKImageInfo(decoded.Width, decoded.Height, SKColorType.Bgra8888, SKAlphaType.Opaque);
            using var flat = new SKBitmap(info);
            using (var canvas = new SKCanvas(flat))
            {
                canvas.Clear(SKColors.White);
                canvas.DrawBitmap(decoded, 0, 0);
            }

            return Encode(flat);
        }
        catch (Exception)
        {
            // 视觉树正在重建、后端异常：按「截不到」处理。
            return null;
        }
    }

    /// <summary>网页模式截图是否可用：只支持 Windows 上的 WebView2 抓屏。</summary>
    public static bool IsScreenCaptureSupported => OperatingSystem.IsWindows();

    /// <summary>
    /// 从屏幕上抓一块矩形（物理像素），返回 PNG。失败返回 null。
    ///
    /// 网页渲染模式专用：WebView2 的原生表面只能这样取像素。
    /// 只实现 Windows；其它平台（macOS 的 WKWebView、Linux 的 WPE）没有对应实现，
    /// 直接返回 null，调用方提示「不支持」。
    /// </summary>
    public static byte[]? CaptureScreen(PixelRect rect)
    {
        if (!OperatingSystem.IsWindows() || rect.Width <= 0 || rect.Height <= 0)
        {
            return null;
        }

        return CaptureScreenWindows(rect);
    }

    /// <summary>Windows：GDI 抓屏（CAPTUREBLT 让 WebView2 这类合成表面也能抓到）。</summary>
    private static byte[]? CaptureScreenWindows(PixelRect rect)
    {
        var width = rect.Width;
        var height = rect.Height;

        var screen = GetDC(IntPtr.Zero);
        if (screen == IntPtr.Zero)
        {
            return null;
        }

        var memory = CreateCompatibleDC(screen);
        var bitmap = CreateCompatibleBitmap(screen, width, height);
        if (memory == IntPtr.Zero || bitmap == IntPtr.Zero)
        {
            if (bitmap != IntPtr.Zero)
            {
                DeleteObject(bitmap);
            }

            if (memory != IntPtr.Zero)
            {
                DeleteDC(memory);
            }

            ReleaseDC(IntPtr.Zero, screen);
            return null;
        }

        var previous = SelectObject(memory, bitmap);
        try
        {
            if (!BitBlt(memory, 0, 0, width, height, screen, rect.X, rect.Y, SrcCopy | CaptureBlt))
            {
                return null;
            }

            var header = new BitmapInfoHeader
            {
                Size = Marshal.SizeOf<BitmapInfoHeader>(),
                Width = width,
                Height = -height, // 负高度＝自上而下，和 Skia 的行序一致
                Planes = 1,
                BitCount = 32,
                Compression = 0,
                ImageSize = width * height * 4
            };

            var bytes = new byte[width * height * 4];
            var pinned = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            try
            {
                if (GetDIBits(memory, bitmap, 0, (uint)height, pinned.AddrOfPinnedObject(), ref header, DibRgbColors) == 0)
                {
                    return null;
                }
            }
            finally
            {
                pinned.Free();
            }

            // 屏幕抓取不保证 alpha 有效，统一按不透明处理，否则编码出来是透明的。
            for (var i = 3; i < bytes.Length; i += 4)
            {
                bytes[i] = 0xFF;
            }

            var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque);
            using var frame = new SKBitmap(info);
            Marshal.Copy(bytes, 0, frame.GetPixels(), bytes.Length);
            return Encode(frame);
        }
        finally
        {
            SelectObject(memory, previous);
            DeleteObject(bitmap);
            DeleteDC(memory);
            ReleaseDC(IntPtr.Zero, screen);
        }
    }

    private static byte[]? Encode(SKBitmap bitmap)
    {
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 92);
        return data?.ToArray();
    }

    private const int SrcCopy = 0x00CC0020;
    private const int CaptureBlt = 0x40000000;
    private const uint DibRgbColors = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public int Size;
        public int Width;
        public int Height;
        public short Planes;
        public short BitCount;
        public int Compression;
        public int ImageSize;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public int ColorsUsed;
        public int ColorsImportant;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr dc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr dc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int width, int height);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr obj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr dc);

    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(IntPtr dest, int x, int y, int width, int height, IntPtr source, int sourceX, int sourceY, int rop);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(IntPtr dc, IntPtr bitmap, uint start, uint lines, IntPtr bits, ref BitmapInfoHeader header, uint usage);
}