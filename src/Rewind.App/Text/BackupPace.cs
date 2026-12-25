using System.Globalization;
using Rewind.Core.Backup;

namespace Rewind.App.Text;

/// <summary>Turns what a backup reports into a percentage, a speed and the time left.</summary>
public sealed class BackupPace(CultureInfo culture)
{
    // On a hard disk a tiny file takes about as long as half a megabyte of a large one. Without this,
    // thousands of small files would leave the bar standing still.
    private const double PerFile = 512 * 1024;
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(15), Steady = TimeSpan.FromSeconds(8);

    private readonly Queue<(DateTime Time, long Bytes, int Files, double Work)> _samples = [];
    private BackupProgress? _latest;
    private DateTime? _first;

    public double Percent { get; private set; }
    /// <summary>True while nobody can say how much there is to do.</summary>
    public bool IsOpenEnded => _latest is not { Phase: BackupPhase.Copying, BytesTotal: > 0 } and not { Phase: BackupPhase.Copying, FilesTotal: > 0 };
    public string PercentText => IsOpenEnded ? "" : (Percent / 100).ToString("P1", culture);

    public void Add(BackupProgress progress, DateTime nowUtc)
    {
        _first ??= nowUtc;
        _latest = progress;
        if (IsOpenEnded) return;
        var work = progress.BytesDone + progress.FilesDone * PerFile;
        Percent = Math.Clamp(100 * work / Math.Max(1, progress.BytesTotal + progress.FilesTotal * PerFile), 0, 100);
        if (_samples.Count > 0 && nowUtc - _samples.Last().Time < TimeSpan.FromMilliseconds(500)) return;
        _samples.Enqueue((nowUtc, progress.BytesDone, progress.FilesDone, work));
        while (_samples.Count > 2 && nowUtc - _samples.Peek().Time > Window) _samples.Dequeue();
    }

    /// <summary>For example "1,240 of 9,300 files · 62 MB/s · about 14 min left · 3 min so far".</summary>
    public string Describe(DateTime nowUtc, bool isShort = false)
    {
        if (_latest is not { } latest) return "";
        var parts = new List<string>();
        if (latest.Phase == BackupPhase.Preparing) parts.Add("Getting ready");
        else if (latest.Phase == BackupPhase.Scanning) parts.Add($"Looking for files, {Words.Count(latest.FilesDone, "found", "found", culture)}");
        else if (latest.Phase == BackupPhase.Finishing) parts.Add("Finishing");
        else
        {
            if (latest.FilesTotal > 0) parts.Add($"{latest.FilesDone.ToString("N0", culture)} of {Words.Count(latest.FilesTotal, "file", "files", culture)}");
            if (_samples.Count > 1 && _samples.Peek() is var from && (nowUtc - from.Time).TotalSeconds is >= 2 and var seconds)
            {
                var bytes = (latest.BytesDone - from.Bytes) / seconds;
                var files = (latest.FilesDone - from.Files) / seconds;
                // Megabytes say nothing while tiny files are copied.
                parts.Add(bytes < 5 << 20 && files >= 5 ? $"{files.ToString("N0", culture)} files/s" : $"{Words.Size((long)Math.Max(0, bytes), culture)}/s");
                var work = (latest.BytesDone + latest.FilesDone * PerFile - from.Work) / seconds;
                if (nowUtc - from.Time >= Steady && work > 0)
                    parts.Add(Left(TimeSpan.FromSeconds(Math.Min(1e7, (latest.BytesTotal - latest.BytesDone + (latest.FilesTotal - latest.FilesDone) * PerFile) / work))));
            }
        }
        var spent = nowUtc - (latest.StartedUtc ?? _first!.Value);
        if (!isShort && spent >= TimeSpan.FromSeconds(10)) parts.Add($"{Span(spent)} so far");
        return string.Join(isShort ? ", " : "  ·  ", parts);
    }

    private static string Left(TimeSpan time) => time < TimeSpan.FromMinutes(1) ? "less than a minute left" : $"about {Span(time)} left";

    private static string Span(TimeSpan time) => time.TotalSeconds < 60 ? $"{(int)time.TotalSeconds} s"
        : time.TotalMinutes < 60 ? $"{(int)time.TotalMinutes} min"
        : $"{(int)time.TotalHours} h {time.Minutes} min";
}
