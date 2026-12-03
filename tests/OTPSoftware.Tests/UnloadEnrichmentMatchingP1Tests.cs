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

public sealed class UnloadEnrichmentMatchingP1Tests : IDisposable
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
        string dir = Path.Combine(Path.GetTempPath(), "OTP_P1_T2_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    private T Track<T>(T disposable) where T : IDisposable
    {
        _disposables.Add(disposable);
        return disposable;
    }

    private static UnloadRecordInfo CreateUnload(
        string machine,
        string panelName,
        DateTime? timestamp,
        string defectCode = "",
        double? otpTotalTimeMs = null) =>
        new()
        {
            Machine = machine,
            PanelName = panelName,
            Timestamp = timestamp,
            AoiDefectCode = defectCode,
            OtpTotalTimeMs = otpTotalTimeMs
        };

    private static string BuildOtpBlock(string panelName, DateTime ts)
    {
        string stamp = ts.ToString("yyyy-MM-dd HH:mm:ss");
        return
            $"[{stamp}.000] [GovionLogger.cpp:100] START***\r\n" +
            $"[{stamp}.100] [GovionLogger.cpp:101] PANELNAME:{panelName}\r\n" +
            $"[{stamp}.200] [GovionLogger.cpp:102] END***\r\n";
    }

    private static string BuildUnloadLine(string panelName, DateTime ts, string defectCode, double totalTime)
    {
        string stamp = ts.ToString("yyyy-MM-dd HH:mm:ss.fff");
        return
            $"[{stamp}] Send UI information:{{\"panelName\":\"{panelName}\"," +
            $"\"otp\":{{\"totalTime\":{totalTime.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}," +
            $"\"aoi\":{{\"result\":\"NG\",\"defectCode\":\"{defectCode}\"}}}}\r\n";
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

    private MainViewModel CreateMainViewModel(string rootDir)
    {
        var vm = Track(new MainViewModel(
            appRootDir: rootDir,
            dialogService: new StubDialogService(),
            localizationService: new LocalizationService("en"),
            enableHistoryPersistence: false));
        vm.PersistUserStateOnClose = false;
        vm.UiDispatcherOverride = WpfStaTestHelper.Dispatcher;
        return vm;
    }

    [Fact]
    public void TryGet_SingleRun_RejectsStaleUnloadOutsideForwardWindow()
    {
        var targetTime = new DateTime(2026, 11, 30, 10, 0, 0);

        var pastStore = new UnloadEnrichmentStore();
        pastStore.Upsert(CreateUnload("M1", "P1", targetTime.AddHours(-24), defectCode: "YESTERDAY"));

        Assert.False(pastStore.TryGet("M1", "P1", targetTime, out var pastMatch));
        Assert.Null(pastMatch);

        var futureStore = new UnloadEnrichmentStore();
        futureStore.Upsert(CreateUnload("M1", "P1", targetTime.AddMinutes(10).AddSeconds(1), defectCode: "TOO_LATE"));

        Assert.False(futureStore.TryGet("M1", "P1", targetTime, out var futureMatch));
        Assert.Null(futureMatch);
    }

    [Fact]
    public void TryGet_MultiRunRetest_PrefersForwardUnloadOverCloserBackwardUnload()
    {
        var store = new UnloadEnrichmentStore();
        var otpRun2Time = new DateTime(2026, 11, 30, 10, 5, 0);

        var run1Backward = CreateUnload("M1", "P1", otpRun2Time.AddSeconds(-20), defectCode: "RUN1_BACKWARD");
        var run2Forward = CreateUnload("M1", "P1", otpRun2Time.AddSeconds(45), defectCode: "RUN2_FORWARD");
        store.Upsert(run1Backward);
        store.Upsert(run2Forward);

        bool found = store.TryGet("M1", "P1", otpRun2Time, out var matched);

        Assert.True(found);
        Assert.NotNull(matched);
        Assert.Equal("RUN2_FORWARD", matched!.AoiDefectCode);
    }

    [Fact]
    public void TryGet_AllowsSmallBackwardClockSkewUpTo60s_WhenNoForwardRunExists()
    {
        var otpTime = new DateTime(2026, 11, 30, 10, 0, 0);

        // -45s backward skew allowed when no forward run exists inside [0..+10m].
        var withinSkewStore = new UnloadEnrichmentStore();
        withinSkewStore.Upsert(CreateUnload("M1", "P1", otpTime.AddSeconds(-45), defectCode: "SKEW_45S"));
        withinSkewStore.Upsert(CreateUnload("M1", "P1", otpTime.AddMinutes(15), defectCode: "OUT_OF_FORWARD_WINDOW"));
        Assert.True(withinSkewStore.TryGet("M1", "P1", otpTime, out var matchedSkew));
        Assert.Equal("SKEW_45S", matchedSkew!.AoiDefectCode);

        // -61s backward skew rejected.
        var beyondSkewStore = new UnloadEnrichmentStore();
        beyondSkewStore.Upsert(CreateUnload("M1", "P1", otpTime.AddSeconds(-61), defectCode: "SKEW_61S"));
        Assert.False(beyondSkewStore.TryGet("M1", "P1", otpTime, out var rejected));
        Assert.Null(rejected);

        // Exact inclusive boundaries: +10m and -60s.
        var boundaryForwardStore = new UnloadEnrichmentStore();
        boundaryForwardStore.Upsert(CreateUnload("M1", "P1", otpTime.AddMinutes(10), defectCode: "EXACT_PLUS_10M"));
        Assert.True(boundaryForwardStore.TryGet("M1", "P1", otpTime, out var forwardBoundary));
        Assert.Equal("EXACT_PLUS_10M", forwardBoundary!.AoiDefectCode);

        var boundaryBackwardStore = new UnloadEnrichmentStore();
        boundaryBackwardStore.Upsert(CreateUnload("M1", "P1", otpTime.AddSeconds(-60), defectCode: "EXACT_MINUS_60S"));
        Assert.True(boundaryBackwardStore.TryGet("M1", "P1", otpTime, out var backwardBoundary));
        Assert.Equal("EXACT_MINUS_60S", backwardBoundary!.AoiDefectCode);
    }

    [Fact]
    public void TryGet_MidnightCrossOverRetest_MatchesCorrectForwardRun()
    {
        var store = new UnloadEnrichmentStore();
        var otpRun2 = new DateTime(2026, 11, 30, 23, 59, 50);
        var unloadRun1 = new DateTime(2026, 11, 30, 23, 59, 35);
        var unloadRun2 = new DateTime(2026, 12, 1, 0, 0, 40);

        store.Upsert(CreateUnload("M1", "P1", unloadRun1, defectCode: "RUN1_BEFORE_MIDNIGHT"));
        store.Upsert(CreateUnload("M1", "P1", unloadRun2, defectCode: "RUN2_AFTER_MIDNIGHT"));

        bool found = store.TryGet("M1", "P1", otpRun2, out var matched);

        Assert.True(found);
        Assert.NotNull(matched);
        Assert.Equal("RUN2_AFTER_MIDNIGHT", matched!.AoiDefectCode);
        Assert.Equal(unloadRun2, matched.Timestamp);
    }

    [Fact]
    public void TryGet_NullTargetTimestamp_StillReturnsNewestRun()
    {
        var store = new UnloadEnrichmentStore();
        var older = new DateTime(2026, 11, 29, 8, 0, 0);
        var newest = new DateTime(2026, 11, 30, 18, 0, 0);

        store.Upsert(CreateUnload("M1", "P1", older, defectCode: "OLDER"));
        store.Upsert(CreateUnload("M1", "P1", newest, defectCode: "NEWEST"));

        Assert.True(store.TryGet("M1", "P1", out var info3Arg));
        Assert.Equal("NEWEST", info3Arg!.AoiDefectCode);

        Assert.True(store.TryGet("M1", "P1", null, out var infoNull));
        Assert.Equal("NEWEST", infoNull!.AoiDefectCode);

        Assert.True(store.TryGet("M1", "P1", DateTime.MinValue, out var infoMinValue));
        Assert.Equal("NEWEST", infoMinValue!.AoiDefectCode);
    }

    [Fact]
    public void TryGet_WithTargetTimestamp_AndUntimestampedRunsOnly_ReturnsFalse()
    {
        var store = new UnloadEnrichmentStore();
        store.Upsert(CreateUnload("M1", "P1", timestamp: null, defectCode: "NO_TS"));
        store.Upsert(CreateUnload("M1", "P1", timestamp: DateTime.MinValue, defectCode: "MIN_TS"));

        var targetTime = new DateTime(2026, 11, 30, 12, 0, 0);
        bool found = store.TryGet("M1", "P1", targetTime, out var matched);

        Assert.False(found);
        Assert.Null(matched);
    }

    [Fact]
    public void TryGet_MixedUtcAndLocalKinds_NormalizesBeforeComparing()
    {
        var otpLocal = new DateTime(2026, 11, 30, 14, 0, 0, DateTimeKind.Local);
        var unloadUtc = otpLocal.AddSeconds(30).ToUniversalTime();

        var singleRunStore = new UnloadEnrichmentStore();
        singleRunStore.Upsert(CreateUnload("M1", "P1", unloadUtc, defectCode: "MIXED_UTC"));
        Assert.True(singleRunStore.TryGet("M1", "P1", otpLocal, out var singleMatched));
        Assert.Equal("MIXED_UTC", singleMatched!.AoiDefectCode);

        // Include a +5m local candidate so naive tick subtraction cannot accidentally fall back or pick the wrong run.
        var multiRunStore = new UnloadEnrichmentStore();
        multiRunStore.Upsert(CreateUnload("M1", "P1", unloadUtc, defectCode: "MIXED_UTC"));
        multiRunStore.Upsert(CreateUnload("M1", "P1", otpLocal.AddMinutes(5), defectCode: "LATER_LOCAL"));

        bool found = multiRunStore.TryGet("M1", "P1", otpLocal, out var matched);

        Assert.True(found);
        Assert.NotNull(matched);
        Assert.Equal("MIXED_UTC", matched!.AoiDefectCode);

        // Reverse direction: OTP in UTC, UnLoad in Local.
        var otpUtc = otpLocal.ToUniversalTime();
        var unloadLocal = otpUtc.AddSeconds(45).ToLocalTime();

        var reverseStore = new UnloadEnrichmentStore();
        reverseStore.Upsert(CreateUnload("M1", "P1", unloadLocal, defectCode: "MIXED_LOCAL"));
        reverseStore.Upsert(CreateUnload("M1", "P1", otpUtc.AddMinutes(5), defectCode: "LATER_UTC"));

        bool foundReverse = reverseStore.TryGet("M1", "P1", otpUtc, out var reverseMatched);

        Assert.True(foundReverse);
        Assert.NotNull(reverseMatched);
        Assert.Equal("MIXED_LOCAL", reverseMatched!.AoiDefectCode);
    }

    [Fact]
    public async Task ProcessUnloadRealtimeBatch_SingleUnitInRam_PassesUnitTimestampToPreventStaleOverwrite()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            string dir = CreateTempDir();
            string otpPath = Path.Combine(dir, "OTP_1.log");
            string unloadPath = Path.Combine(dir, "UnLoad_1.log");
            string mesPath = Path.Combine(dir, "MES_1.log");

            DateTime t0 = DateTime.Today.AddMinutes(5);
            File.WriteAllText(otpPath, BuildOtpBlock("P1", t0), Encoding.UTF8);
            File.WriteAllText(unloadPath, string.Empty, Encoding.UTF8);
            WriteMachineSettings(dir, "M1", otpPath, unloadPath, mesPath);

            var vm = CreateMainViewModel(dir);
            await vm.LoadLogsAsync();

            UnitRecord unit = Assert.Single(vm.DisplayState.AllUnits);
            Assert.Equal("P1", unit.PanelName);
            Assert.Null(unit.UnloadInfo);

            LogTailState unloadTailState = vm.EnsureUnloadTailStateForMachine(vm.MachineRows[0])!;
            File.AppendAllText(unloadPath, BuildUnloadLine("P1", t0.AddMinutes(20), "LATE_RETEST", 999.9), Encoding.UTF8);

            IReadOnlyList<MachineUnloadReadResult> unloadResults =
                await vm.BackgroundMonitor.PollUnloadTailAsync([unloadTailState], timeoutSec: 5);
            vm.CompleteUnloadRealtimePoll(unloadResults);

            Assert.Null(unit.UnloadInfo);
        });
    }

    [Fact]
    public async Task ProcessUnloadRealtimeBatch_SingleUnitInRam_WithMatchedUnload_DoesNotOverwriteWithLateRetest()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            string dir = CreateTempDir();
            string otpPath = Path.Combine(dir, "OTP_1.log");
            string unloadPath = Path.Combine(dir, "UnLoad_1.log");
            string mesPath = Path.Combine(dir, "MES_1.log");

            DateTime t0 = DateTime.Today.AddMinutes(5);
            File.WriteAllText(otpPath, BuildOtpBlock("P1", t0), Encoding.UTF8);
            File.WriteAllText(unloadPath, BuildUnloadLine("P1", t0.AddSeconds(5), "INITIAL_MATCH", 100.5), Encoding.UTF8);
            WriteMachineSettings(dir, "M1", otpPath, unloadPath, mesPath);

            var vm = CreateMainViewModel(dir);
            await vm.LoadLogsAsync();

            UnitRecord unit = Assert.Single(vm.DisplayState.AllUnits);
            Assert.NotNull(unit.UnloadInfo);
            Assert.Equal("INITIAL_MATCH", unit.UnloadInfo!.AoiDefectCode);
            Assert.Equal(100.5, unit.UnloadInfo.OtpTotalTimeMs);

            LogTailState unloadTailState = vm.EnsureUnloadTailStateForMachine(vm.MachineRows[0])!;
            File.AppendAllText(unloadPath, BuildUnloadLine("P1", t0.AddMinutes(20), "LATE_RETEST", 999.9), Encoding.UTF8);

            IReadOnlyList<MachineUnloadReadResult> unloadResults =
                await vm.BackgroundMonitor.PollUnloadTailAsync([unloadTailState], timeoutSec: 5);
            vm.CompleteUnloadRealtimePoll(unloadResults);

            Assert.NotNull(unit.UnloadInfo);
            Assert.Equal("INITIAL_MATCH", unit.UnloadInfo!.AoiDefectCode);
            Assert.Equal(100.5, unit.UnloadInfo.OtpTotalTimeMs);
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
