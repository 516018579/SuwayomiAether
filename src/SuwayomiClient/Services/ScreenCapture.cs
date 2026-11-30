using System;
using System.IO;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using SkiaSharp;

namespace Suwayomi.Client.Services;

/// <summary>
/// 从屏幕 DC 上抓一块矩形区域的像素。
/// WebView2 是独立原生表面，Avalonia 的 RenderTargetBitmap 只能渲染自己的可视化树，
/// 抓不到网页内容；章节浮层要把网页收起来，就得先把这一屏网页拍下来当垫底。
/// </summary>
public static class ScreenCapture
{
    private const uint SrcCopy = 0x00CC0020;
    private const uint CaptureBlt = 0x40000000;

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint Size;
        public int Width;
        public int Height;
        public ushort Planes;
        public ushort BitCount;
        public uint Compression;
        public uint SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public uint ClrUsed;
        public uint ClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public BitmapInfoHeader Header;
        public uint Colors;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hDc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr hDc, int width, int height);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hDc, IntPtr hObject);

    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(IntPtr dstDc, int x, int y, int width, int height, IntPtr srcDc, int srcX, int srcY, uint rop);

    [DllImport("gdi32.dll")]
    private static extern bool StretchBlt(IntPtr dstDc, int dx, int dy, int width, int height, IntPtr srcDc, int sx, int sy, int srcWidth, int srcHeight, uint rop);

    [DllImport("gdi32.dll")]
    private static extern int SetStretchBltMode(IntPtr hDc, int mode);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(IntPtr hDc, IntPtr hBitmap, uint start, uint lines, byte[] bits, ref BitmapInfo info, uint usage);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hDc);

    /// <summary>
    /// 抓取屏幕像素矩形（尺寸按物理像素算）。失败返回 null，调用方保持原样即可。
    /// <paramref name="scale"/> 小于 1 时直接在 GDI 里缩小拷贝：垫底图只用来显示「压暗的网页」，
    /// 不需要原始分辨率，缩一半就能省掉四分之三的拷贝与编码开销。
    /// </summary>
    public static Bitmap? Capture(PixelRect rect, double scale = 1.0)
    {
        if (!OperatingSystem.IsWindows() || rect.Width <= 0 || rect.Height <= 0)
        {
            return null;
        }

        var targetWidth = Math.Max(1, (int)Math.Round(rect.Width * scale));
        var targetHeight = Math.Max(1, (int)Math.Round(rect.Height * scale));

        var screenDc = GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero)
        {
            return null;
        }

        var memDc = CreateCompatibleDC(screenDc);
        var bitmap = CreateCompatibleBitmap(screenDc, targetWidth, targetHeight);
        if (memDc == IntPtr.Zero || bitmap == IntPtr.Zero)
        {
            if (bitmap != IntPtr.Zero)
            {
                DeleteObject(bitmap);
            }

            if (memDc != IntPtr.Zero)
            {
                DeleteDC(memDc);
            }

            ReleaseDC(IntPtr.Zero, screenDc);
            return null;
        }

        var previous = SelectObject(memDc, bitmap);
        try
        {
            // CAPTUREBLT 让半透明/合成出来的表面（WebView2 就是）也能被抓到。
            bool copied;
            if (targetWidth == rect.Width && targetHeight == rect.Height)
            {
                copied = BitBlt(memDc, 0, 0, rect.Width, rect.Height, screenDc, rect.X, rect.Y, SrcCopy | CaptureBlt);
            }
            else
            {
                // COLORONCOLOR 是最近的快速缩做法，反正之后还要压暗、且内容会被浮层盖住。
                SetStretchBltMode(memDc, 3);
                copied = StretchBlt(memDc, 0, 0, targetWidth, targetHeight, screenDc, rect.X, rect.Y, rect.Width, rect.Height, SrcCopy | CaptureBlt);
            }

            if (!copied)
            {
                return null;
            }

            var info = new BitmapInfo
            {
                Header = new BitmapInfoHeader
                {
                    Size = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                    Width = targetWidth,
                    Height = -targetHeight, // 负值 = 自上而下，省一次翻转
                    Planes = 1,
                    BitCount = 32,
                    Compression = 0,
                },
            };

            var pixels = new byte[targetWidth * targetHeight * 4];
            if (GetDIBits(memDc, bitmap, 0, (uint)targetHeight, pixels, ref info, 0) == 0)
            {
                return null;
            }

            // 屏幕抓取不保证 alpha 有效，统一按不透明处理，否则编码出来是透明的。
            for (var i = 3; i < pixels.Length; i += 4)
            {
                pixels[i] = 0xFF;
            }

            using var skBitmap = new SKBitmap(new SKImageInfo(targetWidth, targetHeight, SKColorType.Bgra8888, SKAlphaType.Opaque));
            Marshal.Copy(pixels, 0, skBitmap.GetPixels(), pixels.Length);
            using var image = SKImage.FromBitmap(skBitmap);
            using var data = image.Encode(SKEncodedImageFormat.Jpeg, 86);
            using var stream = new MemoryStream(data.ToArray());
            return new Bitmap(stream);
        }
        finally
        {
            SelectObject(memDc, previous);
            DeleteObject(bitmap);
            DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }
}