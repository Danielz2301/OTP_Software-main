namespace OTPSoftware.App.ViewModels;

using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Media;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using OTPSoftware.App.Interfaces;
using OTPSoftware.App.Services;
using OTPSoftware.Core.Display;
using OTPSoftware.Core.Helpers;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;
using OTPSoftware.Core.Services;

/// <summary>
/// Partial class of <see cref="MainViewModel"/> implementing machine log loading, realtime tail polling,
/// camera health checks, and machine file configuration.
/// </summary>
public sealed partial class MainViewModel
{
    private readonly Dictionary<string, LogTailState?> _tailStates = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, LogTailState?> _unloadTailStates = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _unloadIncompleteMachines = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _unloadVerifiedHealthyMachines = new(StringComparer.OrdinalIgnoreCase);
    // Expand query bounds by ±3m so SqliteHistoryStore's own ±2m margin yields ±5m total (matching LogTailReaderService.UnloadPruneMargin).
    private static readonly TimeSpan UnloadHistoryBoundaryMargin = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan OtpRotationFallbackOverlap = TimeSpan.FromHours(12);
    private static readonly TimeSpan UnloadRotationFallbackOverlap = TimeSpan.FromMinutes(5);
    private const string StreamKindOtp = "otp";
    private const string StreamKindUnload = "unload";
    internal const int MaxPendingRealtimeBatches = 64;

    private readonly Channel<IReadOnlyList<MachineTailReadResult>> _pendingRealtimeChannel =
        CreatePendingChannel<IReadOnlyList<MachineTailReadResult>>(MaxPendingRealtimeBatches);
    private readonly Channel<IReadOnlyList<MachineUnloadReadResult>> _pendingUnloadChannel =
        CreatePendingChannel<IReadOnlyList<MachineUnloadReadResult>>(MaxPendingRealtimeBatches);
    private CancellationTokenSource? _unloadLoadCts;
    private long _unloadLoadGeneration;

    internal HistoryPersistenceCoordinator HistoryCoordinator => _historyCoordinator;

    internal static Channel<IReadOnlyList<MachineTailReadResult>> CreatePendingRealtimeChannel(
        int capacity = MaxPendingRealtimeBatches) =>
        CreatePendingChannel<IReadOnlyList<MachineTailReadResult>>(capacity);

    private static Channel<T> CreatePendingChannel<T>(int capacity = MaxPendingRealtimeBatches) =>
        Channel.CreateBounded<T>(new BoundedChannelOptions(capacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleWriter = false,
            SingleReader = false,
            AllowSynchronousContinuations = false
        });

