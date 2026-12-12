using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace DesktopCanvas;

internal sealed class SpaceBackdrop(WallpaperMode mode) : IDisposable
{
    private readonly record struct Star(float X, float Y, float Radius, int Opacity, Color Color, double Phase);

    private const int AccentCount = 32;
    private static readonly Star[] stars = CreateStars();
    private readonly SolidBrush brush = new(Color.White);

    internal bool IsAnimated => mode is WallpaperMode.SpaceTwinkle or WallpaperMode.SpaceDrift;

    internal static Bitmap CreateNebula()
    {
        const int width = 256;
        const int height = 144;
        Bitmap image = new(width, height, PixelFormat.Format32bppPArgb);
        for (int y = 0; y < height; y++)
        {
            double v = Math.Tau * y / height;
            for (int x = 0; x < width; x++)
            {
                double u = Math.Tau * x / width;
                // Integer harmonics make the clouds periodic in both directions.
                double warp = .53 * Math.Sin(u + v) + .25 * Math.Sin(2 * u - v);
                double band = .5 + .5 * Math.Cos(u - v + warp);
                double dust = .56 + .22 * Math.Sin(2 * u + v) + .14 * Math.Cos(3 * v - u)
                    + .08 * Math.Sin(5 * u - 3 * v);
                double violet = band * band * dust;
                double blue = (.5 + .5 * Math.Cos(2 * u + v + warp + 1.8)) * (.4 + .6 * dust);
                image.SetPixel(x, y, Color.FromArgb(
                    5 + (int)(22 * violet), 8 + (int)(9 * violet + 13 * blue),
                    18 + (int)(30 * violet + 22 * blue)));
            }
        }
        return image;
    }

    private static Star[] CreateStars()
    {
        Random random = new(3938);
        Star[] result = new Star[132];
        for (int i = 0; i < result.Length; i++)
        {
            bool accent = i < AccentCount;
            result[i] = new(random.NextSingle(), random.NextSingle(),
                (accent ? .85f : .4f) + random.NextSingle() * (accent ? .75f : .45f),
                random.Next(accent ? 105 : 42, accent ? 185 : 115),
                i % 4 == 0 ? Color.FromArgb(225, 209, 246) : Color.FromArgb(206, 221, 251),
                random.NextDouble() * Math.Tau);
        }
        return result;
    }

    internal void DrawBaseStars(Graphics graphics, Size tile)
    {
        int first = mode == WallpaperMode.SpaceTwinkle ? AccentCount : 0;
        if (mode != WallpaperMode.SpaceDrift)
            DrawStars(graphics, Viewport.Home, new Rectangle(Point.Empty, tile), tile, first, stars.Length, 0, false, 0);
    }

    internal void DrawStars(Graphics graphics, Viewport view, Rectangle bounds, Size tile, double seconds)
    {
        if (mode == WallpaperMode.SpaceTwinkle)
            DrawStars(graphics, view, bounds, tile, 0, AccentCount, seconds, true, 0);
        else if (mode == WallpaperMode.SpaceDrift)
            DrawStars(graphics, view, bounds, tile, 0, stars.Length, seconds, false, seconds);
    }

    private void DrawStars(Graphics graphics, Viewport view, Rectangle bounds, Size tile,
        int first, int end, double seconds, bool twinkle, double drift)
    {
        // Visit neighbouring tiles for stars whose discs cross a tile boundary.
        PointF start = view.Unproject(bounds.Location);
        PointF last = view.Unproject(new PointF(bounds.Right, bounds.Bottom));
        int left = (int)MathF.Floor((start.X - 2) / tile.Width);
        int top = (int)MathF.Floor((start.Y - 2) / tile.Height);
        int right = (int)MathF.Ceiling((last.X + 2) / tile.Width);
        int bottom = (int)MathF.Ceiling((last.Y + 2) / tile.Height);
        graphics.CompositingMode = CompositingMode.SourceOver;
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        for (int i = first; i < end; i++)
        {
            Star star = stars[i];
            double x = star.X + drift * (i < AccentCount ? .0032 : .0014);
            double y = star.Y + drift * (i < AccentCount ? .0012 : .0006);
            float worldX = (float)(x - Math.Floor(x)) * tile.Width;
            float worldY = (float)(y - Math.Floor(y)) * tile.Height;
            float radius = star.Radius * view.Scale;
            int opacity = twinkle
                ? star.Opacity + (int)(36 * Math.Sin(seconds * (.9 + .05 * (i % 7)) + star.Phase))
                : star.Opacity;
            brush.Color = Color.FromArgb(opacity, star.Color);
            for (int row = top; row < bottom; row++)
            for (int column = left; column < right; column++)
            {
                float screenX = view.X + (worldX + column * tile.Width) * view.Scale;
                float screenY = view.Y + (worldY + row * tile.Height) * view.Scale;
                if (screenX + radius >= bounds.Left && screenX - radius < bounds.Right &&
                    screenY + radius >= bounds.Top && screenY - radius < bounds.Bottom)
                    graphics.FillEllipse(brush, screenX - radius, screenY - radius, 2 * radius, 2 * radius);
            }
        }
    }

    public void Dispose() => brush.Dispose();
}
