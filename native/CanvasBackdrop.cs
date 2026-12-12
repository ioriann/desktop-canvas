using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace DesktopCanvas;

internal enum WallpaperMode { System, SpaceStatic, SpaceTwinkle, SpaceDrift, SpaceProcedural, WebDemo }

internal sealed class CanvasBackdrop : IDisposable
{
    private readonly Bitmap? tile;
    private readonly SpaceBackdrop? space;
    private readonly ProceduralBackdrop? procedural;

    internal bool IsAnimated => space?.IsAnimated == true;

    internal static CanvasBackdrop? Load(Size size, WallpaperMode mode = WallpaperMode.System)
    {
        if (mode is WallpaperMode.SpaceProcedural or WallpaperMode.WebDemo)
            return new CanvasBackdrop(new ProceduralBackdrop());

        if (mode != WallpaperMode.System)
        {
            using Bitmap nebula = SpaceBackdrop.CreateNebula();
            return new CanvasBackdrop(nebula, size, new SpaceBackdrop(mode));
        }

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

    private CanvasBackdrop(ProceduralBackdrop procedural) => this.procedural = procedural;

    internal void Prepare(Viewport view, Size size, Action redraw) => procedural?.Prepare(view, size, redraw);

    internal bool HasPendingDetail => procedural?.HasPendingDetail == true;

    internal CanvasBackdrop(Image source, Size home, SpaceBackdrop? space = null)
    {
        this.space = space;
        // Fit the wallpaper once into the same world rectangle used at 100%.
        tile = new Bitmap(home.Width, home.Height, PixelFormat.Format32bppPArgb);
        using Graphics graphics = Graphics.FromImage(tile);
        graphics.InterpolationMode = InterpolationMode.HighQualityBilinear;
        if (space is not null)
        {
            using ImageAttributes attributes = new();
            attributes.SetWrapMode(WrapMode.Tile);
            graphics.DrawImage(source, new Rectangle(Point.Empty, home),
                0, 0, source.Width, source.Height, GraphicsUnit.Pixel, attributes);
            space.DrawBaseStars(graphics, home);
            return;
        }
        float fit = Math.Max((float)home.Width / source.Width, (float)home.Height / source.Height);
        float width = source.Width * fit;
        float height = source.Height * fit;
        graphics.Clear(SystemColors.Desktop);
        graphics.DrawImage(source, (home.Width - width) / 2, (home.Height - height) / 2, width, height);
    }

    internal void Draw(Graphics graphics, Viewport view, Rectangle bounds, double seconds = 0)
    {
        if (procedural is not null)
        {
            procedural.Draw(graphics, view, bounds);
            return;
        }

        Bitmap tile = this.tile!;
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

        space?.DrawStars(graphics, view, bounds, tile.Size, seconds);
    }

    public void Dispose()
    {
        space?.Dispose();
        procedural?.Dispose();
        tile?.Dispose();
    }
}
