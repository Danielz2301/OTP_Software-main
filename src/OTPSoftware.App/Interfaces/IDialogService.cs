namespace OTPSoftware.App.Interfaces;

using OTPSoftware.App.Services;
using OTPSoftware.App.ViewModels;
using OTPSoftware.Core.Display;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;

/// <summary>
/// Severity hint for interactive UI notifications without coupling ViewModels to WPF message box enums.
/// </summary>
public enum DialogMessageSeverity
{
    Information = 0,
    Warning = 1,
    Error = 2
}

/// <summary>
/// Resolved MES parameter details and camera configuration payload for the panel details inspector.
/// </summary>
public sealed record MesDetailLoadPayload(
    DisplayRowViewModel Item,
    IReadOnlyList<MesPanelDetailRecord> Details,
    string MesLogPath,
    IReadOnlyList<CameraImageConfig>? CameraConfigs = null,
    bool FoundFile = true,
    bool Unreachable = false,
    bool NotConfigured = false,
    string? ErrorMessage = null);

/// <summary>
/// Abstraction for file pickers, interactive alerts, and the MES detail modal dialog.
/// Enables unit testing ViewModels without launching real WPF windows.
/// </summary>
public interface IDialogService
{
    string? ShowOpenFileDialog(string title, string filter, string? initialDirectory = null);

    string? ShowSaveFileDialog(string title, string filter, string defaultExt, string initialFileName, string? initialDirectory = null);

    void ShowMessage(string message, string title, DialogMessageSeverity severity = DialogMessageSeverity.Information);

    void ShowMesDetailDialog(
        DisplayRowViewModel item,
        IReadOnlyList<MesPanelDetailRecord> details,
        string mesLogPath,
        BackgroundMonitorService? backgroundMonitor = null,
        IReadOnlyList<CameraImageConfig>? cameraConfigs = null);

    void ShowMesDetailDialog(
        DisplayRowViewModel item,
        IReadOnlyList<MesPanelDetailRecord> details,
        string mesLogPath,
        BackgroundMonitorService? backgroundMonitor,
        IReadOnlyList<CameraImageConfig>? cameraConfigs,
        IAoiDefectDictionaryService? defectDictionary,
        Func<DisplayRowViewModel, Task>? openImageFolderAsync,
        Func<DisplayRowViewModel, CancellationToken, Task<MesDetailLoadPayload?>>? mesFallbackLoaderAsync) =>
        ShowMesDetailDialog(item, details, mesLogPath, backgroundMonitor, cameraConfigs);

    void ShowMesDetailDialog(
        DisplayRowViewModel item,
        IReadOnlyList<MesPanelDetailRecord> details,
        string mesLogPath,
        BackgroundMonitorService? backgroundMonitor,
        IReadOnlyList<CameraImageConfig>? cameraConfigs,
        IAoiDefectDictionaryService? defectDictionary,
        Func<DisplayRowViewModel, Task>? openImageFolderAsync,
        Func<DisplayRowViewModel, CancellationToken, Task<MesDetailLoadPayload?>>? mesFallbackLoaderAsync,
        ILocalizationService? localizationService) =>
        ShowMesDetailDialog(
            item,
            details,
            mesLogPath,
            backgroundMonitor,
            cameraConfigs,
            defectDictionary,
            openImageFolderAsync,
            mesFallbackLoaderAsync);

    void ShowMesDetailDialog(
        DisplayRowViewModel item,
        IReadOnlyList<MesPanelDetailRecord> details,
        string mesLogPath,
        BackgroundMonitorService? backgroundMonitor,
        IReadOnlyList<CameraImageConfig>? cameraConfigs,
        IAoiDefectDictionaryService? defectDictionary,
        Func<DisplayRowViewModel, Task>? openImageFolderAsync,
        Func<DisplayRowViewModel, CancellationToken, Task<MesDetailLoadPayload?>>? mesFallbackLoaderAsync,
        ILocalizationService? localizationService,
        Func<DisplayRowViewModel, Action<string, DialogMessageSeverity>?, CancellationToken, Task>? openImageFolderWithFeedbackAsync) =>
        ShowMesDetailDialog(
            item,
            details,
            mesLogPath,
            backgroundMonitor,
            cameraConfigs,
            defectDictionary,
            openImageFolderAsync,
            mesFallbackLoaderAsync,
            localizationService);

    void ShowMesDetailDialog(
        DisplayRowViewModel item,
        IReadOnlyList<MesPanelDetailRecord> details,
        string mesLogPath,
        BackgroundMonitorService? backgroundMonitor,
        IReadOnlyList<CameraImageConfig>? cameraConfigs,
        IAoiDefectDictionaryService? defectDictionary,
        Func<DisplayRowViewModel, Task>? openImageFolderAsync,
        Func<DisplayRowViewModel, CancellationToken, Task<MesDetailLoadPayload?>>? mesFallbackLoaderAsync,
        ILocalizationService? localizationService,
        Func<DisplayRowViewModel, Action<string, DialogMessageSeverity>?, CancellationToken, Task>? openImageFolderWithFeedbackAsync,
        Func<DisplayRowViewModel, CameraTargetSide, Action<string, DialogMessageSeverity>?, CancellationToken, Task>? openImageFolderSideWithFeedbackAsync) =>
        ShowMesDetailDialog(
            item,
            details,
            mesLogPath,
            backgroundMonitor,
            cameraConfigs,
            defectDictionary,
            openImageFolderAsync,
            mesFallbackLoaderAsync,
            localizationService,
            openImageFolderWithFeedbackAsync);

    void ShowShiftHeatmapWindow(ShiftHeatmapViewModel viewModel) { }

    void ShowErrorTrendChartWindow(MainViewModel viewModel) { }

    void ShowSystemHealthWindow(SystemHealthViewModel viewModel) { }
}
