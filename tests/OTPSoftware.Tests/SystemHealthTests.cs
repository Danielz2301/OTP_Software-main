using System.IO;
using System.Text;
using Microsoft.Data.Sqlite;
using OTPSoftware.App.Interfaces;
using OTPSoftware.App.Services;
using OTPSoftware.App.ViewModels;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;
using OTPSoftware.Core.Services;
using Xunit;

namespace OTPSoftware.Tests;

public sealed class SystemHealthTests : IDisposable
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
        string dir = Path.Combine(Path.GetTempPath(), "OTP_HealthTest_" + Guid.NewGuid().ToString("N"));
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
    public async Task CameraImageService_And_SqliteHistoryStore_ExposeAccurateCircuitAndDbMetadata()
    {
        var fakeTime = new MutableHealthTimeProvider(new DateTime(2026, 12, 11, 10, 0, 0));
        var camera = new CameraImageService(
            hostCooldown: TimeSpan.FromSeconds(10),
            timeProvider: fakeTime)
        {
            TcpHostProbeOverride = (host, _, _) =>
                Task.FromResult(string.Equals(host, "192.168.1.50", StringComparison.OrdinalIgnoreCase))
        };

        // Successful probe records last success timestamp and closed breaker.
        Assert.True(await camera.TestHostReachableAsync(@"\\192.168.1.50\Share\OTP_1.log", 500));

        // Failed probe / explicit mark opens breaker with exact remaining cooldown.
        camera.MarkHostUnreachable(@"\\192.168.1.99\Share\OTP_1.log");

        IReadOnlyList<CameraHostCircuitSnapshot> initial = camera.GetHostCircuitSnapshots();
        Assert.Equal(2, initial.Count);

        // Open circuits sort first, then alphabetical by host name.
        Assert.Equal("192.168.1.99", initial[0].HostName);
        Assert.True(initial[0].IsOpen);
        Assert.InRange(initial[0].RemainingCooldownSec, 9.5, 10.1);
        Assert.Null(initial[0].LastSuccessfulProbeLocal);

        Assert.Equal("192.168.1.50", initial[1].HostName);
        Assert.False(initial[1].IsOpen);
        Assert.Equal(0.0, initial[1].RemainingCooldownSec);
        Assert.NotNull(initial[1].LastSuccessfulProbeLocal);

        // Advance past cooldown -> breaker expires cleanly.
        fakeTime.Advance(TimeSpan.FromSeconds(12));
        IReadOnlyList<CameraHostCircuitSnapshot> afterCooldown = camera.GetHostCircuitSnapshots();
        CameraHostCircuitSnapshot expiredHost = Assert.Single(afterCooldown, h => h.HostName == "192.168.1.99");
        Assert.False(expiredHost.IsOpen);
        Assert.Equal(0.0, expiredHost.RemainingCooldownSec);

        // SqliteHistoryStore exposes DatabasePath via IHistoryStore.
        string tempDir = CreateTempDir();
        string dbPath = Path.Combine(tempDir, "data", "otp-history.db");
        using var store = new SqliteHistoryStore(dbPath, retentionDays: 15, timeProvider: fakeTime);
        IHistoryStore iface = store;
        Assert.Equal(Path.GetFullPath(dbPath), iface.DatabasePath);
    }

    [Fact]
    public async Task BackgroundMonitor_TracksRealtimeLatencySeparatelyFromFullLoadsAndCircuitSkips_AndReadsLogTail()
    {
        string tempDir = CreateTempDir();
        string otpPath = Path.Combine(tempDir, "OTP_1.log");
        string missingUnloadPath = Path.Combine(tempDir, "UnLoad_1.log");
        await File.WriteAllTextAsync(otpPath, string.Empty);

        var fakeTime = new MutableHealthTimeProvider(new DateTime(2026, 12, 11, 11, 0, 0));
        TimeSpan simulatedIoDelay = TimeSpan.Zero;

        var camera = new CameraImageService(hostCooldown: TimeSpan.FromSeconds(10), timeProvider: fakeTime)
        {
            TcpHostProbeOverride = (_, _, _) => Task.FromResult(false)
        };
        var errorLogger = new ErrorLoggerService(tempDir);
        var tailReader = new AdvancingFakeTailReader(() => fakeTime.Advance(simulatedIoDelay));

        using var monitor = Track(new BackgroundMonitorService(
            tailReader: tailReader,
            cameraImageService: camera,
            errorLogger: errorLogger,
            tuning: new TuningOptions { SlowServerWarnSec = 5 },
            trustedLogRoots: [tempDir, @"\\10.0.0.88\Share"],
            timeProvider: fakeTime));

        var configured = new MachineIoStreamDescriptor[]
        {
            new("MMAPI120", "OTP", otpPath),
            new("MMAPI120", "UnLoad", missingUnloadPath)
        };

        // 1. Before any poll -> Idle seeded cleanly from configured streams
        IReadOnlyList<MachineIoHealthSnapshot> beforePoll = monitor.GetMachineIoHealthSnapshots(configured, slowThresholdMs: 5000);
        Assert.Equal(2, beforePoll.Count);
        Assert.All(beforePoll, r => Assert.Equal(MachineIoHealthStatus.Idle, r.Status));
        Assert.All(beforePoll, r => Assert.Equal(0, r.PollCount));

        // 2. Full history load taking 8000ms must NOT pollute realtime latency metrics or mark Slow
        simulatedIoDelay = TimeSpan.FromMilliseconds(8000);
        var otpState = new LogTailState { Source = "MMAPI120", Path = otpPath };
        await monitor.LoadMachinesLogsAsync([otpState], timeoutSec: 30);

        IReadOnlyList<MachineIoHealthSnapshot> afterFullLoad = monitor.GetMachineIoHealthSnapshots(configured, slowThresholdMs: 5000);
        var otpAfterLoad = Assert.Single(afterFullLoad, r => r.StreamKind == "OTP");
        Assert.Equal(0, otpAfterLoad.PollCount);
        Assert.Equal(0.0, otpAfterLoad.MaxLatencyMs);
        Assert.Equal(MachineIoHealthStatus.Idle, otpAfterLoad.Status);

        // 3. Fast realtime poll (120ms) -> Healthy, slow poll (6000ms) -> Slow
        simulatedIoDelay = TimeSpan.FromMilliseconds(120);
        await monitor.PollMachinesTailAsync([otpState], timeoutSec: 10);
        var afterFast = Assert.Single(monitor.GetMachineIoHealthSnapshots(configured, slowThresholdMs: 5000), r => r.StreamKind == "OTP");
        Assert.Equal(1, afterFast.PollCount);
        Assert.Equal(MachineIoHealthStatus.Healthy, afterFast.Status);
        Assert.InRange(afterFast.LastLatencyMs, 115.0, 125.0);

        simulatedIoDelay = TimeSpan.FromMilliseconds(6000);
        await monitor.PollMachinesTailAsync([otpState], timeoutSec: 10);
        var afterSlow = Assert.Single(monitor.GetMachineIoHealthSnapshots(configured, slowThresholdMs: 5000), r => r.StreamKind == "OTP");
        Assert.Equal(2, afterSlow.PollCount);
        Assert.Equal(MachineIoHealthStatus.Slow, afterSlow.Status);
        Assert.InRange(afterSlow.MaxLatencyMs, 5990.0, 6010.0);
        Assert.InRange(afterSlow.AvgLatencyMs, 3050.0, 3070.0);

        // 4. Optional missing UnLoad_1.log stays Idle (never misclassified as Healthy)
        var unloadState = new LogTailState { Source = "MMAPI120", Path = missingUnloadPath };
        await monitor.PollUnloadTailAsync([unloadState], timeoutSec: 10);
        var unloadSnap = Assert.Single(monitor.GetMachineIoHealthSnapshots(configured, slowThresholdMs: 5000), r => r.StreamKind == "UnLoad");
        Assert.Equal(MachineIoHealthStatus.Idle, unloadSnap.Status);

        // 5. Open circuit breaker short-circuits (~0ms) must flip Status=Unreachable WITHOUT inflating UnreachableCount or dragging AvgLatencyMs down
        string uncOtpPath = @"\\10.0.0.88\Share\OTP_1.log";
        var uncConfigured = new MachineIoStreamDescriptor[] { new("MMAPI110", "OTP", uncOtpPath) };
        var uncState = new LogTailState { Source = "MMAPI110", Path = uncOtpPath };

        simulatedIoDelay = TimeSpan.Zero;
        // First real failed TCP probe attempts I/O and marks breaker open (UnreachableCount = 1)
        await monitor.PollMachinesTailAsync([uncState], timeoutSec: 10);
        var afterFirstFail = Assert.Single(monitor.GetMachineIoHealthSnapshots(uncConfigured, slowThresholdMs: 5000));
        Assert.Equal(MachineIoHealthStatus.Unreachable, afterFirstFail.Status);
        Assert.Equal(1, afterFirstFail.UnreachableCount);

        // Second poll during open cooldown skips at ~0ms -> must NOT increment UnreachableCount or PollCount
        await monitor.PollMachinesTailAsync([uncState], timeoutSec: 10);
        var afterBreakerSkip = Assert.Single(monitor.GetMachineIoHealthSnapshots(uncConfigured, slowThresholdMs: 5000));
        Assert.Equal(MachineIoHealthStatus.Unreachable, afterBreakerSkip.Status);
        Assert.Equal(1, afterBreakerSkip.UnreachableCount);
        Assert.Equal(afterFirstFail.PollCount, afterBreakerSkip.PollCount);

        // 6. Changing stream path resets prior telemetry
        string altOtpPath = Path.Combine(tempDir, "OTP_ALT.log");
        var renamedConfig = new MachineIoStreamDescriptor[] { new("MMAPI120", "OTP", altOtpPath) };
        var resetSnap = Assert.Single(monitor.GetMachineIoHealthSnapshots(renamedConfig, slowThresholdMs: 5000));
        Assert.Equal(MachineIoHealthStatus.Idle, resetSnap.Status);
        Assert.Equal(0, resetSnap.PollCount);

        // 7. ErrorLoggerService.ReadRecentLines handles missing file + >32KB tail with UTF-8 Vietnamese text
        Assert.Empty(errorLogger.ReadRecentLines(40));
        Directory.CreateDirectory(errorLogger.LogDirectory);
        var sb = new StringBuilder();
        for (int i = 0; i < 600; i++)
        {
            sb.AppendLine($"[2026-12-11 11:00:00] [DIAG] Dòng nhật ký tiếng Việt #{i:D3}: lỗi kết nối máy chủ SMB");
        }
        await File.WriteAllTextAsync(errorLogger.LogFilePath, sb.ToString(), new UTF8Encoding(false));
        IReadOnlyList<string> recent = errorLogger.ReadRecentLines(15);
        Assert.Equal(15, recent.Count);
        Assert.Contains("#585:", recent[0], StringComparison.Ordinal);
        Assert.Contains("#599:", recent[^1], StringComparison.Ordinal);
    }

    private sealed class AdvancingFakeTailReader(Action onRead) : ILogTailReaderService
    {
        public LogTailState CreateTailState(string path, string source = "") =>
            new() { Path = path, Source = source };

        public void ReadLogTailLines(LogTailState state, List<string> lines, bool skipExisting = false, long maxBytes = 0, bool enableRolloverDrain = true)
        {
            onRead();
            if (File.Exists(state.Path))
            {
                state.Initialized = true;
            }
        }

        public void ConvertLogLinesToUnits(LogTailState state, IReadOnlyList<string> lines, List<UnitRecord> units) { }

        public int ReadLogTailUnits(LogTailState state, List<UnitRecord> units, bool skipExisting = false, long maxBytes = 0, CancellationToken cancellationToken = default)
        {
            onRead();
            if (File.Exists(state.Path))
            {
                state.Initialized = true;
            }
            return 0;
        }

        public void ReadLogUnitsFromFile(LogTailState state, List<UnitRecord> units, long chunkBytes = 16 * 1024 * 1024, DateTime? startTime = null, DateTime? endTime = null, Action? onProgress = null, CancellationToken cancellationToken = default)
        {
            onRead();
            if (File.Exists(state.Path))
            {
                state.Initialized = true;
            }
        }
    }

    private sealed class MutableHealthTimeProvider(DateTime initialLocal) : TimeProvider
    {
        private DateTimeOffset _utcNow = new(DateTime.SpecifyKind(initialLocal, DateTimeKind.Utc), TimeSpan.Zero);
        private long _timestampTicks;

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public override long GetTimestamp() => Interlocked.Read(ref _timestampTicks);

        public void Advance(TimeSpan delta)
        {
            _utcNow = _utcNow.Add(delta);
            Interlocked.Add(ref _timestampTicks, (long)(delta.TotalSeconds * TimestampFrequency));
        }
    }

    [Fact]
    public async Task SystemHealthViewModel_CapturesDbAndMemoryMetrics_FormatsDiagnostics_AndStopsTimerOnDispose()
    {
        string tempDir = CreateTempDir();
        string dbPath = Path.Combine(tempDir, "data", "otp-history.db");

        var fakeTime = new MutableHealthTimeProvider(new DateTime(2026, 12, 11, 12, 0, 0));
        using var store = new SqliteHistoryStore(dbPath, retentionDays: 15, timeProvider: fakeTime);
        await store.PurgeExpiredAsync(); // materializes DB + WAL/SHM cleanly on disk
        var camera = new CameraImageService(timeProvider: fakeTime);
        camera.MarkHostUnreachable(@"\\10.0.0.77\Share\Img");

        var logger = new ErrorLoggerService(tempDir);
        logger.LogDiagnostic("Sample health diagnostic line");

        using var monitor = Track(new BackgroundMonitorService(
            cameraImageService: camera,
            errorLogger: logger,
            trustedLogRoots: [tempDir],
            timeProvider: fakeTime));
        using var coordinator = Track(new HistoryPersistenceCoordinator(store, logger, timeProvider: fakeTime));

        var streams = new MachineIoStreamDescriptor[]
        {
            new("MMAPI120", "OTP", Path.Combine(tempDir, "OTP_1.log"))
        };

        string? copiedText = null;
        string? openedFolder = null;

        await WpfStaTestHelper.RunAsync(async () =>
        {
            using var vm = new SystemHealthViewModel(
                () => SystemHealthSnapshotService.CaptureSnapshot(
                    ramUnitsCount: 42,
                    ramEvictedCount: 7,
                    configuredStreams: streams,
                    backgroundMonitor: monitor,
                    cameraImageService: camera,
                    historyStore: store,
                    historyCoordinator: coordinator,
                    errorLogger: logger,
                    timeProvider: fakeTime,
                    slowThresholdMs: 5000),
                logger.LogDirectory,
                new LocalizationService("en"),
                WpfStaTestHelper.Dispatcher)
            {
                ClipboardWriterOverride = txt =>
                {
                    copiedText = txt;
                    return Task.FromResult(true);
                },
                OpenFolderOverride = dir =>
                {
                    openedFolder = dir;
                    return true;
                }
            };

            Assert.True(vm.IsAutoRefreshTimerRunning);
            await vm.RefreshAsync();

            Assert.NotNull(vm.LastSnapshot);
            Assert.Equal(42, vm.LastSnapshot!.RamUnitsCount);
            Assert.Equal(7, vm.LastSnapshot.RamEvictedCount);
            long expectedBytes =
                (File.Exists(dbPath) ? new FileInfo(dbPath).Length : 0) +
                (File.Exists(dbPath + "-wal") ? new FileInfo(dbPath + "-wal").Length : 0) +
                (File.Exists(dbPath + "-shm") ? new FileInfo(dbPath + "-shm").Length : 0);
            Assert.True(vm.LastSnapshot.DbSizeBytes > 0);
            Assert.Equal(expectedBytes, vm.LastSnapshot.TotalStorageBytes);
            Assert.Single(vm.MachineStreams);
            Assert.Single(vm.HostCircuits);
            Assert.Contains("Sample health diagnostic line", vm.RecentLogText, StringComparison.Ordinal);

            Assert.True(await vm.CopyDiagnosticsAsync());
            Assert.NotNull(copiedText);
            Assert.Contains("MMAPI120", copiedText, StringComparison.Ordinal);
            Assert.Contains("10.0.0.77", copiedText, StringComparison.Ordinal);

            vm.OpenLogsFolder();
            Assert.Equal(logger.LogDirectory, openedFolder);

            Assert.False(SystemHealthSnapshotService.IsSafeLocalLogsDirectory(@"\\server\share\logs", out _));
            Assert.False(SystemHealthSnapshotService.IsSafeLocalLogsDirectory(@"C:\temp\..\escape", out _));

            vm.Dispose();
            Assert.True(vm.IsDisposed);
            Assert.False(vm.IsAutoRefreshTimerRunning);
        });
    }

    [Fact]
    public async Task MainViewModel_OpenSystemHealthCommand_ReusesActiveSlotAndDisposesOnShutdown()
    {
        string tempDir = CreateTempDir();
        var dialog = new CapturingHealthDialogService();

        await WpfStaTestHelper.RunAsync(() =>
        {
            var mainVm = new MainViewModel(
                appRootDir: tempDir,
                dialogService: dialog,
                localizationService: new LocalizationService("en"),
                enableHistoryPersistence: false);
            mainVm.PersistUserStateOnClose = false;
            mainVm.UiDispatcherOverride = WpfStaTestHelper.Dispatcher;

            mainVm.OpenSystemHealthCommand.Execute(null);
            SystemHealthViewModel? first = mainVm.ActiveSystemHealthViewModelForTest;
            Assert.NotNull(first);
            Assert.False(first!.IsDisposed);
            Assert.Equal(1, dialog.OpenCallCount);
            Assert.Same(first, dialog.LastShownVm);

            // Second open reuses active non-disposed VM
            mainVm.OpenSystemHealthCommand.Execute(null);
            Assert.Equal(2, dialog.OpenCallCount);
            Assert.Same(first, dialog.LastShownVm);
            Assert.Same(first, mainVm.ActiveSystemHealthViewModelForTest);

            // Disposing MainViewModel disposes active health VM and clears reference
            mainVm.Dispose();
            Assert.True(first.IsDisposed);
            Assert.False(first.IsAutoRefreshTimerRunning);
            Assert.Null(mainVm.ActiveSystemHealthViewModelForTest);
        });
    }

    private sealed class CapturingHealthDialogService : IDialogService
    {
        public int OpenCallCount { get; private set; }
        public SystemHealthViewModel? LastShownVm { get; private set; }

        public string? ShowOpenFileDialog(string title, string filter, string? initialDirectory = null) => null;
        public string? ShowSaveFileDialog(string title, string filter, string defaultExt, string initialFileName, string? initialDirectory = null) => null;
        public void ShowMessage(string message, string title, DialogMessageSeverity severity = DialogMessageSeverity.Information) { }
        public void ShowMesDetailDialog(
            OTPSoftware.Core.Display.DisplayRowViewModel item,
            IReadOnlyList<MesPanelDetailRecord> details,
            string mesLogPath,
            BackgroundMonitorService? backgroundMonitor = null,
            IReadOnlyList<CameraImageConfig>? cameraConfigs = null) { }

        public void ShowSystemHealthWindow(SystemHealthViewModel viewModel)
        {
            OpenCallCount++;
            LastShownVm = viewModel;
        }
    }
}
