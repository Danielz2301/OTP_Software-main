using System.Globalization;
using System.Net;
using System.Text;
using OTPSoftware.Core.Helpers;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;

namespace OTPSoftware.Core.Services;

/// <summary>
/// Aggregates OTP KPI, PMNT Pareto, hourly trend, AOI 32x18 heatmap, and optical SPC metrics
/// into self-contained HTML5 (Print-to-PDF) and formula-safe CSV shift/daily production reports.
/// </summary>
public sealed class ShiftReportService : IShiftReportService
{
    private const int MaxNgSampleRows = 200;

    internal static readonly IReadOnlyList<string> DefaultSpcParameters =
    [
        "White_Lv",
        "White_x",
        "White_y",
        "CCT",
        "Contrast",
        "NTSC",
        "Flk",
        "Black_Lv",
        "Green_Lv",
        "Red_Lv",
        "Blue_Lv",
        "L0_Lv"
    ];

    private readonly IStatisticsService _statisticsService;
    private readonly IExportService _exportService;
    private readonly AoiSpatialHeatmapBuilder _heatmapBuilder;

    public ShiftReportService(
        IStatisticsService statisticsService,
        IExportService exportService,
        AoiSpatialHeatmapBuilder? heatmapBuilder = null)
    {
        ArgumentNullException.ThrowIfNull(statisticsService);
        ArgumentNullException.ThrowIfNull(exportService);
        _statisticsService = statisticsService;
        _exportService = exportService;
        _heatmapBuilder = heatmapBuilder ?? new AoiSpatialHeatmapBuilder();
    }

    public ShiftReportSummary BuildReportSummary(ShiftReportRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var windowUnits = new List<UnitRecord>();
        var unitsByMachine = new Dictionary<string, List<UnitRecord>>(StringComparer.OrdinalIgnoreCase);
        var ngUnits = new List<UnitRecord>();

        foreach (UnitRecord? unit in request.Units)
        {
            if (unit?.Timestamp is not { } ts)
                continue;

            if (ts < request.WindowStart || ts > request.WindowEnd)
                continue;

            windowUnits.Add(unit);

            string machineKey = string.IsNullOrWhiteSpace(unit.Source) ? "UNKNOWN" : unit.Source.Trim();
            if (!unitsByMachine.TryGetValue(machineKey, out List<UnitRecord>? machineList))
            {
                machineList = [];
                unitsByMachine[machineKey] = machineList;
            }
            machineList.Add(unit);

            if (unit.IsNg)
            {
                ngUnits.Add(unit);
            }
        }

        int threshold = Math.Max(1, request.ConsecutiveNgThreshold);
        UnitStatisticsResult kpi = _statisticsService.GetUnitStatistics(
            windowUnits,
            UnitStatusFilter.All,
            threshold,
            displayFilter: null,
            streakSourceUnits: windowUnits);

        double fpyPercent = kpi.TotalScope > 0
            ? Math.Round(kpi.ScopeOkCount * 100.0 / kpi.TotalScope, 2)
            : 0.0;

        double targetProgress = request.ShiftTarget > 0
            ? Math.Round(Math.Clamp(kpi.TotalScope * 100.0 / request.ShiftTarget, 0.0, 999.9), 1)
            : 0.0;

        var machineSummaries = new List<ReportMachineSummary>(unitsByMachine.Count);
        foreach ((string machine, List<UnitRecord> machineUnits) in unitsByMachine.OrderBy(kvp => kvp.Key, StringComparer.OrdinalIgnoreCase))
        {
            UnitStatisticsResult mStats = _statisticsService.GetUnitStatistics(
                machineUnits,
                UnitStatusFilter.All,
                threshold,
                displayFilter: null,
                streakSourceUnits: null);

            double mFpy = mStats.TotalScope > 0
                ? Math.Round(mStats.ScopeOkCount * 100.0 / mStats.TotalScope, 2)
                : 0.0;

            machineSummaries.Add(new ReportMachineSummary
            {
                Machine = machine,
                TotalUnits = mStats.TotalScope,
                OkCount = mStats.ScopeOkCount,
                NgCount = mStats.ScopeNgCount,
                FpyPercent = mFpy,
                NgRatePercent = mStats.ScopeNgRate,
                Xylv = mStats.ScopeXylv,
                PowerOn = mStats.ScopePowerOn,
                PowerOff = mStats.ScopePowerOff,
                Flicker = mStats.ScopeFlicker
            });
        }

        ParetoChartData pareto = _statisticsService.GetParetoChartData(
            windowUnits,
            PmntGroupFilter.All,
            DefectFilterType.All,
            topN: 15);

        HourlyTrendData hourly = _statisticsService.GetHourlyTrendData(
            windowUnits,
            request.DayShiftStartHour,
            request.DayShiftStartMinute,
            request.NightShiftStartHour,
            request.NightShiftStartMinute);

        AoiSpatialHeatmapResult heatmap = AoiSpatialHeatmapResult.Empty;
        if (windowUnits.Count > 0)
        {
            var snapshots = new List<AoiHeatmapPanelSnapshot>(windowUnits.Count);
            foreach (UnitRecord unit in windowUnits)
            {
                if (unit.HasAoiOrUnloadData || unit.AoiDefects.Count > 0 || unit.AoiAbnormalKind != AoiAbnormalKind.None)
                {
                    snapshots.Add(AoiHeatmapPanelSnapshot.FromUnit(unit));
                }
            }

            if (snapshots.Count > 0)
            {
                heatmap = _heatmapBuilder.Build(snapshots, filter: null, columns: 32, rows: 18);
            }
        }

        IReadOnlyList<string> spcParams = request.SpcParameters is { Count: > 0 }
            ? request.SpcParameters
            : DefaultSpcParameters;
        var spcRows = new List<ReportSpcSummaryRow>();
        if (windowUnits.Count > 0 && request.MesRecords is { Count: > 0 })
        {
            foreach (string paramName in spcParams)
            {
                if (string.IsNullOrWhiteSpace(paramName))
                    continue;

                SpcHistogramData spc = _statisticsService.GetSpcHistogramData(
                    windowUnits,
                    paramName,
                    request.MesRecords);

                if (spc.Metrics.TotalCount <= 0)
                    continue;

                spcRows.Add(new ReportSpcSummaryRow
                {
                    ParameterName = spc.ParameterName,
                    TotalCount = spc.Metrics.TotalCount,
                    Mean = spc.Metrics.Mean,
                    StdDev = spc.Metrics.StdDev,
                    Min = spc.Metrics.Min,
                    Max = spc.Metrics.Max,
                    Lsl = spc.Metrics.Lsl,
                    Usl = spc.Metrics.Usl,
                    Cp = spc.Metrics.Cp,
                    Cpk = spc.Metrics.Cpk,
                    InSpecCount = spc.Metrics.InSpecCount,
                    OutOfSpecCount = spc.Metrics.OutOfSpecCount,
                    SpecDisplay = spc.SpecDisplay
                });
            }
        }

        ngUnits.Sort(static (a, b) => Nullable.Compare(b.Timestamp, a.Timestamp));
        IReadOnlyList<UnitRecord> ngSample = ngUnits.Count <= MaxNgSampleRows
            ? ngUnits
            : ngUnits.Take(MaxNgSampleRows).ToArray();

        return new ShiftReportSummary
        {
            PeriodKind = request.PeriodKind,
            ReportKey = request.ReportKey,
            Title = string.IsNullOrWhiteSpace(request.Title) ? request.ReportKey : request.Title,
            ShiftName = string.IsNullOrWhiteSpace(request.ShiftName) ? request.PeriodKind.ToString().ToUpperInvariant() : request.ShiftName,
            ProductionDate = request.ProductionDate,
            WindowStart = request.WindowStart,
            WindowEnd = request.WindowEnd,
            GeneratedAtLocal = request.GeneratedAtLocal == default ? DateTime.Now : request.GeneratedAtLocal,
            FilterSummary = string.IsNullOrWhiteSpace(request.FilterSummary) ? "All" : request.FilterSummary,
            ShiftTarget = request.ShiftTarget,
            ShiftTargetProgressPercent = targetProgress,
            ConsecutiveNgThreshold = threshold,
            Kpi = kpi,
            FpyPercent = fpyPercent,
            Machines = machineSummaries,
            Pareto = pareto,
            HourlyTrend = hourly,
            AoiHeatmap = heatmap,
            SpcSummaries = spcRows,
            NgUnitsSample = ngSample,
            TotalNgUnitsInPeriod = ngUnits.Count
        };
    }

