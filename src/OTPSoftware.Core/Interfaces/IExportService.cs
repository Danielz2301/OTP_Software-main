using OTPSoftware.Core.Models;

namespace OTPSoftware.Core.Interfaces;

/// <summary>
/// Exports unit inspection data to UTF-8 CSV with OWASP formula injection protection
/// and computes shift time windows.
/// </summary>
public interface IExportService
{
    string ConvertToSafeCsvText(string? text);

    Task ExportUnitDataAsync(
        IReadOnlyList<UnitRecord> units,
        string path,
        bool append = false,
        bool includeMachine = false,
        CancellationToken cancellationToken = default);

    Task ExportUnitDataAsync(
        IReadOnlyList<UnitRecord> units,
        string path,
        bool append,
        bool includeMachine,
        bool includeAoiColumns,
        CancellationToken cancellationToken = default) =>
        ExportUnitDataAsync(units, path, append, includeMachine, cancellationToken);

    Task ExportContainmentPanelsCsvAsync(
        IReadOnlyList<UnitRecord> units,
        string path,
        CancellationToken cancellationToken = default) =>
        throw new NotImplementedException();

    ShiftWindow GetShiftWindow(
        DateTime referenceTime,
        bool completedShift = false) =>
        GetShiftWindow(referenceTime, 8, 30, 20, 30, completedShift);

    ShiftWindow GetShiftWindow(
        DateTime referenceTime,
        int dayStartHour,
        int nightStartHour,
        bool completedShift = false);

    ShiftWindow GetShiftWindow(
        DateTime referenceTime,
        int dayStartHour,
        int dayStartMinute,
        int nightStartHour,
        int nightStartMinute,
        bool completedShift = false);
}

