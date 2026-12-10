using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace DesktopCanvas;

internal sealed class CanvasBackdrop : IDisposable
{
    private readonly Bitmap tile;

    internal static CanvasBackdrop? Load(Size size)
    {
        string path = Native.WallpaperPath();
        try
        {
            if (File.Exists(path))
            {
                using Image image = Image.FromFile(path);
                return new CanvasBackdrop(image, size);
            }
        }
        catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException)
        {
            // Use the configured desktop color if no still image can be decoded.
        }
        return null;
    }

    internal CanvasBackdrop(Image source, Size home)
    {
        // Fit the wallpaper once into the same world rectangle used at 100%.
        tile = new Bitmap(home.Width, home.Height, PixelFormat.Format32bppPArgb);
        using Graphics graphics = Graphics.FromImage(tile);
        float fit = Math.Max((float)home.Width / source.Width, (float)home.Height / source.Height);
        float width = source.Width * fit;
        float height = source.Height * fit;
        graphics.Clear(SystemColors.Desktop);
        graphics.InterpolationMode = InterpolationMode.HighQualityBilinear;
        graphics.DrawImage(source, (home.Width - width) / 2, (home.Height - height) / 2, width, height);
    }

    internal void Draw(Graphics graphics, Viewport view, Rectangle bounds)
    {
        // Fill only the visible tiles. The same rounded boundaries are used for
        // adjacent tiles and live windows, even when the camera is between pixels.
        PointF topLeft = view.Unproject(bounds.Location);
        PointF bottomRight = view.Unproject(new Point(bounds.Right, bounds.Bottom));
        int firstColumn = (int)MathF.Floor(topLeft.X / tile.Width);
        int firstRow = (int)MathF.Floor(topLeft.Y / tile.Height);
        int endColumn = (int)MathF.Ceiling(bottomRight.X / tile.Width);
        int endRow = (int)MathF.Ceiling(bottomRight.Y / tile.Height);

        graphics.CompositingMode = CompositingMode.SourceCopy;
        graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
        graphics.PixelOffsetMode = PixelOffsetMode.Half;
        for (int row = firstRow; row < endRow; row++)
        for (int column = firstColumn; column < endColumn; column++)
        {
            Rectangle destination = view.Project(new Rectangle(
                column * tile.Width, row * tile.Height, tile.Width, tile.Height));
            if (view.Scale == 1)
                graphics.DrawImageUnscaled(tile, destination.Location);
            else
                graphics.DrawImage(tile, destination, 0, 0, tile.Width, tile.Height, GraphicsUnit.Pixel);
        }
    }

    public void Dispose() => tile.Dispose();
}
