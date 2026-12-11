namespace OTPSoftware.App.Services;

using System.ComponentModel;
using System.IO;
using System.Windows;
using Microsoft.Win32;
using OTPSoftware.App.Interfaces;
using OTPSoftware.App.ViewModels;
using OTPSoftware.App.Views;
using OTPSoftware.Core.Display;
using OTPSoftware.Core.Helpers;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;

/// <summary>
/// Default WPF implementation of <see cref="IDialogService"/> for desktop UI dialogs and notifications.
/// </summary>
public sealed class WpfDialogService : IDialogService
{
    private readonly TrackedWindowSlot<ShiftHeatmapWindow> _shiftHeatmapSlot = new();
    private readonly TrackedWindowSlot<ErrorTrendChartWindow> _errorTrendChartSlot = new();
    private readonly TrackedWindowSlot<SystemHealthWindow> _systemHealthSlot = new();

    public string? ShowOpenFileDialog(string title, string filter, string? initialDirectory = null)
    {
        var dlg = new OpenFileDialog
        {
            Title = title,
            Filter = filter
        };
        if (!string.IsNullOrWhiteSpace(initialDirectory) &&
            !SecurityPathValidator.IsUncLikePath(initialDirectory) &&
            Directory.Exists(initialDirectory))
        {
            dlg.InitialDirectory = initialDirectory;
        }

        bool? result = Application.Current?.MainWindow is { IsVisible: true } owner
            ? dlg.ShowDialog(owner)
            : dlg.ShowDialog();
        return result == true ? dlg.FileName : null;
    }

    public string? ShowSaveFileDialog(string title, string filter, string defaultExt, string initialFileName, string? initialDirectory = null)
    {
        var dlg = new SaveFileDialog
        {
            Title = title,
            Filter = filter,
            DefaultExt = defaultExt,
            FileName = initialFileName
        };
        if (!string.IsNullOrWhiteSpace(initialDirectory) &&
            !SecurityPathValidator.IsUncLikePath(initialDirectory) &&
            Directory.Exists(initialDirectory))
        {
            dlg.InitialDirectory = initialDirectory;
        }

        bool? result = Application.Current?.MainWindow is { IsVisible: true } owner
            ? dlg.ShowDialog(owner)
            : dlg.ShowDialog();
        return result == true ? dlg.FileName : null;
    }

    public void ShowMessage(string message, string title, DialogMessageSeverity severity = DialogMessageSeverity.Information)
    {
        if (Application.Current is null) return;

        MessageBoxImage icon = severity switch
        {
            DialogMessageSeverity.Error => MessageBoxImage.Error,
            DialogMessageSeverity.Warning => MessageBoxImage.Warning,
            _ => MessageBoxImage.Information
        };

        Window? owner = ResolveMessageOwnerWindow();
        if (owner is not null)
        {
            MessageBox.Show(owner, message, title, MessageBoxButton.OK, icon);
        }
        else
        {
            MessageBox.Show(message, title, MessageBoxButton.OK, icon);
        }
    }

    public void ShowMesDetailDialog(
        DisplayRowViewModel item,
        IReadOnlyList<MesPanelDetailRecord> details,
        string mesLogPath,
        BackgroundMonitorService? backgroundMonitor = null,
        IReadOnlyList<CameraImageConfig>? cameraConfigs = null) =>
        ShowMesDetailDialog(
            item,
            details,
            mesLogPath,
            backgroundMonitor,
            cameraConfigs,
            defectDictionary: null,
            openImageFolderAsync: null,
            mesFallbackLoaderAsync: null);

    public void ShowMesDetailDialog(
        DisplayRowViewModel item,
        IReadOnlyList<MesPanelDetailRecord> details,
        string mesLogPath,
        BackgroundMonitorService? backgroundMonitor,
        IReadOnlyList<CameraImageConfig>? cameraConfigs,
        IAoiDefectDictionaryService? defectDictionary,
        Func<DisplayRowViewModel, Task>? openImageFolderAsync,
        Func<DisplayRowViewModel, CancellationToken, Task<MesDetailLoadPayload?>>? mesFallbackLoaderAsync) =>
        ShowMesDetailDialog(
            item,
            details,
            mesLogPath,
            backgroundMonitor,
            cameraConfigs,
            defectDictionary,
            openImageFolderAsync,
            mesFallbackLoaderAsync,
            null);

    public void ShowMesDetailDialog(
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
            mesFallbackLoaderAsync,
            localizationService,
            openImageFolderWithFeedbackAsync: null);

    public void ShowMesDetailDialog(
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
            localizationService,
            openImageFolderWithFeedbackAsync,
            openImageFolderSideWithFeedbackAsync: null);

    public void ShowMesDetailDialog(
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
        Func<DisplayRowViewModel, CameraTargetSide, Action<string, DialogMessageSeverity>?, CancellationToken, Task>? openImageFolderSideWithFeedbackAsync)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(details);
        if ((details.Count == 0 && !item.HasAoiOrUnloadData) || Application.Current is null)
        {
            return;
        }

