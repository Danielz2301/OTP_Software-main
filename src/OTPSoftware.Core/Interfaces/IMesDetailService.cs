using OTPSoftware.Core.Models;

namespace OTPSoftware.Core.Interfaces;

/// <summary>
/// Reverse chunked stream parser for MES_1.log XML messages and optical measurement specification evaluator.
/// </summary>
public interface IMesDetailService
{
    MesParameterEvaluation EvaluateParameter(string? paramName, string? paramValue, bool groupIsNg = false);
    IReadOnlyList<MesParameterRow> ConvertFromOtpDefectDetail(string? otpDefectCode, string? otpDefectValue);

    void RegisterUnloadRecord(UnloadRecordInfo info) { }
    void RegisterUnloadRecords(IEnumerable<UnloadRecordInfo> records) { }
    IReadOnlyList<MesPanelDetailRecord> GetCachedUnloadMesDetails(string panelName, string? machine = null) => [];
    void ClearUnloadCache() { }

    IReadOnlyList<MesPanelDetailRecord> FindMesPanelDetails(
        string mesLogPath,
        string panelName,
        int maxRotatedFiles = 5,
        long chunkBytes = 4 * 1024 * 1024,
        CancellationToken cancellationToken = default);

    IReadOnlyList<MesPanelDetailRecord> FindMesPanelDetails(
        string mesLogPath,
        string panelName,
        string? machine,
        int maxRotatedFiles = 5,
        long chunkBytes = 4 * 1024 * 1024,
        CancellationToken cancellationToken = default) =>
        FindMesPanelDetails(mesLogPath, panelName, maxRotatedFiles, chunkBytes, cancellationToken);

    Task<IReadOnlyList<MesPanelDetailRecord>> FindMesPanelDetailsAsync(
        string mesLogPath,
        string panelName,
        string? machine = null,
        int maxRotatedFiles = 5,
        long chunkBytes = 4 * 1024 * 1024,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(FindMesPanelDetails(mesLogPath, panelName, machine, maxRotatedFiles, chunkBytes, cancellationToken));

    IReadOnlyList<MesPanelDetailRecord> ExtractRecentPanelRecords(
        string mesLogPath,
        int maxBytes = 8 * 1024 * 1024);

    IReadOnlyList<MesPanelDetailRecord> ExtractRecentPanelRecords(
        string mesLogPath,
        int maxBytes,
        CancellationToken cancellationToken) =>
        ExtractRecentPanelRecords(mesLogPath, maxBytes);

    IReadOnlyList<MesPanelDetailRecord> ExtractRecentPanelRecords(
        string mesLogPath,
        string? machine,
        int maxBytes = 8 * 1024 * 1024,
        CancellationToken cancellationToken = default) =>
        ExtractRecentPanelRecords(mesLogPath, maxBytes, cancellationToken);

    IReadOnlyList<MesPanelDetailRecord> ExtractPanelRecordsInWindow(
        string mesLogPath,
        DateTime? startTime,
        DateTime? endTime,
        int maxRotatedFiles = 15,
        int maxBytes = 8 * 1024 * 1024,
        CancellationToken cancellationToken = default) =>
        ExtractRecentPanelRecords(mesLogPath, maxBytes);

    IReadOnlyList<MesPanelDetailRecord> ExtractPanelRecordsInWindow(
        string mesLogPath,
        DateTime? startTime,
        DateTime? endTime,
        string? machine,
        int maxRotatedFiles = 15,
        int maxBytes = 8 * 1024 * 1024,
        CancellationToken cancellationToken = default) =>
        ExtractPanelRecordsInWindow(mesLogPath, startTime, endTime, maxRotatedFiles, maxBytes, cancellationToken);

    void ClearSpcScanCache() { }
}

