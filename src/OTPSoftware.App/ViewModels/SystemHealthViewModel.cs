using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using OTPSoftware.App.Interfaces;
using OTPSoftware.App.Services;
using OTPSoftware.Core.Models;

namespace OTPSoftware.App.ViewModels;

public sealed record MachineStreamHealthRowViewModel(
    string Machine,
    string StreamKind,
    string Path,
    string StatusText,
    string StatusColor,
    string LastLatencyText,
    string AvgLatencyText,
    string MaxLatencyText,
    long PollCount,
    long TimeoutCount,
    long UnreachableCount,
    string LastActivityText,
    string LastError);

public sealed record HostCircuitHealthRowViewModel(
    string HostName,
    bool IsOpen,
    string StateText,
    string StateColor,
    string RemainingCooldownText,
    string LastSuccessText);

public sealed class SystemHealthViewModel : ViewModelBase, IDisposable
{
    private readonly Func<SystemHealthSnapshot> _captureSnapshotWorker;
    private readonly string _logsDirectory;
    private readonly ILocalizationService _localization;
    private readonly DispatcherTimer? _refreshTimer;
    private readonly TuningOptions _tuning;
    private int _isRefreshing;
    private bool _disposed;

    public SystemHealthViewModel(
        Func<SystemHealthSnapshot> captureSnapshotWorker,
        string logsDirectory,
        ILocalizationService? localization = null,
        Dispatcher? uiDispatcherOverride = null,
        TuningOptions? tuning = null)
    {
        ArgumentNullException.ThrowIfNull(captureSnapshotWorker);
        _captureSnapshotWorker = captureSnapshotWorker;
        _logsDirectory = logsDirectory ?? string.Empty;
        _localization = localization ?? LocalizationService.Default;
        _tuning = tuning ?? new TuningOptions();
        UiDispatcherOverride = uiDispatcherOverride;

        RefreshCommand = new AsyncRelayCommand(RefreshAsync);
        CopyDiagnosticsCommand = new AsyncRelayCommand(CopyDiagnosticsAsync);
        OpenLogsFolderCommand = new RelayCommand(OpenLogsFolder);
        CloseCommand = new RelayCommand(() => RequestClose?.Invoke());

        LanguageChangedEventManager.AddHandler(_localization, OnLanguageChanged);

        Dispatcher? targetDispatcher = uiDispatcherOverride ?? Application.Current?.Dispatcher;
        if (targetDispatcher is not null)
        {
            _refreshTimer = new DispatcherTimer(
                TimeSpan.FromSeconds(2),
                DispatcherPriority.Background,
                OnAutoRefreshTimerTick,
                targetDispatcher);
            _refreshTimer.Start();
        }
    }

    public event Action? RequestClose;
    public event EventHandler? Disposed;

    public ILocalizationService Localization => _localization;
    public ICommand RefreshCommand { get; }
    public ICommand CopyDiagnosticsCommand { get; }
    public ICommand OpenLogsFolderCommand { get; }
    public ICommand CloseCommand { get; }

    public ObservableCollection<MachineStreamHealthRowViewModel> MachineStreams { get; } = [];
    public ObservableCollection<HostCircuitHealthRowViewModel> HostCircuits { get; } = [];
    public SystemHealthSnapshot? LastSnapshot { get; private set; }

    public bool IsDisposed => Volatile.Read(ref _disposed);
    internal bool IsAutoRefreshTimerRunning => _refreshTimer is { IsEnabled: true };
    internal Dispatcher? UiDispatcherOverride { get; set; }
    internal Func<string, Task<bool>>? ClipboardWriterOverride { get; set; }
    internal Func<string, bool>? OpenFolderOverride { get; set; }

