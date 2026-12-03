using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;
using OTPSoftware.Core.Services;
using Xunit;

namespace OTPSoftware.Tests;

public sealed class SqliteHistoryStoreP0Tests : IDisposable
{
    private readonly List<string> _tempDirs = [];
    private readonly List<SqliteHistoryStore> _stores = [];

    public void Dispose()
    {
        foreach (var store in _stores)
        {
            try
            {
                store.Dispose();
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
    public async Task TryUpsertSyncCheckpoints_WhenDatabaseCorrupts_DoesNotWriteCheckpointIntoRebuiltEmptyDb()
    {
        string dir = CreateTempDir();
        string dbPath = Path.Combine(dir, "history.db");
        var store = TrackStore(new SqliteHistoryStore(dbPath));

        DateTime now = DateTime.Now;
        await store.UpsertUnitsAsync([CreateUnit("EQP1", now, "PANEL-1", "PM1")]);

        SyncCheckpoint initialCp = CreateCheckpoint("EQP1", "units", byteOffset: 128);
        bool seeded = await store.TryUpsertSyncCheckpointsAsync([initialCp], store.DatabaseGeneration);
        Assert.True(seeded);

        long genBefore = store.DatabaseGeneration;

        // Evict idle pooled write connections so the next write reads the corrupted header on disk,
        // while keeping the store instance alive at genBefore.
        ClearPoolForPath(dbPath, SqliteOpenMode.ReadWriteCreate);
        CorruptDatabaseHeader(dbPath);

        SyncCheckpoint newEofCp = CreateCheckpoint("EQP1", "units", byteOffset: 4096);
        bool updated = await store.TryUpsertSyncCheckpointsAsync([newEofCp], genBefore);

        Assert.False(updated);
        Assert.True(store.DatabaseGeneration > genBefore);

        IReadOnlyList<SyncCheckpoint> persisted = await store.QuerySyncCheckpointsAsync();
        Assert.Empty(persisted);
    }

    [Fact]
    public async Task UpsertSyncCheckpoints_WhenDatabaseCorrupts_DoesNotWriteCheckpointIntoRebuiltEmptyDb()
    {
        string dir = CreateTempDir();
        string dbPath = Path.Combine(dir, "history.db");
        var store = TrackStore(new SqliteHistoryStore(dbPath));

        await store.UpsertUnitsAsync([CreateUnit("EQP1", DateTime.Now, "PANEL-1", "PM1")]);
        await store.UpsertSyncCheckpointsAsync([CreateCheckpoint("EQP1", "units", byteOffset: 128)]);

        long genBefore = store.DatabaseGeneration;

        ClearPoolForPath(dbPath, SqliteOpenMode.ReadWriteCreate);
        CorruptDatabaseHeader(dbPath);

        await store.UpsertSyncCheckpointsAsync([CreateCheckpoint("EQP1", "units", byteOffset: 4096)]);

        Assert.True(store.DatabaseGeneration > genBefore);
        IReadOnlyList<SyncCheckpoint> persisted = await store.QuerySyncCheckpointsAsync();
        Assert.Empty(persisted);
    }

    [Fact]
    public async Task TryUpsertSyncCheckpoints_WhenGenerationMismatched_ReturnsFalseWithoutWriting()
    {
        string dir = CreateTempDir();
        string dbPath = Path.Combine(dir, "history.db");
        var store = TrackStore(new SqliteHistoryStore(dbPath));

        await store.UpsertUnitsAsync([CreateUnit("EQP1", DateTime.Now, "PANEL-1", "PM1")]);

        SyncCheckpoint cp = CreateCheckpoint("EQP1", "units", byteOffset: 512);
        bool updated = await store.TryUpsertSyncCheckpointsAsync([cp], store.DatabaseGeneration + 99);

        Assert.False(updated);

        IReadOnlyList<SyncCheckpoint> persisted = await store.QuerySyncCheckpointsAsync();
        Assert.Empty(persisted);
    }

    [Fact]
    public async Task Quarantine_WithConcurrentActiveReaders_WaitsForReadersMovesAllFilesAndPublishesGenerationBeforeInitialized()
    {
        string dir = CreateTempDir();
        string dbPath = Path.Combine(dir, "history.db");
        var store = TrackStore(new SqliteHistoryStore(dbPath));

        DateTime now = DateTime.Now;
        var seedUnits = new List<UnitRecord>();
        for (int i = 0; i < 50; i++)
        {
            seedUnits.Add(CreateUnit("EQP1", now.AddSeconds(-i), $"PANEL-{i}", $"PM{i}"));
        }

        await store.UpsertUnitsAsync(seedUnits);
        await store.FlushAsync();

        // Write one more unit after FlushAsync so page 1 is already checkpointed in .db (not shadowed by -wal)
        // while a non-empty -wal sidecar exists on disk.
        await store.UpsertUnitsAsync([CreateUnit("EQP1", now.AddSeconds(1), "PANEL-WAL", "PM-WAL")]);

        Assert.True(File.Exists(dbPath + "-wal"), "Expected WAL sidecar file to exist after seeding.");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var readersStarted = new ManualResetEventSlim(false);
        int startedCount = 0;
        Exception? readerFailure = null;

        Task[] readers = new Task[4];
        for (int i = 0; i < readers.Length; i++)
        {
            readers[i] = Task.Run(async () =>
            {
                try
                {
                    await store.QueryUnitsAsync(null, null, null, ct: cts.Token);
                    if (Interlocked.Increment(ref startedCount) == readers.Length)
                    {
                        readersStarted.Set();
                    }

                    while (!cts.IsCancellationRequested)
                    {
                        IReadOnlyList<UnitRecord> rows = await store.QueryUnitsAsync(null, null, null, ct: cts.Token);
                        if (rows.Count == 0)
                        {
                            long gen = store.DatabaseGeneration;
                            if (gen < 1)
                            {
                                throw new InvalidOperationException(
                                    $"Reader observed rebuilt empty DB (0 rows) while DatabaseGeneration was {gen} (< 1).");
                            }

                            Volatile.Write(ref _lastObservedGen, gen);
                            break;
                        }
                    }
                }
                catch (OperationCanceledException) when (cts.IsCancellationRequested)
                {
                }
                catch (SqliteException ex) when (ex.SqliteErrorCode == 1)
                {
                    Volatile.Write(ref readerFailure, new InvalidOperationException(
                        $"Reader hit 'no such table' (SQLite error code 1): {ex.Message}", ex));
                    cts.Cancel();
                }
                catch (Exception ex)
                {
                    Volatile.Write(ref readerFailure, ex);
                    cts.Cancel();
                }
            }, cts.Token);
        }

        Assert.True(readersStarted.Wait(TimeSpan.FromSeconds(5)), "Readers did not start in time.");

        // Clear idle write pool so the next write connection reads the corrupted .db header,
        // while active readers keep -wal/-shm open until quarantine drains them.
        ClearPoolForPath(dbPath, SqliteOpenMode.ReadWriteCreate);
        CorruptDatabaseHeader(dbPath);

        await store.PurgeExpiredAsync(ct: cts.Token);

        await Task.WhenAll(readers);

        if (readerFailure is not null)
        {
            throw readerFailure;
        }

        Assert.True(store.DatabaseGeneration >= 1, $"Expected DatabaseGeneration >= 1, got {store.DatabaseGeneration}.");
        Assert.True(Volatile.Read(ref _lastObservedGen) >= 1, "Expected at least one reader to observe the rebuilt empty DB with DatabaseGeneration >= 1.");

        string[] corruptDbBackups = Directory.GetFiles(dir, "history.corrupt.*.db");
        Assert.NotEmpty(corruptDbBackups);

        string backupBase = corruptDbBackups[0];
        if (File.Exists(backupBase + "-wal"))
        {
            Assert.True(new FileInfo(backupBase + "-wal").Length > 0);
        }

        // Rebuilt DB must be cleanly initialized and empty (no stale units resurrected from leftover WAL).
        Assert.Empty(await store.QueryUnitsAsync(null, null, null));
    }

    [Fact]
    public async Task Quarantine_WhenWalSidecarLockedExternally_ThrowsAndDoesNotLeavePartialQuarantine()
    {
        string dir = CreateTempDir();
        string dbPath = Path.Combine(dir, "history.db");
        var store = TrackStore(new SqliteHistoryStore(dbPath));

        await store.UpsertUnitsAsync([CreateUnit("EQP1", DateTime.Now, "PANEL-1", "PM1")]);
        await store.FlushAsync();
        ClearPoolForPath(dbPath, SqliteOpenMode.ReadWriteCreate);

        long genBefore = store.DatabaseGeneration;
        CorruptDatabaseHeader(dbPath);

        // Plant a leftover -wal sidecar and hold it without FileShare.Delete so File.Move fails on -wal
        // even though the main .db file itself is unlocked.
        await File.WriteAllBytesAsync(dbPath + "-wal", new byte[4128]);

        using (var walLock = new FileStream(dbPath + "-wal", FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            await Assert.ThrowsAsync<IOException>(() => store.QueryUnitsAsync(null, null, null));
            Assert.Equal(genBefore, store.DatabaseGeneration);
            Assert.True(File.Exists(dbPath), "Expected rollback to restore original .db after -wal quarantine failed.");
            Assert.Empty(Directory.GetFiles(dir, "history.corrupt.*"));
        }

        // Once the -wal lock is released, recovery completes cleanly.
        IReadOnlyList<UnitRecord> rows = await store.QueryUnitsAsync(null, null, null);
        Assert.Empty(rows);
        Assert.True(store.DatabaseGeneration > genBefore);
    }

    private long _lastObservedGen;

    [Fact]
    public async Task Quarantine_WhenDbFileLockedExternally_ThrowsInsteadOfSilentSuccess()
    {
        string dir = CreateTempDir();
        string dbPath = Path.Combine(dir, "history.db");
        var store = TrackStore(new SqliteHistoryStore(dbPath));

        await store.UpsertUnitsAsync([CreateUnit("EQP1", DateTime.Now, "PANEL-1", "PM1")]);
        await store.FlushAsync();
        ClearPoolForPath(dbPath, SqliteOpenMode.ReadWriteCreate);

        long genBefore = store.DatabaseGeneration;

        CorruptDatabaseHeader(dbPath);

        // Hold an open handle WITHOUT FileShare.Delete so Windows blocks File.Move during quarantine.
        using (var externalLock = new FileStream(dbPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            // Trigger read recovery (uses ReadWrite pool, which has no cached page 0 and immediately reads corrupt header).
            await Assert.ThrowsAsync<IOException>(() => store.QueryUnitsAsync(null, null, null));

            Assert.Equal(genBefore, store.DatabaseGeneration);

            // Subsequent operation while still locked must NOT report initialized/clean state.
            await Assert.ThrowsAsync<IOException>(() => store.QueryUnitsAsync(null, null, null));
            Assert.Equal(genBefore, store.DatabaseGeneration);
        }

        // Once external lock is released, recovery completes cleanly.
        IReadOnlyList<UnitRecord> rows = await store.QueryUnitsAsync(null, null, null);
        Assert.Empty(rows);
        Assert.True(store.DatabaseGeneration > genBefore);
    }

    [Fact]
    public async Task Quarantine_WhenFailedOnNonHeaderCorruption_ExecutesPendingQuarantineBeforeTryUpsertSyncCheckpoints()
    {
        string dir = CreateTempDir();
        string dbPath = Path.Combine(dir, "history.db");
        var store = TrackStore(new SqliteHistoryStore(dbPath));

        DateTime now = DateTime.Now;
        var units = new List<UnitRecord>();
        for (int i = 0; i < 60; i++)
        {
            units.Add(new UnitRecord
            {
                Source = "EQP1",
                Timestamp = now.AddSeconds(-i),
                Pmnt = $"PM{i}",
                PanelName = $"PANEL-{i}",
                BluName = $"CORRUPT_TARGET_BLU_PAYLOAD_{i:D4}_" + new string('B', 180),
                Errors = [],
                MesResult = "OK"
            });
        }

        await store.UpsertUnitsAsync(units);
        bool seededCp = await store.TryUpsertSyncCheckpointsAsync(
            [CreateCheckpoint("EQP1", "units", byteOffset: 128)],
            store.DatabaseGeneration);
        Assert.True(seededCp);

        await store.FlushAsync();
        ClearPoolForPath(dbPath, SqliteOpenMode.ReadWriteCreate);

        long genBefore = store.DatabaseGeneration;
        CorruptNonHeaderUnitsPage(dbPath, "CORRUPT_TARGET_BLU_PAYLOAD_");

        // Trigger corruption recovery on the non-header units page while an external handle blocks quarantine File.Move.
        using (var externalLock = new FileStream(dbPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            await Assert.ThrowsAsync<IOException>(() => store.QueryUnitsAsync(null, null, null));
            Assert.Equal(genBefore, store.DatabaseGeneration);
        }

        // After releasing the lock, the next call (TryUpsertSyncCheckpointsAsync at old generation)
        // must execute the pending quarantine instead of letting EnsureInitializedLockedAsync mark the corrupt DB clean.
        SyncCheckpoint newEofCp = CreateCheckpoint("EQP1", "units", byteOffset: 4096);
        bool updated = await store.TryUpsertSyncCheckpointsAsync([newEofCp], genBefore);

        Assert.False(updated);
        Assert.True(store.DatabaseGeneration > genBefore);
        Assert.Empty(await store.QuerySyncCheckpointsAsync());
        Assert.Empty(await store.QueryUnitsAsync(null, null, null));
    }

    private static void CorruptNonHeaderUnitsPage(string dbPath, string marker)
    {
        const int pageSize = 4096;
        byte[] markerBytes = System.Text.Encoding.ASCII.GetBytes(marker);
        byte[] fileBytes = File.ReadAllBytes(dbPath);

        int foundIndex = fileBytes.AsSpan(pageSize).IndexOf(markerBytes);
        Assert.True(foundIndex >= 0, $"Expected marker '{marker}' in a non-header page (>= offset {pageSize}).");

        int absoluteOffset = pageSize + foundIndex;
        int pageStart = (absoluteOffset / pageSize) * pageSize;

        byte[] invalidPageHeader = new byte[64];
        Array.Fill(invalidPageHeader, (byte)0xFF);

        using var fs = new FileStream(dbPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        fs.Position = pageStart;
        fs.Write(invalidPageHeader, 0, invalidPageHeader.Length);
        fs.Flush();
    }

    private string CreateTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "OtpP0Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    private SqliteHistoryStore TrackStore(SqliteHistoryStore store)
    {
        _stores.Add(store);
        return store;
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

    private static SyncCheckpoint CreateCheckpoint(string machine, string streamKind, long byteOffset) =>
        new(
            Machine: machine,
            StreamKind: streamKind,
            ActivePath: @"C:\logs\unit.log",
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
}
