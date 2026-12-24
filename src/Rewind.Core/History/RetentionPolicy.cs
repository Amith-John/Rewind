using System.Globalization;

namespace Rewind.Core.History;

/// <summary>Every backup for a day, then the newest of each day for 30 days, then the newest of each week. The newest of all always stays.</summary>
public static class RetentionPolicy
{
    public static readonly TimeSpan KeepEverythingFor = TimeSpan.FromDays(1);
    public static readonly TimeSpan KeepDailyFor = TimeSpan.FromDays(30);

    public static IReadOnlySet<string> ToKeep(IEnumerable<(string Id, DateTime TakenUtc)> snapshots, DateTime nowUtc)
    {
        var all = snapshots.OrderByDescending(snapshot => snapshot.TakenUtc).ToList();
        var recent = all.Where(snapshot => nowUtc - snapshot.TakenUtc <= KeepEverythingFor);
        var daily = all.Where(snapshot => nowUtc - snapshot.TakenUtc > KeepEverythingFor && nowUtc - snapshot.TakenUtc <= KeepDailyFor)
            .GroupBy(snapshot => snapshot.TakenUtc.Date).Select(day => day.First());
        var weekly = all.Where(snapshot => nowUtc - snapshot.TakenUtc > KeepDailyFor)
            .GroupBy(snapshot => (ISOWeek.GetYear(snapshot.TakenUtc), ISOWeek.GetWeekOfYear(snapshot.TakenUtc)))
            .Select(week => week.First());
        return recent.Concat(daily).Concat(weekly).Concat(all.Take(1)).Select(snapshot => snapshot.Id).ToHashSet();
    }
}
