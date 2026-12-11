using System.IO;
using System.Text;
using System.Text.Json;
using OTPSoftware.App.Interfaces;
using OTPSoftware.App.Services;
using OTPSoftware.App.ViewModels;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;
using OTPSoftware.Core.Services;
using Xunit;

namespace OTPSoftware.Tests;

public sealed class ShiftReportServiceTests : IDisposable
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
        string dir = Path.Combine(Path.GetTempPath(), "OTP_ReportTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    private T Track<T>(T disposable) where T : IDisposable
    {
        _disposables.Add(disposable);
        return disposable;
    }

    private static UnitRecord CreateUnit(
        string source,
        string pmnt,
        string panelName,
        DateTime timestamp,
        string bluName = "BLU_1",
        IReadOnlyList<string>? errors = null,
        UnloadRecordInfo? unload = null) =>
        new()
        {
            Source = source,
            Pmnt = pmnt,
            PanelName = panelName,
            BluName = bluName,
            Timestamp = timestamp,
            Errors = errors ?? [],
            UnloadInfo = unload
        };

    private static ShiftReportService CreateReportService(IReadOnlyDictionary<string, MesParameterSpec>? specs = null)
    {
        var stats = new StatisticsService(specs ?? new Dictionary<string, MesParameterSpec>());
        var export = new ExportService();
        return new ShiftReportService(stats, export);
    }

    [Fact]
    public void BuildReportSummary_ComputesAccurateKpiMachinesParetoHourlyHeatmapAndSpc_StrictlyWithinWindow()
    {
        var specs = new Dictionary<string, MesParameterSpec>(StringComparer.OrdinalIgnoreCase)
        {
            ["White_Lv"] = new MesParameterSpec(Min: 300.0, Max: 500.0, SpecDisplay: "300~500")
        };
        var service = CreateReportService(specs);

        var windowStart = new DateTime(2026, 12, 11, 8, 30, 0);
        var windowEnd = new DateTime(2026, 12, 11, 20, 29, 59, 999).AddTicks(9999);

        var unloadHotspot = new UnloadRecordInfo
        {
            Machine = "MMAPI120",
            PanelName = "PNL_NG_1",
            AoiResult = "NG",
            AoiDefectCode = "PARTICLE",
            AoiDefects =
            [
                new AoiDefectPoint
                {
                    NormX = 0.25f,
                    NormY = 0.50f,
                    DefectCode = "PARTICLE",
                    CameraName = "CAM1"
                }
            ]
        };

        UnitRecord[] units =
        [
            // Outside window (should be strictly excluded)
            CreateUnit("MMAPI120", "120A01", "PNL_BEFORE", new DateTime(2026, 12, 11, 8, 29, 59)),
            CreateUnit("MMAPI110", "110B01", "PNL_AFTER", new DateTime(2026, 12, 11, 20, 30, 0)),

            // Inside window: MMAPI120 (2 OK, 2 NG)
            CreateUnit("MMAPI120", "120A01", "PNL_OK_1", new DateTime(2026, 12, 11, 9, 10, 0)),
            CreateUnit("MMAPI120", "120A02", "PNL_OK_2", new DateTime(2026, 12, 11, 9, 20, 0)),
            CreateUnit("MMAPI120", "120A01", "PNL_NG_1", new DateTime(2026, 12, 11, 10, 5, 0), errors: ["XYLV"], unload: unloadHotspot),
            CreateUnit("MMAPI120", "120A01", "PNL_NG_2", new DateTime(2026, 12, 11, 10, 10, 0), errors: ["POWERON"]),

            // Inside window: MMAPI110 (1 OK, 1 NG)
            CreateUnit("MMAPI110", "110B02", "PNL_OK_3", new DateTime(2026, 12, 11, 14, 0, 0)),
            CreateUnit("MMAPI110", "110B02", "PNL_NG_3", new DateTime(2026, 12, 11, 14, 15, 0), errors: ["FLICKER"])
        ];

        MesPanelDetailRecord[] mesRecords =
        [
            new()
            {
                Machine = "MMAPI120",
                PanelName = "PNL_OK_1",
                Parameters = [new MesParameterRow(1, "White", "White_Lv", "400", "300~500", "OK", MesEvaluationStatus.Ok)]
            },
            new()
            {
                Machine = "MMAPI120",
                PanelName = "PNL_OK_2",
                Parameters = [new MesParameterRow(1, "White", "White_Lv", "420", "300~500", "OK", MesEvaluationStatus.Ok)]
            },
            new()
            {
                Machine = "MMAPI120",
                PanelName = "PNL_NG_1",
                Parameters = [new MesParameterRow(1, "White", "White_Lv", "380", "300~500", "OK", MesEvaluationStatus.Ok)]
            }
        ];

        var summary = service.BuildReportSummary(new ShiftReportRequest
        {
            PeriodKind = ReportPeriodKind.Shift,
            Title = "Day Shift Report 2026-12-11",
            ReportKey = "20261211_DAY",
            ShiftName = "DAY",
            ProductionDate = "2026-12-11",
            WindowStart = windowStart,
            WindowEnd = windowEnd,
            GeneratedAtLocal = new DateTime(2026, 12, 11, 20, 31, 0),
            Units = units,
            MesRecords = mesRecords,
            ShiftTarget = 1000,
            ConsecutiveNgThreshold = 2,
            SpcParameters = ["White_Lv"]
        });

        Assert.Equal("20261211_DAY", summary.ReportKey);
        Assert.Equal(6, summary.Kpi.TotalScope);
        Assert.Equal(3, summary.Kpi.ScopeOkCount);
        Assert.Equal(3, summary.Kpi.ScopeNgCount);
        Assert.Equal(50.0, summary.FpyPercent, precision: 2);
        Assert.Equal(1, summary.Kpi.ScopeXylv);
        Assert.Equal(1, summary.Kpi.ScopePowerOn);
        Assert.Equal(1, summary.Kpi.ScopeFlicker);

        Assert.Equal(2, summary.Machines.Count);
        var m120 = Assert.Single(summary.Machines, m => m.Machine == "MMAPI120");
        Assert.Equal(4, m120.TotalUnits);
        Assert.Equal(2, m120.OkCount);
        Assert.Equal(2, m120.NgCount);
        Assert.Equal(50.0, m120.FpyPercent, precision: 2);

        Assert.True(summary.Pareto.Items.Count >= 2);
        Assert.Equal("120A01", summary.Pareto.Items[0].Label);
        Assert.Equal(2, summary.Pareto.Items[0].Count);

        Assert.Equal(3, summary.HourlyTrend.Buckets.Count);
        Assert.Equal(6, summary.HourlyTrend.TotalUnits);
        Assert.Equal(1, summary.AoiHeatmap.PlottedPanels);
        Assert.Equal(1, summary.AoiHeatmap.TotalPlottedDefects);

        var whiteSpc = Assert.Single(summary.SpcSummaries, s => s.ParameterName == "White_Lv");
        Assert.Equal(3, whiteSpc.TotalCount);
        Assert.NotNull(whiteSpc.Cpk);
        Assert.Equal(3, summary.TotalNgUnitsInPeriod);
        Assert.Equal(3, summary.NgUnitsSample.Count);
    }

    [Fact]
    public void BuildHtmlReport_EncodesUntrustedContentAndIncludesPrintToPdfStylesAndInlineSvgs()
    {
        var service = CreateReportService();
        var windowStart = new DateTime(2026, 12, 11, 8, 30, 0);
        var windowEnd = new DateTime(2026, 12, 11, 20, 29, 59);

        var units = new[]
        {
            CreateUnit(
                source: "MMAPI120",
                pmnt: "120A01\"><script>alert(1)</script>",
                panelName: "<img src=x onerror=alert(2)>",
                timestamp: new DateTime(2026, 12, 11, 10, 15, 0),
                bluName: "=CMD|'/C calc'!A0",
                errors: ["<b>Xylv_NG</b>"],
                unload: new UnloadRecordInfo
                {
                    Machine = "MMAPI120",
                    PanelName = "<img src=x onerror=alert(2)>",
                    AoiDefects = [new AoiDefectPoint { NormX = 0.5f, NormY = 0.5f, DefectCode = "SCRATCH" }]
                })
        };

        var summary = service.BuildReportSummary(new ShiftReportRequest
        {
            PeriodKind = ReportPeriodKind.Shift,
            Title = "Report <script>evil()</script>",
            ReportKey = "20261211_DAY",
            ShiftName = "DAY",
            ProductionDate = "2026-12-11",
            WindowStart = windowStart,
            WindowEnd = windowEnd,
            GeneratedAtLocal = new DateTime(2026, 12, 11, 20, 30, 5),
            Units = units
        });

        string html = service.BuildHtmlReport(summary, "vi");

        Assert.Contains("<!DOCTYPE html>", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("@media print", html, StringComparison.Ordinal);
        Assert.Contains("window.print()", html, StringComparison.Ordinal);
        Assert.Contains("<svg", html, StringComparison.OrdinalIgnoreCase);

        Assert.DoesNotContain("<script>alert(1)</script>", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<script>evil()</script>", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<img src=x onerror=alert(2)>", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", html, StringComparison.Ordinal);
        Assert.Contains("&lt;script&gt;evil()&lt;/script&gt;", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SaveReportAsync_WritesAtomicallyWithUtf8BomAndOwaspFormulaEscapedCsv()
    {
        var service = CreateReportService();
        string tempDir = CreateTempDir();
        var windowStart = new DateTime(2026, 12, 11, 8, 30, 0);
        var windowEnd = new DateTime(2026, 12, 11, 20, 29, 59);

        var summary = service.BuildReportSummary(new ShiftReportRequest
        {
            PeriodKind = ReportPeriodKind.Shift,
            Title = "Day Shift Report",
            ReportKey = "20261211_DAY",
            ShiftName = "DAY",
            ProductionDate = "2026-12-11",
            WindowStart = windowStart,
            WindowEnd = windowEnd,
            GeneratedAtLocal = new DateTime(2026, 12, 11, 20, 31, 0),
            Units =
            [
                CreateUnit(
                    "MMAPI120",
                    "=1+1",
                    "+PNL_INJECT",
                    new DateTime(2026, 12, 11, 11, 0, 0),
                    bluName: "@SUM(A1:A2)",
                    errors: ["-CRITICAL"])
            ]
        });

        var result = await service.SaveReportAsync(summary, tempDir, languageCode: "en");

        Assert.NotNull(result.HtmlPath);
        Assert.NotNull(result.CsvPath);
        Assert.True(File.Exists(result.HtmlPath));
        Assert.True(File.Exists(result.CsvPath));
        Assert.Empty(Directory.GetFiles(tempDir, "*.tmp"));

        byte[] csvBytes = await File.ReadAllBytesAsync(result.CsvPath!);
        Assert.True(csvBytes.Length >= 3);
        Assert.Equal(0xEF, csvBytes[0]);
        Assert.Equal(0xBB, csvBytes[1]);
        Assert.Equal(0xBF, csvBytes[2]);

        string csvText = Encoding.UTF8.GetString(csvBytes, 3, csvBytes.Length - 3);
        Assert.Contains("\"'=1+1\"", csvText, StringComparison.Ordinal);
        Assert.Contains("\"'+PNL_INJECT\"", csvText, StringComparison.Ordinal);
        Assert.Contains("\"'@SUM(A1:A2)\"", csvText, StringComparison.Ordinal);
        Assert.Contains("\"'-CRITICAL\"", csvText, StringComparison.Ordinal);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.SaveReportAsync(summary, tempDir, baseFileNameWithoutExtension: "../escape"));
    }

    [Fact]
    public void ResolveReportDirectory_RejectsUnsafeConfiguredOrAppRootPaths_AndFallsBackSafely()
    {
        var service = CreateReportService();
        string safeAppRoot = CreateTempDir();
        string customWritableDir = CreateTempDir();

        string resolvedDefault = service.ResolveReportDirectory(safeAppRoot, null, out bool redirectedDefault);
        Assert.False(redirectedDefault);
        Assert.Equal(Path.Combine(safeAppRoot, "reports"), Path.GetFullPath(resolvedDefault));

        string resolvedCustom = service.ResolveReportDirectory(safeAppRoot, customWritableDir, out bool redirectedCustom);
        Assert.False(redirectedCustom);
        Assert.Equal(Path.GetFullPath(customWritableDir), Path.GetFullPath(resolvedCustom));

        string localAppDataReports = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OTPSoftware",
            "reports");

        foreach (string unsafePath in new[]
        {
            @"\\untrusted-host\share\reports",
            @"C:\Temp\..\escape\reports",
            @"\\?\C:\reports",
            @"C:\reports:stream",
            "BAD\0PATH"
        })
        {
            // When appRoot is writable and configuredDirectory is unsafe, fallback ignores unsafe configuredDirectory and uses safe appRoot/reports
            string resolvedBadConfig = service.ResolveReportDirectory(safeAppRoot, unsafePath, out bool redirectedBadConfig);
            Assert.False(redirectedBadConfig);
            Assert.Equal(Path.Combine(safeAppRoot, "reports"), Path.GetFullPath(resolvedBadConfig));

            // When appRoot itself is unsafe UNC/traversal, redirects to LocalApplicationData\OTPSoftware\reports
            string resolvedBadRoot = service.ResolveReportDirectory(unsafePath, null, out bool redirectedBadRoot);
            Assert.True(redirectedBadRoot);
            Assert.Equal(Path.GetFullPath(localAppDataReports), Path.GetFullPath(resolvedBadRoot));
        }
    }

    [Fact]
    public async Task AutoReportScheduler_GeneratesShiftAndDailyRolloverIdempotently_AndRespectsSettings()
    {
        string tempRoot = CreateTempDir();
        string configDir = Path.Combine(tempRoot, "config");
        Directory.CreateDirectory(configDir);

        string settingsJson = JsonSerializer.Serialize(new
        {
            machines = Array.Empty<object>(),
            tuning = new
            {
                dayShiftStartHour = 8,
                dayShiftStartMinute = 30,
                nightShiftStartHour = 20,
                nightShiftStartMinute = 30,
                autoReportEnabled = true,
                autoReportDirectory = Path.Combine(tempRoot, "custom-reports")
            }
        });
        await File.WriteAllTextAsync(Path.Combine(configDir, "settings.json"), settingsJson, Encoding.UTF8);

        var loadedSettings = new SettingsService().LoadSettings(tempRoot);
        Assert.NotNull(loadedSettings.Tuning);
        Assert.True(loadedSettings.Tuning!.AutoReportEnabled);
        Assert.Equal(Path.Combine(tempRoot, "custom-reports"), loadedSettings.Tuning.AutoReportDirectory);

        var fakeTime = new MutableLocalTimeProvider(new DateTime(2026, 12, 10, 15, 0, 0));
        await WpfStaTestHelper.RunAsync(async () =>
        {
            using var vm = new MainViewModel(
                appRootDir: tempRoot,
                dialogService: new CapturingDialogService(),
                localizationService: new LocalizationService("en"),
                timeProvider: fakeTime,
                enableHistoryPersistence: false);
            vm.PersistUserStateOnClose = false;
            vm.UiDispatcherOverride = WpfStaTestHelper.Dispatcher;

            // Seed units for 2026-12-10 DAY (08:30..20:29) and NIGHT (20:30..next 08:29)
            vm.DisplayState.AllUnits.Add(CreateUnit("MMAPI120", "120A01", "P_DAY_1", new DateTime(2026, 12, 10, 10, 0, 0)));
            vm.DisplayState.AllUnits.Add(CreateUnit("MMAPI120", "120A02", "P_DAY_2", new DateTime(2026, 12, 10, 14, 0, 0), errors: ["Lv_NG"]));
            vm.DisplayState.AllUnits.Add(CreateUnit("MMAPI120", "120A03", "P_NIGHT_1", new DateTime(2026, 12, 10, 22, 0, 0)));

            // Before 20:30 rollover: prior shift 20261209_NIGHT has 0 units -> 0 files written
            int initialCount = await vm.TryAutoGenerateCompletedReportsAsync();
            Assert.Equal(0, initialCount);

            // Cross 20:30 -> completed DAY shift (20261210_DAY) generated (NOT DAILY yet)
            fakeTime.SetLocalNow(new DateTime(2026, 12, 10, 20, 35, 0));
            int dayRolloverCount = await vm.TryAutoGenerateCompletedReportsAsync();
            Assert.Equal(1, dayRolloverCount);

            string outDir = Path.Combine(tempRoot, "custom-reports");
            Assert.True(File.Exists(Path.Combine(outDir, "20261210_DAY.html")));
            Assert.True(File.Exists(Path.Combine(outDir, "20261210_DAY.csv")));
            Assert.False(File.Exists(Path.Combine(outDir, "20261210_DAILY.html")));

            // Idempotent re-check produces 0 new writes
            int repeatDayCount = await vm.TryAutoGenerateCompletedReportsAsync();
            Assert.Equal(0, repeatDayCount);

            // Cross next morning 08:30 -> completed NIGHT (20261210_NIGHT) AND combined DAILY (20261210_DAILY) generated!
            fakeTime.SetLocalNow(new DateTime(2026, 12, 11, 8, 35, 0));
            int nightAndDailyCount = await vm.TryAutoGenerateCompletedReportsAsync();
            Assert.Equal(2, nightAndDailyCount);

            Assert.True(File.Exists(Path.Combine(outDir, "20261210_NIGHT.html")));
            Assert.True(File.Exists(Path.Combine(outDir, "20261210_NIGHT.csv")));
            Assert.True(File.Exists(Path.Combine(outDir, "20261210_DAILY.html")));
            Assert.True(File.Exists(Path.Combine(outDir, "20261210_DAILY.csv")));

            // Disabled flag suppresses auto generation
            using var disabledVm = new MainViewModel(
                appRootDir: tempRoot,
                tuning: new TuningOptions { AutoReportEnabled = false },
                dialogService: new CapturingDialogService(),
                localizationService: new LocalizationService("en"),
                timeProvider: new MutableLocalTimeProvider(new DateTime(2026, 12, 12, 8, 35, 0)),
                enableHistoryPersistence: false);
            disabledVm.PersistUserStateOnClose = false;
            disabledVm.DisplayState.AllUnits.Add(CreateUnit("MMAPI120", "120A01", "P_DIS", new DateTime(2026, 12, 11, 22, 0, 0)));
            Assert.Equal(0, await disabledVm.TryAutoGenerateCompletedReportsAsync());
        });
    }

    [Fact]
    public async Task ExportReportCommand_SavesChosenFormatViaDialog_AndHandlesCancelAndEmptyScope()
    {
        string tempRoot = CreateTempDir();
        string outHtml = Path.Combine(tempRoot, "manual_report.html");
        string outCsv = Path.Combine(tempRoot, "manual_report.csv");
        var dialog = new CapturingDialogService();

        await WpfStaTestHelper.RunAsync(async () =>
        {
            using var vm = Track(new MainViewModel(
                appRootDir: tempRoot,
                dialogService: dialog,
                localizationService: new LocalizationService("en"),
                enableHistoryPersistence: false));
            vm.PersistUserStateOnClose = false;
            vm.UiDispatcherOverride = WpfStaTestHelper.Dispatcher;

            // Empty scope -> status message, dialog not even shown
            bool emptyResult = await vm.ExportReportAsync();
            Assert.False(emptyResult);
            Assert.Equal(0, dialog.SaveDialogCallCount);

            vm.DisplayState.AllUnits.Add(CreateUnit("MMAPI120", "120A01", "P1", new DateTime(2026, 12, 11, 10, 0, 0)));
            vm.DisplayState.AllUnits.Add(CreateUnit("MMAPI120", "120A02", "P2", new DateTime(2026, 12, 11, 11, 0, 0), errors: ["Lv_NG"]));
            vm.DisplayState.Update(new UnitFilterSpec());

            // Cancel dialog
            dialog.NextSavePath = null;
            bool cancelResult = await vm.ExportReportAsync();
            Assert.False(cancelResult);
            Assert.Equal(1, dialog.SaveDialogCallCount);

            // Save HTML
            dialog.NextSavePath = outHtml;
            bool htmlResult = await vm.ExportReportAsync();
            Assert.True(htmlResult);
            Assert.True(File.Exists(outHtml));
            Assert.Contains("<!DOCTYPE html>", await File.ReadAllTextAsync(outHtml), StringComparison.OrdinalIgnoreCase);

            // Save CSV via explicit path
            bool csvResult = await vm.ExportReportAsync(outCsv);
            Assert.True(csvResult);
            byte[] csvBytes = await File.ReadAllBytesAsync(outCsv);
            Assert.Equal(0xEF, csvBytes[0]);
        });
    }

    private sealed class MutableLocalTimeProvider(DateTime initialLocal) : TimeProvider
    {
        private DateTimeOffset _utcNow = new(DateTime.SpecifyKind(initialLocal, DateTimeKind.Utc), TimeSpan.Zero);

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void SetLocalNow(DateTime localTime) =>
            _utcNow = new DateTimeOffset(DateTime.SpecifyKind(localTime, DateTimeKind.Utc), TimeSpan.Zero);
    }

    private sealed class CapturingDialogService : IDialogService
    {
        public string? NextSavePath { get; set; }
        public int SaveDialogCallCount { get; private set; }

        public string? ShowOpenFileDialog(string title, string filter, string? initialDirectory = null) => null;

        public string? ShowSaveFileDialog(string title, string filter, string defaultExt, string initialFileName, string? initialDirectory = null)
        {
            SaveDialogCallCount++;
            return NextSavePath;
        }

        public void ShowMessage(string message, string title, DialogMessageSeverity severity = DialogMessageSeverity.Information)
        {
        }

        public void ShowMesDetailDialog(
            OTPSoftware.Core.Display.DisplayRowViewModel item,
            IReadOnlyList<MesPanelDetailRecord> details,
            string mesLogPath,
            BackgroundMonitorService? backgroundMonitor = null,
            IReadOnlyList<CameraImageConfig>? cameraConfigs = null)
        {
        }
    }
}