        using var vm = new MesDetailViewModel(
            item,
            details,
            mesLogPath,
            backgroundMonitor,
            cameraConfigs,
            localizationService: localizationService,
            defectDictionary: defectDictionary,
            openImageFolderAsync: openImageFolderAsync,
            mesFallbackLoaderAsync: mesFallbackLoaderAsync,
            openImageFolderWithFeedbackAsync: openImageFolderWithFeedbackAsync,
            openImageFolderSideWithFeedbackAsync: openImageFolderSideWithFeedbackAsync);
        var win = new MesDetailWindow(vm);
        if (_shiftHeatmapSlot.Window is { IsVisible: true, IsActive: true } heatmapOwner)
        {
            win.Owner = heatmapOwner;
        }
        else if (Application.Current?.MainWindow is { IsVisible: true } owner)
        {
            win.Owner = owner;
        }

        win.ShowDialog();
    }

    public void ShowShiftHeatmapWindow(ShiftHeatmapViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        if (Application.Current is null || viewModel.IsDisposed)
            return;

        if (_shiftHeatmapSlot.TryActivateExisting(viewModel))
            return;

        _shiftHeatmapSlot.ClosePreviousIfAny();
        if (viewModel.IsDisposed)
            return;

        _shiftHeatmapSlot.TrackAndShow(new ShiftHeatmapWindow(viewModel));
    }

    public void ShowErrorTrendChartWindow(MainViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        if (Application.Current is null)
            return;

        if (_errorTrendChartSlot.TryActivateExisting(viewModel))
            return;

        _errorTrendChartSlot.ClosePreviousIfAny();
        _errorTrendChartSlot.TrackAndShow(new ErrorTrendChartWindow(viewModel));
    }

    public void ShowSystemHealthWindow(SystemHealthViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        if (Application.Current is null)
            return;

        if (_systemHealthSlot.TryActivateExisting(viewModel))
            return;

        _systemHealthSlot.ClosePreviousIfAny();
        if (viewModel.IsDisposed)
            return;

        _systemHealthSlot.TrackAndShow(new SystemHealthWindow(viewModel));
    }

    /// <summary>
    /// Resolves the preferred owner window for modal dialogs (active visible window, falling back to visible MainWindow).
    /// </summary>
    internal static Window? ResolveMessageOwnerWindow()
    {
        Application? app = Application.Current;
        if (app is null || !app.Dispatcher.CheckAccess())
            return null;

        foreach (Window window in app.Windows)
        {
            if (window is { IsVisible: true, IsActive: true })
                return window;
        }

        return app.MainWindow is { IsVisible: true } mainWindow ? mainWindow : null;
    }

    /// <summary>
    /// Determines whether an existing modeless window can be reused without closing and re-creating it.
    /// </summary>
    internal static bool ShouldReuseExistingWindow(
        object? existingDataContext,
        object requestedViewModel,
        bool isClosing,
        bool isClosed) =>
        !isClosing &&
        !isClosed &&
        existingDataContext is not null &&
        requestedViewModel is not null &&
        ReferenceEquals(existingDataContext, requestedViewModel);

    private sealed class TrackedWindowSlot<TWindow> where TWindow : Window
    {
        public TWindow? Window { get; private set; }
        private bool _isClosing;
        private bool _isClosed;

        public bool TryActivateExisting(object viewModel)
        {
            if (Window is { } existing &&
                ShouldReuseExistingWindow(existing.DataContext, viewModel, _isClosing, _isClosed))
            {
                if (existing.WindowState == WindowState.Minimized)
                {
                    existing.WindowState = WindowState.Normal;
                }
                existing.Activate();
                return true;
            }

            return false;
        }

        public void ClosePreviousIfAny()
        {
            if (Window is not { } previous)
                return;

            bool wasClosed = _isClosed;
            Window = null;
            _isClosing = false;
            _isClosed = false;

            if (wasClosed)
                return;

            try
            {
                previous.Close();
            }
            catch
            {
                // Ignore close failures when replacing a closing or already invalid window.
            }
        }

        public void TrackAndShow(TWindow win)
        {
            if (Application.Current?.MainWindow is { IsVisible: true } mainOwner)
            {
                win.Owner = mainOwner;
            }

            void OnClosing(object? sender, CancelEventArgs e)
            {
                if (ReferenceEquals(Window, win))
                {
                    _isClosing = !e.Cancel;
                }
            }

            void OnClosed(object? sender, EventArgs e)
            {
                win.Closing -= OnClosing;
                win.Closed -= OnClosed;
                if (ReferenceEquals(Window, win))
                {
                    _isClosing = false;
                    _isClosed = true;
                    Window = null;
                }
            }

            _isClosing = false;
            _isClosed = false;
            Window = win;
            win.Closing += OnClosing;
            win.Closed += OnClosed;
            try
            {
                win.Show();
            }
            catch
            {
                win.Closing -= OnClosing;
                win.Closed -= OnClosed;
                if (ReferenceEquals(Window, win))
                {
                    Window = null;
                }
                throw;
            }
        }
    }
}
