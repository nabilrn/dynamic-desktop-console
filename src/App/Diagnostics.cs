using System.IO;
using System.Text.Json;

namespace Ddc;

internal static class Diagnostics
{
    public static readonly string DirectoryPath = Path.Combine(ConsoleApp.Root, "logs");
    static Task tail = Task.CompletedTask;

    // Callers supply fixed event names, numeric values, enum names or app-generated IDs only.
    public static void Write(string kind, string detail)
    {
        lock (DirectoryPath)
            tail = tail.ContinueWith(
                _ =>
                {
                    try
                    {
                        Directory.CreateDirectory(DirectoryPath);
                        var now = DateTime.UtcNow;
                        File.AppendAllText(
                            Path.Combine(DirectoryPath, now.ToString("yyyyMMdd") + ".jsonl"),
                            JsonSerializer.Serialize(
                                new
                                {
                                    utc = now,
                                    kind,
                                    detail,
                                }
                            ) + Environment.NewLine
                        );
                        long bytes = 0;
                        foreach (
                            var f in new DirectoryInfo(DirectoryPath)
                                .GetFiles("*.jsonl")
                                .OrderByDescending(x => x.Name)
                        )
                        {
                            bytes += f.Length;
                            if (bytes > 20 * 1024 * 1024 || f.LastWriteTimeUtc < now.AddDays(-7))
                                f.Delete();
                        }
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                },
                TaskScheduler.Default
            );
    }
}
