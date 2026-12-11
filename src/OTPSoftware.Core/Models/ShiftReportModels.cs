namespace OTPSoftware.Core.Models;

/// <summary>
/// Report cadence generated automatically on shift/day rollover or manually by an operator.
/// </summary>
public enum ReportPeriodKind
{
    Shift = 0,
    Daily = 1
}

/// <summary>
/// Per-machine yield and optical defect breakdown included in a shift or daily report.
/// </summary>
public sealed record ReportMachineSummary
{
    public required string Machine { get; init; }
    public int TotalUnits { get; init; }
    public int OkCount { get; init; }
    public int NgCount { get; init; }
    public double FpyPercent { get; init; }
    public double NgRatePercent { get; init; }
    public int Xylv { get; init; }
    public int PowerOn { get; init; }
    public int PowerOff { get; init; }
    public int Flicker { get; init; }
}

/// <summary>
/// Optical SPC process capability (<c>Cp</c>/<c>Cpk</c>) row summarized for an active parameter.
/// </summary>
public sealed record ReportSpcSummaryRow
{
    public required string ParameterName { get; init; }
    public int TotalCount { get; init; }
    public double Mean { get; init; }
    public double StdDev { get; init; }
    public double Min { get; init; }
    public double Max { get; init; }
    public double? Lsl { get; init; }
    public double? Usl { get; init; }
    public double? Cp { get; init; }
    public double? Cpk { get; init; }
    public int InSpecCount { get; init; }
    public int OutOfSpecCount { get; init; }
    public string SpecDisplay { get; init; } = string.Empty;
}

/// <summary>
/// Inputs needed to compute a shift, daily, or filtered production report summary.
/// </summary>
public sealed record ShiftReportRequest
{
    public ReportPeriodKind PeriodKind { get; init; } = ReportPeriodKind.Shift;
    public string Title { get; init; } = string.Empty;
    public required string ReportKey { get; init; }
    public string ShiftName { get; init; } = string.Empty;
    public string ProductionDate { get; init; } = string.Empty;
    public DateTime WindowStart { get; init; }
    public DateTime WindowEnd { get; init; }
    public DateTime GeneratedAtLocal { get; init; }
    public required IReadOnlyList<UnitRecord> Units { get; init; }
    public IReadOnlyList<MesPanelDetailRecord>? MesRecords { get; init; }
    public int DayShiftStartHour { get; init; } = 8;
    public int DayShiftStartMinute { get; init; } = 30;
    public int NightShiftStartHour { get; init; } = 20;
    public int NightShiftStartMinute { get; init; } = 30;
    public int ConsecutiveNgThreshold { get; init; } = 3;
    public int ShiftTarget { get; init; } = 3_500;
    public IReadOnlyList<string>? SpcParameters { get; init; }
    public string FilterSummary { get; init; } = "All";
}

/// <summary>
/// Complete aggregated shift/daily report dataset rendered into printable HTML5 and CSV outputs.
/// </summary>
public sealed record ShiftReportSummary
{
    public ReportPeriodKind PeriodKind { get; init; }
    public required string ReportKey { get; init; }
    public required string Title { get; init; }
    public required string ShiftName { get; init; }
    public required string ProductionDate { get; init; }
    public DateTime WindowStart { get; init; }
    public DateTime WindowEnd { get; init; }
    public DateTime GeneratedAtLocal { get; init; }
    public string FilterSummary { get; init; } = "All";
    public int ShiftTarget { get; init; }
    public double ShiftTargetProgressPercent { get; init; }
    public int ConsecutiveNgThreshold { get; init; }
    public required UnitStatisticsResult Kpi { get; init; }
    public double FpyPercent { get; init; }
    public IReadOnlyList<ReportMachineSummary> Machines { get; init; } = [];
    public required ParetoChartData Pareto { get; init; }
    public required HourlyTrendData HourlyTrend { get; init; }
    public required AoiSpatialHeatmapResult AoiHeatmap { get; init; }
    public IReadOnlyList<ReportSpcSummaryRow> SpcSummaries { get; init; } = [];
    public IReadOnlyList<UnitRecord> NgUnitsSample { get; init; } = [];
    public int TotalNgUnitsInPeriod { get; init; }
}

/// <summary>
/// File paths produced by <see cref="Interfaces.IShiftReportService.SaveReportAsync"/>.
/// </summary>
public sealed record ShiftReportSaveResult(
    string? HtmlPath,
    string? CsvPath);