    public string WorkingSetText
    {
        get => field;
        private set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "--";

    public string MemorySubText
    {
        get => field;
        private set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    public string StorageTotalText
    {
        get => field;
        private set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "--";

    public string StorageSubText
    {
        get => field;
        private set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    public string IoHealthRatioText
    {
        get => field;
        private set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "0 / 0";

    public string IoHealthSubText
    {
        get => field;
        private set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    public string BreakerSummaryText
    {
        get => field;
        private set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "0";

    public string BreakerSubText
    {
        get => field;
        private set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    public string CapturedAtText
    {
        get => field;
        private set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    public string RecentLogText
    {
        get => field;
        private set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    public string StatusMessageText
    {
        get => field;
        private set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    private async void OnAutoRefreshTimerTick(object? sender, EventArgs e)
    {
        if (!_disposed)
        {
            await RefreshAsync().ConfigureAwait(false);
        }
    }

    public async Task RefreshAsync()
    {
        if (_disposed || Interlocked.CompareExchange(ref _isRefreshing, 1, 0) != 0)
            return;

        try
        {
            SystemHealthSnapshot snapshot = await Task.Run(_captureSnapshotWorker).ConfigureAwait(false);
            if (_disposed)
                return;

            await RunOnUiThreadAsync(() =>
            {
                if (!_disposed)
                {
                    ApplySnapshot(snapshot);
                }
            }).ConfigureAwait(false);
        }
        catch
        {
            // Keep UI responsive on diagnostic probe errors.
        }
        finally
        {
            Interlocked.Exchange(ref _isRefreshing, 0);
        }
    }

    public async Task<bool> CopyDiagnosticsAsync()
    {
        if (_disposed)
            return false;

        SystemHealthSnapshot? snap = LastSnapshot;
        if (snap is null)
        {
            await RefreshAsync().ConfigureAwait(true);
            snap = LastSnapshot;
            if (snap is null)
                return false;
        }

        string text = SystemHealthSnapshotService.FormatDiagnosticsReport(snap, _localization);
        bool ok = ClipboardWriterOverride is not null
            ? await ClipboardWriterOverride(text).ConfigureAwait(true)
            : await GridActionsViewModel.SetSafeClipboardAsync(text, _tuning.ClipboardRetries, _tuning.ClipboardRetryDelayMs).ConfigureAwait(true);

        if (ok && !_disposed)
        {
            StatusMessageText = GetLoc("SysHealth_StatusCopied", "● Diagnostics summary copied to clipboard");
        }
        return ok;
    }

    public void OpenLogsFolder()
    {
        if (_disposed)
            return;

        bool opened = OpenFolderOverride is not null
            ? OpenFolderOverride(_logsDirectory)
            : SystemHealthSnapshotService.TryOpenLocalLogsFolder(_logsDirectory);

        if (!opened)
        {
            StatusMessageText = GetLoc("SysHealth_StatusOpenFolderBlocked", "Cannot open logs directory (invalid or blocked path)");
        }
    }

    private void ApplySnapshot(SystemHealthSnapshot snapshot)
    {
        LastSnapshot = snapshot;

        WorkingSetText = $"{snapshot.WorkingSetMb:F1} MB";
        MemorySubText = string.Format(
            CultureInfo.InvariantCulture,
            GetLoc("SysHealth_MemSubFormat", "Heap: {0:F1} MB • RAM: {1:N0} units (Evicted: {2:N0})"),
            snapshot.ManagedHeapMb,
            snapshot.RamUnitsCount,
            snapshot.RamEvictedCount);

        double totalMb = snapshot.TotalStorageBytes / (1024.0 * 1024.0);
        double dbMb = snapshot.DbSizeBytes / (1024.0 * 1024.0);
        double walMb = snapshot.WalSizeBytes / (1024.0 * 1024.0);
        StorageTotalText = totalMb >= 1.0
            ? $"{totalMb:F2} MB"
            : $"{snapshot.TotalStorageBytes / 1024.0:F1} KB";
        StorageSubText = string.Format(
            CultureInfo.InvariantCulture,
            GetLoc("SysHealth_StorageSubFormat", "DB: {0:F2} MB • WAL: {1:F2} MB • Gen {2} • Drops: {3}"),
            dbMb,
            walMb,
            snapshot.DatabaseGeneration,
            snapshot.DroppedBatchCount);

        int healthyCount = 0;
        foreach (MachineIoHealthSnapshot m in snapshot.MachineStreams)
        {
            if (m.Status == MachineIoHealthStatus.Healthy)
                healthyCount++;
        }

        IoHealthRatioText = $"{healthyCount} / {snapshot.MachineStreams.Count}";
        IoHealthSubText = string.Format(
            CultureInfo.InvariantCulture,
            GetLoc("SysHealth_IoSubFormat", "Active FileSystemWatchers: {0}"),
            snapshot.ActiveWatchersCount);

        int openCount = 0;
        foreach (CameraHostCircuitSnapshot h in snapshot.HostCircuits)
        {
            if (h.IsOpen)
                openCount++;
        }

        BreakerSummaryText = openCount == 0
            ? GetLoc("SysHealth_AllClosed", "All Closed")
            : string.Format(CultureInfo.InvariantCulture, GetLoc("SysHealth_OpenCountFormat", "{0} Open"), openCount);
        BreakerSubText = string.Format(
            CultureInfo.InvariantCulture,
            GetLoc("SysHealth_BreakerSubFormat", "{0} tracked SMB host(s)"),
            snapshot.HostCircuits.Count);

        CapturedAtText = string.Format(
            CultureInfo.InvariantCulture,
            GetLoc("SysHealth_CapturedAtFormat", "Updated: {0}"),
            snapshot.CapturedAtLocal.ToString("HH:mm:ss", CultureInfo.InvariantCulture));

        MachineStreams.Clear();
        foreach (MachineIoHealthSnapshot s in snapshot.MachineStreams)
        {
            (string statusLabel, string statusHex) = FormatStreamStatus(s.Status);
            DateTime? actTs = s.Status is MachineIoHealthStatus.Timeout or MachineIoHealthStatus.Unreachable or MachineIoHealthStatus.Error
                ? (s.LastFailureLocal ?? s.LastSuccessLocal)
                : s.LastSuccessLocal;

            MachineStreams.Add(new MachineStreamHealthRowViewModel(
                s.Machine,
                s.StreamKind,
                s.Path,
                statusLabel,
                statusHex,
                s.PollCount > 0 ? $"{s.LastLatencyMs:F0} ms" : "-",
                s.PollCount > 0 ? $"{s.AvgLatencyMs:F0} ms" : "-",
                s.PollCount > 0 ? $"{s.MaxLatencyMs:F0} ms" : "-",
                s.PollCount,
                s.TimeoutCount,
                s.UnreachableCount,
                actTs?.ToString("HH:mm:ss", CultureInfo.InvariantCulture) ?? "-",
                s.LastError));
        }

        HostCircuits.Clear();
        foreach (CameraHostCircuitSnapshot c in snapshot.HostCircuits)
        {
            HostCircuits.Add(new HostCircuitHealthRowViewModel(
                c.HostName,
                c.IsOpen,
                c.IsOpen ? GetLoc("SysHealth_StateOpen", "OPEN") : GetLoc("SysHealth_StateClosed", "CLOSED"),
                c.IsOpen ? "#EF4444" : "#10B981",
                c.IsOpen ? $"{c.RemainingCooldownSec:F1}s" : "-",
                c.LastSuccessfulProbeLocal?.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) ?? "-"));
        }

        RecentLogText = snapshot.RecentLogLines.Count > 0
            ? string.Join(Environment.NewLine, snapshot.RecentLogLines)
            : GetLoc("SysHealth_EmptyLog", "(No diagnostic or error entries in gui-error.log)");
    }

    private (string Label, string ColorHex) FormatStreamStatus(MachineIoHealthStatus status) => status switch
    {
        MachineIoHealthStatus.Healthy => (GetLoc("SysHealth_StatusHealthy", "Healthy"), "#10B981"),
        MachineIoHealthStatus.Slow => (GetLoc("SysHealth_StatusSlow", "Slow"), "#F59E0B"),
        MachineIoHealthStatus.Timeout => (GetLoc("SysHealth_StatusTimeout", "Timeout"), "#F97316"),
        MachineIoHealthStatus.Unreachable => (GetLoc("SysHealth_StatusUnreachable", "Unreachable"), "#EF4444"),
        MachineIoHealthStatus.Error => (GetLoc("SysHealth_StatusError", "Error"), "#EF4444"),
        _ => (GetLoc("SysHealth_StatusIdle", "Idle"), "#64748B")
    };

    private string GetLoc(string key, string fallback)
    {
        string value = _localization.Get(key);
        return string.Equals(value, key, StringComparison.Ordinal) ? fallback : value;
    }

    private void OnLanguageChanged(object? sender, LanguageChangedEventArgs e)
    {
        if (!_disposed && LastSnapshot is { } snap)
        {
            _ = RunOnUiThreadAsync(() =>
            {
                if (!_disposed)
                {
                    ApplySnapshot(snap);
                }
            });
        }
    }

    private Task RunOnUiThreadAsync(Action action)
    {
        Dispatcher? dispatcher = UiDispatcherOverride ?? Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }

        return dispatcher.InvokeAsync(action).Task;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        LanguageChangedEventManager.RemoveHandler(_localization, OnLanguageChanged);

        if (_refreshTimer is not null)
        {
            _refreshTimer.Stop();
            _refreshTimer.Tick -= OnAutoRefreshTimerTick;
        }

        Disposed?.Invoke(this, EventArgs.Empty);
    }
}
