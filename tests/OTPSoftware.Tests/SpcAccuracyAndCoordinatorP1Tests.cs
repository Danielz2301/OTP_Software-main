using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Text.Json;
using OTPSoftware.App.Interfaces;
using OTPSoftware.App.Services;
using OTPSoftware.App.ViewModels;
using OTPSoftware.Core.Display;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;
using OTPSoftware.Core.Services;
using Xunit;

namespace OTPSoftware.Tests;

public sealed class SpcAccuracyAndCoordinatorP1Tests : IDisposable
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
        string dir = Path.Combine(Path.GetTempPath(), "OTP_P1_T8_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    private T Track<T>(T disposable) where T : IDisposable
    {
        _disposables.Add(disposable);
        return disposable;
    }

    private static string BuildOtpBlock(string panelName, DateTime ts)
    {
        string stamp = ts.ToString("yyyy-MM-dd HH:mm:ss");
        return
            $"[{stamp}.000] [GovionLogger.cpp:100] START***\r\n" +
            $"[{stamp}.100] [GovionLogger.cpp:101] PANELNAME:{panelName}\r\n" +
            $"[{stamp}.200] [GovionLogger.cpp:102] END***\r\n";
    }

    private static string BuildUnloadLine(string panelName, DateTime ts, double whiteLv = 320.0)
    {
        string stamp = ts.ToString("yyyy-MM-dd HH:mm:ss");
        return $"[{stamp}.500] Send UI information:{{\"panelName\":\"{panelName}\",\"otp\":{{\"totalTime\":100.5,\"defectValue\":\"[White_Lv={whiteLv}]\",\"result\":\"OK\"}},\"aoi\":{{\"result\":\"OK\"}}}}\r\n";
    }

    private static void WriteMachineSettings(string rootDir, string machineName, string otpPath, string unloadPath, string mesPath)
    {
        string configDir = Path.Combine(rootDir, "config");
        Directory.CreateDirectory(configDir);
        var payload = new
        {
            machines = new[]
            {
                new
                {
                    name = machineName,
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

    [Fact]
    public void GetSpcHistogramData_MultiRunRetestMesFallback_PreservesNgAndOkRunsWithoutLastWriteWins()
    {
        var sut = new StatisticsService();
        DateTime baseTime = new(2026, 11, 30, 10, 0, 0);

        UnitRecord[] units =
        [
            new() { Source = "M1", Pmnt = "PMNT-1A", PanelName = "P1", Timestamp = baseTime },
            new() { Source = "M1", Pmnt = "PMNT-1A", PanelName = "P1", Timestamp = baseTime.AddMinutes(5) },
            new() { Source = "M1", Pmnt = "PMNT-1A", PanelName = "P1", Timestamp = baseTime.AddMinutes(10) }
        ];

        MesPanelDetailRecord[] timedMesRecords =
        [
            new() { Machine = "M1", PanelName = "P1", LogTime = "2026-11-30 10:00:05", OtpDefectValue = "[White_Lv=200]" },
            new() { Machine = "M1", PanelName = "P1", LogTime = "2026-11-30 10:05:05", OtpDefectValue = "[White_Lv=210]" },
            new() { Machine = "M1", PanelName = "P1", LogTime = "2026-11-30 10:10:05", OtpDefectValue = "[White_Lv=450]" }
        ];

        SpcHistogramData timedHist = sut.GetSpcHistogramData(units, "White_Lv", timedMesRecords);
        Assert.Equal(3, timedHist.Metrics.TotalCount);
        Assert.Equal(2, timedHist.Metrics.OutOfSpecCount);
        Assert.Equal(200.0, timedHist.Metrics.Min, precision: 6);
        Assert.Equal(450.0, timedHist.Metrics.Max, precision: 6);
        Assert.Equal((200.0 + 210.0 + 450.0) / 3.0, timedHist.Metrics.Mean, precision: 2);

        MesPanelDetailRecord[] untimestampedMesRecords =
        [
            new() { Machine = "M1", PanelName = "P1", LogTime = string.Empty, OtpDefectValue = "[White_Lv=200]" },
            new() { Machine = "M1", PanelName = "P1", LogTime = string.Empty, OtpDefectValue = "[White_Lv=210]" },
            new() { Machine = "M1", PanelName = "P1", LogTime = string.Empty, OtpDefectValue = "[White_Lv=450]" }
        ];

        SpcHistogramData untimestampedHist = sut.GetSpcHistogramData(units, "White_Lv", untimestampedMesRecords);
        Assert.Equal(3, untimestampedHist.Metrics.TotalCount);
        Assert.Equal(2, untimestampedHist.Metrics.OutOfSpecCount);
        Assert.Equal(200.0, untimestampedHist.Metrics.Min, precision: 6);
        Assert.Equal(450.0, untimestampedHist.Metrics.Max, precision: 6);
        Assert.Equal((200.0 + 210.0 + 450.0) / 3.0, untimestampedHist.Metrics.Mean, precision: 2);
    }

    [Fact]
    public void GetSpcHistogramData_SamePanelAcrossTwoMachines_IsolatesValuesByMachine()
    {
        var sut = new StatisticsService();
        DateTime baseTime = new(2026, 11, 30, 10, 0, 0);

        UnitRecord[] units =
        [
            new() { Source = "M1", Pmnt = "PMNT-1A", PanelName = "P1", Timestamp = baseTime },
            new() { Source = "M2", Pmnt = "PMNT-2A", PanelName = "P1", Timestamp = baseTime.AddMinutes(5) }
        ];

        MesPanelDetailRecord[] isolatedMesRecords =
        [
            new() { Machine = "M1", PanelName = "P1", LogTime = "2026-11-30 10:00:05", OtpDefectValue = "[White_Lv=250]" },
            new() { Machine = "M2", PanelName = "P1", LogTime = "2026-11-30 10:05:05", OtpDefectValue = "[White_Lv=460]" }
        ];

        SpcHistogramData isolatedHist = sut.GetSpcHistogramData(units, "White_Lv", isolatedMesRecords);
        Assert.Equal(2, isolatedHist.Metrics.TotalCount);
        Assert.Equal(1, isolatedHist.Metrics.OutOfSpecCount);
        Assert.Equal(250.0, isolatedHist.Metrics.Min, precision: 6);
        Assert.Equal(460.0, isolatedHist.Metrics.Max, precision: 6);
        Assert.Equal(355.0, isolatedHist.Metrics.Mean, precision: 6);

        // Shared MES_1.log fallback records with Machine == "" still match both machines when machine-specific buckets are absent.
        MesPanelDetailRecord[] sharedFallbackRecords =
        [
            new() { Machine = string.Empty, PanelName = "P1", LogTime = "2026-11-30 10:00:05", OtpDefectValue = "[White_Lv=250]" },
            new() { Machine = string.Empty, PanelName = "P1", LogTime = "2026-11-30 10:05:05", OtpDefectValue = "[White_Lv=460]" }
        ];

        SpcHistogramData sharedHist = sut.GetSpcHistogramData(units, "White_Lv", sharedFallbackRecords);
        Assert.Equal(2, sharedHist.Metrics.TotalCount);
        Assert.Equal(1, sharedHist.Metrics.OutOfSpecCount);
        Assert.Equal(355.0, sharedHist.Metrics.Mean, precision: 6);
    }

    [Fact]
    public void GetSpcHistogramData_Flicker_UsesOneSidedUpperSpecCpk()
    {
        var sut = new StatisticsService();
        double[] values = [0.5, 1.5, 2.5];

        SpcHistogramData hist = sut.GetSpcHistogramData(values, parameterName: "Flk");

        Assert.Null(hist.Metrics.Lsl);
        Assert.Equal(30.0, hist.Metrics.Usl);
        Assert.Null(hist.Metrics.Cp);
        Assert.NotNull(hist.Metrics.Cpk);
        Assert.True(hist.Metrics.Cpk.Value > 9.0, $"Expected one-sided upper Cpk ~9.50, got {hist.Metrics.Cpk}");
        Assert.Equal(9.5, hist.Metrics.Cpk.Value, precision: 6);
        Assert.Equal("<= 30.0", hist.SpecDisplay);

        // Custom spec overriding CCT to upper-bound only must not resurrect built-in LSL = 5500.
        var customService = new StatisticsService(new Dictionary<string, MesParameterSpec>
        {
            ["cct"] = new MesParameterSpec(Min: null, Max: 7500.0, SpecDisplay: null)
        });
        SpcHistogramData customCct = customService.GetSpcHistogramData([6000.0, 6500.0], parameterName: "CCT");
        Assert.Null(customCct.Metrics.Lsl);
        Assert.Equal(7500.0, customCct.Metrics.Usl);
        Assert.Null(customCct.Metrics.Cp);
        Assert.Equal("<= 7500", customCct.SpecDisplay);
    }

    [Fact]
    public void GetSpcHistogramData_SinglePointSmallMagnitude_DoesNotBlowUpAxisWithHalfPad05()
    {
        var sut = new StatisticsService();

        SpcHistogramData whiteXHist = sut.GetSpcHistogramData([0.313], parameterName: "White_x");
        Assert.True(whiteXHist.PlotMinX > 0.25 && whiteXHist.PlotMaxX < 0.38,
            $"Expected tight axis around 0.288..0.338, got [{whiteXHist.PlotMinX}, {whiteXHist.PlotMaxX}]");

        SpcHistogramData unspecSmallHist = sut.GetSpcHistogramData([0.313], parameterName: "CustomCoord");
        Assert.True(unspecSmallHist.PlotMinX > 0.25 && unspecSmallHist.PlotMaxX < 0.38,
            $"Expected magnitude-scaled tight axis without spec, got [{unspecSmallHist.PlotMinX}, {unspecSmallHist.PlotMaxX}]");

        SpcHistogramData constMaxHist = sut.GetSpcHistogramData([double.MaxValue, double.MaxValue], parameterName: "White_Lv");
        Assert.True(double.IsFinite(constMaxHist.PlotMinX));
        Assert.True(double.IsFinite(constMaxHist.PlotMaxX));
        Assert.True(constMaxHist.PlotMaxX > constMaxHist.PlotMinX);
        Assert.True(double.IsFinite(constMaxHist.BinWidth) && constMaxHist.BinWidth > 0.0);
        Assert.All(constMaxHist.Bins, static b =>
        {
            Assert.True(double.IsFinite(b.StartValue));
            Assert.True(double.IsFinite(b.EndValue));
            Assert.True(double.IsFinite(b.CenterValue));
        });
    }

    [Fact]
    public void GetSpcHistogramData_NtscRatioWithSingleCorruptOutlier_DoesNotFlipSpecToPercent()
    {
        var sut = new StatisticsService();
        double[] values = new double[100];
        values[0] = 0.35; // 1 genuine NG (< 0.42)
        for (int i = 1; i < 99; i++)
        {
            values[i] = 0.45; // 98 OK
        }
        values[99] = 2.0; // 1 corrupt outlier > 1.5

        SpcHistogramData hist = sut.GetSpcHistogramData(values, parameterName: "ntsc");

        Assert.Equal(0.42, hist.Metrics.Lsl);
        Assert.Null(hist.Metrics.Usl);
        Assert.Equal(1, hist.Metrics.OutOfSpecCount);
        Assert.Equal(">= 0.42", hist.SpecDisplay);
    }

    [Fact]
    public async Task SpcMesCacheCoordinator_ZeroSmbCoverageGate_Requires99PercentAndMax2MissingAndHealthyUnload()
    {
        string dir = CreateTempDir();
        string mesPath = Path.Combine(dir, "MES_1.log");
        File.WriteAllText(mesPath, "[2026-11-30 10:00:00] dummy\r\n", Encoding.UTF8);

        var countingMes = new RecordingMesDetailService(mesPath);
        using var monitor = Track(new BackgroundMonitorService(
            mesDetailService: countingMes,
            trustedLogRoots: [dir]));

        static UnitRecord MakeUnit(string pmnt, string? otpDefectValue) => new()
        {
            Source = "M1",
            Pmnt = pmnt,
            PanelName = "P1",
            UnloadInfo = otpDefectValue is null
                ? null
                : new UnloadRecordInfo { Machine = "M1", PanelName = "P1", OtpDefectValue = otpDefectValue }
        };

        async Task<int> RunGateAsync(IReadOnlyList<UnitRecord> units, bool isHealthy)
        {
            int before = countingMes.TotalScanCalls;
            using var coordinator = new SpcMesCacheCoordinator(
                monitor,
                new ErrorLoggerService(dir),
                new TuningOptions { ImageSearchTimeoutSec = 5 },
                dir,
                _ => [mesPath],
                () => [("M1", true)],
                () => 0,
                () => null,
                () => null,
                () => units,
                () => "sig",
                () => units.Count,
                () => true,
                () => false,
                () => { },
                isUnloadHealthyForMachine: _ => isHealthy);
            await coordinator.RefreshAsync(units, forceRefresh: true);
            return countingMes.TotalScanCalls - before;
        }

        // (a) 1 embedded + 99 missing -> must trigger MES_1.log fallback.
        var caseA = Enumerable.Range(0, 100)
            .Select(i => MakeUnit("PMNT-1A", i == 0 ? "[White_Lv=320]" : null))
            .ToArray();
        Assert.Equal(1, await RunGateAsync(caseA, isHealthy: true));

        // (b) 100 units with "[Empty]" or "Empty" -> treated as missing -> must trigger MES_1.log fallback.
        var caseB = Enumerable.Range(0, 100)
            .Select(i => MakeUnit("PMNT-1A", i % 2 == 0 ? "[Empty]" : "Empty"))
            .ToArray();
        Assert.Equal(1, await RunGateAsync(caseB, isHealthy: true));
        Assert.Equal("M1", countingMes.LastMachineSeen);

        // (c) 200 units: PMNT-1A 198/198 embedded, PMNT-1B 0/2 embedded -> PMNT-1B fails -> must trigger MES_1.log fallback.
        var caseC = Enumerable.Range(0, 198)
            .Select(_ => MakeUnit("PMNT-1A", "[White_Lv=320]"))
            .Concat(Enumerable.Range(0, 2).Select(_ => MakeUnit("PMNT-1B", null)))
            .ToArray();
        Assert.Equal(1, await RunGateAsync(caseC, isHealthy: true));

        // (d) 200 units all in PMNT-1A with 199/200 embedded (99.5%, missing = 1 <= 2):
        //     healthy=true -> __ZERO_SMB__ (0 scans); healthy=false -> fallback (1 scan).
        var caseD = Enumerable.Range(0, 200)
            .Select(i => MakeUnit("PMNT-1A", i == 0 ? null : "[White_Lv=320]"))
            .ToArray();
        Assert.Equal(0, await RunGateAsync(caseD, isHealthy: true));
        Assert.Equal(1, await RunGateAsync(caseD, isHealthy: false));
    }

    [Fact]
    public async Task SpcMesCacheCoordinator_ConcurrentRefreshAndInvalidate_PublishesTaskAtomicallyAndRespectsEpochAndTrailingOnTimeout()
    {
        string dir = CreateTempDir();
        string mesPath = Path.Combine(dir, "MES_1.log");
        File.WriteAllText(mesPath, "[2026-11-30 10:00:00] dummy\r\n", Encoding.UTF8);

        var units = new UnitRecord[]
        {
            new() { Source = "M1", Pmnt = "PMNT-1A", PanelName = "P1" }
        };

        // (1) Concurrent RefreshAsync shares a single atomic task and single SMB scan.
        var scanEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowScanFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowMes = new ControlledMesDetailService(
            onScan: (callIndex, _, _) =>
            {
                scanEntered.TrySetResult();
                allowScanFinish.Task.GetAwaiter().GetResult();
                return [new MesPanelDetailRecord { Machine = "M1", PanelName = "P1", OtpDefectValue = "[White_Lv=350]" }];
            });
        using var monitor1 = Track(new BackgroundMonitorService(mesDetailService: slowMes, trustedLogRoots: [dir]));
        using var coord1 = new SpcMesCacheCoordinator(
            monitor1,
            new ErrorLoggerService(dir),
            new TuningOptions { ImageSearchTimeoutSec = 10 },
            dir,
            _ => [mesPath],
            () => [("M1", true)],
            () => 0,
            () => null,
            () => null,
            () => units,
            () => "sig",
            () => units.Length,
            () => true,
            () => false,
            () => { },
            isUnloadHealthyForMachine: _ => false);

        Task t1 = coord1.RefreshAsync(units);
        Task t2 = coord1.RefreshAsync(units);
        Task activeTask = coord1.WaitForActiveLoadAsync();
        Assert.False(activeTask.IsCompleted);
        Assert.Same(t1, t2);
        Assert.Same(t1, activeTask);

        await scanEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        allowScanFinish.TrySetResult();
        await Task.WhenAll(t1, t2).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, slowMes.TotalCalls);

        // (2) Invalidate(clearRecords: true) racing with CandidateGroups.Count == 0 must not clear _spcMesCacheStale.
        using var monitor2 = Track(new BackgroundMonitorService(trustedLogRoots: [dir]));
        SpcMesCacheCoordinator? coord2 = null;
        coord2 = new SpcMesCacheCoordinator(
            monitor2,
            new ErrorLoggerService(dir),
            new TuningOptions { ImageSearchTimeoutSec = 5 },
            dir,
            _ => [], // CandidateGroups.Count == 0
            () => [("M1", true)],
            () => 0,
            () => null,
            () =>
            {
                coord2!.Invalidate(clearRecords: true);
                return null;
            },
            () => units,
            () => "sig",
            () => units.Length,
            () => true,
            () => false,
            () => { },
            isUnloadHealthyForMachine: _ => false);

        await coord2.RefreshAsync(units).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(coord2.IsCacheStale());

        // (3) First attempt returns !Completed while a trailing forceRefresh: true is pending -> trailing pass executes;
        //     without trailing refresh, failed attempt sets cooldown so immediate RefreshAsync(false) skips SMB while forceRefresh: true bypasses it.
        var firstAttemptEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstAttempt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var trailingMes = new ControlledMesDetailService(
            onScan: (callIndex, _, _) =>
            {
                if (callIndex == 1)
                {
                    firstAttemptEntered.TrySetResult();
                    releaseFirstAttempt.Task.GetAwaiter().GetResult();
                    throw new IOException("Simulated transient SMB timeout/error on pass 1");
                }

                if (callIndex == 2)
                {
                    return [new MesPanelDetailRecord { Machine = "M1", PanelName = "P1", OtpDefectValue = "[White_Lv=360]" }];
                }

                throw new IOException("Simulated SMB failure for cooldown test");
            });

        var fakeTime = new MutableTimeProvider(new DateTimeOffset(2026, 11, 30, 10, 0, 0, TimeSpan.Zero));
        using var monitor3 = Track(new BackgroundMonitorService(mesDetailService: trailingMes, trustedLogRoots: [dir]));
        using var coord3 = new SpcMesCacheCoordinator(
            monitor3,
            new ErrorLoggerService(dir),
            new TuningOptions { ImageSearchTimeoutSec = 10 },
            dir,
            _ => [mesPath],
            () => [("M1", true)],
            () => 0,
            () => null,
            () => null,
            () => units,
            () => "sig",
            () => units.Length,
            () => true,
            () => false,
            () => { },
            isUnloadHealthyForMachine: _ => false,
            timeProvider: fakeTime);

        Task pass1 = coord3.RefreshAsync(units, forceRefresh: false);
        await firstAttemptEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Task trailingJoined = coord3.RefreshAsync(units, forceRefresh: true);
        Assert.Same(pass1, trailingJoined);
        releaseFirstAttempt.TrySetResult();

        await pass1.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, trailingMes.TotalCalls);
        Assert.Single(coord3.ResolveForChartScope(units));

        // Now trigger call 3 (fails with no trailing refresh), then mark cache stale like 2s polling does:
        // cooldown must prevent immediate non-forced retry spam, while forceRefresh: true bypasses cooldown,
        // and advancing TimeProvider past FailureCooldown allows normal retry.
        await coord3.RefreshAsync(units, forceRefresh: true).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(3, trailingMes.TotalCalls);

        coord3.Invalidate(clearRecords: false);
        await coord3.RefreshAsync(units, forceRefresh: false).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(3, trailingMes.TotalCalls);

        fakeTime.Advance(TimeSpan.FromSeconds(5));
        await coord3.RefreshAsync(units, forceRefresh: false).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(3, trailingMes.TotalCalls);

        await coord3.RefreshAsync(units, forceRefresh: true).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(4, trailingMes.TotalCalls);

        fakeTime.Advance(TimeSpan.FromSeconds(11));
        await coord3.RefreshAsync(units, forceRefresh: false).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(5, trailingMes.TotalCalls);

        // Invalidate(clearRecords: true) clears cooldown immediately.
        coord3.Invalidate(clearRecords: true);
        await coord3.RefreshAsync(units, forceRefresh: false).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(6, trailingMes.TotalCalls);
    }

    [Fact]
    public async Task MainViewModel_LeavingSpcModeOrClosingChartWindow_CancelsActiveSpcMesLoad()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            string dir = CreateTempDir();
            string otpPath = Path.Combine(dir, "OTP_1.log");
            string unloadPath = Path.Combine(dir, "UnLoad_1.log");
            string mesPath = Path.Combine(dir, "MES_1.log");

            DateTime t0 = DateTime.Today.AddMinutes(5);
            File.WriteAllText(otpPath, BuildOtpBlock("P1", t0), Encoding.UTF8);
            File.WriteAllText(mesPath, "[2026-11-30 10:00:00] dummy\r\n", Encoding.UTF8);
            WriteMachineSettings(dir, "EQP1", otpPath, unloadPath, mesPath);

            var scanEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var scanCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var gateLock = new Lock();

            var blockingMes = new ControlledMesDetailService(
                onScan: (_, _, ct) =>
                {
                    lock (gateLock)
                    {
                        scanEntered.TrySetResult();
                    }

                    try
                    {
                        Task.Delay(TimeSpan.FromSeconds(10), ct).GetAwaiter().GetResult();
                    }
                    catch (OperationCanceledException)
                    {
                        lock (gateLock)
                        {
                            scanCanceled.TrySetResult();
                        }
                        throw;
                    }

                    return [];
                });

            var tuning = new TuningOptions { ImageSearchTimeoutSec = 30 };
            var monitor = Track(new BackgroundMonitorService(
                mesDetailService: blockingMes,
                tuning: tuning,
                trustedLogRoots: [dir]));

            var vm = Track(new MainViewModel(
                appRootDir: dir,
                mesDetailService: blockingMes,
                backgroundMonitor: monitor,
                tuning: tuning,
                dialogService: new StubDialogService(),
                localizationService: new LocalizationService("en"),
                enableHistoryPersistence: false));
            vm.PersistUserStateOnClose = false;
            vm.UiDispatcherOverride = WpfStaTestHelper.Dispatcher;

            // Verify fail-closed UnLoad health before load & when UnLoad_1.log is missing.
            Assert.False(vm.IsUnloadHealthyForMachine("EQP1"));
            await vm.LoadLogsAsync();
            Assert.False(vm.IsUnloadHealthyForMachine("EQP1"));

            // (1) Closing ErrorTrendChartWindow cancels active SPC MES load.
            vm.Chart.DisplayMode = ChartDisplayMode.SpcHistogram;
            vm.SetErrorTrendChartOpen(true);
            await scanEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            vm.SetErrorTrendChartOpen(false);
            await scanCanceled.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await vm.WaitForActiveSpcMesLoadAsync().WaitAsync(TimeSpan.FromSeconds(3));

            // (2) Switching Chart.DisplayMode away from SpcHistogram cancels active SPC MES load.
            lock (gateLock)
            {
                scanEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                scanCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            vm.SetErrorTrendChartOpen(true);
            await scanEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            vm.Chart.DisplayMode = ChartDisplayMode.CumulativeTimeline;
            await scanCanceled.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await vm.WaitForActiveSpcMesLoadAsync().WaitAsync(TimeSpan.FromSeconds(3));
            vm.SetErrorTrendChartOpen(false);

            // (3) Leaving SelectedTabIndex == 1 cancels active SPC MES load.
            lock (gateLock)
            {
                scanEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                scanCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            vm.Chart.DisplayMode = ChartDisplayMode.SpcHistogram;
            vm.SelectedTabIndex = 1;
            await scanEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            vm.SelectedTabIndex = 0;
            await scanCanceled.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await vm.WaitForActiveSpcMesLoadAsync().WaitAsync(TimeSpan.FromSeconds(3));
        });
    }

    [Fact]
    public async Task MainViewModel_IsUnloadHealthyForMachine_TracksVerifiedHealthAcrossLoadAndRealtimePolls()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            string dir = CreateTempDir();
            string otpPath = Path.Combine(dir, "OTP_1.log");
            string unloadPath = Path.Combine(dir, "UnLoad_1.log");
            string mesPath = Path.Combine(dir, "MES_1.log");

            DateTime t0 = DateTime.Today.AddMinutes(5);
            File.WriteAllText(otpPath, BuildOtpBlock("P1", t0), Encoding.UTF8);
            File.WriteAllText(unloadPath, BuildUnloadLine("P1", t0.AddSeconds(2), 325.0), Encoding.UTF8);
            WriteMachineSettings(dir, "EQP1", otpPath, unloadPath, mesPath);

            var vm = Track(new MainViewModel(
                appRootDir: dir,
                dialogService: new StubDialogService(),
                localizationService: new LocalizationService("en"),
                enableHistoryPersistence: false));
            vm.PersistUserStateOnClose = false;
            vm.UiDispatcherOverride = WpfStaTestHelper.Dispatcher;

            Assert.False(vm.IsUnloadHealthyForMachine("EQP1"));
            await vm.LoadLogsAsync();
            Assert.True(vm.IsUnloadHealthyForMachine("EQP1"));

            LogTailState unloadState = vm.EnsureUnloadTailStateForMachine(vm.MachineRows[0])!;
            vm.CompleteUnloadRealtimePoll(
            [
                new MachineUnloadReadResult(unloadState, [], Unreachable: true, ErrorMessage: "SMB timeout", Snapshot: unloadState.CreateSnapshot())
            ]);
            Assert.False(vm.IsUnloadHealthyForMachine("EQP1"));

            vm.CompleteUnloadRealtimePoll(
            [
                new MachineUnloadReadResult(unloadState, [], Unreachable: false, Snapshot: unloadState.CreateSnapshot())
            ]);
            Assert.True(vm.IsUnloadHealthyForMachine("EQP1"));

            // Reloading after UnLoad_1.log is removed resets verified health back to false.
            File.Delete(unloadPath);
            await vm.LoadLogsAsync();
            Assert.False(vm.IsUnloadHealthyForMachine("EQP1"));
        });
    }

    [Fact]
    public async Task ResolveForChartScope_WhenGroupFilterSubsetMeetsZeroSmbThresholdForMachineCachedAsFullScan_StillReturnsCachedMesRecords()
    {
        string dir = CreateTempDir();
        string m1MesPath = Path.Combine(dir, "M1", "MES_1.log");
        string m2MesPath = Path.Combine(dir, "M2", "MES_1.log");
        Directory.CreateDirectory(Path.GetDirectoryName(m1MesPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(m2MesPath)!);
        File.WriteAllText(m1MesPath, "[2026-11-30 10:00:00] dummy\r\n", Encoding.UTF8);
        File.WriteAllText(m2MesPath, "[2026-11-30 10:00:00] dummy\r\n", Encoding.UTF8);

        static UnitRecord MakeUnit(string machine, string pmnt, string panelName, string? otpDefectValue) => new()
        {
            Source = machine,
            Pmnt = pmnt,
            PanelName = panelName,
            UnloadInfo = otpDefectValue is null
                ? null
                : new UnloadRecordInfo { Machine = machine, PanelName = panelName, OtpDefectValue = otpDefectValue }
        };

        // Full scope:
        // - M1 has 250 PMNT-1A (248 embedded, 2 missing = 99.2%) + 100 PMNT-1B (99 embedded, 1 missing = 99.0%)
        //   -> 3 total missing (> 2), so full scope loads M1[C=0,H=1]=m1MesPath.
        // - M2 has 10 PMNT-1A (all unembedded) -> M2[C=0,H=1]=m2MesPath.
        var m1PmntA = Enumerable.Range(0, 250)
            .Select(i => MakeUnit("M1", "PMNT-1A", $"M1_A_{i}", i < 2 ? null : "[White_Lv=320]"))
            .ToArray();
        var m1PmntB = Enumerable.Range(0, 100)
            .Select(i => MakeUnit("M1", "PMNT-1B", $"M1_B_{i}", i == 0 ? null : "[White_Lv=320]"))
            .ToArray();
        var m2PmntA = Enumerable.Range(0, 10)
            .Select(i => MakeUnit("M2", "PMNT-1A", $"M2_A_{i}", null))
            .ToArray();

        UnitRecord[] fullUnits = [.. m1PmntA, .. m1PmntB, .. m2PmntA];
        UnitRecord[] pmntAFilteredUnits = [.. m1PmntA, .. m2PmntA];
        IReadOnlyList<UnitRecord> activeScope = fullUnits;
        string scopeSig = "all";

        var mesService = new ControlledMesDetailService(
            onScan: (_, machine, _) => string.Equals(machine, "M1", StringComparison.OrdinalIgnoreCase)
                ? [
                    new MesPanelDetailRecord { Machine = "M1", PanelName = "M1_A_0", OtpDefectValue = "[White_Lv=333]", SourceFile = m1MesPath },
                    new MesPanelDetailRecord { Machine = "M1", PanelName = "M1_B_0", OtpDefectValue = "[White_Lv=334]", SourceFile = m1MesPath }
                ]
                : [
                    new MesPanelDetailRecord { Machine = "M2", PanelName = "M2_A_0", OtpDefectValue = "[White_Lv=340]", SourceFile = m2MesPath }
                ]);

        using var monitor = Track(new BackgroundMonitorService(mesDetailService: mesService, trustedLogRoots: [dir]));
        using var coordinator = new SpcMesCacheCoordinator(
            monitor,
            new ErrorLoggerService(dir),
            new TuningOptions { ImageSearchTimeoutSec = 5 },
            dir,
            machine => string.Equals(machine, "M1", StringComparison.OrdinalIgnoreCase) ? [m1MesPath] : [m2MesPath],
            () => [("M1", true), ("M2", true)],
            () => 0,
            () => null,
            () => null,
            () => activeScope,
            () => scopeSig,
            () => fullUnits.Length,
            () => true,
            () => false,
            () => { },
            isUnloadHealthyForMachine: _ => true);

        await coordinator.RefreshAsync(fullUnits, forceRefresh: true);
        Assert.Equal(2, mesService.TotalCalls);

        IReadOnlyList<MesPanelDetailRecord> fullResolved = coordinator.ResolveForChartScope(fullUnits);
        Assert.Equal(3, fullResolved.Count);

        // Filtered scope (GroupFilter = PMNT-1A):
        // M1 now has 248/250 (2 missing <= 2, 99.2%) -> M1[C=1,H=1]=__ZERO_SMB__
        // M2 remains M2[C=0,H=1]=m2MesPath.
        activeScope = pmntAFilteredUnits;
        scopeSig = "PMNT-1A";
        IReadOnlyList<MesPanelDetailRecord> subsetResolved = coordinator.ResolveForChartScope(pmntAFilteredUnits);

        Assert.NotEmpty(subsetResolved);
        Assert.Contains(subsetResolved, r => string.Equals(r.Machine, "M1", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(subsetResolved, r => string.Equals(r.Machine, "M2", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(3, subsetResolved.Count);

        // Boundary: an uncached machine (M10 vs M1, or __APP_DEFAULT__=) must NOT match M1[C=1,H=1]=__ZERO_SMB__.
        UnitRecord[] uncachedMachineUnits = Enumerable.Range(0, 200)
            .Select(i => MakeUnit("M10", "PMNT-1A", $"M10_{i}", "[White_Lv=320]"))
            .ToArray();
        Assert.Empty(coordinator.ResolveForChartScope(uncachedMachineUnits));

        string appDefaultRoot = Path.Combine(dir, "app[C=1,H=1]");
        string appDefaultMes = Path.Combine(appDefaultRoot, "logs", "MES_1.log");
        Directory.CreateDirectory(Path.GetDirectoryName(appDefaultMes)!);
        File.WriteAllText(appDefaultMes, "[2026-11-30 10:00:00] dummy\r\n", Encoding.UTF8);

        var appDefaultMesService = new RecordingMesDetailService(appDefaultMes);
        using var appDefaultMonitor = Track(new BackgroundMonitorService(mesDetailService: appDefaultMesService, trustedLogRoots: [dir]));
        IReadOnlyList<UnitRecord> emptyUnits = [];
        using var appDefaultCoord = new SpcMesCacheCoordinator(
            appDefaultMonitor,
            new ErrorLoggerService(dir),
            new TuningOptions { ImageSearchTimeoutSec = 5 },
            appDefaultRoot,
            _ => [],
            () => [],
            () => 0,
            () => null,
            () => null,
            () => emptyUnits,
            () => "app-default",
            () => 0,
            () => true,
            () => false,
            () => { },
            isUnloadHealthyForMachine: _ => true);
        await appDefaultCoord.RefreshAsync(emptyUnits, forceRefresh: true);
        Assert.Empty(appDefaultCoord.ResolveForChartScope(m1PmntA));
    }

    private sealed class MutableTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _utcNow = initialUtc;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }

    private sealed class RecordingMesDetailService(string mesPath) : IMesDetailService
    {
        private readonly MesDetailService _inner = new();
        private int _totalScanCalls;
        private string? _lastMachineSeen;

        public int TotalScanCalls => Volatile.Read(ref _totalScanCalls);
        public string? LastMachineSeen => Volatile.Read(ref _lastMachineSeen);

        public MesParameterEvaluation EvaluateParameter(string? paramName, string? paramValue, bool groupIsNg = false) =>
            _inner.EvaluateParameter(paramName, paramValue, groupIsNg);

        public IReadOnlyList<MesParameterRow> ConvertFromOtpDefectDetail(string? otpDefectCode, string? otpDefectValue) =>
            _inner.ConvertFromOtpDefectDetail(otpDefectCode, otpDefectValue);

        public IReadOnlyList<MesPanelDetailRecord> FindMesPanelDetails(
            string mesLogPath,
            string panelName,
            int maxRotatedFiles = 5,
            long chunkBytes = 4 * 1024 * 1024,
            CancellationToken cancellationToken = default) => [];

        public IReadOnlyList<MesPanelDetailRecord> ExtractRecentPanelRecords(string mesLogPath, int maxBytes = 8 * 1024 * 1024)
        {
            Interlocked.Increment(ref _totalScanCalls);
            Volatile.Write(ref _lastMachineSeen, null);
            return [new MesPanelDetailRecord { Machine = "M1", PanelName = "P1", OtpDefectValue = "[White_Lv=330]", SourceFile = mesPath }];
        }

        public IReadOnlyList<MesPanelDetailRecord> ExtractRecentPanelRecords(
            string mesLogPath,
            string? machine,
            int maxBytes = 8 * 1024 * 1024,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _totalScanCalls);
            Volatile.Write(ref _lastMachineSeen, machine);
            return [new MesPanelDetailRecord { Machine = machine ?? string.Empty, PanelName = "P1", OtpDefectValue = "[White_Lv=330]", SourceFile = mesPath }];
        }
    }

    private sealed class ControlledMesDetailService(
        Func<int, string?, CancellationToken, IReadOnlyList<MesPanelDetailRecord>> onScan) : IMesDetailService
    {
        private readonly MesDetailService _inner = new();
        private int _calls;

        public int TotalCalls => Volatile.Read(ref _calls);

        public MesParameterEvaluation EvaluateParameter(string? paramName, string? paramValue, bool groupIsNg = false) =>
            _inner.EvaluateParameter(paramName, paramValue, groupIsNg);

        public IReadOnlyList<MesParameterRow> ConvertFromOtpDefectDetail(string? otpDefectCode, string? otpDefectValue) =>
            _inner.ConvertFromOtpDefectDetail(otpDefectCode, otpDefectValue);

        public IReadOnlyList<MesPanelDetailRecord> FindMesPanelDetails(
            string mesLogPath,
            string panelName,
            int maxRotatedFiles = 5,
            long chunkBytes = 4 * 1024 * 1024,
            CancellationToken cancellationToken = default) => [];

        public IReadOnlyList<MesPanelDetailRecord> ExtractRecentPanelRecords(string mesLogPath, int maxBytes = 8 * 1024 * 1024)
        {
            int idx = Interlocked.Increment(ref _calls);
            return onScan(idx, null, CancellationToken.None);
        }

        public IReadOnlyList<MesPanelDetailRecord> ExtractRecentPanelRecords(
            string mesLogPath,
            string? machine,
            int maxBytes = 8 * 1024 * 1024,
            CancellationToken cancellationToken = default)
        {
            int idx = Interlocked.Increment(ref _calls);
            return onScan(idx, machine, cancellationToken);
        }
    }

    [Fact]
    public async Task SpcMesCacheCoordinator_TrailingForceRefreshDuringUiCallback_RunsSecondPassAndClearsStale()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            string dir = CreateTempDir();
            string mesPath = Path.Combine(dir, "MES_1.log");
            File.WriteAllText(mesPath, "[2026-11-30 10:00:00] dummy\r\n", Encoding.UTF8);

            var units = new UnitRecord[]
            {
                new() { Source = "M1", Pmnt = "PMNT-1A", PanelName = "P1" }
            };

            var controlledMes = new ControlledMesDetailService(
                onScan: (callIndex, _, _) => callIndex == 1
                    ? [new MesPanelDetailRecord { Machine = "M1", PanelName = "P1", OtpDefectValue = "[White_Lv=330]" }]
                    : [new MesPanelDetailRecord { Machine = "M1", PanelName = "P1", OtpDefectValue = "[White_Lv=355]" }]);

            using var monitor = Track(new BackgroundMonitorService(mesDetailService: controlledMes, trustedLogRoots: [dir]));
            SpcMesCacheCoordinator? coord = null;
            Task? trailingTask = null;
            int uiCallbacks = 0;

            coord = new SpcMesCacheCoordinator(
                monitor,
                new ErrorLoggerService(dir),
                new TuningOptions { ImageSearchTimeoutSec = 10 },
                dir,
                _ => [mesPath],
                () => [("M1", true)],
                () => 0,
                () => null,
                () => null,
                () => units,
                () => "sig",
                () => units.Length,
                () => true,
                () => false,
                () =>
                {
                    if (Interlocked.Increment(ref uiCallbacks) == 1)
                    {
                        trailingTask = coord!.RefreshAsync(units, forceRefresh: true);
                    }
                },
                isUnloadHealthyForMachine: _ => false);
            Track(coord);

            await coord.RefreshAsync(units).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(trailingTask);
            await trailingTask!.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(2, controlledMes.TotalCalls);
            Assert.False(coord.IsCacheStale());
            var latest = Assert.Single(coord.ResolveForChartScope(units));
            Assert.Equal("[White_Lv=355]", latest.OtpDefectValue);
        });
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
}
