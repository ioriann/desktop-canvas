namespace DesktopCanvas;

internal static class CanvasLayout
{
    internal static Rectangle WorldBounds(Size screen, IEnumerable<Rectangle> windows)
    {
        Rectangle bounds = new(Point.Empty, screen);
        foreach (Rectangle window in windows)
            bounds = Rectangle.Union(bounds, window);
        bounds.Inflate(screen.Width / 2, screen.Height / 2);
        int width = (int)Math.Ceiling(screen.Width / Viewport.MinimumScale);
        int height = (int)Math.Ceiling(screen.Height / Viewport.MinimumScale);
        Rectangle minimum = new((screen.Width - width) / 2, (screen.Height - height) / 2, width, height);
        return Rectangle.Union(bounds, minimum);
    }

    internal static Viewport CenterOn(PointF point, Size screen, float scale) =>
        new(screen.Width / 2f - point.X * scale, screen.Height / 2f - point.Y * scale, scale);

    internal static Viewport FitSelection(RectangleF selection, Size screen, float minimumScale, float maximumScale)
    {
        float scale = Math.Clamp(Math.Min(screen.Width / selection.Width, screen.Height / selection.Height),
            minimumScale, maximumScale);
        return CenterOn(new PointF(selection.Left + selection.Width / 2, selection.Top + selection.Height / 2),
            screen, scale);
    }

    internal static Viewport KeepVisibleIn(Viewport view, Size screen, Rectangle world) => view with
    {
        X = ClampOffset(view.X, screen.Width - world.Right * view.Scale, -world.Left * view.Scale),
        Y = ClampOffset(view.Y, screen.Height - world.Bottom * view.Scale, -world.Top * view.Scale),
    };

    private static float ClampOffset(float offset, float minimum, float maximum) =>
        Math.Clamp(offset, Math.Min(minimum, maximum), maximum);

    internal static Viewport Fit(RectangleF world, Rectangle destination)
    {
        float scale = Math.Min((float)destination.Width / world.Width, (float)destination.Height / world.Height);
        return new(destination.Left + (destination.Width - world.Width * scale) / 2 - world.Left * scale,
            destination.Top + (destination.Height - world.Height * scale) / 2 - world.Top * scale, scale);
    }
}
