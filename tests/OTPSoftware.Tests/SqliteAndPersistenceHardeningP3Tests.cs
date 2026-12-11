using System;
using System.Collections.Generic;
using System.Diagnostics;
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

public sealed class SqliteAndPersistenceHardeningP3Tests : IDisposable
{
    private readonly List<string> _tempDirs = [];
    private readonly List<IDisposable> _disposables = [];

    public void Dispose()
    {
        for (int i = _disposables.Count - 1; i >= 0; i--)
        {
            try
            {
                _disposables[i].Dispose();
            }
            catch
            {
            }
        }

        foreach (string dir in _tempDirs)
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

    private string CreateTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "OTP_P3_T5_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    private T Track<T>(T disposable) where T : IDisposable
    {
        _disposables.Add(disposable);
        return disposable;
    }

    [Fact]
    public async Task SqliteHistoryStore_QueryUnloadRunsWithoutMachine_UsesIndexNotFullTableScan()
    {
        string dir = CreateTempDir();
        string dbPath = Path.Combine(dir, "history.db");
        var store = Track(new SqliteHistoryStore(dbPath));

        DateTime now = DateTime.Now;
        await store.UpsertUnloadRunsAsync([
            new UnloadRecordInfo
            {
                Machine = "EQP1",
                PanelName = "PANEL-01",
                Timestamp = now.AddSeconds(-10),
                AoiResult = "OK",
                MesResult = "OK"
            },
            new UnloadRecordInfo
            {
                Machine = "EQP2",
                PanelName = "panel-01",
                Timestamp = now,
                AoiResult = "NG",
                MesResult = "NG"
            }
        ]);

        IReadOnlyList<UnloadRecordInfo> runs = await store.QueryUnloadRunsByPanelAsync(
            machine: null,
            panelName: "PANEL-01",
            maxRuns: 20);
        Assert.Equal(2, runs.Count);
        Assert.Equal("EQP2", runs[0].Machine);

        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        await conn.OpenAsync();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            EXPLAIN QUERY PLAN
            SELECT machine, panel_name, timestamp_ticks, otp_total_time_ms, aoi_result, aoi_defect_code,
                   aoi_defect_grade, aoi_workstation, aoi_takt_time, aoi_abnormal_kind, camera_log_path,
                   otp_defect_code, otp_defect_value, test_result, roi_location, defect_codes,
                   mes_result, mes_transaction_time, source_file, aoi_defects_json
            FROM unload_runs
            WHERE panel_name = @p COLLATE NOCASE
            ORDER BY timestamp_ticks DESC, id DESC
            LIMIT 20;
            """;
        cmd.Parameters.Add("@p", SqliteType.Text).Value = "PANEL-01";

        var planLines = new List<string>();
        using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            planLines.Add(reader.GetString(3));
        }

        string plan = string.Join(" | ", planLines);
        Assert.Contains("USING INDEX idx_unload_panel_ts", plan, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SCAN unload_runs", plan, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("USE TEMP B-TREE", plan, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SqliteHistoryStore_UpsertUnits_TrimsPmntAndPanelName_AndSchemaVersionRejectsNewerMajor()
    {
        // Part A: UpsertUnitsAsync trims Pmnt and PanelName and deduplicates on conflict.
        string dirA = CreateTempDir();
        string dbPathA = Path.Combine(dirA, "history-trim.db");
        var storeA = Track(new SqliteHistoryStore(dbPathA));
        DateTime ts = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Local);

        await storeA.UpsertUnitsAsync([
            new UnitRecord
            {
                Source = " EQP1 ",
                Timestamp = ts,
                Pmnt = " PMNT01 ",
                PanelName = " P001 ",
                BluName = "BLU1",
                Errors = [],
                MesResult = ""
            },
            new UnitRecord
            {
                Source = "EQP1",
                Timestamp = ts,
                Pmnt = "PMNT01",
                PanelName = "P001",
                BluName = "",
                Errors = [],
                MesResult = "OK"
            }
        ]);

        IReadOnlyList<UnitRecord> rows = await storeA.QueryUnitsAsync(null, null, null);
        UnitRecord single = Assert.Single(rows);
        Assert.Equal("EQP1", single.Source);
        Assert.Equal("PMNT01", single.Pmnt);
        Assert.Equal("P001", single.PanelName);
        Assert.Equal("OK", single.MesResult);

        using (var connA = await storeA.OpenConfiguredConnectionAsync(CancellationToken.None))
        {
            using var autoVacCmd = connA.CreateCommand();
            autoVacCmd.CommandText = "PRAGMA auto_vacuum;";
            long autoVacuumMode = Convert.ToInt64(await autoVacCmd.ExecuteScalarAsync());
            Assert.Equal(2L, autoVacuumMode);
        }

        // Part B: Existing DB with schema_version = '99' throws InvalidOperationException and is NOT overwritten or quarantined.
        string dirB = CreateTempDir();
        string dbPathB = Path.Combine(dirB, "history-v99.db");
        using (var seedConn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPathB,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString()))
        {
            await seedConn.OpenAsync();
            using var seedCmd = seedConn.CreateCommand();
            seedCmd.CommandText = """
                CREATE TABLE schema_meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                INSERT INTO schema_meta (key, value) VALUES ('schema_version', '99');
                CREATE TABLE units (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    source TEXT NOT NULL,
                    timestamp_ticks INTEGER NOT NULL,
                    pmnt TEXT NOT NULL,
                    panel_name TEXT NOT NULL,
                    blu_name TEXT NOT NULL,
                    errors_text TEXT NOT NULL,
                    is_ng INTEGER NOT NULL,
                    mes_result TEXT NOT NULL,
                    UNIQUE(source, timestamp_ticks, panel_name, pmnt)
                );
                """;
            await seedCmd.ExecuteNonQueryAsync();
        }

        var storeB = Track(new SqliteHistoryStore(dbPathB));
        await Assert.ThrowsAsync<InvalidOperationException>(() => storeB.QueryUnitsAsync(null, null, null));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            storeB.UpsertUnitsAsync([CreateUnit("EQP1", DateTime.Now, "P1", "PM1")]));

        Assert.Empty(Directory.GetFiles(dirB, "*.corrupt.*"));

        using (var verifyConn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPathB,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString()))
        {
            await verifyConn.OpenAsync();
            using var verCmd = verifyConn.CreateCommand();
            verCmd.CommandText = "SELECT value FROM schema_meta WHERE key = 'schema_version';";
            string? persistedVersion = await verCmd.ExecuteScalarAsync() as string;
            Assert.Equal("99", persistedVersion);
        }

        // Part C: Existing v2 DB without idx_unload_panel_ts skips rewriting schema_version='2' while adding idx_unload_panel_ts.
        string dirC = CreateTempDir();
        string dbPathC = Path.Combine(dirC, "history-v2-legacy.db");
        using (var v2Conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPathC,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString()))
        {
            await v2Conn.OpenAsync();
            using var v2Cmd = v2Conn.CreateCommand();
            v2Cmd.CommandText = """
                CREATE TABLE schema_meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                INSERT INTO schema_meta (key, value) VALUES ('schema_version', '2');
                CREATE TABLE unload_runs (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    machine TEXT NOT NULL,
                    panel_name TEXT NOT NULL,
                    timestamp_ticks INTEGER NOT NULL,
                    otp_total_time_ms REAL NULL,
                    aoi_result TEXT NOT NULL,
                    aoi_defect_code TEXT NOT NULL,
                    aoi_defect_grade TEXT NOT NULL,
                    aoi_workstation TEXT NOT NULL,
                    aoi_takt_time REAL NULL,
                    aoi_abnormal_kind INTEGER NOT NULL,
                    camera_log_path TEXT NOT NULL,
                    otp_defect_code TEXT NOT NULL,
                    otp_defect_value TEXT NOT NULL,
                    test_result TEXT NOT NULL,
                    roi_location TEXT NOT NULL,
                    defect_codes TEXT NOT NULL,
                    mes_result TEXT NOT NULL,
                    mes_transaction_time TEXT NOT NULL,
                    source_file TEXT NOT NULL,
                    aoi_defects_json TEXT NULL,
                    UNIQUE(machine, panel_name, timestamp_ticks)
                );
                CREATE TRIGGER tr_reject_schema_version_insert
                BEFORE INSERT ON schema_meta
                WHEN NEW.key = 'schema_version'
                BEGIN
                    SELECT RAISE(ABORT, 'Unnecessary schema_version insert');
                END;
                CREATE TRIGGER tr_reject_schema_version_update
                BEFORE UPDATE ON schema_meta
                WHEN NEW.key = 'schema_version'
                BEGIN
                    SELECT RAISE(ABORT, 'Unnecessary schema_version update');
                END;
                """;
            await v2Cmd.ExecuteNonQueryAsync();
        }

        var storeC = Track(new SqliteHistoryStore(dbPathC));
        IReadOnlyList<UnloadRecordInfo> v2Runs = await storeC.QueryUnloadRunsByPanelAsync(null, "PANEL-NONE", 20);
        Assert.Empty(v2Runs);

        using (var verifyV2Conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPathC,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString()))
        {
            await verifyV2Conn.OpenAsync();
            using var idxCmd = verifyV2Conn.CreateCommand();
            idxCmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = 'idx_unload_panel_ts';";
            long idxCount = Convert.ToInt64(await idxCmd.ExecuteScalarAsync());
            Assert.Equal(1L, idxCount);
        }
    }

    [Fact]
    public async Task SqliteHistoryStore_FlushAsync_TruncatesWalWhenNoReaders_AndSetsJournalSizeLimit()
    {
        string dir = CreateTempDir();
        string dbPath = Path.Combine(dir, "history.db");
        var store = Track(new SqliteHistoryStore(dbPath));

        DateTime baseTime = DateTime.Now;
        var batch = new List<UnitRecord>(300);
        for (int i = 0; i < 300; i++)
        {
            batch.Add(CreateUnit("EQP1", baseTime.AddSeconds(i), $"PANEL-{i:D4}", $"PM{i:D4}"));
        }

        await store.UpsertUnitsAsync(batch);

        string walPath = dbPath + "-wal";
        Assert.True(File.Exists(walPath));
        Assert.True(new FileInfo(walPath).Length > 0);

        await store.FlushAsync();

        using (var conn = await store.OpenConfiguredConnectionAsync(CancellationToken.None))
        {
            using var pragmaCmd = conn.CreateCommand();
            pragmaCmd.CommandText = "PRAGMA journal_size_limit;";
            long limit = Convert.ToInt64(await pragmaCmd.ExecuteScalarAsync());
            Assert.Equal(67108864L, limit);
        }

        bool walTruncated = !File.Exists(walPath) || new FileInfo(walPath).Length == 0;
        Assert.True(walTruncated, $"Expected WAL file to be absent or 0 bytes after FlushAsync, found length={(File.Exists(walPath) ? new FileInfo(walPath).Length : -1)}.");

        // External connection holding a real SQLite read transaction while _activeReaders == 0:
        // FlushAsync must detect contention immediately (without stalling 5s on busy_timeout),
        // fall back to PASSIVE, and leave the WAL untruncated.
        await store.UpsertUnitsAsync([CreateUnit("EQP1", baseTime.AddSeconds(1000), "PANEL-EXT-READ", "PM-EXT")]);
        Assert.True(new FileInfo(walPath).Length > 0);

        using (var extReadConn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString()))
        {
            await extReadConn.OpenAsync();
            using var readTx = extReadConn.BeginTransaction();
            using var readCmd = extReadConn.CreateCommand();
            readCmd.Transaction = readTx;
            readCmd.CommandText = "SELECT COUNT(*) FROM units;";
            long count = Convert.ToInt64(await readCmd.ExecuteScalarAsync());
            Assert.True(count >= 300);

            var swExtRead = Stopwatch.StartNew();
            await store.FlushAsync();
            swExtRead.Stop();

            Assert.True(
                swExtRead.Elapsed < TimeSpan.FromMilliseconds(1500),
                $"Expected FlushAsync with external SQLite read transaction to fall back to PASSIVE immediately (< 1.5s), actual: {swExtRead.Elapsed.TotalMilliseconds:F0}ms.");
            Assert.True(
                File.Exists(walPath) && new FileInfo(walPath).Length > 0,
                "Expected WAL not to be truncated while external SQLite read transaction holds a snapshot.");

            // Also test tracked reader scope + active SQLite read transaction.
            using (await store.EnterReadScopeAsync(CancellationToken.None))
            {
                var swTrackedRead = Stopwatch.StartNew();
                await store.FlushAsync();
                swTrackedRead.Stop();

                Assert.True(
                    swTrackedRead.Elapsed < TimeSpan.FromMilliseconds(1500),
                    $"Expected FlushAsync inside EnterReadScopeAsync to complete via PASSIVE quickly (< 1.5s), actual: {swTrackedRead.Elapsed.TotalMilliseconds:F0}ms.");
            }

            readTx.Rollback();
        }

        // Once the external reader ends, FlushAsync truncates the WAL cleanly.
        await store.FlushAsync();
        bool walTruncatedAfterReader = !File.Exists(walPath) || new FileInfo(walPath).Length == 0;
        Assert.True(walTruncatedAfterReader, "Expected WAL to truncate after external read transaction closed.");
    }

    [Fact]
    public void SqliteHistoryStore_ResolveDatabasePathCore_RedirectsReadOnlyDirAndUncJunction()
    {
        string localRoot = CreateTempDir();

        string readOnlyResolved = SqliteHistoryStore.ResolveDatabasePathCore(
            localRoot,
            canWriteLocalDir: _ => false,
            resolveLinkTarget: _ => null,
            out bool readOnlyRedirected);
        Assert.True(readOnlyRedirected);
        Assert.EndsWith(Path.Combine("OTPSoftware", "data", "otp-history.db"), readOnlyResolved, StringComparison.OrdinalIgnoreCase);

        string junctionResolved = SqliteHistoryStore.ResolveDatabasePathCore(
            localRoot,
            canWriteLocalDir: _ => true,
            resolveLinkTarget: _ => @"\\192.168.3.206\share\app",
            out bool junctionRedirected);
        Assert.True(junctionRedirected);
        Assert.EndsWith(Path.Combine("OTPSoftware", "data", "otp-history.db"), junctionResolved, StringComparison.OrdinalIgnoreCase);

        SqliteHistoryStore.ResolveDatabasePathCore(
            @"\??\UNC\192.168.3.206\share\app",
            canWriteLocalDir: _ => true,
            resolveLinkTarget: _ => null,
            out bool ntUncRedirected);
        Assert.True(ntUncRedirected);

        SqliteHistoryStore.ResolveDatabasePathCore(
            localRoot,
            canWriteLocalDir: _ => true,
            resolveLinkTarget: _ => @"\??\UNC\192.168.3.206\share\app",
            out bool ntUncJunctionRedirected);
        Assert.True(ntUncJunctionRedirected);

        SqliteHistoryStore.ResolveDatabasePathCore(
            @"\??\Volume{11111111-1111-1111-1111-111111111111}\app",
            canWriteLocalDir: _ => true,
            resolveLinkTarget: _ => null,
            out bool ntVolumeRedirected);
        Assert.True(ntVolumeRedirected);

        string ntLocalResolved = SqliteHistoryStore.ResolveDatabasePathCore(
            @"\??\C:\WritableApp",
            canWriteLocalDir: _ => true,
            resolveLinkTarget: _ => null,
            out bool ntLocalRedirected);
        Assert.False(ntLocalRedirected);
        Assert.Equal(@"C:\WritableApp\data\otp-history.db", ntLocalResolved);

        string localResolved = SqliteHistoryStore.ResolveDatabasePathCore(
            localRoot,
            canWriteLocalDir: _ => true,
            resolveLinkTarget: _ => null,
            out bool localRedirected);
        Assert.False(localRedirected);
        Assert.Equal(Path.Combine(Path.GetFullPath(localRoot), "data", "otp-history.db"), localResolved);

        Assert.True(SqliteHistoryStore.IsDisallowedDriveType(DriveType.Network));
        Assert.True(SqliteHistoryStore.IsDisallowedDriveType(DriveType.CDRom));
        Assert.True(SqliteHistoryStore.IsDisallowedDriveType(DriveType.Unknown));
        Assert.False(SqliteHistoryStore.IsDisallowedDriveType(DriveType.Fixed));

        // Finding 2: Local symlink on appRoot (or ancestor) must NOT skip UNC check on data\ or target\data\.
        string localRootWithUncData = Path.Combine(localRoot, "app-local-link");
        string dataChildPath = Path.Combine(localRootWithUncData, "data");
        SqliteHistoryStore.ResolveDatabasePathCore(
            localRootWithUncData,
            canWriteLocalDir: _ => true,
            resolveLinkTarget: path =>
            {
                if (string.Equals(path, localRootWithUncData, StringComparison.OrdinalIgnoreCase))
                    return @"D:\LocalApps\App";
                if (string.Equals(path, dataChildPath, StringComparison.OrdinalIgnoreCase))
                    return @"\\192.168.3.206\share\data";
                return null;
            },
            out bool uncDataChildRedirected);
        Assert.True(uncDataChildRedirected);

        SqliteHistoryStore.ResolveDatabasePathCore(
            localRootWithUncData,
            canWriteLocalDir: _ => true,
            resolveLinkTarget: path =>
            {
                if (string.Equals(path, localRootWithUncData, StringComparison.OrdinalIgnoreCase))
                    return @"D:\LocalApps\App";
                if (string.Equals(path, @"D:\LocalApps\App\data", StringComparison.OrdinalIgnoreCase))
                    return @"\\192.168.3.206\share\rebased-data";
                return null;
            },
            out bool rebasedUncDataRedirected);
        Assert.True(rebasedUncDataRedirected);

        // Finding 3: Iterative hop resolution catches multi-hop UNC chains and cyclic symlinks.
        string multiHopLink = Path.Combine(localRoot, "hop1");
        SqliteHistoryStore.ResolveDatabasePathCore(
            multiHopLink,
            canWriteLocalDir: _ => true,
            resolveLinkTarget: path =>
            {
                if (string.Equals(path, multiHopLink, StringComparison.OrdinalIgnoreCase))
                    return @"C:\Temp\hop2";
                if (string.Equals(path, @"C:\Temp\hop2", StringComparison.OrdinalIgnoreCase))
                    return @"\\192.168.3.206\share\final";
                return null;
            },
            out bool multiHopUncRedirected);
        Assert.True(multiHopUncRedirected);

        string cycleA = Path.Combine(localRoot, "cycleA");
        string cycleB = Path.Combine(localRoot, "cycleB");
        SqliteHistoryStore.ResolveDatabasePathCore(
            cycleA,
            canWriteLocalDir: _ => true,
            resolveLinkTarget: path =>
            {
                if (string.Equals(path, cycleA, StringComparison.OrdinalIgnoreCase))
                    return cycleB;
                if (string.Equals(path, cycleB, StringComparison.OrdinalIgnoreCase))
                    return cycleA;
                return null;
            },
            out bool cycleRedirected);
        Assert.True(cycleRedirected);

        // Fix Round 2: Top-down traversal inspects shallowest ancestor first and short-circuits on UNC
        // before child segments (SubApp or SubApp\data) are ever queried/opened.
        var queriedTopDown = new List<string>();
        SqliteHistoryStore.ResolveDatabasePathCore(
            @"C:\ParentUnc\SubApp",
            canWriteLocalDir: _ => true,
            resolveLinkTarget: path =>
            {
                queriedTopDown.Add(path);
                return string.Equals(path, @"C:\ParentUnc", StringComparison.OrdinalIgnoreCase)
                    ? @"\\192.168.3.206\share"
                    : null;
            },
            out bool parentUncRedirected);
        Assert.True(parentUncRedirected);
        Assert.Equal([@"C:\ParentUnc"], queriedTopDown);

        // Local parent symlink rebases and validates D:\RebasedTarget\SubApp before descending past C:\LocalParent.
        var queriedRebased = new List<string>();
        SqliteHistoryStore.ResolveDatabasePathCore(
            @"C:\LocalParent\SubApp",
            canWriteLocalDir: _ => true,
            resolveLinkTarget: path =>
            {
                queriedRebased.Add(path);
                if (string.Equals(path, @"C:\LocalParent", StringComparison.OrdinalIgnoreCase))
                    return @"D:\RebasedTarget";
                if (string.Equals(path, @"D:\RebasedTarget\SubApp", StringComparison.OrdinalIgnoreCase))
                    return @"\\192.168.3.206\share\sub";
                return null;
            },
            out bool rebasedBeforeDescendRedirected);
        Assert.True(rebasedBeforeDescendRedirected);
        Assert.DoesNotContain(@"C:\LocalParent\SubApp", queriedRebased, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain(@"C:\LocalParent\SubApp\data", queriedRebased, StringComparer.OrdinalIgnoreCase);
        Assert.Equal([@"C:\LocalParent", @"D:\RebasedTarget", @"D:\RebasedTarget\SubApp"], queriedRebased);
    }

    [Fact]
    public async Task HistoryPersistenceCoordinator_FlushAndDispose_RespectsSingleSharedDeadlineBudget()
    {
        var upsertEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var upsertCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken capturedWorkerCt = default;
        Exception? lateWorkerException = null;

        var store = new SlowMockHistoryStore(async (units, ct) =>
        {
            _ = units;
            capturedWorkerCt = ct;
            upsertEntered.TrySetResult();
            try
            {
                // Ignore cancellation for 3 seconds to simulate a blocking synchronous/IO operation.
                await Task.Delay(TimeSpan.FromSeconds(3), CancellationToken.None);

                // Even after FlushAndDisposeAsync returned at < 1.2s, the CTS must remain undisposed
                // until the worker task completes cleanly (no ObjectDisposedException).
                WaitHandle waitHandle = ct.WaitHandle;
                GC.KeepAlive(waitHandle);
                ct.ThrowIfCancellationRequested();
            }
            catch (ObjectDisposedException ex)
            {
                lateWorkerException = ex;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Expected once CTS is cancelled, without ObjectDisposedException.
            }
            catch (Exception ex)
            {
                lateWorkerException = ex;
            }
            finally
            {
                upsertCompleted.TrySetResult();
            }
        });

        var logger = new ErrorLoggerService(CreateTempDir());
        var coordinator = Track(new HistoryPersistenceCoordinator(store, logger));
        coordinator.EnqueueUnits([CreateUnit("EQP1", DateTime.Now, "PANEL-SLOW", "PM1")]);

        await upsertEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var sw = Stopwatch.StartNew();
        await coordinator.FlushAndDisposeAsync(TimeSpan.FromMilliseconds(350));
        sw.Stop();

        Assert.True(
            sw.Elapsed < TimeSpan.FromMilliseconds(1200),
            $"Expected FlushAndDisposeAsync(350ms) to complete in < 1.2s, actual: {sw.Elapsed.TotalMilliseconds:F0}ms.");
        Assert.Equal(1, store.DisposeCount);
        Assert.Equal(0, store.FlushCount);

        await upsertCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(lateWorkerException);
        Assert.True(capturedWorkerCt.IsCancellationRequested);

        // Once the late worker exits, the deferred ContinueWith disposes _workerCts cleanly.
        bool ctsDisposed = await WaitUntilAsync(() => IsTokenSourceDisposed(capturedWorkerCt), TimeSpan.FromSeconds(2));
        Assert.True(ctsDisposed, "Expected coordinator to dispose _workerCts after late worker completed.");
    }

    [Fact]
    public async Task SqliteHistoryStore_DisposeWithTimeout_AndCoordinatorSharedBudget_BoundBlockedSqliteShutdown()
    {
        string dir = CreateTempDir();
        string dbPath = Path.Combine(dir, "locked-shutdown.db");

        // Pre-initialize DB and store cleanly before acquiring external SQLite write lock.
        var realStore = Track(new SqliteHistoryStore(dbPath));
        await realStore.UpsertUnitsAsync([CreateUnit("EQP1", DateTime.Now, "INIT-1", "PM1")]);
        await realStore.FlushAsync();

        var logger = new ErrorLoggerService(CreateTempDir());
        var coordinator = Track(new HistoryPersistenceCoordinator(realStore, logger));
        await coordinator.TriggerPurgeIfDueAsync();

        // Hold an exclusive SQLite write lock so any new UpsertUnitsAsync blocks on busy_timeout inside _writeGate.
        using var lockConn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        }.ToString());
        await lockConn.OpenAsync();
        using var beginCmd = lockConn.CreateCommand();
        beginCmd.CommandText = "BEGIN IMMEDIATE;";
        await beginCmd.ExecuteNonQueryAsync();

        try
        {
            coordinator.EnqueueUnits([CreateUnit("EQP1", DateTime.Now, "BLOCKED-1", "PM1")]);
            Assert.True(
                await WaitUntilAsync(() => realStore.IsWriteGateHeldForTest, TimeSpan.FromSeconds(5)),
                "Expected coordinator worker to acquire _writeGate and contend on SQLite lock before shutdown.");

            var sw = Stopwatch.StartNew();
            await coordinator.FlushAndDisposeAsync(TimeSpan.FromMilliseconds(350));
            sw.Stop();

            Assert.True(
                sw.Elapsed < TimeSpan.FromMilliseconds(3500),
                $"Expected real SqliteHistoryStore shutdown to obey shared deadline well below 5s SQLite busy_timeout, actual: {sw.Elapsed.TotalMilliseconds:F0}ms.");
        }
        finally
        {
            using var rollbackCmd = lockConn.CreateCommand();
            rollbackCmd.CommandText = "ROLLBACK;";
            await rollbackCmd.ExecuteNonQueryAsync();
            Assert.True(
                await WaitUntilAsync(() => !realStore.IsWriteGateHeldForTest, TimeSpan.FromSeconds(5)),
                "Expected blocked worker to release _writeGate after ROLLBACK.");
        }

        // Also test DisposeWithTimeout directly when an active reader scope holds _activeReaders > 0.
        string dbPath2 = Path.Combine(dir, "reader-timeout.db");
        var directStore = Track(new SqliteHistoryStore(dbPath2));
        await directStore.UpsertUnitsAsync([CreateUnit("EQP1", DateTime.Now, "READER-TIMEOUT", "PM2")]);

        using (await directStore.EnterReadScopeAsync(CancellationToken.None))
        {
            var swDirect = Stopwatch.StartNew();
            directStore.DisposeWithTimeout(TimeSpan.FromMilliseconds(150));
            swDirect.Stop();

            Assert.True(
                swDirect.Elapsed < TimeSpan.FromMilliseconds(3500),
                $"Expected DisposeWithTimeout(150ms) to finish well below 5s SQLite busy_timeout, actual: {swDirect.Elapsed.TotalMilliseconds:F0}ms.");
        }

        // Finding 1: When !drainedCleanly and remainingBudget hits 0ms, coordinator grants MinimumInFlightStoreDisposeTimeout (250ms)
        // so an in-flight write releasing shortly after ForceCancelWaitTimeout finishes cleanly before DisposeWithTimeout exits.
        string dbPath3 = Path.Combine(dir, "inflight-floor.db");
        var floorStore = Track(new SqliteHistoryStore(dbPath3));
        await floorStore.UpsertUnitsAsync([CreateUnit("EQP1", DateTime.Now, "SEED-FLOOR", "PM0")]);
        await floorStore.FlushAsync();

        var floorLogger = new ErrorLoggerService(CreateTempDir());
        var floorCoordinator = Track(new HistoryPersistenceCoordinator(floorStore, floorLogger));
        await floorCoordinator.TriggerPurgeIfDueAsync();

        using var lockConn3 = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath3,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        }.ToString());
        await lockConn3.OpenAsync();
        using (var beginCmd3 = lockConn3.CreateCommand())
        {
            beginCmd3.CommandText = "BEGIN IMMEDIATE;";
            await beginCmd3.ExecuteNonQueryAsync();
        }

        floorCoordinator.EnqueueUnits([CreateUnit("EQP1", DateTime.Now.AddSeconds(1), "INFLIGHT-FLOOR-1", "PM1")]);
        Assert.True(
            await WaitUntilAsync(() => floorStore.IsWriteGateHeldForTest, TimeSpan.FromSeconds(5)),
            "Expected floor coordinator worker to acquire _writeGate and block on SQLite lock.");

        // Release lock after 680ms (~130ms into the 250ms MinimumInFlightStoreDisposeTimeout window after 50ms + 500ms budget).
        Task releaseLockTask = Task.Run(async () =>
        {
            await Task.Delay(680);
            using var rollbackCmd3 = lockConn3.CreateCommand();
            rollbackCmd3.CommandText = "ROLLBACK;";
            await rollbackCmd3.ExecuteNonQueryAsync();
        });

        var swFloor = Stopwatch.StartNew();
        await floorCoordinator.FlushAndDisposeAsync(TimeSpan.FromMilliseconds(50));
        swFloor.Stop();
        await releaseLockTask;

        // Without the 250ms MinimumInFlightStoreDisposeTimeout floor, 0ms DisposeWithTimeout returns at ~550ms (< 600ms).
        // With the 250ms floor, DisposeWithTimeout waits for the write gate to unwind after 680ms (~700-900ms, < 3.5s).
        Assert.True(
            swFloor.Elapsed >= TimeSpan.FromMilliseconds(640) && swFloor.Elapsed < TimeSpan.FromMilliseconds(3500),
            $"Expected FlushAndDisposeAsync(50ms) with !drainedCleanly to apply 250ms floor (>= 640ms and < 3.5s), actual: {swFloor.Elapsed.TotalMilliseconds:F0}ms.");

        using var verifyFloorStore = new SqliteHistoryStore(dbPath3);
        var persistedUnits = await verifyFloorStore.QueryUnitsAsync(null, null, null);
        // Because FlushAndDisposeAsync(50ms) cancelled _workerCts before the 680ms ROLLBACK, UpsertUnitsAsync
        // rolls back INFLIGHT-FLOOR-1 at tx.CommitAsync(token) cleanly while preserving SEED-FLOOR without corruption.
        var onlySeed = Assert.Single(persistedUnits);
        Assert.Equal("SEED-FLOOR", onlySeed.PanelName);
    }

    private static bool IsTokenSourceDisposed(CancellationToken ct)
    {
        try
        {
            _ = ct.WaitHandle;
            return false;
        }
        catch (ObjectDisposedException)
        {
            return true;
        }
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!predicate())
        {
            if (DateTime.UtcNow >= deadline)
                return false;

            await Task.Delay(20).ConfigureAwait(false);
        }

        return true;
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

    private sealed class SlowMockHistoryStore(Func<IReadOnlyList<UnitRecord>, CancellationToken, Task> onUpsertUnitsAsync)
        : IHistoryStore
    {
        private int _flushCount;
        private int _disposeCount;

        public int FlushCount => Volatile.Read(ref _flushCount);
        public int DisposeCount => Volatile.Read(ref _disposeCount);

        public Task UpsertUnitsAsync(IReadOnlyList<UnitRecord> units, CancellationToken ct = default) =>
            onUpsertUnitsAsync(units, ct);

        public Task UpsertUnloadRunsAsync(IReadOnlyList<UnloadRecordInfo> runs, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task<IReadOnlyList<UnitRecord>> QueryUnitsAsync(
            IReadOnlyList<string>? machines,
            DateTime? startTime,
            DateTime? endTime,
            int maxRows = 0,
            CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<UnitRecord>>([]);

        public Task<IReadOnlyList<UnloadRecordInfo>> QueryUnloadRunsAsync(
            IReadOnlyList<string>? machines,
            DateTime? startTime,
            DateTime? endTime,
            CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<UnloadRecordInfo>>([]);

        public Task<IReadOnlyList<UnloadRecordInfo>> QueryUnloadRunsByPanelAsync(
            string? machine,
            string panelName,
            int maxRuns = 20,
            CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<UnloadRecordInfo>>([]);

        public Task<HistoryPurgeResult> PurgeExpiredAsync(DateTime? asOfLocal = null, CancellationToken ct = default) =>
            Task.FromResult(new HistoryPurgeResult(0, 0, DateTime.Now));

        public Task FlushAsync(CancellationToken ct = default)
        {
            Interlocked.Increment(ref _flushCount);
            return Task.CompletedTask;
        }

        public void Dispose() => Interlocked.Increment(ref _disposeCount);
    }

    [Fact]
    public async Task SqliteHistoryStore_QueryUnitsAndQueryUnloadRuns_UseCoveringTimestampIdIndexesWithoutTempBTreeOrDeadIndex()
    {
        string dir = CreateTempDir();
        string dbPath = Path.Combine(dir, "history-plan.db");
        var store = Track(new SqliteHistoryStore(dbPath));
        DateTime ts = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Local);

        await store.UpsertUnitsAsync([CreateUnit("EQP1", ts, "P1", "PM1")]);
        await store.UpsertUnloadRunsAsync([new UnloadRecordInfo
        {
            Machine = "EQP1",
            PanelName = "P1",
            Timestamp = ts,
            AoiResult = "OK",
            MesResult = "Successful"
        }]);

        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        await conn.OpenAsync();

        using (var idxCmd = conn.CreateCommand())
        {
            idxCmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'index' AND name IN ('idx_unload_machine_panel', 'idx_unload_ts_machine', 'idx_units_ts_source');";
            using var r = await idxCmd.ExecuteReaderAsync();
            Assert.False(await r.ReadAsync(), "Legacy redundant/suboptimal indexes should be dropped.");
        }

        string[] plansToCheck =
        [
            "EXPLAIN QUERY PLAN SELECT source, timestamp_ticks, pmnt, panel_name, blu_name, errors_text, mes_result FROM units WHERE timestamp_ticks >= 1 AND source COLLATE NOCASE IN ('EQP1', 'EQP2') ORDER BY timestamp_ticks ASC, id ASC;",
            "EXPLAIN QUERY PLAN SELECT source, timestamp_ticks, pmnt, panel_name, blu_name, errors_text, mes_result FROM units WHERE timestamp_ticks >= 1 ORDER BY timestamp_ticks DESC, id DESC LIMIT 100;",
            "EXPLAIN QUERY PLAN SELECT machine, panel_name, timestamp_ticks, otp_total_time_ms, aoi_result, aoi_defect_code, aoi_defect_grade, aoi_workstation, aoi_takt_time, aoi_abnormal_kind, camera_log_path, otp_defect_code, otp_defect_value, test_result, roi_location, defect_codes, mes_result, mes_transaction_time, source_file, aoi_defects_json FROM unload_runs WHERE timestamp_ticks >= 1 AND machine COLLATE NOCASE IN ('EQP1', 'EQP2') ORDER BY timestamp_ticks ASC, id ASC;",
            "EXPLAIN QUERY PLAN SELECT machine, panel_name, timestamp_ticks, otp_total_time_ms, aoi_result, aoi_defect_code, aoi_defect_grade, aoi_workstation, aoi_takt_time, aoi_abnormal_kind, camera_log_path, otp_defect_code, otp_defect_value, test_result, roi_location, defect_codes, mes_result, mes_transaction_time, source_file, aoi_defects_json FROM unload_runs WHERE timestamp_ticks >= 1 AND machine COLLATE NOCASE IN ('EQP1', 'EQP2') ORDER BY timestamp_ticks DESC, id DESC LIMIT 100;"
        ];

        foreach (string sql in plansToCheck)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            var planLines = new List<string>();
            using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                planLines.Add(reader.GetString(3));
            }
            string plan = string.Join(" | ", planLines);
            Assert.DoesNotContain("USE TEMP B-TREE", plan, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("idx_unload_machine_panel", plan, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("SCAN units", plan, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("SCAN unload_runs", plan, StringComparison.OrdinalIgnoreCase);
        }
    }
}
