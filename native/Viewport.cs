namespace DesktopCanvas;

internal readonly record struct Viewport(float X, float Y, float Scale)
{
    internal const float MinimumScale = .25f;
    internal const float MaximumScale = 2f;
    internal static Viewport Home => new(0, 0, 1);

    internal Viewport Pan(float dx, float dy) => this with { X = X + dx, Y = Y + dy };

    internal Viewport Zoom(Point anchor, float factor, float minimumScale = MinimumScale)
    {
        float scale = Math.Clamp(Scale * factor, minimumScale, MaximumScale);
        float ratio = scale / Scale;
        return new(anchor.X + (X - anchor.X) * ratio, anchor.Y + (Y - anchor.Y) * ratio, scale);
    }

    internal Rectangle Project(Rectangle world) => Rectangle.FromLTRB(
        (int)MathF.Round(X + world.Left * Scale), (int)MathF.Round(Y + world.Top * Scale),
        (int)MathF.Round(X + world.Right * Scale), (int)MathF.Round(Y + world.Bottom * Scale));

    internal PointF Unproject(PointF screen) => new((screen.X - X) / Scale, (screen.Y - Y) / Scale);

    internal RectangleF VisibleWorld(Size screen)
    {
        PointF origin = Unproject(PointF.Empty);
        return new(origin, new SizeF(screen.Width / Scale, screen.Height / Scale));
    }

    internal RectangleF Project(RectangleF world) =>
        new(X + world.X * Scale, Y + world.Y * Scale, world.Width * Scale, world.Height * Scale);

    internal static Point MapPoint(Point point, Rectangle from, Rectangle to) => new(
        to.Left + (int)((long)(point.X - from.Left) * to.Width / from.Width),
        to.Top + (int)((long)(point.Y - from.Top) * to.Height / from.Height));

    internal static Rectangle MapCrop(Rectangle crop, Rectangle from, Size source)
    {
        Rectangle to = new(Point.Empty, source);
        Point first = MapPoint(crop.Location, from, to);
        Point last = MapPoint(new(crop.Right, crop.Bottom), from, to);
        return Rectangle.FromLTRB(first.X, first.Y,
            Math.Clamp(last.X, first.X + 1, source.Width), Math.Clamp(last.Y, first.Y + 1, source.Height));
    }
}
