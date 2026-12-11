using System.IO;
using System.Text;
using OTPSoftware.App.Interfaces;
using OTPSoftware.App.Services;
using OTPSoftware.App.ViewModels;
using OTPSoftware.Core.Display;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;
using OTPSoftware.Core.Services;
using Xunit;

namespace OTPSoftware.Tests;

public sealed class PmntLotContainmentTests : IDisposable
{
    private readonly List<string> _tempDirs = [];

    public void Dispose()
    {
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

    [Fact]
    public void MultiPmntPattern_MatchesOrSemanticsInUnitFilterAndGuiDisplayState()
    {
        UnitRecord u1 = CreateUnit("MMAPI120", "PMNT101A", "PNL_1", new DateTime(2026, 12, 11, 9, 0, 0));
        UnitRecord u2 = CreateUnit("MMAPI120", "PMNT202B", "PNL_2", new DateTime(2026, 12, 11, 9, 1, 0), errors: ["XYLV"]);
        UnitRecord u3 = CreateUnit("MMAPI110", "PMNT303A", "PNL_3", new DateTime(2026, 12, 11, 9, 2, 0));
        UnitRecord u4 = CreateUnit("MMAPI120", "PMNT404B", "PNL_4", new DateTime(2026, 12, 11, 9, 3, 0));
        UnitRecord u5 = CreateUnit("MMAPI120", "PMNT202B", "PNL_5", new DateTime(2026, 12, 11, 9, 4, 0));

        Assert.Equal(["PMNT101A", "PMNT202B", "303A"], UnitFilterService.ParsePmntTokens("PMNT101A, PMNT202B; pmnt202b 303A\n"));
        Assert.Empty(UnitFilterService.ParsePmntTokens(" , ; \t\r\n "));
        Assert.True(UnitFilterService.MatchesPmntPattern(u1.Pmnt, "PMNT101A, PMNT202B"));
        Assert.True(UnitFilterService.MatchesPmntPattern(u2.Pmnt, "PMNT101A, pmnt202b"));
        Assert.False(UnitFilterService.MatchesPmntPattern(u4.Pmnt, "PMNT101A, PMNT202B"));
        Assert.True(UnitFilterService.MatchesPmntPattern(u4.Pmnt, " , ; "));

        var filterService = new UnitFilterService();
        var multiSpec = new UnitFilterSpec { PmntPattern = "PMNT101A, PMNT202B; 303A" };
        Assert.True(filterService.IsUnitInScope(u1, multiSpec));
        Assert.True(filterService.IsUnitInScope(u2, multiSpec));
        Assert.True(filterService.IsUnitInScope(u3, multiSpec));
        Assert.False(filterService.IsUnitInScope(u4, multiSpec));

        var separatorOnlySpec = new UnitFilterSpec { PmntPattern = " , ; " };
        Assert.True(filterService.IsUnitInScope(u4, separatorOnlySpec));

        // Verify GuiDisplayState rebuild, offloaded snapshot, and incremental update all match identically.
        using var displayState = new GuiDisplayState();
        displayState.AllUnits.AddRange([u1, u2, u3, u4]);
        displayState.Update(multiSpec);
        Assert.Equal(["PNL_1", "PNL_2", "PNL_3"], displayState.ShownUnits.Select(u => u.PanelName).ToArray());

        // Incremental append
        displayState.AllUnits.Add(u5);
        displayState.Update(multiSpec);
        Assert.Equal(["PNL_1", "PNL_2", "PNL_3", "PNL_5"], displayState.ShownUnits.Select(u => u.PanelName).ToArray());

        // Offloaded snapshot
        var snapshot = GuiDisplayState.ComputeFilterSnapshot(
            [u1, u2, u3, u4, u5],
            multiSpec,
            settings: null,
            machines: null,
            reusableCache: null,
            CancellationToken.None);
        Assert.Equal(["PNL_1", "PNL_2", "PNL_3", "PNL_5"], snapshot.ShownUnits.Select(u => u.PanelName).ToArray());
    }

    private string CreateTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "OTP_LotTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    [Fact]
    public void ContainmentGrouping_DeduplicatesPanelsPreservingOrderAndOutcomeHistory()
    {
        UnitRecord[] units =
        [
            CreateUnit("MMAPI120", "PMNT101A", "PNL_ALPHA", new DateTime(2026, 12, 11, 10, 0, 0), bluName: "BLU_A1", errors: ["XYLV"],
                unload: new UnloadRecordInfo { Machine = "MMAPI120", PanelName = "PNL_ALPHA", AoiResult = "NG", AoiDefectCode = "PARTICLE" }),
            CreateUnit("MMAPI110", "PMNT202B", "PNL_BETA", new DateTime(2026, 12, 11, 10, 5, 0), bluName: "BLU_B1"),
            // Retest on different jig (out-of-order check: blank panel should also be ignored)
            CreateUnit("MMAPI120", "PMNT303A", "  ", new DateTime(2026, 12, 11, 10, 8, 0)),
            CreateUnit("MMAPI120", "PMNT202B", "pnl_alpha", new DateTime(2026, 12, 11, 10, 15, 0), bluName: "BLU_A2",
                unload: new UnloadRecordInfo { Machine = "MMAPI120", PanelName = "pnl_alpha", AoiResult = "OK", AoiDefectCode = "" })
        ];

        IReadOnlyList<ContainmentPanelRecord> summary = ExportService.BuildContainmentPanels(units);
        Assert.Equal(2, summary.Count);

        ContainmentPanelRecord alpha = summary[0];
        Assert.Equal("PNL_ALPHA", alpha.PanelName);
        Assert.Equal(2, alpha.RunCount);
        Assert.Equal("MMAPI120", alpha.Machines);
        Assert.Equal("PMNT101A, PMNT202B", alpha.Pmnts);
        Assert.Equal("BLU_A2", alpha.BluName);
        Assert.Equal(new DateTime(2026, 12, 11, 10, 0, 0), alpha.FirstSeen);
        Assert.Equal(new DateTime(2026, 12, 11, 10, 15, 0), alpha.LastSeen);
        Assert.True(alpha.AnyNg);
        Assert.False(alpha.LatestNg);
        Assert.Equal("NG -> OK", alpha.ResultSummary);
        Assert.Equal("XYLV", alpha.Errors);
        Assert.Equal("OK", alpha.AoiResult);
        Assert.Equal("PARTICLE", alpha.AoiDefectCode);

        ContainmentPanelRecord beta = summary[1];
        Assert.Equal("PNL_BETA", beta.PanelName);
        Assert.Equal(1, beta.RunCount);
        Assert.Equal("OK", beta.ResultSummary);

        string clip = ExportService.BuildContainmentPanelsClipboardText(units, out int uniqueCount);
        Assert.Equal(2, uniqueCount);
        Assert.Equal($"PNL_ALPHA{Environment.NewLine}PNL_BETA", clip);
    }

    [Fact]
    public async Task ExportContainmentPanelsCsvAsync_WritesUtf8BomAtomicCsvAndEscapesFormulas()
    {
        string tempDir = CreateTempDir();
        string csvPath = Path.Combine(tempDir, "lot_containment.csv");
        var exporter = new ExportService();

        UnitRecord[] units =
        [
            CreateUnit("=SRC_FORMULA", "+PMNT_1A", "-PNL_\"QUOTED\"", new DateTime(2026, 12, 11, 11, 0, 0),
                bluName: "@BLU_SUM", errors: ["=ERR_FORMULA"])
        ];

        await exporter.ExportContainmentPanelsCsvAsync(units, csvPath);

        Assert.True(File.Exists(csvPath));
        Assert.Empty(Directory.GetFiles(tempDir, "*.tmp"));

        byte[] raw = await File.ReadAllBytesAsync(csvPath);
        Assert.True(raw.Length >= 3);
        Assert.Equal(0xEF, raw[0]);
        Assert.Equal(0xBB, raw[1]);
        Assert.Equal(0xBF, raw[2]);

        string text = Encoding.UTF8.GetString(raw, 3, raw.Length - 3);
        Assert.Contains("\"'=SRC_FORMULA\"", text, StringComparison.Ordinal);
        Assert.Contains("\"'+PMNT_1A\"", text, StringComparison.Ordinal);
        Assert.Contains("\"'-PNL_\"\"QUOTED\"\"\"", text, StringComparison.Ordinal);
        Assert.Contains("\"'@BLU_SUM\"", text, StringComparison.Ordinal);
        Assert.Contains("\"'=ERR_FORMULA\"", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MainViewModel_AddPmntToFilter_CopyPanels_AndExportContainmentCsv_WorkEndToEnd()
    {
        string tempRoot = CreateTempDir();
        string outCsv = Path.Combine(tempRoot, "lot_trace.csv");
        var dialog = new StubLotDialogService();
        string? capturedClipboard = null;

        await WpfStaTestHelper.RunAsync(async () =>
        {
            using var vm = new MainViewModel(
                appRootDir: tempRoot,
                dialogService: dialog,
                localizationService: new LocalizationService("en"),
                enableHistoryPersistence: false);
            vm.PersistUserStateOnClose = false;
            vm.UiDispatcherOverride = WpfStaTestHelper.Dispatcher;
            vm.ClipboardWriterOverride = text =>
            {
                capturedClipboard = text;
                return Task.FromResult(true);
            };

            // Empty filter -> CopyPanels and ExportContainmentCsv fail gracefully without opening dialog
            Assert.False(await vm.CopyFilteredPanelsAsync());
            Assert.False(await vm.ExportContainmentCsvAsync());
            Assert.Equal(0, dialog.SaveCallCount);

            vm.DisplayState.AllUnits.AddRange(
            [
                CreateUnit("MMAPI120", "PMNT101A", "PNL_1", new DateTime(2026, 12, 11, 9, 0, 0)),
                CreateUnit("MMAPI120", "PMNT202B", "PNL_2", new DateTime(2026, 12, 11, 9, 5, 0), errors: ["XYLV"]),
                CreateUnit("MMAPI110", "PMNT303A", "PNL_3", new DateTime(2026, 12, 11, 9, 10, 0)),
                CreateUnit("MMAPI120", "PMNT202B", "PNL_1", new DateTime(2026, 12, 11, 9, 15, 0))
            ]);
            vm.ApplyFilter();
            Assert.Equal(4, vm.DisplayList.Count);

            // Right-click PMNT101A -> Filter by this PMNT
            vm.GridActions.LastRightClickedItem = vm.DisplayList[0];
            vm.FilterCurrentPmntCommand.Execute(null);
            Assert.Equal("PMNT101A", vm.SearchPmnt);
            Assert.Single(vm.DisplayState.ShownUnits);

            // Right-click or select PMNT202B -> Add PMNT to lot filter (and check dedup when added twice)
            vm.SearchPmnt = string.Empty;
            vm.ApplyFilter();
            vm.GridActions.LastRightClickedItem = vm.DisplayList[1]; // PMNT202B
            vm.AddPmntToFilterCommand.Execute(null);
            Assert.Equal("PMNT202B", vm.SearchPmnt);

            vm.SearchPmnt = "PMNT101A";
            vm.GridActions.LastRightClickedItem = new DisplayRowViewModel { PMNT = "PMNT202B", PanelName = "PNL_2" };
            vm.AddPmntToFilterCommand.Execute(null);
            Assert.Equal("PMNT101A, PMNT202B", vm.SearchPmnt);

            // Re-adding existing PMNT case-insensitively should not duplicate
            vm.GridActions.LastRightClickedItem = new DisplayRowViewModel { PMNT = "pmnt101a", PanelName = "PNL_1" };
            vm.AddPmntToFilterCommand.Execute(null);
            Assert.Equal("PMNT101A, PMNT202B", vm.SearchPmnt);

            // Filtered units in scope/shown: PNL_1 (run 1), PNL_2, PNL_1 (run 2) -> 3 rows, 2 unique panels
            Assert.Equal(3, vm.DisplayState.ShownUnits.Count);

            Assert.True(await vm.CopyFilteredPanelsAsync());
            Assert.Equal($"PNL_1{Environment.NewLine}PNL_2", capturedClipboard);

            // Cancel dialog -> false
            dialog.NextSavePath = null;
            Assert.False(await vm.ExportContainmentCsvAsync());
            Assert.Equal(1, dialog.SaveCallCount);

            // Save CSV -> deduplicated file with 2 data rows (+1 header)
            dialog.NextSavePath = outCsv;
            Assert.True(await vm.ExportContainmentCsvAsync());
            Assert.True(File.Exists(outCsv));
            string[] lines = await File.ReadAllLinesAsync(outCsv);
            Assert.Equal(3, lines.Length);
        });
    }

    private sealed class StubLotDialogService : IDialogService
    {
        public string? NextSavePath { get; set; }
        public int SaveCallCount { get; private set; }

        public string? ShowOpenFileDialog(string title, string filter, string? initialDirectory = null) => null;

        public string? ShowSaveFileDialog(string title, string filter, string defaultExt, string initialFileName, string? initialDirectory = null)
        {
            SaveCallCount++;
            return NextSavePath;
        }

        public void ShowMessage(string message, string title, DialogMessageSeverity severity = DialogMessageSeverity.Information)
        {
        }

        public void ShowMesDetailDialog(
            DisplayRowViewModel item,
            IReadOnlyList<MesPanelDetailRecord> details,
            string mesLogPath,
            BackgroundMonitorService? backgroundMonitor = null,
            IReadOnlyList<CameraImageConfig>? cameraConfigs = null)
        {
        }
    }
}
