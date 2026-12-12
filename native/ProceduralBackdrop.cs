using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace DesktopCanvas;

internal sealed class ProceduralBackdrop : IDisposable
{
    private const int ChunkSize = 768;
    private const int CoarseStep = 64;
    private const int CacheLimit = 128 * 1024 * 1024;
    private readonly record struct Chunk(int Column, int Row, int Step);
    private readonly record struct CachedChunk(Bitmap Image, long Used);
    private readonly Dictionary<Chunk, CachedChunk> cache = [];
    private readonly Queue<Chunk> pending = new();
    private (Rectangle Region, int Step)? wanted;
    private long usage;
    private int cachedBytes;
    private bool rendering;
    private bool disposed;

    internal bool HasPendingDetail => rendering;

    internal void Prepare(Viewport view, Size size, Action redraw)
    {
        Rectangle region = Grid(view, new Rectangle(Point.Empty, size), ChunkSize);
        int step = StepAt(view.Scale);
        if (wanted != (region, step))
        {
            wanted = (region, step);
            pending.Clear();
            Enqueue(region, step, Rectangle.Empty);
            Rectangle visible = region;
            region.Inflate(1, 1);
            Enqueue(region, step, visible);
        }
        if (!rendering && pending.Count != 0)
            _ = RefineAsync(redraw);
    }

    private void Enqueue(Rectangle region, int step, Rectangle skip)
    {
        for (int row = region.Top; row < region.Bottom; row++)
        for (int column = region.Left; column < region.Right; column++)
        {
            Chunk key = new(column, row, step);
            if (!skip.Contains(column, row) && !cache.ContainsKey(key))
                pending.Enqueue(key);
        }
    }

    private async Task RefineAsync(Action redraw)
    {
        rendering = true;
        try
        {
            while (pending.Count != 0 && !disposed)
            {
                Chunk[] batch = new Chunk[Math.Min(8, pending.Count)];
                for (int index = 0; index < batch.Length; index++)
                    batch[index] = pending.Dequeue();
                Bitmap[] images = await Task.Run(() => batch.Select(RenderChunk).ToArray());
                if (disposed)
                {
                    foreach (Bitmap image in images)
                        image.Dispose();
                    return;
                }
                bool visible = false;
                for (int index = 0; index < batch.Length; index++)
                {
                    Chunk key = batch[index];
                    if (!cache.ContainsKey(key))
                        Store(key, images[index]);
                    else
                        images[index].Dispose();
                    if (wanted is { } target && target.Step == key.Step &&
                        target.Region.Contains(key.Column, key.Row))
                        visible = true;
                }
                if (visible)
                    redraw();
            }
        }
        finally { rendering = false; }
    }

    internal void Draw(Graphics graphics, Viewport view, Rectangle clip)
    {
        Rectangle region = Grid(view, clip, ChunkSize);
        int step = StepAt(view.Scale);
        graphics.CompositingMode = CompositingMode.SourceCopy;
        graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
        graphics.PixelOffsetMode = PixelOffsetMode.Half;
        for (int row = region.Top; row < region.Bottom; row++)
        for (int column = region.Left; column < region.Right; column++)
        {
            Chunk key = new(column, row, step);
            if (!cache.ContainsKey(key))
            {
                key = key with { Step = CoarseStep };
                if (!cache.ContainsKey(key))
                    Store(key, RenderChunk(key));
            }
            CachedChunk chunk = cache[key];
            cache[key] = chunk with { Used = ++usage };
            Rectangle destination = view.Project(new Rectangle(column * ChunkSize, row * ChunkSize, ChunkSize, ChunkSize));
            if (destination.Size == chunk.Image.Size)
                graphics.DrawImageUnscaled(chunk.Image, destination.Location);
            else
                graphics.DrawImage(chunk.Image, destination, 0, 0, chunk.Image.Width, chunk.Image.Height, GraphicsUnit.Pixel);
        }
    }

    private static int StepAt(float scale) => scale >= .75f ? 4 : scale >= .4f ? 8 : 16;

    private static Rectangle Grid(Viewport view, Rectangle bounds, int spacing)
    {
        PointF start = view.Unproject(bounds.Location);
        PointF end = view.Unproject(new PointF(bounds.Right, bounds.Bottom));
        return Rectangle.FromLTRB((int)MathF.Floor(start.X / spacing), (int)MathF.Floor(start.Y / spacing),
            (int)MathF.Ceiling(end.X / spacing), (int)MathF.Ceiling(end.Y / spacing));
    }

    private void Store(Chunk key, Bitmap image)
    {
        int bytes = image.Width * image.Height * 4;
        while (cachedBytes + bytes > CacheLimit && cache.Count != 0)
        {
            var oldest = cache.MinBy(entry => entry.Value.Used);
            cache.Remove(oldest.Key);
            cachedBytes -= oldest.Value.Image.Width * oldest.Value.Image.Height * 4;
            oldest.Value.Image.Dispose();
        }
        cachedBytes += bytes;
        cache.Add(key, new(image, ++usage));
    }

