using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OTPSoftware.App.Interfaces;
using OTPSoftware.App.Services;
using OTPSoftware.App.ViewModels;
using OTPSoftware.Core.Display;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;
using OTPSoftware.Core.Services;
using Xunit;

namespace OTPSoftware.Tests;

public sealed class ExportAndClipboardP3Tests : IDisposable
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

    private string CreateTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "OTP_P3_T8_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    private static int IndexOfBomAfterStart(byte[] bytes, int startIndex)
    {
        for (int i = startIndex; i <= bytes.Length - 3; i++)
        {
            if (bytes[i] == 0xEF && bytes[i + 1] == 0xBB && bytes[i + 2] == 0xBF)
            {
                return i;
            }
        }

        return -1;
    }

    private static string[] ParseSimpleQuotedCsvLine(string line)
    {
        Assert.StartsWith("\"", line, StringComparison.Ordinal);
        Assert.EndsWith("\"", line, StringComparison.Ordinal);
        return line[1..^1].Split("\",\"", StringSplitOptions.None);
    }

    [Fact]
    public void ExportService_ConvertToSafeCsvText_NeutralizesLeadingControlAndZeroWidthFormulas()
    {
        var service = new ExportService();

        Assert.Equal("'\uFEFF=CMD|' /C calc'!A0", service.ConvertToSafeCsvText("\uFEFF=CMD|' /C calc'!A0"));
        Assert.Equal("'\u200B+1+1", service.ConvertToSafeCsvText("\u200B+1+1"));
        Assert.Equal("'\u0001-2+3", service.ConvertToSafeCsvText("\u0001-2+3"));
        Assert.Equal("'ok\r\n\u200B@SUM(A1)", service.ConvertToSafeCsvText("ok\r\n\u200B@SUM(A1)"));
        Assert.Equal("'  \u200B=1+2", service.ConvertToSafeCsvText("  \u200B=1+2"));
        Assert.Equal("'\uFEFF\tfoo", service.ConvertToSafeCsvText("\uFEFF\tfoo"));

        // Safe / ordinary text must remain unaltered.
        Assert.Equal("OK", service.ConvertToSafeCsvText("OK"));
        Assert.Equal("PMNT-1A", service.ConvertToSafeCsvText("PMNT-1A"));
        Assert.Equal("NG: XYLV | Brightness", service.ConvertToSafeCsvText("NG: XYLV | Brightness"));
        Assert.Equal("ok\r\nnormal line", service.ConvertToSafeCsvText("ok\r\nnormal line"));
        Assert.Equal("   ", service.ConvertToSafeCsvText("   "));
        Assert.Equal(string.Empty, service.ConvertToSafeCsvText(string.Empty));
        Assert.Equal(string.Empty, service.ConvertToSafeCsvText(null));
    }

    [Fact]
    public async Task ExportService_ExportUnitDataAsync_WritesBomOnlyOnNewFile_NeverOnAppend_AndSupportsOptionalAoiColumns()
    {
        var service = new ExportService();
        string dir = CreateTempDir();
        string csvPath = Path.Combine(dir, "units.csv");

        var unit1 = new UnitRecord
        {
            Source = "M1",
            Timestamp = new DateTime(2026, 12, 2, 10, 15, 30),
            Pmnt = "PMNT-1A",
            PassCount = 1,
            TotalRuns = 1,
            PanelName = "PANEL_001",
            BluName = "BLU_001",
            UnloadInfo = new UnloadRecordInfo
            {
                AoiWorkStation = "WS_01",
                AoiResult = "OK",
                AoiDefectCode = "D_00",
                AoiDefectGrade = "A",
                AoiTaktTime = 1.25,
                OtpTotalTimeMs = 450
            }
        };

        var unit2 = new UnitRecord
        {
            Source = "M2",
            Timestamp = new DateTime(2026, 12, 2, 10, 16, 00),
            Pmnt = "PMNT-2B",
            PassCount = 1,
            TotalRuns = 2,
            PanelName = "PANEL_002",
            BluName = "BLU_002",
            Errors = ["XYLV"]
        };

        // 1. New file (append: false) -> UTF-8 BOM at byte 0, default header without AOI columns.
        await service.ExportUnitDataAsync([unit1], csvPath, append: false, includeMachine: true);

        byte[] firstBytes = await File.ReadAllBytesAsync(csvPath);
        Assert.True(firstBytes.Length >= 3);
        Assert.Equal(0xEF, firstBytes[0]);
        Assert.Equal(0xBB, firstBytes[1]);
        Assert.Equal(0xBF, firstBytes[2]);
        Assert.Equal(-1, IndexOfBomAfterStart(firstBytes, 1));

        string firstText = Encoding.UTF8.GetString(firstBytes, 3, firstBytes.Length - 3);
        string[] firstLines = firstText.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, firstLines.Length);
        Assert.Equal("\"Machine\",\"Timestamp\",\"PMNT\",\"RunIndex\",\"TotalRuns\",\"PanelName\",\"BluName\",\"Status\"", firstLines[0]);
        Assert.DoesNotContain("AoiWorkStation", firstLines[0], StringComparison.Ordinal);
        Assert.DoesNotContain("TaktTime", firstLines[0], StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(dir, "*.tmp"));

        // 2. Append to existing non-empty file -> NEVER write EF BB BF after byte 0 and no duplicate header.
        await service.ExportUnitDataAsync([unit2], csvPath, append: true, includeMachine: true);

        byte[] appendedBytes = await File.ReadAllBytesAsync(csvPath);
        Assert.Equal(0xEF, appendedBytes[0]);
        Assert.Equal(0xBB, appendedBytes[1]);
        Assert.Equal(0xBF, appendedBytes[2]);
        Assert.Equal(-1, IndexOfBomAfterStart(appendedBytes, 1));

        string appendedText = Encoding.UTF8.GetString(appendedBytes, 3, appendedBytes.Length - 3);
        string[] appendedLines = appendedText.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, appendedLines.Length);
        Assert.Contains("PANEL_001", appendedLines[1], StringComparison.Ordinal);
        Assert.Contains("PANEL_002", appendedLines[2], StringComparison.Ordinal);

        // 3. Append to a non-existent or 0-byte file -> writes BOM + header.
        string emptyAppendPath = Path.Combine(dir, "empty_append.csv");
        await File.WriteAllBytesAsync(emptyAppendPath, []);
        await service.ExportUnitDataAsync([unit1], emptyAppendPath, append: true, includeMachine: false);

        byte[] emptyAppendBytes = await File.ReadAllBytesAsync(emptyAppendPath);
        Assert.Equal(0xEF, emptyAppendBytes[0]);
        Assert.Equal(0xBB, emptyAppendBytes[1]);
        Assert.Equal(0xBF, emptyAppendBytes[2]);
        Assert.Equal(-1, IndexOfBomAfterStart(emptyAppendBytes, 1));

        // 4. Optional AOI columns enabled via 6-arg overload.
        string aoiCsvPath = Path.Combine(dir, "units_aoi.csv");
        await service.ExportUnitDataAsync(
            [unit1],
            aoiCsvPath,
            append: false,
            includeMachine: true,
            includeAoiColumns: true);

        byte[] aoiBytes = await File.ReadAllBytesAsync(aoiCsvPath);
        Assert.Equal(0xEF, aoiBytes[0]);
        Assert.Equal(0xBB, aoiBytes[1]);
        Assert.Equal(0xBF, aoiBytes[2]);

        string aoiText = Encoding.UTF8.GetString(aoiBytes, 3, aoiBytes.Length - 3);
        string[] aoiLines = aoiText.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, aoiLines.Length);
        Assert.Equal(
            "\"Machine\",\"Timestamp\",\"PMNT\",\"RunIndex\",\"TotalRuns\",\"PanelName\",\"BluName\",\"Status\",\"AoiWorkStation\",\"AoiResult\",\"AoiDefectCode\",\"AoiDefectGrade\",\"TaktTime\"",
            aoiLines[0]);

        string[] aoiCols = ParseSimpleQuotedCsvLine(aoiLines[1]);
        Assert.Equal(13, aoiCols.Length);
        Assert.Equal("WS_01", aoiCols[8]);
        Assert.Equal("OK", aoiCols[9]);
        Assert.Equal("D_00", aoiCols[10]);
        Assert.Equal("A", aoiCols[11]);
        Assert.Equal("1.25s / 450ms", aoiCols[12]);
    }

    [Fact]
    public async Task ExportService_PassCountZero_AlwaysExportsOneBasedRunIndex()
    {
        var service = new ExportService();
        string dir = CreateTempDir();
        string csvPath = Path.Combine(dir, "run_indices.csv");

        IReadOnlyList<UnitRecord> units =
        [
            new UnitRecord
            {
                Source = "M1",
                Timestamp = new DateTime(2026, 12, 2, 10, 0, 0),
                Pmnt = "PMNT-1A",
                PassCount = 0,
                TotalRuns = 1,
                PanelName = "P1"
            },
            new UnitRecord
            {
                Source = "M1",
                Timestamp = new DateTime(2026, 12, 2, 10, 1, 0),
                Pmnt = string.Empty,
                PassCount = 0,
                TotalRuns = 0,
                PanelName = "P2"
            },
            new UnitRecord
            {
                Source = "M1",
                Timestamp = new DateTime(2026, 12, 2, 10, 2, 0),
                Pmnt = "PMNT-2A",
                PassCount = 0,
                TotalRuns = 0,
                PanelName = "P3"
            },
            new UnitRecord
            {
                Source = "M1",
                Timestamp = new DateTime(2026, 12, 2, 10, 3, 0),
                Pmnt = "PMNT-2A",
                PassCount = 0,
                TotalRuns = 0,
                PanelName = "P4"
            }
        ];

        await service.ExportUnitDataAsync(units, csvPath, append: false, includeMachine: false);

        string[] lines = (await File.ReadAllLinesAsync(csvPath, Encoding.UTF8))
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .ToArray();

        Assert.Equal(5, lines.Length);

        for (int i = 1; i < lines.Length; i++)
        {
            string[] cols = ParseSimpleQuotedCsvLine(lines[i]);
            int runIndex = int.Parse(cols[2]);
            int totalRuns = int.Parse(cols[3]);
            Assert.True(runIndex >= 1, $"Expected RunIndex >= 1 at row {i}, got {runIndex}");
            Assert.True(totalRuns >= runIndex, $"Expected TotalRuns >= RunIndex at row {i}, got {totalRuns} < {runIndex}");
        }

        string[] row1 = ParseSimpleQuotedCsvLine(lines[1]);
        Assert.Equal("1", row1[2]);
        Assert.Equal("1", row1[3]);

        string[] row2 = ParseSimpleQuotedCsvLine(lines[2]);
        Assert.Equal("1", row2[2]);
        Assert.Equal("1", row2[3]);

        string[] row3 = ParseSimpleQuotedCsvLine(lines[3]);
        Assert.Equal("1", row3[2]);
        Assert.Equal("2", row3[3]);

        string[] row4 = ParseSimpleQuotedCsvLine(lines[4]);
        Assert.Equal("2", row4[2]);
        Assert.Equal("2", row4[3]);
    }

    [Fact]
    public async Task ExportService_PassCountZeroWithDefaultTotalRunsOne_ExportsSharedTotalRunsForMatchingMachinePmnt()
    {
        var service = new ExportService();
        string dir = CreateTempDir();
        string csvPath = Path.Combine(dir, "multi_run_total.csv");

        IReadOnlyList<UnitRecord> units =
        [
            new UnitRecord
            {
                Source = "M1",
                Timestamp = new DateTime(2026, 12, 2, 11, 0, 0),
                Pmnt = "PMNT-3A",
                PassCount = 0,
                TotalRuns = 1,
                PanelName = "P1"
            },
            new UnitRecord
            {
                Source = "M1",
                Timestamp = new DateTime(2026, 12, 2, 11, 1, 0),
                Pmnt = "PMNT-3A",
                PassCount = 0,
                TotalRuns = 1,
                PanelName = "P2"
            },
            new UnitRecord
            {
                Source = "M1",
                Timestamp = new DateTime(2026, 12, 2, 11, 2, 0),
                Pmnt = "PMNT-3A",
                PassCount = 0,
                TotalRuns = 1,
                PanelName = "P3"
            }
        ];

        await service.ExportUnitDataAsync(units, csvPath, append: false, includeMachine: false);

        string[] lines = (await File.ReadAllLinesAsync(csvPath, Encoding.UTF8))
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .ToArray();

        Assert.Equal(4, lines.Length);

        for (int i = 1; i <= 3; i++)
        {
            string[] cols = ParseSimpleQuotedCsvLine(lines[i]);
            Assert.Equal(i.ToString(), cols[2]);
            Assert.Equal("3", cols[3]);
        }
    }

    [Fact]
    public void ExportService_GetShiftWindow_Uses0830To2030ForDefaultAndInvalidFallback()
    {
        IExportService service = new ExportService();
        var concrete = new ExportService();

        // 08:15 is still inside Night shift (20:30 previous day -> 08:30 current day).
        var nightWindow = service.GetShiftWindow(new DateTime(2026, 12, 2, 8, 15, 0), completedShift: false);
        Assert.Equal("NIGHT", nightWindow.ShiftName);
        Assert.Equal("20261201", nightWindow.ShiftDate);
        Assert.Equal("20261201_NIGHT", nightWindow.ShiftKey);
        Assert.Equal(new DateTime(2026, 12, 1, 20, 30, 0), nightWindow.StartTime);
        Assert.Equal(new DateTime(2026, 12, 2, 8, 30, 0).AddTicks(-1), nightWindow.EndTime);

        // 1-arg default call resolves cleanly without CS0121 ambiguity and uses 08:30-20:30.
        var defaultDayWindow = concrete.GetShiftWindow(new DateTime(2026, 12, 2, 8, 30, 0));
        Assert.Equal("DAY", defaultDayWindow.ShiftName);
        Assert.Equal(new DateTime(2026, 12, 2, 8, 30, 0), defaultDayWindow.StartTime);
        Assert.Equal(new DateTime(2026, 12, 2, 20, 30, 0).AddTicks(-1), defaultDayWindow.EndTime);

        // 2-arg completedShift: true at 08:35 returns previous Night shift (20:30-08:30).
        var completedNight = service.GetShiftWindow(new DateTime(2026, 12, 2, 8, 35, 0), completedShift: true);
        Assert.Equal("NIGHT", completedNight.ShiftName);
        Assert.Equal("20261201_NIGHT", completedNight.ShiftKey);
        Assert.Equal(new DateTime(2026, 12, 1, 20, 30, 0), completedNight.StartTime);
        Assert.Equal(new DateTime(2026, 12, 2, 8, 30, 0).AddTicks(-1), completedNight.EndTime);

        // Invalid boundary (day >= night) must fall back to 08:30-20:30 (NOT 08:00-20:00).
        var invalidOrderFallback = service.GetShiftWindow(
            new DateTime(2026, 12, 2, 10, 0, 0),
            dayStartHour: 20,
            dayStartMinute: 0,
            nightStartHour: 8,
            nightStartMinute: 0);
        Assert.Equal("DAY", invalidOrderFallback.ShiftName);
        Assert.Equal(new DateTime(2026, 12, 2, 8, 30, 0), invalidOrderFallback.StartTime);
        Assert.Equal(new DateTime(2026, 12, 2, 20, 30, 0).AddTicks(-1), invalidOrderFallback.EndTime);

        // Invalid negative hour at 08:15 must also fall back to 08:30-20:30 -> Night shift.
        var invalidHourFallback = service.GetShiftWindow(
            new DateTime(2026, 12, 2, 8, 15, 0),
            dayStartHour: -1,
            dayStartMinute: 0,
            nightStartHour: 20,
            nightStartMinute: 0);
        Assert.Equal("NIGHT", invalidHourFallback.ShiftName);
        Assert.Equal(new DateTime(2026, 12, 1, 20, 30, 0), invalidHourFallback.StartTime);
        Assert.Equal(new DateTime(2026, 12, 2, 8, 30, 0).AddTicks(-1), invalidHourFallback.EndTime);

        // StatisticsService 1-arg default overload also aligns at 08:30-20:30 without ambiguity.
        IStatisticsService statsService = new StatisticsService();
        var trend = statsService.GetHourlyTrendData(
        [
            new UnitRecord { Source = "M1", Pmnt = "PMNT-1A", PanelName = "P1", Timestamp = new DateTime(2026, 12, 2, 8, 40, 0) },
            new UnitRecord { Source = "M1", Pmnt = "PMNT-1A", PanelName = "P2", Timestamp = new DateTime(2026, 12, 2, 9, 20, 0) }
        ]);
        Assert.Equal("DAY SHIFT", trend.ShiftLabel);
        var bucket = Assert.Single(trend.Buckets);
        Assert.Equal("08:30", bucket.HourLabel);
        Assert.Equal(2, bucket.TotalCount);
    }

    [Fact]
    public void GridActionsViewModel_FormatSelectedRows_SanitizesTabsNewlines_SortsByNo_AndPreservesSignedStrings()
    {
        var row5 = new DisplayRowViewModel
        {
            No = 5,
            Source = "M1",
            TimeFormatted = "2026-12-02 10:05:00",
            PMNT = "PMNT-5A",
            RunDisplay = "01/01",
            PanelName = "PANEL\t5",
            BluName = "BLU_5",
            AoiWorkStation = "WS_5",
            StatusText = "NG\r\nLINE2",
            AoiStatusText = "NG",
            TaktTimeText = "-12.5"
        };

        var row2 = new DisplayRowViewModel
        {
            No = 2,
            Source = "M1",
            TimeFormatted = "2026-12-02 10:02:00",
            PMNT = "PMNT-2A",
            RunDisplay = "01/01",
            PanelName = "PANEL_2",
            BluName = "BLU\n2\rX",
            AoiWorkStation = "WS\t2",
            StatusText = "OK",
            AoiStatusText = "OK",
            TaktTimeText = "+3.0"
        };

        var row9 = new DisplayRowViewModel
        {
            No = 9,
            Source = "M2",
            TimeFormatted = "2026-12-02 10:09:00",
            PMNT = "PMNT\t9",
            RunDisplay = "01/02",
            PanelName = "PANEL_9",
            BluName = "BLU_9",
            AoiWorkStation = "WS_9",
            StatusText = "OK",
            AoiStatusText = "OK\r\nPASS",
            TaktTimeText = "1.5s"
        };

        var selectedInReverseOrder = new List<DisplayRowViewModel> { row5, row2, row9 };

        string tsv = GridActionsViewModel.FormatSelectedRows(selectedInReverseOrder, includeHeader: false);

        // Must not mutate the caller's collection.
        Assert.Equal([5, 2, 9], selectedInReverseOrder.Select(r => r.No).ToArray());

        string[] lines = tsv.Split(["\r\n", "\n"], StringSplitOptions.None);
        Assert.Equal(3, lines.Length);

        string[][] rowsCols = lines.Select(l => l.Split('\t')).ToArray();
        Assert.All(rowsCols, cols => Assert.Equal(11, cols.Length));

        // Sorted ascending by No: 2, 5, 9.
        Assert.Equal("2", rowsCols[0][0]);
        Assert.Equal("5", rowsCols[1][0]);
        Assert.Equal("9", rowsCols[2][0]);

        // Sanitized tabs/newlines without mutating signed numeric strings.
        Assert.Equal("BLU 2 X", rowsCols[0][6]);
        Assert.Equal("WS 2", rowsCols[0][7]);
        Assert.Equal("+3.0", rowsCols[0][10]);

        Assert.Equal("PANEL 5", rowsCols[1][5]);
        Assert.Equal("NG LINE2", rowsCols[1][8]);
        Assert.Equal("-12.5", rowsCols[1][10]);

        Assert.Equal("PMNT 9", rowsCols[2][3]);
        Assert.Equal("OK PASS", rowsCols[2][9]);
        Assert.Equal("1.5s", rowsCols[2][10]);

        // Header sanitization and column parity when includeHeader: true.
        var dirtyLoc = new DirtyHeaderLocalizationService(new LocalizationService("en"));
        string tsvWithHeader = GridActionsViewModel.FormatSelectedRows(
            selectedInReverseOrder,
            includeHeader: true,
            dirtyLoc);
        string[] linesWithHeader = tsvWithHeader.Split(["\r\n", "\n"], StringSplitOptions.None);
        Assert.Equal(4, linesWithHeader.Length);
        Assert.All(linesWithHeader, line => Assert.Equal(11, line.Split('\t').Length));
        Assert.Equal("Source Header", linesWithHeader[0].Split('\t')[1]);
        Assert.Equal("Status Header", linesWithHeader[0].Split('\t')[8]);
        // Stable sort preserves original order for equal No values.
        var tieA = new DisplayRowViewModel { No = 1, PanelName = "TIE_A" };
        var tieB = new DisplayRowViewModel { No = 1, PanelName = "TIE_B" };
        string tieTsv = GridActionsViewModel.FormatSelectedRows([tieA, tieB], includeHeader: false);
        string[] tieLines = tieTsv.Split(["\r\n", "\n"], StringSplitOptions.None);
        Assert.Equal(2, tieLines.Length);
        Assert.Contains("TIE_A", tieLines[0], StringComparison.Ordinal);
        Assert.Contains("TIE_B", tieLines[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExportService_ExportUnitDataAsync_LargeChunkedExportAndCancellationCleanup_AreSafe()
    {
        var service = new ExportService();
        string dir = CreateTempDir();
        string largeCsvPath = Path.Combine(dir, "large.csv");

        // > 32 KB total CSV output to exercise multi-chunk StringBuilder flushing.
        var largeUnits = Enumerable.Range(1, 600)
            .Select(i => new UnitRecord
            {
                Source = "MMAPI120",
                Timestamp = new DateTime(2026, 12, 2, 10, 0, 0).AddSeconds(i),
                Pmnt = $"PMNT-{i:D4}",
                PassCount = 1,
                TotalRuns = 1,
                PanelName = $"PANEL_LONG_NAME_FOR_CHUNK_TEST_{i:D4}",
                BluName = $"BLU_LONG_NAME_FOR_CHUNK_TEST_{i:D4}"
            })
            .ToList();

        await service.ExportUnitDataAsync(largeUnits, largeCsvPath, append: false, includeMachine: true);

        byte[] bytes = await File.ReadAllBytesAsync(largeCsvPath);
        Assert.True(bytes.Length > 40_000, $"Expected > 40KB export, got {bytes.Length} bytes");
        Assert.Equal(0xEF, bytes[0]);
        Assert.Equal(0xBB, bytes[1]);
        Assert.Equal(0xBF, bytes[2]);
        Assert.Equal(-1, IndexOfBomAfterStart(bytes, 1));

        string[] lines = (await File.ReadAllLinesAsync(largeCsvPath, Encoding.UTF8))
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .ToArray();
        Assert.Equal(601, lines.Length);
        Assert.Contains("PANEL_LONG_NAME_FOR_CHUNK_TEST_0600", lines[^1], StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(dir, "*.tmp"));

        // Pre-cancelled export leaves target untouched and no temp files behind.
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        string cancelPath = Path.Combine(dir, "cancelled.csv");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.ExportUnitDataAsync(largeUnits, cancelPath, append: false, includeMachine: true, cts.Token));
        Assert.False(File.Exists(cancelPath));
        Assert.Empty(Directory.GetFiles(dir, "*.tmp"));

        // Overwrite existing file atomically with append: false.
        await service.ExportUnitDataAsync([largeUnits[0]], largeCsvPath, append: false, includeMachine: false);
        byte[] overwrittenBytes = await File.ReadAllBytesAsync(largeCsvPath);
        Assert.Equal(0xEF, overwrittenBytes[0]);
        Assert.Equal(0xBB, overwrittenBytes[1]);
        Assert.Equal(0xBF, overwrittenBytes[2]);
        Assert.Equal(-1, IndexOfBomAfterStart(overwrittenBytes, 1));
        string[] overwrittenLines = (await File.ReadAllLinesAsync(largeCsvPath, Encoding.UTF8))
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .ToArray();
        Assert.Equal(2, overwrittenLines.Length);
        Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
    }

    private sealed class DirtyHeaderLocalizationService(ILocalizationService inner) : ILocalizationService
    {
        public string CurrentLanguage => inner.CurrentLanguage;
        public IReadOnlyList<string> SupportedLanguages => inner.SupportedLanguages;
        public event EventHandler<string>? LanguageChanged
        {
            add => inner.LanguageChanged += value;
            remove => inner.LanguageChanged -= value;
        }
        public bool SetLanguage(string? languageCode) => inner.SetLanguage(languageCode);
        public string Format(string key, params object?[] args) => inner.Format(key, args);
        public string Get(string key) => key switch
        {
            "Col_Source" => "Source\tHeader",
            "Col_Status" => "Status\r\nHeader",
            _ => inner.Get(key)
        };
    }
}
