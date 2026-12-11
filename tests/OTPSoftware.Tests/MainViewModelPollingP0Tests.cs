using System.IO;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using OTPSoftware.App.Interfaces;
using OTPSoftware.App.Services;
using OTPSoftware.App.ViewModels;
using OTPSoftware.Core.Display;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;
using OTPSoftware.Core.Services;
using Xunit;

namespace OTPSoftware.Tests;

public sealed class MainViewModelPollingP0Tests : IDisposable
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

        SqliteConnection.ClearAllPools();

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
        string dir = Path.Combine(Path.GetTempPath(), "OTP_P0_T5_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    private T Track<T>(T disposable) where T : IDisposable
    {
        _disposables.Add(disposable);
        return disposable;
    }

    private static string BuildOtpBlock(string panelName, int sequence)
    {
        DateTime ts = DateTime.Today.AddHours(-1).AddSeconds(sequence);
        string stamp = ts.ToString("yyyy-MM-dd HH:mm:ss");
        return
            $"[{stamp}.000] [GovionLogger.cpp:100] START***\r\n" +
            $"[{stamp}.100] [GovionLogger.cpp:101] PANELNAME:{panelName}\r\n" +
            $"[{stamp}.200] [GovionLogger.cpp:102] END***\r\n";
    }

    private static string BuildUnloadLine(string panelName, int sequence)
    {
        DateTime ts = DateTime.Today.AddHours(-1).AddSeconds(sequence);
        string stamp = ts.ToString("yyyy-MM-dd HH:mm:ss");
        return $"[{stamp}.500] Send UI information:{{\"panelName\":\"{panelName}\",\"otp\":{{\"totalTime\":100.5}},\"aoi\":{{\"result\":\"OK\"}}}}\r\n";
    }

    private static void WriteMachineSettings(string rootDir, string otpPath, string unloadPath, string mesPath)
    {
        string configDir = Path.Combine(rootDir, "config");
        Directory.CreateDirectory(configDir);
        var payload = new
        {
            machines = new[]
            {
                new
                {
                    name = "EQP1",
                    enabled = true,
                    logPath = otpPath,
                    unloadLogPath = unloadPath,
                    mesLogPath = mesPath,
                    images = Array.Empty<object>()
                }
            }
        };
        File.WriteAllText(
            Path.Combine(configDir, "settings.json"),
            JsonSerializer.Serialize(payload),
            Encoding.UTF8);
    }

    private MainViewModel CreateMainViewModel(string rootDir, SqliteHistoryStore historyStore)
    {
        var vm = Track(new MainViewModel(
            appRootDir: rootDir,
            dialogService: new StubDialogService(),
            localizationService: new LocalizationService("en"),
            historyStore: historyStore,
            enableHistoryPersistence: true));
        vm.PersistUserStateOnClose = false;
        vm.UiDispatcherOverride = WpfStaTestHelper.Dispatcher;
        return vm;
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

    [Fact]
    public async Task CompleteRealtimePoll_QueuedBatchNotDiscardedWhenLaterPollSetsStateErrorText()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            string dir = CreateTempDir();
            string otpPath = Path.Combine(dir, "OTP_1.log");
            string unloadPath = Path.Combine(dir, "UnLoad_1.log");
            string mesPath = Path.Combine(dir, "MES_1.log");
            string dbPath = Path.Combine(dir, "data", "otp-history.db");
            Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);

            File.WriteAllText(otpPath, BuildOtpBlock("PANEL_INIT", 1), Encoding.UTF8);
            WriteMachineSettings(dir, otpPath, unloadPath, mesPath);

            var store = Track(new SqliteHistoryStore(dbPath));
            var vm = CreateMainViewModel(dir, store);

            await vm.LoadLogsAsync();
            Assert.Single(vm.DisplayState.AllUnits);

            LogTailState tailState = vm.EnsureTailStateForMachine(vm.MachineRows[0])!;
            File.AppendAllText(otpPath, BuildOtpBlock("PANEL_QUEUED_OK", 2), Encoding.UTF8);

            IReadOnlyList<MachineTailReadResult> poll1Results =
                await vm.BackgroundMonitor.PollMachinesTailAsync([tailState], timeoutSec: 5);
            MachineTailReadResult healthyResult = Assert.Single(poll1Results);
            Assert.Single(healthyResult.Units);
            Assert.NotNull(healthyResult.Snapshot);
            long expectedHealthyOffset = healthyResult.Snapshot!.SafeCheckpointOffset;

            using (vm.EnterBusyScope())
            {
                vm.CompleteRealtimePoll(poll1Results);

                // Simulate a later background poll failing and mutating the live LogTailState.
                tailState.ErrorText = "Simulated later SMB timeout";
                tailState.Offset += 4096;
                tailState.SafeCheckpointOffset += 4096;
            }

            Assert.Contains(vm.DisplayState.AllUnits, u => u.PanelName == "PANEL_QUEUED_OK");

            vm.Dispose();
            SqliteConnection.ClearAllPools();

            using var verifyStore = new SqliteHistoryStore(dbPath);
            IReadOnlyList<UnitRecord> persistedUnits = await verifyStore.QueryUnitsAsync(null, null, null);
            Assert.Contains(persistedUnits, u => u.PanelName == "PANEL_QUEUED_OK");

            IReadOnlyList<SyncCheckpoint> cps = await verifyStore.QuerySyncCheckpointsAsync(["EQP1"]);
            SyncCheckpoint otpCp = Assert.Single(cps, cp => cp.StreamKind == "otp");
            Assert.Equal(expectedHealthyOffset, otpCp.ByteOffset);
        });
    }

    [Fact]
    public async Task CompleteRealtimePoll_WhenPendingChannelOverflows64Batches_MarksOtpStreamDirtyAndBlocksCheckpoint()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            string dir = CreateTempDir();
            string otpPath = Path.Combine(dir, "OTP_1.log");
            string unloadPath = Path.Combine(dir, "UnLoad_1.log");
            string mesPath = Path.Combine(dir, "MES_1.log");
            string dbPath = Path.Combine(dir, "data", "otp-history.db");
            Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);

            File.WriteAllText(otpPath, BuildOtpBlock("PANEL_BASE", 0), Encoding.UTF8);
            WriteMachineSettings(dir, otpPath, unloadPath, mesPath);

            var store = Track(new SqliteHistoryStore(dbPath));
            var vm = CreateMainViewModel(dir, store);

            await vm.LoadLogsAsync();
            long initialOffset = new FileInfo(otpPath).Length;

            LogTailState tailState = vm.EnsureTailStateForMachine(vm.MachineRows[0])!;
            int overflowCount = MainViewModel.MaxPendingRealtimeBatches + 1;

            using (vm.EnterBusyScope())
            {
                for (int i = 1; i <= overflowCount; i++)
                {
                    File.AppendAllText(otpPath, BuildOtpBlock($"PANEL_RT_{i:D3}", i), Encoding.UTF8);
                    IReadOnlyList<MachineTailReadResult> pollResults =
                        await vm.BackgroundMonitor.PollMachinesTailAsync([tailState], timeoutSec: 5);
                    vm.CompleteRealtimePoll(pollResults);
                }

                Assert.True(vm.HistoryCoordinator.IsStreamDirty("otp"));
            }

            Assert.True(vm.HistoryCoordinator.IsStreamDirty("otp"));

            // Releasing BusyScope flushes the surviving pending batches; newest unit is persisted,
            // while the OTP checkpoint MUST remain pinned at initialOffset because overflow dirtied the stream.
            vm.Dispose();
            SqliteConnection.ClearAllPools();

            using var verifyStore = new SqliteHistoryStore(dbPath);
            IReadOnlyList<UnitRecord> persistedUnits = await verifyStore.QueryUnitsAsync(null, null, null);
            Assert.Contains(persistedUnits, u => u.PanelName == $"PANEL_RT_{overflowCount:D3}");

            IReadOnlyList<SyncCheckpoint> cps = await verifyStore.QuerySyncCheckpointsAsync(["EQP1"]);
            SyncCheckpoint otpCp = Assert.Single(cps, cp => cp.StreamKind == "otp");
            Assert.Equal(initialOffset, otpCp.ByteOffset);
        });
    }

    [Fact]
    public async Task CompleteUnloadRealtimePoll_WhenPendingChannelOverflows64Batches_MarksUnloadStreamDirtyAndBlocksCheckpoint()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            string dir = CreateTempDir();
            string otpPath = Path.Combine(dir, "OTP_1.log");
            string unloadPath = Path.Combine(dir, "UnLoad_1.log");
            string mesPath = Path.Combine(dir, "MES_1.log");
            string dbPath = Path.Combine(dir, "data", "otp-history.db");
            Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);

            File.WriteAllText(otpPath, BuildOtpBlock("PANEL_BASE", 0), Encoding.UTF8);
            File.WriteAllText(unloadPath, BuildUnloadLine("PANEL_BASE", 0), Encoding.UTF8);
            WriteMachineSettings(dir, otpPath, unloadPath, mesPath);

            var store = Track(new SqliteHistoryStore(dbPath));
            var vm = CreateMainViewModel(dir, store);

            await vm.LoadLogsAsync();
            long initialUnloadOffset = new FileInfo(unloadPath).Length;

            LogTailState unloadTailState = vm.EnsureUnloadTailStateForMachine(vm.MachineRows[0])!;
            int overflowCount = MainViewModel.MaxPendingRealtimeBatches + 1;

            using (vm.EnterBusyScope())
            {
                for (int i = 1; i <= overflowCount; i++)
                {
                    File.AppendAllText(unloadPath, BuildUnloadLine($"PANEL_U_{i:D3}", i), Encoding.UTF8);
                    IReadOnlyList<MachineUnloadReadResult> unloadResults =
                        await vm.BackgroundMonitor.PollUnloadTailAsync([unloadTailState], timeoutSec: 5);
                    vm.CompleteUnloadRealtimePoll(unloadResults);
                }

                Assert.True(vm.HistoryCoordinator.IsStreamDirty("unload"));
            }

            Assert.True(vm.HistoryCoordinator.IsStreamDirty("unload"));

            vm.Dispose();
            SqliteConnection.ClearAllPools();

            using var verifyStore = new SqliteHistoryStore(dbPath);
            IReadOnlyList<UnloadRecordInfo> persistedUnloads = await verifyStore.QueryUnloadRunsAsync(null, null, null);
            Assert.Contains(persistedUnloads, r => r.PanelName == $"PANEL_U_{overflowCount:D3}");

            IReadOnlyList<SyncCheckpoint> cps = await verifyStore.QuerySyncCheckpointsAsync(["EQP1"]);
            SyncCheckpoint unloadCp = Assert.Single(cps, cp => cp.StreamKind == "unload");
            Assert.Equal(initialUnloadOffset, unloadCp.ByteOffset);
        });
    }

    [Fact]
    public async Task LoadLogsAsync_AfterReadPhaseCorruptionRebuild_CommitsCheckpointsToNewDatabaseGeneration()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            string dir = CreateTempDir();
            string otpPath = Path.Combine(dir, "OTP_1.log");
            string unloadPath = Path.Combine(dir, "UnLoad_1.log");
            string mesPath = Path.Combine(dir, "MES_1.log");
            string dbPath = Path.Combine(dir, "data", "otp-history.db");
            Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);

            File.WriteAllText(otpPath, BuildOtpBlock("PANEL_001", 1) + BuildOtpBlock("PANEL_002", 2), Encoding.UTF8);
            File.WriteAllText(unloadPath, BuildUnloadLine("PANEL_001", 1), Encoding.UTF8);
            WriteMachineSettings(dir, otpPath, unloadPath, mesPath);

            var store = Track(new SqliteHistoryStore(dbPath));
            var vm = CreateMainViewModel(dir, store);

            await vm.LoadLogsAsync();
            long genBefore = store.DatabaseGeneration;
            IReadOnlyList<SyncCheckpoint> initialCps = await store.QuerySyncCheckpointsAsync(["EQP1"]);
            Assert.Equal(2, initialCps.Count);

            // Checkpoint WAL and evict pooled connections so the next LoadLogsAsync read phase detects the corrupt header.
            await store.FlushAsync();
            ClearPoolForPath(dbPath, SqliteOpenMode.ReadWrite);
            ClearPoolForPath(dbPath, SqliteOpenMode.ReadWriteCreate);
            CorruptDatabaseHeader(dbPath);

            File.AppendAllText(otpPath, BuildOtpBlock("PANEL_003", 3), Encoding.UTF8);
            long expectedOtpOffset = new FileInfo(otpPath).Length;
            long expectedUnloadOffset = new FileInfo(unloadPath).Length;

            await vm.LoadLogsAsync();

            long genAfter = store.DatabaseGeneration;
            Assert.True(genAfter > genBefore, $"Expected DatabaseGeneration > {genBefore}, got {genAfter}.");

            IReadOnlyList<SyncCheckpoint> rebuiltCps = await store.QuerySyncCheckpointsAsync(["EQP1"]);
            Assert.Contains(rebuiltCps, cp => cp.StreamKind == "otp" && cp.ByteOffset == expectedOtpOffset);
            Assert.Contains(rebuiltCps, cp => cp.StreamKind == "unload" && cp.ByteOffset == expectedUnloadOffset);

            // Subsequent realtime updates must also persist checkpoints under the new generation.
            LogTailState tailState = vm.EnsureTailStateForMachine(vm.MachineRows[0])!;
            File.AppendAllText(otpPath, BuildOtpBlock("PANEL_004", 4), Encoding.UTF8);
            long expectedRealtimeOtpOffset = new FileInfo(otpPath).Length;
            IReadOnlyList<MachineTailReadResult> rtResults =
                await vm.BackgroundMonitor.PollMachinesTailAsync([tailState], timeoutSec: 5);
            vm.CompleteRealtimePoll(rtResults);

            vm.Dispose();
            SqliteConnection.ClearAllPools();

            using var verifyStore = new SqliteHistoryStore(dbPath);
            IReadOnlyList<UnitRecord> persistedUnits = await verifyStore.QueryUnitsAsync(null, null, null);
            Assert.Equal(4, persistedUnits.Count);

            IReadOnlyList<SyncCheckpoint> finalCps = await verifyStore.QuerySyncCheckpointsAsync(["EQP1"]);
            SyncCheckpoint finalOtpCp = Assert.Single(finalCps, cp => cp.StreamKind == "otp");
            Assert.Equal(expectedRealtimeOtpOffset, finalOtpCp.ByteOffset);
        });
    }

    [Fact]
    public async Task LateUnloadContinuation_HoldsUnloadPollBusyFlagUntilUiCallbackCompletes()
    {
        string dir = CreateTempDir();
        string otpPath = Path.Combine(dir, "OTP_1.log");
        string unloadPath = Path.Combine(dir, "UnLoad_1.log");

        File.WriteAllText(otpPath, BuildOtpBlock("PANEL_OTP_1", 1), Encoding.UTF8);
        File.WriteAllText(unloadPath, BuildUnloadLine("PANEL_U1", 1), Encoding.UTF8);

        var firstParseEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstParse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parser = new ControlledBlockingUnloadParser(
            new UnloadLogParserService(),
            firstParseEntered,
            releaseFirstParse);

        var monitor = Track(new BackgroundMonitorService(
            tuning: new TuningOptions { RealtimePollMs = 100 },
            unloadLogParser: parser,
            trustedLogRoots: [dir]));
        monitor.UnloadRealtimeJoinTimeoutMs = 50;

        var otpState = new LogTailState { Path = otpPath, Source = "EQP1", Initialized = true };
        var unloadState = new LogTailState { Path = unloadPath, Source = "EQP1", Initialized = true };

        int otpCompletedCount = 0;
        int unloadCallbackCount = 0;
        var firstCallbackEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstCallback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondCallbackCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        monitor.StartRealtimePolling(
            statesProvider: () => [otpState],
            onPollCompleted: _ => Interlocked.Increment(ref otpCompletedCount),
            unloadStatesProvider: () => [unloadState],
            onUnloadPollCompleted: _ =>
            {
                int callNumber = Interlocked.Increment(ref unloadCallbackCount);
                if (callNumber == 1)
                {
                    firstCallbackEntered.TrySetResult();
                    releaseFirstCallback.Task.Wait(TimeSpan.FromSeconds(10));
                }
                else
                {
                    secondCallbackCompleted.TrySetResult();
                }
            });

        try
        {
            await firstParseEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Wait for cycle 1 to hit the 50ms UnloadRealtimeJoinTimeoutMs and finish delivering OTP.
            await WaitUntilAsync(() => Volatile.Read(ref otpCompletedCount) >= 1, TimeSpan.FromSeconds(5));

            // Append a second UnLoad line after cycle 1 already read the file, then unblock cycle 1 parse.
            File.AppendAllText(unloadPath, BuildUnloadLine("PANEL_U2", 2), Encoding.UTF8);
            releaseFirstParse.TrySetResult();

            await firstCallbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Keep callback #1 blocked across at least 2 subsequent poll cycles (~200ms+).
            int otpCyclesAtEntry = Volatile.Read(ref otpCompletedCount);
            await WaitUntilAsync(() => Volatile.Read(ref otpCompletedCount) >= otpCyclesAtEntry + 2, TimeSpan.FromSeconds(5));

            // While callback #1 is still executing, unloadPollBusyFlag MUST remain 1 so no second unload parse starts.
            Assert.Equal(1, parser.ParseCallCount);

            // Once callback #1 finishes, unloadPollBusyFlag MUST be released so the next cycle picks up PANEL_U2.
            releaseFirstCallback.TrySetResult();
            await secondCallbackCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, parser.ParseCallCount);
        }
        finally
        {
            releaseFirstParse.TrySetResult();
            releaseFirstCallback.TrySetResult();
            monitor.StopRealtimePolling();
        }
    }

    [Fact]
    public async Task LateUnloadContinuation_WhenUiCallbackThrows_DoesNotLeakUnloadPollBusyFlag()
    {
        string dir = CreateTempDir();
        string otpPath = Path.Combine(dir, "OTP_1.log");
        string unloadPath = Path.Combine(dir, "UnLoad_1.log");

        File.WriteAllText(otpPath, BuildOtpBlock("PANEL_OTP_1", 1), Encoding.UTF8);
        File.WriteAllText(unloadPath, BuildUnloadLine("PANEL_U1", 1), Encoding.UTF8);

        var firstParseEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstParse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parser = new ControlledBlockingUnloadParser(
            new UnloadLogParserService(),
            firstParseEntered,
            releaseFirstParse);

        var monitor = Track(new BackgroundMonitorService(
            tuning: new TuningOptions { RealtimePollMs = 100 },
            unloadLogParser: parser,
            trustedLogRoots: [dir]));
        monitor.UnloadRealtimeJoinTimeoutMs = 50;

        var otpState = new LogTailState { Path = otpPath, Source = "EQP1", Initialized = true };
        var unloadState = new LogTailState { Path = unloadPath, Source = "EQP1", Initialized = true };

        int otpCompletedCount = 0;
        int unloadCallbackCount = 0;
        var secondCallbackCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        monitor.StartRealtimePolling(
            statesProvider: () => [otpState],
            onPollCompleted: _ => Interlocked.Increment(ref otpCompletedCount),
            unloadStatesProvider: () => [unloadState],
            onUnloadPollCompleted: _ =>
            {
                int callNumber = Interlocked.Increment(ref unloadCallbackCount);
                if (callNumber == 1)
                {
                    throw new InvalidOperationException("Simulated UI callback exception");
                }

                secondCallbackCompleted.TrySetResult();
            });

        try
        {
            await firstParseEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await WaitUntilAsync(() => Volatile.Read(ref otpCompletedCount) >= 1, TimeSpan.FromSeconds(5));

            File.AppendAllText(unloadPath, BuildUnloadLine("PANEL_U2", 2), Encoding.UTF8);
            releaseFirstParse.TrySetResult();

            await secondCallbackCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, parser.ParseCallCount);
        }
        finally
        {
            releaseFirstParse.TrySetResult();
            monitor.StopRealtimePolling();
        }
    }

    [Fact]
    public async Task CompleteRealtimePoll_WhenSnapshotRotatedWithZeroDrainedFiles_SkipsCheckpointCreation()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            string dir = CreateTempDir();
            string otpPath = Path.Combine(dir, "OTP_1.log");
            string unloadPath = Path.Combine(dir, "UnLoad_1.log");
            string mesPath = Path.Combine(dir, "MES_1.log");
            string dbPath = Path.Combine(dir, "data", "otp-history.db");
            Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);

            File.WriteAllText(
                otpPath,
                BuildOtpBlock("PANEL_OLD_001", 1) + BuildOtpBlock("PANEL_OLD_002", 2),
                Encoding.UTF8);
            WriteMachineSettings(dir, otpPath, unloadPath, mesPath);

            var store = Track(new SqliteHistoryStore(dbPath));
            var vm = CreateMainViewModel(dir, store);

            await vm.LoadLogsAsync();
            long initialOffset = new FileInfo(otpPath).Length;

            // Recreate active log shorter and with different head content without any rotated archive to drain.
            LogTailState tailState = vm.EnsureTailStateForMachine(vm.MachineRows[0])!;
            File.WriteAllText(otpPath, BuildOtpBlock("PANEL_NEW_ONLY", 3), Encoding.UTF8);

            IReadOnlyList<MachineTailReadResult> rtResults =
                await vm.BackgroundMonitor.PollMachinesTailAsync([tailState], timeoutSec: 5);
            MachineTailReadResult rotatedResult = Assert.Single(rtResults);
            Assert.NotNull(rotatedResult.Snapshot);
            Assert.True(rotatedResult.Snapshot!.Rotated);
            Assert.Equal(0, rotatedResult.Snapshot.DrainedFilesCount);

            vm.CompleteRealtimePoll(rtResults);
            Assert.Contains(vm.DisplayState.AllUnits, u => u.PanelName == "PANEL_NEW_ONLY");

            vm.Dispose();
            SqliteConnection.ClearAllPools();

            using var verifyStore = new SqliteHistoryStore(dbPath);
            IReadOnlyList<SyncCheckpoint> cps = await verifyStore.QuerySyncCheckpointsAsync(["EQP1"]);
            SyncCheckpoint otpCp = Assert.Single(cps, cp => cp.StreamKind == "otp");
            Assert.Equal(initialOffset, otpCp.ByteOffset);
        });
    }

    [Fact]
    public async Task CompleteRealtimePoll_AfterUnDrainedRotation_Poll2DoesNotAdvanceCheckpointPastGap()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            string dir = CreateTempDir();
            string otpPath = Path.Combine(dir, "OTP_1.log");
            string unloadPath = Path.Combine(dir, "UnLoad_1.log");
            string mesPath = Path.Combine(dir, "MES_1.log");
            string dbPath = Path.Combine(dir, "data", "otp-history.db");
            Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);

            File.WriteAllText(
                otpPath,
                BuildOtpBlock("PANEL_OLD_001", 1) + BuildOtpBlock("PANEL_OLD_002", 2),
                Encoding.UTF8);
            WriteMachineSettings(dir, otpPath, unloadPath, mesPath);

            var store = Track(new SqliteHistoryStore(dbPath));
            var vm = CreateMainViewModel(dir, store);

            await vm.LoadLogsAsync();
            long initialOffset = new FileInfo(otpPath).Length;

            LogTailState tailState = vm.EnsureTailStateForMachine(vm.MachineRows[0])!;
            File.WriteAllText(otpPath, BuildOtpBlock("PANEL_NEW_1", 3), Encoding.UTF8);

            // Poll 1: rotated with 0 drained files.
            IReadOnlyList<MachineTailReadResult> poll1 =
                await vm.BackgroundMonitor.PollMachinesTailAsync([tailState], timeoutSec: 5);
            vm.CompleteRealtimePoll(poll1);

            // Poll 2: subsequent healthy append on the new active file must NOT overwrite initialOffset.
            File.AppendAllText(otpPath, BuildOtpBlock("PANEL_NEW_2", 4), Encoding.UTF8);
            IReadOnlyList<MachineTailReadResult> poll2 =
                await vm.BackgroundMonitor.PollMachinesTailAsync([tailState], timeoutSec: 5);
            MachineTailReadResult poll2Res = Assert.Single(poll2);
            Assert.False(poll2Res.Snapshot!.Rotated);
            Assert.Null(poll2Res.Snapshot.ErrorText);
            vm.CompleteRealtimePoll(poll2);

            Assert.Contains(vm.DisplayState.AllUnits, u => u.PanelName == "PANEL_NEW_2");

            vm.Dispose();
            SqliteConnection.ClearAllPools();

            using var verifyStore = new SqliteHistoryStore(dbPath);
            IReadOnlyList<SyncCheckpoint> cps = await verifyStore.QuerySyncCheckpointsAsync(["EQP1"]);
            SyncCheckpoint otpCp = Assert.Single(cps, cp => cp.StreamKind == "otp");
            Assert.Equal(initialOffset, otpCp.ByteOffset);
        });
    }

    [Fact]
    public async Task LoadLogsAsync_WhenCheckpointedCatchUpFailsWithNonNetworkError_SurfacesWarning()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            string dir = CreateTempDir();
            string otpPath = Path.Combine(dir, "OTP_1.log");
            string unloadPath = Path.Combine(dir, "UnLoad_1.log");
            string mesPath = Path.Combine(dir, "MES_1.log");
            string dbPath = Path.Combine(dir, "data", "otp-history.db");
            Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);

            File.WriteAllText(otpPath, BuildOtpBlock("PANEL_SEED", 1), Encoding.UTF8);
            WriteMachineSettings(dir, otpPath, unloadPath, mesPath);

            var dialog = new RecordingDialogService();
            var store = Track(new SqliteHistoryStore(dbPath));
            var vm = Track(new MainViewModel(
                appRootDir: dir,
                dialogService: dialog,
                localizationService: new LocalizationService("en"),
                historyStore: store,
                enableHistoryPersistence: true));
            vm.PersistUserStateOnClose = false;
            vm.UiDispatcherOverride = WpfStaTestHelper.Dispatcher;

            // Seed SQLite + checkpoint first.
            await vm.LoadLogsAsync();
            Assert.Empty(dialog.Messages);

            // Lock OTP_1.log exclusively (0x80070020 sharing violation -> LastErrorWasNetworkIo == false, Initialized stays true on catch-up clone).
            using var lockStream = new FileStream(otpPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            await vm.LoadLogsAsync();

            Assert.Contains(
                dialog.Messages,
                m => m.Severity == DialogMessageSeverity.Warning &&
                     m.Message.Contains("EQP1", StringComparison.OrdinalIgnoreCase));
        });
    }

    [Fact]
    public async Task AlertBanner_AlertsDifferentFixtureTier2_AndResetFixtureReTrigger_AndClearsOnReload()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            string dir = CreateTempDir();
            string otpPath = Path.Combine(dir, "OTP_1.log");
            string unloadPath = Path.Combine(dir, "UnLoad_1.log");
            string mesPath = Path.Combine(dir, "MES_1.log");
            string dbPath = Path.Combine(dir, "data", "otp-history.db");
            Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);

            File.WriteAllText(otpPath, BuildOtpBlock("PANEL_SEED", 1), Encoding.UTF8);
            WriteMachineSettings(dir, otpPath, unloadPath, mesPath);

            var store = Track(new SqliteHistoryStore(dbPath));
            var vm = CreateMainViewModel(dir, store);
            await vm.LoadLogsAsync();

            LogTailState tailState = vm.EnsureTailStateForMachine(vm.MachineRows[0])!;
            int seq = 10;

            string BuildPmntBlock(string panel, string pmnt, bool isNg)
            {
                DateTime ts = DateTime.Today.AddMinutes(5).AddSeconds(seq++);
                string stamp = ts.ToString("yyyy-MM-dd HH:mm:ss");
                return
                    $"[{stamp}.000] [GovionLogger.cpp:100] START***\r\n" +
                    $"[{stamp}.050] [GovionLogger.cpp:101] read value:{pmnt}\r\n" +
                    $"[{stamp}.100] [GovionLogger.cpp:102] PANELNAME:{panel}\r\n" +
                    (isNg ? $"[{stamp}.150] [GovionLogger.cpp:103] OTP-XYLV NG\r\n" : string.Empty) +
                    $"[{stamp}.200] [GovionLogger.cpp:104] END***\r\n";
            }

            // 1. PMNT1A hits Tier-2 with streak = 5 -> AlertBanner shows PMNT1A
            var batch1 = new StringBuilder();
            for (int i = 1; i <= 5; i++)
            {
                batch1.Append(BuildPmntBlock($"P1A_NG_{i}", "PMNT1A", isNg: true));
            }
            File.AppendAllText(otpPath, batch1.ToString(), Encoding.UTF8);
            vm.CompleteRealtimePoll(await vm.BackgroundMonitor.PollMachinesTailAsync([tailState], timeoutSec: 5));

            Assert.True(vm.IsAlertVisible);
            Assert.Contains("PMNT1A", vm.AlertMessage, StringComparison.OrdinalIgnoreCase);

            // 2. Without dismissing, different fixture PMNT3B hits Tier-2 with streak = 3 (< 5) -> MUST NOT be swallowed!
            var batch2 = new StringBuilder();
            for (int i = 1; i <= 3; i++)
            {
                batch2.Append(BuildPmntBlock($"P3B_NG_{i}", "PMNT3B", isNg: true));
            }
            File.AppendAllText(otpPath, batch2.ToString(), Encoding.UTF8);
            vm.CompleteRealtimePoll(await vm.BackgroundMonitor.PollMachinesTailAsync([tailState], timeoutSec: 5));

            Assert.Contains("PMNT3B", vm.AlertMessage, StringComparison.OrdinalIgnoreCase);

            // Push PMNT3B to streak = 4 without dismiss, then reset with 1 OK + 3 NG (new streak = 3 < 4) -> MUST re-alert!
            File.AppendAllText(otpPath, BuildPmntBlock("P3B_NG_4", "PMNT3B", isNg: true), Encoding.UTF8);
            vm.CompleteRealtimePoll(await vm.BackgroundMonitor.PollMachinesTailAsync([tailState], timeoutSec: 5));
            Assert.Contains("P3B_NG_4", vm.AlertMessage, StringComparison.OrdinalIgnoreCase);

            var batch3 = new StringBuilder();
            batch3.Append(BuildPmntBlock("P3B_OK_RESET", "PMNT3B", isNg: false));
            batch3.Append(BuildPmntBlock("P3B_RE_1", "PMNT3B", isNg: true));
            batch3.Append(BuildPmntBlock("P3B_RE_2", "PMNT3B", isNg: true));
            batch3.Append(BuildPmntBlock("P3B_RE_3", "PMNT3B", isNg: true));
            File.AppendAllText(otpPath, batch3.ToString(), Encoding.UTF8);
            vm.CompleteRealtimePoll(await vm.BackgroundMonitor.PollMachinesTailAsync([tailState], timeoutSec: 5));

            Assert.Contains("P3B_RE_3", vm.AlertMessage, StringComparison.OrdinalIgnoreCase);

            // 3. Reloading logs must hide any stale banner from previous session.
            await vm.LoadLogsAsync();
            Assert.False(vm.IsAlertVisible);
        });
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!predicate())
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException($"Condition was not met within {timeout.TotalSeconds:0.##}s.");
            }
            await Task.Delay(20).ConfigureAwait(false);
        }
    }

    private sealed class StubDialogService : IDialogService
    {
        public string? ShowOpenFileDialog(string title, string filter, string? initialDirectory = null) => null;
        public string? ShowSaveFileDialog(string title, string filter, string defaultExt, string initialFileName, string? initialDirectory = null) => null;
        public void ShowMessage(string message, string title, DialogMessageSeverity severity = DialogMessageSeverity.Information) { }
        public void ShowMesDetailDialog(
            DisplayRowViewModel item,
            IReadOnlyList<MesPanelDetailRecord> details,
            string mesLogPath,
            BackgroundMonitorService? backgroundMonitor = null,
            IReadOnlyList<CameraImageConfig>? cameraConfigs = null) { }
    }

    private sealed class RecordingDialogService : IDialogService
    {
        public List<(string Message, string Title, DialogMessageSeverity Severity)> Messages { get; } = [];
        public string? ShowOpenFileDialog(string title, string filter, string? initialDirectory = null) => null;
        public string? ShowSaveFileDialog(string title, string filter, string defaultExt, string initialFileName, string? initialDirectory = null) => null;
        public void ShowMessage(string message, string title, DialogMessageSeverity severity = DialogMessageSeverity.Information) =>
            Messages.Add((message, title, severity));
        public void ShowMesDetailDialog(
            DisplayRowViewModel item,
            IReadOnlyList<MesPanelDetailRecord> details,
            string mesLogPath,
            BackgroundMonitorService? backgroundMonitor = null,
            IReadOnlyList<CameraImageConfig>? cameraConfigs = null) { }
    }

    private sealed class ControlledBlockingUnloadParser(
        IUnloadLogParserService inner,
        TaskCompletionSource firstParseEntered,
        TaskCompletionSource releaseFirstParse) : IUnloadLogParserService
    {
        private int _parseCallCount;

        public int ParseCallCount => Volatile.Read(ref _parseCallCount);

        public bool TryParseSendUiInformationLine(string? line, string machine, string sourceFile, out UnloadRecordInfo? record) =>
            inner.TryParseSendUiInformationLine(line, machine, sourceFile, out record);

        public IReadOnlyList<UnloadRecordInfo> ParseUnloadLines(IReadOnlyList<string> lines, string machine = "", string sourceFile = "")
        {
            int call = Interlocked.Increment(ref _parseCallCount);
            if (call == 1)
            {
                firstParseEntered.TrySetResult();
                releaseFirstParse.Task.Wait(TimeSpan.FromSeconds(10));
            }

            return inner.ParseUnloadLines(lines, machine, sourceFile);
        }
    }
}
