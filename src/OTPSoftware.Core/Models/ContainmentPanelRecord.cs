namespace OTPSoftware.Core.Models;

/// <summary>
/// Deduplicated panel-level containment record aggregated across one or more PMNT fixture runs.
/// </summary>
public sealed record ContainmentPanelRecord
{
    public required string PanelName { get; init; }
    public string BluName { get; init; } = string.Empty;
    public string Machines { get; init; } = string.Empty;
    public string Pmnts { get; init; } = string.Empty;
    public int RunCount { get; init; }
    public DateTime? FirstSeen { get; init; }
    public DateTime? LastSeen { get; init; }
    public bool AnyNg { get; init; }
    public bool LatestNg { get; init; }
    public string ResultSummary { get; init; } = string.Empty;
    public string Errors { get; init; } = string.Empty;
    public string AoiResult { get; init; } = string.Empty;
    public string AoiDefectCode { get; init; } = string.Empty;
}
