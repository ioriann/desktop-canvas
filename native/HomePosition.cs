using System.Text.Json;

namespace DesktopCanvas;

internal readonly record struct HomePosition(float X, float Y, float Scale)
{
    internal static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DesktopCanvas", "home.json");

    internal static HomePosition? Load(string path)
    {
        try
        {
            HomePosition home = JsonSerializer.Deserialize<HomePosition>(File.ReadAllText(path));
            return float.IsFinite(home.X) && float.IsFinite(home.Y) &&
                home.Scale is >= Viewport.MinimumScale and <= Viewport.MaximumScale
                ? home : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    internal bool Save(string path)
    {
        string temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(temporary, JsonSerializer.Serialize(this));
            File.Move(temporary, path, overwrite: true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}
