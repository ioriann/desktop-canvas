using System.Buffers.Binary;
using System.Globalization;
using System.IO.Pipes;
using System.Text.Json;
using DesktopCanvas;

// Chrome keeps stdin open for the lifetime of the connection, even when it
// never sends a message. On Windows it can launch us through cmd.exe.
Task browserClosed = Task.Run(WaitForBrowser);
Task<int> forward = Task.Run(ForwardScale);
return await Task.WhenAny(browserClosed, forward) == forward ? await forward : 0;

static void WaitForBrowser()
{
    try
    {
        using Stream input = Console.OpenStandardInput();
        input.CopyTo(Stream.Null);
    }
    catch (IOException)
    {
        // A broken pipe also means the browser has gone away.
    }
}

static int ForwardScale()
{
    try
    {
        using NamedPipeClientStream pipe = new(".", ChromeZoomProtocol.PipeName, PipeDirection.In,
            PipeOptions.CurrentUserOnly);
        pipe.Connect(1500);
        using StreamReader reader = new(pipe);
        using Stream output = Console.OpenStandardOutput();
        byte[] length = new byte[sizeof(int)];
        float previous = 0;
        while (reader.ReadLine() is { } line)
        {
            if (!float.TryParse(line, NumberStyles.Float, CultureInfo.InvariantCulture, out float scale) ||
                !float.IsFinite(scale) || scale < .5f || scale > 2f || scale == previous)
                continue;
            byte[] json = JsonSerializer.SerializeToUtf8Bytes(new { scale });
            BinaryPrimitives.WriteInt32LittleEndian(length, json.Length);
            output.Write(length);
            output.Write(json);
            output.Flush();
            previous = scale;
        }
        return 0;
    }
    catch (Exception error) when (error is IOException or TimeoutException or UnauthorizedAccessException)
    {
        // Native Messaging reserves stdout for framed JSON.
        Console.Error.WriteLine("Desktop Canvas zoom connection closed or unavailable.");
        return 1;
    }
}