    private void EnqueuePendingBatch<T>(Channel<T> channel, T batch, string streamKind)
    {
        const int maxAttempts = MaxPendingRealtimeBatches + 8;
        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            if (channel.Writer.TryWrite(batch))
                return;

            _historyCoordinator.MarkStreamDirty(streamKind);
            if (!channel.Reader.TryRead(out _) && channel.Writer.TryWrite(batch))
                return;
        }
    }

    private void ClearPendingRealtimeBatches()
    {
        while (_pendingRealtimeChannel.Reader.TryRead(out _))
        {
        }
        while (_pendingUnloadChannel.Reader.TryRead(out _))
        {
        }
    }
    private DispatcherTimer? _stateSaveDebounceTimer;
    private bool _hasPendingStateSave;
    private bool _rtHadProblem;
    private bool _cameraHealthBusy;
    private bool _isLoadingLogs;
    private bool _suppressStateSave;
    private bool _isBrowsingMachineConfig;
    private bool _isApplyingBrowseResult;
    private bool _lastCanEditMachineConfig = true;
    private DateTime _lastCameraHealthCheckUtc = DateTime.MinValue;
    private DateTime? _loadedWindowStart;
    private DateTime? _loadedWindowEnd;
    private long _lastRamRetentionCutoffTicks;

    // --- Machine Log File Loading & Real-time Properties ---

    public bool IsBusy
    {
        get => field;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged();
                NotifyMachineConfigEditStateChanged();
                if (!value && !_isLoadingLogs && !_disposed)
                {
                    FlushPendingRealtimeBatches();
                }
            }
        }
    }

    public ICommand LoadLogCommand { get; }

    public ICommand ToggleRealtimeCommand { get; }

    public string RealtimeButtonText
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "Start Real-time";

    public bool IsRealtimeActive
    {
        get => field;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsNotRealtimeActive));
                NotifyMachineConfigEditStateChanged();
            }
        }
    }

    public bool IsNotRealtimeActive => !IsRealtimeActive;

    public bool CanEditMachineConfig => !IsRealtimeActive && !IsBusy && !_isBrowsingMachineConfig;

    private void SetIsBrowsingMachineConfig(bool value)
    {
        if (_isBrowsingMachineConfig != value)
        {
            _isBrowsingMachineConfig = value;
            NotifyMachineConfigEditStateChanged();
        }
    }

    private void NotifyMachineConfigEditStateChanged()
    {
        bool current = CanEditMachineConfig;
        if (_lastCanEditMachineConfig == current)
            return;

        _lastCanEditMachineConfig = current;
        OnPropertyChanged(nameof(CanEditMachineConfig));
        foreach (var row in MachineRows)
        {
            row.NotifyCanEditChanged();
        }
    }

    public string RealtimeStatusText
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "Real-time: Stopped";

    public string RealtimeStatusColor
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "#64748B";

    public ObservableCollection<CameraHealthStatus> CameraHealthItems
    {
        get => field;
        set { if (!ReferenceEquals(field, value)) { field = value; OnPropertyChanged(); } }
    } = [];

    public ICommand RefreshCameraHealthCommand { get; }

    // --- Initialization & Lifecycle ---

    private void InitializeMachinesAndUserState(string? initialLogFile, string? initialLogFile2)
    {
        var userState = _settingsService.LoadUserState(AppRootDir);
        if (!_hasCustomLocalizationService && !string.IsNullOrWhiteSpace(userState.Language))
        {
            _localization.SetLanguage(userState.Language);
        }

        var userMachinesByName = userState.Machines?
            .Where(m => !string.IsNullOrWhiteSpace(m.Name))
            .ToDictionary(m => m.Name, StringComparer.OrdinalIgnoreCase)
            ?? new Dictionary<string, UserMachineState>(StringComparer.OrdinalIgnoreCase);

        _suppressFilterEvents = true;
        try
        {
            AutoScroll = userState.AutoScroll;
            SoundAlert = userState.SoundAlert;
            SelectedTabIndex = 0;

            foreach (var oldRow in MachineRows)
            {
                oldRow.PropertyChanged -= OnMachineRowPropertyChanged;
            }

            var machines = _settings.Machines.ToList();
            var rows = new ObservableCollection<MachineRowViewModel>();
            var sourceFilters = new ObservableCollection<string> { _localization.Get("Filter_AllMachines") };

            for (int i = 0; i < machines.Count; i++)
            {
                var m = machines[i];
                bool enabled = m.Enabled;
                string logPath = m.LogPath;
                string mesLogPath = m.MesLogPath;
                string unloadLogPath = m.UnloadLogPath;

                if (userMachinesByName.TryGetValue(m.Name, out var savedMachine))
                {
                    enabled = savedMachine.Enabled;
                    if (!string.IsNullOrWhiteSpace(savedMachine.LogPath))
                        logPath = savedMachine.LogPath;
                    if (!string.IsNullOrWhiteSpace(savedMachine.MesLogPath))
                        mesLogPath = savedMachine.MesLogPath;
                    if (!string.IsNullOrWhiteSpace(savedMachine.UnloadLogPath))
                        unloadLogPath = savedMachine.UnloadLogPath;
                }

                if (i == 0 && !string.IsNullOrEmpty(initialLogFile))
                {
                    logPath = initialLogFile;
                    string? initDir = Path.GetDirectoryName(initialLogFile);
                    if (!string.IsNullOrWhiteSpace(initDir))
                    {
                        mesLogPath = Path.Combine(initDir, "MES_1.log");
                    }
                    unloadLogPath = SettingsService.ResolveUnloadLogPath(logPath);
                    enabled = true;
                }
                else if (i == 1 && !string.IsNullOrEmpty(initialLogFile2))
                {
                    logPath = initialLogFile2;
                    string? initDir2 = Path.GetDirectoryName(initialLogFile2);
                    if (!string.IsNullOrWhiteSpace(initDir2))
                    {
                        mesLogPath = Path.Combine(initDir2, "MES_1.log");
                    }
                    unloadLogPath = SettingsService.ResolveUnloadLogPath(logPath);
                    enabled = true;
                }

                var style = GuiDisplayState.GetMachineVisualStyle(m.Name, _settings);
                var row = new MachineRowViewModel(
                    name: m.Name,
                    enabled: enabled,
                    color: style.Foreground,
                    bgColor: style.Background,
                    logPath: logPath,
                    mesLogPath: mesLogPath,
                    onChanged: _ => ScheduleUserStateSave(),
                    onBrowseRequested: HandleMachineBrowseRequestAsync,
                    dialogService: _dialogService,
                    localizationService: _localization,
                    unloadLogPath: unloadLogPath,
                    canEditConfig: () => CanEditMachineConfig);
                row.PropertyChanged += OnMachineRowPropertyChanged;

                rows.Add(row);
                sourceFilters.Add(_localization.Format("Filter_OnlyMachineFormat", m.Name));
            }

            MachineRows = rows;
            SourceFilterItems = sourceFilters;
            SelectedSourceIndex = 0;
            IsMachineConfigExpanded = rows.Count > 0 && !rows.Any(m => m.Enabled && !string.IsNullOrWhiteSpace(m.LogPath));

            if (machines.Count > 0)
            {
                string namesStr = string.Join(" + ", machines.Select(m => m.Name));
                AppSubtitle = _localization.Format("Header_SubtitleMachines", machines.Count, namesStr);
            }
        }
        finally
        {
            _suppressFilterEvents = false;
        }

        RefreshTrustedRoots();
    }

    private bool ShouldAbortMachineBrowse(CancellationToken shutdownToken) =>
        _disposed ||
        shutdownToken.IsCancellationRequested ||
        IsRealtimeActive ||
        Volatile.Read(ref _busyRefCount) > 1;

    private void ApplyBrowseRowMutation(Action mutate)
    {
        _suppressStateSave = true;
        _isApplyingBrowseResult = true;
        try
        {
            mutate();
        }
        finally
        {
            _isApplyingBrowseResult = false;
            _suppressStateSave = false;
        }
    }

    internal async Task HandleMachineBrowseRequestAsync(MachineRowViewModel row, string kind)
    {
        if (IsRealtimeActive)
        {
            SetStatusLoc("Status_StopRtBeforeModify", "#F59E0B");
            return;
        }

        if (_isBrowsingMachineConfig || IsBusy || (LoadLogCommand is AsyncRelayCommand activeLoadCmd && !activeLoadCmd.CanExecute(null)))
        {
            SetStatusLoc("Status_BusyLoadingLogs", "#F59E0B");
            return;
        }

        CancellationToken shutdownToken = TryCaptureShutdownToken();
        if (_disposed || shutdownToken.IsCancellationRequested)
            return;

        IDisposable? busyScope = null;
        bool triggerOtpLoad = false;
        bool normalizedFromRotated = false;
        string? normalizedOtpFileName = null;

        try
        {
            SetIsBrowsingMachineConfig(true);
            busyScope = EnterBusyScope();

            if (ShouldAbortMachineBrowse(shutdownToken))
                return;

            bool isMes = string.Equals(kind, "MES", StringComparison.OrdinalIgnoreCase);
            bool isUnload = string.Equals(kind, "UNLOAD", StringComparison.OrdinalIgnoreCase);
            string titleKey = isMes
                ? "Dlg_SelectMesTitleFormat"
                : isUnload
                    ? "Dlg_SelectUnloadTitleFormat"
                    : "Dlg_SelectOtpTitleFormat";
            string title = _localization.Format(titleKey, row.Name);
            string initialDir = await Task.Run(() =>
            !SecurityPathValidator.IsUncLikePath(AppRootDir) && Directory.Exists(AppRootDir)
                ? AppRootDir
                : Environment.CurrentDirectory).ConfigureAwait(true);

            if (ShouldAbortMachineBrowse(shutdownToken))
                return;

            string? selectedFile = _dialogService.ShowOpenFileDialog(
                title,
                MachineRowViewModel.LogFileDialogFilter,
                initialDir);

            if (string.IsNullOrWhiteSpace(selectedFile))
                return;

            if (ShouldAbortMachineBrowse(shutdownToken))
                return;

            if (isMes)
            {
                ApplyBrowseRowMutation(() => row.MesLogPath = selectedFile);

                SetStatusLoc("Status_UpdatedMesFileFormat", "#38BDF8", row.Name);
                SaveCurrentUserState();
                InvalidateSpcMesCache(clearRecords: true);
                if (IsSpcHistogramViewActive())
                {
                    TriggerSpcMesLoadIfNeeded(DisplayState.ScopeUnits);
                }
            }
            else if (isUnload)
            {
                string selectedUnloadPath = selectedFile;
                var identity = LogFileFamilyHelper.ParseFileFamilyIdentity(selectedUnloadPath);
                if (identity is { RequestedRotationIndex: > 0 } && !string.IsNullOrWhiteSpace(identity.ActiveFilePath))
                {
                    bool activeExists = await CheckFileExistsBoundedAsync(identity.ActiveFilePath, shutdownToken);
                    if (ShouldAbortMachineBrowse(shutdownToken))
                        return;
                    if (activeExists)
                    {
                        selectedUnloadPath = identity.ActiveFilePath;
                    }
                }

                ApplyBrowseRowMutation(() => row.UnloadLogPath = selectedUnloadPath);

                SetStatus($"● {row.Name}: {Path.GetFileName(selectedUnloadPath)}", "#38BDF8");
                SaveCurrentUserState();
            }
            else
            {
                string selectedOtpPath = selectedFile;
                var identity = LogFileFamilyHelper.ParseFileFamilyIdentity(selectedOtpPath);
                if (identity is { RequestedRotationIndex: > 0 } && !string.IsNullOrWhiteSpace(identity.ActiveFilePath))
                {
                    bool activeExists = await CheckFileExistsBoundedAsync(identity.ActiveFilePath, shutdownToken);
                    if (ShouldAbortMachineBrowse(shutdownToken))
                        return;
                    if (activeExists)
                    {
                        selectedOtpPath = identity.ActiveFilePath;
                        normalizedFromRotated = true;
                    }
                }

                string? parentDir = Path.GetDirectoryName(selectedOtpPath);
                string? autoMesToApply = null;
                if (!string.IsNullOrWhiteSpace(parentDir))
                {
                    string autoMes = Path.Combine(parentDir, "MES_1.log");
                    if (string.IsNullOrWhiteSpace(row.MesLogPath))
                    {
                        autoMesToApply = autoMes;
                    }
                    else
                    {
                        bool reachable = await _cameraImageService.TestHostReachableAsync(autoMes, _tuning.ImageHostTimeoutMs, shutdownToken);
                        if (ShouldAbortMachineBrowse(shutdownToken))
                            return;
                        if (reachable && await CheckFileExistsBoundedAsync(autoMes, shutdownToken))
                        {
                            autoMesToApply = autoMes;
                        }
                        if (ShouldAbortMachineBrowse(shutdownToken))
                            return;
                    }
                }

                ApplyBrowseRowMutation(() =>
                {
                    row.LogPath = selectedOtpPath;
                    row.Enabled = true;
                    row.UnloadLogPath = SettingsService.ResolveUnloadLogPath(selectedOtpPath);
                    if (!string.IsNullOrWhiteSpace(autoMesToApply))
                    {
                        row.MesLogPath = autoMesToApply;
                    }
                });

                SaveCurrentUserState();
                triggerOtpLoad = true;
                normalizedOtpFileName = Path.GetFileName(selectedOtpPath);
            }
        }
        catch (OperationCanceledException) when (_disposed || shutdownToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _errorLogger.LogException(ex, "HandleMachineBrowseRequest");
            SetStatusLoc("Status_ErrorConfigLogPathFormat", "#EF4444", ex.Message);
        }
        finally
        {
            _isBrowsingMachineConfig = false;
            busyScope?.Dispose();
            busyScope = null;
            NotifyMachineConfigEditStateChanged();
        }

        if (triggerOtpLoad &&
            !_disposed &&
            !shutdownToken.IsCancellationRequested &&
            !IsRealtimeActive &&
            !IsBusy)
        {
            if (LoadLogCommand is AsyncRelayCommand asyncLoad)
            {
                await asyncLoad.ExecuteAsync(null);
            }
            else
            {
                await LoadLogsAsync();
            }

            if (normalizedFromRotated && !_disposed && !shutdownToken.IsCancellationRequested)
            {
                SetStatusLoc("Status_NormalizedRotatedFormat", "#38BDF8", normalizedOtpFileName!);
            }
        }
    }

    private async Task<bool> CheckFileExistsBoundedAsync(string path, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        if (!SecurityPathValidator.IsUncLikePath(path))
            return File.Exists(path);

        if (_cameraImageService.IsHostCircuitOpen(path))
            return false;

        int timeoutMs = Math.Max(1000, _tuning.LogHostTimeoutMs);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeoutMs);

        Task<bool> checkTask = Task.Run(() => File.Exists(path), cts.Token);
        try
        {
            return await checkTask.WaitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (!checkTask.IsCompleted)
            {
                _ = checkTask.ContinueWith(
                    static t => _ = t.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
            _cameraImageService.MarkHostUnreachable(path);
            return false;
        }
    }

    public async Task OnLoadedAsync()
    {
        SetStatusLoc("Status_Ready", "#38BDF8");
        if (!string.IsNullOrWhiteSpace(_settings.LoadError))
        {
            SetStatus($"{_settings.LoadError}", "#F59E0B");
        }

        SyncCameraHealthBadgesToEnabledMachines();

        if (IsSpcHistogramViewActive())
        {
            TriggerSpcMesLoadIfNeeded(DisplayState.ScopeUnits);
        }

        if (!_backgroundMonitor.IsCameraHealthPolling)
        {
            _backgroundMonitor.StartCameraHealthPolling(
                GetEnabledCameraEndpoints,
                ApplyCameraHealthStatuses);

            await UpdateCameraHealthAsync(force: true);
        }
    }

    public void OnWindowClosing()
    {
        if (PersistUserStateOnClose)
        {
            try
            {
                SaveCurrentUserState();
            }
            catch (Exception ex)
            {
                _errorLogger.LogException(ex, "OnWindowClosing.SaveUserState");
            }
        }

        StopBackgroundActivities();
    }

    private sealed class CameraEndpointKeyComparer : IEqualityComparer<(string Code, string Root)>
    {
        public static readonly CameraEndpointKeyComparer Instance = new();

        public bool Equals((string Code, string Root) x, (string Code, string Root) y) =>
            StringComparer.OrdinalIgnoreCase.Equals(x.Code, y.Code) &&
            StringComparer.OrdinalIgnoreCase.Equals(x.Root, y.Root);

        public int GetHashCode((string Code, string Root) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Code),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Root));
    }

    internal IReadOnlyList<CameraEndpointDescriptor> GetEnabledCameraEndpoints()
    {
        var enabledMachines = new HashSet<string>(
            MachineRows.Where(m => m.Enabled).Select(m => m.Name),
            StringComparer.OrdinalIgnoreCase);

        if (enabledMachines.Count == 0)
        {
            return [];
        }

        // Restrict to enabled machines before GetCameraEndpoints deduplicates (Code, Root).
        var enabledConfigs = _settings.Machines
            .Where(m => enabledMachines.Contains(m.Name))
            .ToArray();
        var filteredSettings = _settings with { Machines = enabledConfigs };

        return _cameraImageService.GetCameraEndpoints(filteredSettings)
            .Where(ep => string.IsNullOrWhiteSpace(ep.Machine) || enabledMachines.Contains(ep.Machine))
            .ToList();
    }

    private void SyncCameraHealthBadgesToEnabledMachines()
    {
        var existingByCodeAndRoot = new Dictionary<(string Code, string Root), CameraHealthStatus>(
            CameraEndpointKeyComparer.Instance);
        foreach (var item in CameraHealthItems)
        {
            existingByCodeAndRoot.TryAdd((item.Code, item.Root), item);
        }

        var enabledEndpoints = GetEnabledCameraEndpoints();
        var next = enabledEndpoints.Select(ep => existingByCodeAndRoot.TryGetValue((ep.Code, ep.Root), out var prev)
            ? prev
            : new CameraHealthStatus
            {
                Code = ep.Code,
                Machine = ep.Machine,
                Root = ep.Root,
                Host = ep.Host,
                Label = ep.Label,
                Online = false
            }).ToList();

        ApplyCameraHealthStatuses(next);
    }

    private void OnMachineRowPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_disposed || IsRealtimeActive || (IsBusy && !_isApplyingBrowseResult))
            return;

        if (e.PropertyName == nameof(MachineRowViewModel.Enabled))
        {
            SyncCameraHealthBadgesToEnabledMachines();
        }

        if (e.PropertyName is nameof(MachineRowViewModel.Enabled)
            or nameof(MachineRowViewModel.LogPath)
            or nameof(MachineRowViewModel.MesLogPath)
            or nameof(MachineRowViewModel.UnloadLogPath))
        {
            if (sender is MachineRowViewModel row && !string.IsNullOrWhiteSpace(row.Name))
            {
                string machineKey = row.Name.Trim();
                _unloadIncompleteMachines.TryRemove(machineKey, out _);
                _unloadVerifiedHealthyMachines.TryRemove(machineKey, out _);

                if (e.PropertyName == nameof(MachineRowViewModel.Enabled))
                {
                    InvalidateCheckpointEligibility(machineKey, StreamKindOtp);
                    InvalidateCheckpointEligibility(machineKey, StreamKindUnload);
                }
                else if (e.PropertyName == nameof(MachineRowViewModel.LogPath))
                {
                    InvalidateCheckpointEligibility(machineKey, StreamKindOtp);
                    if (string.IsNullOrWhiteSpace(row.UnloadLogPath))
                    {
                        InvalidateCheckpointEligibility(machineKey, StreamKindUnload);
                    }
                }
                else if (e.PropertyName == nameof(MachineRowViewModel.UnloadLogPath))
                {
                    InvalidateCheckpointEligibility(machineKey, StreamKindUnload);
                }
            }

            if (e.PropertyName is nameof(MachineRowViewModel.LogPath)
                or nameof(MachineRowViewModel.MesLogPath)
                or nameof(MachineRowViewModel.UnloadLogPath))
            {
                RefreshTrustedRoots();
            }

            InvalidateSpcMesCache(clearRecords: true);
            if (IsSpcHistogramViewActive())
            {
                TriggerSpcMesLoadIfNeeded(DisplayState.ScopeUnits);
            }
        }
    }

    private void ScheduleUserStateSave()
    {
        if (_suppressStateSave || _disposed) return;

        _hasPendingStateSave = true;
        if (Application.Current?.Dispatcher is null)
        {
            SaveCurrentUserState();
            return;
        }

        if (_stateSaveDebounceTimer is null)
        {
            _stateSaveDebounceTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(400)
            };
            _stateSaveDebounceTimer.Tick += OnStateSaveDebounceTimerTick;
        }

        _stateSaveDebounceTimer.Stop();
        _stateSaveDebounceTimer.Start();
    }

    private void OnStateSaveDebounceTimerTick(object? sender, EventArgs e)
    {
        SaveCurrentUserState();
    }

    public void SaveCurrentUserState()
    {
        _hasPendingStateSave = false;
        _stateSaveDebounceTimer?.Stop();
        if (_suppressStateSave) return;
        try
        {
            var machineStates = MachineRows
                .Select(m => new UserMachineState(m.Name, m.LogPath, m.MesLogPath, m.Enabled, m.UnloadLogPath))
                .ToList();

            var state = new UserState
            {
                SelectedTab = SelectedTabIndex,
                Machines = machineStates,
                AutoScroll = AutoScroll,
                SoundAlert = SoundAlert,
                Language = _localization.CurrentLanguage
            };

            _settingsService.SaveUserState(AppRootDir, state);
        }
        catch (Exception ex)
        {
            _errorLogger.LogException(ex, "SaveCurrentUserState");
        }
    }

    public void StopBackgroundActivities()
    {
        try
        {
            _filterDebounceTimer?.Stop();
            _stateSaveDebounceTimer?.Stop();
            _heatmapSyncTimer?.Stop();
            CancelPendingUnloadLoad();
            CancelActiveSpcMesLoad();
            _backgroundMonitor.StopAll();
        }
        catch (Exception ex)
        {
            _errorLogger.LogException(ex, "StopBackgroundActivities");
        }
    }

    // --- Log Loading & Real-time Monitoring ---

    private void ShowNotificationIfInteractive(string message, string title, DialogMessageSeverity severity)
    {
        if (!_hasCustomDialogService && Application.Current is null) return;

        _dialogService.ShowMessage(message, title, severity);
    }

    public async Task LoadLogsAsync()
    {
        if (IsBusy) return;
        if (_hasPendingStateSave) SaveCurrentUserState();

        var enabledMachines = MachineRows.Where(m => m.Enabled).ToList();
        if (enabledMachines.Count == 0)
        {
            string allNames = string.Join(", ", MachineRows.Select(m => m.Name));
            ShowNotificationIfInteractive(
                _localization.Format("Dlg_EnableOneMachineFormat", allNames),
                _localization.Get("Dlg_NotificationTitle"),
                DialogMessageSeverity.Warning);
            return;
        }

        if (IsRealtimeActive)
        {
            ToggleRealtime();
        }

        _backgroundMonitor.StopPendingTailJobs();
        CancelPendingUnloadLoad();

        _suppressFilterEvents = true;
        try
        {
            SetTimeFilterState(TimePresetFilter.None);
        }
        finally
        {
            _suppressFilterEvents = false;
        }

        long cutoffTicks = ComputeHistoryCutoffTicks();
        DateTime cutoffLocal = new DateTime(cutoffTicks, DateTimeKind.Local);
        DateTime? loadStartTime = cutoffLocal;
        DateTime? loadEndTime = null;
        _loadedWindowStart = loadStartTime;
        _loadedWindowEnd = loadEndTime;
        _lastRamRetentionCutoffTicks = cutoffTicks;

        using var busyScope = EnterBusyScope();
        _isLoadingLogs = true;
        var warnings = new List<string>();
        string? errMessage = null;
        CancellationToken shutdownToken = default;

        try
        {
            ClearPendingRealtimeBatches();
            SetStatusLoc("Status_ReadingLogs", "#F59E0B");

            CancelPendingFilterRebuild();
            DisplayState.Clear();
            _lastComputedStats = null;
            _checkpointEligibleStreams.Clear();
            _lastObservedStreamOffsets.Clear();
            _lastCheckpointMaxTimestampTicks.Clear();
            _syncedDbGeneration = 0;
            _unitsByMachinePanel.Clear();
            _lastRenderedChartNgCount = -1;
            _lastRenderedChartTotalCount = -1;
            _lastRenderedChartScopeSig = null;
            InvalidateSpcMesCache(clearRecords: true);
            _unloadEnrichmentStore.Clear();
            _mesDetailService.ClearUnloadCache();
            _tailStates.Clear();
            _unloadTailStates.Clear();
            _unloadIncompleteMachines.Clear();
            _unloadVerifiedHealthyMachines.Clear();
            _unfilteredConsecutiveNg.Clear();
            IsAlertVisible = false;
            _latestAlertPanelName = null;
            _latestAlertSource = null;
            _latestAlertFixtureKey = null;
            _latestAlertFixtureResetObserved = false;
            _latestAlertSeverityTier = 0;
            _latestAlertStreak = 0;

            var states = new List<LogTailState>(enabledMachines.Count);
            var unloadStates = new List<LogTailState>(enabledMachines.Count);
            foreach (var m in enabledMachines)
            {
                string p = LogFileFamilyHelper.ResolveActiveLogPath(m.LogPath?.Trim() ?? string.Empty);
                if (!string.IsNullOrWhiteSpace(p))
                {
                    var st = _logTailReaderService.CreateTailState(p, m.Name);
                    _tailStates[m.Name] = st;
                    states.Add(st);
                }

                string resolvedUnload = SettingsService.ResolveUnloadLogPath(m.LogPath, m.UnloadLogPath);
                string activeUnload = LogFileFamilyHelper.ResolveActiveLogPath(resolvedUnload);
                if (!string.IsNullOrWhiteSpace(activeUnload))
                {
                    var ust = _logTailReaderService.CreateTailState(activeUnload, m.Name);
                    _unloadTailStates[m.Name] = ust;
                    unloadStates.Add(ust);
                }
            }

            if (states.Count == 0 && unloadStates.Count == 0 && _historyStore is null)
            {
                SetStatusLoc("Status_LoadedZeroRecords", "#10B981");
                await ApplyFilterAsync();
                return;
            }

            shutdownToken = TryCaptureShutdownToken();
            if (_disposed || shutdownToken.IsCancellationRequested)
                return;

            if (_historyStore is not null)
            {
                await TriggerPurgeBestEffortAsync(shutdownToken);
                if (_disposed || shutdownToken.IsCancellationRequested)
                    return;
            }

            long dbGenBefore = _historyStore?.DatabaseGeneration ?? 0;
            long cutoffUtcTicks = ComputeCutoffUtcTicks(cutoffLocal);

            long loadGen = Interlocked.Increment(ref _unloadLoadGeneration);
            var localUnloadCts = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken);
            var prevUnloadCts = Interlocked.Exchange(ref _unloadLoadCts, localUnloadCts);
            CancelAndDisposeCtsSafe(prevUnloadCts);

            var machineNames = enabledMachines
                .Select(static m => m.Name.Trim())
                .Where(static n => n.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            var machineConfigs = enabledMachines
                .Select(m => new MachineConfig
                {
                    Name = m.Name,
                    Enabled = m.Enabled,
                    LogPath = m.LogPath,
                    MesLogPath = m.MesLogPath,
                    UnloadLogPath = m.UnloadLogPath
                })
                .ToArray();

            int maxRetainedRows = _tuning.MaxRetainedUnits > 0 ? _tuning.MaxRetainedUnits : 0;
            Task<(bool Ok, IReadOnlyList<UnitRecord> Data)> sqliteUnitsTask = _historyStore is not null
                ? QueryHistoryUnitsWithStatusBestEffortAsync(
                    machineNames,
                    loadStartTime,
                    loadEndTime,
                    maxRetainedRows,
                    shutdownToken)
                : Task.FromResult<(bool Ok, IReadOnlyList<UnitRecord> Data)>((true, []));

            Task<(bool Ok, IReadOnlyList<SyncCheckpoint> Data)> sqliteCheckpointsTask = _historyStore is not null
                ? QueryHistoryCheckpointsWithStatusBestEffortAsync(machineNames, shutdownToken)
                : Task.FromResult<(bool Ok, IReadOnlyList<SyncCheckpoint> Data)>((true, []));

            Task dictionaryLoadTask = (states.Count > 0 || unloadStates.Count > 0)
                ? LoadAoiDefectDictionaryBestEffortAsync(machineConfigs, localUnloadCts.Token)
                : Task.CompletedTask;

            bool unitsOk;
            IReadOnlyList<UnitRecord> sqliteUnits;
            bool unloadsOk;
            IReadOnlyList<UnloadRecordInfo> sqliteUnloadRuns;
            bool cpsOk;
            IReadOnlyList<SyncCheckpoint> sqliteCheckpoints;

            if (maxRetainedRows <= 0)
            {
                Task<(bool Ok, IReadOnlyList<UnloadRecordInfo> Data)> sqliteUnloadTask = _historyStore is not null
                    ? QueryHistoryUnloadRunsWithStatusBestEffortAsync(
                        machineNames,
                        ExpandBoundaryTime(loadStartTime, -UnloadHistoryBoundaryMargin),
                        ExpandBoundaryTime(loadEndTime, UnloadHistoryBoundaryMargin),
                        maxRows: 0,
                        shutdownToken)
                    : Task.FromResult<(bool Ok, IReadOnlyList<UnloadRecordInfo> Data)>((true, []));

                // Await GeneralCfg dictionary AND SQLite health/checkpoints BEFORE any SMB OTP or UnLoad read starts.
                await Task.WhenAll(sqliteUnitsTask, sqliteUnloadTask, sqliteCheckpointsTask, dictionaryLoadTask);
                if (_disposed || shutdownToken.IsCancellationRequested)
                    return;

                (unitsOk, sqliteUnits) = await sqliteUnitsTask;
                (unloadsOk, sqliteUnloadRuns) = await sqliteUnloadTask;
                (cpsOk, sqliteCheckpoints) = await sqliteCheckpointsTask;
            }
            else
            {
                // When MaxRetainedUnits > 0, resolve retained units first so multi-run panels cannot starve older retained units under LIMIT.
                await Task.WhenAll(sqliteUnitsTask, sqliteCheckpointsTask, dictionaryLoadTask);
                if (_disposed || shutdownToken.IsCancellationRequested)
                    return;

                (unitsOk, sqliteUnits) = await sqliteUnitsTask;
                (cpsOk, sqliteCheckpoints) = await sqliteCheckpointsTask;

                DateTime? effectiveUnloadStart = loadStartTime;
                if (sqliteUnits.Count >= maxRetainedRows &&
                    sqliteUnits[0].Timestamp is { } oldestRetainedTs &&
                    (!effectiveUnloadStart.HasValue || oldestRetainedTs > effectiveUnloadStart.Value))
                {
                    effectiveUnloadStart = oldestRetainedTs;
                }

                (unloadsOk, sqliteUnloadRuns) = _historyStore is not null
                    ? await QueryHistoryUnloadRunsWithStatusBestEffortAsync(
                        machineNames,
                        ExpandBoundaryTime(effectiveUnloadStart, -UnloadHistoryBoundaryMargin),
                        ExpandBoundaryTime(loadEndTime, UnloadHistoryBoundaryMargin),
                        maxRows: 0,
                        shutdownToken)
                    : (true, []);
                if (_disposed || shutdownToken.IsCancellationRequested)
                    return;
            }
            bool sqliteClean = _historyStore is not null &&
                               unitsOk &&
                               unloadsOk &&
                               cpsOk &&
                               _historyStore.DatabaseGeneration == dbGenBefore;

            if (states.Count == 0 && unloadStates.Count == 0 && sqliteUnits.Count == 0)
            {
                SetStatusLoc("Status_LoadedZeroRecords", "#10B981");
                await ApplyFilterAsync();
                return;
            }

            if (states.Count == 0 && unloadStates.Count == 0 && sqliteUnits.Count > 0)
            {
                await LoadAoiDefectDictionaryBestEffortAsync(machineConfigs, localUnloadCts.Token);
                if (_disposed || shutdownToken.IsCancellationRequested)
                    return;
            }

            var checkpointsByKey = IndexCheckpointsByStream(sqliteCheckpoints);
            var (otpFullStates, otpCatchUpStates, otpCatchUpCheckpoints) = PartitionStatesByCheckpoint(
                states,
                StreamKindOtp,
                sqliteClean,
                checkpointsByKey,
                cutoffTicks,
                cutoffUtcTicks);
            var (unloadFullStates, unloadCatchUpStates, unloadCatchUpCheckpoints) = PartitionStatesByCheckpoint(
                unloadStates,
                StreamKindUnload,
                sqliteClean,
                checkpointsByKey,
                cutoffTicks,
                cutoffUtcTicks);

            Task<List<MachineTailReadResult>> otpPipelineTask = states.Count > 0
                ? ExecuteOtpLoadPipelineAsync(
                    otpFullStates,
                    otpCatchUpStates,
                    otpCatchUpCheckpoints,
                    cutoffLocal,
                    loadStartTime,
                    loadEndTime,
                    shutdownToken)
                : Task.FromResult(new List<MachineTailReadResult>());

            Task<List<MachineUnloadReadResult>> unloadPipelineTask = unloadStates.Count > 0
                ? ExecuteUnloadLoadPipelineAsync(
                    unloadFullStates,
                    unloadCatchUpStates,
                    unloadCatchUpCheckpoints,
                    cutoffLocal,
                    loadGen,
                    loadStartTime,
                    loadEndTime,
                    localUnloadCts.Token)
                : Task.FromResult(new List<MachineUnloadReadResult>());

            await Task.WhenAll(otpPipelineTask, unloadPipelineTask);
            if (_disposed || shutdownToken.IsCancellationRequested)
                return;

            var results = await otpPipelineTask;
            var unloadResults = await unloadPipelineTask;

            var validLists = new List<IReadOnlyList<UnitRecord>>(results.Count);
            var smbUnitsToPersist = new List<UnitRecord>();
            var otpRecordsMaxTsByState = new Dictionary<LogTailState, long>(ReferenceEqualityComparer.Instance);

            foreach (var r in results)
            {
                var st = r.State;
                string? errText = !string.IsNullOrWhiteSpace(r.ErrorMessage) ? r.ErrorMessage : (r.Snapshot?.ErrorText ?? st.ErrorText);
                if (r.TimedOut)
                {
                    string detail = !string.IsNullOrWhiteSpace(errText) ? $"\n({errText})" : string.Empty;
                    warnings.Add(_localization.Format("Dlg_TimedOutReadingLogFormat", st.Source, st.Path, detail));
                    continue;
                }
                bool initialized = r.Snapshot?.Initialized ?? st.Initialized;
                bool hasError = !string.IsNullOrWhiteSpace(errText);
                if (r.Unreachable || !initialized || hasError)
                {
                    string detail = !string.IsNullOrWhiteSpace(errText) ? $"\n({errText})" : string.Empty;
                    warnings.Add(_localization.Format("Dlg_CannotConnectLogFormat", st.Source, st.Path, detail));
                    if (r.Unreachable || !initialized || r.Units.Count == 0)
                    {
                        continue;
                    }
                }

                if (r.Units.Count > 0)
                {
                    otpRecordsMaxTsByState[st] = ComputeMaxTimestampTicks(r.Units, static u => u?.Timestamp);
                    validLists.Add(r.Units);
                    smbUnitsToPersist.AddRange(r.Units);
                }
            }

            var smbUnloadRuns = new List<UnloadRecordInfo>();
            var unloadRecordsMaxTsByState = new Dictionary<LogTailState, long>(ReferenceEqualityComparer.Instance);
            foreach (var ur in unloadResults)
            {
                if (ur?.Records is { Count: > 0 })
                {
                    unloadRecordsMaxTsByState[ur.State] = ComputeMaxTimestampTicks(ur.Records, static rec => rec?.Timestamp);
                    smbUnloadRuns.AddRange(ur.Records);
                }
            }

            // Populate UnLoad stores with SQLite history first, then fresh SMB records so SMB wins on identical timestamps.
            if (sqliteUnloadRuns.Count > 0)
            {
                UpsertUnloadRunsToStores(sqliteUnloadRuns);
            }
            if (smbUnloadRuns.Count > 0)
            {
                UpsertUnloadRunsToStores(smbUnloadRuns);
            }

            // Merge SQLite history + SMB units deduplicating by (Source, TimestampTicks, PanelName, Pmnt), keeping newest MaxRetainedUnits
            int preEvictedCount = MergeHistoryAndSmbUnitsBounded(sqliteUnits, validLists, _tuning.MaxRetainedUnits);
            foreach (var r in results)
            {
                if (r.Units is List<UnitRecord> mutable)
                {
                    mutable.Clear();
                }
            }
            if (preEvictedCount > 0)
            {
                DisplayState.State.RecordPreTrimmedEvicted(preEvictedCount);
            }

            // Enrich loaded OTP units with matching UnLoad_1.log records from SQLite + SMB
            _unloadEnrichmentStore.EnrichUnits(DisplayState.AllUnits);
            RebuildUnitsByMachinePanel();
            SeedUnfilteredConsecutiveNg(DisplayState.AllUnits);
            MarkHeatmapRelevantMutation();

            await ApplyFilterAsync();
            if (_disposed || shutdownToken.IsCancellationRequested)
                return;

            SetStatusLoc("Status_LoadedRecordsFormat", "#10B981", DisplayState.AllUnits.Count);

            if (_historyStore is not null)
            {
                long expectedCommitDbGen = sqliteClean ? dbGenBefore : _historyStore.DatabaseGeneration;
                var syncWindow = _historyCoordinator.BeginDataSyncWindow(expectedCommitDbGen);

                long persistCutoffTicks = ComputeHistoryCutoffTicks();
                var eligibleSmbUnits = FilterEligibleByTimestamp(smbUnitsToPersist, static u => u?.Timestamp, persistCutoffTicks);
                if (eligibleSmbUnits.Count > 0)
                {
                    _historyCoordinator.EnqueueUnits(eligibleSmbUnits);
                }

                var eligibleSmbUnloads = FilterEligibleByTimestamp(smbUnloadRuns, static r => r?.Timestamp, persistCutoffTicks);
                if (eligibleSmbUnloads.Count > 0)
                {
                    _historyCoordinator.EnqueueUnloadRuns(eligibleSmbUnloads);
                }

                var (dataCheckpoints, observedRawOffsets) = BuildDataSyncCheckpoints(
                    results,
                    unloadResults,
                    otpRecordsMaxTsByState,
                    unloadRecordsMaxTsByState,
                    sqliteClean,
                    checkpointsByKey);

                var barrierResult = await _historyCoordinator.CommitDataSyncBarrierDetailedAsync(
                    dataCheckpoints,
                    syncWindow,
                    shutdownToken);
                if (_disposed || shutdownToken.IsCancellationRequested)
                    return;

                await TriggerPurgeBestEffortAsync(shutdownToken);
                if (_disposed || shutdownToken.IsCancellationRequested)
                    return;

                if (barrierResult.OtpCommitted || barrierResult.UnloadCommitted)
                {
                    _syncedDbGeneration = expectedCommitDbGen;
                    foreach (var cp in dataCheckpoints)
                    {
                        if (!barrierResult.IsStreamCommitted(cp.StreamKind))
                            continue;

                        var key = (cp.Machine, cp.StreamKind);
                        _checkpointEligibleStreams[key] = cp.ActivePath;
                        _lastCheckpointMaxTimestampTicks[key] = cp.MaxTimestampTicks;
                    }
                    foreach (var (key, rawOffset) in observedRawOffsets)
                    {
                        if (!barrierResult.IsStreamCommitted(key.StreamKind))
                            continue;

                        _lastObservedStreamOffsets[key] = rawOffset;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (_disposed || shutdownToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _errorLogger.LogException(ex, "LoadLogsAsync");
            errMessage = _localization.Format("Dlg_ErrorReadingFileFormat", ex.Message);
            SetStatusLoc("Status_FileReadError", "#EF4444");
        }
        finally
        {
            _isLoadingLogs = false;
        }

        if (_disposed || shutdownToken.IsCancellationRequested)
            return;

        if (!string.IsNullOrEmpty(errMessage))
        {
            ShowNotificationIfInteractive(errMessage, _localization.Get("Dlg_ErrorTitle"), DialogMessageSeverity.Error);
        }
        else if (warnings.Count > 0)
        {
            ShowNotificationIfInteractive(string.Join("\n\n", warnings), _localization.Get("Dlg_ConnWarningTitle"), DialogMessageSeverity.Warning);
        }
    }

    private long ComputeHistoryCutoffTicks()
    {
        int retentionDays = _tuning.ResolveClampedRetentionDays();
        return _timeProvider.GetLocalNow().Date.AddDays(-(retentionDays - 1)).Ticks;
    }

    private static DateTime? ExpandBoundaryTime(DateTime? value, TimeSpan delta)
    {
        if (!value.HasValue)
            return null;

        long ticks = value.Value.Ticks;
        long deltaTicks = delta.Ticks;
        if (deltaTicks < 0)
        {
            return ticks > DateTime.MinValue.Ticks - deltaTicks
                ? new DateTime(ticks + deltaTicks, value.Value.Kind)
                : DateTime.MinValue;
        }

        return ticks < DateTime.MaxValue.Ticks - deltaTicks
            ? new DateTime(ticks + deltaTicks, value.Value.Kind)
            : DateTime.MaxValue;
    }

    private static IReadOnlyList<T> FilterEligibleByTimestamp<T>(
        IReadOnlyList<T> items,
        Func<T, DateTime?> getTimestamp,
        long cutoffTicks)
    {
        if (items.Count == 0)
            return [];

        List<T>? eligible = null;
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (getTimestamp(item) is { } ts && ts.Ticks >= cutoffTicks)
            {
                eligible ??= new List<T>(items.Count);
                eligible.Add(item);
            }
        }

        return eligible is not null ? eligible : [];
    }

    private long ComputeCutoffUtcTicks(DateTime cutoffLocal)
    {
        DateTime unspecified = DateTime.SpecifyKind(cutoffLocal, DateTimeKind.Unspecified);
        return new DateTimeOffset(unspecified, _timeProvider.LocalTimeZone.GetUtcOffset(unspecified)).UtcTicks;
    }

    private static DateTime ComputeRotationFallbackStart(
        SyncCheckpoint cp,
        DateTime cutoffLocal,
        TimeSpan overlap)
    {
        DateTime fallbackStart = cutoffLocal;
        if (cp.MaxTimestampTicks > 0)
        {
            long candTicks = cp.MaxTimestampTicks > overlap.Ticks
                ? cp.MaxTimestampTicks - overlap.Ticks
                : 0L;
            var cand = new DateTime(candTicks, DateTimeKind.Local);
            if (cand > fallbackStart)
            {
                fallbackStart = cand;
            }
        }
        return fallbackStart;
    }

    private static long ComputeMaxTimestampTicks<T>(IReadOnlyList<T> items, Func<T, DateTime?> getTimestamp)
    {
        long max = 0;
        for (int i = 0; i < items.Count; i++)
        {
            if (getTimestamp(items[i]) is { } ts && ts.Ticks > max)
            {
                max = ts.Ticks;
            }
        }
        return max;
    }

    private static Dictionary<(string Machine, string StreamKind), SyncCheckpoint> IndexCheckpointsByStream(
        IReadOnlyList<SyncCheckpoint> checkpoints)
    {
        var map = new Dictionary<(string Machine, string StreamKind), SyncCheckpoint>(
            checkpoints.Count,
            OrdinalIgnoreCaseTupleComparer.Instance);
        for (int i = 0; i < checkpoints.Count; i++)
        {
            var cp = checkpoints[i];
            if (cp is not null && !string.IsNullOrWhiteSpace(cp.Machine) && !string.IsNullOrWhiteSpace(cp.StreamKind))
            {
                map[(cp.Machine.Trim(), cp.StreamKind.Trim())] = cp;
            }
        }
        return map;
    }

    private static bool IsCheckpointEligible(
        SyncCheckpoint cp,
        string activeResolvedPath,
        long cutoffTicks,
        long cutoffUtcTicks) =>
        cp.ByteOffset > 0 &&
        cp.HeadSampleLength > 0 &&
        !string.IsNullOrWhiteSpace(activeResolvedPath) &&
        string.Equals(cp.ActivePath, activeResolvedPath, StringComparison.OrdinalIgnoreCase) &&
        (cp.MaxTimestampTicks >= cutoffTicks || cp.UpdatedUtcTicks >= cutoffUtcTicks);

    private static void RestoreStateFromCheckpoint(LogTailState st, SyncCheckpoint cp)
    {
        st.Offset = cp.ByteOffset;
        st.SafeCheckpointOffset = cp.ByteOffset;
        st.FileLength = cp.FileLength;
        st.CreationUtc = cp.CreationUtcTicks.HasValue
            ? new DateTime(cp.CreationUtcTicks.Value, DateTimeKind.Utc)
            : null;
        st.Initialized = true;
        st.SkipFirst = false;
        st.HeadSampleLength = cp.HeadSampleLength;
        st.HeadFingerprint = cp.HeadFingerprint;
        st.FirstLineFingerprint = cp.FirstLineFingerprint ?? string.Empty;
        st.TailSampleLength = cp.TailSampleLength;
        st.TailFingerprint = cp.TailFingerprint;
        st.SafeCheckpointTailSampleLength = cp.TailSampleLength;
        st.SafeCheckpointTailFingerprint = cp.TailFingerprint;
    }

    private static (
        List<LogTailState> FullStates,
        List<LogTailState> CatchUpStates,
        Dictionary<LogTailState, SyncCheckpoint> CatchUpCheckpoints)
        PartitionStatesByCheckpoint(
            IReadOnlyList<LogTailState> allStates,
            string streamKind,
            bool sqliteClean,
            IReadOnlyDictionary<(string Machine, string StreamKind), SyncCheckpoint> checkpointsByKey,
            long cutoffTicks,
            long cutoffUtcTicks)
    {
        var fullStates = new List<LogTailState>(allStates.Count);
        var catchUpStates = new List<LogTailState>(allStates.Count);
        var catchUpCheckpoints = new Dictionary<LogTailState, SyncCheckpoint>(ReferenceEqualityComparer.Instance);

        for (int i = 0; i < allStates.Count; i++)
        {
            var st = allStates[i];
            string machineKey = (st.Source ?? string.Empty).Trim();
            if (sqliteClean &&
                machineKey.Length > 0 &&
                checkpointsByKey.TryGetValue((machineKey, streamKind), out var cp) &&
                IsCheckpointEligible(cp, st.Path, cutoffTicks, cutoffUtcTicks))
            {
                RestoreStateFromCheckpoint(st, cp);
                catchUpStates.Add(st);
                catchUpCheckpoints[st] = cp;
            }
            else
            {
                fullStates.Add(st);
            }
        }

        return (fullStates, catchUpStates, catchUpCheckpoints);
    }

    private async Task<List<MachineTailReadResult>> ExecuteOtpLoadPipelineAsync(
        IReadOnlyList<LogTailState> fullStates,
        IReadOnlyList<LogTailState> catchUpStates,
        IReadOnlyDictionary<LogTailState, SyncCheckpoint> catchUpCheckpoints,
        DateTime cutoffLocal,
        DateTime? loadStartTime,
        DateTime? loadEndTime,
        CancellationToken cancellationToken)
    {
        var combined = new List<MachineTailReadResult>(fullStates.Count + catchUpStates.Count);

        if (catchUpStates.Count > 0)
        {
            var catchUpResults = await _backgroundMonitor.CatchUpMachinesLogsAsync(
                catchUpStates,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            if (_disposed || cancellationToken.IsCancellationRequested)
                return combined;

            foreach (var r in catchUpResults)
            {
                if (r?.State is { } st &&
                    !r.TimedOut &&
                    !r.Unreachable &&
                    string.IsNullOrWhiteSpace(r.ErrorMessage) &&
                    string.IsNullOrWhiteSpace(r.Snapshot?.ErrorText ?? st.ErrorText) &&
                    (r.Snapshot?.Rotated ?? st.Rotated) &&
                    (r.Snapshot?.DrainedFilesCount ?? st.DrainedFilesCount) == 0 &&
                    catchUpCheckpoints.TryGetValue(st, out var cp))
                {
                    if (r.Units is List<UnitRecord> partial)
                    {
                        partial.Clear();
                    }

                    DateTime fallbackStart = ComputeRotationFallbackStart(cp, cutoffLocal, OtpRotationFallbackOverlap);
                    var freshState = _logTailReaderService.CreateTailState(st.Path, st.Source);
                    _tailStates[st.Source] = freshState;

                    var fallbackResults = await _backgroundMonitor.LoadMachinesLogsAsync(
                        [freshState],
                        startTime: fallbackStart,
                        endTime: loadEndTime,
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                    if (_disposed || cancellationToken.IsCancellationRequested)
                        return combined;

                    if (fallbackResults.Count > 0)
                    {
                        combined.Add(fallbackResults[0]);
                    }
                    continue;
                }

                if (r is not null)
                {
                    combined.Add(r);
                }
            }
        }

        if (fullStates.Count > 0)
        {
            var fullResults = await _backgroundMonitor.LoadMachinesLogsAsync(
                fullStates,
                startTime: loadStartTime,
                endTime: loadEndTime,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            combined.AddRange(fullResults);
        }

        return combined;
    }

    private async Task<List<MachineUnloadReadResult>> ExecuteUnloadLoadPipelineAsync(
        IReadOnlyList<LogTailState> fullStates,
        IReadOnlyList<LogTailState> catchUpStates,
        IReadOnlyDictionary<LogTailState, SyncCheckpoint> catchUpCheckpoints,
        DateTime cutoffLocal,
        long loadGen,
        DateTime? loadStartTime,
        DateTime? loadEndTime,
        CancellationToken cancellationToken)
    {
        var combined = new List<MachineUnloadReadResult>(fullStates.Count + catchUpStates.Count);

        if (catchUpStates.Count > 0)
        {
            var catchUpResults = await CatchUpUnloadLogsBestEffortAsync(
                catchUpStates,
                loadGen,
                cancellationToken).ConfigureAwait(false);
            if (_disposed || cancellationToken.IsCancellationRequested)
                return combined;

            foreach (var r in catchUpResults)
            {
                if (r?.State is { } st &&
                    !IsUnloadReadIncomplete(r) &&
                    string.IsNullOrWhiteSpace(r.Snapshot?.ErrorText ?? st.ErrorText) &&
                    (r.Snapshot?.Rotated ?? st.Rotated) &&
                    (r.Snapshot?.DrainedFilesCount ?? st.DrainedFilesCount) == 0 &&
                    catchUpCheckpoints.TryGetValue(st, out var cp))
                {
                    DateTime fallbackStart = ComputeRotationFallbackStart(cp, cutoffLocal, UnloadRotationFallbackOverlap);
                    var freshState = _logTailReaderService.CreateTailState(st.Path, st.Source);
                    _unloadTailStates[st.Source] = freshState;

                    var fallbackResults = await LoadUnloadLogsBestEffortAsync(
                        [freshState],
                        loadGen,
                        fallbackStart,
                        loadEndTime,
                        cancellationToken).ConfigureAwait(false);
                    if (_disposed || cancellationToken.IsCancellationRequested)
                        return combined;

                    if (fallbackResults.Count > 0)
                    {
                        combined.Add(fallbackResults[0]);
                    }
                    continue;
                }

                if (r is not null)
                {
                    combined.Add(r);
                }
            }
        }

        if (fullStates.Count > 0)
        {
            var fullResults = await LoadUnloadLogsBestEffortAsync(
                fullStates,
                loadGen,
                loadStartTime,
                loadEndTime,
                cancellationToken).ConfigureAwait(false);
            combined.AddRange(fullResults);
        }

        return combined;
    }

    private void InvalidateCheckpointEligibility(string machineKey, string streamKind)
    {
        string trimmed = machineKey.Trim();
        if (trimmed.Length == 0)
            return;

        var key = (trimmed, streamKind);
        _checkpointEligibleStreams.Remove(key);
        _lastObservedStreamOffsets.Remove(key);
        _lastCheckpointMaxTimestampTicks.Remove(key);
    }

    private bool TrackAndResetSkipFirst(
        LogTailState st,
        TailCheckpointSnapshot? snapshot,
        string streamKind)
    {
        bool wasSkipFirst = snapshot?.SkipFirst ?? st.SkipFirst;
        if (wasSkipFirst)
        {
            string source = snapshot?.Source ?? st.Source ?? string.Empty;
            InvalidateCheckpointEligibility(source, streamKind);
        }

        if (snapshot?.Initialized ?? st.Initialized)
        {
            st.SkipFirst = false;
        }

        return wasSkipFirst;
    }

    private SyncCheckpoint? TryBuildRealtimeSyncCheckpoint<TRecord>(
        TailCheckpointSnapshot? snapshot,
        string streamKind,
        bool readIncomplete,
        IReadOnlyList<TRecord> records,
        Func<TRecord, DateTime?> getTimestamp,
        bool wasSkipFirst)
    {
        if (snapshot is null || wasSkipFirst)
            return null;

        string machineKey = (snapshot.Source ?? string.Empty).Trim();
        if (snapshot.HadRolloverGap || (snapshot.Rotated && snapshot.DrainedFilesCount == 0))
        {
            if (machineKey.Length > 0)
            {
                InvalidateCheckpointEligibility(machineKey, streamKind);
            }
            return null;
        }

        if (readIncomplete ||
            !string.IsNullOrWhiteSpace(snapshot.ErrorText) ||
            !snapshot.Initialized ||
            snapshot.SafeCheckpointOffset <= 0 ||
            snapshot.HeadSampleLength <= 0)
        {
            return null;
        }

        if (machineKey.Length == 0)
            return null;

        var streamKey = (machineKey, streamKind);
        if (!_checkpointEligibleStreams.TryGetValue(streamKey, out string? syncedPath) ||
            !string.Equals(syncedPath, snapshot.Path, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        bool hasPrev = _lastObservedStreamOffsets.TryGetValue(streamKey, out long prevOffset);
        if (records.Count == 0 && hasPrev && snapshot.Offset == prevOffset && !snapshot.Rotated)
            return null;

        _lastObservedStreamOffsets[streamKey] = snapshot.Offset;
        long priorMax = _lastCheckpointMaxTimestampTicks.TryGetValue(streamKey, out long p) ? p : 0;
        long recMax = ComputeMaxTimestampTicks(records, getTimestamp);
        if (TryBuildHealthySyncCheckpoint(snapshot, streamKind, readIncomplete: false, priorMax, recMax) is not { } cp)
            return null;

        _lastCheckpointMaxTimestampTicks[streamKey] = cp.MaxTimestampTicks;
        return cp;
    }

    private SyncCheckpoint? TryBuildHealthySyncCheckpoint(
        TailCheckpointSnapshot? snapshot,
        string streamKind,
        bool readIncomplete,
        long priorMaxTsTicks,
        long recordsMaxTsTicks)
    {
        if (snapshot is null ||
            readIncomplete ||
            snapshot.HadRolloverGap ||
            !string.IsNullOrWhiteSpace(snapshot.ErrorText) ||
            !snapshot.Initialized ||
            snapshot.SafeCheckpointOffset <= 0 ||
            snapshot.HeadSampleLength <= 0 ||
            (snapshot.Rotated && snapshot.DrainedFilesCount == 0) ||
            string.IsNullOrWhiteSpace(snapshot.Source) ||
            string.IsNullOrWhiteSpace(snapshot.Path))
        {
            return null;
        }

        return new SyncCheckpoint(
            Machine: snapshot.Source.Trim(),
            StreamKind: streamKind,
            ActivePath: snapshot.Path,
            ByteOffset: snapshot.SafeCheckpointOffset,
            FileLength: snapshot.FileLength,
            CreationUtcTicks: snapshot.CreationUtc?.Ticks,
            HeadSampleLength: snapshot.HeadSampleLength,
            HeadFingerprint: snapshot.HeadFingerprint,
            FirstLineFingerprint: snapshot.FirstLineFingerprint ?? string.Empty,
            TailSampleLength: snapshot.SafeCheckpointTailSampleLength,
            TailFingerprint: snapshot.SafeCheckpointTailFingerprint,
            MaxTimestampTicks: Math.Max(priorMaxTsTicks, recordsMaxTsTicks),
            UpdatedUtcTicks: _timeProvider.GetUtcNow().UtcTicks);
    }

    private (List<SyncCheckpoint> Checkpoints, List<((string Machine, string StreamKind) Key, long RawOffset)> ObservedRawOffsets)
        BuildDataSyncCheckpoints(
            IReadOnlyList<MachineTailReadResult> otpResults,
            IReadOnlyList<MachineUnloadReadResult> unloadResults,
            IReadOnlyDictionary<LogTailState, long> otpRecordsMaxTsByState,
            IReadOnlyDictionary<LogTailState, long> unloadRecordsMaxTsByState,
            bool sqliteClean,
            IReadOnlyDictionary<(string Machine, string StreamKind), SyncCheckpoint> checkpointsByKey)
    {
        var checkpoints = new List<SyncCheckpoint>(otpResults.Count + unloadResults.Count);
        var rawOffsets = new List<((string Machine, string StreamKind), long)>(otpResults.Count + unloadResults.Count);

        long ResolvePriorMaxTs(TailCheckpointSnapshot snapshot, string streamKind)
        {
            if (!sqliteClean || string.IsNullOrWhiteSpace(snapshot.Source))
                return 0;

            return checkpointsByKey.TryGetValue((snapshot.Source.Trim(), streamKind), out var existingCp) &&
                   string.Equals(existingCp.ActivePath, snapshot.Path, StringComparison.OrdinalIgnoreCase)
                ? existingCp.MaxTimestampTicks
                : 0;
        }

        foreach (var r in otpResults)
        {
            if (r?.State is not { } st || r.Snapshot is not { } snap)
                continue;

            bool incomplete = r.TimedOut || r.Unreachable || !string.IsNullOrWhiteSpace(r.ErrorMessage);
            long recMax = otpRecordsMaxTsByState.TryGetValue(st, out long m) ? m : 0;
            if (TryBuildHealthySyncCheckpoint(snap, StreamKindOtp, incomplete, ResolvePriorMaxTs(snap, StreamKindOtp), recMax) is { } cp)
            {
                checkpoints.Add(cp);
                rawOffsets.Add(((cp.Machine, cp.StreamKind), snap.Offset));
            }
        }

        foreach (var ur in unloadResults)
        {
            if (ur?.State is not { } st || ur.Snapshot is not { } snap)
                continue;

            bool incomplete = IsUnloadReadIncomplete(ur);
            long recMax = unloadRecordsMaxTsByState.TryGetValue(st, out long m) ? m : 0;
            if (TryBuildHealthySyncCheckpoint(snap, StreamKindUnload, incomplete, ResolvePriorMaxTs(snap, StreamKindUnload), recMax) is { } cp)
            {
                checkpoints.Add(cp);
                rawOffsets.Add(((cp.Machine, cp.StreamKind), snap.Offset));
            }
        }

        return (checkpoints, rawOffsets);
    }

    private void AddUnitToMachinePanelIndex(UnitRecord unit)
    {
        if (string.IsNullOrWhiteSpace(unit.PanelName))
            return;

        var key = (unit.Source ?? string.Empty, unit.PanelName);
        if (!_unitsByMachinePanel.TryGetValue(key, out var list))
        {
            list = new List<UnitRecord>(1);
            _unitsByMachinePanel[key] = list;
        }

        list.Add(unit);
    }

    private void RebuildUnitsByMachinePanel()
    {
        _unitsByMachinePanel.Clear();
        var allUnits = DisplayState.AllUnits;
        for (int i = 0; i < allUnits.Count; i++)
        {
            AddUnitToMachinePanelIndex(allUnits[i]);
        }
    }

    private void PruneUnitsByMachinePanel(long cutoffTicks)
    {
        if (_unitsByMachinePanel.Count == 0)
            return;

        List<(string Machine, string PanelName)>? emptyKeys = null;
        foreach (var kvp in _unitsByMachinePanel)
        {
            var list = kvp.Value;
            for (int i = list.Count - 1; i >= 0; i--)
            {
                if (list[i].Timestamp is { } ts && ts.Ticks < cutoffTicks)
                {
                    list.RemoveAt(i);
                }
            }

            if (list.Count == 0)
            {
                emptyKeys ??= [];
                emptyKeys.Add(kvp.Key);
            }
        }

        if (emptyKeys is not null)
        {
            for (int i = 0; i < emptyKeys.Count; i++)
            {
                _unitsByMachinePanel.Remove(emptyKeys[i]);
            }
        }
    }

    private async Task<(bool Ok, T Data)> ExecuteHistoryWithStatusBestEffortAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        T fallback,
        string errorContext,
        bool diagnosticOnly,
        CancellationToken ct)
    {
        if (_historyStore is null || _disposed || ct.IsCancellationRequested)
            return (false, fallback);

        try
        {
            return (true, await operation(ct).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (_disposed || ct.IsCancellationRequested)
        {
            throw;
        }
        catch (ObjectDisposedException) when (_disposed || ct.IsCancellationRequested)
        {
            return (false, fallback);
        }
        catch (Exception ex)
        {
            if (diagnosticOnly)
            {
                _errorLogger.LogDiagnostic($"{errorContext}: {ex.Message}");
            }
            else
            {
                _errorLogger.LogException(ex, errorContext);
            }
            return (false, fallback);
        }
    }

    private Task TriggerPurgeBestEffortAsync(CancellationToken ct) =>
        ExecuteHistoryWithStatusBestEffortAsync(
            async token =>
            {
                await _historyCoordinator.TriggerPurgeIfDueAsync(token).ConfigureAwait(false);
                return true;
            },
            fallback: false,
            "SQLite history purge check skipped",
            diagnosticOnly: true,
            ct);

    private Task<(bool Ok, IReadOnlyList<UnitRecord> Data)> QueryHistoryUnitsWithStatusBestEffortAsync(
        IReadOnlyList<string> machines,
        DateTime? startTime,
        DateTime? endTime,
        int maxRows,
        CancellationToken ct) =>
        ExecuteHistoryWithStatusBestEffortAsync<IReadOnlyList<UnitRecord>>(
            token => _historyStore!.QueryUnitsAsync(machines, startTime, endTime, maxRows > 0 ? maxRows : 0, token),
            fallback: [],
            "QueryHistoryUnitsWithStatusBestEffortAsync",
            diagnosticOnly: false,
            ct);

    private Task<(bool Ok, IReadOnlyList<UnloadRecordInfo> Data)> QueryHistoryUnloadRunsWithStatusBestEffortAsync(
        IReadOnlyList<string> machines,
        DateTime? startTime,
        DateTime? endTime,
        int maxRows,
        CancellationToken ct) =>
        ExecuteHistoryWithStatusBestEffortAsync<IReadOnlyList<UnloadRecordInfo>>(
            token => _historyStore!.QueryUnloadRunsAsync(machines, startTime, endTime, maxRows > 0 ? maxRows : 0, token),
            fallback: [],
            "QueryHistoryUnloadRunsWithStatusBestEffortAsync",
            diagnosticOnly: false,
            ct);

    private Task<(bool Ok, IReadOnlyList<SyncCheckpoint> Data)> QueryHistoryCheckpointsWithStatusBestEffortAsync(
        IReadOnlyList<string> machines,
        CancellationToken ct) =>
        ExecuteHistoryWithStatusBestEffortAsync<IReadOnlyList<SyncCheckpoint>>(
            token => _historyStore!.QuerySyncCheckpointsAsync(machines, token),
            fallback: [],
            "QueryHistoryCheckpointsWithStatusBestEffortAsync",
            diagnosticOnly: false,
            ct);

    private readonly record struct UnitDedupKey(
        string Source,
        long TimestampTicks,
        string PanelName,
        string Pmnt);

    private sealed class UnitDedupKeyComparer : IEqualityComparer<UnitDedupKey>
    {
        public static readonly UnitDedupKeyComparer Instance = new();

        public bool Equals(UnitDedupKey x, UnitDedupKey y) =>
            x.TimestampTicks == y.TimestampTicks &&
            string.Equals(x.Source, y.Source, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(x.PanelName, y.PanelName, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(x.Pmnt, y.Pmnt, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode(UnitDedupKey obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Source),
                obj.TimestampTicks,
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.PanelName),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Pmnt));
    }

    private static UnitDedupKey CreateUnitDedupKey(UnitRecord unit, long timestampTicks) =>
        new(
            (unit.Source ?? string.Empty).Trim(),
            timestampTicks,
            (unit.PanelName ?? string.Empty).Trim(),
            (unit.Pmnt ?? string.Empty).Trim());

    private int MergeHistoryAndSmbUnitsBounded(
        IReadOnlyList<UnitRecord> sqliteUnits,
        List<IReadOnlyList<UnitRecord>> smbSources,
        int maxRetained)
    {
        int estimatedCapacity = sqliteUnits.Count;
        for (int s = 0; s < smbSources.Count; s++)
        {
            estimatedCapacity += smbSources[s].Count;
        }

        if (estimatedCapacity == 0)
            return 0;

        var merged = new List<UnitRecord>(estimatedCapacity);
        var indexByKey = new Dictionary<UnitDedupKey, int>(estimatedCapacity, UnitDedupKeyComparer.Instance);

        void AddOrPreferUnit(UnitRecord? unit, bool overwriteExisting)
        {
            if (unit is null)
                return;

            if (unit.Timestamp is { } ts)
            {
                var key = CreateUnitDedupKey(unit, ts.Ticks);
                if (indexByKey.TryGetValue(key, out int existingIdx))
                {
                    if (overwriteExisting)
                    {
                        merged[existingIdx] = unit;
                    }
                    return;
                }
                indexByKey[key] = merged.Count;
            }

            merged.Add(unit);
        }

        for (int i = 0; i < sqliteUnits.Count; i++)
        {
            AddOrPreferUnit(sqliteUnits[i], overwriteExisting: false);
        }

        for (int s = 0; s < smbSources.Count; s++)
        {
            var src = smbSources[s];
            for (int i = 0; i < src.Count; i++)
            {
                AddOrPreferUnit(src[i], overwriteExisting: true);
            }
        }

        if (merged.Count == 0)
            return 0;

        IReadOnlyList<UnitRecord> ordered = EnsureChronologicalOrder(merged);
        int totalUnits = ordered.Count;
        int limit = maxRetained > 0 ? maxRetained : int.MaxValue;
        int keepCount = Math.Min(totalUnits, limit);
        int evictedCount = Math.Max(0, totalUnits - keepCount);
        int startIdx = totalUnits - keepCount;

        DisplayState.AllUnits.Capacity = Math.Max(DisplayState.AllUnits.Capacity, DisplayState.AllUnits.Count + keepCount);
        for (int i = startIdx; i < totalUnits; i++)
        {
            var u = ordered[i];
            u.Index = DisplayState.AllUnits.Count;
            DisplayState.AllUnits.Add(u);
        }

        return evictedCount;
    }

    private static IReadOnlyList<UnitRecord> EnsureChronologicalOrder(IReadOnlyList<UnitRecord> source)
    {
        if (source.Count <= 1)
            return source;

        long prev = source[0].Timestamp?.Ticks ?? 0L;
        for (int i = 1; i < source.Count; i++)
        {
            long cur = source[i].Timestamp?.Ticks ?? 0L;
            if (cur < prev)
            {
                return source.OrderBy(u => u.Timestamp?.Ticks ?? 0L).ToList();
            }
            prev = cur;
        }

        return source;
    }

    public void ToggleRealtime()
    {
        if (!IsRealtimeActive)
        {
            if (IsBusy)
            {
                SetStatusLoc("Status_WaitFinishBeforeRt", "#F59E0B");
                return;
            }

            if (_hasPendingStateSave) SaveCurrentUserState();

            try
            {
                _backgroundMonitor.StopPendingTailJobs();

                int configured = 0;
                foreach (var m in MachineRows)
                {
                    if (EnsureTailStateForMachine(m) is not null)
                    {
                        configured++;
                    }
                    _ = EnsureUnloadTailStateForMachine(m);
                }

                if (configured == 0)
                {
                    ShowNotificationIfInteractive(
                        _localization.Get("Dlg_NoLogsForRealtime"),
                        _localization.Get("Dlg_NotificationTitle"),
                        DialogMessageSeverity.Warning);
                    return;
                }

                _rtHadProblem = false;

                _backgroundMonitor.StartRealtimePolling(
                    statesProvider: GetActiveRealtimeStates,
                    onPollCompleted: CompleteRealtimePoll,
                    onSlowServerWarning: () =>
                    {
                        if (!_rtHadProblem)
                        {
                            SetStatusLoc("Status_WaitingLogServer", "#F59E0B");
                            _rtHadProblem = true;
                        }
                    },
                    onPollError: ex =>
                    {
                        SetStatusLoc("Status_RtErrorFormat", "#EF4444", ex.Message);
                        _rtHadProblem = true;
                    },
                    unloadStatesProvider: GetActiveUnloadRealtimeStates,
                    onUnloadPollCompleted: CompleteUnloadRealtimePoll);

                QueueAutoReportCheckIfNeeded(hasNewUnits: true);

                DateTime localNow = _timeProvider.GetLocalNow().DateTime;
                int prunedFromRam = PruneMemoryIfMidnightCrossed();
                bool needsFilterApply = prunedFromRam > 0;
                bool expandedPastEndDate = false;

                if (_activeTimePreset is TimePresetFilter.CurrentShift or TimePresetFilter.Today)
                {
                    if (TryRollActivePresetForward(localNow))
                    {
                        needsFilterApply = true;
                    }
                }
                else if (GetActiveFilterEndTime() is { } activeEnd && activeEnd < localNow)
                {
                    RunWithSuppressedFilterEvents(() => SetTimeFilterState(TimePresetFilter.None));
                    expandedPastEndDate = true;
                    needsFilterApply = true;
                }

                if (_loadedWindowEnd.HasValue && _loadedWindowEnd.Value < localNow)
                {
                    _loadedWindowEnd = localNow;
                }

                if (needsFilterApply)
                {
                    ApplyFilter();
                }

                IsRealtimeActive = true;
                RealtimeButtonText = _localization.Get("Filter_StopRealtime");
                RealtimeStatusText = _localization.Get("Footer_RtRunning");
                RealtimeStatusColor = "#10B981";
                SetStatusLoc(
                    expandedPastEndDate
                        ? "Status_MonitoringClearedTo"
                        : "Status_MonitoringParallel",
                    expandedPastEndDate ? "#F59E0B" : "#10B981");
            }
            catch (Exception ex)
            {
                _errorLogger.LogException(ex, "ToggleRealtime.Start");
                ShowNotificationIfInteractive(
                    _localization.Format("Dlg_CannotStartRtFormat", ex.Message),
                    _localization.Get("Dlg_ErrorTitle"),
                    DialogMessageSeverity.Error);
            }
        }
        else
        {
            _backgroundMonitor.StopRealtimePolling();
            bool hadPendingHeatmapSync = _heatmapSyncTimer is { IsEnabled: true };
            _heatmapSyncTimer?.Stop();
            IsRealtimeActive = false;
            if (!IsBusy && !_isLoadingLogs)
            {
                FlushPendingRealtimeBatches();
            }
            if (PruneMemoryIfMidnightCrossed() > 0)
            {
                ApplyFilter();
            }
            if (hadPendingHeatmapSync)
            {
                RequestThrottledShiftHeatmapSync();
            }
            if (_loadedWindowEnd.HasValue && DisplayState.AllUnits.Count > 0 && DisplayState.AllUnits[^1].Timestamp is { } lastTs && lastTs > _loadedWindowEnd.Value)
            {
                _loadedWindowEnd = lastTs;
            }
            RealtimeButtonText = _localization.Get("Filter_StartRealtime");
            RealtimeStatusText = _localization.Get("Footer_RtStopped");
            RealtimeStatusColor = "#64748B";
            SetStatusLoc("Status_RtStopped", "#F59E0B");
        }
    }

    internal LogTailState? EnsureTailStateForMachine(MachineRowViewModel machine)
    {
        string path = LogFileFamilyHelper.ResolveActiveLogPath(machine.LogPath?.Trim() ?? string.Empty);
        if (!machine.Enabled || string.IsNullOrWhiteSpace(path))
        {
            _tailStates[machine.Name] = null;
            return null;
        }

        if (!_tailStates.TryGetValue(machine.Name, out var state) ||
            state is null ||
            !string.Equals(state.Path, path, StringComparison.OrdinalIgnoreCase))
        {
            state = _logTailReaderService.CreateTailState(path, machine.Name);
            _tailStates[machine.Name] = state;
        }

        if (!state.Initialized)
        {
            state.SkipFirst = true;
        }

        return state;
    }

    private void CancelPendingUnloadLoad()
    {
        Interlocked.Increment(ref _unloadLoadGeneration);
        var cts = Interlocked.Exchange(ref _unloadLoadCts, null);
        CancelAndDisposeCtsSafe(cts);
    }

    private static void CancelAndDisposeCtsSafe(CancellationTokenSource? cts)
    {
        if (cts is null)
            return;

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            cts.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task LoadAoiDefectDictionaryBestEffortAsync(
        IReadOnlyList<MachineConfig> machines,
        CancellationToken cancellationToken)
    {
        try
        {
            await _aoiDefectDictionary
                .EnsureLoadedForMachinesAsync(machines, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _errorLogger.LogDiagnostic($"Best-effort GeneralCfg dictionary refresh skipped: {ex.Message}");
        }
    }

    internal bool IsUnloadHealthyForMachine(string? source)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            return false;
        }

        string key = source.Trim();
        return _unloadVerifiedHealthyMachines.ContainsKey(key) &&
               !_unloadIncompleteMachines.ContainsKey(key);
    }

    private static bool IsUnloadReadIncomplete(MachineUnloadReadResult result) =>
        result.Unreachable ||
        result.TimedOut ||
        !string.IsNullOrWhiteSpace(result.ErrorMessage) ||
        !string.IsNullOrWhiteSpace(result.Snapshot?.ErrorText);

    private bool UpdateUnloadHealthState(string machineKey, bool incomplete, bool verifiedHealthy = false)
    {
        if (incomplete)
        {
            _unloadVerifiedHealthyMachines.TryRemove(machineKey, out _);
            return _unloadIncompleteMachines.TryAdd(machineKey, 0);
        }

        bool removedIncomplete = _unloadIncompleteMachines.TryRemove(machineKey, out _);
        bool addedVerified = verifiedHealthy && _unloadVerifiedHealthyMachines.TryAdd(machineKey, 0);
        return removedIncomplete || addedVerified;
    }

    private Task<IReadOnlyList<MachineUnloadReadResult>> LoadUnloadLogsBestEffortAsync(
        IReadOnlyList<LogTailState> unloadStates,
        long expectedGeneration,
        DateTime? loadStartTime,
        DateTime? loadEndTime,
        CancellationToken cancellationToken) =>
        ExecuteUnloadLoadBestEffortCoreAsync(
            unloadStates,
            expectedGeneration,
            ct => _backgroundMonitor.LoadUnloadLogsAsync(
                unloadStates,
                startTime: loadStartTime,
                endTime: loadEndTime,
                timeoutSec: 20,
                cancellationToken: ct),
            cancellationToken);

    private Task<IReadOnlyList<MachineUnloadReadResult>> CatchUpUnloadLogsBestEffortAsync(
        IReadOnlyList<LogTailState> unloadStates,
        long expectedGeneration,
        CancellationToken cancellationToken) =>
        ExecuteUnloadLoadBestEffortCoreAsync(
            unloadStates,
            expectedGeneration,
            ct => _backgroundMonitor.CatchUpUnloadLogsAsync(
                unloadStates,
                timeoutSec: 20,
                cancellationToken: ct),
            cancellationToken);

    private async Task<IReadOnlyList<MachineUnloadReadResult>> ExecuteUnloadLoadBestEffortCoreAsync(
        IReadOnlyList<LogTailState> unloadStates,
        long expectedGeneration,
        Func<CancellationToken, Task<IReadOnlyList<MachineUnloadReadResult>>> executeAsync,
        CancellationToken cancellationToken)
    {
        try
        {
            if (cancellationToken.IsCancellationRequested ||
                Volatile.Read(ref _unloadLoadGeneration) != expectedGeneration)
            {
                return [];
            }

            var results = await executeAsync(cancellationToken).ConfigureAwait(false);

            if (cancellationToken.IsCancellationRequested ||
                Volatile.Read(ref _unloadLoadGeneration) != expectedGeneration)
            {
                return [];
            }

            var reportedMachines = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in results)
            {
                if (r?.State is null || string.IsNullOrWhiteSpace(r.State.Source))
                    continue;

                string machineKey = r.State.Source.Trim();
                reportedMachines.Add(machineKey);
                bool incomplete = IsUnloadReadIncomplete(r);
                bool verifiedHealthy = !incomplete && ((r.Snapshot?.Initialized ?? r.State.Initialized) || r.Records.Count > 0);
                UpdateUnloadHealthState(machineKey, incomplete, verifiedHealthy);
            }

            if (reportedMachines.Count < unloadStates.Count)
            {
                foreach (var st in unloadStates)
                {
                    if (st is not null && !string.IsNullOrWhiteSpace(st.Source))
                    {
                        string machineKey = st.Source.Trim();
                        if (!reportedMachines.Contains(machineKey))
                        {
                            UpdateUnloadHealthState(machineKey, incomplete: true);
                        }
                    }
                }
            }

            return results;
        }
        catch (OperationCanceledException)
        {
            // Cancelled by newer reload or shutdown; stale data must not be published.
            return [];
        }
        catch (Exception ex)
        {
            if (!cancellationToken.IsCancellationRequested &&
                Volatile.Read(ref _unloadLoadGeneration) == expectedGeneration)
            {
                foreach (var st in unloadStates)
                {
                    if (st is not null && !string.IsNullOrWhiteSpace(st.Source))
                    {
                        UpdateUnloadHealthState(st.Source.Trim(), incomplete: true);
                    }
                }
            }

            _errorLogger.LogDiagnostic($"Best-effort initial UnLoad_1.log load skipped: {ex.Message}");
            return [];
        }
    }

    internal LogTailState? EnsureUnloadTailStateForMachine(MachineRowViewModel machine)
    {
        string resolved = SettingsService.ResolveUnloadLogPath(machine.LogPath, machine.UnloadLogPath);
        string path = LogFileFamilyHelper.ResolveActiveLogPath(resolved);
        if (!machine.Enabled || string.IsNullOrWhiteSpace(path))
        {
            _unloadTailStates[machine.Name] = null;
            return null;
        }

        if (!_unloadTailStates.TryGetValue(machine.Name, out var state) ||
            state is null ||
            !string.Equals(state.Path, path, StringComparison.OrdinalIgnoreCase))
        {
            state = _logTailReaderService.CreateTailState(path, machine.Name);
            _unloadTailStates[machine.Name] = state;
        }

        if (!state.Initialized)
        {
            state.SkipFirst = true;
        }

        return state;
    }

    private IReadOnlyList<LogTailState> GetActiveUnloadRealtimeStates()
    {
        var list = new List<LogTailState>(MachineRows.Count);
        foreach (var m in MachineRows)
        {
            if (EnsureUnloadTailStateForMachine(m) is { } st)
            {
                list.Add(st);
            }
        }
        return list;
    }

    internal void CompleteUnloadRealtimePoll(IReadOnlyList<MachineUnloadReadResult> results)
    {
        if (_isLoadingLogs || results.Count == 0) return;

        if (IsBusy)
        {
            EnqueuePendingBatch(_pendingUnloadChannel, results, StreamKindUnload);
            return;
        }

        if (_pendingUnloadChannel.Reader.TryRead(out var firstPending))
        {
            var combined = new List<MachineUnloadReadResult>(firstPending.Count + results.Count);
            combined.AddRange(firstPending);
            while (_pendingUnloadChannel.Reader.TryRead(out var pending))
            {
                combined.AddRange(pending);
            }
            combined.AddRange(results);
            ProcessUnloadRealtimeBatch(combined);
            return;
        }

        ProcessUnloadRealtimeBatch(results);
    }

    private void ProcessUnloadRealtimeBatch(IReadOnlyList<MachineUnloadReadResult> results)
    {
        long cutoffTicks = ComputeHistoryCutoffTicks();
        HashSet<(string Machine, string PanelName)>? touchedKeys = null;
        HashSet<string>? touchedEmptyMachinePanels = null;
        List<UnloadRecordInfo>? batchRecords = null;
        bool[] wasSkipFirstByIndex = results.Count > 0 ? new bool[results.Count] : [];
        bool unloadHealthChanged = false;
        for (int i = 0; i < results.Count; i++)
        {
            var r = results[i];
            var st = r.State;
            if (!_unloadTailStates.TryGetValue(st.Source, out var activeState) || !ReferenceEquals(activeState, st))
                continue;

            TailCheckpointSnapshot? snap = r.Snapshot;
            wasSkipFirstByIndex[i] = TrackAndResetSkipFirst(st, snap, StreamKindUnload);

            string source = snap?.Source ?? st.Source;
            bool incomplete = IsUnloadReadIncomplete(r);
            bool verifiedHealthy = !incomplete && ((snap?.Initialized ?? st.Initialized) || r.Records.Count > 0);
            if (!string.IsNullOrWhiteSpace(source) &&
                UpdateUnloadHealthState(source.Trim(), incomplete, verifiedHealthy))
            {
                unloadHealthChanged = true;
            }

            if (r.Records.Count == 0)
                continue;

            foreach (var rec in r.Records)
            {
                if (rec is null || string.IsNullOrWhiteSpace(rec.PanelName))
                    continue;
                if (rec.Timestamp is { } ts && ts.Ticks < cutoffTicks)
                    continue;

                batchRecords ??= new List<UnloadRecordInfo>(r.Records.Count);
                string machine = string.IsNullOrWhiteSpace(rec.Machine) ? source : rec.Machine;
                var normalizedRec = string.Equals(rec.Machine, machine, StringComparison.Ordinal)
                    ? rec
                    : rec with { Machine = machine };
                if (!string.IsNullOrEmpty(machine))
                {
                    touchedKeys ??= new HashSet<(string Machine, string PanelName)>(MachinePanelKeyComparer.Instance);
                    touchedKeys.Add((machine, normalizedRec.PanelName));
                }
                else
                {
                    touchedEmptyMachinePanels ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    touchedEmptyMachinePanels.Add(normalizedRec.PanelName);
                }
                batchRecords.Add(normalizedRec);
            }
        }

        if (batchRecords is { Count: > 0 })
        {
            UpsertUnloadRunsToStores(batchRecords);

            if (_historyStore is not null && !_disposed)
            {
                var eligibleRuns = FilterEligibleByTimestamp(batchRecords, static r => r?.Timestamp, cutoffTicks);
                if (eligibleRuns.Count > 0)
                {
                    _historyCoordinator.EnqueueUnloadRuns(eligibleRuns);
                }
            }
        }

        int prunedFromRam = PruneMemoryIfMidnightCrossed();

        if (_historyStore is not null && !_disposed)
        {
            if (_historyStore.DatabaseGeneration == _syncedDbGeneration && _checkpointEligibleStreams.Count > 0)
            {
                List<SyncCheckpoint>? rtCheckpoints = null;
                for (int i = 0; i < results.Count; i++)
                {
                    var r = results[i];
                    var st = r.State;
                    if (!_unloadTailStates.TryGetValue(st.Source, out var activeState) || !ReferenceEquals(activeState, st))
                        continue;

                    if (TryBuildRealtimeSyncCheckpoint(
                        r.Snapshot,
                        StreamKindUnload,
                        IsUnloadReadIncomplete(r),
                        r.Records,
                        static rec => rec?.Timestamp,
                        wasSkipFirstByIndex[i]) is { } cp)
                    {
                        rtCheckpoints ??= [];
                        rtCheckpoints.Add(cp);
                    }
                }

                if (rtCheckpoints is { Count: > 0 })
                {
                    _historyCoordinator.EnqueueSyncCheckpoints(rtCheckpoints, _syncedDbGeneration);
                }
            }

            _historyCoordinator.NotifyRealtimeTick();
        }

        bool anyRowRefreshed = false;
        bool anyUnitEnriched = false;
        bool anyFilterMatchChanged = false;
        bool anyHeatmapRelevantChange = false;
        bool hasUnloadDependentFilter =
            (touchedKeys is { Count: > 0 } || touchedEmptyMachinePanels is { Count: > 0 }) &&
            (SelectedApiFilter != ApiResultFilter.All || !string.IsNullOrWhiteSpace(SearchApiDefectCode));
        UnitFilterSpec? activeSpec = null;
        UnitFilterService? scopeFilterService = null;
        string expectedSource = string.Empty;
        if (hasUnloadDependentFilter)
        {
            (activeSpec, _) = BuildFilterSpec(rollActivePreset: false);
            scopeFilterService = new UnitFilterService(_settings.Machines);
            expectedSource = UnitFilterService.ResolveExpectedSourceCore(
                activeSpec.SourceName,
                _settings.Machines,
                _settings.MachinesByName);
        }

        if (touchedKeys is { Count: > 0 })
        {
            foreach (var key in touchedKeys)
            {
                if (!_unitsByMachinePanel.TryGetValue(key, out var panelUnits))
                    continue;

                for (int i = 0; i < panelUnits.Count; i++)
                {
                    var unit = panelUnits[i];
                    bool wasHeatmapRelevant = IsHeatmapRelevantUnit(unit);
                    if (_unloadEnrichmentStore.TryGet(key.Machine, unit.PanelName, unit.Timestamp, out var bestInfo) &&
                        bestInfo is not null &&
                        ApplyUnloadToUnitAndTrackProjectionImpact(
                            unit,
                            bestInfo,
                            scopeFilterService,
                            activeSpec,
                            expectedSource,
                            out bool enriched,
                            out bool refreshed,
                            out bool matchChanged))
                    {
                        anyUnitEnriched |= enriched;
                        anyRowRefreshed |= refreshed;
                        anyFilterMatchChanged |= matchChanged;
                        if (wasHeatmapRelevant || IsHeatmapRelevantUnit(unit))
                        {
                            anyHeatmapRelevantChange = true;
                        }
                    }
                }
            }
        }

        if (touchedEmptyMachinePanels is { Count: > 0 })
        {
            var allUnits = DisplayState.AllUnits;
            for (int i = 0; i < allUnits.Count; i++)
            {
                var unit = allUnits[i];
                if (string.IsNullOrWhiteSpace(unit.PanelName) ||
                    !touchedEmptyMachinePanels.Contains(unit.PanelName))
                {
                    continue;
                }

                bool wasHeatmapRelevant = IsHeatmapRelevantUnit(unit);
                if ((unit.UnloadInfo is null || string.IsNullOrWhiteSpace(unit.UnloadInfo.Machine)) &&
                    _unloadEnrichmentStore.TryGet(string.Empty, unit.PanelName, unit.Timestamp, out var fallbackInfo) &&
                    fallbackInfo is not null &&
                    ApplyUnloadToUnitAndTrackProjectionImpact(
                        unit,
                        fallbackInfo,
                        scopeFilterService,
                        activeSpec,
                        expectedSource,
                        out bool enriched,
                        out bool refreshed,
                        out bool matchChanged))
                {
                    anyUnitEnriched |= enriched;
                    anyRowRefreshed |= refreshed;
                    anyFilterMatchChanged |= matchChanged;
                    if (wasHeatmapRelevant || IsHeatmapRelevantUnit(unit))
                    {
                        anyHeatmapRelevantChange = true;
                    }
                }
            }
        }

        if (anyHeatmapRelevantChange || prunedFromRam > 0)
        {
            MarkHeatmapRelevantMutation();
        }

        if (anyUnitEnriched || anyRowRefreshed)
        {
            RequestThrottledShiftHeatmapSync();
        }

        bool triggeredUnloadFilter = false;
        if (anyFilterMatchChanged || prunedFromRam > 0)
        {
            if (anyFilterMatchChanged)
            {
                DisplayState.InvalidateShownProjection();
            }
            InvalidateSpcMesCache(clearRecords: false);
            ApplyFilter();
            triggeredUnloadFilter = true;
        }

        if (unloadHealthChanged || anyUnitEnriched || anyRowRefreshed)
        {
            if (!triggeredUnloadFilter)
            {
                InvalidateSpcMesCache(clearRecords: false);
            }
            if (IsSpcHistogramViewActive())
            {
                if (!triggeredUnloadFilter)
                {
                    TriggerSpcMesLoadIfNeeded(DisplayState.ScopeUnits);
                }
                if (anyUnitEnriched || anyRowRefreshed)
                {
                    RequestChartRefresh();
                }
            }
            else if (anyUnitEnriched || anyRowRefreshed)
            {
                _chartDirty = true;
            }
        }
    }

    private bool ApplyUnloadToUnitAndTrackProjectionImpact(
        UnitRecord unit,
        UnloadRecordInfo info,
        UnitFilterService? scopeFilterService,
        UnitFilterSpec? activeSpec,
        string expectedSource,
        out bool enriched,
        out bool refreshed,
        out bool matchChanged)
    {
        bool checkUnit = scopeFilterService is not null &&
                         activeSpec is not null &&
                         scopeFilterService.IsUnitInScope(unit, activeSpec, expectedSource);
        bool matchedBefore = checkUnit && UnitFilterService.MatchesDisplayFilter(unit, activeSpec!);

        bool applied = ApplyUnloadToUnitAndRefreshRow(unit, info, out enriched, out refreshed);
        if (!applied || !enriched || !checkUnit)
        {
            matchChanged = false;
            return applied;
        }

        bool matchedAfter = UnitFilterService.MatchesDisplayFilter(unit, activeSpec!);
        matchChanged = matchedBefore != matchedAfter;
        return applied;
    }

    private bool ApplyUnloadToUnitAndRefreshRow(
        UnitRecord unit,
        UnloadRecordInfo info,
        out bool enriched,
        out bool refreshed)
    {
        enriched = false;
        if (!Equals(unit.UnloadInfo, info))
        {
            unit.ApplyUnloadInfo(info);
            enriched = true;
        }
        refreshed = DisplayState.State.RefreshUnitUnloadRow(unit);
        return enriched || refreshed;
    }

    private sealed class OrdinalIgnoreCaseTupleComparer : IEqualityComparer<(string Machine, string StreamKind)>
    {
        public static readonly OrdinalIgnoreCaseTupleComparer Instance = new();

        public bool Equals((string Machine, string StreamKind) x, (string Machine, string StreamKind) y) =>
            string.Equals(x.Machine, y.Machine, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(x.StreamKind, y.StreamKind, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Machine, string StreamKind) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Machine ?? string.Empty),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.StreamKind ?? string.Empty));
    }

    private sealed class MachinePanelKeyComparer : IEqualityComparer<(string Machine, string PanelName)>
    {
        public static readonly MachinePanelKeyComparer Instance = new();

        public bool Equals((string Machine, string PanelName) x, (string Machine, string PanelName) y) =>
            string.Equals(x.Machine, y.Machine, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(x.PanelName, y.PanelName, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Machine, string PanelName) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Machine ?? string.Empty),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.PanelName ?? string.Empty));
    }

    private IReadOnlyList<LogTailState> GetActiveRealtimeStates()
    {
        var list = new List<LogTailState>(MachineRows.Count);
        foreach (var m in MachineRows)
        {
            if (EnsureTailStateForMachine(m) is { } st)
            {
                list.Add(st);
            }
        }
        return list;
    }

    internal void CompleteRealtimePoll(IReadOnlyList<MachineTailReadResult> results)
    {
        if (_isLoadingLogs || results.Count == 0) return;

        if (IsBusy)
        {
            EnqueuePendingBatch(_pendingRealtimeChannel, results, StreamKindOtp);
            return;
        }

        if (_pendingRealtimeChannel.Reader.TryRead(out var firstPending))
        {
            var combined = new List<MachineTailReadResult>(firstPending.Count + results.Count);
            combined.AddRange(firstPending);
            while (_pendingRealtimeChannel.Reader.TryRead(out var pending))
            {
                combined.AddRange(pending);
            }
            combined.AddRange(results);
            ProcessRealtimeBatch(combined);
            return;
        }

        ProcessRealtimeBatch(results);
    }

    private void FlushPendingRealtimeBatches()
    {
        if (_isLoadingLogs || IsBusy) return;

        if (_pendingRealtimeChannel.Reader.TryRead(out var firstPending))
        {
            var combined = new List<MachineTailReadResult>(firstPending.Count);
            combined.AddRange(firstPending);
            while (_pendingRealtimeChannel.Reader.TryRead(out var pending))
            {
                combined.AddRange(pending);
            }
            ProcessRealtimeBatch(combined);
        }

        if (_pendingUnloadChannel.Reader.TryRead(out var firstUnloadPending))
        {
            var combinedUnload = new List<MachineUnloadReadResult>(firstUnloadPending.Count);
            combinedUnload.AddRange(firstUnloadPending);
            while (_pendingUnloadChannel.Reader.TryRead(out var pending))
            {
                combinedUnload.AddRange(pending);
            }
            ProcessUnloadRealtimeBatch(combinedUnload);
        }
    }

    private void ProcessRealtimeBatch(IReadOnlyList<MachineTailReadResult> results)
    {
        long cutoffTicks = ComputeHistoryCutoffTicks();
        bool hasNewUnits = false;
        int machinesWithNewUnits = 0;
        var newUnitsList = new List<UnitRecord>();
        var problems = new List<string>();
        var notes = new List<string>();
        bool[] wasSkipFirstByIndex = results.Count > 0 ? new bool[results.Count] : [];

        for (int i = 0; i < results.Count; i++)
        {
            var r = results[i];
            var st = r.State;
            if (!_tailStates.TryGetValue(st.Source, out var activeState) || !ReferenceEquals(activeState, st))
                continue;

            TailCheckpointSnapshot? snap = r.Snapshot;
            wasSkipFirstByIndex[i] = TrackAndResetSkipFirst(st, snap, StreamKindOtp);

            string? errMsg = !string.IsNullOrEmpty(r.ErrorMessage) ? r.ErrorMessage : snap?.ErrorText;
            if (r.Unreachable || r.TimedOut || !string.IsNullOrEmpty(errMsg))
            {
                problems.Add($"{snap?.Source ?? st.Source}: {errMsg ?? "Timed out"}");
                continue;
            }

            if (r.DroppedNew > 0)
            {
                notes.Add($"{snap?.Source ?? st.Source}: skipped {r.DroppedNew} blocks missing END");
            }

            if (r.Units.Count > 0)
            {
                int addedFromMachine = 0;
                foreach (var unit in r.Units)
                {
                    if (unit is null || (unit.Timestamp is { } ts && ts.Ticks < cutoffTicks))
                        continue;

                    newUnitsList.Add(unit);
                    addedFromMachine++;
                }

                if (addedFromMachine > 0)
                {
                    machinesWithNewUnits++;
                    hasNewUnits = true;
                }
            }
        }

        bool dayRolledOver = cutoffTicks > _lastRamRetentionCutoffTicks;
        bool siblingUnloadReassigned = false;
        bool siblingRowRefreshed = false;
        bool hasHeatmapRelevantUnit = false;

        if (hasNewUnits)
        {
            if (machinesWithNewUnits > 1 && newUnitsList.Count > 1)
            {
                newUnitsList = newUnitsList.OrderBy(u => u.Timestamp?.Ticks ?? 0L).ToList();
            }

            // Enrich newly arrived OTP units from UnLoad_1.log store (handles UnLoad arriving before OTP)
            _unloadEnrichmentStore.EnrichUnits(newUnitsList);

            DateTime? latestLiveTs = null;
            HashSet<(string Machine, string PanelName)>? multiRunKeys = null;
            foreach (var unit in newUnitsList)
            {
                if (!hasHeatmapRelevantUnit && IsHeatmapRelevantUnit(unit))
                {
                    hasHeatmapRelevantUnit = true;
                }

                unit.Index = DisplayState.AllUnits.Count;
                DisplayState.AllUnits.Add(unit);
                AddUnitToMachinePanelIndex(unit);
                if (!string.IsNullOrWhiteSpace(unit.PanelName))
                {
                    var key = (unit.Source ?? string.Empty, unit.PanelName);
                    if (_unitsByMachinePanel.TryGetValue(key, out var indexedList) && indexedList.Count > 1)
                    {
                        multiRunKeys ??= new HashSet<(string Machine, string PanelName)>(MachinePanelKeyComparer.Instance);
                        multiRunKeys.Add(key);
                    }
                }
                if (unit.Timestamp is { } ts && (!latestLiveTs.HasValue || ts > latestLiveTs.Value))
                {
                    latestLiveTs = ts;
                }
            }

            // If an earlier single OTP unit was provisionally enriched with GetNewest() when r2 arrived before u2,
            // re-resolve all runs of that (Machine, PanelName) by closest timestamp now that Count > 1.
            if (multiRunKeys is { Count: > 0 })
            {
                foreach (var key in multiRunKeys)
                {
                    if (!_unitsByMachinePanel.TryGetValue(key, out var panelUnits))
                        continue;

                    for (int i = 0; i < panelUnits.Count; i++)
                    {
                        var sibling = panelUnits[i];
                        bool wasHeatmapRelevant = IsHeatmapRelevantUnit(sibling);
                        if ((_unloadEnrichmentStore.TryGet(key.Machine, sibling.PanelName, sibling.Timestamp, out var bestInfo) ||
                             (!string.IsNullOrEmpty(key.Machine) &&
                              _unloadEnrichmentStore.TryGet(string.Empty, sibling.PanelName, sibling.Timestamp, out bestInfo))) &&
                            bestInfo is not null &&
                            ApplyUnloadToUnitAndRefreshRow(sibling, bestInfo, out bool enriched, out bool refreshed))
                        {
                            siblingUnloadReassigned |= enriched;
                            siblingRowRefreshed |= refreshed;
                            if (wasHeatmapRelevant || IsHeatmapRelevantUnit(sibling))
                            {
                                hasHeatmapRelevantUnit = true;
                            }
                        }
                    }
                }
            }

            if (latestLiveTs.HasValue && _loadedWindowEnd.HasValue && latestLiveTs.Value > _loadedWindowEnd.Value)
            {
                _loadedWindowEnd = latestLiveTs.Value;
            }

            int consecThreshold = _tuning.ConsecutiveNgThreshold;
            UnitRecord? bestAlertUnit = null;
            (string Source, string Pmnt)? bestFixtureKey = null;
            int bestAlertTier = 0;
            int bestAlertStreak = 0;
            bool bestCanTrigger = false;

            foreach (var unit in newUnitsList)
            {
                if (unit.Timestamp is { } ts && ts.Ticks < cutoffTicks)
                    continue;

                int streak = UpdateUnfilteredConsecutiveNg(unit);
                if (!unit.IsNg)
                    continue;

                if (streak <= 0) streak = 1;
                int tier = streak >= consecThreshold ? 2 : 1;
                var candidateKey = GetAlertFixtureKey(unit);
                bool canTrigger = ShouldRaiseOrUpdateAlert(tier, streak, candidateKey);
                if (bestAlertUnit is null ||
                    (canTrigger && !bestCanTrigger) ||
                    (canTrigger == bestCanTrigger &&
                     (tier > bestAlertTier || (tier == bestAlertTier && streak >= bestAlertStreak))))
                {
                    bestAlertUnit = unit;
                    bestFixtureKey = candidateKey;
                    bestAlertTier = tier;
                    bestAlertStreak = streak;
                    bestCanTrigger = canTrigger;
                }
            }

            if (bestAlertUnit is not null && bestCanTrigger)
            {
                _latestAlertPanelName = bestAlertUnit.PanelName;
                _latestAlertSource = bestAlertUnit.Source;
                _latestAlertFixtureKey = bestFixtureKey;
                _latestAlertFixtureResetObserved = false;
                _latestAlertSeverityTier = bestAlertTier;
                _latestAlertStreak = bestAlertStreak;
                IsAlertVisible = true;
                string nowTime = _timeProvider.GetLocalNow().DateTime.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
                string errStr = string.Join(", ", bestAlertUnit.Errors);

                if (bestAlertTier >= 2)
                {
                    AlertBackground = "#2F1218";
                    AlertBorderBrush = "#EF4444";
                    AlertTitle = _localization.Format("Alert_ConsecNgTitleFormat", bestAlertStreak);
                    AlertTitleColor = "#F59E0B";
                    AlertMessage = _localization.Format("Alert_ConsecNgMsgFormat", nowTime, bestAlertUnit.Source, bestAlertUnit.Pmnt, bestAlertStreak, bestAlertUnit.PanelName, errStr);
                    if (SoundAlert)
                    {
                        try { SystemSounds.Exclamation.Play(); } catch { }
                    }
                }
                else
                {
                    AlertBackground = "#241218";
                    AlertBorderBrush = "#EF4444";
                    AlertTitle = _localization.Get("Alert_NewDefectTitle");
                    AlertTitleColor = "#F87171";
                    AlertMessage = _localization.Format("Alert_NewDefectMsgFormat", nowTime, bestAlertUnit.Source, bestAlertUnit.Pmnt, bestAlertUnit.PanelName, errStr);
                    if (SoundAlert)
                    {
                        try { SystemSounds.Beep.Play(); } catch { }
                    }
                }
            }
        }

        int prunedFromRam = dayRolledOver ? PruneMemoryIfMidnightCrossed() : 0;

        bool presetRolledOver = IsRealtimeActive && TryRollActivePresetForward(_timeProvider.GetLocalNow().DateTime);
        if (hasHeatmapRelevantUnit || prunedFromRam > 0 || presetRolledOver || (dayRolledOver && _activeTimePreset != TimePresetFilter.None))
        {
            MarkHeatmapRelevantMutation();
        }

        if (siblingUnloadReassigned || siblingRowRefreshed)
        {
            RequestThrottledShiftHeatmapSync();
        }

        if (hasNewUnits || prunedFromRam > 0)
        {
            InvalidateShiftForecastCache();
        }

        if (hasNewUnits || siblingUnloadReassigned || prunedFromRam > 0 || presetRolledOver || (dayRolledOver && _activeTimePreset != TimePresetFilter.None))
        {
            if (siblingUnloadReassigned &&
                (SelectedApiFilter != ApiResultFilter.All || !string.IsNullOrWhiteSpace(SearchApiDefectCode)))
            {
                DisplayState.InvalidateShownProjection();
            }
            InvalidateSpcMesCache(clearRecords: false);
            ApplyFilter();
        }

        if (_historyStore is not null && !_disposed)
        {
            if (newUnitsList.Count > 0)
            {
                var eligibleUnits = FilterEligibleByTimestamp(newUnitsList, static u => u?.Timestamp, cutoffTicks);
                if (eligibleUnits.Count > 0)
                {
                    _historyCoordinator.EnqueueUnits(eligibleUnits);
                }
            }

            if (_historyStore.DatabaseGeneration == _syncedDbGeneration && _checkpointEligibleStreams.Count > 0)
            {
                List<SyncCheckpoint>? rtCheckpoints = null;
                for (int i = 0; i < results.Count; i++)
                {
                    var r = results[i];
                    var st = r.State;
                    if (!_tailStates.TryGetValue(st.Source, out var activeState) || !ReferenceEquals(activeState, st))
                        continue;

                    TailCheckpointSnapshot? snap = r.Snapshot;
                    string? errMsg = !string.IsNullOrEmpty(r.ErrorMessage) ? r.ErrorMessage : snap?.ErrorText;
                    bool readIncomplete = r.Unreachable || r.TimedOut || !string.IsNullOrEmpty(errMsg);
                    if (TryBuildRealtimeSyncCheckpoint(
                        snap,
                        StreamKindOtp,
                        readIncomplete,
                        r.Units,
                        static u => u?.Timestamp,
                        wasSkipFirstByIndex[i]) is { } cp)
                    {
                        rtCheckpoints ??= [];
                        rtCheckpoints.Add(cp);
                    }
                }

                if (rtCheckpoints is { Count: > 0 })
                {
                    _historyCoordinator.EnqueueSyncCheckpoints(rtCheckpoints, _syncedDbGeneration);
                }
            }

            _historyCoordinator.NotifyRealtimeTick();
        }

        if ((IsRealtimeActive || hasNewUnits) && !_backgroundMonitor.IsCameraHealthPolling)
        {
            _ = UpdateCameraHealthAsync(force: false);
        }

        if (IsRealtimeActive)
        {
            bool pastEndDateFilter = hasNewUnits &&
                GetActiveFilterEndTime() is { } activeEnd &&
                activeEnd < _timeProvider.GetLocalNow().DateTime;
            if (problems.Count > 0)
            {
                SetStatusLoc("Status_ConnLostRetryingFormat", "#EF4444", string.Join(" | ", problems));
                _rtHadProblem = true;
            }
            else if (notes.Count > 0)
            {
                SetStatus($"{string.Join(" | ", notes)}", "#F59E0B");
                _rtHadProblem = true;
            }
            else if (pastEndDateFilter)
            {
                SetStatusLoc("Status_LiveFilteredPastTo", "#F59E0B");
                _rtHadProblem = true;
            }
            else if (_rtHadProblem)
            {
                SetStatusLoc("Status_MonitoringParallel", "#10B981");
                _rtHadProblem = false;
            }
        }

        QueueAutoReportCheckIfNeeded(hasNewUnits);
        if (_lastShiftForecast is null || _lastForecastAllUnitsCount != DisplayState.AllUnits.Count)
        {
            RefreshShiftForecast();
        }
        else if (!hasNewUnits)
        {
            RefreshShiftForecastIfDue();
        }
    }

    // --- Shift Boundaries ---

    internal (TimeSpan DayStart, TimeSpan NightStart) GetConfiguredShiftBoundaries()
    {
        bool validDay = _tuning.DayShiftStartHour is >= 0 and <= 23 && _tuning.DayShiftStartMinute is >= 0 and <= 59;
        bool validNight = _tuning.NightShiftStartHour is >= 0 and <= 23 && _tuning.NightShiftStartMinute is >= 0 and <= 59;

        var dayStart = validDay
            ? new TimeSpan(_tuning.DayShiftStartHour, _tuning.DayShiftStartMinute, 0)
            : new TimeSpan(8, 30, 0);
        var nightStart = validNight
            ? new TimeSpan(_tuning.NightShiftStartHour, _tuning.NightShiftStartMinute, 0)
            : new TimeSpan(20, 30, 0);

        if (dayStart >= nightStart)
        {
            _errorLogger.LogDiagnostic(
                $"Invalid shift boundaries (dayStart={dayStart:hh\\:mm}, nightStart={nightStart:hh\\:mm}); using fallback 08:30-20:30.");
            return (new TimeSpan(8, 30, 0), new TimeSpan(20, 30, 0));
        }

        return (dayStart, nightStart);
    }

    // --- Camera Health ---

    public async Task UpdateCameraHealthAsync(bool force = false)
    {
        if (_cameraHealthBusy) return;
        var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;
        double elapsedMs = (nowUtc - _lastCameraHealthCheckUtc).TotalMilliseconds;
        if (!force && elapsedMs < _tuning.CameraHealthPollMs) return;

        var endpoints = GetEnabledCameraEndpoints();
        if (endpoints.Count == 0)
        {
            ApplyCameraHealthStatuses([]);
            return;
        }

        CancellationToken shutdownToken = TryCaptureShutdownToken();
        if (_disposed || shutdownToken.IsCancellationRequested)
            return;

        _cameraHealthBusy = true;
        _lastCameraHealthCheckUtc = nowUtc;

        try
        {
            var statuses = await _backgroundMonitor.CheckCameraHealthAsync(
                endpoints,
                _tuning.CameraHealthTimeoutMs,
                bypassCircuitBreaker: force,
                shutdownToken);
            if (!_disposed && !shutdownToken.IsCancellationRequested && statuses.Count > 0)
            {
                ApplyCameraHealthStatuses(statuses);
            }
        }
        catch (OperationCanceledException) when (_disposed || shutdownToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _errorLogger.LogException(ex, "UpdateCameraHealthAsync");
        }
        finally
        {
            _cameraHealthBusy = false;
        }
    }

    internal int PruneMemoryIfMidnightCrossed()
    {
        long cutoffTicks = ComputeHistoryCutoffTicks();
        if (cutoffTicks <= _lastRamRetentionCutoffTicks)
            return 0;

        _lastRamRetentionCutoffTicks = cutoffTicks;
        int prunedFromRam = DisplayState.State.PruneExpiredUnits(cutoffTicks);
        _unloadEnrichmentStore.PruneExpired(cutoffTicks);
        PruneUnitsByMachinePanel(cutoffTicks);
        if (_loadedWindowStart.HasValue && _loadedWindowStart.Value.Ticks < cutoffTicks)
        {
            _loadedWindowStart = new DateTime(cutoffTicks, DateTimeKind.Local);
        }

        if (prunedFromRam > 0)
        {
            SeedUnfilteredConsecutiveNg(DisplayState.AllUnits);
            MarkHeatmapRelevantMutation();
        }
        else if (DisplayState.AllUnits.Count == 0 && _unfilteredConsecutiveNg.Count > 0)
        {
            _unfilteredConsecutiveNg.Clear();
        }

        return prunedFromRam;
    }

    private void HandleSlidingWindowTrimmed()
    {
        MarkHeatmapRelevantMutation();
        RebuildUnitsByMachinePanel();
        SeedUnfilteredConsecutiveNg(DisplayState.AllUnits);

        long unloadCutoffTicks = ComputeHistoryCutoffTicks();
        if (DisplayState.AllUnits.Count > 0 && DisplayState.AllUnits[0].Timestamp is { } oldestSurvivingTs)
        {
            long slidingCutoffTicks = ExpandBoundaryTime(oldestSurvivingTs, -UnloadHistoryBoundaryMargin)!.Value.Ticks;
            if (slidingCutoffTicks > unloadCutoffTicks)
            {
                unloadCutoffTicks = slidingCutoffTicks;
            }
        }

        _unloadEnrichmentStore.PruneExpired(unloadCutoffTicks);
    }

    private void SeedUnfilteredConsecutiveNg(IReadOnlyList<UnitRecord> units)
    {
        _unfilteredConsecutiveNg.Clear();
        for (int i = 0; i < units.Count; i++)
        {
            _ = UpdateUnfilteredConsecutiveNg(units[i], trackAlertReset: false);
        }
    }

    private int UpdateUnfilteredConsecutiveNg(UnitRecord unit, bool trackAlertReset = true)
    {
        if (string.IsNullOrWhiteSpace(unit.Pmnt))
            return unit.IsNg ? 1 : 0;

        var key = (unit.Source?.Trim() ?? string.Empty, unit.Pmnt.Trim());
        if (unit.IsNg)
        {
            _unfilteredConsecutiveNg.TryGetValue(key, out int prev);
            int next = prev + 1;
            _unfilteredConsecutiveNg[key] = next;
            return next;
        }

        _unfilteredConsecutiveNg.Remove(key);
        if (trackAlertReset &&
            IsAlertVisible &&
            _latestAlertFixtureKey is { } activeKey &&
            AreSameAlertFixture(key, activeKey))
        {
            _latestAlertFixtureResetObserved = true;
        }
        return 0;
    }

    private static (string Source, string Pmnt)? GetAlertFixtureKey(UnitRecord unit) =>
        string.IsNullOrWhiteSpace(unit.Pmnt)
            ? null
            : (unit.Source?.Trim() ?? string.Empty, unit.Pmnt.Trim());

    private static bool AreSameAlertFixture((string Source, string Pmnt)? a, (string Source, string Pmnt)? b) =>
        a is { } fa && b is { } fb &&
        StringComparer.OrdinalIgnoreCase.Equals(fa.Source, fb.Source) &&
        StringComparer.OrdinalIgnoreCase.Equals(fa.Pmnt, fb.Pmnt);

    private bool ShouldRaiseOrUpdateAlert(int tier, int streak, (string Source, string Pmnt)? fixtureKey)
    {
        if (!IsAlertVisible || tier > _latestAlertSeverityTier)
            return true;

        if (tier < _latestAlertSeverityTier)
            return false;

        if (!AreSameAlertFixture(fixtureKey, _latestAlertFixtureKey))
            return true;

        return (tier >= 2 && _latestAlertFixtureResetObserved) || streak >= _latestAlertStreak;
    }

    private string BuildCameraHealthToolTip(CameraHealthStatus status)
    {
        string stateText = _localization.Get(status.Online ? "CameraHealth_Online" : "CameraHealth_Offline");
        return _localization.Format("CameraHealth_ToolTipFormat", status.Code, status.Machine, stateText, status.Root);
    }

    private void ApplyCameraHealthStatuses(IReadOnlyList<CameraHealthStatus> statuses)
    {
        if (statuses.Count == 0)
        {
            if (CameraHealthItems.Count > 0)
            {
                CameraHealthItems = [];
            }
            return;
        }

        var localized = new CameraHealthStatus[statuses.Count];
        for (int i = 0; i < statuses.Count; i++)
        {
            CameraHealthStatus item = statuses[i];
            localized[i] = item with { LocalizedToolTip = BuildCameraHealthToolTip(item) };
        }

        if (AreCameraHealthListsEqual(CameraHealthItems, localized))
        {
            return;
        }

        CameraHealthItems = new ObservableCollection<CameraHealthStatus>(localized);
    }

    private static bool AreCameraHealthListsEqual(
        ObservableCollection<CameraHealthStatus> current,
        IReadOnlyList<CameraHealthStatus> next)
    {
        if (current.Count != next.Count) return false;
        for (int i = 0; i < current.Count; i++)
        {
            if (!Equals(current[i], next[i]))
            {
                return false;
            }
        }
        return true;
    }
}

