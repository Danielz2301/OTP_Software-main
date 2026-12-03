using OTPSoftware.Core.Models;

namespace OTPSoftware.Core.Interfaces;

/// <summary>
/// Thread-safe bounded store caching parsed <see cref="UnloadRecordInfo"/> records by <c>(Machine, PanelName)</c>
/// to support bidirectional enrichment regardless of whether <c>OTP_1.log</c> or <c>UnLoad_1.log</c> arrives first.
/// </summary>
public interface IUnloadEnrichmentStore
{
    void Upsert(UnloadRecordInfo info);
    void UpsertRange(IEnumerable<UnloadRecordInfo> infos);
    bool TryGet(string machine, string panelName, out UnloadRecordInfo? info);
    bool TryGet(string machine, string panelName, DateTime? targetTimestamp, out UnloadRecordInfo? info) =>
        TryGet(machine, panelName, out info);
    IReadOnlyList<UnloadRecordInfo> GetRuns(string? machine, string panelName) => [];
    int EnrichUnits(IEnumerable<UnitRecord> units);
    int PruneExpired(long cutoffTicks) => 0;
    void Clear();
}
