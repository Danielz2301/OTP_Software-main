using OTPSoftware.Core.Models;

namespace OTPSoftware.Core.Interfaces;

/// <summary>
/// Persisted incremental log sync checkpoint for a single <c>(Machine, StreamKind)</c> stream.
/// </summary>
public sealed record SyncCheckpoint(
    string Machine,
    string StreamKind,
    string ActivePath,
    long ByteOffset,
    long FileLength,
    long? CreationUtcTicks,
    int HeadSampleLength,
    ulong HeadFingerprint,
    string FirstLineFingerprint,
    int TailSampleLength,
    ulong TailFingerprint,
    long MaxTimestampTicks,
    long UpdatedUtcTicks);

/// <summary>
/// Summary produced by <see cref="IHistoryStore.PurgeExpiredAsync"/> after purging records older than the rolling retention cutoff.
/// </summary>
public readonly record struct HistoryPurgeResult(
    int DeletedUnits,
    int DeletedUnloadRuns,
    DateTime CutoffLocal);

/// <summary>
/// Persistent 15-day rolling history store for OTP unit records and <c>UnLoad_1.log</c> enrichment runs.
/// </summary>
public interface IHistoryStore : IDisposable
{
    Task UpsertUnitsAsync(IReadOnlyList<UnitRecord> units, CancellationToken ct = default);

    Task UpsertUnloadRunsAsync(IReadOnlyList<UnloadRecordInfo> runs, CancellationToken ct = default);

    /// <summary>
    /// Queries unit records matching the optional machine list and inclusive local time window.
    /// Returns rows in ascending timestamp order; when <paramref name="maxRows"/> &gt; 0, returns the newest <paramref name="maxRows"/> matches in ascending order.
    /// </summary>
    Task<IReadOnlyList<UnitRecord>> QueryUnitsAsync(
        IReadOnlyList<string>? machines,
        DateTime? startTime,
        DateTime? endTime,
        int maxRows = 0,
        CancellationToken ct = default);

    /// <summary>
    /// Queries <c>UnLoad_1.log</c> enrichment runs within <paramref name="startTime"/>..<paramref name="endTime"/> expanded by a ±2 minute boundary margin.
    /// </summary>
    Task<IReadOnlyList<UnloadRecordInfo>> QueryUnloadRunsAsync(
        IReadOnlyList<string>? machines,
        DateTime? startTime,
        DateTime? endTime,
        CancellationToken ct = default);

    /// <summary>
    /// Queries <c>UnLoad_1.log</c> enrichment runs within <paramref name="startTime"/>..<paramref name="endTime"/> expanded by a ±2 minute boundary margin.
    /// Returns rows in ascending timestamp order; when <paramref name="maxRows"/> &gt; 0, returns the newest <paramref name="maxRows"/> matches in ascending order.
    /// </summary>
    Task<IReadOnlyList<UnloadRecordInfo>> QueryUnloadRunsAsync(
        IReadOnlyList<string>? machines,
        DateTime? startTime,
        DateTime? endTime,
        int maxRows,
        CancellationToken ct = default) =>
        QueryUnloadRunsAsync(machines, startTime, endTime, ct);

    /// <summary>
    /// Queries up to <paramref name="maxRuns"/> newest <c>UnLoad_1.log</c> runs for a specific panel (and optional machine), newest first.
    /// </summary>
    Task<IReadOnlyList<UnloadRecordInfo>> QueryUnloadRunsByPanelAsync(
        string? machine,
        string panelName,
        int maxRuns = 20,
        CancellationToken ct = default);

    Task<HistoryPurgeResult> PurgeExpiredAsync(DateTime? asOfLocal = null, CancellationToken ct = default);

    Task FlushAsync(CancellationToken ct = default);

    /// <summary>
    /// Monotonically increasing generation counter incremented whenever the backing database is quarantined and recreated.
    /// </summary>
    long DatabaseGeneration => 0;

    /// <summary>
    /// Full local filesystem path to the underlying SQLite database file, or <see langword="null"/> if not file-backed.
    /// </summary>
    string? DatabasePath => null;

    /// <summary>
    /// Queries persisted incremental sync checkpoints matching the optional machine list, ordered deterministically.
    /// </summary>
    Task<IReadOnlyList<SyncCheckpoint>> QuerySyncCheckpointsAsync(
        IReadOnlyList<string>? machines = null,
        CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<SyncCheckpoint>>([]);

    /// <summary>
    /// Upserts incremental sync checkpoints keyed by <c>(Machine, StreamKind)</c>.
    /// </summary>
    Task UpsertSyncCheckpointsAsync(
        IReadOnlyList<SyncCheckpoint> checkpoints,
        CancellationToken ct = default) =>
        Task.CompletedTask;

    /// <summary>
    /// Atomically verifies <see cref="DatabaseGeneration"/> equals <paramref name="expectedDbGeneration"/>
    /// and persists <paramref name="checkpoints"/> without retrying after a corruption rebuild.
    /// Returns <see langword="false"/> if the generation mismatches or a corruption rebuild occurred.
    /// </summary>
    async Task<bool> TryUpsertSyncCheckpointsAsync(
        IReadOnlyList<SyncCheckpoint> checkpoints,
        long expectedDbGeneration,
        CancellationToken ct = default)
    {
        if (DatabaseGeneration != expectedDbGeneration)
            return false;

        await UpsertSyncCheckpointsAsync(checkpoints, ct).ConfigureAwait(false);
        return DatabaseGeneration == expectedDbGeneration;
    }
}
