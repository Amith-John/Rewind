using System.IO;
using Rewind.Core.Service;

namespace Rewind.App.Shell;

/// <summary>The daily backup that Windows starts, without a window. Results go in a small log.</summary>
internal static class Scheduled
{
    public static int Run()
    {
        var options = new RewindOptions();
        try
        {
            if (new RewindService(options).RunScheduled(CancellationToken.None)) Log(options, "Backup finished.");
            return 0;
        }
        catch (Exception e)
        {
            Log(options, "Backup failed: " + e.Message);
            return 1;
        }
    }

    private static void Log(RewindOptions options, string text)
    {
        try
        {
            if (!ProtectedFolder.IsTrusted(options.StateFolder)) return;
            var file = Path.Combine(options.StateFolder, "log.txt");
            if (File.Exists(file) && new FileInfo(file).Length > 1_000_000) File.Delete(file);
            File.AppendAllText(file, $"{DateTime.Now:yyyy-MM-dd HH:mm}  {text}{Environment.NewLine}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
