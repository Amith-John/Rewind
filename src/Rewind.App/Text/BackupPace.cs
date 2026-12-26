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
    private readonly List<(DateTime Time, long Bytes)> _marks = [];
    private readonly List<double> _speeds = [];
    public const int Bars = 24;
    private static readonly TimeSpan Bar = TimeSpan.FromSeconds(5);

    /// <summary>Bytes a second over the last two minutes, oldest first.</summary>
    public IReadOnlyList<double> Speeds => _speeds;
    public double Peak { get; private set; }
    /// <summary>Bytes a second now, or null until it is known.</summary>
    public double? Speed(DateTime nowUtc) => IsOpenEnded || _samples.Count < 2 || (nowUtc - _samples.Peek().Time).TotalSeconds is not (>= 2 and var seconds) ? null
        : Math.Max(0, (_latest!.BytesDone - _samples.Peek().Bytes) / seconds);
    /// <summary>What is done while getting ready, with a count if there is one.</summary>
    public string? Step => _latest is { Phase: BackupPhase.Preparing, Step: { } step } ? step + (_latest.FilesDone > 0 ? $": {_latest.FilesDone.ToString("N0", culture)}" : "") : null;
    public string LeftText(DateTime nowUtc)
    {
        if (IsOpenEnded || _samples.Count < 2 || nowUtc - _samples.Peek().Time < Steady) return "";
        var work = (_latest!.BytesDone + _latest.FilesDone * PerFile - _samples.Peek().Work) / (nowUtc - _samples.Peek().Time).TotalSeconds;
        return work <= 0 ? "" : Left(TimeSpan.FromSeconds(Math.Min(1e7, (_latest.BytesTotal - _latest.BytesDone + (_latest.FilesTotal - _latest.FilesDone) * PerFile) / work)));
    }
    public static string Duration(TimeSpan time) => Span(time);

    private void Mark(DateTime now, long bytes)
    {
        if (_marks.Count == 0) _marks.Add((now, bytes));
        var (time, before) = _marks[^1];
        if (now - time < Bar) return;
        var speed = Math.Max(0, (bytes - before) / (now - time).TotalSeconds);
        _marks[^1] = (now, bytes);
        _speeds.Add(speed);
        if (_speeds.Count > Bars) _speeds.RemoveAt(0);
        Peak = Math.Max(Peak, speed);
    }

    public double Percent { get; private set; }
    /// <summary>True while nobody can say how much there is to do.</summary>
    public bool IsOpenEnded => _latest is not { Phase: BackupPhase.Copying, BytesTotal: > 0 } and not { Phase: BackupPhase.Copying, FilesTotal: > 0 };
    public string PercentText => IsOpenEnded ? "" : (Percent / 100).ToString("P1", culture);

    public void Add(BackupProgress progress, DateTime nowUtc)
    {
        _first ??= nowUtc;
        _latest = progress;
        if (IsOpenEnded) return;
        Mark(nowUtc, progress.BytesDone);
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
        if (latest.Phase == BackupPhase.Preparing) parts.Add(Step ?? "Getting ready");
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
                if (LeftText(nowUtc) is { Length: > 0 } left) parts.Add(left);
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