    private static Bitmap RenderChunk(Chunk key)
    {
        int[] pixels = SampleChunk(key);
        int size = ChunkSize / key.Step + 2;
        using Bitmap samples = new(size, size, PixelFormat.Format32bppPArgb);
        BitmapData data = samples.LockBits(new Rectangle(0, 0, size, size), ImageLockMode.WriteOnly, samples.PixelFormat);
        try { Marshal.Copy(pixels, 0, data.Scan0, pixels.Length); }
        finally { samples.UnlockBits(data); }
        int resolution = ChunkSize * 4 / key.Step;
        Rectangle bounds = new(0, 0, resolution, resolution);
        Bitmap image = new(resolution, resolution, PixelFormat.Format32bppPArgb);
        using Graphics graphics = Graphics.FromImage(image);
        graphics.CompositingMode = CompositingMode.SourceCopy;
        graphics.InterpolationMode = InterpolationMode.Bilinear;
        graphics.PixelOffsetMode = PixelOffsetMode.Half;
        graphics.DrawImage(samples, bounds, 1, 1, size - 2, size - 2, GraphicsUnit.Pixel);
        if (key.Step != CoarseStep)
        {
            Viewport view = new(-key.Column * resolution, -key.Row * resolution, (float)resolution / ChunkSize);
            DrawStars(graphics, view, bounds);
        }
        return image;
    }

    private static int[] SampleChunk(Chunk key)
    {
        int size = ChunkSize / key.Step + 2;
        int[] pixels = new int[size * size];
        // The extra sample around each edge comes from the same world grid as its neighbour.
        for (int y = 0; y < size; y++)
        for (int x = 0; x < size; x++)
            pixels[y * size + x] = ColorAt(key.Column * ChunkSize + (x - .5f) * key.Step,
                key.Row * ChunkSize + (y - .5f) * key.Step);
        return pixels;
    }

    internal static int ColorAt(float x, float y)
    {
        float warp = 345 * (Noise(x, y, 680, 79) - .5f);
        float blue = Noise(x + warp, y - warp, 550, 43);
        float violet = Noise(x - warp, y + warp, 870, 13);
        float texture = .72f * Noise(x + warp, y, 225, 37) + .28f * Noise(x, y - warp, 95, 8);
        blue = blue * blue * (.4f + .7f * texture);
        violet = violet * violet * (.32f + .8f * texture);
        return Color.FromArgb(5 + (int)(26 * violet), 8 + (int)(18 * blue + 4 * violet),
            17 + (int)(34 * blue + 30 * violet)).ToArgb();
    }

    private static float Noise(float x, float y, int spacing, uint seed)
    {
        x /= spacing;
        y /= spacing;
        int left = (int)MathF.Floor(x);
        int top = (int)MathF.Floor(y);
        float blendX = Smooth(x - left);
        float blendY = Smooth(y - top);
        return float.Lerp(
            float.Lerp(Unit(Hash(left, top, seed)), Unit(Hash(left + 1, top, seed)), blendX),
            float.Lerp(Unit(Hash(left, top + 1, seed)), Unit(Hash(left + 1, top + 1, seed)), blendX), blendY);
    }

    private static float Smooth(float value) => value * value * (3 - 2 * value);
    private static float Unit(uint hash) => (hash >> 8) / 16777216f;

    private static uint Hash(int x, int y, uint seed)
    {
        uint hash = unchecked((uint)x * 0x8da6b343u ^ (uint)y * 0xd8163841u ^ seed);
        hash = unchecked((hash ^ (hash >> 16)) * 0x7feb352du);
        hash = unchecked((hash ^ (hash >> 15)) * 0x846ca68bu);
        return hash ^ (hash >> 16);
    }

    private static void DrawStars(Graphics graphics, Viewport view, Rectangle clip)
    {
        const int spacing = 102;
        clip.Inflate(3, 3);
        Rectangle region = Grid(view, clip, spacing);
        using SolidBrush starlight = new(Color.White);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.CompositingMode = CompositingMode.SourceOver;
        for (int row = region.Top; row < region.Bottom; row++)
        for (int column = region.Left; column < region.Right; column++)
        {
            float brightness = Unit(Hash(column, row, 91));
            if (view.Scale < .5f && brightness < .72f)
                continue;
            float x = view.X + (column + Unit(Hash(column, row, 29))) * spacing * view.Scale;
            float y = view.Y + (row + Unit(Hash(column, row, 54))) * spacing * view.Scale;
            float radius = MathF.Max(.45f, (.45f + brightness) * view.Scale);
            starlight.Color = Color.FromArgb(52 + (int)(100 * brightness), 212, 221, 245);
            graphics.FillEllipse(starlight, x - radius, y - radius, 2 * radius, 2 * radius);
        }
    }

    public void Dispose()
    {
        disposed = true;
        pending.Clear();
        foreach (CachedChunk chunk in cache.Values)
            chunk.Image.Dispose();
        cache.Clear();
    }
}
