using System.Collections.Concurrent;

namespace DesktopIconHider;

// A small rolling record of what the taskbar fade did and why. It is written
// only on a change and off the UI thread, and never contains window titles.
internal static class TaskbarLog
{
    private const long MaximumSize = 256 * 1024;
    private const int Remembered = 200;
    private static readonly ConcurrentQueue<string> recent = [];
    private static BlockingCollection<string>? queue;
    private static Thread? writer;

    internal static string DefaultPath => Path.Combine(
        Path.GetDirectoryName(FadeSettings.DefaultPath)!, "taskbar.log");

    internal static void Start(string path)
    {
        if (queue is not null)
            return;
        var lines = queue = new BlockingCollection<string>(2000);
        writer = new Thread(() => Run(lines, path)) { IsBackground = true, Name = "Taskbar log", Priority = ThreadPriority.BelowNormal };
        writer.Start();
    }

    internal static void Write(string text)
    {
        string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {text}";
        recent.Enqueue(line);
        while (recent.Count > Remembered)
            recent.TryDequeue(out _);
        try { queue?.TryAdd(line); } // A full queue drops lines instead of delaying a frame.
        catch (Exception error) when (error is ObjectDisposedException or InvalidOperationException) { }
    }

    internal static string Recent() => string.Join(Environment.NewLine, recent);

    internal static void Stop()
    {
        if (Interlocked.Exchange(ref queue, null) is not { } lines)
            return;
        lines.CompleteAdding();
        writer?.Join(1000);
    }

    private static void Run(BlockingCollection<string> lines, string path)
    {
        foreach (string first in lines.GetConsumingEnumerable())
        {
            var batch = new List<string> { first };
            while (batch.Count < 200 && lines.TryTake(out string? more))
                batch.Add(more);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var file = new FileInfo(path);
                if (file.Exists && file.Length > MaximumSize)
                    File.Move(path, path + ".old", overwrite: true);
                File.AppendAllLines(path, batch);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException) { }
        }
    }
}
