using Rewind.App.Text;
using Rewind.App.Theme;
using Rewind.Core.Service;

namespace Rewind.App.ViewModels;

/// <summary>The panels at the top of the home page. Everything in it was read from the backups; a dash stands for what nobody recorded.</summary>
public sealed class Overview
{
    private const string Unknown = "-";
    // An automatic backup may be put off by an hour, and checks come every few minutes.
    private static readonly TimeSpan Grace = TimeSpan.FromHours(2);

    public string Heading { get; private init; } = "";
    public string Subheading { get; private init; } = "";
    public string DriveCaption { get; private init; } = "Backup drive";
    public string DriveName { get; private init; } = "";
    public string Place { get; private init; } = "";
    public string FreeText { get; private init; } = "";
    public string BackupsText { get; private init; } = "";
    public string OtherText { get; private init; } = "";
    public string FreeLegend { get; private init; } = "";
    public double BackupShare { get; private init; }
    public double OtherShare { get; private init; }
    public bool HasSpace { get; private init; }
    public string DriveLine { get; private init; } = "";
    public string Files { get; private init; } = Unknown;
    public string Apps { get; private init; } = Unknown;
    public string Preferences { get; private init; } = Unknown;
    public string LastCaption { get; private init; } = "Last backup";
    public string NewData { get; private init; } = Unknown;
    public string TimeTaken { get; private init; } = Unknown;
    public string Speed { get; private init; } = Unknown;
    public bool HasProblems { get; private init; }
    public string ProblemCount { get; private init; } = "";
    public string ProblemWords { get; private init; } = "";
    public string ProblemReason { get; private init; } = "";
    public string ConnectText { get; private init; } = "";
    public IReadOnlyList<DayCell> Days { get; private init; } = [];
    public string DaysSpoken { get; private init; } = "";

    public static Overview Make(Host host, ServiceStatus? status, HistoryInfo? history, IReadOnlyList<SnapshotInfo> snapshots, SnapshotDetails? chosen, bool restoreOnly)
    {
        if (status is null) return new Overview();
        var now = host.LocalNow;
        string Date(DateTime utc) => Words.DateLabel(host.Local(utc), now, host.Culture);
        string Size(long bytes) => Words.Size(bytes, host.Culture);
        string InSentence(string label) => label.StartsWith("Today") || label.StartsWith("Yesterday") || label.StartsWith("Tomorrow") ? char.ToLower(label[0]) + label[1..] : label;
        var connected = status.Connected;
        var place = status.Destination ?? history?.Place ?? "";
        var name = history?.DriveName ?? (place.Length > 0 ? place : "Your backups");
        var newest = history?.Backups.FirstOrDefault();
        var last = status.LastBackupUtc ?? (connected ? null : newest?.TakenUtc);
        var (heading, sub) = Say(status, last, host.UtcNow, restoreOnly, Date, InSentence);

        var (free, total) = connected ? (status.BytesFree, status.BytesTotal) : (history?.BytesFree ?? 0, history?.BytesTotal ?? 0);
        var backups = history?.BackupBytes;
        var used = total - free;
        var other = backups is { } bytes ? Math.Max(0, used - bytes) : used;
        // Several PCs can share a drive, and then their backups share the same files.
        var mine = history is null || history.Backups.Select(note => Rewind.Core.Storage.Repository.PcOf(note.Id)).Distinct().Count() <= 1;
        var seen = history is null ? "" : host.Local(history.SeenUtc).ToString("d MMM", host.Culture);

        // The notes belong to the newest backup only when that is the one shown there.
        var speed = newest is { NewBytes: { } fresh, Seconds: >= 1 and var seconds } ? Size((long)(fresh / seconds)) + "/s" : Unknown;
        var reason = chosen?.Skipped.GroupBy(item => item.Reason).MaxBy(group => group.Count())?.Key;
        var days = MakeDays(now, history?.Backups ?? [], snapshots, host);
        return new Overview
        {
            Heading = heading,
            Subheading = sub,
            DriveCaption = connected || seen.Length == 0 ? "Backup drive" : $"Drive · last seen {seen}",
            DriveName = name,
            Place = total > 0 ? $"{place} · {Size(total)}" : place,
            FreeText = total > 0 ? $"{Size(free)} free" : "",
            HasSpace = total > 0,
            BackupsText = $"{(mine ? "This PC" : "Backups")} {(backups is null ? "..." : Size(backups.Value))}",
            OtherText = $"Other {(backups is null && connected ? "..." : Size(other))}",
            FreeLegend = $"Free {Size(free)}",
            BackupShare = total > 0 && backups is not null ? Math.Min(1, (double)backups.Value / total) : 0,
            OtherShare = total > 0 ? (double)other / total : 0,
            DriveLine = string.Join(" · ", new[] { name == place ? "" : place, total > 0 ? Size(total) : "", connected ? "connected" : "not connected" }.Where(part => part.Length > 0)),
            Files = (chosen?.FileCount is > 0 and var count ? count : connected ? null : newest?.Files)?.ToString("N0", host.Culture) ?? Unknown,
            Apps = (chosen?.Apps.Count ?? (connected ? null : newest?.Apps))?.ToString("N0", host.Culture) ?? Unknown,
            Preferences = chosen?.Preferences.Count.ToString("N0", host.Culture) ?? Unknown,
            LastCaption = connected || last is null ? "Last backup" : $"Last backup · {host.Local(last.Value).ToString("d MMM", host.Culture)}",
            NewData = newest?.NewBytes is { } added ? Size(added) : Unknown,
            TimeTaken = newest?.Seconds is { } took ? BackupPace.Duration(TimeSpan.FromSeconds(took)) : Unknown,
            Speed = speed,
            HasProblems = chosen?.Skipped.Count > 0,
            ProblemCount = chosen?.Skipped.Count.ToString("N0", host.Culture) ?? "",
            ProblemWords = chosen?.Skipped.Count == 1 ? "item left out" : "items left out",
            ProblemReason = reason is null ? "" : reason.TrimEnd('.') + ".",
            ConnectText = last is null ? $"Plug in {name}. Rewind carries on by itself."
                : $"Plug in {name}{(name == place || place.Length == 0 ? "" : $" ({place})")}. Last backup {InSentence(Date(last.Value))}. Rewind carries on by itself.",
            Days = days,
            DaysSpoken = $"Backups on {days.Count(day => day.Level is not DayLevel.None and not DayLevel.Future)} of the last {days.Count(day => day.Level != DayLevel.Future)} days",
        };
    }

