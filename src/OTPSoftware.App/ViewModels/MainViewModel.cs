namespace OTPSoftware.App.ViewModels;

using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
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
/// Primary MVVM coordinator for MainWindow.
/// Coordinates DisplayStateViewModel, ChartViewModel, GridActionsViewModel, BackgroundMonitorService,
/// and core domain services. Uses C# 14 <c>field</c> contextual keyword in all property setters.
/// Split into partial classes by functional domain (Filtering, Polling).
/// </summary>
public sealed partial class MainViewModel : ViewModelBase, IDisposable
{
    private readonly ISettingsService _settingsService;
    private readonly IStatisticsService _statisticsService;
    private readonly IExportService _exportService;
    private readonly IShiftReportService _shiftReportService;
    private readonly IMesDetailService _mesDetailService;
    private readonly ICameraImageService _cameraImageService;
    private readonly ILogTailReaderService _logTailReaderService;
    private readonly IAoiDefectDictionaryService _aoiDefectDictionary;
    private readonly IUnloadLogParserService _unloadLogParser;
    private readonly IUnloadEnrichmentStore _unloadEnrichmentStore;
    private readonly IHistoryStore? _historyStore;
    private readonly TimeProvider _timeProvider;
    private readonly HistoryPersistenceCoordinator _historyCoordinator;
    private readonly ErrorLoggerService _errorLogger;
    private readonly TuningOptions _tuning;
    private readonly BackgroundMonitorService _backgroundMonitor;
    private readonly IDialogService _dialogService;
    private readonly ILocalizationService _localization;
    private readonly bool _hasCustomLocalizationService;
    private readonly bool _hasCustomDialogService;
    private OtpSettings _settings;
    private volatile bool _disposed;
    private int _disposeState;
    private readonly CancellationTokenSource _shutdownCts = new();
    private int _busyRefCount;
    private int _isOpeningMesDetail;
    private string? _lastStatusKey = "Status_ReadyShort";
    private string _lastStatusColor = "#38BDF8";
    private object?[]? _lastStatusArgs;
    private string? _latestAlertPanelName;
    private string? _latestAlertSource;
    private (string Source, string Pmnt)? _latestAlertFixtureKey;
    private bool _latestAlertFixtureResetObserved;
    private int _latestAlertSeverityTier;
    private int _latestAlertStreak;
    private readonly Dictionary<(string Source, string Pmnt), int> _unfilteredConsecutiveNg = new(MachinePanelKeyComparer.Instance);
    private readonly SpcMesCacheCoordinator _spcMesCache;
    private ShiftHeatmapViewModel? _activeShiftHeatmapVm;
    private SystemHealthViewModel? _activeSystemHealthVm;
    private DispatcherTimer? _heatmapSyncTimer;
    private long _heatmapRelevantMutationVersion;
    private long _lastSyncedHeatmapMutationVersion = -1;
    private string? _lastHeatmapObservedScopeSig;
    private int _heatmapSyncDeferredByModal;
    private readonly Dictionary<(string Machine, string StreamKind), string> _checkpointEligibleStreams = new(OrdinalIgnoreCaseTupleComparer.Instance);
    private readonly Dictionary<(string Machine, string StreamKind), long> _lastObservedStreamOffsets = new(OrdinalIgnoreCaseTupleComparer.Instance);
    private readonly Dictionary<(string Machine, string StreamKind), long> _lastCheckpointMaxTimestampTicks = new(OrdinalIgnoreCaseTupleComparer.Instance);
    private long _syncedDbGeneration;
    private long _chartRefreshVersion;
    private readonly Dictionary<(string Machine, string PanelName), List<UnitRecord>> _unitsByMachinePanel = new(MachinePanelKeyComparer.Instance);

    internal int UnfilteredConsecutiveNgCount => _unfilteredConsecutiveNg.Count;

    internal bool TryGetUnfilteredConsecutiveNg(string source, string pmnt, out int streak) =>
        _unfilteredConsecutiveNg.TryGetValue((source ?? string.Empty, pmnt), out streak);

    internal Dispatcher? UiDispatcherOverride { get; set; }
    internal Func<string, Task<bool>>? ClipboardWriterOverride { get; set; }
    internal Action<string>? LaunchExplorerFolderOverride { get; set; }
    internal bool PersistUserStateOnClose { get; set; } = true;
    internal ShiftHeatmapViewModel? ActiveShiftHeatmapViewModelForTest => _activeShiftHeatmapVm;
    internal SystemHealthViewModel? ActiveSystemHealthViewModelForTest => _activeSystemHealthVm;
    internal bool IsHeatmapSyncTimerEnabledForTest => _heatmapSyncTimer?.IsEnabled ?? false;
    internal long HeatmapRelevantMutationVersionForTest => _heatmapRelevantMutationVersion;
    internal long LastSyncedHeatmapMutationVersionForTest => _lastSyncedHeatmapMutationVersion;
    internal bool IsHeatmapSyncDeferredByModalForTest => Volatile.Read(ref _heatmapSyncDeferredByModal) != 0;
    internal bool IsOpeningMesDetailForTest => Volatile.Read(ref _isOpeningMesDetail) != 0;
    internal void InvokeHeatmapSyncTimerTickForTest() => OnHeatmapSyncTimerTick(this, EventArgs.Empty);