    public string BuildHtmlReport(ShiftReportSummary summary, string languageCode = "en")
    {
        ArgumentNullException.ThrowIfNull(summary);

        ReportLabels labels = ReportLabels.ForLanguage(languageCode);
        var sb = new StringBuilder(32_768);

        string docLang = languageCode?.Trim().ToLowerInvariant() switch
        {
            "vi" => "vi",
            "zh" => "zh-CN",
            _ => "en"
        };

        sb.AppendLine("<!DOCTYPE html>");
        sb.Append("<html lang=\"").Append(docLang).AppendLine("\">");
        sb.AppendLine("<head>");
        sb.AppendLine("<meta charset=\"utf-8\">");
        sb.AppendLine("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1.0\">");
        sb.Append("<title>").Append(H(summary.Title)).AppendLine("</title>");
        AppendStyles(sb);
        sb.AppendLine("</head>");
        sb.AppendLine("<body>");

        // Interactive toolbar hidden during print/PDF export
        sb.AppendLine("<div class=\"toolbar no-print\">");
        sb.Append("  <div class=\"toolbar-meta\">").Append(H(summary.ReportKey)).Append(" &bull; ").Append(H(summary.ProductionDate)).AppendLine("</div>");
        sb.Append("  <button type=\"button\" class=\"print-btn\" onclick=\"window.print()\">").Append(H(labels.PrintPdfButton)).AppendLine("</button>");
        sb.AppendLine("</div>");

        sb.AppendLine("<div class=\"container\">");
        AppendHeader(sb, summary, labels);
        AppendKpiGrid(sb, summary, labels);

        // SVG Charts Section
        sb.AppendLine("<div class=\"chart-row\">");
        sb.AppendLine("  <section class=\"card chart-card\">");
        sb.Append("    <h2>").Append(H(labels.HourlyChartTitle)).AppendLine("</h2>");
        AppendHourlySvg(sb, summary.HourlyTrend);
        sb.AppendLine("  </section>");

        sb.AppendLine("  <section class=\"card chart-card\">");
        sb.Append("    <h2>").Append(H(labels.ParetoChartTitle)).AppendLine("</h2>");
        AppendParetoSvg(sb, summary.Pareto);
        sb.AppendLine("  </section>");
        sb.AppendLine("</div>");

        // AOI 32x18 Spatial Heatmap SVG + Summary
        sb.AppendLine("<section class=\"card section-gap\">");
        sb.Append("  <h2>").Append(H(labels.AoiHeatmapTitle)).AppendLine("</h2>");
        AppendAoiHeatmapSection(sb, summary.AoiHeatmap, labels);
        sb.AppendLine("</section>");

        // Machine Breakdown Table
        sb.AppendLine("<section class=\"card section-gap\">");
        sb.Append("  <h2>").Append(H(labels.MachineTableTitle)).AppendLine("</h2>");
        AppendMachineTable(sb, summary.Machines, labels);
        sb.AppendLine("</section>");

        // Top Defect PMNTs Table
        if (summary.Pareto.Items.Count > 0)
        {
            sb.AppendLine("<section class=\"card section-gap\">");
            sb.Append("  <h2>").Append(H(labels.ParetoTableTitle)).AppendLine("</h2>");
            AppendParetoTable(sb, summary.Pareto, labels);
            sb.AppendLine("</section>");
        }

        // Optical SPC Process Capability Table
        if (summary.SpcSummaries.Count > 0)
        {
            sb.AppendLine("<section class=\"card section-gap\">");
            sb.Append("  <h2>").Append(H(labels.SpcTableTitle)).AppendLine("</h2>");
            AppendSpcTable(sb, summary.SpcSummaries, labels);
            sb.AppendLine("</section>");
        }

        // Recent NG Panels Sample
        sb.AppendLine("<section class=\"card section-gap\">");
        sb.Append("  <h2>").Append(H(labels.NgSampleTitle))
          .Append(" (").Append(summary.NgUnitsSample.Count.ToString(CultureInfo.InvariantCulture))
          .Append(" / ").Append(summary.TotalNgUnitsInPeriod.ToString("N0", CultureInfo.InvariantCulture)).AppendLine(")</h2>");
        AppendNgSampleTable(sb, summary.NgUnitsSample, labels);
        sb.AppendLine("</section>");

        sb.AppendLine("</div>");
        sb.AppendLine("</body>");
        sb.AppendLine("</html>");
        return sb.ToString();
    }