    private static (string Heading, string Sub) Say(ServiceStatus status, DateTime? last, DateTime now, bool restoreOnly, Func<DateTime, string> date, Func<string, string> inSentence)
    {
        if (restoreOnly) return ("Your backups", last is { } newest ? $"The newest is from {inSentence(date(newest))}." : "");
        if (last is not { } made) return ("No backup yet", status.EveryHours > 0 ? "The first one starts by itself, or press Back up now." : "Press Back up now to make the first one.");
        var said = $"Last backup {inSentence(date(made))}.";
        if (status.EveryHours <= 0) return ("Backups are manual", said + " Automatic backups are off, so press Back up now when you need one.");
        var next = made + TimeSpan.FromHours(status.EveryHours);
        // A date ahead of the clock means the clock was wrong, so it proves nothing.
        if (made > now.AddMinutes(5) || now > next + Grace) return ("Backup due", said + " The next one is late. Rewind makes it when the drive is connected.");
        return ("You're protected", said + (next <= now ? " The next one is due now." : $" Next one {inSentence(date(next))}."));
    }

    private static List<DayCell> MakeDays(DateTime now, IReadOnlyList<BackupNote> notes, IReadOnlyList<SnapshotInfo> snapshots, Host host)
    {
        var monday = now.Date.AddDays(-((int)now.DayOfWeek + 6) % 7);
        var sizes = notes.ToDictionary(note => note.Id, note => note.NewBytes);
        var byDay = notes.Select(note => (note.Id, note.TakenUtc)).Concat(snapshots.Select(one => (one.Id, one.TakenUtc))).DistinctBy(one => one.Id)
            .GroupBy(one => host.Local(one.TakenUtc).Date)
            .ToDictionary(day => day.Key, day => day.Any(one => sizes.GetValueOrDefault(one.Id) is not null) ? day.Sum(one => sizes.GetValueOrDefault(one.Id) ?? 0) : (long?)null);
        var most = Math.Max(1, byDay.Values.Max() ?? 1);
        return [.. Enumerable.Range(0, DayCell.Weeks * 7).Select(at => monday.AddDays(at - (DayCell.Weeks - 1) * 7)).Select(day => new DayCell(day, day == now.Date,
            day > now.Date ? DayLevel.Future : !byDay.TryGetValue(day, out var bytes) ? DayLevel.None : bytes is not { } known ? DayLevel.Unknown
            : ((double)known / most) switch { <= 0.1 => DayLevel.Little, <= 0.35 => DayLevel.Some, <= 0.7 => DayLevel.Much, _ => DayLevel.Most }))];
    }
}
