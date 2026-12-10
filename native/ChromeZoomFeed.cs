using System.Globalization;
using System.IO.Pipes;

namespace DesktopCanvas;

internal sealed class ChromeZoomFeed : IDisposable
{
    private readonly NamedPipeServerStream pipe;
    private readonly CancellationTokenSource stop = new();
    private readonly Task worker;
    private float scale;

    internal ChromeZoomFeed(float scale, string? pipeName = null)
    {
        pipe = new NamedPipeServerStream(pipeName ?? ChromeZoomProtocol.PipeName, PipeDirection.Out,
            1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        this.scale = scale;
        worker = Task.Run(() => Serve(stop.Token));
    }

    internal void Publish(float value) => Volatile.Write(ref scale, value);

    private async Task Serve(CancellationToken cancelled)
    {
        try
        {
            while (!cancelled.IsCancellationRequested)
            {
                await pipe.WaitForConnectionAsync(cancelled);
                try
                {
                    await using StreamWriter writer = new(pipe, leaveOpen: true);
                    float previous = 0;
                    long lastSent = 0;
                    while (!cancelled.IsCancellationRequested)
                    {
                        float current = Volatile.Read(ref scale);
                        long now = Environment.TickCount64;
                        // A heartbeat detects abandoned clients even when the canvas is stationary.
                        if (current != previous || now - lastSent >= 500)
                        {
                            await writer.WriteLineAsync(current.ToString(CultureInfo.InvariantCulture).AsMemory(), cancelled);
                            await writer.FlushAsync(cancelled);
                            previous = current;
                            lastSent = now;
                        }
                        await Task.Delay(45, cancelled);
                    }
                }
                catch (IOException)
                {
                    // The browser closed its connection.
                }
                if (!cancelled.IsCancellationRequested)
                    pipe.Disconnect();
            }
        }
        catch (Exception error) when (error is IOException ||
            (cancelled.IsCancellationRequested && error is OperationCanceledException or ObjectDisposedException))
        {
            // The owning workspace closed or the channel stopped accepting connections.
        }
    }

    public void Dispose()
    {
        stop.Cancel();
        pipe.Dispose();
        _ = worker.ContinueWith(_ => stop.Dispose(), TaskScheduler.Default);
    }
}
