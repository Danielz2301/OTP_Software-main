using System.Collections.Concurrent;
using System.IO;
using System.Text;
using OTPSoftware.App.Services;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;
using OTPSoftware.Core.Services;
using Xunit;

namespace OTPSoftware.Tests;

public sealed class LogTailAndMonitorP0Tests : IDisposable
{
    private readonly List<string> _tempDirs = [];
    private readonly List<BackgroundMonitorService> _monitors = [];

    public void Dispose()
    {
        foreach (var monitor in _monitors)
        {
            try
            {
                monitor.Dispose();
            }
            catch
            {
            }
        }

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

    private string CreateTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "OTP_P0_T4_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    private static string BuildOtpBlock(string panelName, int sequence) =>
        $"[2026-11-29 10:00:{sequence % 60:D2}.000] [GovionLogger.cpp:100] START***\r\n" +
        $"[2026-11-29 10:00:{sequence % 60:D2}.100] [GovionLogger.cpp:101] PANELNAME:{panelName}\r\n" +
        $"[2026-11-29 10:00:{sequence % 60:D2}.200] [GovionLogger.cpp:102] END***\r\n";

    private static string BuildUnloadLine(string panelName, int sequence) =>
        $"[2026-11-29 10:00:{sequence % 60:D2}.500] Send UI information:{{\"panelName\":\"{panelName}\",\"otp\":{{\"totalTime\":100.5}},\"aoi\":{{\"result\":\"OK\"}}}}\r\n";

    private BackgroundMonitorService Track(BackgroundMonitorService monitor)
    {
        _monitors.Add(monitor);
        return monitor;
    }

    [Fact]
    public void ReadLogTailUnits_WhenCanceledDuringUnitParsing_PreservesOriginalStateOffsetAndRecoversAllUnits()
    {
        string dir = CreateTempDir();
        string logPath = Path.Combine(dir, "OTP_1.log");

        const int totalBlocks = 320;
        var sb = new StringBuilder();
        for (int i = 0; i < totalBlocks; i++)
        {
            sb.Append(BuildOtpBlock($"PANEL_{i:D4}", i));
        }
        File.WriteAllText(logPath, sb.ToString(), Encoding.UTF8);

        using var cts = new CancellationTokenSource();
        var parser = new CancelingAtBlockLogParser(new LogParserService(), cancelAfterBlockNumber: 100, cts);
        var reader = new LogTailReaderService(parser);
        var state = reader.CreateTailState(logPath, "EQP1");
        var units = new List<UnitRecord>();

        Assert.Throws<OperationCanceledException>(() =>
            reader.ReadLogTailUnits(state, units, cancellationToken: cts.Token));

        Assert.Equal(0, state.Offset);
        Assert.False(state.Initialized);
        Assert.Equal(0, state.NextIndex);
        Assert.False(state.InBlock);
        Assert.Empty(units);

        int recovered = reader.ReadLogTailUnits(state, units, cancellationToken: CancellationToken.None);

        Assert.Equal(totalBlocks, recovered);
        Assert.Equal(totalBlocks, units.Count);
        Assert.True(state.Initialized);
        Assert.Equal(new FileInfo(logPath).Length, state.Offset);
    }

    [Fact]
    public async Task ExecuteSingleMachineRead_WhenTimedOutBeforeCommit_DoesNotMutateSharedState()
    {
        string dir = CreateTempDir();
        string logPath = Path.Combine(dir, "OTP_1.log");

        var sb = new StringBuilder();
        for (int i = 0; i < 5; i++)
        {
            sb.Append(BuildOtpBlock($"PANEL_{i:D3}", i));
        }
        File.WriteAllText(logPath, sb.ToString(), Encoding.UTF8);

        var enteredRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workerExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var blockingReader = new BlockingTailReaderWrapper(
            new LogTailReaderService(),
            enteredRead,
            releaseRead,
            workerExited)
        {
            BlockReadLogTailUnits = true
        };

        var monitor = Track(new BackgroundMonitorService(
            tailReader: blockingReader,
            trustedLogRoots: [dir]));

        var originalState = new LogTailState
        {
            Path = logPath,
            Source = "EQP1",
            Initialized = true
        };

        Task<IReadOnlyList<MachineTailReadResult>> readTask =
            monitor.CatchUpMachinesLogsAsync([originalState], timeoutSec: 1);

        await enteredRead.Task.WaitAsync(TimeSpan.FromSeconds(5));
        IReadOnlyList<MachineTailReadResult> results = await readTask.WaitAsync(TimeSpan.FromSeconds(5));

        MachineTailReadResult timedOutResult = Assert.Single(results);
        Assert.True(timedOutResult.TimedOut);
        Assert.Null(timedOutResult.Snapshot);
        Assert.Equal(0, originalState.Offset);

        releaseRead.TrySetResult();
        await workerExited.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(100);

        Assert.Equal(0, originalState.Offset);
        Assert.Equal(0, originalState.NextIndex);

        blockingReader.BlockReadLogTailUnits = false;
        IReadOnlyList<MachineTailReadResult> followUpResults =
            await monitor.CatchUpMachinesLogsAsync([originalState], timeoutSec: 5);

        MachineTailReadResult followUp = Assert.Single(followUpResults);
        Assert.False(followUp.TimedOut);
        Assert.NotNull(followUp.Snapshot);
        Assert.Equal(5, followUp.Units.Count);
        Assert.Equal(new FileInfo(logPath).Length, originalState.Offset);
        Assert.Equal(originalState.Offset, followUp.Snapshot!.Offset);
    }

    [Fact]
    public async Task ExecuteSingleUnloadRead_WhenTimedOutBeforeCommit_DoesNotMutateSharedStateOrUpsertLateRecords()
    {
        string dir = CreateTempDir();
        string unloadPath = Path.Combine(dir, "UnLoad_1.log");
        File.WriteAllText(
            unloadPath,
            BuildUnloadLine("PANEL_U1", 1) + BuildUnloadLine("PANEL_U2", 2),
            Encoding.UTF8);

        var enteredParse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseParse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parserExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var blockingParser = new BlockingUnloadLogParserWrapper(
            new UnloadLogParserService(),
            enteredParse,
            releaseParse,
            parserExited)
        {
            BlockParse = true
        };
        var store = new UnloadEnrichmentStore();

        var monitor = Track(new BackgroundMonitorService(
            unloadLogParser: blockingParser,
            unloadEnrichmentStore: store,
            trustedLogRoots: [dir]));

        var originalUnloadState = new LogTailState
        {
            Path = unloadPath,
            Source = "EQP1",
            Initialized = true
        };

        Task<IReadOnlyList<MachineUnloadReadResult>> pollTask =
            monitor.PollUnloadTailAsync([originalUnloadState], timeoutSec: 1);

        await enteredParse.Task.WaitAsync(TimeSpan.FromSeconds(5));
        IReadOnlyList<MachineUnloadReadResult> results = await pollTask.WaitAsync(TimeSpan.FromSeconds(5));

        MachineUnloadReadResult timedOutResult = Assert.Single(results);
        Assert.True(timedOutResult.TimedOut);
        Assert.Null(timedOutResult.Snapshot);
        Assert.Equal(0, originalUnloadState.Offset);
        Assert.False(store.TryGet("EQP1", "PANEL_U1", out _));

        releaseParse.TrySetResult();
        await parserExited.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(100);

        Assert.Equal(0, originalUnloadState.Offset);
        Assert.False(store.TryGet("EQP1", "PANEL_U1", out _));
        Assert.False(store.TryGet("EQP1", "PANEL_U2", out _));

        blockingParser.BlockParse = false;
        IReadOnlyList<MachineUnloadReadResult> followUpResults =
            await monitor.PollUnloadTailAsync([originalUnloadState], timeoutSec: 5);

        MachineUnloadReadResult followUp = Assert.Single(followUpResults);
        Assert.False(followUp.TimedOut);
        Assert.NotNull(followUp.Snapshot);
        Assert.Equal(2, followUp.Records.Count);
        Assert.Equal(new FileInfo(unloadPath).Length, originalUnloadState.Offset);
        Assert.True(store.TryGet("EQP1", "PANEL_U1", out _));
        Assert.True(store.TryGet("EQP1", "PANEL_U2", out _));
    }

    [Fact]
    public async Task ExecuteSingleUnloadRead_WhenTimeoutFiresDuringPostCommitUpsert_ReturnsCommittedResultInsteadOfTimedOut()
    {
        string dir = CreateTempDir();
        string unloadPath = Path.Combine(dir, "UnLoad_1.log");
        File.WriteAllText(
            unloadPath,
            BuildUnloadLine("PANEL_U1", 1) + BuildUnloadLine("PANEL_U2", 2),
            Encoding.UTF8);

        var enteredUpsert = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exitedUpsert = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var innerStore = new UnloadEnrichmentStore();
        var slowStore = new SlowUpsertUnloadEnrichmentStore(
            innerStore,
            upsertDelay: TimeSpan.FromMilliseconds(1500),
            enteredUpsert,
            exitedUpsert);

        var monitor = Track(new BackgroundMonitorService(
            unloadEnrichmentStore: slowStore,
            trustedLogRoots: [dir]));

        var unloadState = new LogTailState
        {
            Path = unloadPath,
            Source = "EQP1",
            Initialized = true
        };

        Task<IReadOnlyList<MachineUnloadReadResult>> pollTask =
            monitor.PollUnloadTailAsync([unloadState], timeoutSec: 1);

        await enteredUpsert.Task.WaitAsync(TimeSpan.FromSeconds(5));
        IReadOnlyList<MachineUnloadReadResult> results = await pollTask.WaitAsync(TimeSpan.FromSeconds(5));
        await exitedUpsert.Task.WaitAsync(TimeSpan.FromSeconds(5));

        long expectedOffset = new FileInfo(unloadPath).Length;
        MachineUnloadReadResult result = Assert.Single(results);
        Assert.False(result.TimedOut);
        Assert.NotNull(result.Snapshot);
        Assert.Equal(2, result.Records.Count);
        Assert.Equal(expectedOffset, unloadState.Offset);
        Assert.Equal(expectedOffset, result.Snapshot!.Offset);
        Assert.True(innerStore.TryGet("EQP1", "PANEL_U1", out _));
        Assert.True(innerStore.TryGet("EQP1", "PANEL_U2", out _));
    }

    [Fact]
    public async Task ExecuteSingleUnloadRead_WhenPostCommitUpsertFaultsAfterTimeout_ReturnsErrorInsteadOfTimedOut()
    {
        string dir = CreateTempDir();
        string unloadPath = Path.Combine(dir, "UnLoad_1.log");
        File.WriteAllText(
            unloadPath,
            BuildUnloadLine("PANEL_U1", 1),
            Encoding.UTF8);

        var enteredUpsert = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exitedUpsert = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var innerStore = new UnloadEnrichmentStore();
        var faultingStore = new SlowUpsertUnloadEnrichmentStore(
            innerStore,
            upsertDelay: TimeSpan.FromMilliseconds(1500),
            enteredUpsert,
            exitedUpsert,
            exceptionToThrow: new InvalidOperationException("Simulated post-commit store failure"));

        var monitor = Track(new BackgroundMonitorService(
            unloadEnrichmentStore: faultingStore,
            trustedLogRoots: [dir]));

        var unloadState = new LogTailState
        {
            Path = unloadPath,
            Source = "EQP1",
            Initialized = true
        };

        Task<IReadOnlyList<MachineUnloadReadResult>> pollTask =
            monitor.PollUnloadTailAsync([unloadState], timeoutSec: 1);

        await enteredUpsert.Task.WaitAsync(TimeSpan.FromSeconds(5));
        IReadOnlyList<MachineUnloadReadResult> results = await pollTask.WaitAsync(TimeSpan.FromSeconds(5));
        await exitedUpsert.Task.WaitAsync(TimeSpan.FromSeconds(5));

        MachineUnloadReadResult result = Assert.Single(results);
        Assert.False(result.TimedOut);
        Assert.True(result.Unreachable);
        Assert.Null(result.Snapshot);
        Assert.Empty(result.Records);
        Assert.Equal("Simulated post-commit store failure", result.ErrorMessage);
        Assert.Equal("Simulated post-commit store failure", unloadState.ErrorText);
    }

    [Fact]
    public async Task PollResults_CarryImmutableSnapshotIndependentOfLaterStateMutation()
    {
        string dir = CreateTempDir();
        string otpPath = Path.Combine(dir, "OTP_1.log");
        string unloadPath = Path.Combine(dir, "UnLoad_1.log");

        File.WriteAllText(otpPath, BuildOtpBlock("PANEL_001", 1), Encoding.UTF8);
        File.WriteAllText(unloadPath, BuildUnloadLine("PANEL_001", 1), Encoding.UTF8);

        var monitor = Track(new BackgroundMonitorService(trustedLogRoots: [dir]));

        var otpState = new LogTailState { Path = otpPath, Source = "EQP1", Initialized = true };
        var unloadState = new LogTailState { Path = unloadPath, Source = "EQP1", Initialized = true };

        MachineTailReadResult r1 = Assert.Single(await monitor.PollMachinesTailAsync([otpState], timeoutSec: 5));
        MachineUnloadReadResult u1 = Assert.Single(await monitor.PollUnloadTailAsync([unloadState], timeoutSec: 5));

        Assert.NotNull(r1.Snapshot);
        Assert.NotNull(u1.Snapshot);

        long otpOffset1 = r1.Snapshot!.Offset;
        string? otpErr1 = r1.Snapshot.ErrorText;
        long unloadOffset1 = u1.Snapshot!.Offset;
        string? unloadErr1 = u1.Snapshot.ErrorText;

        Assert.True(otpOffset1 > 0);
        Assert.True(unloadOffset1 > 0);
        Assert.Null(otpErr1);
        Assert.Null(unloadErr1);

        File.AppendAllText(otpPath, BuildOtpBlock("PANEL_002", 2), Encoding.UTF8);
        File.AppendAllText(unloadPath, BuildUnloadLine("PANEL_002", 2), Encoding.UTF8);

        MachineTailReadResult r2 = Assert.Single(await monitor.PollMachinesTailAsync([otpState], timeoutSec: 5));
        MachineUnloadReadResult u2 = Assert.Single(await monitor.PollUnloadTailAsync([unloadState], timeoutSec: 5));

        otpState.Offset += 1024;
        otpState.ErrorText = "Simulated later OTP error";
        unloadState.Offset += 2048;
        unloadState.ErrorText = "Simulated later UnLoad error";

        Assert.Equal(otpOffset1, r1.Snapshot.Offset);
        Assert.Null(r1.Snapshot.ErrorText);
        Assert.NotNull(r2.Snapshot);
        Assert.True(r2.Snapshot!.Offset > otpOffset1);
        Assert.Null(r2.Snapshot.ErrorText);

        Assert.Equal(unloadOffset1, u1.Snapshot.Offset);
        Assert.Null(u1.Snapshot.ErrorText);
        Assert.NotNull(u2.Snapshot);
        Assert.True(u2.Snapshot!.Offset > unloadOffset1);
        Assert.Null(u2.Snapshot.ErrorText);
    }

    [Fact]
    public async Task RegisterWatchers_ConcurrentWithStopRealtimePolling_NeverThrowsNullReferenceOrObjectDisposed()
    {
        string dir = CreateTempDir();
        string otpPath = Path.Combine(dir, "OTP_1.log");
        File.WriteAllText(otpPath, BuildOtpBlock("PANEL_001", 1), Encoding.UTF8);

        var monitor = Track(new BackgroundMonitorService(
            tuning: new TuningOptions { RealtimePollMs = 100 },
            trustedLogRoots: [dir]));

        var state = new LogTailState { Path = otpPath, Source = "EQP1", Initialized = true };
        var exceptions = new ConcurrentBag<Exception>();
        var candidates = new List<(string Directory, string Filter)> { (dir, "OTP*.log") };

        using var stopRunCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        Task startStopLoop = Task.Run(() =>
        {
            while (!stopRunCts.IsCancellationRequested)
            {
                try
                {
                    monitor.StartRealtimePolling(
                        statesProvider: () => [state],
                        onPollCompleted: _ => { },
                        onPollError: ex => exceptions.Add(ex));
                    Thread.Yield();
                    monitor.StopRealtimePolling();
                }
                catch (Exception ex)
                {
                    exceptions.Add(ex);
                }
            }
        });

        Task registerLoop = Task.Run(() =>
        {
            while (!stopRunCts.IsCancellationRequested)
            {
                try
                {
                    monitor.RegisterWatchers(candidates);
                }
                catch (Exception ex)
                {
                    exceptions.Add(ex);
                }
            }
        });

        Task stopLoop = Task.Run(() =>
        {
            while (!stopRunCts.IsCancellationRequested)
            {
                try
                {
                    monitor.StopRealtimePolling();
                    Thread.Yield();
                }
                catch (Exception ex)
                {
                    exceptions.Add(ex);
                }
            }
        });

        await Task.WhenAll(startStopLoop, registerLoop, stopLoop);
        monitor.StopRealtimePolling();

        Assert.DoesNotContain(exceptions, ex => ex is NullReferenceException or ObjectDisposedException);
        Assert.Empty(exceptions);
    }

    private sealed class CancelingAtBlockLogParser(
        ILogParserService inner,
        int cancelAfterBlockNumber,
        CancellationTokenSource cts) : ILogParserService
    {
        private int _blockCount;

        public DateTime? ParseLogDateTime(string? text, bool allowCurrentCulture = false) =>
            inner.ParseLogDateTime(text, allowCurrentCulture);

        public UnitRecord ConvertLogBlockToUnit(IReadOnlyList<string> blockLines, int index = 0, string source = "")
        {
            UnitRecord unit = inner.ConvertLogBlockToUnit(blockLines, index, source);
            if (Interlocked.Increment(ref _blockCount) == cancelAfterBlockNumber)
            {
                cts.Cancel();
            }
            return unit;
        }
    }

    private sealed class BlockingTailReaderWrapper(
        ILogTailReaderService inner,
        TaskCompletionSource enteredRead,
        TaskCompletionSource releaseRead,
        TaskCompletionSource workerExited) : ILogTailReaderService
    {
        public volatile bool BlockReadLogTailUnits;

        public LogTailState CreateTailState(string path, string source = "") =>
            inner.CreateTailState(path, source);

        public void ReadLogTailLines(LogTailState state, List<string> lines, bool skipExisting = false, long maxBytes = 0, bool enableRolloverDrain = true) =>
            inner.ReadLogTailLines(state, lines, skipExisting, maxBytes, enableRolloverDrain);

        public void ReadLogTailLines(LogTailState state, List<string> lines, bool skipExisting, long maxBytes, bool enableRolloverDrain, CancellationToken cancellationToken) =>
            inner.ReadLogTailLines(state, lines, skipExisting, maxBytes, enableRolloverDrain, cancellationToken);

        public void ReadLogTailLines(LogTailState state, List<string> lines, bool skipExisting, long maxBytes, bool enableRolloverDrain, ReadOnlyMemory<byte> utf8LineContainsFilter, CancellationToken cancellationToken = default) =>
            inner.ReadLogTailLines(state, lines, skipExisting, maxBytes, enableRolloverDrain, utf8LineContainsFilter, cancellationToken);

        public void ReadLogFamilyLinesFromStart(LogTailState state, Action<IReadOnlyList<string>, string> onChunkLines, long chunkBytes = 4 * 1024 * 1024, Action? onProgress = null, CancellationToken cancellationToken = default) =>
            inner.ReadLogFamilyLinesFromStart(state, onChunkLines, chunkBytes, onProgress, cancellationToken);

        public void ReadLogFamilyLinesFromStart(LogTailState state, Action<IReadOnlyList<string>, string> onChunkLines, long chunkBytes, DateTime? startTime, DateTime? endTime, ReadOnlyMemory<byte> utf8LineContainsFilter, Action? onProgress = null, CancellationToken cancellationToken = default) =>
            inner.ReadLogFamilyLinesFromStart(state, onChunkLines, chunkBytes, startTime, endTime, utf8LineContainsFilter, onProgress, cancellationToken);

        public void ConvertLogLinesToUnits(LogTailState state, IReadOnlyList<string> lines, List<UnitRecord> units) =>
            inner.ConvertLogLinesToUnits(state, lines, units);

        public int ReadLogTailUnits(LogTailState state, List<UnitRecord> units, bool skipExisting = false, long maxBytes = 0, CancellationToken cancellationToken = default)
        {
            if (!BlockReadLogTailUnits)
            {
                return inner.ReadLogTailUnits(state, units, skipExisting, maxBytes, cancellationToken);
            }

            try
            {
                int count = inner.ReadLogTailUnits(state, units, skipExisting, maxBytes, cancellationToken);
                enteredRead.TrySetResult();
                releaseRead.Task.Wait(TimeSpan.FromSeconds(5));
                return count;
            }
            finally
            {
                workerExited.TrySetResult();
            }
        }

        public void ReadLogUnitsFromFile(LogTailState state, List<UnitRecord> units, long chunkBytes = 16 * 1024 * 1024, DateTime? startTime = null, DateTime? endTime = null, Action? onProgress = null, CancellationToken cancellationToken = default) =>
            inner.ReadLogUnitsFromFile(state, units, chunkBytes, startTime, endTime, onProgress, cancellationToken);
    }

    private sealed class BlockingUnloadLogParserWrapper(
        IUnloadLogParserService inner,
        TaskCompletionSource enteredParse,
        TaskCompletionSource releaseParse,
        TaskCompletionSource parserExited) : IUnloadLogParserService
    {
        public volatile bool BlockParse;

        public bool TryParseSendUiInformationLine(string? line, string machine, string sourceFile, out UnloadRecordInfo? record) =>
            inner.TryParseSendUiInformationLine(line, machine, sourceFile, out record);

        public IReadOnlyList<UnloadRecordInfo> ParseUnloadLines(IReadOnlyList<string> lines, string machine = "", string sourceFile = "")
        {
            IReadOnlyList<UnloadRecordInfo> records = inner.ParseUnloadLines(lines, machine, sourceFile);
            if (!BlockParse)
            {
                return records;
            }

            try
            {
                enteredParse.TrySetResult();
                releaseParse.Task.Wait(TimeSpan.FromSeconds(5));
                return records;
            }
            finally
            {
                parserExited.TrySetResult();
            }
        }
    }

    private sealed class SlowUpsertUnloadEnrichmentStore(
        IUnloadEnrichmentStore inner,
        TimeSpan upsertDelay,
        TaskCompletionSource enteredUpsert,
        TaskCompletionSource exitedUpsert,
        Exception? exceptionToThrow = null) : IUnloadEnrichmentStore
    {
        public void Upsert(UnloadRecordInfo info) => inner.Upsert(info);

        public void UpsertRange(IEnumerable<UnloadRecordInfo> infos)
        {
            enteredUpsert.TrySetResult();
            try
            {
                Thread.Sleep(upsertDelay);
                if (exceptionToThrow is not null)
                {
                    throw exceptionToThrow;
                }

                inner.UpsertRange(infos);
            }
            finally
            {
                exitedUpsert.TrySetResult();
            }
        }

        public bool TryGet(string machine, string panelName, out UnloadRecordInfo? info) =>
            inner.TryGet(machine, panelName, out info);

        public bool TryGet(string machine, string panelName, DateTime? targetTimestamp, out UnloadRecordInfo? info) =>
            inner.TryGet(machine, panelName, targetTimestamp, out info);

        public IReadOnlyList<UnloadRecordInfo> GetRuns(string? machine, string panelName) =>
            inner.GetRuns(machine, panelName);

        public int EnrichUnits(IEnumerable<UnitRecord> units) =>
            inner.EnrichUnits(units);

        public int PruneExpired(long cutoffTicks) =>
            inner.PruneExpired(cutoffTicks);

        public void Clear() => inner.Clear();
    }
}
