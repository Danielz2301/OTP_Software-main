using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using OTPSoftware.App.Services;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;
using OTPSoftware.Core.Services;
using Xunit;

namespace OTPSoftware.Tests;

public sealed class HistoryPersistenceCoordinatorP0Tests : IDisposable
{
    private readonly List<string> _tempDirs = [];
    private readonly List<HistoryPersistenceCoordinator> _coordinators = [];

    public void Dispose()
    {
        foreach (var coordinator in _coordinators)
        {
            try
            {
                coordinator.FlushAndDisposeAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            }
            catch
            {
            }
        }

        SqliteConnection.ClearAllPools();

        foreach (var dir in _tempDirs)
        {
            try
            {
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, recursive: true);
                }
            }
            catch
            {
            }
        }
    }

    [Fact]
    public async Task RealtimeCheckpoint_SkippedAndStreamsMarkedDirty_WhenPrecedingBatchTriggeredDbRebuild()
    {
        var store = new FakeHistoryStore(initialGeneration: 1);
        var unitEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowUnitFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        store.OnUpsertUnitsAsync = async (units, ct) =>
        {
            unitEntered.TrySetResult();
            await allowUnitFinish.Task.WaitAsync(ct);
            // Simulate ExecuteWriteWithRecoveryAsync silently rebuilding the DB without throwing.
            store.IncrementGeneration();
            store.RecordUnits(units);
        };

        var coordinator = CreateCoordinator(store);
        long genBefore = store.DatabaseGeneration;

        coordinator.EnqueueUnits([CreateUnit("EQP1", DateTime.Now, "PANEL-1", "PM1")]);
        await unitEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Enqueued while caller still sees genBefore, before the rebuild completes.
        SyncCheckpoint staleRealtimeCp = CreateCheckpoint("EQP1", "otp", byteOffset: 2048);
        coordinator.EnqueueSyncCheckpoints([staleRealtimeCp], genBefore);

        allowUnitFinish.TrySetResult();
        await coordinator.TriggerPurgeIfDueAsync();

        Assert.True(store.DatabaseGeneration > genBefore);
        Assert.Equal(0, store.TryUpsertCheckpointsCallCount);
        Assert.Empty(store.GetCheckpointsSnapshot());
        Assert.True(coordinator.IsStreamDirty("otp"));
        Assert.True(coordinator.IsStreamDirty("unload"));
    }

    [Fact]
    public async Task FirstRecoveryLoadAfterWorkerError_ClearsDirtyLatchAndCommitsCheckpoint()
    {
        var store = new FakeHistoryStore(initialGeneration: 1);
        store.OnUpsertUnitsAsync = (_, _) => throw new InvalidOperationException("Simulated write failure");

        var coordinator = CreateCoordinator(store);
        coordinator.EnqueueUnits([CreateUnit("EQP1", DateTime.Now, "PANEL-1", "PM1")]);
        await coordinator.TriggerPurgeIfDueAsync();

        Assert.True(coordinator.IsStreamDirty("otp"));
        Assert.False(coordinator.IsStreamDirty("unload"));

        // Clear the transient fault and run the VERY FIRST recovery sync.
        store.OnUpsertUnitsAsync = null;
        DataSyncWindow window = coordinator.BeginDataSyncWindow(store.DatabaseGeneration);
        coordinator.EnqueueUnits([CreateUnit("EQP1", DateTime.Now, "PANEL-2", "PM1")]);
        SyncCheckpoint recoveryCp = CreateCheckpoint("EQP1", "otp", byteOffset: 4096);

        DataSyncBarrierResult result = await coordinator.CommitDataSyncBarrierDetailedAsync([recoveryCp], window);

        Assert.True(result.OtpCommitted);
        Assert.True(result.UnloadCommitted);
        Assert.True(result.AllCommitted);
        Assert.False(coordinator.IsStreamDirty("otp"));
        Assert.False(coordinator.IsStreamDirty("unload"));

        IReadOnlyList<SyncCheckpoint> persisted = store.GetCheckpointsSnapshot();
        SyncCheckpoint saved = Assert.Single(persisted);
        Assert.Equal(4096, saved.ByteOffset);

        // Subsequent realtime checkpoint should now flow cleanly.
        SyncCheckpoint nextRealtimeCp = CreateCheckpoint("EQP1", "otp", byteOffset: 8192);
        coordinator.EnqueueSyncCheckpoints([nextRealtimeCp], store.DatabaseGeneration);
        await coordinator.TriggerPurgeIfDueAsync();

        saved = Assert.Single(store.GetCheckpointsSnapshot());
        Assert.Equal(8192, saved.ByteOffset);
    }

    [Fact]
    public async Task FirstRecoveryLoadAfterIdleError_LegacyEnqueueAndBarrier_ClearsDirtyLatchAndCommitsCheckpoint()
    {
        var store = new FakeHistoryStore(initialGeneration: 1);
        var coordinator = CreateCoordinator(store);

        // Initial clean sync closes the active window (_hasOpenWindow == false).
        coordinator.EnqueueUnits([CreateUnit("EQP1", DateTime.Now, "PANEL-0", "PM1")]);
        Assert.True(await coordinator.CommitDataSyncBarrierAsync([CreateCheckpoint("EQP1", "otp", 128)], store.DatabaseGeneration));

        // Error while idle must not poison the next legacy EnqueueUnits + CommitDataSyncBarrierAsync window.
        coordinator.MarkStreamDirty("otp");
        Assert.True(coordinator.IsStreamDirty("otp"));

        coordinator.EnqueueUnits([CreateUnit("EQP1", DateTime.Now, "PANEL-2", "PM1")]);
        SyncCheckpoint recoveryCp = CreateCheckpoint("EQP1", "otp", byteOffset: 4096);

        bool committed = await coordinator.CommitDataSyncBarrierAsync([recoveryCp], store.DatabaseGeneration);

        Assert.True(committed);
        Assert.False(coordinator.IsStreamDirty("otp"));
        SyncCheckpoint saved = Assert.Single(store.GetCheckpointsSnapshot());
        Assert.Equal(4096, saved.ByteOffset);
    }

    [Fact]
    public async Task MidWindowWorkerError_LegacyBarrier_StillFailsActiveWindowThenRecoversOnNext()
    {
        var store = new FakeHistoryStore(initialGeneration: 1);
        store.OnUpsertUnitsAsync = (_, _) => throw new InvalidOperationException("Simulated write failure");

        var coordinator = CreateCoordinator(store);
        coordinator.EnqueueUnits([CreateUnit("EQP1", DateTime.Now, "PANEL-1", "PM1")]);
        await coordinator.TriggerPurgeIfDueAsync();
        Assert.True(coordinator.IsStreamDirty("otp"));

        // Second enqueue inside the same unclosed window must NOT mask the mid-window failure on legacy barrier.
        store.OnUpsertUnitsAsync = null;
        coordinator.EnqueueUnits([CreateUnit("EQP1", DateTime.Now, "PANEL-2", "PM1")]);
        SyncCheckpoint cp = CreateCheckpoint("EQP1", "otp", byteOffset: 4096);

        bool activeBarrierCommitted = await coordinator.CommitDataSyncBarrierAsync([cp], store.DatabaseGeneration);
        Assert.False(activeBarrierCommitted);
        Assert.True(coordinator.IsStreamDirty("otp"));

        // After the barrier closed the failed window, the next legacy sync recovers cleanly.
        coordinator.EnqueueUnits([CreateUnit("EQP1", DateTime.Now, "PANEL-3", "PM1")]);
        bool nextCommitted = await coordinator.CommitDataSyncBarrierAsync([cp], store.DatabaseGeneration);
        Assert.True(nextCommitted);
        Assert.False(coordinator.IsStreamDirty("otp"));
    }

    [Fact]
    public async Task FirstRecoveryLoadAfterChannelDrop_ClearsDirtyLatchAndCommitsCheckpoint()
    {
        var store = new FakeHistoryStore(initialGeneration: 1);
        var workerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowWorkerContinue = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        store.OnUpsertUnitsAsync = async (units, ct) =>
        {
            workerEntered.TrySetResult();
            await allowWorkerContinue.Task.WaitAsync(ct);
            store.RecordUnits(units);
        };

        var coordinator = CreateCoordinator(store);
        coordinator.EnqueueUnits([CreateUnit("EQP1", DateTime.Now, "PANEL-0", "PM1")]);
        await workerEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        for (int i = 1; i <= 200; i++)
        {
            coordinator.EnqueueUnits([CreateUnit("EQP1", DateTime.Now, $"PANEL-{i}", "PM1")]);
        }

        Assert.True(coordinator.DroppedBatchCount > 0);
        Assert.True(coordinator.IsStreamDirty("otp"));

        store.OnUpsertUnitsAsync = null;
        allowWorkerContinue.TrySetResult();
        await coordinator.TriggerPurgeIfDueAsync();

        Assert.True(coordinator.IsStreamDirty("otp"));

        // First recovery pass after channel drop using explicit DataSyncWindow must clear dirty latch cleanly.
        DataSyncWindow window = coordinator.BeginDataSyncWindow(store.DatabaseGeneration);
        coordinator.EnqueueUnits([CreateUnit("EQP1", DateTime.Now, "PANEL-RECOVERY", "PM1")]);
        SyncCheckpoint recoveryCp = CreateCheckpoint("EQP1", "otp", byteOffset: 5120);
        DataSyncBarrierResult result = await coordinator.CommitDataSyncBarrierDetailedAsync([recoveryCp], window);

        Assert.True(result.AllCommitted);
        Assert.False(coordinator.IsStreamDirty("otp"));
        SyncCheckpoint saved = Assert.Single(store.GetCheckpointsSnapshot());
        Assert.Equal(5120, saved.ByteOffset);
    }

    [Fact]
    public async Task FirstRecoveryLoadAfterIdleChannelDrop_LegacyEnqueueAndBarrier_ClearsDirtyLatch()
    {
        var store = new FakeHistoryStore(initialGeneration: 1);
        var unloadEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowContinue = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        store.OnUpsertUnloadRunsAsync = async (_, ct) =>
        {
            unloadEntered.TrySetResult();
            await allowContinue.Task.WaitAsync(ct);
        };

        var coordinator = CreateCoordinator(store);
        coordinator.EnqueueUnloadRuns([CreateUnloadRun("EQP1", DateTime.Now, "UNLOAD-0")]);
        await unloadEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Saturate the channel via unload runs while _unitsState is idle (_hasOpenWindow == false).
        for (int i = 1; i <= 200; i++)
        {
            coordinator.EnqueueUnloadRuns([CreateUnloadRun("EQP1", DateTime.Now, $"UNLOAD-{i}")]);
        }

        // Now EnqueueUnits drops while _unitsState is idle.
        coordinator.EnqueueUnits([CreateUnit("EQP1", DateTime.Now, "PANEL-DROP", "PM1")]);
        Assert.True(coordinator.IsStreamDirty("otp"));

        store.OnUpsertUnloadRunsAsync = null;
        allowContinue.TrySetResult();
        await coordinator.TriggerPurgeIfDueAsync();

        // Legacy EnqueueUnits + CommitDataSyncBarrierAsync must clear on the very first recovery attempt.
        coordinator.EnqueueUnits([CreateUnit("EQP1", DateTime.Now, "PANEL-RECOVERED", "PM1")]);
        SyncCheckpoint recoveryCp = CreateCheckpoint("EQP1", "otp", byteOffset: 6144);
        bool committed = await coordinator.CommitDataSyncBarrierAsync([recoveryCp], store.DatabaseGeneration);

        Assert.True(committed);
        Assert.False(coordinator.IsStreamDirty("otp"));
        SyncCheckpoint saved = Assert.Single(store.GetCheckpointsSnapshot());
        Assert.Equal(6144, saved.ByteOffset);
    }

    [Fact]
    public async Task FirstRecoveryLoadWithZeroNewUnits_StillClearsDirtyLatchAndCommitsCheckpoint()
    {
        var store = new FakeHistoryStore(initialGeneration: 1);
        store.OnUpsertUnitsAsync = (_, _) => throw new InvalidOperationException("Transient failure");

        var coordinator = CreateCoordinator(store);
        coordinator.EnqueueUnits([CreateUnit("EQP1", DateTime.Now, "PANEL-1", "PM1")]);
        await coordinator.TriggerPurgeIfDueAsync();

        Assert.True(coordinator.IsStreamDirty("otp"));

        // Recovery scans logs and finds 0 new unit records (does not call EnqueueUnits).
        DataSyncWindow window = coordinator.BeginDataSyncWindow(store.DatabaseGeneration);
        SyncCheckpoint existingEofCp = CreateCheckpoint("EQP1", "otp", byteOffset: 1024);

        DataSyncBarrierResult result = await coordinator.CommitDataSyncBarrierDetailedAsync([existingEofCp], window);

        Assert.True(result.OtpCommitted);
        Assert.True(result.UnloadCommitted);
        Assert.True(result.AllCommitted);
        Assert.False(coordinator.IsStreamDirty("otp"));
        SyncCheckpoint saved = Assert.Single(store.GetCheckpointsSnapshot());
        Assert.Equal(1024, saved.ByteOffset);
    }

    [Fact]
    public async Task BarrierResult_CommitsCleanUnloadEvenWhenOtpFails()
    {
        var store = new FakeHistoryStore(initialGeneration: 1);
        store.OnUpsertUnitsAsync = (_, _) => throw new InvalidOperationException("OTP write failed");

        var coordinator = CreateCoordinator(store);
        DataSyncWindow window = coordinator.BeginDataSyncWindow(store.DatabaseGeneration);

        coordinator.EnqueueUnits([CreateUnit("EQP1", DateTime.Now, "PANEL-1", "PM1")]);
        coordinator.EnqueueUnloadRuns([CreateUnloadRun("EQP1", DateTime.Now, "PANEL-1")]);

        SyncCheckpoint otpCp = CreateCheckpoint("EQP1", "otp", byteOffset: 2048);
        SyncCheckpoint unloadCp = CreateCheckpoint("EQP1", "unload", byteOffset: 4096);

        DataSyncBarrierResult result = await coordinator.CommitDataSyncBarrierDetailedAsync([otpCp, unloadCp], window);

        Assert.False(result.OtpCommitted);
        Assert.True(result.UnloadCommitted);
        Assert.False(result.AllCommitted);
        Assert.False(result.IsStreamCommitted("otp"));
        Assert.True(result.IsStreamCommitted("unload"));
        Assert.False(result.IsStreamCommitted("unknown"));
        Assert.False(result.IsStreamCommitted(null));

        Assert.True(coordinator.IsStreamDirty("otp"));
        Assert.False(coordinator.IsStreamDirty("unload"));

        IReadOnlyList<SyncCheckpoint> persisted = store.GetCheckpointsSnapshot();
        SyncCheckpoint saved = Assert.Single(persisted);
        Assert.Equal("unload", saved.StreamKind);
        Assert.Equal(4096, saved.ByteOffset);
    }

    [Fact]
    public async Task Barrier_WhenCorruptOccursDuringCheckpointWrite_ReturnsFalseAndDoesNotClearDirty()
    {
        var store = new FakeHistoryStore(initialGeneration: 1);
        store.OnUpsertUnitsAsync = (_, _) => throw new InvalidOperationException("Prior error");

        var coordinator = CreateCoordinator(store);
        coordinator.EnqueueUnits([CreateUnit("EQP1", DateTime.Now, "PANEL-1", "PM1")]);
        await coordinator.TriggerPurgeIfDueAsync();
        Assert.True(coordinator.IsStreamDirty("otp"));

        store.OnUpsertUnitsAsync = null;
        store.OnTryUpsertSyncCheckpointsAsync = (_, _, _) =>
        {
            store.IncrementGeneration();
            return Task.FromResult(false);
        };

        DataSyncWindow window = coordinator.BeginDataSyncWindow(store.DatabaseGeneration);
        coordinator.EnqueueUnits([CreateUnit("EQP1", DateTime.Now, "PANEL-2", "PM1")]);

        SyncCheckpoint otpCp = CreateCheckpoint("EQP1", "otp", byteOffset: 4096);
        SyncCheckpoint unloadCp = CreateCheckpoint("EQP1", "unload", byteOffset: 8192);

        DataSyncBarrierResult result = await coordinator.CommitDataSyncBarrierDetailedAsync([otpCp, unloadCp], window);

        Assert.False(result.OtpCommitted);
        Assert.False(result.UnloadCommitted);
        Assert.False(result.AllCommitted);
        Assert.True(coordinator.IsStreamDirty("otp"));
        Assert.True(coordinator.IsStreamDirty("unload"));
        Assert.Empty(store.GetCheckpointsSnapshot());

        // Subsequent realtime checkpoints remain blocked until clean recovery on the new generation.
        coordinator.EnqueueSyncCheckpoints([otpCp], store.DatabaseGeneration);
        await coordinator.TriggerPurgeIfDueAsync();
        Assert.Empty(store.GetCheckpointsSnapshot());

        // Next clean recovery sync on the new generation succeeds on the first try.
        store.OnTryUpsertSyncCheckpointsAsync = null;
        DataSyncWindow nextWindow = coordinator.BeginDataSyncWindow(store.DatabaseGeneration);
        DataSyncBarrierResult nextResult = await coordinator.CommitDataSyncBarrierDetailedAsync([otpCp, unloadCp], nextWindow);

        Assert.True(nextResult.AllCommitted);
        Assert.False(coordinator.IsStreamDirty("otp"));
        Assert.False(coordinator.IsStreamDirty("unload"));
        Assert.Equal(2, store.GetCheckpointsSnapshot().Count);
    }

    [Fact]
    public async Task MarkStreamDirty_BlocksSubsequentRealtimeCheckpointsUntilNextCleanSync()
    {
        var store = new FakeHistoryStore(initialGeneration: 1);
        var coordinator = CreateCoordinator(store);

        coordinator.MarkStreamDirty("otp");

        Assert.True(coordinator.IsStreamDirty("otp"));
        Assert.False(coordinator.IsStreamDirty("unload"));

        SyncCheckpoint otpCp = CreateCheckpoint("EQP1", "otp", byteOffset: 1024);
        SyncCheckpoint unloadCp = CreateCheckpoint("EQP1", "unload", byteOffset: 2048);
        coordinator.EnqueueSyncCheckpoints([otpCp, unloadCp], store.DatabaseGeneration);
        await coordinator.TriggerPurgeIfDueAsync();

        // Only unload should have been written; otp was blocked by MarkStreamDirty.
        IReadOnlyList<SyncCheckpoint> persisted = store.GetCheckpointsSnapshot();
        SyncCheckpoint onlyUnload = Assert.Single(persisted);
        Assert.Equal("unload", onlyUnload.StreamKind);
        Assert.True(coordinator.IsStreamDirty("otp"));

        // Legacy 1-arg overload must also respect the dirty flag.
        coordinator.EnqueueSyncCheckpoints([otpCp]);
        await coordinator.TriggerPurgeIfDueAsync();
        Assert.Single(store.GetCheckpointsSnapshot());

        // Next clean sync for otp clears the dirty flag and commits the checkpoint.
        DataSyncWindow window = coordinator.BeginDataSyncWindow(store.DatabaseGeneration);
        DataSyncBarrierResult result = await coordinator.CommitDataSyncBarrierDetailedAsync([otpCp], window);
        Assert.True(result.AllCommitted);
        Assert.False(coordinator.IsStreamDirty("otp"));

        // Now realtime checkpoints for otp flow again.
        SyncCheckpoint nextOtpCp = CreateCheckpoint("EQP1", "otp", byteOffset: 3072);
        coordinator.EnqueueSyncCheckpoints([nextOtpCp], store.DatabaseGeneration);
        await coordinator.TriggerPurgeIfDueAsync();

        IReadOnlyList<SyncCheckpoint> finalCheckpoints = store.GetCheckpointsSnapshot();
        Assert.Equal(2, finalCheckpoints.Count);
        Assert.Contains(finalCheckpoints, cp => cp.StreamKind == "otp" && cp.ByteOffset == 3072);
    }

    [Fact]
    public async Task RealtimeCheckpoints_AcrossDifferentDbGenerations_AreNotCoalescedOrPersisted()
    {
        var store = new FakeHistoryStore(initialGeneration: 1);
        var workerBlocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowContinue = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        store.OnUpsertUnitsAsync = async (units, ct) =>
        {
            workerBlocked.TrySetResult();
            await allowContinue.Task.WaitAsync(ct);
            store.RecordUnits(units);
        };

        var coordinator = CreateCoordinator(store);
        coordinator.EnqueueUnits([CreateUnit("EQP1", DateTime.Now, "PANEL-1", "PM1")]);
        await workerBlocked.Task.WaitAsync(TimeSpan.FromSeconds(5));

        SyncCheckpoint cpGen1 = CreateCheckpoint("EQP1", "otp", byteOffset: 1000);
        coordinator.EnqueueSyncCheckpoints([cpGen1], expectedDbGeneration: 1);

        long gen2 = store.IncrementGeneration();
        SyncCheckpoint cpGen2 = CreateCheckpoint("EQP2", "unload", byteOffset: 2000);
        coordinator.EnqueueSyncCheckpoints([cpGen2], expectedDbGeneration: gen2);

        allowContinue.TrySetResult();
        await coordinator.TriggerPurgeIfDueAsync();

        Assert.Equal(0, store.TryUpsertCheckpointsCallCount);
        Assert.Empty(store.GetCheckpointsSnapshot());
        Assert.True(coordinator.IsStreamDirty("otp"));
        Assert.True(coordinator.IsStreamDirty("unload"));
    }

    [Fact]
    public async Task SqliteHistoryStoreIntegration_SilentRebuildOnCorruptHeader_MarksDirtyAndRecoversOnFirstBarrier()
    {
        string dir = CreateTempDir();
        string dbPath = Path.Combine(dir, "history.db");
        var store = new SqliteHistoryStore(dbPath);
        var coordinator = CreateCoordinator(store);

        DateTime t0 = DateTime.Now.AddMinutes(-2);
        UnitRecord initialUnit = CreateUnit("EQP1", t0, "PANEL-1", "PM1");
        SyncCheckpoint initialCp = CreateCheckpoint("EQP1", "otp", byteOffset: 128);

        DataSyncWindow initialWindow = coordinator.BeginDataSyncWindow(store.DatabaseGeneration);
        coordinator.EnqueueUnits([initialUnit]);
        DataSyncBarrierResult initialResult = await coordinator.CommitDataSyncBarrierDetailedAsync([initialCp], initialWindow);
        Assert.True(initialResult.AllCommitted);

        long genBefore = store.DatabaseGeneration;
        Assert.Single(await store.QuerySyncCheckpointsAsync());

        // Corrupt DB header on disk after evicting idle read & write connections so the next batch triggers a silent rebuild.
        ClearPoolForPath(dbPath, SqliteOpenMode.ReadWriteCreate);
        ClearPoolForPath(dbPath, SqliteOpenMode.ReadWrite);
        CorruptDatabaseHeader(dbPath);

        UnitRecord triggerRebuildUnit = CreateUnit("EQP1", t0.AddSeconds(10), "PANEL-2", "PM1");
        SyncCheckpoint staleRealtimeCp = CreateCheckpoint("EQP1", "otp", byteOffset: 4096);

        coordinator.EnqueueUnits([triggerRebuildUnit]);
        coordinator.EnqueueSyncCheckpoints([staleRealtimeCp], genBefore);
        await coordinator.TriggerPurgeIfDueAsync();

        Assert.True(store.DatabaseGeneration > genBefore);
        Assert.True(coordinator.IsStreamDirty("otp"));
        Assert.True(coordinator.IsStreamDirty("unload"));
        Assert.Empty(await store.QuerySyncCheckpointsAsync());

        // First recovery sync against the rebuilt real SQLite store must recover cleanly.
        DataSyncWindow recoveryWindow = coordinator.BeginDataSyncWindow(store.DatabaseGeneration);
        coordinator.EnqueueUnits([initialUnit, triggerRebuildUnit]);
        SyncCheckpoint recoveredCp = CreateCheckpoint("EQP1", "otp", byteOffset: 4096);

        DataSyncBarrierResult recoveryResult = await coordinator.CommitDataSyncBarrierDetailedAsync([recoveredCp], recoveryWindow);

        Assert.True(recoveryResult.AllCommitted);
        Assert.False(coordinator.IsStreamDirty("otp"));
        Assert.False(coordinator.IsStreamDirty("unload"));

        IReadOnlyList<UnitRecord> recoveredUnits = await store.QueryUnitsAsync(null, null, null);
        Assert.Equal(2, recoveredUnits.Count);

        IReadOnlyList<SyncCheckpoint> recoveredCps = await store.QuerySyncCheckpointsAsync();
        SyncCheckpoint persistedCp = Assert.Single(recoveredCps);
        Assert.Equal(4096, persistedCp.ByteOffset);
    }

    private HistoryPersistenceCoordinator CreateCoordinator(IHistoryStore store)
    {
        var logger = new ErrorLoggerService(CreateTempDir());
        var coordinator = new HistoryPersistenceCoordinator(store, logger);
        _coordinators.Add(coordinator);
        return coordinator;
    }

    private string CreateTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "OtpCoordinatorP0Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    private static void CorruptDatabaseHeader(string dbPath)
    {
        byte[] garbage = new byte[128];
        Array.Fill(garbage, (byte)0xA5);

        using var fs = new FileStream(dbPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        fs.Position = 0;
        fs.Write(garbage, 0, garbage.Length);
        fs.Flush();
    }

    private static void ClearPoolForPath(string dbPath, SqliteOpenMode mode)
    {
        string connStr = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = mode,
            Cache = SqliteCacheMode.Default,
            Pooling = true
        }.ToString();

        using var conn = new SqliteConnection(connStr);
        SqliteConnection.ClearPool(conn);
    }

    private static UnitRecord CreateUnit(string source, DateTime timestamp, string panelName, string pmnt) =>
        new()
        {
            Source = source,
            Timestamp = timestamp,
            Pmnt = pmnt,
            PanelName = panelName,
            BluName = "BLU1",
            Errors = [],
            MesResult = "OK"
        };

    private static UnloadRecordInfo CreateUnloadRun(string machine, DateTime timestamp, string panelName) =>
        new()
        {
            Machine = machine,
            PanelName = panelName,
            Timestamp = timestamp,
            MesResult = "OK"
        };

    private static SyncCheckpoint CreateCheckpoint(string machine, string streamKind, long byteOffset) =>
        new(
            Machine: machine,
            StreamKind: streamKind,
            ActivePath: $@"C:\logs\{streamKind}.log",
            ByteOffset: byteOffset,
            FileLength: byteOffset,
            CreationUtcTicks: DateTime.UtcNow.Ticks,
            HeadSampleLength: 64,
            HeadFingerprint: 12345UL,
            FirstLineFingerprint: "line1",
            TailSampleLength: 64,
            TailFingerprint: 67890UL,
            MaxTimestampTicks: DateTime.Now.Ticks,
            UpdatedUtcTicks: DateTime.UtcNow.Ticks);

    private sealed class FakeHistoryStore : IHistoryStore
    {
        private readonly Lock _gate = new();
        private readonly List<UnitRecord> _units = [];
        private readonly List<UnloadRecordInfo> _unloadRuns = [];
        private readonly Dictionary<(string Machine, string StreamKind), SyncCheckpoint> _checkpoints =
            new(MachineStreamComparer.Instance);
        private long _databaseGeneration;
        private int _tryUpsertCheckpointsCallCount;

        public FakeHistoryStore(long initialGeneration = 1)
        {
            _databaseGeneration = initialGeneration;
        }

        public long DatabaseGeneration => Interlocked.Read(ref _databaseGeneration);

        public int TryUpsertCheckpointsCallCount => Volatile.Read(ref _tryUpsertCheckpointsCallCount);

        public Func<IReadOnlyList<UnitRecord>, CancellationToken, Task>? OnUpsertUnitsAsync { get; set; }

        public Func<IReadOnlyList<UnloadRecordInfo>, CancellationToken, Task>? OnUpsertUnloadRunsAsync { get; set; }

        public Func<IReadOnlyList<SyncCheckpoint>, long, CancellationToken, Task<bool>>? OnTryUpsertSyncCheckpointsAsync { get; set; }

        public long IncrementGeneration() => Interlocked.Increment(ref _databaseGeneration);

        public void RecordUnits(IReadOnlyList<UnitRecord> units)
        {
            lock (_gate)
            {
                _units.AddRange(units);
            }
        }

        public IReadOnlyList<SyncCheckpoint> GetCheckpointsSnapshot()
        {
            lock (_gate)
            {
                return [.. _checkpoints.Values];
            }
        }

        public Task UpsertUnitsAsync(IReadOnlyList<UnitRecord> units, CancellationToken ct = default)
        {
            if (OnUpsertUnitsAsync is not null)
                return OnUpsertUnitsAsync(units, ct);

            RecordUnits(units);
            return Task.CompletedTask;
        }

        public Task UpsertUnloadRunsAsync(IReadOnlyList<UnloadRecordInfo> runs, CancellationToken ct = default)
        {
            if (OnUpsertUnloadRunsAsync is not null)
                return OnUpsertUnloadRunsAsync(runs, ct);

            lock (_gate)
            {
                _unloadRuns.AddRange(runs);
            }
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<UnitRecord>> QueryUnitsAsync(
            IReadOnlyList<string>? machines,
            DateTime? startTime,
            DateTime? endTime,
            int maxRows = 0,
            CancellationToken ct = default)
        {
            lock (_gate)
            {
                return Task.FromResult<IReadOnlyList<UnitRecord>>([.. _units]);
            }
        }

        public Task<IReadOnlyList<UnloadRecordInfo>> QueryUnloadRunsAsync(
            IReadOnlyList<string>? machines,
            DateTime? startTime,
            DateTime? endTime,
            CancellationToken ct = default)
        {
            lock (_gate)
            {
                return Task.FromResult<IReadOnlyList<UnloadRecordInfo>>([.. _unloadRuns]);
            }
        }

        public Task<IReadOnlyList<UnloadRecordInfo>> QueryUnloadRunsByPanelAsync(
            string? machine,
            string panelName,
            int maxRuns = 20,
            CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<UnloadRecordInfo>>([]);

        public Task<HistoryPurgeResult> PurgeExpiredAsync(DateTime? asOfLocal = null, CancellationToken ct = default) =>
            Task.FromResult(new HistoryPurgeResult(0, 0, DateTime.Now));

        public Task FlushAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task<IReadOnlyList<SyncCheckpoint>> QuerySyncCheckpointsAsync(
            IReadOnlyList<string>? machines = null,
            CancellationToken ct = default) =>
            Task.FromResult(GetCheckpointsSnapshot());

        public Task UpsertSyncCheckpointsAsync(IReadOnlyList<SyncCheckpoint> checkpoints, CancellationToken ct = default)
        {
            lock (_gate)
            {
                foreach (var cp in checkpoints)
                {
                    _checkpoints[(cp.Machine, cp.StreamKind)] = cp;
                }
            }
            return Task.CompletedTask;
        }

        public async Task<bool> TryUpsertSyncCheckpointsAsync(
            IReadOnlyList<SyncCheckpoint> checkpoints,
            long expectedDbGeneration,
            CancellationToken ct = default)
        {
            Interlocked.Increment(ref _tryUpsertCheckpointsCallCount);

            if (OnTryUpsertSyncCheckpointsAsync is not null)
                return await OnTryUpsertSyncCheckpointsAsync(checkpoints, expectedDbGeneration, ct).ConfigureAwait(false);

            if (DatabaseGeneration != expectedDbGeneration)
                return false;

            lock (_gate)
            {
                foreach (var cp in checkpoints)
                {
                    _checkpoints[(cp.Machine, cp.StreamKind)] = cp;
                }
            }
            return true;
        }

        public void Dispose()
        {
        }

        private sealed class MachineStreamComparer : IEqualityComparer<(string Machine, string StreamKind)>
        {
            public static readonly MachineStreamComparer Instance = new();

            public bool Equals((string Machine, string StreamKind) x, (string Machine, string StreamKind) y) =>
                string.Equals(x.Machine, y.Machine, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(x.StreamKind, y.StreamKind, StringComparison.OrdinalIgnoreCase);

            public int GetHashCode((string Machine, string StreamKind) obj) =>
                HashCode.Combine(
                    StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Machine),
                    StringComparer.OrdinalIgnoreCase.GetHashCode(obj.StreamKind));
        }
    }
}