    private sealed class BusyScope(MainViewModel owner) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                owner.ReleaseBusyScope();
            }
        }
    }

    internal IDisposable EnterBusyScope()
    {
        if (Interlocked.Increment(ref _busyRefCount) == 1)
        {
            IsBusy = true;
        }
        return new BusyScope(this);
    }

    private void ReleaseBusyScope()
    {
        if (Interlocked.Decrement(ref _busyRefCount) <= 0)
        {
            Interlocked.Exchange(ref _busyRefCount, 0);
            IsBusy = false;
        }
    }

    private void CancelShutdownCtsSafe()
    {
        try
        {
            _shutdownCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private CancellationToken TryCaptureShutdownToken()
    {
        if (_disposed)
            return new CancellationToken(canceled: true);

        try
        {
            return _shutdownCts.Token;
        }
        catch (ObjectDisposedException)
        {
            return new CancellationToken(canceled: true);
        }
    }

    public MainViewModel(
        string? appRootDir = null,
        string? initialLogFile = null,
        string? initialLogFile2 = null,
        ISettingsService? settingsService = null,
        IStatisticsService? statisticsService = null,
        IExportService? exportService = null,
        IMesDetailService? mesDetailService = null,
        ICameraImageService? cameraImageService = null,
        ILogTailReaderService? logTailReaderService = null,
        BackgroundMonitorService? backgroundMonitor = null,
        ErrorLoggerService? errorLogger = null,
        TuningOptions? tuning = null,
        IDialogService? dialogService = null,
        ILocalizationService? localizationService = null,
        IUnloadLogParserService? unloadLogParser = null,
        IUnloadEnrichmentStore? unloadEnrichmentStore = null,
        IAoiDefectDictionaryService? aoiDefectDictionary = null,
        IHistoryStore? historyStore = null,
        TimeProvider? timeProvider = null,
        bool enableHistoryPersistence = true,
        IShiftReportService? shiftReportService = null)
    {
        AppRootDir = string.IsNullOrWhiteSpace(appRootDir)
            ? App.ResolveAppRootDir()
            : appRootDir;

        _timeProvider = timeProvider ?? TimeProvider.System;
        _errorLogger = errorLogger ?? new ErrorLoggerService(AppRootDir);
        _hasCustomDialogService = dialogService is not null;
        _dialogService = dialogService ?? new WpfDialogService();
        _hasCustomLocalizationService = localizationService is not null;
        _localization = localizationService ?? new LocalizationService();
        _settingsService = settingsService ?? new SettingsService();
        _settings = _settingsService.LoadSettings(AppRootDir);
        _tuning = tuning ?? _settings.Tuning ?? new TuningOptions();
        _statisticsService = statisticsService ?? new StatisticsService(_settings.MesSpecs);
        _exportService = exportService ?? new ExportService();
        _shiftReportService = shiftReportService ?? new ShiftReportService(_statisticsService, _exportService);
        _cameraImageService = cameraImageService ?? new CameraImageService(timeProvider: _timeProvider);
        _logTailReaderService = logTailReaderService ?? new LogTailReaderService();
        var trustedRoots = CollectTrustedRoots(_settings.Machines);
        var dictionaryTrustedRoots = BuildDictionaryTrustedRoots(_settings.Machines, machineRows: null, trustedRoots);
        _aoiDefectDictionary = aoiDefectDictionary ?? new AoiDefectDictionaryService(
            _cameraImageService,
            trustedRoots: dictionaryTrustedRoots);
        _unloadLogParser = unloadLogParser ?? new UnloadLogParserService(_aoiDefectDictionary);
        _unloadEnrichmentStore = unloadEnrichmentStore ?? new UnloadEnrichmentStore(capacity: 0, timeProvider: _timeProvider);
        _lastRamRetentionCutoffTicks = ComputeHistoryCutoffTicks();
        if (enableHistoryPersistence)
        {
            if (historyStore is not null)
            {
                _historyStore = historyStore;
            }
            else
            {
                string dbPath = SqliteHistoryStore.ResolveDatabasePath(AppRootDir, out bool redirectedToLocalAppData);
                if (redirectedToLocalAppData)
                {
                    _errorLogger.LogDiagnostic(
                        $"Redirected SQLite history database outside network/UNC root '{AppRootDir}' to '{dbPath}'.");
                }
                _historyStore = new SqliteHistoryStore(
                    dbPath,
                    retentionDays: _tuning.ResolveClampedRetentionDays(),
                    timeProvider: _timeProvider,
                    diagnosticLogger: _errorLogger.LogDiagnostic);
            }
        }
        _historyCoordinator = new HistoryPersistenceCoordinator(
            _historyStore,
            _errorLogger,
            timeProvider: _timeProvider);
        _mesDetailService = mesDetailService ?? new MesDetailService(
            _settings.MesSpecs,
            unloadStore: _unloadEnrichmentStore,
            historyStore: _historyStore);
        _backgroundMonitor = backgroundMonitor ?? new BackgroundMonitorService(
            _logTailReaderService,
            _cameraImageService,
            _mesDetailService,
            _errorLogger,
            _tuning,
            _unloadLogParser,
            _unloadEnrichmentStore,
            trustedRoots,
            _timeProvider);

        var guiState = new GuiDisplayState
        {
            MaxRetainedUnits = _tuning.MaxRetainedUnits,
            TrimBatch = _tuning.SlidingWindowTrimBatch
        };
        DisplayState = new DisplayStateViewModel(guiState);
        DisplayList = DisplayState.DisplayList;
        DisplayState.Cleared += OnDisplayStateCleared;
        guiState.DisplayListReplaced += OnDisplayListReplaced;
        guiState.ArchiveError += (_, ex) => _errorLogger.LogException(ex, "GuiDisplayState.Archive");

        Chart = new ChartViewModel(_statisticsService, _localization, _timeProvider)
        {
            ChartVisualThreshold = _tuning.ChartVisualThreshold,
            MesRecordsProvider = ResolveMesRecordsForChartScope,
            ShiftBoundariesProvider = GetConfiguredShiftBoundaries
        };
        Chart.FilterChanged += OnChartFilterChanged;

        _spcMesCache = new SpcMesCacheCoordinator(
            _backgroundMonitor,
            _errorLogger,
            _tuning,
            AppRootDir,
            GetMachineMesLogCandidates,
            () => MachineRows.Select(r => (r.Name, r.Enabled)).ToArray(),
            () => SelectedSourceIndex,
            GetActiveFilterStartTime,
            GetActiveFilterEndTime,
            () => DisplayState.ScopeUnits,
            () => DisplayState.ScopeSig,
            () => DisplayState.AllUnits.Count,
            IsSpcHistogramViewActive,
            () => Chart.MesRecords is not null || Chart.SpcSampleValues is { Count: > 0 },
            RequestChartRefresh,
            IsUnloadHealthyForMachine,
            OnSpcLoadingStateChanged,
            _timeProvider);

        GridActions = new GridActionsViewModel(_localization);

        // Commands
        SetLanguageCommand = new RelayCommand(ExecuteSetLanguage);
        ToggleMachineConfigCommand = new RelayCommand(() => IsMachineConfigExpanded = !IsMachineConfigExpanded);
        SetStatusFilterCommand = new RelayCommand(ExecuteSetStatusFilter);
        ApplyCurrentShiftFilterCommand = new RelayCommand(ApplyCurrentShiftFilter);
        ApplyTodayFilterCommand = new RelayCommand(ApplyTodayFilter);
        LoadLogCommand = new AsyncRelayCommand(LoadLogsAsync, onError: ex => _errorLogger.LogException(ex, "LoadLogCommand"));
        DismissAlertCommand = new RelayCommand(() =>
        {
            IsAlertVisible = false;
            _latestAlertPanelName = null;
            _latestAlertSource = null;
            _latestAlertFixtureKey = null;
            _latestAlertFixtureResetObserved = false;
            _latestAlertSeverityTier = 0;
            _latestAlertStreak = 0;
        });
        InspectLatestNgCommand = new AsyncRelayCommand(InspectLatestNgAsync, onError: ex => _errorLogger.LogException(ex, "InspectLatestNgCommand"));
        ToggleAdvancedFiltersCommand = new RelayCommand(() => IsAdvancedFiltersExpanded = !IsAdvancedFiltersExpanded);
        ClearFilterCommand = new RelayCommand(ClearFilter);
        ToggleRealtimeCommand = new RelayCommand(ToggleRealtime);

        CopyCellCommand = new AsyncRelayCommand(ExecuteCopyCellAsync, onError: ex => _errorLogger.LogException(ex, "CopyCellCommand"));
        CopyRowCommand = new AsyncRelayCommand(param => CopySelectedRowsAsync(param as IEnumerable<DisplayRowViewModel>, includeHeader: false), onError: ex => _errorLogger.LogException(ex, "CopyRowCommand"));
        CopyRowWithHeaderCommand = new AsyncRelayCommand(param => CopySelectedRowsAsync(param as IEnumerable<DisplayRowViewModel>, includeHeader: true), onError: ex => _errorLogger.LogException(ex, "CopyRowWithHeaderCommand"));
        CopyPanelCommand = new AsyncRelayCommand(ExecuteCopyPanelAsync, onError: ex => _errorLogger.LogException(ex, "CopyPanelCommand"));
        CopyBluCommand = new AsyncRelayCommand(ExecuteCopyBluAsync, onError: ex => _errorLogger.LogException(ex, "CopyBluCommand"));
        CopyPmntCommand = new AsyncRelayCommand(ExecuteCopyCurrentPmntAsync, onError: ex => _errorLogger.LogException(ex, "CopyPmntCommand"));
        FilterCurrentPmntCommand = new RelayCommand(ExecuteFilterCurrentPmnt);
        AddPmntToFilterCommand = new RelayCommand(ExecuteAddPmntToFilter);
        FilterCurrentPanelCommand = new RelayCommand(ExecuteFilterCurrentPanel);
        CopyFilteredPanelsCommand = new AsyncRelayCommand(CopyFilteredPanelsAsync, onError: ex => _errorLogger.LogException(ex, "CopyFilteredPanelsCommand"));
        ExportContainmentCsvCommand = new AsyncRelayCommand(
            param => ExportContainmentCsvAsync(param as string),
            canExecute: _ => Volatile.Read(ref _isExportingContainmentCsv) == 0,
            onError: ex => _errorLogger.LogException(ex, "ExportContainmentCsvCommand"));
        OpenImagesLeftCommand = new AsyncRelayCommand(OpenPrimaryOrFallbackImagesAsync, onError: ex => _errorLogger.LogException(ex, "OpenImagesLeftCommand"));
        OpenImagesRightCommand = new AsyncRelayCommand(() => OpenPanelImagesAsync(CameraTargetSide.Right), onError: ex => _errorLogger.LogException(ex, "OpenImagesRightCommand"));
        ShowMesDetailCommand = new AsyncRelayCommand(
            param => ShowMesDetailsForItemAsync(param as DisplayRowViewModel ?? SelectedResultItem),
            canExecute: param => Volatile.Read(ref _isOpeningMesDetail) == 0 && (param is DisplayRowViewModel || SelectedResultItem is not null),
            onError: ex => _errorLogger.LogException(ex, "ShowMesDetailCommand"));
        RefreshCameraHealthCommand = new AsyncRelayCommand(() => UpdateCameraHealthAsync(force: true), onError: ex => _errorLogger.LogException(ex, "RefreshCameraHealthCommand"));
        OpenShiftHeatmapCommand = new RelayCommand(OpenShiftHeatmap);
        OpenErrorTrendChartCommand = new RelayCommand(OpenErrorTrendChart);
        OpenSystemHealthCommand = new RelayCommand(OpenSystemHealth);
        ExportReportCommand = new AsyncRelayCommand(
            param => ExportReportAsync(param as string),
            canExecute: _ => Volatile.Read(ref _isExportingReport) == 0,
            onError: ex => _errorLogger.LogException(ex, "ExportReportCommand"));

        LanguageChangedEventManager.AddHandler(_localization, OnLanguageChanged);
        InitializeMachinesAndUserState(initialLogFile, initialLogFile2);
        RefreshLocalizedPropertiesOnLanguageChange();
    }

    public event EventHandler? ChartRefreshRequested;
    public event EventHandler<DisplayRowViewModel>? AutoScrollRequested;

    public ICommand OpenShiftHeatmapCommand { get; }

    public ICommand OpenErrorTrendChartCommand { get; }

    public ICommand OpenSystemHealthCommand { get; }

    public ICommand ExportReportCommand { get; }

    public bool IsErrorTrendChartOpen
    {
        get => field;
        private set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged();
            }
        }
    }

    public string AppRootDir { get; }

    public OtpSettings Settings => _settings;

    public TuningOptions Tuning => _tuning;

    public BackgroundMonitorService BackgroundMonitor => _backgroundMonitor;

    public IUnloadEnrichmentStore UnloadEnrichmentStore => _unloadEnrichmentStore;

    public DisplayStateViewModel DisplayState { get; }

    public GuiDisplayState State => DisplayState.State;

    public IReadOnlyList<UnitRecord> ScopeUnits => DisplayState.ScopeUnits;

    public ChartViewModel Chart { get; }

    public GridActionsViewModel GridActions { get; }

    public ILocalizationService Localization => _localization;

    public string CurrentLanguage => _localization.CurrentLanguage;

    public bool IsLanguageEn => string.Equals(_localization.CurrentLanguage, "en", StringComparison.OrdinalIgnoreCase);

    public bool IsLanguageZh => string.Equals(_localization.CurrentLanguage, "zh", StringComparison.OrdinalIgnoreCase);

    public bool IsLanguageVi => string.Equals(_localization.CurrentLanguage, "vi", StringComparison.OrdinalIgnoreCase);

    public ICommand SetLanguageCommand { get; }

    private void ExecuteSetLanguage(object? parameter)
    {
        if (parameter is string code && _localization.SetLanguage(code))
        {
            ScheduleUserStateSave();
        }
    }

    private void OnLanguageChanged(object? sender, LanguageChangedEventArgs e)
    {
        OnPropertyChanged(nameof(CurrentLanguage));
        OnPropertyChanged(nameof(IsLanguageEn));
        OnPropertyChanged(nameof(IsLanguageZh));
        OnPropertyChanged(nameof(IsLanguageVi));
        OnPropertyChanged(nameof(DefectRateText));

        RefreshLocalizedPropertiesOnLanguageChange();
    }

    private void RefreshLocalizedPropertiesOnLanguageChange()
    {
        // 1. Subtitle & SourceFilterItems
        if (MachineRows.Count > 0)
        {
            string namesStr = string.Join(" + ", MachineRows.Select(m => m.Name));
            AppSubtitle = _localization.Format("Header_SubtitleMachines", MachineRows.Count, namesStr);
        }
        else
        {
            AppSubtitle = _localization.Get("Header_SubtitleDefault");
        }

        int prevSourceIdx = SelectedSourceIndex;
        _suppressFilterEvents = true;
        try
        {
            var newSourceItems = new ObservableCollection<string> { _localization.Get("Filter_AllMachines") };
            foreach (var row in MachineRows)
            {
                row.RefreshLocalization();
                newSourceItems.Add(_localization.Format("Filter_OnlyMachineFormat", row.Name));
            }
            SourceFilterItems = newSourceItems;
            SelectedSourceIndex = Math.Clamp(prevSourceIdx, 0, Math.Max(0, newSourceItems.Count - 1));
        }
        finally
        {
            _suppressFilterEvents = false;
        }

        // 2. Realtime button & status + advanced filter button label
        RealtimeButtonText = _localization.Get(IsRealtimeActive ? "Filter_StopRealtime" : "Filter_StartRealtime");
        RealtimeStatusText = _localization.Get(IsRealtimeActive ? "Footer_RtRunning" : "Footer_RtStopped");
        OnPropertyChanged(nameof(AdvancedFilterButtonText));

        // 3. Footer filtered count
        RefreshFilteredCountText();

        // 4. Default alert strings when not actively showing a custom unit alert
        if (!IsAlertVisible)
        {
            AlertTitle = _localization.Get("Alert_NewDefectTitle");
            AlertMessage = _localization.Get("Alert_NewDefectDefault");
        }

        // 5. Sub-ViewModels
        GridActions.RefreshLocalization(_settings.MachinesByName);
        Chart.RefreshLocalization();
        RequestChartRefresh();

        // 6. Re-evaluate metrics strings (ShiftTargetText, KpiAlertLevel, etc.) from cached stats
        RefreshLocalizedKpiTextFromCachedStats();

        // 7. Re-localize camera health status tooltips
        if (CameraHealthItems.Count > 0)
        {
            ApplyCameraHealthStatuses(CameraHealthItems.ToArray());
        }

        // 8. Re-apply last localized status indicator
        if (!string.IsNullOrEmpty(_lastStatusKey))
        {
            StatusIndicatorText = _lastStatusArgs is { Length: > 0 }
                ? _localization.Format(_lastStatusKey, _lastStatusArgs)
                : _localization.Get(_lastStatusKey);
            StatusIndicatorColor = _lastStatusColor;
        }
    }

    // --- Header & Machines ---

    public string AppSubtitle
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "Multi-Machine Parallel Monitoring";

    public ObservableCollection<MachineRowViewModel> MachineRows
    {
        get => field;
        set { if (!ReferenceEquals(field, value)) { field = value; OnPropertyChanged(); } }
    } = [];

    public bool IsMachineConfigExpanded
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    }

    public ICommand ToggleMachineConfigCommand { get; }

    public string StatusIndicatorText
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "● Ready";

    public string StatusIndicatorColor
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "#38BDF8";

    // --- Alert Banner Properties & Commands ---

    public bool IsAlertVisible
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    }

    public string AlertTitle
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "NEW DEFECT ALERT:";

    public string AlertMessage
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "Defect NG detected...";

    public string AlertTitleColor
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "#F87171";

    public string AlertBackground
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "#241218";

    public string AlertBorderBrush
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "#EF4444";

    public ICommand DismissAlertCommand { get; }
    public ICommand InspectLatestNgCommand { get; }

    private Task InspectLatestNgAsync()
    {
        DisplayRowViewModel? targetRow = null;
        var shownUnits = DisplayState.ShownUnits;
        if (!string.IsNullOrWhiteSpace(_latestAlertPanelName))
        {
            for (int i = shownUnits.Count - 1; i >= 0; i--)
            {
                var u = shownUnits[i];
                if ((u.IsNg || GuiDisplayState.UnitHasAoiNg(u)) &&
                    string.Equals(u.PanelName, _latestAlertPanelName, StringComparison.OrdinalIgnoreCase) &&
                    (string.IsNullOrWhiteSpace(_latestAlertSource) ||
                     string.Equals(u.Source, _latestAlertSource, StringComparison.OrdinalIgnoreCase)))
                {
                    targetRow = (uint)i < (uint)DisplayList.Count
                        ? DisplayList[i]
                        : DisplayState.State.GetOrCreateDisplayRow(u, _settings.MachinesByName);
                    break;
                }
            }

            if (targetRow is null)
            {
                var allUnits = DisplayState.AllUnits;
                for (int i = allUnits.Count - 1; i >= 0; i--)
                {
                    var u = allUnits[i];
                    if ((u.IsNg || GuiDisplayState.UnitHasAoiNg(u)) &&
                        string.Equals(u.PanelName, _latestAlertPanelName, StringComparison.OrdinalIgnoreCase) &&
                        (string.IsNullOrWhiteSpace(_latestAlertSource) ||
                         string.Equals(u.Source, _latestAlertSource, StringComparison.OrdinalIgnoreCase)))
                    {
                        targetRow = DisplayState.State.GetOrCreateDisplayRow(u, _settings.MachinesByName);
                        break;
                    }
                }
            }
        }

        if (targetRow is null)
        {
            for (int i = shownUnits.Count - 1; i >= 0; i--)
            {
                var u = shownUnits[i];
                if (u.IsNg || GuiDisplayState.UnitHasAoiNg(u))
                {
                    targetRow = (uint)i < (uint)DisplayList.Count
                        ? DisplayList[i]
                        : DisplayState.State.GetOrCreateDisplayRow(u, _settings.MachinesByName);
                    break;
                }
            }

            if (targetRow is null)
            {
                var allUnits = DisplayState.AllUnits;
                for (int i = allUnits.Count - 1; i >= 0; i--)
                {
                    var u = allUnits[i];
                    if (u.IsNg || GuiDisplayState.UnitHasAoiNg(u))
                    {
                        targetRow = DisplayState.State.GetOrCreateDisplayRow(u, _settings.MachinesByName);
                        break;
                    }
                }
            }
        }

        return targetRow is not null ? ShowMesDetailsForItemAsync(targetRow) : Task.CompletedTask;
    }

    // --- Context Menu / Cell Actions ---

    public ICommand CopyCellCommand { get; }
    public ICommand CopyRowCommand { get; }
    public ICommand CopyRowWithHeaderCommand { get; }
    public ICommand CopyPanelCommand { get; }
    public ICommand CopyBluCommand { get; }
    public ICommand CopyPmntCommand { get; }
    public ICommand FilterCurrentPmntCommand { get; }
    public ICommand AddPmntToFilterCommand { get; }
    public ICommand FilterCurrentPanelCommand { get; }
    public ICommand CopyFilteredPanelsCommand { get; }
    public ICommand ExportContainmentCsvCommand { get; }
    public ICommand OpenImagesLeftCommand { get; }
    public ICommand OpenImagesRightCommand { get; }
    public ICommand ShowMesDetailCommand { get; }

    private Task<bool> WriteClipboardAsync(string? text)
    {
        if (string.IsNullOrEmpty(text)) return Task.FromResult(false);
        return ClipboardWriterOverride is not null
            ? ClipboardWriterOverride(text)
            : GridActionsViewModel.SetSafeClipboardAsync(text, _tuning.ClipboardRetries, _tuning.ClipboardRetryDelayMs);
    }

    private async Task CopyTextToClipboardAsync(string? text, string prefixKey, string? customColumnLabel = null)
    {
        if (_disposed || string.IsNullOrEmpty(text)) return;
        if (await WriteClipboardAsync(text).ConfigureAwait(true) &&
            Volatile.Read(ref _disposeState) == 0)
        {
            string prefix = !string.IsNullOrEmpty(customColumnLabel)
                ? _localization.Format(prefixKey, customColumnLabel)
                : _localization.Get(prefixKey);
            SetStatus($"{prefix}: {text}", "#10B981");
        }
    }

    public Task CopyDoubleClickedCellAsync(DisplayRowViewModel? item, string? colProp, string? colHeader = null)
    {
        if (item is null || string.IsNullOrEmpty(colProp)) return Task.CompletedTask;
        string val = GridActionsViewModel.GetCellValueByProperty(item, colProp);
        return CopyTextToClipboardAsync(val, "Status_CopiedColFormat", colHeader ?? colProp);
    }

    private Task ExecuteCopyCellAsync()
    {
        var item = GridActions.LastRightClickedItem ?? SelectedResultItem;
        string prop = GridActions.LastRightClickedColProp;
        if (item is null || string.IsNullOrEmpty(prop)) return Task.CompletedTask;

        string val = GridActionsViewModel.GetCellValueByProperty(item, prop);
        return CopyTextToClipboardAsync(val, "Status_CopiedPrefix");
    }

    public async Task CopySelectedRowsAsync(IEnumerable<DisplayRowViewModel>? rows, bool includeHeader = false)
    {
        bool usedProvider = rows is null;
        IEnumerable<DisplayRowViewModel>? sourceRows = rows ?? GridActions.SelectedRowsProvider?.Invoke();

        string clipText = string.Empty;
        int copiedCount = 0;
        int totalCount = 0;

        if (sourceRows is not null)
        {
            clipText = GridActionsViewModel.FormatSelectedRows(
                sourceRows,
                includeHeader,
                _localization,
                GridActionsViewModel.MaxCopyRows,
                out copiedCount,
                out totalCount);
        }

        if (copiedCount == 0)
        {
            var fallback = GridActions.LastRightClickedItem ?? SelectedResultItem;
            if (fallback is null) return;

            clipText = GridActionsViewModel.FormatSelectedRows(
                [fallback],
                includeHeader,
                _localization,
                GridActionsViewModel.MaxCopyRows,
                out copiedCount,
                out totalCount);
        }

        if (copiedCount == 0) return;

        if ((usedProvider || copiedCount >= GridActionsViewModel.MaxCopyRows) &&
            GridActions.SelectedRowsTotalCountProvider is { } totalCountProvider)
        {
            totalCount = Math.Max(totalCount, totalCountProvider());
        }

        if (await WriteClipboardAsync(clipText).ConfigureAwait(true) &&
            Volatile.Read(ref _disposeState) == 0)
        {
            if (totalCount > copiedCount)
            {
                SetStatusLoc("Status_CopiedRowsCappedFormat", "#F59E0B", copiedCount, totalCount);
            }
            else if (copiedCount == 1)
            {
                SetStatusLoc("Status_CopiedOneRow", "#10B981");
            }
            else
            {
                SetStatusLoc("Status_CopiedRowsFormat", "#10B981", copiedCount);
            }
        }
    }

    private Task ExecuteCopyPanelAsync()
    {
        var item = GridActions.LastRightClickedItem ?? SelectedResultItem;
        return CopyTextToClipboardAsync(item?.PanelName, "Status_CopiedPanel");
    }

    private Task ExecuteCopyBluAsync()
    {
        var item = GridActions.LastRightClickedItem ?? SelectedResultItem;
        return CopyTextToClipboardAsync(item?.BluName, "Status_CopiedBlu");
    }

    private Task ExecuteCopyCurrentPmntAsync()
    {
        var item = GridActions.LastRightClickedItem ?? SelectedResultItem;
        return CopyTextToClipboardAsync(item?.PMNT, "Status_CopiedPmnt");
    }

    private void ExecuteFilterCurrentPmnt()
    {
        var item = GridActions.LastRightClickedItem ?? SelectedResultItem;
        if (item is not null && !string.IsNullOrEmpty(item.PMNT))
        {
            _suppressFilterEvents = true;
            try { SearchPmnt = item.PMNT; }
            finally { _suppressFilterEvents = false; }
            ApplyFilter();
        }
    }

    private int _isExportingContainmentCsv;

    private void ExecuteAddPmntToFilter()
    {
        var item = GridActions.LastRightClickedItem ?? SelectedResultItem;
        if (item is null || string.IsNullOrWhiteSpace(item.PMNT))
            return;

        string candidate = item.PMNT.Trim();
        string[] existing = UnitFilterService.ParsePmntTokens(SearchPmnt);
        foreach (string token in existing)
        {
            if (string.Equals(token, candidate, StringComparison.OrdinalIgnoreCase))
                return;
        }

        string updated = existing.Length == 0
            ? candidate
            : string.Join(", ", [.. existing, candidate]);

        _suppressFilterEvents = true;
        try { SearchPmnt = updated; }
        finally { _suppressFilterEvents = false; }
        ApplyFilter();
    }

    internal async Task<bool> CopyFilteredPanelsAsync()
    {
        if (_disposed)
            return false;

        UnitRecord[] shownSnapshot = await RunOnUiThreadAsync(
            () => DisplayState.ShownUnits.ToArray(),
            CancellationToken.None).ConfigureAwait(true);

        string clipText = ExportService.BuildContainmentPanelsClipboardText(shownSnapshot, out int uniqueCount);
        if (uniqueCount == 0 || string.IsNullOrEmpty(clipText))
        {
            await RunOnUiThreadAsync(
                () => SetStatusLoc("Status_LotNoPanels", "#F59E0B"),
                CancellationToken.None).ConfigureAwait(true);
            return false;
        }

        bool copied = await WriteClipboardAsync(clipText).ConfigureAwait(true);
        if (copied && Volatile.Read(ref _disposeState) == 0)
        {
            await RunOnUiThreadSafeAsync(
                () => SetStatusLoc("Status_CopiedUniquePanelsFormat", "#10B981", uniqueCount)).ConfigureAwait(false);
        }

        return copied;
    }

    internal async Task<bool> ExportContainmentCsvAsync(string? targetFilePath = null)
    {
        if (_disposed || Interlocked.CompareExchange(ref _isExportingContainmentCsv, 1, 0) != 0)
            return false;

        try
        {
            RaiseExportContainmentCanExecuteChanged();

            UnitRecord[] shownSnapshot = await RunOnUiThreadAsync(
                () => DisplayState.ShownUnits.ToArray(),
                CancellationToken.None).ConfigureAwait(true);

            _ = ExportService.BuildContainmentPanelsClipboardText(shownSnapshot, out int uniqueCount);
            if (uniqueCount == 0)
            {
                await RunOnUiThreadAsync(
                    () => SetStatusLoc("Status_LotNoPanels", "#F59E0B"),
                    CancellationToken.None).ConfigureAwait(true);
                return false;
            }

            string? chosenPath = targetFilePath;
            if (string.IsNullOrWhiteSpace(chosenPath))
            {
                DateTime now = _timeProvider.GetLocalNow().DateTime;
                chosenPath = await RunOnUiThreadAsync(
                    () => _dialogService.ShowSaveFileDialog(
                        _localization.Get("Lot_DialogTitle"),
                        _localization.Get("Lot_DialogFilter"),
                        ".csv",
                        $"PMNT_Lot_Containment_{now:yyyyMMdd_HHmm}"),
                    CancellationToken.None).ConfigureAwait(true);

                if (string.IsNullOrWhiteSpace(chosenPath))
                    return false;
            }

            CancellationToken shutdownToken = TryCaptureShutdownToken();
            await Task.Run(
                () => _exportService.ExportContainmentPanelsCsvAsync(shownSnapshot, chosenPath, shutdownToken),
                shutdownToken).ConfigureAwait(true);

            await RunOnUiThreadSafeAsync(
                () => SetStatusLoc(
                    "Status_LotCsvSavedFormat",
                    "#10B981",
                    uniqueCount,
                    Path.GetFileName(chosenPath))).ConfigureAwait(false);

            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            _errorLogger.LogException(ex, "MainViewModel.ExportContainmentCsvAsync");
            await RunOnUiThreadSafeAsync(
                () => SetStatusLoc("Status_ReportErrorFormat", "#EF4444", ex.Message)).ConfigureAwait(false);
            return false;
        }
        finally
        {
            Interlocked.Exchange(ref _isExportingContainmentCsv, 0);
            RaiseExportContainmentCanExecuteChanged();
        }
    }

    private void RaiseExportContainmentCanExecuteChanged()
    {
        if (ExportContainmentCsvCommand is AsyncRelayCommand cmd)
        {
            Dispatcher? dispatcher = UiDispatcherOverride ?? Application.Current?.Dispatcher;
            if (dispatcher is null || dispatcher.CheckAccess())
            {
                cmd.RaiseCanExecuteChanged();
            }
            else
            {
                _ = dispatcher.BeginInvoke(cmd.RaiseCanExecuteChanged);
            }
        }
    }

    private void ExecuteFilterCurrentPanel()
    {
        var item = GridActions.LastRightClickedItem ?? SelectedResultItem;
        if (item is not null && !string.IsNullOrEmpty(item.PanelName))
        {
            _suppressFilterEvents = true;
            try { SearchPanel = item.PanelName; }
            finally { _suppressFilterEvents = false; }
            ApplyFilter();
        }
    }

    public Task OpenPanelImagesAsync(CameraTargetSide targetSide = CameraTargetSide.Both) =>
        OpenPanelImagesForRowAsync(GridActions.LastRightClickedItem ?? SelectedResultItem, targetSide);

    private Task OpenPrimaryOrFallbackImagesAsync()
    {
        DisplayRowViewModel? item = GridActions.LastRightClickedItem ?? SelectedResultItem;
        if (item is null)
            return Task.CompletedTask;

        bool hasConfiguredImages = !string.IsNullOrWhiteSpace(item.Source)
            && _settings.MachinesByName.TryGetValue(item.Source, out var mCfg)
            && mCfg.Images is { Count: > 0 };

        return OpenPanelImagesForRowAsync(item, hasConfiguredImages ? CameraTargetSide.Left : CameraTargetSide.Both);
    }

    private void RefreshTrustedRoots()
    {
        var trustedRoots = CollectTrustedRoots(_settings.Machines, MachineRows);
        var dictionaryTrustedRoots = BuildDictionaryTrustedRoots(_settings.Machines, MachineRows, trustedRoots);
        _aoiDefectDictionary.UpdateTrustedRoots(dictionaryTrustedRoots);
        _backgroundMonitor.UpdateTrustedLogRoots(trustedRoots);
    }

    internal static List<string> CollectTrustedRoots(
        IReadOnlyList<MachineConfig> settingsMachines,
        IEnumerable<MachineRowViewModel>? machineRows = null)
    {
        var roots = new List<string>(settingsMachines.Count * 7);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddCandidate(string? path, bool includeParentDirectory = false)
        {
            if (string.IsNullOrWhiteSpace(path))
                return;

            string trimmed = path.Trim();
            if (seen.Add(trimmed))
                roots.Add(trimmed);

            if (!includeParentDirectory)
                return;

            try
            {
                string? parentDir = Path.GetDirectoryName(trimmed);
                if (!string.IsNullOrWhiteSpace(parentDir))
                {
                    string trimmedParent = parentDir.Trim();
                    if (seen.Add(trimmedParent))
                        roots.Add(trimmedParent);
                }
            }
            catch (ArgumentException)
            {
            }
            catch (PathTooLongException)
            {
            }
        }

        foreach (var m in settingsMachines)
        {
            if (m is null)
                continue;

            AddCandidate(m.LogPath, includeParentDirectory: true);
            AddCandidate(m.MesLogPath, includeParentDirectory: true);
            AddCandidate(m.UnloadLogPath, includeParentDirectory: true);
            if (m.Images is not null)
            {
                foreach (var img in m.Images)
                {
                    AddCandidate(img?.Root);
                }
            }
        }

        if (machineRows is not null)
        {
            foreach (var row in machineRows)
            {
                if (row is null)
                    continue;

                AddCandidate(row.LogPath, includeParentDirectory: true);
                AddCandidate(row.MesLogPath, includeParentDirectory: true);
                AddCandidate(row.UnloadLogPath, includeParentDirectory: true);
            }
        }

        return roots;
    }

    private static IReadOnlyList<string> BuildDictionaryTrustedRoots(
        IReadOnlyList<MachineConfig> machines,
        IEnumerable<MachineRowViewModel>? machineRows,
        IReadOnlyList<string> baseRoots)
    {
        var roots = new List<string>(baseRoots.Count + machines.Count * 2 + 4);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string r in baseRoots)
        {
            string trimmed = r.Trim();
            if (!string.IsNullOrEmpty(trimmed) && seen.Add(trimmed))
                roots.Add(trimmed);
        }

        foreach (var machine in machines)
        {
            if (machine is null)
                continue;

            AddGoArmsRootCandidates(machine.LogPath, roots, seen);
            AddGoArmsRootCandidates(machine.UnloadLogPath, roots, seen);
        }

        if (machineRows is not null)
        {
            foreach (var row in machineRows)
            {
                if (row is null)
                    continue;

                AddGoArmsRootCandidates(row.LogPath, roots, seen);
                AddGoArmsRootCandidates(row.UnloadLogPath, roots, seen);
            }
        }

        return roots;
    }

    private static void AddGoArmsRootCandidates(string? logPath, List<string> roots, HashSet<string> seen)
    {
        if (string.IsNullOrWhiteSpace(logPath))
            return;

        string? logsDir = Path.GetDirectoryName(logPath.Trim());
        string? goArmsRoot = !string.IsNullOrWhiteSpace(logsDir) ? Path.GetDirectoryName(logsDir) : null;
        if (string.IsNullOrWhiteSpace(goArmsRoot))
            return;

        if (seen.Add(goArmsRoot))
            roots.Add(goArmsRoot);

        string generalCfg = Path.Combine(goArmsRoot, "GeneralCfg");
        if (seen.Add(generalCfg))
            roots.Add(generalCfg);
    }

    private static IReadOnlyList<string>? BuildMachineImageAllowedRoots(
        MachineConfig? machine,
        MachineRowViewModel? machineRow,
        IReadOnlyList<MachineConfig> allMachines,
        IReadOnlyList<MachineRowViewModel> allMachineRows)
    {
        var roots = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void CollectLogDirs(string? logPath, string? unloadLogPath)
        {
            if (!string.IsNullOrWhiteSpace(logPath))
            {
                string? logDir = Path.GetDirectoryName(logPath.Trim());
                if (!string.IsNullOrWhiteSpace(logDir) && seen.Add(logDir))
                    roots.Add(logDir);
            }

            if (!string.IsNullOrWhiteSpace(unloadLogPath))
            {
                string? unloadDir = Path.GetDirectoryName(unloadLogPath.Trim());
                if (!string.IsNullOrWhiteSpace(unloadDir) && seen.Add(unloadDir))
                    roots.Add(unloadDir);
            }
        }

        void CollectFromMachine(MachineConfig cfg)
        {
            if (cfg.Images is not null)
            {
                foreach (var img in cfg.Images)
                {
                    if (img is not null && !string.IsNullOrWhiteSpace(img.Root))
                    {
                        string trimmed = img.Root.Trim();
                        if (seen.Add(trimmed))
                            roots.Add(trimmed);
                    }
                }
            }

            CollectLogDirs(cfg.LogPath, cfg.UnloadLogPath);
        }

        void CollectFromRow(MachineRowViewModel row) =>
            CollectLogDirs(row.LogPath, row.UnloadLogPath);

        if (machine is not null || machineRow is not null)
        {
            if (machine is not null)
                CollectFromMachine(machine);
            if (machineRow is not null)
                CollectFromRow(machineRow);
        }
        else
        {
            if (allMachines is not null)
            {
                foreach (var m in allMachines)
                {
                    if (m is not null)
                        CollectFromMachine(m);
                }
            }

            if (allMachineRows is not null)
            {
                foreach (var r in allMachineRows)
                {
                    if (r is not null)
                        CollectFromRow(r);
                }
            }
        }

        return roots.Count > 0 ? roots : null;
    }

    internal static string ResolveCameraSideLabel(IReadOnlyList<CameraImageConfig>? images, int sideIndex)
    {
        if (images is not null && (uint)sideIndex < (uint)images.Count)
        {
            string? code = images[sideIndex]?.Code?.Trim();
            if (!string.IsNullOrEmpty(code))
                return code;
        }

        return sideIndex == 0 ? "Cam 1" : $"Cam {sideIndex + 1}";
    }

    public async Task OpenPanelImagesForRowAsync(
        DisplayRowViewModel? item,
        CameraTargetSide targetSide = CameraTargetSide.Both,
        Action<string, DialogMessageSeverity>? statusReporter = null,
        CancellationToken cancellationToken = default)
    {
        if (item is null || _disposed || cancellationToken.IsCancellationRequested) return;

        CancellationToken shutdownToken = TryCaptureShutdownToken();
        if (_disposed || shutdownToken.IsCancellationRequested)
            return;

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken, cancellationToken);
        CancellationToken linkedCt = linkedCts.Token;

        void ReportStatus(string key, DialogMessageSeverity severity, params object?[] args)
        {
            string msg = args.Length > 0 ? _localization.Format(key, args) : _localization.Get(key);
            statusReporter?.Invoke(msg, severity);
            if (!cancellationToken.IsCancellationRequested && !_disposed)
            {
                string color = severity switch
                {
                    DialogMessageSeverity.Error => "#EF4444",
                    DialogMessageSeverity.Warning => "#F59E0B",
                    _ when string.Equals(key, "Status_SearchingImagesFormat", StringComparison.Ordinal) => "#F59E0B",
                    _ => "#38BDF8"
                };
                SetStatusLoc(key, color, args);
            }
        }

        string panel = item.PanelName;
        if (string.IsNullOrWhiteSpace(panel))
        {
            ReportStatus("Status_NoPanelForImages", DialogMessageSeverity.Error);
            return;
        }

        string source = item.Source;
        string? cameraLogPath = item.CameraLogPath;

        MachineConfig? machineConfig = null;
        MachineRowViewModel? machineRow = null;
        if (!string.IsNullOrWhiteSpace(source))
        {
            _settings.MachinesByName.TryGetValue(source, out machineConfig);
            machineRow = MachineRows.FirstOrDefault(r => string.Equals(r.Name, source, StringComparison.OrdinalIgnoreCase));
        }

        IReadOnlyList<CameraImageConfig> images = machineConfig?.Images ?? [];
        IReadOnlyList<string>? allowedRoots = BuildMachineImageAllowedRoots(machineConfig, machineRow, _settings.Machines, MachineRows);

        var targets = new List<PanelImageSearchTarget>(images.Count);
        if (targetSide == CameraTargetSide.Left)
        {
            if (images.Count >= 1)
                targets.Add(new PanelImageSearchTarget(images[0].Root, images[0].Code, images[0].Code));
        }
        else if (targetSide == CameraTargetSide.Right)
        {
            if (images.Count >= 2)
                targets.Add(new PanelImageSearchTarget(images[1].Root, images[1].Code, images[1].Code));
        }
        else
        {
            string station = item.AoiWorkStation?.Trim() ?? string.Empty;
            var orderedImages = !string.IsNullOrWhiteSpace(station)
                ? images.OrderByDescending(c =>
                      !string.IsNullOrWhiteSpace(c.Code) &&
                      station.StartsWith(c.Code, StringComparison.OrdinalIgnoreCase))
                  .ToList()
                : images;

            foreach (var img in orderedImages)
            {
                targets.Add(new PanelImageSearchTarget(img.Root, img.Code, img.Code));
            }
        }

        bool canUseCameraLogShortcut = CanUseCameraLogShortcut(cameraLogPath, targetSide, targets, images);
        string statusSource = source;
        if (targetSide is CameraTargetSide.Left or CameraTargetSide.Right)
        {
            int sideIdx = targetSide == CameraTargetSide.Left ? 0 : 1;
            string sideLabel = ResolveCameraSideLabel(images, sideIdx);
            statusSource = string.IsNullOrWhiteSpace(source) ? sideLabel : $"{source} - {sideLabel}";
        }

        // 1. Prioritize direct UnLoad_1.log camera folder path when it matches the requested targetSide
        if (canUseCameraLogShortcut)
        {
            ReportStatus("Status_SearchingImagesFormat", DialogMessageSeverity.Information, panel, statusSource);
            string? resolvedDirect;
            try
            {
                resolvedDirect = await _cameraImageService.FindPanelImageFolderAsync(
                    rootPath: string.Empty,
                    panelName: panel,
                    sideCode: string.Empty,
                    timestamp: item.Timestamp,
                    preferredFolderPath: cameraLogPath,
                    allowedRoots: allowedRoots,
                    cancellationToken: linkedCt);
            }
            catch (OperationCanceledException) when (_disposed || linkedCt.IsCancellationRequested)
            {
                return;
            }

            if (_disposed || linkedCt.IsCancellationRequested)
                return;

            if (!string.IsNullOrWhiteSpace(resolvedDirect))
            {
                try
                {
                    if (IsAllowedImageDirectory(resolvedDirect, targetRoot: null, allowedRoots))
                    {
                        string fullDirectPath = Path.GetFullPath(resolvedDirect.Trim());
                        if (await VerifyImageDirectoryExistsAsync(fullDirectPath, linkedCt))
                        {
                            if (_disposed)
                                return;

                            linkedCt.ThrowIfCancellationRequested();
                            LaunchExplorerFolderCore(fullDirectPath);
                            ReportStatus("Status_OpenedImagesFormat", DialogMessageSeverity.Information, panel, statusSource, 1);
                            return;
                        }
                    }
                    else
                    {
                        _errorLogger.LogDiagnostic(
                            $"Blocked untrusted direct UnLoad image directory open request: '{resolvedDirect}'.");
                    }
                }
                catch (OperationCanceledException) when (_disposed || linkedCt.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _errorLogger.LogException(ex, "OpenPanelImagesForRowAsync.DirectUnload");
                }
            }
        }

        if (_disposed || linkedCt.IsCancellationRequested)
            return;

        if (targets.Count == 0)
        {
            if (canUseCameraLogShortcut)
            {
                ReportStatus("Status_ImageFolderNotFoundFormat", DialogMessageSeverity.Warning, panel, statusSource);
            }
            else
            {
                ReportStatus("Status_ImagesNotConfiguredFormat", DialogMessageSeverity.Warning, source);
            }
            return;
        }

        ReportStatus("Status_SearchingImagesFormat", DialogMessageSeverity.Information, panel, statusSource);

        IReadOnlyList<PanelImageSearchResult> searchResults;
        try
        {
            searchResults = await _backgroundMonitor.FindPanelImagesAsync(
                targets,
                panel,
                item.Timestamp,
                _tuning.ImageSearchTimeoutSec,
                cancellationToken: linkedCt,
                cameraLogPath: canUseCameraLogShortcut ? cameraLogPath : null);
        }
        catch (OperationCanceledException) when (_disposed || linkedCt.IsCancellationRequested)
        {
            return;
        }

        if (_disposed || linkedCt.IsCancellationRequested)
            return;

        int openedCount = 0;
        var openedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var offlineList = new List<string>();
        string? errText = null;

        // Prefer exact panel matches (!IsFallback) before date-level fallback folders
        var orderedResults = searchResults
            .OrderBy(r => r.IsFallback ? 1 : 0)
            .ToList();

        foreach (var r in orderedResults)
        {
            if (_disposed || linkedCt.IsCancellationRequested)
                return;

            if (r.Offline)
            {
                offlineList.Add($"{r.Side} ({r.Root})");
                continue;
            }
            if (!string.IsNullOrEmpty(r.Error) && string.IsNullOrEmpty(errText))
            {
                errText = r.Error;
            }
            if (!string.IsNullOrWhiteSpace(r.DirectoryPath))
            {
                try
                {
                    if (!IsAllowedImageDirectory(r.DirectoryPath, r.Root, allowedRoots))
                    {
                        _errorLogger.LogDiagnostic(
                            $"Blocked untrusted panel image directory open request: '{r.DirectoryPath}' (root: '{r.Root}').");
                        errText = $"Blocked untrusted path: {r.DirectoryPath}";
                        continue;
                    }

                    string fullDirPath = Path.GetFullPath(r.DirectoryPath.Trim());
                    if (!openedDirs.Add(fullDirPath))
                        continue;

                    if (!await VerifyImageDirectoryExistsAsync(fullDirPath, linkedCt))
                        continue;

                    if (_disposed)
                        return;

                    linkedCt.ThrowIfCancellationRequested();
                    LaunchExplorerFolderCore(fullDirPath);
                    openedCount++;
                    if (!r.IsFallback)
                    {
                        break;
                    }
                }
                catch (OperationCanceledException) when (_disposed || linkedCt.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    errText = ex.Message;
                }
            }
        }

        if (_disposed || linkedCt.IsCancellationRequested)
            return;

        if (openedCount > 0)
        {
            ReportStatus("Status_OpenedImagesFormat", DialogMessageSeverity.Information, panel, statusSource, openedCount);
        }
        else if (offlineList.Count > 0)
        {
            ReportStatus("Status_ImageHostOfflineFormat", DialogMessageSeverity.Error, string.Join(", ", offlineList));
        }
        else if (!string.IsNullOrEmpty(errText))
        {
            ReportStatus("Status_ImageSearchErrorFormat", DialogMessageSeverity.Error, errText);
        }
        else
        {
            ReportStatus("Status_ImageFolderNotFoundFormat", DialogMessageSeverity.Warning, panel, statusSource);
        }
    }

    private static bool CanUseCameraLogShortcut(
        string? cameraLogPath,
        CameraTargetSide targetSide,
        IReadOnlyList<PanelImageSearchTarget> targets,
        IReadOnlyList<CameraImageConfig> allImages)
    {
        if (string.IsNullOrWhiteSpace(cameraLogPath))
            return false;

        if (targetSide == CameraTargetSide.Both)
            return true;

        string trimmedPath = cameraLogPath.Trim();
        if (!targets.Any(t => SecurityPathValidator.IsPathWithinOrEqualRoot(t.Path, trimmedPath)))
            return false;

        ReadOnlySpan<char> leaf = Path.GetFileName(trimmedPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).AsSpan());
        if (leaf.IsEmpty)
            return true;

        foreach (PanelImageSearchTarget target in targets)
        {
            if (!string.IsNullOrWhiteSpace(target.Code) &&
                CameraImageService.ContainsTokenWithBoundaries(leaf, target.Code))
            {
                return true;
            }
        }

        foreach (CameraImageConfig img in allImages)
        {
            if (img is null || string.IsNullOrWhiteSpace(img.Code))
                continue;

            bool isTargetCode = targets.Any(t => string.Equals(t.Code, img.Code, StringComparison.OrdinalIgnoreCase));
            if (!isTargetCode && CameraImageService.ContainsTokenWithBoundaries(leaf, img.Code))
                return false;
        }

        return true;
    }

    internal static bool IsAllowedImageDirectory(
        string? directoryPath,
        string? targetRoot,
        IReadOnlyList<string>? allowedRoots)
    {
        if (string.IsNullOrWhiteSpace(directoryPath) || allowedRoots is not { Count: > 0 })
            return false;

        string trimmedPath = directoryPath.Trim();
        if (SecurityPathValidator.ContainsRelativeTraversalSegment(trimmedPath) ||
            !SecurityPathValidator.IsTrustedFactoryPath(trimmedPath, allowedRoots))
        {
            return false;
        }

        bool containedInAllowedRoots = false;
        foreach (string root in allowedRoots)
        {
            if (SecurityPathValidator.IsPathWithinOrEqualRoot(root, trimmedPath))
            {
                containedInAllowedRoots = true;
                break;
            }
        }

        if (!containedInAllowedRoots)
            return false;

        if (!string.IsNullOrWhiteSpace(targetRoot) &&
            (!SecurityPathValidator.IsTrustedFactoryPath(targetRoot, allowedRoots) ||
             !SecurityPathValidator.IsPathWithinOrEqualRoot(targetRoot, trimmedPath)))
        {
            return false;
        }

        return true;
    }

    internal static ProcessStartInfo BuildExplorerFolderStartInfo(string fullDirectoryPath)
    {
        if (string.IsNullOrWhiteSpace(fullDirectoryPath))
            throw new ArgumentException("Directory path cannot be null or whitespace.", nameof(fullDirectoryPath));

        string trimmed = fullDirectoryPath.Trim();
        if (SecurityPathValidator.HasUnsafePathChars(trimmed) ||
            SecurityPathValidator.IsDeviceNamespacePrefix(trimmed) ||
            SecurityPathValidator.ContainsRelativeTraversalSegment(trimmed) ||
            !Path.IsPathFullyQualified(trimmed))
        {
            throw new ArgumentException($"Unsafe or non-qualified directory path: '{fullDirectoryPath}'.", nameof(fullDirectoryPath));
        }

        if (SecurityPathValidator.IsUncLikePath(trimmed))
        {
            string host = SecurityPathValidator.ExtractUncServerName(trimmed);
            if (!SecurityPathValidator.HasUncShareSegment(trimmed) ||
                !SecurityPathValidator.IsValidUncHostSyntax(host))
            {
                throw new ArgumentException($"Invalid UNC directory path: '{fullDirectoryPath}'.", nameof(fullDirectoryPath));
            }
        }

        string normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed));
        if (SecurityPathValidator.HasUnsafePathChars(normalized))
            throw new ArgumentException("Normalized directory path contains unsafe characters.", nameof(fullDirectoryPath));

        // In Win32 CommandLineToArgvW, a trailing backslash before closing '"' escapes the quote ("C:\" -> C:").
        // Doubling a drive root's trailing backslash ("C:\\") preserves literal C:\ cleanly without escaping '"'.
        string quotedArgument = normalized.EndsWith('\\')
            ? $"\"{normalized}\\\""
            : $"\"{normalized}\"";

        string explorerExe = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "explorer.exe");

        return new ProcessStartInfo(explorerExe)
        {
            Arguments = quotedArgument,
            UseShellExecute = false,
            CreateNoWindow = true
        };
    }

    private async Task<bool> VerifyImageDirectoryExistsAsync(string fullDirectoryPath, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(fullDirectoryPath))
            return false;

        bool isUnc = SecurityPathValidator.IsUncLikePath(fullDirectoryPath);
        if (isUnc && _cameraImageService.IsHostCircuitOpen(fullDirectoryPath))
            return false;

        int timeoutMs = Math.Max(1500, _tuning.ImageHostTimeoutMs);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeoutMs);

        Task<bool> existsTask = Task.Run(() => Directory.Exists(fullDirectoryPath), CancellationToken.None);
        try
        {
            return await existsTask.WaitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (!existsTask.IsCompleted)
            {
                _ = existsTask.ContinueWith(
                    static t => _ = t.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
            if (isUnc)
            {
                _cameraImageService.MarkHostUnreachable(fullDirectoryPath);
            }
            return false;
        }
    }

    private void LaunchExplorerFolderCore(string fullDirectoryPath)
    {
        if (LaunchExplorerFolderOverride is { } handler)
        {
            handler(fullDirectoryPath);
            return;
        }

        LaunchExplorerFolder(fullDirectoryPath);
    }

    private static void LaunchExplorerFolder(string fullDirectoryPath)
    {
        var psi = BuildExplorerFolderStartInfo(fullDirectoryPath);
        using var process = Process.Start(psi);
    }

    public IReadOnlyList<string> GetMachineMesLogCandidates(string source)
    {
        var candidates = new List<string>();
        var mRow = MachineRows.FirstOrDefault(r => string.Equals(r.Name, source, StringComparison.OrdinalIgnoreCase));

        void AddIfUnique(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate)) return;
            string trimmed = candidate.Trim();
            if (!candidates.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
            {
                candidates.Add(trimmed);
            }
        }

        if (mRow is not null)
        {
            AddIfUnique(mRow.MesLogPath);
            if (!string.IsNullOrWhiteSpace(mRow.LogPath))
            {
                string? otpDir = Path.GetDirectoryName(mRow.LogPath.Trim());
                if (!string.IsNullOrWhiteSpace(otpDir))
                {
                    AddIfUnique(Path.Combine(otpDir, "MES_1.log"));
                }
            }
        }

        if (_settings.MachinesByName.TryGetValue(source, out var cfg))
        {
            AddIfUnique(cfg.MesLogPath);
            if (!string.IsNullOrWhiteSpace(cfg.LogPath))
            {
                string? otpDir = Path.GetDirectoryName(cfg.LogPath.Trim());
                if (!string.IsNullOrWhiteSpace(otpDir))
                {
                    AddIfUnique(Path.Combine(otpDir, "MES_1.log"));
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(AppRootDir))
        {
            AddIfUnique(Path.Combine(AppRootDir, "logs", "MES_1.log"));
        }

        return candidates;
    }

    private IReadOnlyList<MesPanelDetailRecord> ResolveMesRecordsForChartScope(IReadOnlyList<UnitRecord> scopeUnits) =>
        _disposed ? [] : _spcMesCache.ResolveForChartScope(scopeUnits);

    private bool IsErrorTrendChartActive() =>
        IsErrorTrendChartOpen || SelectedTabIndex == 1;

    private bool IsSpcHistogramViewActive() =>
        Chart.DisplayMode == ChartDisplayMode.SpcHistogram && IsErrorTrendChartActive();

    internal bool IsSpcMesCacheStale() => _spcMesCache.IsCacheStale();

    internal bool HasCachedSpcMesRecords => _spcMesCache.HasCachedRecords;

    internal void InvalidateSpcMesCache(bool clearRecords) => _spcMesCache.Invalidate(clearRecords);

    internal void TriggerSpcMesLoadIfNeeded(IReadOnlyList<UnitRecord>? scopeUnits = null)
    {
        if (!_disposed)
        {
            _spcMesCache.TriggerLoadIfNeeded(scopeUnits);
        }
    }

    internal Task WaitForActiveSpcMesLoadAsync() => _spcMesCache.WaitForActiveLoadAsync();

    internal Task RefreshSpcMesRecordsAsync(IReadOnlyList<UnitRecord>? scopeUnits = null, bool forceRefresh = false) =>
        _disposed ? Task.CompletedTask : _spcMesCache.RefreshAsync(scopeUnits, forceRefresh);

    private void CancelActiveSpcMesLoad() => _spcMesCache.CancelActiveLoad();

    private void ReleaseCachedSpcMesRecords() => _spcMesCache.ReleaseCachedRecords();

    private void OnSpcLoadingStateChanged(bool isLoading)
    {
        _ = isLoading;
        if (_disposed)
            return;

        var dispatcher = ResolveUiDispatcher();
        if (dispatcher is null)
        {
            if (!_disposed)
            {
                Chart.IsSpcLoading = _spcMesCache.IsLoading;
            }
            return;
        }

        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            return;

        if (dispatcher.CheckAccess())
        {
            if (!_disposed)
            {
                Chart.IsSpcLoading = _spcMesCache.IsLoading;
            }
            return;
        }

        try
        {
            _ = dispatcher.BeginInvoke(DispatcherPriority.DataBind, new Action(() =>
            {
                if (_disposed || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
                    return;

                Chart.IsSpcLoading = _spcMesCache.IsLoading;
            }));
        }
        catch (OperationCanceledException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    internal void ReportUnexpectedUiError(Exception ex, string context) =>
        _errorLogger.LogException(ex, context);

    public async Task ShowMesDetailsForItemAsync(DisplayRowViewModel? item)
    {
        if (item is null || Interlocked.CompareExchange(ref _isOpeningMesDetail, 1, 0) != 0) return;

        CancellationToken shutdownToken = default;
        try
        {
            shutdownToken = TryCaptureShutdownToken();
            (ShowMesDetailCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
            if (_disposed || shutdownToken.IsCancellationRequested)
                return;

            string panelName = item.PanelName;
            if (string.IsNullOrWhiteSpace(panelName) || string.Equals(panelName, "N/A", StringComparison.OrdinalIgnoreCase))
            {
                SetStatusLoc("Status_NoValidPanelForMes", "#F59E0B");
                ShowNotificationIfInteractive(
                    _localization.Get("Dlg_NoValidPanelForMesMsg"),
                    _localization.Get("Dlg_NotificationTitle"),
                    DialogMessageSeverity.Warning);
                return;
            }

            string source = item.Source;
            var candidates = GetMachineMesLogCandidates(source);
            var cachedOrHistoryDetails = await LoadTier1AndTier2MesDetailsAsync(source, panelName, shutdownToken);
            if (_disposed || shutdownToken.IsCancellationRequested)
                return;

            if (cachedOrHistoryDetails.Count > 0 || item.HasAoiOrUnloadData)
            {
                string fastMesPath = cachedOrHistoryDetails.Count > 0 && !string.IsNullOrWhiteSpace(cachedOrHistoryDetails[0].SourceFile)
                    ? cachedOrHistoryDetails[0].SourceFile
                    : (candidates.Count > 0 ? candidates[0] : string.Empty);
                if (cachedOrHistoryDetails.Count > 0)
                {
                    SetStatusLoc("Status_LoadedMesDetailsFormat", "#38BDF8", panelName, cachedOrHistoryDetails.Count);
                }
                else
                {
                    SetStatusLoc("Status_LookingUpMesFormat", "#F59E0B", panelName, source);
                }
                OpenMesDetailDialogForItem(item, cachedOrHistoryDetails, fastMesPath);
                return;
            }

            if (candidates.Count == 0)
            {
                SetStatusLoc("Status_MesNotConfiguredFormat", "#F59E0B", source);
                ShowNotificationIfInteractive(
                    _localization.Format("Dlg_MesNotConfiguredMsgFormat", source),
                    _localization.Get("Dlg_MesNotFoundTitle"),
                    DialogMessageSeverity.Warning);
                return;
            }

            using var busyScope = EnterBusyScope();
            SetStatusLoc("Status_LookingUpMesFormat", "#F59E0B", panelName, source);

            var res = await _backgroundMonitor.FindMesDetailsAsync(
                candidates,
                panelName,
                _tuning.ImageSearchTimeoutSec,
                cancellationToken: shutdownToken,
                machine: source);

            if (_disposed || shutdownToken.IsCancellationRequested)
                return;

            if (!string.IsNullOrEmpty(res.Error))
            {
                SetStatusLoc("Status_MesReadErrorFormat", "#EF4444", res.Error);
                ShowNotificationIfInteractive(
                    _localization.Format("Dlg_MesReadErrorMsgFormat", res.Error),
                    _localization.Get("Dlg_ErrorTitle"),
                    DialogMessageSeverity.Error);
                return;
            }

            if (!res.FoundFile)
            {
                SetStatusLoc("Status_MesNotFoundOrLostFormat", "#EF4444", source);
                ShowNotificationIfInteractive(
                    _localization.Format("Dlg_MesNotFoundMsgFormat", source, res.MesPath),
                    _localization.Get("Dlg_MesNotFoundTitle"),
                    DialogMessageSeverity.Warning);
                return;
            }

            if (res.Details.Count == 0)
            {
                SetStatusLoc("Status_NoMesDataFormat", "#F59E0B", panelName);
                ShowNotificationIfInteractive(
                    _localization.Format("Dlg_NoMesBodyMsgFormat", panelName, res.MesPath),
                    _localization.Get("Dlg_NoMesDataTitle"),
                    DialogMessageSeverity.Information);
                return;
            }

            SetStatusLoc("Status_LoadedMesDetailsFormat", "#38BDF8", panelName, res.Details.Count);
            OpenMesDetailDialogForItem(item, res.Details, res.MesPath);
        }
        catch (OperationCanceledException) when (_disposed || shutdownToken.IsCancellationRequested)
        {
        }
        finally
        {
            Volatile.Write(ref _isOpeningMesDetail, 0);
            try
            {
                (ShowMesDetailCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
            }
            catch (Exception ex)
            {
                _errorLogger.LogException(ex, "MainViewModel.ShowMesDetail.RaiseCanExecuteChanged");
            }

            if (Interlocked.Exchange(ref _heatmapSyncDeferredByModal, 0) != 0)
            {
                RequestThrottledShiftHeatmapSync();
            }
        }
    }

    private void OpenShiftHeatmap()
    {
        if (_disposed) return;

        var ngItems = BuildAllScopeNgItems();
        if (_activeShiftHeatmapVm is { IsDisposed: false } existing)
        {
            existing.UiDispatcherOverride = UiDispatcherOverride;
            _lastSyncedHeatmapMutationVersion = _heatmapRelevantMutationVersion;
            _lastHeatmapObservedScopeSig = DisplayState.ScopeSig;
            Interlocked.Exchange(ref _heatmapSyncDeferredByModal, 0);
            existing.UpdateScopeItems(ngItems);
            _dialogService.ShowShiftHeatmapWindow(existing);
            return;
        }

        var vm = new ShiftHeatmapViewModel(
            ngItems,
            _aoiDefectDictionary,
            _localization,
            InspectPanelFromHeatmapAsync,
            UiDispatcherOverride);
        vm.Disposed += OnShiftHeatmapDisposed;
        _activeShiftHeatmapVm = vm;
        _lastSyncedHeatmapMutationVersion = _heatmapRelevantMutationVersion;
        _lastHeatmapObservedScopeSig = DisplayState.ScopeSig;
        Interlocked.Exchange(ref _heatmapSyncDeferredByModal, 0);
        _dialogService.ShowShiftHeatmapWindow(vm);
    }

    private void OpenSystemHealth()
    {
        if (_disposed) return;

        if (_activeSystemHealthVm is { IsDisposed: false } existing)
        {
            existing.UiDispatcherOverride = UiDispatcherOverride;
            _ = existing.RefreshAsync();
            _dialogService.ShowSystemHealthWindow(existing);
            return;
        }

        var vm = new SystemHealthViewModel(
            CaptureSystemHealthSnapshotSafe,
            _errorLogger.LogDirectory,
            _localization,
            UiDispatcherOverride,
            _tuning);
        vm.Disposed += OnSystemHealthDisposed;
        _activeSystemHealthVm = vm;
        _ = vm.RefreshAsync();
        _dialogService.ShowSystemHealthWindow(vm);
    }

    private void OnSystemHealthDisposed(object? sender, EventArgs e)
    {
        if (sender is SystemHealthViewModel vm)
        {
            vm.Disposed -= OnSystemHealthDisposed;
            if (ReferenceEquals(_activeSystemHealthVm, vm))
            {
                _activeSystemHealthVm = null;
            }
        }
    }

    private SystemHealthSnapshot CaptureSystemHealthSnapshotSafe()
    {
        (int ramUnits, int ramEvicted, IReadOnlyList<MachineIoStreamDescriptor> streams) = RunOnUiThreadAsync(
            () =>
            {
                var list = new List<MachineIoStreamDescriptor>(MachineRows.Count * 2);
                foreach (MachineRowViewModel row in MachineRows)
                {
                    if (!row.Enabled || string.IsNullOrWhiteSpace(row.LogPath))
                        continue;

                    list.Add(new MachineIoStreamDescriptor(row.Name, "OTP", row.LogPath));
                    if (!string.IsNullOrWhiteSpace(row.UnloadLogPath))
                    {
                        list.Add(new MachineIoStreamDescriptor(row.Name, "UnLoad", row.UnloadLogPath));
                    }
                }
                return (DisplayState.AllUnits.Count, DisplayState.EvictedCount, (IReadOnlyList<MachineIoStreamDescriptor>)list);
            },
            CancellationToken.None).GetAwaiter().GetResult();

        return SystemHealthSnapshotService.CaptureSnapshot(
            ramUnits,
            ramEvicted,
            streams,
            _backgroundMonitor,
            _cameraImageService,
            _historyStore,
            _historyCoordinator,
            _errorLogger,
            _timeProvider,
            slowThresholdMs: _tuning.SlowServerWarnSec * 1000);
    }

    private void OpenErrorTrendChart()
    {
        if (_disposed) return;

        SetErrorTrendChartOpen(true);
        _dialogService.ShowErrorTrendChartWindow(this);
    }

    internal void SetErrorTrendChartOpen(bool isOpen)
    {
        if (_disposed)
        {
            IsErrorTrendChartOpen = false;
            return;
        }

        bool wasOpen = IsErrorTrendChartOpen;
        IsErrorTrendChartOpen = isOpen;

        if (!isOpen)
        {
            if (SelectedTabIndex != 1)
            {
                CancelActiveSpcMesLoad();
                ReleaseCachedSpcMesRecords();
            }
            return;
        }

        if (!wasOpen)
        {
            if (IsSpcHistogramViewActive())
            {
                TriggerSpcMesLoadIfNeeded(DisplayState.ScopeUnits);
            }

            RequestChartRefresh();
            return;
        }

        if (IsSpcHistogramViewActive() && IsSpcMesCacheStale())
        {
            TriggerSpcMesLoadIfNeeded(DisplayState.ScopeUnits);
        }

        if (_chartDirty)
        {
            RequestChartRefresh();
        }
    }

    private Dispatcher? ResolveUiDispatcher() => UiDispatcherOverride ?? Application.Current?.Dispatcher;

    private void OnDisplayStateCleared(object? sender, EventArgs e)
    {
        CancelPendingFilterRebuild();
        _unitsByMachinePanel.Clear();
        _lastComputedStats = null;
        _lastShiftForecast = null;
        _lastForecastAllUnitsCount = -1;
        _lastHeatmapObservedScopeSig = null;
        MarkHeatmapRelevantMutation();
        RefreshShiftForecast();
    }

    private void MarkHeatmapRelevantMutation() => _heatmapRelevantMutationVersion++;

    private static bool IsHeatmapRelevantUnit(UnitRecord? unit) =>
        unit is not null && (unit.IsNg || GuiDisplayState.UnitHasAoiNg(unit));

    private void RequestThrottledShiftHeatmapSync()
    {
        if (_disposed || _activeShiftHeatmapVm is null || _activeShiftHeatmapVm.IsDisposed)
            return;

        if (_heatmapRelevantMutationVersion == _lastSyncedHeatmapMutationVersion)
            return;

        var dispatcher = ResolveUiDispatcher();
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            if (!dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
            {
                _ = dispatcher.BeginInvoke(RequestThrottledShiftHeatmapSync);
            }
            return;
        }

        if (dispatcher is null || !IsRealtimeActive)
        {
            _heatmapSyncTimer?.Stop();
            if (Volatile.Read(ref _isOpeningMesDetail) != 0)
            {
                Interlocked.Exchange(ref _heatmapSyncDeferredByModal, 1);
                return;
            }

            SyncActiveShiftHeatmapScope();
            return;
        }

        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            return;

        if (_heatmapSyncTimer is null)
        {
            _heatmapSyncTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(750)
            };
            _heatmapSyncTimer.Tick += OnHeatmapSyncTimerTick;
        }

        if (!_heatmapSyncTimer.IsEnabled)
        {
            _heatmapSyncTimer.Start();
        }
    }

    private void OnHeatmapSyncTimerTick(object? sender, EventArgs e)
    {
        _heatmapSyncTimer?.Stop();
        if (_disposed || _activeShiftHeatmapVm is null || _activeShiftHeatmapVm.IsDisposed)
            return;

        if (Volatile.Read(ref _isOpeningMesDetail) != 0)
        {
            Interlocked.Exchange(ref _heatmapSyncDeferredByModal, 1);
            return;
        }

        if (_heatmapRelevantMutationVersion == _lastSyncedHeatmapMutationVersion)
            return;

        SyncActiveShiftHeatmapScope();
    }

    private void SyncActiveShiftHeatmapScope()
    {
        if (_disposed || _activeShiftHeatmapVm is null || _activeShiftHeatmapVm.IsDisposed)
            return;

        _lastSyncedHeatmapMutationVersion = _heatmapRelevantMutationVersion;
        _lastHeatmapObservedScopeSig = DisplayState.ScopeSig;
        Interlocked.Exchange(ref _heatmapSyncDeferredByModal, 0);
        _activeShiftHeatmapVm.UpdateScopeItems(BuildAllScopeNgItems());
    }

    private void OnShiftHeatmapDisposed(object? sender, EventArgs e)
    {
        if (sender is ShiftHeatmapViewModel vm)
        {
            vm.Disposed -= OnShiftHeatmapDisposed;
            if (ReferenceEquals(_activeShiftHeatmapVm, vm))
            {
                _heatmapSyncTimer?.Stop();
                Interlocked.Exchange(ref _heatmapSyncDeferredByModal, 0);
                _activeShiftHeatmapVm = null;
            }
        }
    }

    private Task InspectPanelFromHeatmapAsync(DisplayRowViewModel selectedRow) =>
        ShowMesDetailsForItemAsync(selectedRow);

    private void OpenMesDetailDialogForItem(
        DisplayRowViewModel item,
        IReadOnlyList<MesPanelDetailRecord> details,
        string mesPath)
    {
        IReadOnlyList<CameraImageConfig>? cameras = _settings.MachinesByName.TryGetValue(item.Source, out var mCfg)
            ? mCfg.Images
            : null;
        _dialogService.ShowMesDetailDialog(
            item,
            details,
            mesPath,
            _backgroundMonitor,
            cameras,
            _aoiDefectDictionary,
            row => OpenPanelImagesForRowAsync(row),
            LoadMesDetailPayloadForRowAsync,
            _localization,
            (row, reportStatus, ct) => OpenPanelImagesForRowAsync(row, CameraTargetSide.Both, reportStatus, ct),
            (row, side, reportStatus, ct) => OpenPanelImagesForRowAsync(row, side, reportStatus, ct));
    }

    private List<DisplayRowViewModel> BuildAllScopeNgItems()
    {
        var scopeUnits = DisplayState.ScopeUnits;
        var items = new List<DisplayRowViewModel>();
        int rowNum = 0;

        foreach (var unit in scopeUnits)
        {
            if (!unit.IsNg && !GuiDisplayState.UnitHasAoiNg(unit))
                continue;

            rowNum++;
            items.Add(DisplayState.State.GetOrCreateDisplayRow(unit, _settings.MachinesByName, rowNum));
        }

        return items;
    }

    private void UpsertUnloadRunsToStores(IReadOnlyList<UnloadRecordInfo> runs)
    {
        _unloadEnrichmentStore.UpsertRange(runs);
        if (_mesDetailService is not MesDetailService mds || !mds.SharesUnloadStore(_unloadEnrichmentStore))
        {
            _mesDetailService.RegisterUnloadRecords(runs);
        }
    }

    private async Task<IReadOnlyList<MesPanelDetailRecord>> LoadTier1AndTier2MesDetailsAsync(
        string source,
        string panelName,
        CancellationToken ct)
    {
        if (_disposed || string.IsNullOrWhiteSpace(panelName))
            return [];

        ct.ThrowIfCancellationRequested();

        if (_mesDetailService is MesDetailService concreteMes &&
            concreteMes.SharesHistoryStore(_historyStore))
        {
            IReadOnlyList<MesPanelDetailRecord> merged = await concreteMes
                .FindCachedOrHistoryMesDetailsAsync(panelName, source, ct)
                .ConfigureAwait(false);

            if (!concreteMes.SharesUnloadStore(_unloadEnrichmentStore))
            {
                var extraTier1 = _unloadEnrichmentStore.GetRuns(
                    string.IsNullOrWhiteSpace(source) ? null : source.Trim(),
                    panelName.Trim());
                if (extraTier1.Count > 0)
                {
                    merged = MesDetailService.MergePanelDetailRecords(
                        concreteMes.ConvertPublicUnloadRunsToDetails(extraTier1),
                        merged);
                }
            }

            return merged;
        }

        IReadOnlyList<MesPanelDetailRecord> tier1Details = _mesDetailService.GetCachedUnloadMesDetails(panelName, source);
        IReadOnlyList<UnloadRecordInfo> tier2Runs = [];
        if (_historyStore is not null)
        {
            try
            {
                string? machine = string.IsNullOrWhiteSpace(source) ? null : source.Trim();
                tier2Runs = await _historyStore
                    .QueryUnloadRunsByPanelAsync(
                        machine,
                        panelName.Trim(),
                        OTPSoftware.Core.Services.UnloadEnrichmentStore.MaxRunsPerPanel,
                        ct)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_disposed || ct.IsCancellationRequested)
            {
                throw;
            }
            catch (ObjectDisposedException) when (_disposed || ct.IsCancellationRequested)
            {
                tier2Runs = [];
            }
            catch (Exception ex)
            {
                _errorLogger.LogDiagnostic($"SQLite MES history lookup skipped for '{panelName}': {ex.Message}");
                tier2Runs = [];
            }
        }

        if (tier2Runs.Count == 0)
        {
            if (_mesDetailService is MesDetailService mdsWithOwnHistory && _historyStore is null)
            {
                return await mdsWithOwnHistory
                    .FindCachedOrHistoryMesDetailsAsync(panelName, source, ct)
                    .ConfigureAwait(false);
            }

            return tier1Details;
        }

        IReadOnlyList<MesPanelDetailRecord> tier2Details = _mesDetailService is MesDetailService mds
            ? mds.ConvertPublicUnloadRunsToDetails(tier2Runs)
            : new MesDetailService(_settings.MesSpecs).ConvertPublicUnloadRunsToDetails(tier2Runs);

        return MesDetailService.MergePanelDetailRecords(tier1Details, tier2Details);
    }

    private async Task<MesDetailLoadPayload?> LoadMesDetailPayloadForRowAsync(DisplayRowViewModel row, CancellationToken ct)
    {
        if (row is null ||
            string.IsNullOrWhiteSpace(row.PanelName) ||
            string.Equals(row.PanelName, "N/A", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        ct.ThrowIfCancellationRequested();

        string source = row.Source;
        IReadOnlyList<CameraImageConfig>? cameras = _settings.MachinesByName.TryGetValue(source, out var mCfg)
            ? mCfg.Images
            : null;
        var candidates = GetMachineMesLogCandidates(source);

        var cachedOrHistoryDetails = await LoadTier1AndTier2MesDetailsAsync(source, row.PanelName, ct).ConfigureAwait(false);

        if (cachedOrHistoryDetails.Count > 0)
        {
            string historyMesPath = !string.IsNullOrWhiteSpace(cachedOrHistoryDetails[0].SourceFile)
                ? cachedOrHistoryDetails[0].SourceFile
                : (candidates.Count > 0 ? candidates[0] : string.Empty);
            return new MesDetailLoadPayload(row, cachedOrHistoryDetails, historyMesPath, cameras);
        }

        if (candidates.Count == 0)
        {
            return new MesDetailLoadPayload(
                row,
                [],
                string.Empty,
                cameras,
                FoundFile: false,
                NotConfigured: true);
        }

        var res = await _backgroundMonitor.FindMesDetailsAsync(
            candidates,
            row.PanelName,
            _tuning.ImageSearchTimeoutSec,
            cancellationToken: ct,
            machine: source).ConfigureAwait(false);

        ct.ThrowIfCancellationRequested();

        return new MesDetailLoadPayload(
            row,
            res.Details,
            res.MesPath,
            cameras,
            FoundFile: res.FoundFile,
            Unreachable: res.Unreachable,
            ErrorMessage: res.Error);
    }

    public void SetStatus(string text, string color = "#38BDF8")
    {
        _lastStatusKey = null;
        _lastStatusArgs = null;
        _lastStatusColor = color;
        StatusIndicatorText = text;
        StatusIndicatorColor = color;
    }

    public void SetStatusLoc(string key, string color = "#38BDF8", params object?[] args)
    {
        _lastStatusKey = key;
        _lastStatusColor = color;
        _lastStatusArgs = args;
        StatusIndicatorText = args is { Length: > 0 }
            ? _localization.Format(key, args)
            : _localization.Get(key);
        StatusIndicatorColor = color;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0) return;
        _disposed = true;

        LanguageChangedEventManager.RemoveHandler(_localization, OnLanguageChanged);
        DisplayState.Cleared -= OnDisplayStateCleared;
        State.DisplayListReplaced -= OnDisplayListReplaced;
        Chart.FilterChanged -= OnChartFilterChanged;
        GridActions.SelectedRowsProvider = null;
        GridActions.SelectedRowsTotalCountProvider = null;
        CancelPendingFilterRebuild();

        if (_heatmapSyncTimer is not null)
        {
            _heatmapSyncTimer.Stop();
            _heatmapSyncTimer.Tick -= OnHeatmapSyncTimerTick;
            _heatmapSyncTimer = null;
        }

        if (_filterDebounceTimer is not null)
        {
            _filterDebounceTimer.Stop();
            _filterDebounceTimer.Tick -= OnFilterDebounceTimerTick;
            _filterDebounceTimer = null;
        }

        if (_hasPendingStateSave && !_suppressStateSave)
        {
            SaveCurrentUserState();
        }

        if (_stateSaveDebounceTimer is not null)
        {
            _stateSaveDebounceTimer.Stop();
            _stateSaveDebounceTimer.Tick -= OnStateSaveDebounceTimerTick;
            _stateSaveDebounceTimer = null;
        }

        foreach (var row in MachineRows)
        {
            row.PropertyChanged -= OnMachineRowPropertyChanged;
        }

        StopBackgroundActivities();
        CancelShutdownCtsSafe();
        if (_activeShiftHeatmapVm is { } heatmapVm)
        {
            heatmapVm.Disposed -= OnShiftHeatmapDisposed;
            heatmapVm.Dispose();
            _activeShiftHeatmapVm = null;
        }
        if (_activeSystemHealthVm is { } healthVm)
        {
            healthVm.Disposed -= OnSystemHealthDisposed;
            healthVm.Dispose();
            _activeSystemHealthVm = null;
        }
        _spcMesCache.Dispose();
        _backgroundMonitor.Dispose();
        try
        {
            _historyCoordinator.FlushAndDisposeAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            _errorLogger.LogException(ex, "MainViewModel.Dispose.HistoryCoordinator");
        }
        DisplayState.Dispose();
        DisplayState.State.Dispose();
        _unitsByMachinePanel.Clear();
        _checkpointEligibleStreams.Clear();
        _lastObservedStreamOffsets.Clear();
        _lastCheckpointMaxTimestampTicks.Clear();
        _lastComputedStats = null;
        _shutdownCts.Dispose();
    }
}