    public string BuildCsvSummary(ShiftReportSummary summary, string languageCode = "en")
    {
        ArgumentNullException.ThrowIfNull(summary);

        _ = languageCode;
        var sb = new StringBuilder(16_384);

        sb.AppendLine("\"[SUMMARY]\"");
        WriteCsvRow(sb, "ReportKey", "Title", "PeriodKind", "ShiftName", "ProductionDate", "WindowStart", "WindowEnd", "GeneratedAt", "FilterScope", "Total", "OK", "NG", "FPY%", "NGRate%", "ShiftTarget", "TargetProgress%", "Xylv", "PowerOn", "PowerOff", "Flicker");
        WriteCsvRow(
            sb,
            summary.ReportKey,
            summary.Title,
            summary.PeriodKind.ToString(),
            summary.ShiftName,
            summary.ProductionDate,
            summary.WindowStart.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            summary.WindowEnd.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            summary.GeneratedAtLocal.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            summary.FilterSummary,
            summary.Kpi.TotalScope.ToString(CultureInfo.InvariantCulture),
            summary.Kpi.ScopeOkCount.ToString(CultureInfo.InvariantCulture),
            summary.Kpi.ScopeNgCount.ToString(CultureInfo.InvariantCulture),
            summary.FpyPercent.ToString("F2", CultureInfo.InvariantCulture),
            summary.Kpi.ScopeNgRate.ToString("F2", CultureInfo.InvariantCulture),
            summary.ShiftTarget.ToString(CultureInfo.InvariantCulture),
            summary.ShiftTargetProgressPercent.ToString("F1", CultureInfo.InvariantCulture),
            summary.Kpi.ScopeXylv.ToString(CultureInfo.InvariantCulture),
            summary.Kpi.ScopePowerOn.ToString(CultureInfo.InvariantCulture),
            summary.Kpi.ScopePowerOff.ToString(CultureInfo.InvariantCulture),
            summary.Kpi.ScopeFlicker.ToString(CultureInfo.InvariantCulture));
        sb.AppendLine();

        sb.AppendLine("\"[MACHINE_BREAKDOWN]\"");
        WriteCsvRow(sb, "Machine", "TotalUnits", "OkCount", "NgCount", "FPY%", "NGRate%", "Xylv", "PowerOn", "PowerOff", "Flicker");
        foreach (ReportMachineSummary m in summary.Machines)
        {
            WriteCsvRow(
                sb,
                m.Machine,
                m.TotalUnits.ToString(CultureInfo.InvariantCulture),
                m.OkCount.ToString(CultureInfo.InvariantCulture),
                m.NgCount.ToString(CultureInfo.InvariantCulture),
                m.FpyPercent.ToString("F2", CultureInfo.InvariantCulture),
                m.NgRatePercent.ToString("F2", CultureInfo.InvariantCulture),
                m.Xylv.ToString(CultureInfo.InvariantCulture),
                m.PowerOn.ToString(CultureInfo.InvariantCulture),
                m.PowerOff.ToString(CultureInfo.InvariantCulture),
                m.Flicker.ToString(CultureInfo.InvariantCulture));
        }
        sb.AppendLine();

        sb.AppendLine("\"[TOP_DEFECT_PMNT]\"");
        WriteCsvRow(sb, "PMNT", "Group", "DefectCount", "Share%", "Cumulative%");
        foreach (ParetoChartItem p in summary.Pareto.Items)
        {
            WriteCsvRow(
                sb,
                p.Label,
                p.Group,
                p.Count.ToString(CultureInfo.InvariantCulture),
                p.Percentage.ToString("F2", CultureInfo.InvariantCulture),
                p.CumulativePercentage.ToString("F2", CultureInfo.InvariantCulture));
        }
        sb.AppendLine();

        sb.AppendLine("\"[HOURLY_TREND]\"");
        WriteCsvRow(sb, "HourStart", "HourLabel", "TotalCount", "OkCount", "NgCount", "FPY%", "NGRate%");
        foreach (HourlyThroughputBucket b in summary.HourlyTrend.Buckets)
        {
            WriteCsvRow(
                sb,
                b.HourStart.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                b.HourLabel,
                b.TotalCount.ToString(CultureInfo.InvariantCulture),
                b.OkCount.ToString(CultureInfo.InvariantCulture),
                b.NgCount.ToString(CultureInfo.InvariantCulture),
                b.FpyPercent.ToString("F2", CultureInfo.InvariantCulture),
                b.NgRatePercent.ToString("F2", CultureInfo.InvariantCulture));
        }
        sb.AppendLine();

        sb.AppendLine("\"[AOI_HEATMAP_SUMMARY]\"");
        WriteCsvRow(sb, "GridColumns", "GridRows", "TotalInputPanels", "PlottedPanels", "TotalPlottedDefects", "HotspotCellCount", "MaxCellPanelCount", "PicAbnormalCount", "AlgAbnormalCount");
        WriteCsvRow(
            sb,
            summary.AoiHeatmap.Columns.ToString(CultureInfo.InvariantCulture),
            summary.AoiHeatmap.Rows.ToString(CultureInfo.InvariantCulture),
            summary.AoiHeatmap.TotalInputPanels.ToString(CultureInfo.InvariantCulture),
            summary.AoiHeatmap.PlottedPanels.ToString(CultureInfo.InvariantCulture),
            summary.AoiHeatmap.TotalPlottedDefects.ToString(CultureInfo.InvariantCulture),
            summary.AoiHeatmap.HotspotCellCount.ToString(CultureInfo.InvariantCulture),
            summary.AoiHeatmap.MaxCellPanelCount.ToString(CultureInfo.InvariantCulture),
            summary.AoiHeatmap.PicAbnormalCount.ToString(CultureInfo.InvariantCulture),
            summary.AoiHeatmap.AlgAbnormalCount.ToString(CultureInfo.InvariantCulture));
        sb.AppendLine();

        sb.AppendLine("\"[SPC_CAPABILITY]\"");
        WriteCsvRow(sb, "Parameter", "Samples", "Spec", "Mean", "StdDev", "Min", "Max", "Cp", "Cpk", "InSpec", "OutOfSpec");
        foreach (ReportSpcSummaryRow spc in summary.SpcSummaries)
        {
            WriteCsvRow(
                sb,
                spc.ParameterName,
                spc.TotalCount.ToString(CultureInfo.InvariantCulture),
                spc.SpecDisplay,
                spc.Mean.ToString("F4", CultureInfo.InvariantCulture),
                spc.StdDev.ToString("F4", CultureInfo.InvariantCulture),
                spc.Min.ToString("F4", CultureInfo.InvariantCulture),
                spc.Max.ToString("F4", CultureInfo.InvariantCulture),
                spc.Cp?.ToString("F3", CultureInfo.InvariantCulture) ?? string.Empty,
                spc.Cpk?.ToString("F3", CultureInfo.InvariantCulture) ?? string.Empty,
                spc.InSpecCount.ToString(CultureInfo.InvariantCulture),
                spc.OutOfSpecCount.ToString(CultureInfo.InvariantCulture));
        }
        sb.AppendLine();

        sb.AppendLine("\"[NG_UNITS_SAMPLE]\"");
        WriteCsvRow(sb, "Timestamp", "Source", "PMNT", "PanelName", "BluName", "Errors", "AoiDefectCode", "AoiResult", "AoiWorkStation");
        foreach (UnitRecord u in summary.NgUnitsSample)
        {
            WriteCsvRow(
                sb,
                u.Timestamp?.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) ?? string.Empty,
                u.Source,
                u.Pmnt,
                u.PanelName,
                u.BluName,
                u.Errors is { Count: > 0 } ? string.Join(" | ", u.Errors) : string.Empty,
                u.AoiDefectCode,
                u.AoiResult,
                u.AoiWorkStation);
        }

