using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace DesktopCanvas;

internal static class StatusSurface
{
    internal static bool Present(nint window, Point location, Size size, Action<Graphics> draw)
    {
        nint dc = CreateCompatibleDC(0);
        if (dc == 0)
            return false;
        try
        {
            BitmapHeader header = new()
            {
                HeaderSize = 40, Width = size.Width, Height = -size.Height, Planes = 1, BitsPerPixel = 32,
            };
            nint dib = CreateDIBSection(dc, in header, 0, out nint pixels, 0, 0);
            if (dib == 0)
                return false;
            nint previous = SelectObject(dc, dib);
            try
            {
                using Bitmap bitmap = new(size.Width, size.Height, size.Width * 4, PixelFormat.Format32bppPArgb, pixels);
                using (Graphics graphics = Graphics.FromImage(bitmap))
                {
                    graphics.Clear(Color.Transparent);
                    draw(graphics);
                }
                Point source = Point.Empty;
                BlendFunction blend = new() { SourceAlpha = 255, AlphaFormat = 1 };
                return UpdateLayeredWindow(window, 0, in location, in size, dc, in source, 0, in blend, 2);
            }
            finally
            {
                SelectObject(dc, previous);
                DeleteObject(dib);
            }
        }
        finally
        {
            DeleteDC(dc);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapHeader
    {
        internal int HeaderSize, Width, Height;
        internal ushort Planes, BitsPerPixel;
        internal int Compression, ImageSize, XPels, YPels, ColorsUsed, ColorsImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BlendFunction
    {
        internal byte Operation, Flags, SourceAlpha, AlphaFormat;
    }

    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint dc, nint handle);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint handle);
    [DllImport("gdi32.dll")]
    private static extern nint CreateDIBSection(nint dc, in BitmapHeader header, uint usage, out nint pixels,
        nint section, uint offset);
    [DllImport("user32.dll")]
    private static extern bool UpdateLayeredWindow(nint window, nint destination, in Point location, in Size size,
        nint source, in Point origin, uint colorKey, in BlendFunction blend, uint flags);
}
