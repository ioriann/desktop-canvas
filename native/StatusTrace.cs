using System.Diagnostics;
using System.Globalization;

namespace DesktopCanvas;

internal sealed class StatusTrace : IDisposable
{
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly StreamWriter writer;
    private bool failed;

    internal static StatusTrace? Start()
    {
        string name = $"DCA-status-{DateTime.Now:yyyyMMdd-HHmmss}-{Environment.ProcessId}.log";
        try
        {
            return new StatusTrace(Path.Combine(Path.GetTempPath(), name));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show("ステータスバーの診断ログを作成できませんでした。", "Desktop Canvas");
            return null;
        }
    }

    private StatusTrace(string path)
    {
        writer = new(path) { AutoFlush = true };
        Write($"DCA {Program.BuildVersion}");
    }

    internal void Write(string message)
    {
        if (failed)
            return;
        try
        {
            writer.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{clock.Elapsed.TotalMilliseconds,11:F3} {message}"));
        }
        catch (IOException)
        {
            failed = true;
        }
    }

    public void Dispose()
    {
        try
        {
            writer.Dispose();
        }
        catch (IOException)
        {
            // A diagnostic file failure must not interrupt native window restoration.
        }
    }
}