        return sb.ToString();
    }

    public string ResolveReportDirectory(
        string appRootDir,
        string? configuredDirectory,
        out bool redirectedToLocalAppData)
    {
        if (!string.IsNullOrWhiteSpace(configuredDirectory) &&
            TryValidateLocalWritableDirectory(configuredDirectory, out string? fullConfigured))
        {
            redirectedToLocalAppData = false;
            return fullConfigured!;
        }

        if (TryValidateLocalWritableDirectory(appRootDir, out string? safeRoot))
        {
            // Reuse SqliteHistoryStore symlink/reparse & network drive guards to ensure appRoot is strictly local and safe.
            _ = SqliteHistoryStore.ResolveDatabasePath(safeRoot!, out bool dbRedirected);
            if (!dbRedirected)
            {
                string candidateReports = Path.Combine(safeRoot!, "reports");
                if (TryValidateLocalWritableDirectory(candidateReports, out string? validatedReports))
                {
                    redirectedToLocalAppData = false;
                    return validatedReports!;
                }
            }
        }

        redirectedToLocalAppData = true;
        return GetLocalAppDataReportsDirectory();
    }

    public async Task<ShiftReportSaveResult> SaveReportAsync(
        ShiftReportSummary summary,
        string directory,
        string? baseFileNameWithoutExtension = null,
        bool writeHtml = true,
        bool writeCsv = true,
        string languageCode = "en",
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(summary);
        ct.ThrowIfCancellationRequested();

        if (!TryValidateSafeFileSystemPath(directory, allowExistingReparse: false, out string? fullDirectory))
            throw new ArgumentException("Unsafe or invalid report directory path.", nameof(directory));

        string baseName = string.IsNullOrWhiteSpace(baseFileNameWithoutExtension)
            ? summary.ReportKey
            : baseFileNameWithoutExtension.Trim();

        if (!SecurityPathValidator.IsSafeIdentifierToken(baseName))
            throw new ArgumentException("Unsafe report base file name.", nameof(baseFileNameWithoutExtension));

        Directory.CreateDirectory(fullDirectory!);

        string? htmlPath = null;
        string? csvPath = null;

        if (writeHtml)
        {
            string candidate = Path.Combine(fullDirectory!, $"{baseName}.html");
            if (!SecurityPathValidator.IsPathWithinRoot(fullDirectory!, candidate))
                throw new ArgumentException("Report HTML path escaped target directory.", nameof(baseFileNameWithoutExtension));

            string htmlContent = BuildHtmlReport(summary, languageCode);
            await WriteTextAtomicAsync(candidate, htmlContent, emitBom: false, ct).ConfigureAwait(false);
            htmlPath = candidate;
        }

        if (writeCsv)
        {
            string candidate = Path.Combine(fullDirectory!, $"{baseName}.csv");
            if (!SecurityPathValidator.IsPathWithinRoot(fullDirectory!, candidate))
                throw new ArgumentException("Report CSV path escaped target directory.", nameof(baseFileNameWithoutExtension));

            string csvContent = BuildCsvSummary(summary, languageCode);
            await WriteTextAtomicAsync(candidate, csvContent, emitBom: true, ct).ConfigureAwait(false);
            csvPath = candidate;
        }

        return new ShiftReportSaveResult(htmlPath, csvPath);
    }

    public async Task SaveSingleReportFileAsync(
        ShiftReportSummary summary,
        string filePath,
        string languageCode = "en",
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(summary);
        ct.ThrowIfCancellationRequested();

        if (!TryValidateSafeFileSystemPath(filePath, allowExistingReparse: false, out string? fullFilePath))
            throw new ArgumentException("Unsafe or invalid report file path.", nameof(filePath));

        string? fileName = Path.GetFileName(fullFilePath);
        if (string.IsNullOrWhiteSpace(fileName) || SecurityPathValidator.IsReservedWindowsDeviceName(fileName))
            throw new ArgumentException("Invalid or reserved Windows report file name.", nameof(filePath));

        string? parentDir = Path.GetDirectoryName(fullFilePath);
        if (!string.IsNullOrWhiteSpace(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        bool isCsv = string.Equals(Path.GetExtension(fullFilePath), ".csv", StringComparison.OrdinalIgnoreCase);
        string content = isCsv
            ? BuildCsvSummary(summary, languageCode)
            : BuildHtmlReport(summary, languageCode);

        await WriteTextAtomicAsync(fullFilePath!, content, emitBom: isCsv, ct).ConfigureAwait(false);
    }

    private void WriteCsvRow(StringBuilder sb, params string?[] fields)
    {
        for (int i = 0; i < fields.Length; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }

            string safe = _exportService.ConvertToSafeCsvText(fields[i]);
            sb.Append('"').Append(safe.Replace("\"", "\"\"", StringComparison.Ordinal)).Append('"');
        }

        sb.AppendLine();
    }

    private static async Task WriteTextAtomicAsync(
        string destinationPath,
        string content,
        bool emitBom,
        CancellationToken ct)
    {
        string tempPath = $"{destinationPath}.{Guid.NewGuid():N}.tmp";
        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: emitBom);

        try
        {
            await File.WriteAllTextAsync(tempPath, content, encoding, ct).ConfigureAwait(false);
            FileIoRetryHelper.MoveFileWithRetry(tempPath, destinationPath, overwrite: true, cancellationToken: ct);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
            }

            throw;
        }
    }

    private static bool TryValidateLocalWritableDirectory(string? candidateDir, out string? fullPath)
    {
        fullPath = null;
        if (!TryValidateSafeFileSystemPath(candidateDir, allowExistingReparse: false, out string? normalized))
            return false;

        string? pathRoot = Path.GetPathRoot(normalized!);
        if (string.IsNullOrWhiteSpace(pathRoot) || !Directory.Exists(pathRoot))
            return false;

        try
        {
            if (SqliteHistoryStore.IsDisallowedDriveType(new DriveInfo(pathRoot).DriveType))
                return false;
        }
        catch
        {
            return false;
        }

        if (HasUnsafeReparsePointInExistingHierarchy(normalized!))
            return false;

        if (!CanWriteNearestExistingDirectory(normalized!))
            return false;

        fullPath = normalized;
        return true;
    }

    private static bool TryValidateSafeFileSystemPath(
        string? rawPath,
        bool allowExistingReparse,
        out string? fullPath)
    {
        fullPath = null;
        if (string.IsNullOrWhiteSpace(rawPath) || SecurityPathValidator.HasUnsafePathChars(rawPath))
            return false;

        string trimmed = rawPath.Trim();
        if (SecurityPathValidator.IsDeviceNamespacePrefix(trimmed) ||
            SecurityPathValidator.ContainsRelativeTraversalSegment(trimmed) ||
            SecurityPathValidator.IsUncLikePath(trimmed))
        {
            return false;
        }

        // Reject NTFS Alternate Data Streams (any colon outside drive prefix e.g. "C:\foo:ads")
        if (trimmed.IndexOf(':', 2) >= 0)
            return false;

        if (!Path.IsPathFullyQualified(trimmed))
            return false;

        try
        {
            string normalized = Path.GetFullPath(trimmed).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (normalized.Length == 2 && normalized[1] == ':')
            {
                normalized += Path.DirectorySeparatorChar;
            }

            if (!allowExistingReparse && Directory.Exists(normalized) && HasUnsafeReparsePoint(normalized))
                return false;

            fullPath = normalized;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool HasUnsafeReparsePointInExistingHierarchy(string directoryPath)
    {
        string? current = directoryPath;
        while (!string.IsNullOrEmpty(current))
        {
            if (Directory.Exists(current) && HasUnsafeReparsePoint(current))
                return true;

            string? parent = Path.GetDirectoryName(current);
            if (string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                break;

            current = parent;
        }

        return false;
    }

    private static bool HasUnsafeReparsePoint(string directoryPath)
    {
        try
        {
            if ((File.GetAttributes(directoryPath) & FileAttributes.ReparsePoint) == 0)
                return false;

            var info = new DirectoryInfo(directoryPath);
            string? rawTarget = info.LinkTarget;
            if (!string.IsNullOrWhiteSpace(rawTarget))
            {
                string t = rawTarget.Trim();
                if (SecurityPathValidator.HasUnsafePathChars(t) ||
                    SecurityPathValidator.IsUncLikePath(t) ||
                    SecurityPathValidator.IsDeviceNamespacePrefix(t) ||
                    SecurityPathValidator.ContainsRelativeTraversalSegment(t))
                {
                    return true;
                }
            }

            FileSystemInfo? resolved = info.ResolveLinkTarget(returnFinalTarget: false);
            if (resolved is not null &&
                (SecurityPathValidator.IsUncLikePath(resolved.FullName) ||
                 SecurityPathValidator.IsDeviceNamespacePrefix(resolved.FullName)))
            {
                return true;
            }

            return false;
        }
        catch
        {
            return true;
        }
    }

    private static bool CanWriteNearestExistingDirectory(string targetDir)
    {
        string? current = targetDir;
        while (!string.IsNullOrEmpty(current))
        {
            if (Directory.Exists(current))
                return ProbeDirectoryWriteAccess(current);

            string? parent = Path.GetDirectoryName(current);
            if (string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                break;

            current = parent;
        }

        return false;
    }

    private static bool ProbeDirectoryWriteAccess(string directoryPath)
    {
        string probePath = Path.Combine(directoryPath, $".otp-report-probe-{Guid.NewGuid():N}.tmp");
        try
        {
            using var fs = new FileStream(
                probePath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 1,
                FileOptions.DeleteOnClose);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string GetLocalAppDataReportsDirectory()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
        {
            localAppData = Path.GetTempPath();
        }

        return Path.Combine(localAppData, "OTPSoftware", "reports");
    }

    private static string H(string? value) =>
        WebUtility.HtmlEncode(value ?? string.Empty);

    private static void AppendStyles(StringBuilder sb)
    {
        sb.AppendLine("""
<style>
  :root {
    --bg: #f8fafc;
    --card: #ffffff;
    --border: #cbd5e1;
    --text: #0f172a;
    --muted: #475569;
    --accent: #2563eb;
    --ok: #10b981;
    --ng: #ef4444;
    --warn: #f59e0b;
  }
  * { box-sizing: border-box; }
  body { margin: 0; font-family: "Segoe UI", system-ui, -apple-system, sans-serif; background: var(--bg); color: var(--text); font-size: 13px; line-height: 1.45; }
  .toolbar { position: sticky; top: 0; z-index: 10; display: flex; justify-content: space-between; align-items: center; padding: 10px 24px; background: #0f172a; color: #f8fafc; box-shadow: 0 2px 8px rgba(15,23,42,0.2); }
  .toolbar-meta { font-weight: 600; font-size: 13px; color: #cbd5e1; }
  .print-btn { background: #3b82f6; color: #fff; border: none; border-radius: 6px; padding: 7px 14px; font-weight: 600; cursor: pointer; font-size: 13px; }
  .print-btn:hover { background: #2563eb; }
  .container { max-width: 1200px; margin: 18px auto 32px; padding: 0 18px; }
  .report-header { background: linear-gradient(135deg, #0f172a, #1e293b); color: #f8fafc; border-radius: 10px; padding: 18px 22px; display: flex; justify-content: space-between; flex-wrap: wrap; gap: 12px; }
  .report-header h1 { margin: 0 0 6px; font-size: 20px; }
  .meta-line { color: #cbd5e1; font-size: 12px; }
  .badge { display: inline-block; padding: 3px 10px; border-radius: 999px; background: #1d4ed8; color: #fff; font-weight: 600; font-size: 11px; text-transform: uppercase; letter-spacing: 0.04em; }
  .kpi-grid { display: grid; grid-template-columns: repeat(5, minmax(0, 1fr)); gap: 12px; margin-top: 14px; }
  .card { background: var(--card); border: 1px solid var(--border); border-radius: 8px; padding: 14px 16px; }
  .kpi-label { font-size: 11px; text-transform: uppercase; letter-spacing: 0.04em; color: var(--muted); font-weight: 700; }
  .kpi-value { font-size: 24px; font-weight: 700; margin-top: 4px; }
  .kpi-sub { font-size: 11.5px; color: var(--muted); margin-top: 2px; }
  .ok-text { color: #059669; }
  .ng-text { color: #dc2626; }
  .chart-row { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 12px; margin-top: 14px; }
  .chart-card svg, .heatmap-svg { width: 100%; height: auto; display: block; }
  .section-gap { margin-top: 14px; }
  h2 { margin: 0 0 10px; font-size: 14px; font-weight: 700; color: #1e293b; border-bottom: 1px solid #e2e8f0; padding-bottom: 6px; }
  table { width: 100%; border-collapse: collapse; font-size: 12px; }
  th, td { border-bottom: 1px solid #e2e8f0; padding: 6px 8px; text-align: left; }
  th { background: #f1f5f9; font-weight: 700; color: #334155; }
  td.num, th.num { text-align: right; font-variant-numeric: tabular-nums; }
  .empty-note { color: var(--muted); font-style: italic; padding: 12px 0; }
  @page { size: A4 landscape; margin: 10mm; }
  @media print {
    body { background: #fff; font-size: 11px; }
    .no-print { display: none !important; }
    .container { max-width: 100%; margin: 0; padding: 0; }
    .card, .report-header { break-inside: avoid; page-break-inside: avoid; }
    .chart-row { grid-template-columns: 1fr 1fr; }
  }
</style>
""");
    }

    private static void AppendHeader(StringBuilder sb, ShiftReportSummary summary, ReportLabels labels)
    {
        sb.AppendLine("<header class=\"report-header\">");
        sb.AppendLine("  <div>");
        sb.Append("    <span class=\"badge\">").Append(H(summary.PeriodKind == ReportPeriodKind.Daily ? labels.DailyBadge : labels.ShiftBadge)).Append(" &bull; ").Append(H(summary.ShiftName)).AppendLine("</span>");
        sb.Append("    <h1>").Append(H(summary.Title)).AppendLine("</h1>");
        sb.Append("    <div class=\"meta-line\">")
          .Append(H(labels.WindowLabel)).Append(": ")
          .Append(summary.WindowStart.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))
          .Append(" &ndash; ")
          .Append(summary.WindowEnd.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))
          .Append(" &bull; ").Append(H(labels.FilterLabel)).Append(": ").Append(H(summary.FilterSummary))
          .AppendLine("</div>");
        sb.AppendLine("  </div>");
        sb.AppendLine("  <div style=\"text-align:right;\">");
        sb.Append("    <div class=\"meta-line\">").Append(H(labels.ReportKeyLabel)).Append(": <strong>").Append(H(summary.ReportKey)).AppendLine("</strong></div>");
        sb.Append("    <div class=\"meta-line\">").Append(H(labels.GeneratedLabel)).Append(": ")
          .Append(summary.GeneratedAtLocal.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)).AppendLine("</div>");
        sb.AppendLine("  </div>");
        sb.AppendLine("</header>");
    }

    private static void AppendKpiGrid(StringBuilder sb, ShiftReportSummary summary, ReportLabels labels)
    {
        sb.AppendLine("<div class=\"kpi-grid\">");
        AppendKpiCard(sb, labels.TotalLabel, summary.Kpi.TotalScope.ToString("N0", CultureInfo.InvariantCulture), $"{summary.Machines.Count} {labels.MachinesUnit}", null);
        AppendKpiCard(sb, labels.OkFpyLabel, summary.Kpi.ScopeOkCount.ToString("N0", CultureInfo.InvariantCulture), $"FPY {summary.FpyPercent:F2}%", "ok-text");
        AppendKpiCard(sb, labels.NgRateLabel, summary.Kpi.ScopeNgCount.ToString("N0", CultureInfo.InvariantCulture), $"NG {summary.Kpi.ScopeNgRate:F2}%", "ng-text");
        AppendKpiCard(sb, labels.TargetLabel, $"{summary.ShiftTargetProgressPercent:F1}%", $"{summary.Kpi.TotalScope:N0} / {summary.ShiftTarget:N0}", null);
        AppendKpiCard(
            sb,
            labels.DefectBreakdownLabel,
            (summary.Kpi.ScopeXylv + summary.Kpi.ScopePowerOn + summary.Kpi.ScopePowerOff + summary.Kpi.ScopeFlicker).ToString("N0", CultureInfo.InvariantCulture),
            $"XY:{summary.Kpi.ScopeXylv} ON:{summary.Kpi.ScopePowerOn} OFF:{summary.Kpi.ScopePowerOff} FLK:{summary.Kpi.ScopeFlicker}",
            null);
        sb.AppendLine("</div>");
    }

    private static void AppendKpiCard(StringBuilder sb, string label, string value, string sub, string? valueCssClass)
    {
        sb.AppendLine("  <div class=\"card\">");
        sb.Append("    <div class=\"kpi-label\">").Append(H(label)).AppendLine("</div>");
        sb.Append("    <div class=\"kpi-value ").Append(valueCssClass ?? string.Empty).Append("\">").Append(H(value)).AppendLine("</div>");
        sb.Append("    <div class=\"kpi-sub\">").Append(H(sub)).AppendLine("</div>");
        sb.AppendLine("  </div>");
    }

    private static void AppendHourlySvg(StringBuilder sb, HourlyTrendData hourly)
    {
        if (hourly.Buckets.Count == 0)
        {
            sb.AppendLine("    <div class=\"empty-note\">No hourly throughput data.</div>");
            return;
        }

        const int w = 560;
        const int h = 210;
        const int padL = 36;
        const int padR = 36;
        const int padT = 18;
        const int padB = 34;
        int plotW = w - padL - padR;
        int plotH = h - padT - padB;
        int count = hourly.Buckets.Count;
        double slotW = (double)plotW / count;
        double barW = Math.Max(6, slotW * 0.62);
        int maxTotal = Math.Max(1, hourly.MaxHourlyTotal);
        double maxNgPct = Math.Max(5.0, hourly.MaxNgRatePercent);

        sb.Append("<svg viewBox=\"0 0 ").Append(w).Append(' ').Append(h).AppendLine("\" role=\"img\" aria-label=\"Hourly Throughput Chart\">");
        sb.Append("  <rect x=\"0\" y=\"0\" width=\"").Append(w).Append("\" height=\"").Append(h).AppendLine("\" fill=\"#ffffff\"/>");
        sb.Append("  <line x1=\"").Append(padL).Append("\" y1=\"").Append(padT + plotH).Append("\" x2=\"").Append(padL + plotW).Append("\" y2=\"").Append(padT + plotH).AppendLine("\" stroke=\"#94a3b8\" stroke-width=\"1\"/>");

        var ngLinePoints = new StringBuilder();
        for (int i = 0; i < count; i++)
        {
            HourlyThroughputBucket b = hourly.Buckets[i];
            double cx = padL + i * slotW + slotW / 2.0;
            double totalH = b.TotalCount * (double)plotH / maxTotal;
            double ngH = b.NgCount * (double)plotH / maxTotal;
            double okH = Math.Max(0, totalH - ngH);
            double x = cx - barW / 2.0;
            double yOk = padT + plotH - okH - ngH;
            double yNg = padT + plotH - ngH;

            sb.AppendFormat(CultureInfo.InvariantCulture, "  <rect x=\"{0:F1}\" y=\"{1:F1}\" width=\"{2:F1}\" height=\"{3:F1}\" fill=\"#10b981\" rx=\"1\"/>\n", x, yOk, barW, okH);
            if (ngH > 0.5)
            {
                sb.AppendFormat(CultureInfo.InvariantCulture, "  <rect x=\"{0:F1}\" y=\"{1:F1}\" width=\"{2:F1}\" height=\"{3:F1}\" fill=\"#ef4444\"/>\n", x, yNg, barW, ngH);
            }

            double ny = padT + plotH - (Math.Clamp(b.NgRatePercent / maxNgPct, 0.0, 1.0) * plotH);
            if (i > 0) ngLinePoints.Append(' ');
            ngLinePoints.AppendFormat(CultureInfo.InvariantCulture, "{0:F1},{1:F1}", cx, ny);

            if (count <= 14 || i % 2 == 0)
            {
                string shortLbl = b.HourLabel.Length > 5 ? b.HourLabel[^5..] : b.HourLabel;
                sb.AppendFormat(CultureInfo.InvariantCulture, "  <text x=\"{0:F1}\" y=\"{1}\" font-size=\"9\" text-anchor=\"middle\" fill=\"#475569\">{2}</text>\n", cx, h - 10, H(shortLbl));
            }
        }

        if (ngLinePoints.Length > 0)
        {
            sb.Append("  <polyline fill=\"none\" stroke=\"#f59e0b\" stroke-width=\"2\" points=\"").Append(ngLinePoints).AppendLine("\"/>");
        }

        sb.AppendLine("</svg>");
    }

    private static void AppendParetoSvg(StringBuilder sb, ParetoChartData pareto)
    {
        if (pareto.Items.Count == 0)
        {
            sb.AppendLine("    <div class=\"empty-note\">No PMNT defects recorded in period.</div>");
            return;
        }

        int n = Math.Min(10, pareto.Items.Count);
        const int w = 560;
        const int h = 210;
        const int padL = 36;
        const int padR = 36;
        const int padT = 18;
        const int padB = 40;
        int plotW = w - padL - padR;
        int plotH = h - padT - padB;
        double slotW = (double)plotW / n;
        double barW = Math.Max(8, slotW * 0.58);
        int maxCount = Math.Max(1, pareto.MaxCount);

        sb.Append("<svg viewBox=\"0 0 ").Append(w).Append(' ').Append(h).AppendLine("\" role=\"img\" aria-label=\"Pareto Defect Chart\">");
        sb.Append("  <rect x=\"0\" y=\"0\" width=\"").Append(w).Append("\" height=\"").Append(h).AppendLine("\" fill=\"#ffffff\"/>");
        sb.Append("  <line x1=\"").Append(padL).Append("\" y1=\"").Append(padT + plotH).Append("\" x2=\"").Append(padL + plotW).Append("\" y2=\"").Append(padT + plotH).AppendLine("\" stroke=\"#94a3b8\" stroke-width=\"1\"/>");

        var cumLine = new StringBuilder();
        for (int i = 0; i < n; i++)
        {
            ParetoChartItem item = pareto.Items[i];
            double cx = padL + i * slotW + slotW / 2.0;
            double bh = item.Count * (double)plotH / maxCount;
            double x = cx - barW / 2.0;
            double y = padT + plotH - bh;
            sb.AppendFormat(CultureInfo.InvariantCulture, "  <rect x=\"{0:F1}\" y=\"{1:F1}\" width=\"{2:F1}\" height=\"{3:F1}\" fill=\"#3b82f6\" rx=\"2\"/>\n", x, y, barW, bh);
            sb.AppendFormat(CultureInfo.InvariantCulture, "  <text x=\"{0:F1}\" y=\"{1:F1}\" font-size=\"9\" text-anchor=\"middle\" fill=\"#0f172a\">{2}</text>\n", cx, Math.Max(11, y - 3), item.Count);

            string shortPmnt = item.Label.Length > 9 ? item.Label[..9] : item.Label;
            sb.AppendFormat(CultureInfo.InvariantCulture, "  <text x=\"{0:F1}\" y=\"{1}\" font-size=\"9\" text-anchor=\"middle\" fill=\"#475569\">{2}</text>\n", cx, h - 12, H(shortPmnt));

            double cy = padT + plotH - (Math.Clamp(item.CumulativePercentage / 100.0, 0.0, 1.0) * plotH);
            if (i > 0) cumLine.Append(' ');
            cumLine.AppendFormat(CultureInfo.InvariantCulture, "{0:F1},{1:F1}", cx, cy);
        }

        if (cumLine.Length > 0)
        {
            sb.Append("  <polyline fill=\"none\" stroke=\"#ef4444\" stroke-width=\"2\" points=\"").Append(cumLine).AppendLine("\"/>");
        }

        sb.AppendLine("</svg>");
    }

    private static void AppendAoiHeatmapSection(StringBuilder sb, AoiSpatialHeatmapResult heatmap, ReportLabels labels)
    {
        sb.Append("<div class=\"kpi-sub\" style=\"margin-bottom:8px;\">")
          .Append(H(labels.PlottedPanelsLabel)).Append(": <strong>").Append(heatmap.PlottedPanels.ToString("N0", CultureInfo.InvariantCulture)).Append("</strong> &bull; ")
          .Append(H(labels.DefectsLabel)).Append(": <strong>").Append(heatmap.TotalPlottedDefects.ToString("N0", CultureInfo.InvariantCulture)).Append("</strong> &bull; ")
          .Append(H(labels.HotspotsLabel)).Append(": <strong>").Append(heatmap.HotspotCellCount.ToString("N0", CultureInfo.InvariantCulture)).Append("</strong> &bull; ")
          .Append("PIC Abnormal: <strong>").Append(heatmap.PicAbnormalCount.ToString("N0", CultureInfo.InvariantCulture)).Append("</strong> &bull; ")
          .Append("ALG Abnormal: <strong>").Append(heatmap.AlgAbnormalCount.ToString("N0", CultureInfo.InvariantCulture)).AppendLine("</strong></div>");

        if (heatmap.TotalPlottedDefects == 0 || heatmap.Cells.Count == 0)
        {
            sb.AppendLine("  <div class=\"empty-note\">No AOI spatial defect coordinates recorded in this period.</div>");
            return;
        }

        int cols = Math.Max(1, heatmap.Columns);
        int rows = Math.Max(1, heatmap.Rows);
        const int cellSize = 18;
        int w = cols * cellSize;
        int h = rows * cellSize;
        int maxPanel = Math.Max(1, heatmap.MaxCellPanelCount);

        sb.Append("<svg class=\"heatmap-svg\" viewBox=\"0 0 ").Append(w).Append(' ').Append(h).AppendLine("\" role=\"img\" aria-label=\"AOI Spatial Heatmap\">");
        sb.Append("  <rect x=\"0\" y=\"0\" width=\"").Append(w).Append("\" height=\"").Append(h).AppendLine("\" fill=\"#0f172a\" rx=\"4\"/>");

        foreach (AoiHeatmapCell cell in heatmap.Cells)
        {
            int x = cell.Col * cellSize;
            int y = cell.Row * cellSize;
            if (cell.PanelCount <= 0)
            {
                sb.AppendFormat(CultureInfo.InvariantCulture, "  <rect x=\"{0}\" y=\"{1}\" width=\"{2}\" height=\"{2}\" fill=\"#1e293b\" stroke=\"#0f172a\" stroke-width=\"1\"/>\n", x, y, cellSize);
                continue;
            }

            double ratio = Math.Clamp((double)cell.PanelCount / maxPanel, 0.15, 1.0);
            string fill = ratio >= 0.75 ? "#ef4444" : ratio >= 0.45 ? "#f59e0b" : "#38bdf8";
            string stroke = cell.IsHotspot ? "#ffffff" : "#0f172a";
            double opacity = Math.Round(0.35 + ratio * 0.65, 2);
            sb.AppendFormat(
                CultureInfo.InvariantCulture,
                "  <rect x=\"{0}\" y=\"{1}\" width=\"{2}\" height=\"{2}\" fill=\"{3}\" fill-opacity=\"{4:F2}\" stroke=\"{5}\" stroke-width=\"{6}\"><title>Cell ({7},{8}) Panels:{9} Defects:{10} Code:{11}</title></rect>\n",
                x, y, cellSize, fill, opacity, stroke, cell.IsHotspot ? "1.5" : "1",
                cell.Col + 1, cell.Row + 1, cell.PanelCount, cell.DefectCount, H(cell.TopDefectCode));
        }

        sb.AppendLine("</svg>");
    }

    private static void AppendMachineTable(StringBuilder sb, IReadOnlyList<ReportMachineSummary> machines, ReportLabels labels)
    {
        if (machines.Count == 0)
        {
            sb.AppendLine("  <div class=\"empty-note\">No machine records.</div>");
            return;
        }

        sb.AppendLine("  <table><thead><tr>");
        sb.Append("    <th>").Append(H(labels.ColMachine)).Append("</th><th class=\"num\">").Append(H(labels.ColTotal))
          .Append("</th><th class=\"num\">OK</th><th class=\"num\">NG</th><th class=\"num\">FPY %</th><th class=\"num\">NG %</th>")
          .AppendLine("<th class=\"num\">XY/Lv</th><th class=\"num\">Power ON</th><th class=\"num\">Power OFF</th><th class=\"num\">Flicker</th>");
        sb.AppendLine("  </tr></thead><tbody>");

        foreach (ReportMachineSummary m in machines)
        {
            sb.Append("  <tr><td><strong>").Append(H(m.Machine)).Append("</strong></td>")
              .Append("<td class=\"num\">").Append(m.TotalUnits.ToString("N0", CultureInfo.InvariantCulture)).Append("</td>")
              .Append("<td class=\"num ok-text\">").Append(m.OkCount.ToString("N0", CultureInfo.InvariantCulture)).Append("</td>")
              .Append("<td class=\"num ng-text\">").Append(m.NgCount.ToString("N0", CultureInfo.InvariantCulture)).Append("</td>")
              .Append("<td class=\"num\">").Append(m.FpyPercent.ToString("F2", CultureInfo.InvariantCulture)).Append("%</td>")
              .Append("<td class=\"num\">").Append(m.NgRatePercent.ToString("F2", CultureInfo.InvariantCulture)).Append("%</td>")
              .Append("<td class=\"num\">").Append(m.Xylv).Append("</td>")
              .Append("<td class=\"num\">").Append(m.PowerOn).Append("</td>")
              .Append("<td class=\"num\">").Append(m.PowerOff).Append("</td>")
              .Append("<td class=\"num\">").Append(m.Flicker).AppendLine("</td></tr>");
        }

        sb.AppendLine("  </tbody></table>");
    }

    private static void AppendParetoTable(StringBuilder sb, ParetoChartData pareto, ReportLabels labels)
    {
        sb.AppendLine("  <table><thead><tr>");
        sb.Append("    <th>#</th><th>PMNT</th><th>").Append(H(labels.ColGroup)).Append("</th><th class=\"num\">").Append(H(labels.ColCount))
          .Append("</th><th class=\"num\">%</th><th class=\"num\">").Append(H(labels.ColCumulative)).AppendLine(" %</th>");
        sb.AppendLine("  </tr></thead><tbody>");

        for (int i = 0; i < pareto.Items.Count; i++)
        {
            ParetoChartItem p = pareto.Items[i];
            sb.Append("  <tr><td>").Append(i + 1).Append("</td><td>").Append(H(p.Label)).Append("</td><td>").Append(H(p.Group))
              .Append("</td><td class=\"num\">").Append(p.Count.ToString("N0", CultureInfo.InvariantCulture))
              .Append("</td><td class=\"num\">").Append(p.Percentage.ToString("F2", CultureInfo.InvariantCulture))
              .Append("%</td><td class=\"num\">").Append(p.CumulativePercentage.ToString("F2", CultureInfo.InvariantCulture)).AppendLine("%</td></tr>");
        }

        sb.AppendLine("  </tbody></table>");
    }

    private static void AppendSpcTable(StringBuilder sb, IReadOnlyList<ReportSpcSummaryRow> spcRows, ReportLabels labels)
    {
        sb.AppendLine("  <table><thead><tr>");
        sb.Append("    <th>").Append(H(labels.ColParameter)).Append("</th><th class=\"num\">").Append(H(labels.ColSamples))
          .Append("</th><th>Spec</th><th class=\"num\">Mean</th><th class=\"num\">StdDev</th><th class=\"num\">Min</th><th class=\"num\">Max</th><th class=\"num\">Cp</th><th class=\"num\">Cpk</th><th class=\"num\">OOS</th>")
          .AppendLine();
        sb.AppendLine("  </tr></thead><tbody>");

        foreach (ReportSpcSummaryRow r in spcRows)
        {
            sb.Append("  <tr><td><strong>").Append(H(r.ParameterName)).Append("</strong></td>")
              .Append("<td class=\"num\">").Append(r.TotalCount.ToString("N0", CultureInfo.InvariantCulture)).Append("</td>")
              .Append("<td>").Append(H(r.SpecDisplay)).Append("</td>")
              .Append("<td class=\"num\">").Append(r.Mean.ToString("F3", CultureInfo.InvariantCulture)).Append("</td>")
              .Append("<td class=\"num\">").Append(r.StdDev.ToString("F3", CultureInfo.InvariantCulture)).Append("</td>")
              .Append("<td class=\"num\">").Append(r.Min.ToString("F3", CultureInfo.InvariantCulture)).Append("</td>")
              .Append("<td class=\"num\">").Append(r.Max.ToString("F3", CultureInfo.InvariantCulture)).Append("</td>")
              .Append("<td class=\"num\">").Append(r.Cp?.ToString("F3", CultureInfo.InvariantCulture) ?? "-").Append("</td>")
              .Append("<td class=\"num\">").Append(r.Cpk?.ToString("F3", CultureInfo.InvariantCulture) ?? "-").Append("</td>")
              .Append("<td class=\"num\">").Append(r.OutOfSpecCount).AppendLine("</td></tr>");
        }

        sb.AppendLine("  </tbody></table>");
    }

    private static void AppendNgSampleTable(StringBuilder sb, IReadOnlyList<UnitRecord> units, ReportLabels labels)
    {
        if (units.Count == 0)
        {
            sb.AppendLine("  <div class=\"empty-note\">No NG panels in this period.</div>");
            return;
        }

        sb.AppendLine("  <table><thead><tr>");
        sb.Append("    <th>").Append(H(labels.ColTime)).Append("</th><th>").Append(H(labels.ColMachine))
          .Append("</th><th>PMNT</th><th>Panel</th><th>BLU</th><th>").Append(H(labels.ColErrors))
          .AppendLine("</th><th>AOI</th>");
        sb.AppendLine("  </tr></thead><tbody>");

        foreach (UnitRecord u in units)
        {
            string errStr = u.Errors is { Count: > 0 } ? string.Join(", ", u.Errors) : string.Empty;
            string aoiStr = string.IsNullOrWhiteSpace(u.AoiDefectCode) ? u.AoiResult : u.AoiDefectCode;
            sb.Append("  <tr><td>").Append(u.Timestamp?.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) ?? string.Empty).Append("</td>")
              .Append("<td>").Append(H(u.Source)).Append("</td>")
              .Append("<td>").Append(H(u.Pmnt)).Append("</td>")
              .Append("<td>").Append(H(u.PanelName)).Append("</td>")
              .Append("<td>").Append(H(u.BluName)).Append("</td>")
              .Append("<td class=\"ng-text\">").Append(H(errStr)).Append("</td>")
              .Append("<td>").Append(H(aoiStr)).AppendLine("</td></tr>");
        }

        sb.AppendLine("  </tbody></table>");
    }

    private sealed record ReportLabels(
        string PrintPdfButton,
        string ShiftBadge,
        string DailyBadge,
        string WindowLabel,
        string FilterLabel,
        string ReportKeyLabel,
        string GeneratedLabel,
        string TotalLabel,
        string MachinesUnit,
        string OkFpyLabel,
        string NgRateLabel,
        string TargetLabel,
        string DefectBreakdownLabel,
        string HourlyChartTitle,
        string ParetoChartTitle,
        string AoiHeatmapTitle,
        string PlottedPanelsLabel,
        string DefectsLabel,
        string HotspotsLabel,
        string MachineTableTitle,
        string ParetoTableTitle,
        string SpcTableTitle,
        string NgSampleTitle,
        string ColMachine,
        string ColTotal,
        string ColGroup,
        string ColCount,
        string ColCumulative,
        string ColParameter,
        string ColSamples,
        string ColTime,
        string ColErrors)
    {
        public static ReportLabels ForLanguage(string? languageCode) =>
            languageCode?.Trim().ToLowerInvariant() switch
            {
                "vi" => new(
                    PrintPdfButton: "In / Lưu PDF",
                    ShiftBadge: "BÁO CÁO CA",
                    DailyBadge: "BÁO CÁO NGÀY",
                    WindowLabel: "Khung giờ",
                    FilterLabel: "Phạm vi",
                    ReportKeyLabel: "Mã báo cáo",
                    GeneratedLabel: "Tạo lúc",
                    TotalLabel: "Tổng kiểm tra",
                    MachinesUnit: "máy",
                    OkFpyLabel: "ĐẠT (OK / FPY)",
                    NgRateLabel: "LỖI (NG)",
                    TargetLabel: "Đạt mục tiêu",
                    DefectBreakdownLabel: "Chi tiết lỗi OTP",
                    HourlyChartTitle: "Sản lượng & Tỷ lệ NG theo giờ",
                    ParetoChartTitle: "Pareto Top PMNT lỗi",
                    AoiHeatmapTitle: "Bản đồ nhiệt khuyết tật AOI (32×18)",
                    PlottedPanelsLabel: "Panel vẽ bản đồ",
                    DefectsLabel: "Khuyết tật",
                    HotspotsLabel: "Điểm nóng",
                    MachineTableTitle: "Tổng hợp theo máy",
                    ParetoTableTitle: "Top 15 PMNT lỗi",
                    SpcTableTitle: "Năng lực quá trình quang học (SPC)",
                    NgSampleTitle: "Danh sách tấm NG mới nhất",
                    ColMachine: "Máy",
                    ColTotal: "Tổng",
                    ColGroup: "Nhóm",
                    ColCount: "Số lỗi",
                    ColCumulative: "Tích lũy",
                    ColParameter: "Thông số",
                    ColSamples: "Mẫu",
                    ColTime: "Thời gian",
                    ColErrors: "Lỗi"),
                "zh" => new(
                    PrintPdfButton: "打印 / 保存为 PDF",
                    ShiftBadge: "班次报告",
                    DailyBadge: "每日报告",
                    WindowLabel: "时间范围",
                    FilterLabel: "筛选范围",
                    ReportKeyLabel: "报告编号",
                    GeneratedLabel: "生成时间",
                    TotalLabel: "检查总数",
                    MachinesUnit: "台机台",
                    OkFpyLabel: "良品 (OK / FPY)",
                    NgRateLabel: "不良 (NG)",
                    TargetLabel: "班次目标达成",
                    DefectBreakdownLabel: "OTP 不良分类",
                    HourlyChartTitle: "每小时产量与不良率趋势",
                    ParetoChartTitle: "Top PMNT 不良柏拉图",
                    AoiHeatmapTitle: "AOI 空间缺陷热力图 (32×18)",
                    PlottedPanelsLabel: "映射面板数",
                    DefectsLabel: "缺陷总数",
                    HotspotsLabel: "热点单元",
                    MachineTableTitle: "各机台良率汇总",
                    ParetoTableTitle: "Top 15 不良 PMNT 明细",
                    SpcTableTitle: "光学过程能力 (SPC)",
                    NgSampleTitle: "最新 NG 面板明细",
                    ColMachine: "机台",
                    ColTotal: "总数",
                    ColGroup: "组别",
                    ColCount: "不良数",
                    ColCumulative: "累计",
                    ColParameter: "参数",
                    ColSamples: "样本数",
                    ColTime: "时间",
                    ColErrors: "不良项目"),
                _ => new(
                    PrintPdfButton: "Print / Save as PDF",
                    ShiftBadge: "SHIFT REPORT",
                    DailyBadge: "DAILY REPORT",
                    WindowLabel: "Window",
                    FilterLabel: "Scope",
                    ReportKeyLabel: "Report ID",
                    GeneratedLabel: "Generated",
                    TotalLabel: "Total Inspected",
                    MachinesUnit: "machines",
                    OkFpyLabel: "PASS (OK / FPY)",
                    NgRateLabel: "FAIL (NG)",
                    TargetLabel: "Shift Target",
                    DefectBreakdownLabel: "Optical Defects",
                    HourlyChartTitle: "Hourly Throughput & NG Rate",
                    ParetoChartTitle: "Top Defect PMNT Pareto",
                    AoiHeatmapTitle: "AOI Spatial Defect Heatmap (32×18)",
                    PlottedPanelsLabel: "Plotted Panels",
                    DefectsLabel: "Defects",
                    HotspotsLabel: "Hotspots",
                    MachineTableTitle: "Machine Yield Breakdown",
                    ParetoTableTitle: "Top 15 Defect PMNTs",
                    SpcTableTitle: "Optical Process Capability (SPC)",
                    NgSampleTitle: "Recent NG Panels",
                    ColMachine: "Machine",
                    ColTotal: "Total",
                    ColGroup: "Group",
                    ColCount: "Count",
                    ColCumulative: "Cumulative",
                    ColParameter: "Parameter",
                    ColSamples: "Samples",
                    ColTime: "Time",
                    ColErrors: "Errors")
            };
    }
}
