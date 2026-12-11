using System.IO;
using System.Xml.Linq;
using OTPSoftware.App.Interfaces;
using OTPSoftware.App.Services;
using OTPSoftware.App.ViewModels;
using OTPSoftware.Core.Models;
using OTPSoftware.Core.Services;
using Xunit;

namespace OTPSoftware.Tests;

public sealed class ShiftForecastTests : IDisposable
{
    private readonly List<string> _tempDirs = [];
    private readonly List<IDisposable> _disposables = [];

    public void Dispose()
    {
        for (int i = _disposables.Count - 1; i >= 0; i--)
        {
            try { _disposables[i].Dispose(); } catch { }
        }

        foreach (string dir in _tempDirs)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private string CreateTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "OTP_ForecastTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    private T Track<T>(T disposable) where T : IDisposable
    {
        _disposables.Add(disposable);
        return disposable;
    }

    private sealed class MutableLocalTimeProvider(DateTime initialLocal) : TimeProvider
    {
        private DateTimeOffset _utcNow = new(DateTime.SpecifyKind(initialLocal, DateTimeKind.Utc), TimeSpan.Zero);

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void SetLocalNow(DateTime localTime) =>
            _utcNow = new DateTimeOffset(DateTime.SpecifyKind(localTime, DateTimeKind.Utc), TimeSpan.Zero);
    }

    private sealed class StubDialogService : IDialogService
    {
        public string? ShowOpenFileDialog(string title, string filter, string? initialDirectory = null) => null;
        public string? ShowSaveFileDialog(string title, string filter, string defaultExt, string initialFileName, string? initialDirectory = null) => null;
        public void ShowMessage(string message, string title, DialogMessageSeverity severity = DialogMessageSeverity.Information) { }
        public void ShowMesDetailDialog(
            OTPSoftware.Core.Display.DisplayRowViewModel item,
            IReadOnlyList<MesPanelDetailRecord> details,
            string mesLogPath,
            BackgroundMonitorService? backgroundMonitor = null,
            IReadOnlyList<CameraImageConfig>? cameraConfigs = null) { }
    }
    private static UnitRecord CreateUnit(
        string source,
        DateTime? timestamp,
        string panelName = "PNL_001",
        string pmnt = "120A01",
        params string[] errors) =>
        new()
        {
            Source = source,
            Pmnt = pmnt,
            PanelName = panelName,
            Timestamp = timestamp,
            Errors = errors
        };

    private static List<UnitRecord> GenerateUniformUnits(
        DateTime start,
        int count,
        int ngCount,
        TimeSpan step)
    {
        var list = new List<UnitRecord>(count);
        for (int i = 0; i < count; i++)
        {
            string source = (i % 2 == 0) ? "MMAPI120" : "MMAPI110";
            string[] errors = i < ngCount ? ["XYLV"] : [];
            list.Add(CreateUnit(source, start.AddTicks(step.Ticks * i), $"PNL_{i:D5}", $"120A{(i % 10):D2}", errors));
        }
        return list;
    }

    [Fact]
    public void Calculate_EarlyShiftWarmup_ReturnsPendingAndDoesNotExtrapolateWildly()
    {
        var tuning = new TuningOptions();
        var export = new ExportService();
        var start = new DateTime(2026, 12, 11, 8, 30, 0);
        var localNow = new DateTime(2026, 12, 11, 8, 40, 0); // 10 min elapsed (< 15 min)
        List<UnitRecord> units = GenerateUniformUnits(start, count: 50, ngCount: 10, TimeSpan.FromSeconds(10));

        ShiftForecastResult result = ShiftForecastService.Calculate(units, localNow, tuning, export);

        Assert.Equal("DAY", result.ShiftName);
        Assert.True(result.IsWarmingUp);
        Assert.Equal(5, result.WarmupRemainingMinutes);
        Assert.Equal(ShiftForecastVolumeVerdict.Pending, result.VolumeVerdict);
        Assert.Equal(ShiftForecastNgVerdict.Pending, result.NgVerdict);
        Assert.Equal(50, result.ActualTotal);
        Assert.Equal(10, result.ActualNg);
        Assert.Equal(50, result.ProjectedEndTotal);
        Assert.Equal(2700, result.ShiftTargetMin);
        Assert.Equal(3500, result.ShiftTargetMax);
    }

    [Fact]
    public void Calculate_AfterWarmupZeroPanels_FlagsBelowMinWithPendingNg()
    {
        var tuning = new TuningOptions();
        var export = new ExportService();
        var localNow = new DateTime(2026, 12, 11, 9, 30, 0); // 1h elapsed

        ShiftForecastResult result = ShiftForecastService.Calculate([], localNow, tuning, export);

        Assert.False(result.IsWarmingUp);
        Assert.Equal(0, result.ActualTotal);
        Assert.Equal(0.0, result.CurrentRatePerHour, precision: 2);
        Assert.Equal(0, result.ProjectedEndTotal);
        Assert.Equal(ShiftForecastVolumeVerdict.BelowMin, result.VolumeVerdict);
        Assert.Equal(ShiftForecastNgVerdict.Pending, result.NgVerdict);
        Assert.Equal(2700.0 / 11.0, result.RequiredRateForMin, precision: 1);
        Assert.Equal(3500.0 / 11.0, result.RequiredRateForMax, precision: 1);
    }

    [Fact]
    public void Calculate_SteadyPace_ClassifiesBelowMinWithinBandAndMeetsMax()
    {
        var tuning = new TuningOptions();
        var export = new ExportService();
        var start = new DateTime(2026, 12, 11, 8, 30, 0);
        var localNow = new DateTime(2026, 12, 11, 12, 30, 0); // 4h elapsed, 8h left

        List<UnitRecord> slowUnits = GenerateUniformUnits(start, count: 800, ngCount: 8, TimeSpan.FromSeconds(15));
        ShiftForecastResult slow = ShiftForecastService.Calculate(slowUnits, localNow, tuning, export);
        Assert.False(slow.IsWarmingUp);
        Assert.Equal(200.0, slow.CurrentRatePerHour, precision: 2);
        Assert.Equal(2400, slow.ProjectedEndTotal);
        Assert.Equal(ShiftForecastVolumeVerdict.BelowMin, slow.VolumeVerdict);
        Assert.Equal(ShiftForecastNgVerdict.Normal, slow.NgVerdict);
        Assert.Equal(237.5, slow.RequiredRateForMin, precision: 2);
        Assert.Equal(337.5, slow.RequiredRateForMax, precision: 2);

        List<UnitRecord> bandUnits = GenerateUniformUnits(start, count: 1000, ngCount: 10, TimeSpan.FromSeconds(12));
        ShiftForecastResult inBand = ShiftForecastService.Calculate(bandUnits, localNow, tuning, export);
        Assert.Equal(3000, inBand.ProjectedEndTotal);
        Assert.Equal(ShiftForecastVolumeVerdict.WithinTargetBand, inBand.VolumeVerdict);
        Assert.Equal(212.5, inBand.RequiredRateForMin, precision: 2);
        Assert.Equal(312.5, inBand.RequiredRateForMax, precision: 2);

        List<UnitRecord> fastUnits = GenerateUniformUnits(start, count: 1200, ngCount: 12, TimeSpan.FromSeconds(10));
        ShiftForecastResult meetsMax = ShiftForecastService.Calculate(fastUnits, localNow, tuning, export);
        Assert.Equal(3600, meetsMax.ProjectedEndTotal);
        Assert.Equal(ShiftForecastVolumeVerdict.MeetsOrExceedsMax, meetsMax.VolumeVerdict);
        Assert.Equal(187.5, meetsMax.RequiredRateForMin, precision: 2);
        Assert.Equal(287.5, meetsMax.RequiredRateForMax, precision: 2);
    }

    [Fact]
    public void Calculate_Recent60MinNgSpike_AdjustsProjectedNgEarly_WithSmallSampleFallback()
    {
        var tuning = new TuningOptions();
        var export = new ExportService();
        var start = new DateTime(2026, 12, 11, 8, 30, 0);
        var localNow = new DateTime(2026, 12, 11, 12, 30, 0); // 4h elapsed

        // First 3h: 750 panels with 7 NG; last 60m [11:30..12:30]: 250 panels with 20 NG (8.0%)
        var units = new List<UnitRecord>();
        units.AddRange(GenerateUniformUnits(start, count: 750, ngCount: 7, TimeSpan.FromSeconds(14)));
        units.AddRange(GenerateUniformUnits(new DateTime(2026, 12, 11, 11, 30, 0), count: 250, ngCount: 20, TimeSpan.FromSeconds(14)));

        ShiftForecastResult spike = ShiftForecastService.Calculate(units, localNow, tuning, export);
        Assert.Equal(1000, spike.ActualTotal);
        Assert.Equal(27, spike.ActualNg);
        Assert.Equal(2.70, spike.CurrentNgRatePercent, precision: 2);
        Assert.Equal(250, spike.RecentSampleCount);
        Assert.Equal(8.00, spike.RecentNgRatePercent, precision: 2);
        Assert.Equal(3000, spike.ProjectedEndTotal);
        // (27 + 2000 * 0.08) / 3000 * 100 = 187 / 30 = 6.23%
        Assert.Equal(6.23, spike.ProjectedNgRatePercent, precision: 2);
        Assert.Equal(ShiftForecastNgVerdict.Critical, spike.NgVerdict);

        // Small recent sample (< 20 units in last 60m) must fall back to cumulative shift NG%
        var lowSampleUnits = new List<UnitRecord>();
        lowSampleUnits.AddRange(GenerateUniformUnits(start, count: 985, ngCount: 10, TimeSpan.FromSeconds(10)));
        lowSampleUnits.AddRange(GenerateUniformUnits(new DateTime(2026, 12, 11, 12, 10, 0), count: 15, ngCount: 3, TimeSpan.FromSeconds(60)));

        ShiftForecastResult fallback = ShiftForecastService.Calculate(lowSampleUnits, localNow, tuning, export);
        Assert.Equal(1000, fallback.ActualTotal);
        Assert.Equal(13, fallback.ActualNg);
        Assert.Equal(15, fallback.RecentSampleCount);
        Assert.Equal(1.30, fallback.CurrentNgRatePercent, precision: 2);
        Assert.Equal(1.30, fallback.ProjectedNgRatePercent, precision: 2);
        Assert.Equal(ShiftForecastNgVerdict.Normal, fallback.NgVerdict);
    }

    [Fact]
    public void Calculate_CrossMidnightNightShiftAndMultiDayUnits_IsolatesActiveShiftOnly()
    {
        var tuning = new TuningOptions();
        var export = new ExportService();
        var nightStart = new DateTime(2026, 12, 11, 20, 30, 0);
        var localNow = new DateTime(2026, 12, 12, 2, 30, 0); // 6h into night shift

        var units = new List<UnitRecord?>
        {
            null,
            CreateUnit("MMAPI120", null, "NO_TS"),
            CreateUnit("MMAPI120", new DateTime(2026, 12, 1, 10, 0, 0), "OLD_10D"),
            CreateUnit("MMAPI110", new DateTime(2026, 12, 11, 19, 0, 0), "PRIOR_DAY"),
            CreateUnit("MMAPI120", new DateTime(2026, 12, 12, 8, 30, 0), "NEXT_DAY")
        };
        // Uniform 2.0% NG (every 50th panel at 14.4s step -> 1,500 panels total / 250 in last 60m)
        for (int i = 0; i < 1500; i++)
        {
            string source = (i % 2 == 0) ? "MMAPI120" : "MMAPI110";
            string[] errors = (i % 50 == 25) ? ["XYLV"] : [];
            units.Add(CreateUnit(source, nightStart.AddMilliseconds(14_400 * i), $"NGH_{i:D4}", $"120A{(i % 10):D2}", errors));
        }

        ShiftForecastResult result = ShiftForecastService.Calculate(units!, localNow, tuning, export);

        Assert.Equal("NIGHT", result.ShiftName);
        Assert.Equal(nightStart, result.ShiftStart);
        Assert.Equal(6.0, result.ElapsedHours, precision: 2);
        Assert.Equal(6.0, result.RemainingHours, precision: 2);
        Assert.Equal(1500, result.ActualTotal);
        Assert.Equal(250.0, result.CurrentRatePerHour, precision: 2);
        Assert.Equal(3000, result.ProjectedEndTotal);
        Assert.Equal(ShiftForecastVolumeVerdict.WithinTargetBand, result.VolumeVerdict);
        Assert.Equal(2.00, result.ProjectedNgRatePercent, precision: 2);
        Assert.Equal(ShiftForecastNgVerdict.Warning, result.NgVerdict);
    }

    [Fact]
    public void Calculate_ShiftBoundaryStartAndEnd_HandlesZeroElapsedAndZeroRemainingSafely()
    {
        var tuning = new TuningOptions();
        var export = new ExportService();
        var start = new DateTime(2026, 12, 11, 8, 30, 0);
        var end = new DateTime(2026, 12, 11, 20, 29, 59, 999).AddTicks(9999);

        ShiftForecastResult atStart = ShiftForecastService.Calculate(
            [CreateUnit("MMAPI120", start)],
            start,
            tuning,
            export);
        Assert.True(atStart.IsWarmingUp);
        Assert.Equal(15, atStart.WarmupRemainingMinutes);
        Assert.Equal(0.0, atStart.CurrentRatePerHour, precision: 4);
        Assert.Equal(ShiftForecastVolumeVerdict.Pending, atStart.VolumeVerdict);
        Assert.Equal(ShiftForecastNgVerdict.Pending, atStart.NgVerdict);

        List<UnitRecord> shiftEndUnits = GenerateUniformUnits(start, count: 2800, ngCount: 56, TimeSpan.FromSeconds(15));
        ShiftForecastResult atEnd = ShiftForecastService.Calculate(shiftEndUnits, end, tuning, export);
        Assert.False(atEnd.IsWarmingUp);
        Assert.Equal(2800, atEnd.ProjectedEndTotal);
        Assert.Equal(ShiftForecastVolumeVerdict.WithinTargetBand, atEnd.VolumeVerdict);
        Assert.Equal(2.00, atEnd.ProjectedNgRatePercent, precision: 2);
        Assert.Equal(ShiftForecastNgVerdict.Warning, atEnd.NgVerdict);
        Assert.Equal(0.0, atEnd.RequiredRateForMax, precision: 2);
    }

    [Fact]
    public async Task MainViewModel_Forecast_RemainsAnchoredToLiveShiftUnderStageFilters_AndResetsOnClear()
    {
        var shiftStart = new DateTime(2026, 12, 11, 8, 30, 0);
        var localNow = new DateTime(2026, 12, 11, 12, 30, 0); // 4h into day shift
        var timeProvider = new MutableLocalTimeProvider(localNow);

        await WpfStaTestHelper.RunAsync(async () =>
        {
            using var vm = Track(new MainViewModel(
                appRootDir: CreateTempDir(),
                dialogService: new StubDialogService(),
                localizationService: new LocalizationService("en"),
                timeProvider: timeProvider,
                enableHistoryPersistence: false));
            vm.PersistUserStateOnClose = false;
            vm.UiDispatcherOverride = WpfStaTestHelper.Dispatcher;

            // Add prior-day historical units plus 1,000 units across both MMAPI120 + MMAPI110 in live shift (250/hr -> 3,000 projected)
            vm.DisplayState.AllUnits.Add(CreateUnit("MMAPI120", new DateTime(2026, 12, 10, 14, 0, 0), "OLD_1", "120A01"));
            vm.DisplayState.AllUnits.Add(CreateUnit("MMAPI110", new DateTime(2026, 12, 10, 15, 0, 0), "OLD_2", "110B01"));
            for (int i = 0; i < 1000; i++)
            {
                string source = (i % 2 == 0) ? "MMAPI120" : "MMAPI110";
                string[] errors = (i % 100 == 50) ? ["XYLV"] : [];
                vm.DisplayState.AllUnits.Add(CreateUnit(source, shiftStart.AddMilliseconds(14_400 * i), $"PNL_{i:D4}", $"120A{(i % 10):D2}", errors));
            }

            vm.ApplyFilter();
            await vm.ActiveFilterTask;

            string baselineOutput = vm.ForecastOutputValueText;
            string baselinePace = vm.ForecastActualPaceText;
            Assert.Contains("3,000", baselineOutput, StringComparison.Ordinal);
            Assert.Contains("1,000", baselinePace, StringComparison.Ordinal);

            // Filter UI aggressively (NG only + Only MMAPI120): upper KPI changes, Forecast strip stays anchored to live combined shift
            vm.SelectedSourceIndex = 1;
            vm.SelectedStatusIndex = 1;
            vm.SearchPmnt = "120A01";
            await vm.ActiveFilterTask;

            Assert.NotEqual("1,000", vm.TotalItemsText);
            Assert.Equal(baselineOutput, vm.ForecastOutputValueText);
            Assert.Equal(baselinePace, vm.ForecastActualPaceText);

            // Clearing DisplayState resets forecast cleanly to 0 units
            vm.DisplayState.Clear();
            Assert.Contains("0", vm.ForecastActualPaceText, StringComparison.Ordinal);
            Assert.Equal("#94A3B8", vm.ForecastNgColor);
        });
    }

    [Fact]
    public async Task MainViewModel_Forecast_LanguageSwitchReformatsAndIdlePollRefreshesAfter30s()
    {
        var shiftStart = new DateTime(2026, 12, 11, 8, 30, 0);
        var localNow = new DateTime(2026, 12, 11, 10, 30, 0); // 2h elapsed
        var timeProvider = new MutableLocalTimeProvider(localNow);

        await WpfStaTestHelper.RunAsync(async () =>
        {
            using var vm = Track(new MainViewModel(
                appRootDir: CreateTempDir(),
                dialogService: new StubDialogService(),
                localizationService: new LocalizationService("en"),
                timeProvider: timeProvider,
                enableHistoryPersistence: false));
            vm.PersistUserStateOnClose = false;
            vm.UiDispatcherOverride = WpfStaTestHelper.Dispatcher;

            vm.DisplayState.AllUnits.AddRange(GenerateUniformUnits(shiftStart, count: 600, ngCount: 6, TimeSpan.FromSeconds(12)));
            vm.ApplyFilter();
            await vm.ActiveFilterTask;

            string enBadge = vm.ForecastOutputBadgeText;
            Assert.Contains("3,600", vm.ForecastOutputValueText, StringComparison.Ordinal);

            vm.SetLanguageCommand.Execute("vi");
            string viBadge = vm.ForecastOutputBadgeText;
            Assert.NotEqual(enBadge, viBadge);

            vm.SetLanguageCommand.Execute("zh");
            string zhBadge = vm.ForecastOutputBadgeText;
            Assert.NotEqual(viBadge, zhBadge);
            Assert.NotEqual(enBadge, zhBadge);

            // Advance clock by 2 hours with zero new panels and trigger an idle poll -> rate must drop from 300/hr to 150/hr (~1,800 projected)
            timeProvider.SetLocalNow(localNow.AddHours(2));
            vm.CompleteRealtimePoll([
                new MachineTailReadResult(
                    new LogTailState { Source = "MMAPI120", Path = "unused.log", Initialized = true },
                    [],
                    0,
                    false)
            ]);

            Assert.Contains("1,800", vm.ForecastOutputValueText, StringComparison.Ordinal);
            Assert.Equal("#F87171", vm.ForecastOutputColor);
        });
    }

    [Fact]
    public void MainWindowXaml_ContainsForecastStripWithValidBindingsAndResources()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        string? repoRoot = null;
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "OTPSoftware.sln")))
            {
                repoRoot = dir.FullName;
                break;
            }
            dir = dir.Parent;
        }
        Assert.NotNull(repoRoot);

        string mainWindowPath = Path.Combine(repoRoot!, "src", "OTPSoftware.App", "MainWindow.xaml");
        var doc = XDocument.Load(mainWindowPath);
        XNamespace xNs = "http://schemas.microsoft.com/winfx/2006/xaml";
        XElement? forecastBorder = doc
            .Descendants()
            .FirstOrDefault(e => string.Equals(e.Attribute(xNs + "Name")?.Value, "bdrShiftForecast", StringComparison.Ordinal));

        Assert.NotNull(forecastBorder);
        string xamlSnippet = forecastBorder!.ToString();
        Assert.Contains("ForecastShiftSummaryText", xamlSnippet, StringComparison.Ordinal);
        Assert.Contains("ForecastActualPaceText", xamlSnippet, StringComparison.Ordinal);
        Assert.Contains("ForecastOutputValueText", xamlSnippet, StringComparison.Ordinal);
        Assert.Contains("ForecastOutputBadgeText", xamlSnippet, StringComparison.Ordinal);
        Assert.Contains("ForecastNgValueText", xamlSnippet, StringComparison.Ordinal);
        Assert.Contains("ForecastNgBadgeText", xamlSnippet, StringComparison.Ordinal);
        Assert.Contains("ForecastTooltipText", xamlSnippet, StringComparison.Ordinal);
        Assert.Contains("Forecast_StripLabel", xamlSnippet, StringComparison.Ordinal);
        Assert.Contains("Forecast_ActualLabel", xamlSnippet, StringComparison.Ordinal);
        Assert.Contains("Forecast_ProjectedOutputLabel", xamlSnippet, StringComparison.Ordinal);
        Assert.Contains("Forecast_ProjectedNgLabel", xamlSnippet, StringComparison.Ordinal);
        // Important #1: prevent horizontal right-edge clipping on 1020px minimum window width
        Assert.Contains("StretchDirection=\"DownOnly\"", xamlSnippet, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MainViewModel_Forecast_UpdatesWhenFilteredMachineExcludesIncomingRealtimeUnits()
    {
        // Reproduces Critical #1: Stage-1 filter ("Only MMAPI120") + incoming units on excluded MMAPI110
        var shiftStart = new DateTime(2026, 12, 11, 8, 30, 0);
        var localNow = new DateTime(2026, 12, 11, 10, 30, 0); // 2h elapsed
        var timeProvider = new MutableLocalTimeProvider(localNow);

        await WpfStaTestHelper.RunAsync(async () =>
        {
            using var vm = Track(new MainViewModel(
                appRootDir: CreateTempDir(),
                dialogService: new StubDialogService(),
                localizationService: new LocalizationService("en"),
                timeProvider: timeProvider,
                enableHistoryPersistence: false));
            vm.PersistUserStateOnClose = false;
            vm.UiDispatcherOverride = WpfStaTestHelper.Dispatcher;

            // Seed 300 MMAPI120 + 300 MMAPI110 units (600 total -> 3,600 projected)
            vm.DisplayState.AllUnits.AddRange(GenerateUniformUnits(shiftStart, count: 600, ngCount: 6, TimeSpan.FromSeconds(12)));

            // Apply Stage-1 filter: Only MMAPI120 (index 1)
            vm.SelectedSourceIndex = 1;
            await vm.ActiveFilterTask;
            Assert.Equal("300", vm.TotalItemsText);
            Assert.Contains("600 pcs", vm.ForecastActualPaceText, StringComparison.Ordinal);
            Assert.Contains("3,600", vm.ForecastOutputValueText, StringComparison.Ordinal);

            // Register MMAPI110 tail state cleanly via internal hook and deliver 300 new MMAPI110 units via realtime poll
            Assert.True(vm.MachineRows.Count >= 2);
            vm.MachineRows[1].LogPath = Path.Combine(CreateTempDir(), "OTP_1.log");
            LogTailState m110Tail = vm.EnsureTailStateForMachine(vm.MachineRows[1])!;

            var incomingM110 = new List<UnitRecord>(300);
            for (int i = 0; i < 300; i++)
            {
                incomingM110.Add(CreateUnit("MMAPI110", shiftStart.AddMinutes(90).AddSeconds(i), $"M110_NEW_{i:D3}", "110A01"));
            }

            vm.CompleteRealtimePoll([new MachineTailReadResult(m110Tail, incomingM110, 0, false)]);
            await vm.ActiveFilterTask;

            // Stage-1 KPI must stay at 300 (excluded M110), while Forecast must immediately jump from 600 to 900 (5,400 projected)
            Assert.Equal("300", vm.TotalItemsText);
            Assert.Contains("900 pcs", vm.ForecastActualPaceText, StringComparison.Ordinal);
            Assert.Contains("5,400", vm.ForecastOutputValueText, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task MainViewModel_Forecast_DoesNotOverflowNearShiftEndWithHighTargetMax()
    {
        // Reproduces Important #2: 1 second left in shift with high ShiftTargetMax = 1,000,000 caused unchecked (int) overflow
        var shiftStart = new DateTime(2026, 12, 11, 8, 30, 0);
        var localNow = new DateTime(2026, 12, 11, 20, 29, 59); // 1 second before 20:30 end
        var timeProvider = new MutableLocalTimeProvider(localNow);
        var highTargetTuning = new TuningOptions { ShiftTargetMin = 900_000, ShiftTargetMax = 1_000_000 };

        await WpfStaTestHelper.RunAsync(async () =>
        {
            using var vm = Track(new MainViewModel(
                appRootDir: CreateTempDir(),
                tuning: highTargetTuning,
                dialogService: new StubDialogService(),
                localizationService: new LocalizationService("en"),
                timeProvider: timeProvider,
                enableHistoryPersistence: false));
            vm.PersistUserStateOnClose = false;
            vm.UiDispatcherOverride = WpfStaTestHelper.Dispatcher;

            vm.DisplayState.AllUnits.AddRange(GenerateUniformUnits(shiftStart, count: 500, ngCount: 5, TimeSpan.FromMinutes(1)));
            vm.ApplyFilter();
            await vm.ActiveFilterTask;

            Assert.DoesNotContain("-2,147", vm.ForecastTooltipText, StringComparison.Ordinal);
            Assert.DoesNotContain("2,147,483,647", vm.ForecastTooltipText, StringComparison.Ordinal);
            Assert.Contains("3,598,200,000", vm.ForecastTooltipText, StringComparison.Ordinal);
            Assert.DoesNotContain("-2,147", vm.ForecastOutputValueText, StringComparison.Ordinal);
            Assert.Contains("Required Pace:", vm.ForecastTooltipText, StringComparison.Ordinal);
            Assert.DoesNotContain(": -", vm.ForecastTooltipText, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task MainViewModel_ClampsInjectedInvertedTuningForKpiAndReportsConsistentWithForecast()
    {
        // Reproduces Important #3: programmatic inverted TuningOptions (4000 / 2000) caused KPI Card 1 & Reports to use 2000 while Forecast used 4000
        var localNow = new DateTime(2026, 12, 11, 12, 30, 0);
        var timeProvider = new MutableLocalTimeProvider(localNow);
        var invertedTuning = new TuningOptions { ShiftTargetMin = 4_000, ShiftTargetMax = 2_000 };

        await WpfStaTestHelper.RunAsync(async () =>
        {
            using var vm = Track(new MainViewModel(
                appRootDir: CreateTempDir(),
                tuning: invertedTuning,
                dialogService: new StubDialogService(),
                localizationService: new LocalizationService("en"),
                timeProvider: timeProvider,
                enableHistoryPersistence: false));
            vm.PersistUserStateOnClose = false;
            vm.UiDispatcherOverride = WpfStaTestHelper.Dispatcher;

            Assert.Same(invertedTuning, vm.Tuning);
            Assert.Contains("0 / 4,000", vm.ShiftTargetText, StringComparison.Ordinal);

            vm.DisplayState.AllUnits.AddRange(GenerateUniformUnits(new DateTime(2026, 12, 11, 8, 30, 0), count: 800, ngCount: 8, TimeSpan.FromSeconds(15)));
            vm.ApplyFilter();
            await vm.ActiveFilterTask;

            Assert.Contains("800 / 4,000", vm.ShiftTargetText, StringComparison.Ordinal);
            Assert.Contains("4,000", vm.ForecastOutputBadgeText, StringComparison.Ordinal);
        });
    }
}
