using System.Globalization;
using System.IO;
using System.Windows;
using System.Xml.Linq;
using OTPSoftware.App.Interfaces;
using OTPSoftware.App.Services;
using OTPSoftware.App.ViewModels;
using OTPSoftware.Core.Display;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;
using OTPSoftware.Core.Services;
using Xunit;

namespace OTPSoftware.Tests;

public sealed class KpiAndHourlyTrendP1Tests : IDisposable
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
        string dir = Path.Combine(Path.GetTempPath(), "OTP_P1_T7_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    private T Track<T>(T disposable) where T : IDisposable
    {
        _disposables.Add(disposable);
        return disposable;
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

    private static UnitRecord CreateUnit(
        int index,
        string source,
        string pmnt,
        string panelName,
        DateTime timestamp,
        IReadOnlyList<string>? errors = null,
        UnloadRecordInfo? unloadInfo = null) => new()
        {
            Index = index,
            Source = source,
            Pmnt = pmnt,
            PanelName = panelName,
            PassCount = errors is { Count: > 0 } ? 0 : 1,
            TotalRuns = 1,
            Errors = errors ?? [],
            Timestamp = timestamp,
            UnloadInfo = unloadInfo
        };

    [Fact]
    public async Task GetUnitStatistics_Stage3Filters_PreserveConsistentStage2ScopeKpiAndAlarmCount()
    {
        var service = new StatisticsService();
        DateTime baseTime = new(2026, 11, 30, 9, 0, 0);
        var units = new List<UnitRecord>(100);

        for (int i = 0; i < 90; i++)
        {
            UnloadRecordInfo? unload = i < 2
                ? new UnloadRecordInfo { Machine = "M1", PanelName = $"PANEL_{i:D3}", AoiResult = "NG" }
                : null;
            units.Add(CreateUnit(
                index: i,
                source: "M1",
                pmnt: i % 2 == 0 ? "PMNT-1A" : "PMNT-1B",
                panelName: $"PANEL_{i:D3}",
                timestamp: baseTime.AddMinutes(i),
                errors: null,
                unloadInfo: unload));
        }

        for (int i = 90; i < 100; i++)
        {
            string pmnt = i >= 97
                ? "PMNT-1A"
                : i switch
                {
                    90 or 91 => "PMNT-2B",
                    92 or 93 => "PMNT-3B",
                    94 or 95 => "PMNT-4B",
                    _ => "PMNT-5B"
                };
            units.Add(CreateUnit(
                index: i,
                source: "M1",
                pmnt: pmnt,
                panelName: $"PANEL_{i:D3}",
                timestamp: baseTime.AddMinutes(i),
                errors: ["XYLV"]));
        }

        UnitFilterSpec[] stage3Filters =
        [
            new UnitFilterSpec { Status = UnitStatusFilter.OkOnly },
            new UnitFilterSpec { Status = UnitStatusFilter.NgOnly },
            new UnitFilterSpec { ApiFilter = ApiResultFilter.EscapeOtpOkApiNg }
        ];

        foreach (var filter in stage3Filters)
        {
            var stats = service.GetUnitStatistics(units, UnitStatusFilter.All, 3, filter);
            Assert.Equal(100, stats.TotalScope);
            Assert.Equal(90, stats.ScopeOkCount);
            Assert.Equal(10, stats.ScopeNgCount);
            Assert.Equal(10.0, stats.ScopeNgRate, precision: 2);
            Assert.Equal(10.0, stats.NgRate, precision: 2);
            Assert.Equal(10, stats.ScopeXylv);
            Assert.Equal(0, stats.ScopePowerOn);
            Assert.Equal(0, stats.ScopePowerOff);
            Assert.Equal(0, stats.ScopeFlicker);

            var alarm = Assert.Single(stats.AlarmPmnts);
            Assert.Equal("M1", alarm.Machine);
            Assert.Equal("PMNT-1A", alarm.Name);
            Assert.Equal(3, alarm.Streak);
            Assert.True(alarm.Count >= 3, $"Expected AlarmPmnts Count >= 3, got {alarm.Count}");
        }

        await WpfStaTestHelper.RunAsync(async () =>
        {
            using var vm = CreateMainViewModel(CreateTempDir());
            vm.DisplayState.AllUnits.AddRange(units);

            vm.SelectedStatusIndex = 2; // OkOnly
            await vm.ActiveFilterTask;
            AssertStage2KpiCards(vm);

            vm.SelectedStatusIndex = 1; // NgOnly
            await vm.ActiveFilterTask;
            AssertStage2KpiCards(vm);

            vm.SelectedStatusIndex = 0; // All
            await vm.ActiveFilterTask;
            vm.SelectedApiFilter = ApiResultFilter.EscapeOtpOkApiNg;
            await vm.ActiveFilterTask;
            AssertStage2KpiCards(vm);
        });
    }

    private static void AssertStage2KpiCards(MainViewModel vm)
    {
        Assert.Equal("100", vm.TotalItemsText);
        Assert.Equal("90", vm.OkItemsText);
        Assert.Equal("10", vm.NgItemsText);
        Assert.Equal("10.00%", vm.NgRateText);
        Assert.Equal("90.00%", vm.FpyRateText);
        Assert.Equal("10", vm.XylvCountText);
        Assert.Equal("100.0%", vm.XylvShareText);
        Assert.Equal("Target: 100 / 3,500 (2.9%)", vm.ShiftTargetText);
        Assert.Equal("Critical", vm.KpiAlertLevel);
    }

    [Fact]
    public async Task GetUnitStatistics_WithStreakSourceUnits_PreventsFalsePositiveStreakUnderPanelPattern()
    {
        var service = new StatisticsService();
        DateTime baseTime = new(2026, 11, 30, 10, 0, 0);

        var p1 = CreateUnit(0, "M1", "PMNT-1A", "ODD_1", baseTime.AddMinutes(1), ["XYLV"]);
        var p2 = CreateUnit(1, "M1", "PMNT-1A", "EVEN_2", baseTime.AddMinutes(2));
        var p3 = CreateUnit(2, "M1", "PMNT-1A", "ODD_3", baseTime.AddMinutes(3), ["XYLV"]);
        var p4 = CreateUnit(3, "M1", "PMNT-1A", "EVEN_4", baseTime.AddMinutes(4));
        var p5 = CreateUnit(4, "M1", "PMNT-1A", "ODD_5", baseTime.AddMinutes(5), ["XYLV"]);

        IReadOnlyList<UnitRecord> allUnits = [p1, p2, p3, p4, p5];
        IReadOnlyList<UnitRecord> scopeUnits = [p1, p3, p5];

        var stats = service.GetUnitStatistics(
            scopeUnits,
            UnitStatusFilter.All,
            consecutiveNgThreshold: 3,
            displayFilter: null,
            streakSourceUnits: allUnits);

        Assert.Equal(3, stats.TotalScope);
        Assert.Equal(3, stats.ScopeNgCount);
        Assert.Empty(stats.AlarmPmnts);

        // Also verify end-to-end MainViewModel SearchPanel keeps ScopeNgRate < 2% as Normal (no false 3-streak Critical alarm)
        var extendedAll = new List<UnitRecord>(205);
        for (int i = 0; i < 200; i++)
        {
            extendedAll.Add(CreateUnit(i, "M1", "PMNT-1B", $"ODD_OK_{i:D3}", baseTime.AddSeconds(i)));
        }
        extendedAll.Add(CreateUnit(200, "M1", "PMNT-1A", "ODD_1", baseTime.AddMinutes(10), ["XYLV"]));
        extendedAll.Add(CreateUnit(201, "M1", "PMNT-1A", "EVEN_2", baseTime.AddMinutes(11)));
        extendedAll.Add(CreateUnit(202, "M1", "PMNT-1A", "ODD_3", baseTime.AddMinutes(12), ["XYLV"]));
        extendedAll.Add(CreateUnit(203, "M1", "PMNT-1A", "EVEN_4", baseTime.AddMinutes(13)));
        extendedAll.Add(CreateUnit(204, "M1", "PMNT-1A", "ODD_5", baseTime.AddMinutes(14), ["XYLV"]));

        await WpfStaTestHelper.RunAsync(async () =>
        {
            using var vm = CreateMainViewModel(CreateTempDir());
            vm.DisplayState.AllUnits.AddRange(extendedAll);
            vm.SearchPanel = "ODD";
            vm.ApplyFilter();
            await vm.ActiveFilterTask;

            Assert.Equal("203", vm.TotalItemsText);
            Assert.Equal("3", vm.NgItemsText);
            Assert.Equal("Normal", vm.KpiAlertLevel);
        });
    }

    [Fact]
    public void GetUnitStatistics_OutOfOrderTimestampsAndUntrimmedKeys_ComputesExactStreakPerMachine()
    {
        var service = new StatisticsService();
        DateTime baseTime = new(2026, 11, 30, 11, 0, 0);

        // Chronological on M1/PMNT-1A: NG(t+1) -> NG(t+2) -> OK(t+3) -> NG(t+4) => streak 1 (no alarm)
        // Input order places OK first so unsorted order ends with 3 NGs (would false-alarm if unsorted).
        var m1Ok = CreateUnit(3, " M1 ", " PMNT-1A ", "P_M1_3", baseTime.AddMinutes(3));
        var m1Ng1 = CreateUnit(1, "M1", "PMNT-1A", "P_M1_1", baseTime.AddMinutes(1), ["XYLV"]);
        var m1Ng2 = CreateUnit(2, " M1", "PMNT-1A ", "P_M1_2", baseTime.AddMinutes(2), ["XYLV"]);
        var m1Ng4 = CreateUnit(4, "M1 ", " PMNT-1A", "P_M1_4", baseTime.AddMinutes(4), ["XYLV"]);

        // Chronological on M2/PMNT-1A: OK(t+0) -> NG(t+1) -> NG(t+2) -> NG(t+3) => streak 3 (alarm!)
        // Input order places OK in the middle so unsorted order ends with 2 NGs (would miss alarm if unsorted).
        var m2Ng3 = CreateUnit(13, "M2", "PMNT-1A", "P_M2_3", baseTime.AddMinutes(3), ["XYLV"]);
        var m2Ok0 = CreateUnit(10, " M2 ", " PMNT-1A ", "P_M2_0", baseTime);
        var m2Ng1 = CreateUnit(11, "M2 ", "PMNT-1A ", "P_M2_1", baseTime.AddMinutes(1), ["XYLV"]);
        var m2Ng2 = CreateUnit(12, " M2", " PMNT-1A", "P_M2_2", baseTime.AddMinutes(2), ["XYLV"]);

        IReadOnlyList<UnitRecord> units = [m1Ok, m2Ng3, m1Ng1, m2Ok0, m1Ng2, m2Ng1, m1Ng4, m2Ng2];

        var stats = service.GetUnitStatistics(units, UnitStatusFilter.All, consecutiveNgThreshold: 3);

        var alarm = Assert.Single(stats.AlarmPmnts);
        Assert.Equal("M2", alarm.Machine);
        Assert.Equal("PMNT-1A", alarm.Name);
        Assert.Equal(3, alarm.Streak);
        Assert.Equal(3, alarm.Count);
    }

    [Fact]
    public void GetHourlyTrendData_ShiftAlignedAt30Minutes_NoHalfHourEdgeBucketsAndNoCrossShiftMixing()
    {
        var service = new StatisticsService();

        // 1. Day shift 08:30-20:30
        IReadOnlyList<UnitRecord> dayUnits =
        [
            CreateUnit(0, "M1", "PMNT-1A", "D1", new DateTime(2026, 11, 30, 8, 40, 0)),
            CreateUnit(1, "M1", "PMNT-1A", "D2", new DateTime(2026, 11, 30, 9, 20, 0), ["XYLV"]),
            CreateUnit(2, "M1", "PMNT-1A", "D3", new DateTime(2026, 11, 30, 9, 35, 0)),
            CreateUnit(3, "M1", "PMNT-1A", "D4", new DateTime(2026, 11, 30, 20, 25, 0))
        ];

        var dayTrend = service.GetHourlyTrendData(dayUnits, 8, 30, 20, 30, PmntGroupFilter.All);
        Assert.Equal("DAY SHIFT", dayTrend.ShiftLabel);
        Assert.Equal(3, dayTrend.Buckets.Count);
        Assert.Equal("08:30", dayTrend.Buckets[0].HourLabel);
        Assert.Equal(2, dayTrend.Buckets[0].TotalCount);
        Assert.Equal("09:30", dayTrend.Buckets[1].HourLabel);
        Assert.Equal(1, dayTrend.Buckets[1].TotalCount);
        Assert.Equal("19:30", dayTrend.Buckets[2].HourLabel);
        Assert.Equal(1, dayTrend.Buckets[2].TotalCount);

        // 2. Night shift 20:30 day D to 08:20 day D+1 (single shift crossing midnight => compact HH:mm)
        IReadOnlyList<UnitRecord> nightUnits =
        [
            CreateUnit(0, "M1", "PMNT-1A", "N1", new DateTime(2026, 11, 30, 20, 35, 0)),
            CreateUnit(1, "M1", "PMNT-1A", "N2", new DateTime(2026, 11, 30, 23, 45, 0)),
            CreateUnit(2, "M1", "PMNT-1A", "N3", new DateTime(2026, 12, 1, 0, 15, 0)),
            CreateUnit(3, "M1", "PMNT-1A", "N4", new DateTime(2026, 12, 1, 0, 35, 0)),
            CreateUnit(4, "M1", "PMNT-1A", "N5", new DateTime(2026, 12, 1, 8, 20, 0), ["XYLV"])
        ];

        var nightTrend = service.GetHourlyTrendData(nightUnits, 8, 30, 20, 30, PmntGroupFilter.All);
        Assert.Equal("NIGHT SHIFT", nightTrend.ShiftLabel);
        Assert.Equal(4, nightTrend.Buckets.Count);
        Assert.Equal(["20:30", "23:30", "00:30", "07:30"], nightTrend.Buckets.Select(b => b.HourLabel).ToArray());
        Assert.Equal(2, nightTrend.Buckets[1].TotalCount);

        // 3. Multi-shift crossing 08:30 boundary (08:20 night vs 08:40 day)
        IReadOnlyList<UnitRecord> crossShiftUnits =
        [
            CreateUnit(0, "M1", "PMNT-1A", "C1", new DateTime(2026, 12, 1, 8, 20, 0)),
            CreateUnit(1, "M1", "PMNT-1A", "C2", new DateTime(2026, 12, 1, 8, 40, 0))
        ];

        var crossTrend = service.GetHourlyTrendData(crossShiftUnits, 8, 30, 20, 30, PmntGroupFilter.All);
        Assert.NotEqual("DAY SHIFT", crossTrend.ShiftLabel);
        Assert.NotEqual("NIGHT SHIFT", crossTrend.ShiftLabel);
        Assert.False(string.IsNullOrWhiteSpace(crossTrend.ShiftLabel));
        Assert.Equal(2, crossTrend.Buckets.Count);
        Assert.Equal("12-01 07:30", crossTrend.Buckets[0].HourLabel);
        Assert.Equal("12-01 08:30", crossTrend.Buckets[1].HourLabel);

        // 4. Group filter PmntGroupFilter.A excludes PMNT-1B
        IReadOnlyList<UnitRecord> mixedGroupUnits =
        [
            CreateUnit(0, "M1", "PMNT-1A", "G1", new DateTime(2026, 11, 30, 9, 0, 0)),
            CreateUnit(1, "M1", "PMNT-1B", "G2", new DateTime(2026, 11, 30, 9, 10, 0), ["XYLV"])
        ];

        var groupATrend = service.GetHourlyTrendData(mixedGroupUnits, 8, 30, 20, 30, PmntGroupFilter.A);
        Assert.Equal(1, groupATrend.TotalUnits);
        Assert.Equal(0, groupATrend.TotalNg);
        Assert.Single(groupATrend.Buckets);
    }

    [Fact]
    public void ChartViewModel_HourlyMode_ExposesCorrectToolbarAndLegendVisibilityProperties()
    {
        var chart = new ChartViewModel(
            new StatisticsService(),
            new LocalizationService("en"))
        {
            ShiftBoundariesProvider = () => (new TimeSpan(8, 30, 0), new TimeSpan(20, 30, 0))
        };

        var notified = new HashSet<string>(StringComparer.Ordinal);
        chart.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not null)
            {
                notified.Add(e.PropertyName);
            }
        };

        // Default: CumulativeTimeline
        Assert.False(chart.IsHourlyMode);
        Assert.False(chart.IsSpcMode);
        Assert.True(chart.SupportsDefectTypeFilter);
        Assert.True(chart.ShowsPmntLegend);

        // DefectPareto
        chart.DisplayMode = ChartDisplayMode.DefectPareto;
        Assert.False(chart.IsHourlyMode);
        Assert.False(chart.IsSpcMode);
        Assert.True(chart.SupportsDefectTypeFilter);
        Assert.True(chart.ShowsPmntLegend);

        // HourlyTrend
        notified.Clear();
        chart.DisplayMode = ChartDisplayMode.HourlyTrend;
        Assert.True(chart.IsHourlyMode);
        Assert.False(chart.IsSpcMode);
        Assert.False(chart.SupportsDefectTypeFilter);
        Assert.False(chart.ShowsPmntLegend);
        Assert.Contains(nameof(ChartViewModel.IsHourlyMode), notified);
        Assert.Contains(nameof(ChartViewModel.SupportsDefectTypeFilter), notified);
        Assert.Contains(nameof(ChartViewModel.ShowsPmntLegend), notified);

        // BuildRenderSnapshot applies GroupFilter in HourlyTrend mode
        IReadOnlyList<UnitRecord> scopeUnits =
        [
            CreateUnit(0, "M1", "PMNT-1A", "U1", new DateTime(2026, 11, 30, 9, 10, 0)),
            CreateUnit(1, "M1", "PMNT-1B", "U2", new DateTime(2026, 11, 30, 9, 20, 0), ["XYLV"])
        ];
        chart.GroupFilter = PmntGroupFilter.A;
        var snapshot = chart.BuildRenderSnapshot(scopeUnits);
        Assert.NotNull(snapshot.HourlyData);
        Assert.Equal(1, snapshot.HourlyData!.TotalUnits);
        Assert.Equal(0, snapshot.HourlyData.TotalNg);
        Assert.Equal("08:30", Assert.Single(snapshot.HourlyData.Buckets).HourLabel);

        // SpcHistogram
        chart.DisplayMode = ChartDisplayMode.SpcHistogram;
        Assert.False(chart.IsHourlyMode);
        Assert.True(chart.IsSpcMode);
        Assert.False(chart.SupportsDefectTypeFilter);
        Assert.False(chart.ShowsPmntLegend);
    }

    [Fact]
    public void LocalizationDictionaries_EnViZh_Stay100PercentKeySynced()
    {
        string langDir = ResolveLanguagesDirectory();
        var enKeys = ReadDictionaryKeys(Path.Combine(langDir, "Strings.en.xaml"));
        var viKeys = ReadDictionaryKeys(Path.Combine(langDir, "Strings.vi.xaml"));
        var zhKeys = ReadDictionaryKeys(Path.Combine(langDir, "Strings.zh.xaml"));

        string[] requiredHourlyKeys =
        [
            "Chart_HourlyLegendOk",
            "Chart_HourlyLegendNg",
            "Chart_HourlyLegendNgRate",
            "Chart_HourlyNoDataRange"
        ];

        foreach (string key in requiredHourlyKeys)
        {
            Assert.Contains(key, enKeys.Keys);
            Assert.Contains(key, viKeys.Keys);
            Assert.Contains(key, zhKeys.Keys);
            Assert.False(string.IsNullOrWhiteSpace(enKeys[key]));
            Assert.False(string.IsNullOrWhiteSpace(viKeys[key]));
            Assert.False(string.IsNullOrWhiteSpace(zhKeys[key]));
        }

        Assert.Equal(enKeys.Keys.OrderBy(k => k, StringComparer.Ordinal), viKeys.Keys.OrderBy(k => k, StringComparer.Ordinal));
        Assert.Equal(enKeys.Keys.OrderBy(k => k, StringComparer.Ordinal), zhKeys.Keys.OrderBy(k => k, StringComparer.Ordinal));

        foreach (string lang in new[] { "en", "vi", "zh" })
        {
            var svc = new LocalizationService(lang);
            foreach (string key in requiredHourlyKeys)
            {
                string resolved = svc.Get(key);
                Assert.False(string.IsNullOrWhiteSpace(resolved));
                Assert.NotEqual(key, resolved);
            }
        }
    }

    private static string ResolveLanguagesDirectory()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string candidate = Path.Combine(dir.FullName, "src", "OTPSoftware.App", "Resources", "Languages");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate src/OTPSoftware.App/Resources/Languages directory.");
    }

    private static Dictionary<string, string> ReadDictionaryKeys(string xamlPath)
    {
        XNamespace xNs = "http://schemas.microsoft.com/winfx/2006/xaml";
        var doc = XDocument.Load(xamlPath);
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var el in doc.Root?.Elements() ?? [])
        {
            string? key = el.Attribute(xNs + "Key")?.Value;
            if (!string.IsNullOrEmpty(key))
            {
                Assert.False(map.ContainsKey(key), $"Duplicate key '{key}' in {Path.GetFileName(xamlPath)}");
                map[key] = el.Value;
            }
        }
        return map;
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

    [Fact]
    public void StatisticsService_CrossMachineTimestampInterleaving_DoesNotTriggerFullDatasetSort()
    {
        var service = new StatisticsService();
        DateTime baseTime = new(2026, 12, 1, 10, 0, 0);

        // Interleaved timestamps across M1 and M2 (globally non-monotonic, but each fixture is chronological).
        IReadOnlyList<UnitRecord> units =
        [
            CreateUnit(0, "M1", "PMNT-1A", "P1", baseTime.AddSeconds(10), ["XYLV"]),
            CreateUnit(1, "M2", "PMNT-1A", "P2", baseTime.AddSeconds(2), ["XYLV"]),
            CreateUnit(2, "M1", "PMNT-1A", "P3", baseTime.AddSeconds(12), ["XYLV"]),
            CreateUnit(3, "M2", "PMNT-1A", "P4", baseTime.AddSeconds(4), ["XYLV"]),
            CreateUnit(4, "M1", "PMNT-1A", "P5", baseTime.AddSeconds(14), ["XYLV"]),
            CreateUnit(5, "M2", "PMNT-1A", "P6", baseTime.AddSeconds(6), ["XYLV"])
        ];

        var stats = service.ComputeUnitStatistics(
            units,
            UnitStatusFilter.All,
            consecutiveNgThreshold: 3,
            displayFilter: null,
            streakSourceUnits: null,
            out int resortedUnitsCount);

        Assert.Equal(0, resortedUnitsCount);
        Assert.Equal(2, stats.AlarmPmnts.Count);
    }

    [Fact]
    public async Task MainViewModel_SearchPanelWithOver2000AllUnits_OffloadsMetricsToThreadPool()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            var innerStats = new StatisticsService();
            var spyStats = new ThreadRecordingStatisticsService(innerStats, WpfStaTestHelper.Dispatcher);
            using var vm = new MainViewModel(
                appRootDir: CreateTempDir(),
                statisticsService: spyStats,
                dialogService: new StubDialogService(),
                localizationService: new LocalizationService("en"),
                enableHistoryPersistence: false);
            vm.PersistUserStateOnClose = false;
            vm.UiDispatcherOverride = WpfStaTestHelper.Dispatcher;

            DateTime baseTime = new(2026, 12, 1, 10, 0, 0);
            var units = new List<UnitRecord>(2500);
            for (int i = 0; i < 2497; i++)
            {
                units.Add(CreateUnit(i, "M1", i % 2 == 0 ? "PMNT-1B" : "PMNT-1A", $"OK_{i:D4}", baseTime.AddSeconds(i)));
            }
            units.Add(CreateUnit(2497, "M1", "PMNT-1A", "TARGET_NG_1", baseTime.AddSeconds(2497), ["XYLV"]));
            units.Add(CreateUnit(2498, "M1", "PMNT-1A", "TARGET_NG_2", baseTime.AddSeconds(2498), ["XYLV"]));
            units.Add(CreateUnit(2499, "M1", "PMNT-1A", "TARGET_NG_3", baseTime.AddSeconds(2499), ["XYLV"]));

            vm.DisplayState.AllUnits.AddRange(units);
            spyStats.Reset();

            vm.SearchPanel = "TARGET_NG";
            vm.ApplyFilter();
            await vm.ActiveFilterTask;

            // Give any offloaded metrics task time to finish and dispatch back.
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (spyStats.CallCount == 0 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(15);
            }
            await Task.Delay(50);

            Assert.True(spyStats.CallCount >= 1);
            Assert.False(spyStats.LastCalledOnUiThread, "SearchPanel metrics computation should offload off the UI STA thread.");
        });
    }

    [Fact]
    public async Task ApplyFilter_IncrementalNoChange_DoesNotCancelInFlightMetricsComputation()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            var innerStats = new StatisticsService();
            var secondCallEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseSecondCall = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var metricsApplied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var gatedStats = new ThreadRecordingStatisticsService(
                innerStats,
                WpfStaTestHelper.Dispatcher,
                onGetUnitStatistics: callIdx =>
                {
                    if (callIdx == 2)
                    {
                        secondCallEntered.TrySetResult();
                        releaseSecondCall.Task.Wait(TimeSpan.FromSeconds(5));
                    }
                });

            using var vm = new MainViewModel(
                appRootDir: CreateTempDir(),
                statisticsService: gatedStats,
                dialogService: new StubDialogService(),
                localizationService: new LocalizationService("en"),
                enableHistoryPersistence: false);
            vm.PersistUserStateOnClose = false;
            vm.UiDispatcherOverride = WpfStaTestHelper.Dispatcher;

            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(MainViewModel.TotalItemsText) &&
                    vm.TotalItemsText == "2,500")
                {
                    metricsApplied.TrySetResult();
                }
            };

            DateTime baseTime = DateTime.Today.AddHours(9);
            var units = new List<UnitRecord>(6000);
            for (int i = 0; i < 2500; i++)
            {
                units.Add(CreateUnit(i, "M1", "PMNT-1A", $"A_{i:D4}", baseTime.AddSeconds(i)));
            }
            for (int i = 2500; i < 6000; i++)
            {
                units.Add(CreateUnit(i, "M1", "PMNT-1B", $"B_{i:D4}", baseTime.AddSeconds(i)));
            }

            vm.DisplayState.AllUnits.AddRange(units);
            gatedStats.Reset();
            vm.ApplyFilter();
            await vm.ActiveFilterTask;
            Assert.Equal(6000, vm.DisplayState.ScopeUnits.Count);
            var baselineDeadline = DateTime.UtcNow.AddSeconds(5);
            while (vm.TotalItemsText != "6,000" && DateTime.UtcNow < baselineDeadline)
            {
                await Task.Delay(10);
            }
            Assert.True(gatedStats.CallCount >= 1, $"Expected CallCount >= 1, actual: {gatedStats.CallCount}, ScopeUnits: {vm.DisplayState.ScopeUnits.Count}, TotalItemsText: {vm.TotalItemsText}");
            Assert.Equal("6,000", vm.TotalItemsText);

            // Call #1 populated 6,000; now switch to SearchPanel = "A_" (2,500 items > 2,000 -> async metrics call #2).
            vm.SearchPanel = "A_";
            vm.ApplyFilter();
            await vm.ActiveFilterTask;
            await secondCallEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Simulate incremental poll adding 1 unit outside SearchPanel ("A_") BaseScope while call #2 is still in flight.
            vm.DisplayState.AllUnits.Add(CreateUnit(6000, "M1", "PMNT-1B", "Z_OUT_OF_SCOPE", baseTime.AddSeconds(6000)));
            vm.ApplyFilter();
            await vm.ActiveFilterTask;

            releaseSecondCall.TrySetResult();

            await metricsApplied.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal("2,500", vm.TotalItemsText);
        });
    }

    private sealed class ThreadRecordingStatisticsService(
        IStatisticsService inner,
        System.Windows.Threading.Dispatcher uiDispatcher,
        Action<int>? onGetUnitStatistics = null) : IStatisticsService
    {
        public int CallCount { get; private set; }
        public bool LastCalledOnUiThread { get; private set; }

        public void Reset()
        {
            CallCount = 0;
            LastCalledOnUiThread = false;
        }

        public UnitStatisticsResult GetUnitStatistics(
            IReadOnlyList<UnitRecord> units,
            UnitStatusFilter filterStatus = UnitStatusFilter.All,
            int consecutiveNgThreshold = 3) =>
            GetUnitStatistics(units, filterStatus, consecutiveNgThreshold, null, null);

        public UnitStatisticsResult GetUnitStatistics(
            IReadOnlyList<UnitRecord> units,
            UnitStatusFilter filterStatus,
            int consecutiveNgThreshold,
            UnitFilterSpec? displayFilter) =>
            GetUnitStatistics(units, filterStatus, consecutiveNgThreshold, displayFilter, null);

        public UnitStatisticsResult GetUnitStatistics(
            IReadOnlyList<UnitRecord> units,
            UnitStatusFilter filterStatus,
            int consecutiveNgThreshold,
            UnitFilterSpec? displayFilter,
            IReadOnlyList<UnitRecord>? streakSourceUnits)
        {
            int count = ++CallCount;
            LastCalledOnUiThread = uiDispatcher.CheckAccess();
            onGetUnitStatistics?.Invoke(count);
            return inner.GetUnitStatistics(units, filterStatus, consecutiveNgThreshold, displayFilter, streakSourceUnits);
        }

        public ErrorChartData GetErrorChartData(IReadOnlyList<UnitRecord> units, PmntGroupFilter groupFilter = PmntGroupFilter.All, DefectFilterType defectFilter = DefectFilterType.All) =>
            inner.GetErrorChartData(units, groupFilter, defectFilter);

        public ParetoChartData GetParetoChartData(IReadOnlyList<UnitRecord> units, PmntGroupFilter groupFilter = PmntGroupFilter.All, DefectFilterType defectFilter = DefectFilterType.All, int topN = 10) =>
            inner.GetParetoChartData(units, groupFilter, defectFilter, topN);

        public HourlyTrendData GetHourlyTrendData(IReadOnlyList<UnitRecord> units, int dayShiftStartHour, int nightShiftStartHour) =>
            inner.GetHourlyTrendData(units, dayShiftStartHour, nightShiftStartHour);

        public HourlyTrendData GetHourlyTrendData(IReadOnlyList<UnitRecord> units, int dayShiftStartHour, int dayShiftStartMinute, int nightShiftStartHour, int nightShiftStartMinute, PmntGroupFilter groupFilter) =>
            inner.GetHourlyTrendData(units, dayShiftStartHour, dayShiftStartMinute, nightShiftStartHour, nightShiftStartMinute, groupFilter);

        public SpcMetrics ComputeSpcMetrics(ReadOnlySpan<double> values, double? lsl = null, double? usl = null, bool useSampleStdDev = true) =>
            inner.ComputeSpcMetrics(values, lsl, usl, useSampleStdDev);

        public double[] ExtractMesParameterValues(IReadOnlyList<MesPanelDetailRecord> mesRecords, string parameterName) =>
            inner.ExtractMesParameterValues(mesRecords, parameterName);

        public double[] ExtractMesParameterValues(IReadOnlyList<string> otpDefectValues, string parameterName) =>
            inner.ExtractMesParameterValues(otpDefectValues, parameterName);

        public SpcHistogramData GetSpcHistogramData(ReadOnlySpan<double> values, string parameterName = "White_Lv", double? lsl = null, double? usl = null, int binCount = 0) =>
            inner.GetSpcHistogramData(values, parameterName, lsl, usl, binCount);

        public SpcHistogramData GetSpcHistogramData(IReadOnlyList<double> values, string parameterName = "White_Lv", double? lsl = null, double? usl = null, int binCount = 0) =>
            inner.GetSpcHistogramData(values, parameterName, lsl, usl, binCount);

        public SpcHistogramData GetSpcHistogramData(IReadOnlyList<MesPanelDetailRecord> mesRecords, string parameterName = "White_Lv", double? lsl = null, double? usl = null, int binCount = 0) =>
            inner.GetSpcHistogramData(mesRecords, parameterName, lsl, usl, binCount);

        public SpcHistogramData GetSpcHistogramData(IReadOnlyList<UnitRecord> units, string parameterName = "White_Lv", IReadOnlyList<MesPanelDetailRecord>? mesRecords = null, double? lsl = null, double? usl = null, int binCount = 0) =>
            inner.GetSpcHistogramData(units, parameterName, mesRecords, lsl, usl, binCount);
    }
}
