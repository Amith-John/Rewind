namespace Rewind.Core.Restore;

public record ReportLine(string Item, string Note);

/// <summary>What happened during a restore, in words the user can read.</summary>
public sealed class RestoreReport
{
    public List<ReportLine> Restored { get; init; } = [];
    public List<ReportLine> Kept { get; init; } = [];
    public List<ReportLine> Failed { get; init; } = [];
    public List<ReportLine> InstallByHand { get; init; } = [];
    public List<ReportLine> SignInAgain { get; init; } = [];
}
