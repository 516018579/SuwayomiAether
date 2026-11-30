using System;
using System.IO;
using System.Runtime.InteropServices;
using SkiaSharp;

namespace Suwayomi.Client.Services;

/// <summary>
/// 截取窗口客户区里的一块矩形，返回 PNG 字节。
///
/// 为什么读屏幕像素而不是把可视化树渲染到 RenderTargetBitmap：条漫切到网页渲染时，
/// 内嵌的 WebView2 是一块独立的原生表面，渲染树里没有它的像素；而截图翻译要的正是
/// 「用户此刻看到的那一块画面」，屏幕像素两边都包含。
/// 坐标按客户区 DIP 传入，像素尺寸按窗口缩放系数换算；进程是 PerMonitorV2，
/// 客户区原点、物理像素都直接对应，不需要再做 DPI 换算。
/// </summary>
public static class ScreenShot
{
    private const int SrcCopy = 0x00CC0020;
    private const int CaptureBlt = 0x40000000;
    private const uint DibRgbColors = 0;

    /// <summary>
    /// 从窗口客户区的 (xDIP, yDIP) 起截取 wDIP×hDIP 一块，返回 PNG 字节；失败返回 null。
    /// </summary>
    public static byte[]? Capture(IntPtr window, double scale, int xDip, int yDip, int wDip, int hDip)
    {
        if (window == IntPtr.Zero || wDip <= 0 || hDip <= 0)
        {
            return null;
        }

        if (scale <= 0 || double.IsNaN(scale))
        {
            scale = 1;
        }

        var origin = new Point32();
        if (!ClientToScreen(window, ref origin))
        {
            return null;
        }

        var x = origin.X + (int)Math.Round(xDip * scale);
        var y = origin.Y + (int)Math.Round(yDip * scale);
        var width = Math.Max(1, (int)Math.Round(wDip * scale));
        var height = Math.Max(1, (int)Math.Round(hDip * scale));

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
            if (!BitBlt(memory, 0, 0, width, height, screen, x, y, SrcCopy | CaptureBlt))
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

            var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque);
            using var frame = new SKBitmap(info);
            Marshal.Copy(bytes, 0, frame.GetPixels(), bytes.Length);
            using var image = SKImage.FromBitmap(frame);
            using var data = image.Encode(SKEncodedImageFormat.Png, 92);
            return data?.ToArray();
        }
        finally
        {
            SelectObject(memory, previous);
            DeleteObject(bitmap);
            DeleteDC(memory);
            ReleaseDC(IntPtr.Zero, screen);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point32
    {
        public int X;
        public int Y;
    }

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

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ClientToScreen(IntPtr hWnd, ref Point32 point);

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
