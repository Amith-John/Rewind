using System.Globalization;

namespace Rewind.Core.History;

/// <summary>Every backup for 30 days, then the newest of each week. The newest of all always stays.</summary>
public static class RetentionPolicy
{
    public static readonly TimeSpan KeepEverythingFor = TimeSpan.FromDays(30);

    public static IReadOnlySet<string> ToKeep(IEnumerable<(string Id, DateTime TakenUtc)> snapshots, DateTime nowUtc)
    {
        var all = snapshots.OrderByDescending(snapshot => snapshot.TakenUtc).ToList();
        var recent = all.Where(snapshot => nowUtc - snapshot.TakenUtc <= KeepEverythingFor);
        var weekly = all.Where(snapshot => nowUtc - snapshot.TakenUtc > KeepEverythingFor)
            .GroupBy(snapshot => (ISOWeek.GetYear(snapshot.TakenUtc), ISOWeek.GetWeekOfYear(snapshot.TakenUtc)))
            .Select(week => week.First());
        return recent.Concat(weekly).Concat(all.Take(1)).Select(snapshot => snapshot.Id).ToHashSet();
    }
}
