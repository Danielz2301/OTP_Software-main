using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
using OTPSoftware.App.Services;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;
using OTPSoftware.Core.Services;
using Xunit;

namespace OTPSoftware.Tests;

public sealed class BackgroundMonitorResilienceP2Tests : IDisposable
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
        string dir = Path.Combine(Path.GetTempPath(), "OTP_P2_T2_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    private static string ToLoopbackUnc(string localPath)
    {
        string full = Path.GetFullPath(localPath);
        if (full.Length >= 2 && full[1] == ':')
        {
            return $@"\\127.0.0.1\{char.ToUpperInvariant(full[0])}$\{full[2..].TrimStart(Path.DirectorySeparatorChar)}";
        }
        return full;
    }

    private BackgroundMonitorService Track(BackgroundMonitorService monitor)
    {
        _monitors.Add(monitor);
        return monitor;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException($"Condition was not met within {timeout.TotalMilliseconds:F0}ms.");
            }
            await Task.Delay(10);
        }
    }

    private static string BuildOtpBlock(string panelName, int sequence) =>
        $"[2026-12-01 10:00:{sequence % 60:D2}.000] [GovionLogger.cpp:100] START***\r\n" +
        $"[2026-12-01 10:00:{sequence % 60:D2}.100] [GovionLogger.cpp:101] PANELNAME:{panelName}\r\n" +
        $"[2026-12-01 10:00:{sequence % 60:D2}.200] [GovionLogger.cpp:102] END***\r\n";

    private static string BuildUnloadLine(string panelName, int sequence) =>
        $"[2026-12-01 10:00:{sequence % 60:D2}.500] Send UI information:{{\"panelName\":\"{panelName}\",\"otp\":{{\"totalTime\":100.5}},\"aoi\":{{\"result\":\"OK\"}}}}\r\n";

    [Fact]
    public async Task ExecuteSingleReads_WhenInitializedUncHostDrops_StillProbesTcp445AndMarksUnreachable()
    {
        const string uncDir = @"\\192.168.10.50\logs";
        const string otpUnc = @"\\192.168.10.50\logs\OTP_1.log";
        const string unloadUnc = @"\\192.168.10.50\logs\UnLoad_1.log";

        var fakeCamera = new ConfigurableCameraImageService { HostReachableResult = false };
        var fakeReader = new ConfigurableTailReaderService();

        var monitor = Track(new BackgroundMonitorService(
            tailReader: fakeReader,
            cameraImageService: fakeCamera,
            trustedLogRoots: [uncDir]));

        var otpState = new LogTailState { Path = otpUnc, Source = "EQP1", Initialized = true, ErrorText = null };
        var unloadState = new LogTailState { Path = unloadUnc, Source = "EQP1", Initialized = true, ErrorText = null };

        MachineTailReadResult otpResult = Assert.Single(await monitor.PollMachinesTailAsync([otpState], timeoutSec: 1));
        MachineUnloadReadResult unloadResult = Assert.Single(await monitor.PollUnloadTailAsync([unloadState], timeoutSec: 1));

        Assert.Equal(2, fakeCamera.TestHostReachableCalls);
        Assert.True(otpResult.Unreachable);
        Assert.True(unloadResult.Unreachable);
        Assert.Equal("Cannot connect to server", otpState.ErrorText);
        Assert.Equal("Cannot connect to server", unloadState.ErrorText);
        Assert.Equal(0, fakeReader.TotalReadCalls);
    }

    [Fact]
    public async Task ExecuteSingleReads_OnFastSmbNetworkIoException_OpensHostCircuitBreaker()
    {
        string localDir = CreateTempDir();
        string localOtp = Path.Combine(localDir, "OTP_1.log");
        string localUnload = Path.Combine(localDir, "UnLoad_1.log");
        File.WriteAllText(localOtp, BuildOtpBlock("P1", 1), Encoding.UTF8);
        File.WriteAllText(localUnload, BuildUnloadLine("P1", 1), Encoding.UTF8);

        string uncDir = ToLoopbackUnc(localDir);
        string uncOtp = ToLoopbackUnc(localOtp);
        string uncUnload = ToLoopbackUnc(localUnload);

        var fakeCamera = new ConfigurableCameraImageService { HostReachableResult = true };
        var fakeReader = new ConfigurableTailReaderService();
        var monitor = Track(new BackgroundMonitorService(
            tailReader: fakeReader,
            cameraImageService: fakeCamera,
            trustedLogRoots: [uncDir, @"\\192.168.10.50\logs"]));

        // 1a. Initialized OTP read returns LastErrorWasNetworkIo = true (no exception thrown) -> opens circuit
        fakeReader.OnReadLogTailUnits = (state, _, _, _, _) =>
        {
            state.ErrorText = "Unexpected network error";
            state.LastErrorWasNetworkIo = true;
            return 0;
        };
        var otpState = new LogTailState { Path = uncOtp, Source = "EQP1", Initialized = true };
        MachineTailReadResult otpNetRes = Assert.Single(await monitor.PollMachinesTailAsync([otpState], timeoutSec: 2));
        Assert.True(otpNetRes.Unreachable);
        Assert.Equal(1, fakeCamera.MarkHostUnreachableCount);
        Assert.True(fakeCamera.IsHostCircuitOpen(uncOtp));

        // 1b. Initialized UnLoad read returns LastErrorWasNetworkIo = true -> opens circuit
        fakeCamera.ResetCircuit();
        fakeReader.OnReadLogTailLines = (state, _, _, _, _, _, _) =>
        {
            state.ErrorText = "Network name deleted";
            state.LastErrorWasNetworkIo = true;
        };
        var unloadState = new LogTailState { Path = uncUnload, Source = "EQP1", Initialized = true };
        MachineUnloadReadResult unloadNetRes = Assert.Single(await monitor.PollUnloadTailAsync([unloadState], timeoutSec: 2));
        Assert.True(unloadNetRes.Unreachable);
        Assert.Equal(1, fakeCamera.MarkHostUnreachableCount);
        Assert.True(fakeCamera.IsHostCircuitOpen(uncUnload));

        // 1c. Full-load UnLoad on non-existent UNC skips File.Exists when LastErrorWasNetworkIo = true
        fakeCamera.ResetCircuit();
        fakeReader.OnReadLogFamilyLinesFromStart = (state, _, _, _, _, _, _, _) =>
        {
            state.ErrorText = "Bad netpath";
            state.LastErrorWasNetworkIo = true;
        };
        var missingUncUnloadState = new LogTailState { Path = @"\\192.168.10.50\logs\UnLoad_1.log", Source = "EQP1" };
        MachineUnloadReadResult fullUnloadNetRes = Assert.Single(await monitor.LoadUnloadLogsAsync([missingUncUnloadState], timeoutSec: 2));
        Assert.True(fullUnloadNetRes.Unreachable);
        Assert.Equal(1, fakeCamera.MarkHostUnreachableCount);

        // 1d. Realtime (!isFullLoad) UnLoad on non-existent UNC must NOT mask ReadLogTailLines LastErrorWasNetworkIo via File.Exists
        fakeCamera.ResetCircuit();
        fakeReader.OnReadLogTailLines = (state, _, _, _, _, _, _) =>
        {
            state.ErrorText = "Bad netpath";
            state.LastErrorWasNetworkIo = true;
        };
        var missingUncRealtimeUnloadState = new LogTailState { Path = @"\\192.168.10.50\logs\UnLoad_1.log", Source = "EQP1", Initialized = false };
        MachineUnloadReadResult realtimeUnloadNetRes = Assert.Single(await monitor.PollUnloadTailAsync([missingUncRealtimeUnloadState], timeoutSec: 2));
        Assert.True(realtimeUnloadNetRes.Unreachable);
        Assert.Equal(1, fakeCamera.MarkHostUnreachableCount);
        Assert.True(fakeCamera.IsHostCircuitOpen(missingUncRealtimeUnloadState.Path));

        // 1e. Realtime UnLoad when optional local file is genuinely absent clears benign missing-file ErrorText without tripping circuit
        fakeCamera.ResetCircuit();
        fakeReader.OnReadLogTailLines = (state, _, _, _, _, _, _) =>
        {
            state.ErrorText = "Could not find file";
            state.LastErrorWasNetworkIo = false;
        };
        string missingLocalUnload = Path.Combine(localDir, "Missing_UnLoad_1.log");
        var missingLocalMonitor = Track(new BackgroundMonitorService(
            tailReader: fakeReader,
            cameraImageService: fakeCamera,
            trustedLogRoots: [localDir]));
        MachineUnloadReadResult missingLocalRes = Assert.Single(await missingLocalMonitor.PollUnloadTailAsync([new LogTailState { Path = missingLocalUnload, Source = "EQP1", Initialized = false }], timeoutSec: 2));
        Assert.False(missingLocalRes.Unreachable);
        Assert.Null(missingLocalRes.ErrorMessage);
        Assert.Equal(0, fakeCamera.MarkHostUnreachableCount);

        // 2. Thrown IOException(0x80070040 ERROR_NETNAME_DELETED) -> opens circuit
        fakeCamera.ResetCircuit();
        fakeReader.OnReadLogTailUnits = (_, _, _, _, _) => throw CreateIoExceptionWithHResult(unchecked((int)0x80070040), "NETNAME_DELETED");
        MachineTailReadResult otpThrowRes = Assert.Single(await monitor.PollMachinesTailAsync([new LogTailState { Path = uncOtp, Source = "EQP1", Initialized = true }], timeoutSec: 2));
        Assert.True(otpThrowRes.Unreachable);
        Assert.Equal(1, fakeCamera.MarkHostUnreachableCount);

        fakeCamera.ResetCircuit();
        fakeReader.OnReadLogTailLines = (_, _, _, _, _, _, _) => throw CreateIoExceptionWithHResult(unchecked((int)0x80070040), "NETNAME_DELETED");
        MachineUnloadReadResult unloadThrowRes = Assert.Single(await monitor.PollUnloadTailAsync([new LogTailState { Path = uncUnload, Source = "EQP1", Initialized = true }], timeoutSec: 2));
        Assert.True(unloadThrowRes.Unreachable);
        Assert.Equal(1, fakeCamera.MarkHostUnreachableCount);

        // 3. Non-network errors (FileNotFoundException and 0x80070020 ERROR_SHARING_VIOLATION) NEVER open circuit
        fakeCamera.ResetCircuit();
        fakeReader.OnReadLogTailUnits = (_, _, _, _, _) => throw new FileNotFoundException("Missing log");
        _ = await monitor.PollMachinesTailAsync([new LogTailState { Path = uncOtp, Source = "EQP1", Initialized = true }], timeoutSec: 2);

        fakeReader.OnReadLogTailUnits = (_, _, _, _, _) => throw CreateIoExceptionWithHResult(unchecked((int)0x80070020), "SHARING_VIOLATION");
        _ = await monitor.PollMachinesTailAsync([new LogTailState { Path = uncOtp, Source = "EQP1", Initialized = true }], timeoutSec: 2);

        fakeReader.OnReadLogTailLines = (_, _, _, _, _, _, _) => throw CreateIoExceptionWithHResult(unchecked((int)0x80070020), "SHARING_VIOLATION");
        _ = await monitor.PollUnloadTailAsync([new LogTailState { Path = uncUnload, Source = "EQP1", Initialized = true }], timeoutSec: 2);

        Assert.Equal(0, fakeCamera.MarkHostUnreachableCount);
    }

    [Fact]
    public async Task TryCreateWatcherBoundedAsync_OnUncTimeout_MarksHostUnreachableAndDoesNotInsertDisposedWatcherOnImmediateError()
    {
        var fakeCamera = new ConfigurableCameraImageService { HostReachableResult = true };
        var monitor = Track(new BackgroundMonitorService(
            cameraImageService: fakeCamera,
            tuning: new TuningOptions { RealtimePollMs = 60000 }));
        monitor.WatcherCreateTimeoutMs = 50;
        monitor.WatcherFactoryOverrideForTest = async (dir, filter, ct, attachEvents) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5), CancellationToken.None);
            return new FileSystemWatcher();
        };

        const string uncDir = @"\\192.168.10.50\logs";
        await Assert.ThrowsAsync<TimeoutException>(() =>
            monitor.TryCreateWatcherBoundedAsync(uncDir, "OTP*.log", CancellationToken.None, _ => { }));

        Assert.Equal(1, fakeCamera.MarkHostUnreachableCount);
        Assert.Equal(uncDir, fakeCamera.LastMarkedPath);

        // Immediate OnWatcherError before entering _watchersByKey must dispose and NEVER insert into _watchersByKey
        string localDir = CreateTempDir();
        fakeCamera.ResetCircuit();
        FileSystemWatcher? createdWatcher = null;
        monitor.WatcherCreateTimeoutMs = 2000;
        monitor.WatcherFactoryOverrideForTest = (dir, filter, ct, attachEvents) =>
        {
            var watcher = new FileSystemWatcher(dir, filter)
            {
                IncludeSubdirectories = false
            };
            createdWatcher = watcher;
            attachEvents(watcher);
            monitor.OnWatcherError(watcher, new ErrorEventArgs(CreateIoExceptionWithHResult(unchecked((int)0x80070040), "Immediate SMB drop")));
            return Task.FromResult(watcher);
        };

        var sessionStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        monitor.StartRealtimePolling(
            statesProvider: () =>
            {
                sessionStarted.TrySetResult();
                return [];
            },
            onPollCompleted: _ => { });

        await sessionStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await monitor.RegisterWatchersAsync([(localDir, "OTP*.log")]);

        Assert.Equal(0, monitor.ActiveWatcherCount);
        Assert.NotNull(createdWatcher);
        Assert.False(createdWatcher!.EnableRaisingEvents);
        Assert.Throws<ObjectDisposedException>(() => createdWatcher.EnableRaisingEvents = true);

        // 30s cooldown must suppress immediate re-registration of the failed key
        int factoryCallsAfterFailure = 0;
        monitor.WatcherFactoryOverrideForTest = (_, _, _, _) =>
        {
            Interlocked.Increment(ref factoryCallsAfterFailure);
            throw new InvalidOperationException("Cooldown should prevent watcher recreation.");
        };
        await monitor.RegisterWatchersAsync([(localDir, "OTP*.log")]);
        Assert.Equal(0, factoryCallsAfterFailure);
        Assert.Equal(0, monitor.ActiveWatcherCount);

        // Late completion after timeout BEFORE attachEvents must neither leak _pendingWatchers nor arm EnableRaisingEvents
        string lateDir = CreateTempDir();
        var releaseLateCreate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lateCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        FileSystemWatcher? lateWatcher = null;
        monitor.WatcherCreateTimeoutMs = 40;
        monitor.WatcherFactoryOverrideForTest = async (dir, filter, ct, attachEvents) =>
        {
            await releaseLateCreate.Task;
            var w = new FileSystemWatcher(dir, filter)
            {
                IncludeSubdirectories = false
            };
            lateWatcher = w;
            attachEvents(w);
            lateCompleted.TrySetResult();
            return w;
        };

        await monitor.RegisterWatchersAsync([(lateDir, "OTP*.log")]);
        Assert.Equal(0, monitor.PendingWatcherCount);
        Assert.Equal(0, monitor.ActiveWatcherCount);

        releaseLateCreate.TrySetResult();
        await lateCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(25);

        Assert.Equal(0, monitor.PendingWatcherCount);
        Assert.Equal(0, monitor.ActiveWatcherCount);
        Assert.NotNull(lateWatcher);
        Assert.False(lateWatcher!.EnableRaisingEvents);
        Assert.Throws<ObjectDisposedException>(() => lateWatcher.EnableRaisingEvents = true);
    }

    [Fact]
    public async Task OnLogFileChanged_ContinuousBurstUnder200ms_CoalescesWithoutStarvation()
    {
        string dir = CreateTempDir();
        string otpPath = Path.Combine(dir, "OTP_1.log");
        File.WriteAllText(otpPath, BuildOtpBlock("P1", 1), Encoding.UTF8);

        int pollReads = 0;
        var initialPollCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var burstTriggeredPoll = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sw = new Stopwatch();

        var fakeReader = new ConfigurableTailReaderService
        {
            OnReadLogTailUnits = (state, _, _, _, _) =>
            {
                state.Initialized = true;
                int count = Interlocked.Increment(ref pollReads);
                if (count >= 2 && sw.IsRunning)
                {
                    burstTriggeredPoll.TrySetResult(sw.ElapsedMilliseconds);
                }
                return 0;
            }
        };

        var monitor = Track(new BackgroundMonitorService(
            tailReader: fakeReader,
            tuning: new TuningOptions { RealtimePollMs = 60000 },
            trustedLogRoots: [dir]));

        var state = new LogTailState { Path = otpPath, Source = "EQP1", Initialized = true };
        int completedCount = 0;

        monitor.StartRealtimePolling(
            statesProvider: () => [state],
            onPollCompleted: _ =>
            {
                if (Interlocked.Increment(ref completedCount) == 1)
                {
                    initialPollCompleted.TrySetResult();
                }
            });

        await initialPollCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(25); // Let ExecutePollCycleAsync exit finally and clear pollBusyFlag

        sw.Start();
        ITimer? firstTimer = null;
        var args = new FileSystemEventArgs(WatcherChangeTypes.Changed, dir, "OTP_1.log");

        while (sw.ElapsedMilliseconds < 450)
        {
            monitor.OnLogFileChanged(this, args);
            firstTimer ??= monitor.WatcherDebounceTimerForTest;
            Assert.NotNull(firstTimer);
            Assert.Same(firstTimer, monitor.WatcherDebounceTimerForTest);
            await Task.Delay(20);
        }

        long firstSignalElapsedMs = await burstTriggeredPoll.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(
            firstSignalElapsedMs <= 250,
            $"Expected non-starving coalesced poll trigger within <= 250ms under continuous 20ms bursts, actual={firstSignalElapsedMs}ms.");
    }

    [Fact]
    public async Task StopAndImmediateRestartRealtime_DrainsPriorUnloadPollAndAvoidsFalseInFlightTimeout()
    {
        string dir = CreateTempDir();
        string otpPath = Path.Combine(dir, "OTP_1.log");
        string unloadPath = Path.Combine(dir, "UnLoad_1.log");
        File.WriteAllText(otpPath, BuildOtpBlock("P1", 1), Encoding.UTF8);
        File.WriteAllText(unloadPath, BuildUnloadLine("P1", 1), Encoding.UTF8);

        var session1UnloadEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var session1WorkerFinished = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        int unloadReadCallCount = 0;

        var fakeReader = new ConfigurableTailReaderService
        {
            OnReadLogTailUnits = (state, _, _, _, _) =>
            {
                state.Initialized = true;
                return 0;
            },
            OnReadLogTailLines = (state, _, _, _, _, _, ct) =>
            {
                int call = Interlocked.Increment(ref unloadReadCallCount);
                if (call == 1)
                {
                    session1UnloadEntered.TrySetResult();
                    Thread.Sleep(150);
                    try
                    {
                        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        _ = ct.WaitHandle;
                        session1WorkerFinished.TrySetResult(null);
                    }
                    catch (Exception ex)
                    {
                        session1WorkerFinished.TrySetResult(ex);
                    }
                }
                state.Initialized = true;
            }
        };

        var monitor = Track(new BackgroundMonitorService(
            tailReader: fakeReader,
            tuning: new TuningOptions { RealtimePollMs = 60000 },
            trustedLogRoots: [dir]));

        var otpState = new LogTailState { Path = otpPath, Source = "EQP1", Initialized = true };
        var unloadState = new LogTailState { Path = unloadPath, Source = "EQP1", Initialized = true };

        var session2UnloadResults = new ConcurrentQueue<MachineUnloadReadResult>();
        var session2Errors = new ConcurrentBag<Exception>();
        var session2PollCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        monitor.StartRealtimePolling(
            statesProvider: () => [otpState],
            onPollCompleted: _ => { },
            unloadStatesProvider: () => [unloadState],
            onUnloadPollCompleted: _ => { });

        await session1UnloadEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var stopSw = Stopwatch.StartNew();
        monitor.StopRealtimePolling();
        stopSw.Stop();
        Assert.True(stopSw.ElapsedMilliseconds < 200, $"StopRealtimePolling must remain non-blocking, took {stopSw.ElapsedMilliseconds}ms.");

        monitor.StartRealtimePolling(
            statesProvider: () => [otpState],
            onPollCompleted: _ => session2PollCompleted.TrySetResult(),
            onPollError: ex => session2Errors.Add(ex),
            unloadStatesProvider: () => [unloadState],
            onUnloadPollCompleted: results =>
            {
                foreach (var r in results)
                {
                    session2UnloadResults.Enqueue(r);
                }
            });

        Exception? workerException = await session1WorkerFinished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await session2PollCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Null(workerException);
        Assert.Empty(session2Errors);
        Assert.DoesNotContain(session2UnloadResults, r => r.TimedOut || string.Equals(r.ErrorMessage, "Previous UnLoad read still in flight", StringComparison.Ordinal));
        Assert.True(unloadReadCallCount >= 2);
    }

    [Fact]
    public async Task StopAndImmediateRestart_WithOverlappingWatcherTriggerWhilePollBusy_DrainsOriginalPollWithoutEarlyCtsDisposal()
    {
        string dir = CreateTempDir();
        string otpPath = Path.Combine(dir, "OTP_1.log");
        string unloadPath = Path.Combine(dir, "UnLoad_1.log");
        File.WriteAllText(otpPath, BuildOtpBlock("P1", 1), Encoding.UTF8);
        File.WriteAllText(unloadPath, BuildUnloadLine("P1", 1), Encoding.UTF8);

        var initialPollDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowTriggerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowTriggerWorkerFinished = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        int unloadCallCount = 0;

        var fakeReader = new ConfigurableTailReaderService
        {
            OnReadLogTailUnits = (state, _, _, _, _) =>
            {
                state.Initialized = true;
                return 0;
            },
            OnReadLogTailLines = (state, _, _, _, _, _, ct) =>
            {
                int call = Interlocked.Increment(ref unloadCallCount);
                if (call == 2)
                {
                    slowTriggerEntered.TrySetResult();
                    Thread.Sleep(150);
                    try
                    {
                        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        _ = ct.WaitHandle;
                        slowTriggerWorkerFinished.TrySetResult(null);
                    }
                    catch (Exception ex)
                    {
                        slowTriggerWorkerFinished.TrySetResult(ex);
                    }
                }
                state.Initialized = true;
            }
        };

        var monitor = Track(new BackgroundMonitorService(
            tailReader: fakeReader,
            tuning: new TuningOptions { RealtimePollMs = 60000 },
            trustedLogRoots: [dir]));
        monitor.WatcherDebounceDelayOverrideForTest = TimeSpan.FromMilliseconds(20);

        var otpState = new LogTailState { Path = otpPath, Source = "EQP1", Initialized = true };
        var unloadState = new LogTailState { Path = unloadPath, Source = "EQP1", Initialized = true };

        int session1OtpCount = 0;
        monitor.StartRealtimePolling(
            statesProvider: () => [otpState],
            onPollCompleted: _ =>
            {
                if (Interlocked.Increment(ref session1OtpCount) == 1)
                {
                    initialPollDone.TrySetResult();
                }
            },
            unloadStatesProvider: () => [unloadState],
            onUnloadPollCompleted: _ => { });

        await initialPollDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(25);

        // First debounce trigger starts t1 (slow 150ms unload read)
        var args = new FileSystemEventArgs(WatcherChangeTypes.Changed, dir, "OTP_1.log");
        monitor.OnLogFileChanged(this, args);
        await slowTriggerEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Second debounce trigger fires while t1 holds pollBusyFlag == 1 (t2 completes immediately)
        monitor.OnLogFileChanged(this, args);
        await Task.Delay(40);

        var session2UnloadResults = new ConcurrentQueue<MachineUnloadReadResult>();
        var session2Errors = new ConcurrentBag<Exception>();
        var session2Done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        monitor.StopRealtimePolling();
        monitor.StartRealtimePolling(
            statesProvider: () => [otpState],
            onPollCompleted: _ => session2Done.TrySetResult(),
            onPollError: ex => session2Errors.Add(ex),
            unloadStatesProvider: () => [unloadState],
            onUnloadPollCompleted: results =>
            {
                foreach (var r in results)
                {
                    session2UnloadResults.Enqueue(r);
                }
            });

        Exception? workerEx = await slowTriggerWorkerFinished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await session2Done.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Null(workerEx);
        Assert.Empty(session2Errors);
        Assert.DoesNotContain(session2UnloadResults, r => r.TimedOut || string.Equals(r.ErrorMessage, "Previous UnLoad read still in flight", StringComparison.Ordinal));
        Assert.True(unloadCallCount >= 3);
    }

    [Fact]
    public async Task InspectionMethods_OnTimeout_DeferCtsDisposalUntilBackgroundTaskCompletes()
    {
        string dir = CreateTempDir();
        string mesPath = Path.Combine(dir, "MES_1.log");
        File.WriteAllText(mesPath, "2026-12-01 10:00:00 PANEL_1 OK", Encoding.UTF8);

        var imageWorkerException = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var mesWorkerException = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var extractWorkerException = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);

        var slowCamera = new TimeoutProbingCameraService(imageWorkerException);
        var slowMes = new TimeoutProbingMesService(mesWorkerException, extractWorkerException);

        var monitor = Track(new BackgroundMonitorService(
            cameraImageService: slowCamera,
            mesDetailService: slowMes,
            trustedLogRoots: [dir]));

        // 1. FindPanelImagesAsync timeout while background FindPanelImageFolderAsync checks token after timeout
        var imgResults = await monitor.FindPanelImagesAsync(
            [new PanelImageSearchTarget(dir, "B1", "B1")],
            "PANEL_1",
            DateTime.UtcNow,
            timeoutSec: 1);
        Assert.Contains(imgResults, r => r.Error is not null && r.Error.Contains("timed out", StringComparison.OrdinalIgnoreCase));
        Assert.Null(await imageWorkerException.Task.WaitAsync(TimeSpan.FromSeconds(5)));

        // 2. FindMesDetailsAsync timeout while background FindMesPanelDetailsAsync checks token after timeout
        var mesResult = await monitor.FindMesDetailsAsync([mesPath], "PANEL_1", timeoutSec: 1);
        Assert.NotNull(mesResult.Error);
        Assert.Null(await mesWorkerException.Task.WaitAsync(TimeSpan.FromSeconds(5)));

        // 3. ExtractRecentMesRecordsDetailedAsync timeout while background ExtractRecentPanelRecords checks token after timeout
        var extractResult = await monitor.ExtractRecentMesRecordsDetailedAsync(
            [[mesPath]],
            timeoutSec: 1);
        Assert.False(extractResult.Completed);
        Assert.Null(await extractWorkerException.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task IsCameraHealthPolling_ConcurrentStartStop_NeverThrowsObjectDisposedException()
    {
        var monitor = Track(new BackgroundMonitorService(
            tuning: new TuningOptions { CameraHealthPollMs = 1000 }));
        var exceptions = new ConcurrentBag<Exception>();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));

        Task startStopTask = Task.Run(() =>
        {
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    monitor.StartCameraHealthPolling(() => [], _ => { });
                    Thread.Yield();
                    monitor.StopCameraHealthPolling();
                }
                catch (Exception ex)
                {
                    exceptions.Add(ex);
                }
            }
        });

        Task pollReadTask = Task.Run(() =>
        {
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    _ = monitor.IsCameraHealthPolling;
                }
                catch (Exception ex)
                {
                    exceptions.Add(ex);
                }
            }
        });

        await Task.WhenAll(startStopTask, pollReadTask);
        monitor.StopCameraHealthPolling();
        Assert.Empty(exceptions);
    }

    [Fact]
    public async Task PollUnloadTailAsync_WhenNotFullLoadAndUninitializedWithSkipFirstFalse_NeverRunsFullFamilyScan()
    {
        string dir = CreateTempDir();
        string unloadPath = Path.Combine(dir, "UnLoad_1.log");
        File.WriteAllText(unloadPath, BuildUnloadLine("PANEL_U1", 1), Encoding.UTF8);

        int fullFamilyCalls = 0;
        int tailLineCalls = 0;
        long observedMaxBytes = -1;

        var fakeReader = new ConfigurableTailReaderService
        {
            OnReadLogFamilyLinesFromStart = (_, _, _, _, _, _, _, _) =>
            {
                Interlocked.Increment(ref fullFamilyCalls);
            },
            OnReadLogTailLines = (state, lines, _, maxBytes, _, _, _) =>
            {
                Interlocked.Increment(ref tailLineCalls);
                observedMaxBytes = maxBytes;
                lines.Add(BuildUnloadLine("PANEL_U1", 1).TrimEnd());
                state.Initialized = true;
            }
        };

        var monitor = Track(new BackgroundMonitorService(
            tailReader: fakeReader,
            trustedLogRoots: [dir]));

        var state = new LogTailState
        {
            Path = unloadPath,
            Source = "EQP1",
            Initialized = false,
            SkipFirst = false
        };

        IReadOnlyList<MachineUnloadReadResult> results = await monitor.PollUnloadTailAsync([state], timeoutSec: 5);

        MachineUnloadReadResult result = Assert.Single(results);
        Assert.Equal(0, fullFamilyCalls);
        Assert.Equal(1, tailLineCalls);
        Assert.Equal(BackgroundMonitorService.RealtimeCatchUpMaxBytes, observedMaxBytes);
        Assert.Single(result.Records);
    }

    [Fact]
    public async Task CatchUpMachinesAndUnloadLogs_WithActiveProgressBeyondTimeout_ResetsSlidingWatchdogAndStreamsUnloadBatches()
    {
        string dir = CreateTempDir();
        string otpPath = Path.Combine(dir, "OTP_1.log");
        string unloadPath = Path.Combine(dir, "UnLoad_1.log");
        File.WriteAllText(otpPath, BuildOtpBlock("P_OTP", 1), Encoding.UTF8);
        File.WriteAllText(unloadPath, BuildUnloadLine("P_U1", 1), Encoding.UTF8);

        int maxQueuedRawLinesDuringCatchUp = -1;
        var fakeReader = new ConfigurableTailReaderService
        {
            OnReadLogTailUnitsWithProgress = (state, units, _, maxBytes, onProgress, ct) =>
            {
                Assert.Equal(0, maxBytes);
                Assert.NotNull(onProgress);
                for (int i = 0; i < 4; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    Thread.Sleep(350);
                    onProgress!();
                }
                units.Add(new UnitRecord { Index = 1, Source = state.Source, PanelName = "P_OTP", Timestamp = DateTime.Now });
                state.Initialized = true;
                return 1;
            },
            OnReadLogTailLinesWithProgress = (state, lines, _, maxBytes, _, _, onProgress, onBatchLines, ct) =>
            {
                Assert.Equal(0, maxBytes);
                Assert.NotNull(onProgress);
                Assert.NotNull(onBatchLines);
                for (int i = 0; i < 4; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    Thread.Sleep(350);
                    lines.Add(BuildUnloadLine($"P_U{i}", i).TrimEnd());
                    onBatchLines!(lines);
                    lines.Clear();
                    maxQueuedRawLinesDuringCatchUp = Math.Max(maxQueuedRawLinesDuringCatchUp, lines.Count);
                    onProgress!();
                }
                state.Initialized = true;
            }
        };

        var monitor = Track(new BackgroundMonitorService(
            tailReader: fakeReader,
            trustedLogRoots: [dir]));

        var otpState = new LogTailState { Path = otpPath, Source = "EQP1", Initialized = true };
        var unloadState = new LogTailState { Path = unloadPath, Source = "EQP1", Initialized = true };

        IReadOnlyList<MachineTailReadResult> otpRes =
            await monitor.CatchUpMachinesLogsAsync([otpState], timeoutSec: 1);
        MachineTailReadResult singleOtp = Assert.Single(otpRes);
        Assert.False(singleOtp.TimedOut, singleOtp.ErrorMessage);
        Assert.Single(singleOtp.Units);

        IReadOnlyList<MachineUnloadReadResult> unloadRes =
            await monitor.CatchUpUnloadLogsAsync([unloadState], timeoutSec: 1);
        MachineUnloadReadResult singleUnload = Assert.Single(unloadRes);
        Assert.False(singleUnload.TimedOut, singleUnload.ErrorMessage);
        Assert.Equal(4, singleUnload.Records.Count);
        Assert.Equal(0, maxQueuedRawLinesDuringCatchUp);
    }

    private static IOException CreateIoExceptionWithHResult(int hResult, string message) =>
        new(message, hResult);

    private sealed class ConfigurableCameraImageService : ICameraImageService
    {
        private readonly ConcurrentDictionary<string, byte> _openHosts = new(StringComparer.OrdinalIgnoreCase);
        private int _testHostReachableCalls;
        private int _markHostUnreachableCount;
        private string? _lastMarkedPath;

        public bool HostReachableResult { get; set; } = true;
        public int TestHostReachableCalls => Volatile.Read(ref _testHostReachableCalls);
        public int MarkHostUnreachableCount => Volatile.Read(ref _markHostUnreachableCount);
        public string? LastMarkedPath => Volatile.Read(ref _lastMarkedPath);

        public void ResetCircuit()
        {
            _openHosts.Clear();
            Interlocked.Exchange(ref _markHostUnreachableCount, 0);
            Volatile.Write(ref _lastMarkedPath, null);
        }

        public Task<bool> TestHostReachableAsync(string? uncPath, int timeoutMs = 1200, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _testHostReachableCalls);
            return Task.FromResult(HostReachableResult);
        }

        public bool IsHostCircuitOpen(string? path)
        {
            string host = SettingsService.GetUncServerName(path);
            return !string.IsNullOrEmpty(host) && _openHosts.ContainsKey(host);
        }

        public void MarkHostUnreachable(string? path)
        {
            Interlocked.Increment(ref _markHostUnreachableCount);
            Volatile.Write(ref _lastMarkedPath, path);
            string host = SettingsService.GetUncServerName(path);
            if (!string.IsNullOrEmpty(host))
            {
                _openHosts.TryAdd(host, 0);
            }
        }

        public Task<string?> FindPanelImageFolderAsync(string rootPath, string panelName, string sideCode, DateTime? timestamp, bool skipHostCheck = false, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(null);

        public IReadOnlyList<CameraEndpointDescriptor> GetCameraEndpoints(OtpSettings settings) => [];

        public Task<IReadOnlyList<CameraHealthStatus>> CheckCameraEndpointsHealthAsync(IReadOnlyList<CameraEndpointDescriptor> endpoints, int timeoutMs = 600, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<CameraHealthStatus>>([]);
    }

    private sealed class ConfigurableTailReaderService : ILogTailReaderService
    {
        private int _totalReadCalls;
        public int TotalReadCalls => Volatile.Read(ref _totalReadCalls);

        public Action<LogTailState, List<string>, bool, long, bool, ReadOnlyMemory<byte>, CancellationToken>? OnReadLogTailLines { get; set; }
        public Action<LogTailState, List<string>, bool, long, bool, ReadOnlyMemory<byte>, Action?, Action<IReadOnlyList<string>>?, CancellationToken>? OnReadLogTailLinesWithProgress { get; set; }
        public Action<LogTailState, Action<IReadOnlyList<string>, string>, long, DateTime?, DateTime?, ReadOnlyMemory<byte>, Action?, CancellationToken>? OnReadLogFamilyLinesFromStart { get; set; }
        public Func<LogTailState, List<UnitRecord>, bool, long, CancellationToken, int>? OnReadLogTailUnits { get; set; }
        public Func<LogTailState, List<UnitRecord>, bool, long, Action?, CancellationToken, int>? OnReadLogTailUnitsWithProgress { get; set; }
        public Action<LogTailState, List<UnitRecord>, long, DateTime?, DateTime?, Action?, CancellationToken>? OnReadLogUnitsFromFile { get; set; }

        public LogTailState CreateTailState(string path, string source = "") => new() { Path = path, Source = source };

        public void ReadLogTailLines(LogTailState state, List<string> lines, bool skipExisting = false, long maxBytes = 0, bool enableRolloverDrain = true) =>
            ReadLogTailLines(state, lines, skipExisting, maxBytes, enableRolloverDrain, ReadOnlyMemory<byte>.Empty, CancellationToken.None);

        public void ReadLogTailLines(LogTailState state, List<string> lines, bool skipExisting, long maxBytes, bool enableRolloverDrain, CancellationToken cancellationToken) =>
            ReadLogTailLines(state, lines, skipExisting, maxBytes, enableRolloverDrain, ReadOnlyMemory<byte>.Empty, cancellationToken);

        public void ReadLogTailLines(LogTailState state, List<string> lines, bool skipExisting, long maxBytes, bool enableRolloverDrain, ReadOnlyMemory<byte> utf8LineContainsFilter, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _totalReadCalls);
            OnReadLogTailLines?.Invoke(state, lines, skipExisting, maxBytes, enableRolloverDrain, utf8LineContainsFilter, cancellationToken);
        }

        public void ReadLogTailLines(LogTailState state, List<string> lines, bool skipExisting, long maxBytes, bool enableRolloverDrain, ReadOnlyMemory<byte> utf8LineContainsFilter, Action? onProgress, Action<IReadOnlyList<string>>? onBatchLines = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _totalReadCalls);
            if (OnReadLogTailLinesWithProgress is not null)
            {
                OnReadLogTailLinesWithProgress(state, lines, skipExisting, maxBytes, enableRolloverDrain, utf8LineContainsFilter, onProgress, onBatchLines, cancellationToken);
                return;
            }
            OnReadLogTailLines?.Invoke(state, lines, skipExisting, maxBytes, enableRolloverDrain, utf8LineContainsFilter, cancellationToken);
        }

        public void ReadLogFamilyLinesFromStart(LogTailState state, Action<IReadOnlyList<string>, string> onChunkLines, long chunkBytes = 4 * 1024 * 1024, Action? onProgress = null, CancellationToken cancellationToken = default) =>
            ReadLogFamilyLinesFromStart(state, onChunkLines, chunkBytes, null, null, ReadOnlyMemory<byte>.Empty, onProgress, cancellationToken);

        public void ReadLogFamilyLinesFromStart(LogTailState state, Action<IReadOnlyList<string>, string> onChunkLines, long chunkBytes, DateTime? startTime, DateTime? endTime, ReadOnlyMemory<byte> utf8LineContainsFilter, Action? onProgress = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _totalReadCalls);
            OnReadLogFamilyLinesFromStart?.Invoke(state, onChunkLines, chunkBytes, startTime, endTime, utf8LineContainsFilter, onProgress, cancellationToken);
        }

        public void ConvertLogLinesToUnits(LogTailState state, IReadOnlyList<string> lines, List<UnitRecord> units) { }

        public int ReadLogTailUnits(LogTailState state, List<UnitRecord> units, bool skipExisting = false, long maxBytes = 0, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _totalReadCalls);
            return OnReadLogTailUnits?.Invoke(state, units, skipExisting, maxBytes, cancellationToken) ?? 0;
        }

        public int ReadLogTailUnits(LogTailState state, List<UnitRecord> units, bool skipExisting, long maxBytes, Action? onProgress, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _totalReadCalls);
            if (OnReadLogTailUnitsWithProgress is not null)
            {
                return OnReadLogTailUnitsWithProgress(state, units, skipExisting, maxBytes, onProgress, cancellationToken);
            }
            return OnReadLogTailUnits?.Invoke(state, units, skipExisting, maxBytes, cancellationToken) ?? 0;
        }

        public void ReadLogUnitsFromFile(LogTailState state, List<UnitRecord> units, long chunkBytes = 16 * 1024 * 1024, DateTime? startTime = null, DateTime? endTime = null, Action? onProgress = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _totalReadCalls);
            OnReadLogUnitsFromFile?.Invoke(state, units, chunkBytes, startTime, endTime, onProgress, cancellationToken);
        }
    }

    private sealed class TimeoutProbingCameraService(TaskCompletionSource<Exception?> workerFinished) : ICameraImageService
    {
        public Task<bool> TestHostReachableAsync(string? uncPath, int timeoutMs = 1200, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public async Task<string?> FindPanelImageFolderAsync(
            string rootPath,
            string panelName,
            string sideCode,
            DateTime? timestamp,
            bool skipHostCheck = false,
            CancellationToken cancellationToken = default)
        {
            await Task.Delay(1250, CancellationToken.None);
            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                _ = cancellationToken.WaitHandle;
                workerFinished.TrySetResult(null);
            }
            catch (Exception ex)
            {
                workerFinished.TrySetResult(ex);
            }
            return null;
        }

        public IReadOnlyList<CameraEndpointDescriptor> GetCameraEndpoints(OtpSettings settings) => [];

        public Task<IReadOnlyList<CameraHealthStatus>> CheckCameraEndpointsHealthAsync(IReadOnlyList<CameraEndpointDescriptor> endpoints, int timeoutMs = 600, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<CameraHealthStatus>>([]);
    }

    private sealed class TimeoutProbingMesService(
        TaskCompletionSource<Exception?> findFinished,
        TaskCompletionSource<Exception?> extractFinished) : IMesDetailService
    {
        public MesParameterEvaluation EvaluateParameter(string? paramName, string? paramValue, bool groupIsNg = false) =>
            default;

        public IReadOnlyList<MesParameterRow> ConvertFromOtpDefectDetail(string? otpDefectCode, string? otpDefectValue) => [];

        public IReadOnlyList<MesPanelDetailRecord> FindMesPanelDetails(
            string mesLogPath,
            string panelName,
            int maxRotatedFiles = 5,
            long chunkBytes = 4 * 1024 * 1024,
            CancellationToken cancellationToken = default) => [];

        public async Task<IReadOnlyList<MesPanelDetailRecord>> FindMesPanelDetailsAsync(
            string mesLogPath,
            string panelName,
            string? machine = null,
            int maxRotatedFiles = 5,
            long chunkBytes = 4 * 1024 * 1024,
            CancellationToken cancellationToken = default)
        {
            await Task.Delay(1250, CancellationToken.None);
            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                _ = cancellationToken.WaitHandle;
                findFinished.TrySetResult(null);
            }
            catch (Exception ex)
            {
                findFinished.TrySetResult(ex);
            }
            return [];
        }

        public IReadOnlyList<MesPanelDetailRecord> ExtractRecentPanelRecords(
            string mesLogPath,
            int maxBytes = 8 * 1024 * 1024) => [];

        public IReadOnlyList<MesPanelDetailRecord> ExtractRecentPanelRecords(
            string mesLogPath,
            string? machine = null,
            int maxBytes = 8 * 1024 * 1024,
            CancellationToken cancellationToken = default)
        {
            Thread.Sleep(1250);
            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                _ = cancellationToken.WaitHandle;
                extractFinished.TrySetResult(null);
            }
            catch (Exception ex)
            {
                extractFinished.TrySetResult(ex);
            }
            return [];
        }

        public void RegisterUnloadRecords(IEnumerable<UnloadRecordInfo> records) { }
        public IReadOnlyList<MesPanelDetailRecord> GetCachedUnloadMesDetails(string panelName, string? machine = null) => [];
        public void ClearUnloadCache() { }
    }

    [Fact]
    public async Task StopRealtimePolling_CancelsRealtimeCtsBeforeDisposingWatchers_PreventingOrphanedDebounceTimer()
    {
        string dir = CreateTempDir();
        string otpPath = Path.Combine(dir, "OTP_1.log");
        File.WriteAllText(otpPath, BuildOtpBlock("P1", 1), Encoding.UTF8);

        var sessionStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var monitor = Track(new BackgroundMonitorService(
            tailReader: new ConfigurableTailReaderService(),
            tuning: new TuningOptions { RealtimePollMs = 60000 },
            trustedLogRoots: [dir]));

        using var disposeEntered = new ManualResetEventSlim(false);
        using var allowDisposeFinish = new ManualResetEventSlim(false);
        monitor.WatcherFactoryOverrideForTest = (watchDir, filter, _, attachEvents) =>
        {
            var watcher = new InterceptingWatcher(watchDir, filter, () =>
            {
                disposeEntered.Set();
                allowDisposeFinish.Wait(TimeSpan.FromSeconds(5));
            });
            attachEvents(watcher);
            return Task.FromResult<FileSystemWatcher>(watcher);
        };

        monitor.StartRealtimePolling(
            statesProvider: () =>
            {
                sessionStarted.TrySetResult();
                return [];
            },
            onPollCompleted: _ => { });

        await sessionStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await monitor.RegisterWatchersAsync([(dir, "OTP*.log")]);
        Assert.Equal(1, monitor.ActiveWatcherCount);

        Task stopTask = Task.Run(() => monitor.StopRealtimePolling());
        Assert.True(disposeEntered.Wait(TimeSpan.FromSeconds(5)));

        var args = new FileSystemEventArgs(WatcherChangeTypes.Changed, dir, "OTP_1.log");
        monitor.OnLogFileChanged(this, args);

        allowDisposeFinish.Set();
        await stopTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Null(monitor.WatcherDebounceTimerForTest);
    }

    private sealed class InterceptingWatcher(string path, string filter, Action onDispose)
        : FileSystemWatcher(path, filter)
    {
        private int _invoked;

        protected override void Dispose(bool disposing)
        {
            if (disposing && Interlocked.Exchange(ref _invoked, 1) == 0)
            {
                try
                {
                    onDispose();
                }
                catch
                {
                }
            }

            base.Dispose(disposing);
        }
    }
}
