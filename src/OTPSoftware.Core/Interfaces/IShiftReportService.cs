using OTPSoftware.Core.Models;

namespace OTPSoftware.Core.Interfaces;

/// <summary>
/// Builds and exports self-contained printable HTML5 (Print-to-PDF) and Excel-ready CSV shift/daily production reports.
/// </summary>
public interface IShiftReportService
{
    ShiftReportSummary BuildReportSummary(ShiftReportRequest request);

    string BuildHtmlReport(ShiftReportSummary summary, string languageCode = "en");

    string BuildCsvSummary(ShiftReportSummary summary, string languageCode = "en");

    string ResolveReportDirectory(
        string appRootDir,
        string? configuredDirectory,
        out bool redirectedToLocalAppData);

    Task<ShiftReportSaveResult> SaveReportAsync(
        ShiftReportSummary summary,
        string directory,
        string? baseFileNameWithoutExtension = null,
        bool writeHtml = true,
        bool writeCsv = true,
        string languageCode = "en",
        CancellationToken ct = default);

    Task SaveSingleReportFileAsync(
        ShiftReportSummary summary,
        string filePath,
        string languageCode = "en",
        CancellationToken ct = default);
}
