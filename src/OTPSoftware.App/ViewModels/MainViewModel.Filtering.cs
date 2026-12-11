namespace OTPSoftware.App.ViewModels;

using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using OTPSoftware.Core.Display;
using OTPSoftware.Core.Models;
using OTPSoftware.Core.Services;

/// <summary>
/// Partial class of <see cref="MainViewModel"/> implementing filtering logic, debounce timer,
/// search patterns, statistics calculation, and DataGrid PMNT/Record synchronization.
/// </summary>
public sealed partial class MainViewModel
{
    private DispatcherTimer? _filterDebounceTimer;
    private bool _suppressFilterEvents;
    private bool _isUpdatingMetrics;
    private int _metricsGeneration;
    private int _filterGeneration;
    private CancellationTokenSource? _filterCts;
    private int _isFilterRebuildInFlight;
    private UnitFilterSpec? _inFlightFilterSpec;
    private bool _pendingSameSpecResync;
    private bool _pendingSameSpecHasTimeWarning;
    private Task _activeFilterTask = Task.CompletedTask;
    private Action? _beforeOffloadedFilterComputeForTest;
    private int _lastRenderedChartNgCount = -1;
    private int _lastRenderedChartTotalCount = -1;
    private ChartDisplayMode _lastRenderedChartMode = ChartDisplayMode.CumulativeTimeline;
    private string? _lastRenderedChartScopeSig;
    private bool _chartDirty = true;
    private bool _hasAppliedFilterOnce;
    private UnitStatisticsResult? _lastComputedStats;

    internal Task ActiveFilterTask => _activeFilterTask;
    internal Action? BeforeOffloadedFilterComputeForTest
    {
        get => Volatile.Read(ref _beforeOffloadedFilterComputeForTest);
        set => Volatile.Write(ref _beforeOffloadedFilterComputeForTest, value);
    }

    private enum TimePresetFilter
    {
        None,
        CurrentShift,
        Today
    }

    private TimePresetFilter _activeTimePreset;
    private DateTime? _activeFilterStart;
    private DateTime? _activeFilterEnd;

    // --- Source Filter ---

    public ObservableCollection<string> SourceFilterItems
    {
        get => field;
        set { if (!ReferenceEquals(field, value)) { field = value; OnPropertyChanged(); } }
    } = ["All Machines"];

    public int SelectedSourceIndex
    {
        get => field;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged();
                if (!_suppressFilterEvents && !_isUpdatingMetrics)
                {
                    ApplyFilter();
                }
            }
        }
    }

    // --- KPI Cards Properties ---

    public string TotalItemsText
    {
        get => field;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(TotalTested));
            }
        }
    } = "0";

    public string TotalTested => TotalItemsText;

    public string OkItemsText
    {
        get => field;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(TotalOk));
            }
        }
    } = "0";

    public string TotalOk => OkItemsText;

    public string NgItemsText
    {
        get => field;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(TotalNg));
            }
        }
    } = "0";

    public string TotalNg => NgItemsText;

    public string NgRateText
    {
        get => field;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(DefectRateText));
            }
        }
    } = "0.00%";

    public string DefectRateText => _localization.Format("Kpi_NgRateFormat", NgRateText);

    public string XylvCountText
    {
        get => field;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(CountXylv));
            }
        }
    } = "0";

    public string CountXylv => XylvCountText;

    public string PowerOnCountText
    {
        get => field;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(CountPowerOn));
            }
        }
    } = "0";

    public string CountPowerOn => PowerOnCountText;

    public string PowerOffCountText
    {
        get => field;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(CountPowerOff));
            }
        }
    } = "0";

    public string CountPowerOff => PowerOffCountText;

    public string FlickerCountText
    {
        get => field;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(CountFlicker));
            }
        }
    } = "0";

    public string CountFlicker => FlickerCountText;

    public double XylvShareRatio
    {
        get => field;
        set { if (Math.Abs(field - value) > 0.0001) { field = value; OnPropertyChanged(); } }
    }

    public string XylvShareText
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "0.0%";

    public double PowerOnShareRatio
    {
        get => field;
        set { if (Math.Abs(field - value) > 0.0001) { field = value; OnPropertyChanged(); } }
    }

    public string PowerOnShareText
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "0.0%";

    public double PowerOffShareRatio
    {
        get => field;
        set { if (Math.Abs(field - value) > 0.0001) { field = value; OnPropertyChanged(); } }
    }

    public string PowerOffShareText
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "0.0%";

    public double FlickerShareRatio
    {
        get => field;
        set { if (Math.Abs(field - value) > 0.0001) { field = value; OnPropertyChanged(); } }
    }

    public string FlickerShareText
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "0.0%";

    public double FpyRate
    {
        get => field;
        set { if (Math.Abs(field - value) > 0.0001) { field = value; OnPropertyChanged(); } }
    } = 100.0;

    public string FpyRateText
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "100.00%";

    public double ShiftProgressPercent
    {
        get => field;
        set { if (Math.Abs(field - value) > 0.0001) { field = value; OnPropertyChanged(); } }
    }

    public string ShiftTargetText
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "Target: 0 / 15,000 (0.0%)";

    public string KpiAlertLevel
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "Normal";

    public string KpiHeroRateFg
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "#10B981";

    // --- Filter Bar Properties ---

    public int SelectedStatusIndex
    {
        get => field;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsStatusAll));
                OnPropertyChanged(nameof(IsStatusNgOnly));
                OnPropertyChanged(nameof(IsStatusOkOnly));
                if (!_suppressFilterEvents && !_isUpdatingMetrics)
                {
                    ResolveContradictionsForStatusIndex(value);
                    ApplyFilter();
                }
            }
        }
    }

    public bool IsStatusAll => SelectedStatusIndex == 0;

    public bool IsStatusNgOnly => SelectedStatusIndex == 1;

    public bool IsStatusOkOnly => SelectedStatusIndex == 2;

    public ICommand SetStatusFilterCommand { get; }

    public ICommand ApplyCurrentShiftFilterCommand { get; }

    public ICommand ApplyTodayFilterCommand { get; }

    private void ExecuteSetStatusFilter(object? parameter)
    {
        int targetIndex = parameter switch
        {
            int idx => idx,
            string s when int.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) => parsed,
            string s when string.Equals(s.Trim(), "NG", StringComparison.OrdinalIgnoreCase) => 1,
            string s when string.Equals(s.Trim(), "OK", StringComparison.OrdinalIgnoreCase) => 2,
            string s when string.Equals(s.Trim(), "ALL", StringComparison.OrdinalIgnoreCase) => 0,
            _ => -1
        };

        if (targetIndex is >= 0 and <= 2)
        {
            SelectedStatusIndex = targetIndex;
        }
    }

    public bool IsShiftFilterActive => _activeTimePreset == TimePresetFilter.CurrentShift;

    public bool IsTodayFilterActive => _activeTimePreset == TimePresetFilter.Today;

    private void SetTimeFilterState(
        TimePresetFilter preset,
        DateTime? startTime = null,
        DateTime? endTime = null)
    {
        bool prevShift = IsShiftFilterActive;
        bool prevToday = IsTodayFilterActive;

        _activeTimePreset = preset;
        _activeFilterStart = startTime;
        _activeFilterEnd = endTime;

        if (prevShift != IsShiftFilterActive)
        {
            OnPropertyChanged(nameof(IsShiftFilterActive));
        }
        if (prevToday != IsTodayFilterActive)
        {
            OnPropertyChanged(nameof(IsTodayFilterActive));
        }
    }

    private void ApplyTimeFilterSelection(
        TimePresetFilter preset,
        DateTime? startTime = null,
        DateTime? endTime = null)
    {
        SetTimeFilterState(preset, startTime, endTime);
        ApplyFilter();
    }

    public void ApplyCurrentShiftFilter()
    {
        if (_activeTimePreset == TimePresetFilter.CurrentShift)
        {
            ApplyTimeFilterSelection(TimePresetFilter.None);
            return;
        }

        DateTime localNow = _timeProvider.GetLocalNow().DateTime;
        var (dayStart, nightStart) = GetConfiguredShiftBoundaries();
        var shiftWin = _exportService.GetShiftWindow(
            localNow,
            dayStart.Hours,
            dayStart.Minutes,
            nightStart.Hours,
            nightStart.Minutes);
        ApplyTimeFilterSelection(TimePresetFilter.CurrentShift, shiftWin.StartTime, shiftWin.EndTime);
    }

    public void ApplyTodayFilter()
    {
        if (_activeTimePreset == TimePresetFilter.Today)
        {
            ApplyTimeFilterSelection(TimePresetFilter.None);
            return;
        }

        DateTime today = _timeProvider.GetLocalNow().Date;
        ApplyTimeFilterSelection(
            TimePresetFilter.Today,
            today,
            today.AddDays(1).AddTicks(-1));
    }

    internal bool TryRollActivePresetForward(DateTime localNow)
    {
        if (_activeTimePreset == TimePresetFilter.None ||
            _activeFilterEnd is not { } activeEnd ||
            localNow <= activeEnd)
        {
            return false;
        }

        if (_activeTimePreset == TimePresetFilter.Today)
        {
            DateTime today = localNow.Date;
            _activeFilterStart = today;
            _activeFilterEnd = today.AddDays(1).AddTicks(-1);
            return true;
        }

        if (_activeTimePreset == TimePresetFilter.CurrentShift)
        {
            var (dayStart, nightStart) = GetConfiguredShiftBoundaries();
            var shiftWin = _exportService.GetShiftWindow(
                localNow,
                dayStart.Hours,
                dayStart.Minutes,
                nightStart.Hours,
                nightStart.Minutes);
            _activeFilterStart = shiftWin.StartTime;
            _activeFilterEnd = shiftWin.EndTime;
            return true;
        }

        return false;
    }

    internal void SetTimeFilterRange(DateTime? startTime, DateTime? endTime) =>
        ApplyTimeFilterSelection(TimePresetFilter.None, startTime, endTime);

    public string SearchPmnt
    {
        get => field;
        set
        {
            string normalized = value ?? string.Empty;
            if (field != normalized)
            {
                field = normalized;
                OnPropertyChanged();
                if (!_suppressFilterEvents && !_isUpdatingMetrics)
                {
                    ScheduleDebouncedFilter();
                }
            }
        }
    } = string.Empty;

    public string SearchPanel
    {
        get => field;
        set
        {
            string normalized = value ?? string.Empty;
            if (field != normalized)
            {
                field = normalized;
                OnPropertyChanged();
                if (!_suppressFilterEvents && !_isUpdatingMetrics)
                {
                    ScheduleDebouncedFilter();
                }
            }
        }
    } = string.Empty;

    public ICommand ToggleAdvancedFiltersCommand { get; }

    public ICommand ClearFilterCommand { get; }

    public bool IsAdvancedFiltersExpanded
    {
        get => field;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged();
            }
        }
    }

    public ApiResultFilter SelectedApiFilter
    {
        get => field;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(SelectedApiFilterIndex));
                NotifyAdvancedFilterSummaryChanged();
                if (!_suppressFilterEvents && !_isUpdatingMetrics)
                {
                    ResolveContradictionsForApiFilter(value);
                    ApplyFilter();
                }
            }
        }
    } = ApiResultFilter.All;

    public int SelectedApiFilterIndex
    {
        get => (int)SelectedApiFilter;
        set => SelectedApiFilter = value switch
        {
            1 => ApiResultFilter.ApiNg,
            2 => ApiResultFilter.ApiOk,
            3 => ApiResultFilter.EscapeOtpOkApiNg,
            4 => ApiResultFilter.AnyNg,
            _ => ApiResultFilter.All
        };
    }

    public DefectFilterType SelectedDefectType
    {
        get => field;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(SelectedDefectTypeIndex));
                NotifyAdvancedFilterSummaryChanged();
                if (!_suppressFilterEvents && !_isUpdatingMetrics)
                {
                    ResolveContradictionsForDefectType(value);
                    ApplyFilter();
                }
            }
        }
    } = DefectFilterType.All;

    public int SelectedDefectTypeIndex
    {
        get => (int)SelectedDefectType;
        set => SelectedDefectType = value switch
        {
            1 => DefectFilterType.Xylv,
            2 => DefectFilterType.PowerOn,
            3 => DefectFilterType.PowerOff,
            4 => DefectFilterType.Flicker,
            _ => DefectFilterType.All
        };
    }

    public string SearchApiDefectCode
    {
        get => field;
        set
        {
            string normalized = value ?? string.Empty;
            if (field != normalized)
            {
                field = normalized;
                OnPropertyChanged();
                if (!_suppressFilterEvents &&
                    !_isUpdatingMetrics &&
                    !string.IsNullOrWhiteSpace(normalized) &&
                    SelectedApiFilter == ApiResultFilter.ApiOk)
                {
                    RunWithSuppressedFilterEvents(() => SelectedApiFilter = ApiResultFilter.All);
                }
                NotifyAdvancedFilterSummaryChanged();
                if (!_suppressFilterEvents && !_isUpdatingMetrics)
                {
                    ScheduleDebouncedFilter();
                }
            }
        }
    } = string.Empty;

    public int ActiveAdvancedFilterCount =>
        (SelectedApiFilter != ApiResultFilter.All ? 1 : 0) +
        (SelectedDefectType != DefectFilterType.All ? 1 : 0) +
        (!string.IsNullOrWhiteSpace(SearchApiDefectCode) ? 1 : 0);

    public bool HasActiveAdvancedFilters => ActiveAdvancedFilterCount > 0;

    public string AdvancedFilterButtonText
    {
        get
        {
            int count = ActiveAdvancedFilterCount;
            return count > 0
                ? _localization.Format("Filter_AdvancedActiveFormat", count)
                : _localization.Get("Filter_AdvancedBtn");
        }
    }

    private void NotifyAdvancedFilterSummaryChanged()
    {
        OnPropertyChanged(nameof(ActiveAdvancedFilterCount));
        OnPropertyChanged(nameof(HasActiveAdvancedFilters));
        OnPropertyChanged(nameof(AdvancedFilterButtonText));
    }

    internal void RunWithSuppressedFilterEvents(Action action)
    {
        bool wasSuppressed = _suppressFilterEvents;
        _suppressFilterEvents = true;
        try
        {
            action();
        }
        finally
        {
            _suppressFilterEvents = wasSuppressed;
        }
    }

    private void ResolveContradictionsForApiFilter(ApiResultFilter value)
    {
        RunWithSuppressedFilterEvents(() =>
        {
            if (value == ApiResultFilter.ApiOk)
            {
                if (!string.IsNullOrEmpty(SearchApiDefectCode))
                    SearchApiDefectCode = string.Empty;
            }
            else if (value == ApiResultFilter.EscapeOtpOkApiNg)
            {
                if (SelectedStatusIndex == 1)
                    SelectedStatusIndex = 0;
                if (SelectedDefectType != DefectFilterType.All)
                    SelectedDefectType = DefectFilterType.All;
            }
            else if (value == ApiResultFilter.AnyNg)
            {
                if (SelectedStatusIndex != 0)
                    SelectedStatusIndex = 0;
                if (SelectedDefectType != DefectFilterType.All)
                    SelectedDefectType = DefectFilterType.All;
            }
        });
    }

    private void ResolveContradictionsForDefectType(DefectFilterType value)
    {
        if (value == DefectFilterType.All)
            return;

        RunWithSuppressedFilterEvents(() =>
        {
            if (SelectedStatusIndex == 2)
                SelectedStatusIndex = 0;
            if (SelectedApiFilter is ApiResultFilter.EscapeOtpOkApiNg or ApiResultFilter.AnyNg)
                SelectedApiFilter = ApiResultFilter.All;
        });
    }

    private void ResolveContradictionsForStatusIndex(int statusIndex)
    {
        RunWithSuppressedFilterEvents(() =>
        {
            if (statusIndex == 1)
            {
                if (SelectedApiFilter is ApiResultFilter.EscapeOtpOkApiNg or ApiResultFilter.AnyNg)
                    SelectedApiFilter = ApiResultFilter.All;
            }
            else if (statusIndex == 2)
            {
                if (SelectedDefectType != DefectFilterType.All)
                    SelectedDefectType = DefectFilterType.All;
                if (SelectedApiFilter == ApiResultFilter.AnyNg)
                    SelectedApiFilter = ApiResultFilter.All;
            }
        });
    }

    // --- Tabs, DataGrids, & Selection ---

    public int SelectedTabIndex
    {
        get => field;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged();
                if (value == 1)
                {
                    if (IsSpcHistogramViewActive())
                    {
                        TriggerSpcMesLoadIfNeeded(DisplayState.ScopeUnits);
                    }

                    if (_chartDirty)
                    {
                        RequestChartRefresh();
                    }
                }
                else if (!IsErrorTrendChartOpen)
                {
                    CancelActiveSpcMesLoad();
                    ReleaseCachedSpcMesRecords();
                }
            }
        }
    }

    public bool AutoScroll
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = true;

    public bool SoundAlert
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = true;

    public bool IsBluColumnVisible
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = true;

    public string FilteredCountText
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "Showing: 0 records";

    public VirtualizingDisplayRowList DisplayList
    {
        get => field;
        private set { if (!ReferenceEquals(field, value)) { field = value; OnPropertyChanged(); } }
    } = new();

    public DisplayRowViewModel? SelectedResultItem
    {
        get => field;
        set
        {
            if (!ReferenceEquals(field, value))
            {
                field = value;
                OnPropertyChanged();
            }
        }
    }

    // --- Filter Execution & Metrics Update ---

    private void ScheduleDebouncedFilter()
    {
        var dispatcher = ResolveUiDispatcher();
        if (dispatcher is null)
        {
            ApplyFilter();
            return;
        }

        if (_filterDebounceTimer is null)
        {
            _filterDebounceTimer = new DispatcherTimer(DispatcherPriority.Normal, dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(_tuning.FilterDebounceMs)
            };
            _filterDebounceTimer.Tick += OnFilterDebounceTimerTick;
        }

        _filterDebounceTimer.Stop();
        _filterDebounceTimer.Start();
    }

    public (UnitFilterSpec Spec, bool HasTimeWarning) BuildFilterSpec() =>
        BuildFilterSpec(rollActivePreset: true);

    internal (UnitFilterSpec Spec, bool HasTimeWarning) BuildFilterSpec(bool rollActivePreset)
    {
        string sourceName = string.Empty;
        if (SelectedSourceIndex > 0 && SelectedSourceIndex - 1 < MachineRows.Count)
        {
            sourceName = MachineRows[SelectedSourceIndex - 1].Name;
        }

        var (startDt, endDt) = ResolveActiveTimeWindow(rollActivePreset);

        int minYear = _tuning.MinPlausibleYear;
        bool hasTimeWarning =
            (startDt.HasValue && startDt.Value.Year < minYear) ||
            (endDt.HasValue && endDt.Value.Year < minYear) ||
            (startDt.HasValue && endDt.HasValue && startDt.Value > endDt.Value);

        var statusFilter = SelectedStatusIndex switch
        {
            1 => UnitStatusFilter.NgOnly,
            2 => UnitStatusFilter.OkOnly,
            _ => UnitStatusFilter.All
        };

        var spec = new UnitFilterSpec
        {
            SourceName = sourceName,
            PmntPattern = SearchPmnt.Trim(),
            PanelPattern = SearchPanel.Trim(),
            StartTime = startDt,
            EndTime = endDt,
            Status = statusFilter,
            ApiFilter = SelectedApiFilter,
            DefectType = SelectedDefectType,
            ApiDefectCodePattern = SearchApiDefectCode.Trim()
        };

        return (spec, hasTimeWarning);
    }

    private (DateTime? Start, DateTime? End) ResolveActiveTimeWindow(bool rollActivePreset = true)
    {
        if (rollActivePreset && IsRealtimeActive)
        {
            TryRollActivePresetForward(_timeProvider.GetLocalNow().DateTime);
        }

        return (_activeFilterStart, _activeFilterEnd);
    }

    internal DateTime? GetActiveFilterStartTime() => ResolveActiveTimeWindow(rollActivePreset: false).Start;

    internal DateTime? GetActiveFilterEndTime() => ResolveActiveTimeWindow(rollActivePreset: false).End;

    private void RefreshFilteredCountText()
    {
        if (!_hasAppliedFilterOnce && DisplayState.AllUnits.Count == 0 && DisplayState.ShownUnits.Count == 0 && DisplayState.EvictedCount == 0)
        {
            FilteredCountText = _localization.Get("Filter_ShowingZero");
            return;
        }

        int shownCount = DisplayState.ShownUnits.Count;
        int totalInRam = DisplayState.AllUnits.Count;
        int evictedCount = DisplayState.EvictedCount;

        FilteredCountText = evictedCount > 0
            ? _localization.Format("Filter_ShowingTrimmedFormat", shownCount, totalInRam, evictedCount)
            : _localization.Format("Filter_ShowingFormat", shownCount, totalInRam);
    }

    private readonly record struct OffloadedSnapshotInput(
        ReusableFilterCache? ReusableCache,
        UnitRecord[] AllUnitsSnapshot,
        IReadOnlyDictionary<string, MachineConfig>? MachinesByName,
        IReadOnlyList<MachineConfig>? Machines,
        long StartInvalidationCount,
        bool WasNonNullFilterSigAtStart);

    public void ApplyFilter() => _ = ApplyFilterAsync();

    private Task ApplyFilterAsync()
    {
        if (_disposed)
            return Task.CompletedTask;

        _filterDebounceTimer?.Stop();
        _hasAppliedFilterOnce = true;
        _ = PruneMemoryIfMidnightCrossed();

        var (spec, hasTimeWarning) = BuildFilterSpec();
        var dispatcher = ResolveUiDispatcher();
        bool canRunSync =
            dispatcher is null ||
            (Volatile.Read(ref _isFilterRebuildInFlight) == 0 &&
             (DisplayState.AllUnits.Count <= 5_000 ||
              DisplayState.CanApplyIncremental(spec, _settings.MachinesByName, _tuning.MaxRetainedUnits)));

        if (canRunSync)
        {
            // Preserve in-flight metrics when incremental sync produces no scope changes.
            CancelPendingFilterRebuild(cancelMetrics: false);
            bool changed = UpdateDisplayStateAndIndex(spec);
            CommitFilterProjection(spec, hasTimeWarning, changed);
            _activeFilterTask = Task.CompletedTask;
            return Task.CompletedTask;
        }

        if (dispatcher!.HasShutdownStarted || dispatcher.HasShutdownFinished)
            return Task.CompletedTask;

        if (Volatile.Read(ref _isFilterRebuildInFlight) != 0 &&
            !_activeFilterTask.IsCompleted &&
            Equals(spec, _inFlightFilterSpec))
        {
            _pendingSameSpecResync = true;
            _pendingSameSpecHasTimeWarning = hasTimeWarning;
            return _activeFilterTask;
        }

        var task = RunOffloadedFilterRebuildAsync(spec, hasTimeWarning, dispatcher);
        _activeFilterTask = task;
        return task;
    }

    private OffloadedSnapshotInput PrepareOffloadedSnapshotOnUiThread(UnitFilterSpec spec)
    {
        if (_tuning.MaxRetainedUnits > 0 && DisplayState.AllUnits.Count > _tuning.MaxRetainedUnits)
        {
            int evicted = DisplayState.State.InvokeSlidingWindowTrim(
                _tuning.MaxRetainedUnits,
                _tuning.SlidingWindowTrimBatch);
            if (evicted > 0)
            {
                HandleSlidingWindowTrimmed();
            }
        }

        IReadOnlyDictionary<string, MachineConfig>? machinesByName = _settings.MachinesByName;
        IReadOnlyList<MachineConfig>? machines = _settings.Machines;
        long startInvalidationCount = DisplayState.ProjectionInvalidationCount;
        bool wasNonNullFilterSigAtStart = DisplayState.State.FilterSig is not null;
        ReusableFilterCache? reusableCache = DisplayState.CreateReusableFilterCache(spec, machinesByName, machines);
        UnitRecord[] allUnitsSnapshot = reusableCache is not null
            ? []
            : [.. DisplayState.AllUnits];

        return new OffloadedSnapshotInput(
            reusableCache,
            allUnitsSnapshot,
            machinesByName,
            machines,
            startInvalidationCount,
            wasNonNullFilterSigAtStart);
    }

    private async Task RunOffloadedFilterRebuildAsync(
        UnitFilterSpec spec,
        bool hasTimeWarning,
        Dispatcher dispatcher)
    {
        int gen = Interlocked.Increment(ref _filterGeneration);
        Interlocked.Increment(ref _metricsGeneration);
        CancellationToken shutdownToken = TryCaptureShutdownToken();
        if (_disposed || shutdownToken.IsCancellationRequested)
        {
            ClearInFlightFilterStateIfGen(gen);
            return;
        }

        var localCts = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken);
        var prevCts = Interlocked.Exchange(ref _filterCts, localCts);
        CancelCtsOnlySafe(prevCts);
        _inFlightFilterSpec = spec;
        _pendingSameSpecResync = false;
        _pendingSameSpecHasTimeWarning = false;
        Volatile.Write(ref _isFilterRebuildInFlight, 1);

        OffloadedSnapshotInput input = PrepareOffloadedSnapshotOnUiThread(spec);
        CancellationToken token = localCts.Token;

        try
        {
            while (true)
            {
                if (_disposed || token.IsCancellationRequested || Volatile.Read(ref _filterGeneration) != gen)
                    return;

                OffloadedSnapshotInput passInput = input;
                DisplayFilterSnapshot snapshot = await Task.Run(
                    () =>
                    {
                        Volatile.Read(ref _beforeOffloadedFilterComputeForTest)?.Invoke();
                        return GuiDisplayState.ComputeFilterSnapshot(
                            passInput.AllUnitsSnapshot,
                            spec,
                            passInput.MachinesByName,
                            passInput.Machines,
                            passInput.ReusableCache,
                            token);
                    },
                    token).ConfigureAwait(false);

                if (_disposed || token.IsCancellationRequested || Volatile.Read(ref _filterGeneration) != gen)
                    return;

                bool needsAnotherPass = false;
                await dispatcher.InvokeAsync(() =>
                {
                    if (_disposed || token.IsCancellationRequested || Volatile.Read(ref _filterGeneration) != gen)
                        return;

                    bool pendingResync = _pendingSameSpecResync;
                    bool effectiveTimeWarning = pendingResync ? _pendingSameSpecHasTimeWarning : hasTimeWarning;
                    _pendingSameSpecResync = false;
                    _pendingSameSpecHasTimeWarning = false;

                    bool invalidatedDuringFlight =
                        DisplayState.ProjectionInvalidationCount != passInput.StartInvalidationCount ||
                        (passInput.WasNonNullFilterSigAtStart && DisplayState.State.FilterSig is null);

                    bool applied = false;
                    if (!invalidatedDuringFlight)
                    {
                        applied = DisplayState.ApplyPrecomputedSnapshot(snapshot, _settings.MachinesByName);
                    }

                    bool changed = true;
                    if (applied)
                    {
                        bool hasDeltaUnits = DisplayState.AllUnits.Count > snapshot.SourceUnitCount;
                        if (hasDeltaUnits || pendingResync)
                        {
                            if (DisplayState.CanApplyIncremental(spec, _settings.MachinesByName, _tuning.MaxRetainedUnits) ||
                                DisplayState.AllUnits.Count <= 5_000)
                            {
                                _ = UpdateDisplayStateAndIndex(spec);
                            }
                            else
                            {
                                needsAnotherPass = true;
                                hasTimeWarning = effectiveTimeWarning;
                                input = PrepareOffloadedSnapshotOnUiThread(spec);
                                return;
                            }
                        }
                    }
                    else if (DisplayState.AllUnits.Count <= 5_000 ||
                             DisplayState.CanApplyIncremental(spec, _settings.MachinesByName, _tuning.MaxRetainedUnits))
                    {
                        changed = UpdateDisplayStateAndIndex(spec);
                    }
                    else
                    {
                        needsAnotherPass = true;
                        hasTimeWarning = effectiveTimeWarning;
                        input = PrepareOffloadedSnapshotOnUiThread(spec);
                        return;
                    }

                    Volatile.Write(ref _isFilterRebuildInFlight, 0);
                    _inFlightFilterSpec = null;
                    CommitFilterProjection(spec, effectiveTimeWarning, changed);
                }, DispatcherPriority.DataBind).Task.ConfigureAwait(false);

                if (!needsAnotherPass)
                {
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (
            _disposed ||
            token.IsCancellationRequested ||
            Volatile.Read(ref _filterGeneration) != gen ||
            dispatcher.HasShutdownStarted ||
            dispatcher.HasShutdownFinished)
        {
        }
        catch (Exception ex)
        {
            _errorLogger.LogException(ex, "ApplyFilterAsync");
        }
        finally
        {
            if (Volatile.Read(ref _filterGeneration) == gen && Volatile.Read(ref _isFilterRebuildInFlight) != 0)
            {
                if (dispatcher.CheckAccess() || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
                {
                    ClearInFlightFilterStateIfGen(gen);
                }
                else
                {
                    _ = dispatcher.BeginInvoke(() => ClearInFlightFilterStateIfGen(gen), DispatcherPriority.DataBind);
                }
            }

            Interlocked.CompareExchange(ref _filterCts, null, localCts);
            localCts.Dispose();
        }
    }

    private void ClearInFlightFilterStateIfGen(int gen)
    {
        if (Volatile.Read(ref _filterGeneration) == gen)
        {
            Volatile.Write(ref _isFilterRebuildInFlight, 0);
            _inFlightFilterSpec = null;
            _pendingSameSpecResync = false;
            _pendingSameSpecHasTimeWarning = false;
        }
    }

    private bool UpdateDisplayStateAndIndex(UnitFilterSpec spec)
    {
        int evictedBefore = DisplayState.EvictedCount;
        bool changed = DisplayState.Update(
            spec,
            _settings.MachinesByName,
            maxUnits: _tuning.MaxRetainedUnits,
            trimBatch: _tuning.SlidingWindowTrimBatch);
        if (DisplayState.EvictedCount != evictedBefore)
        {
            HandleSlidingWindowTrimmed();
        }
        return changed;
    }

    private void CancelPendingFilterRebuild(bool cancelMetrics = true)
    {
        Interlocked.Increment(ref _filterGeneration);
        if (cancelMetrics)
        {
            Interlocked.Increment(ref _metricsGeneration);
        }
        Volatile.Write(ref _isFilterRebuildInFlight, 0);
        _inFlightFilterSpec = null;
        _pendingSameSpecResync = false;
        _pendingSameSpecHasTimeWarning = false;
        var prevCts = Interlocked.Exchange(ref _filterCts, null);
        CancelCtsOnlySafe(prevCts);
    }

    private static void CancelCtsOnlySafe(CancellationTokenSource? cts)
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
    }

    private void CommitFilterProjection(UnitFilterSpec spec, bool hasTimeWarning, bool changed)
    {
        DisplayList = DisplayState.DisplayList;

        int shownCount = DisplayState.ShownUnits.Count;
        RefreshFilteredCountText();

        if (changed)
        {
            if (AutoScroll && DisplayList.Count > 0)
            {
                AutoScrollRequested?.Invoke(this, DisplayList[^1]);
            }

            UpdateMetrics(DisplayState.ScopeUnits);
        }

        if (_lastShiftForecast is null || DisplayState.AllUnits.Count != _lastForecastAllUnitsCount)
        {
            RefreshShiftForecast();
        }

        if (IsSpcHistogramViewActive())
        {
            TriggerSpcMesLoadIfNeeded(DisplayState.ScopeUnits);
        }

        if (!hasTimeWarning && !IsRealtimeActive)
        {
            if (TryBuildOutsideRamWindowHint(spec, shownCount, out string hint))
            {
                SetStatus(hint, "#F59E0B");
            }
            else
            {
                SetStatusLoc("Status_FilterAppliedFormat", "#38BDF8", shownCount);
            }
        }
    }

    private bool TryBuildOutsideRamWindowHint(UnitFilterSpec spec, int shownCount, out string message)
    {
        if ((_loadedWindowStart.HasValue && spec.StartTime.HasValue && spec.StartTime.Value < _loadedWindowStart.Value) ||
            (_loadedWindowEnd.HasValue && (!spec.EndTime.HasValue || spec.EndTime.Value > _loadedWindowEnd.Value)))
        {
            string startLabel = _loadedWindowStart?.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) ?? "start";
            string endLabel = _loadedWindowEnd?.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) ?? "now";
            message = _localization.Format("Status_OutsideRamWindowFormat", shownCount, startLabel, endLabel);
            return true;
        }

        DateTime? earliestInRam = DisplayState.AllUnits.Count > 0 ? DisplayState.AllUnits[0].Timestamp : null;
        if (DisplayState.EvictedCount > 0 &&
            earliestInRam.HasValue &&
            ((spec.StartTime.HasValue && spec.StartTime.Value < earliestInRam.Value) ||
             (spec.EndTime.HasValue && spec.EndTime.Value < earliestInRam.Value)))
        {
            string startLabel = earliestInRam.Value.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            message = _localization.Format("Status_OutsideRamWindowFormat", shownCount, startLabel, "now");
            return true;
        }

        message = string.Empty;
        return false;
    }

    private UnitFilterSpec BuildDisplayFilterSpec()
    {
        var statusFilter = SelectedStatusIndex switch
        {
            1 => UnitStatusFilter.NgOnly,
            2 => UnitStatusFilter.OkOnly,
            _ => UnitStatusFilter.All
        };

        return new UnitFilterSpec
        {
            Status = statusFilter,
            ApiFilter = SelectedApiFilter,
            DefectType = SelectedDefectType,
            ApiDefectCodePattern = SearchApiDefectCode.Trim()
        };
    }

    private UnitFilterSpec BuildStreakFilterSpec()
    {
        var (scopeSpec, _) = BuildFilterSpec(rollActivePreset: false);
        return scopeSpec with
        {
            PanelPattern = string.Empty,
            Status = UnitStatusFilter.All,
            ApiFilter = ApiResultFilter.All,
            DefectType = DefectFilterType.All,
            ApiDefectCodePattern = string.Empty
        };
    }

    private sealed class SourcePmntPairComparer : IEqualityComparer<(string Source, string Pmnt)>
    {
        public static readonly SourcePmntPairComparer Instance = new();

        public bool Equals((string Source, string Pmnt) x, (string Source, string Pmnt) y) =>
            StringComparer.OrdinalIgnoreCase.Equals(x.Source, y.Source) &&
            StringComparer.OrdinalIgnoreCase.Equals(x.Pmnt, y.Pmnt);

        public int GetHashCode((string Source, string Pmnt) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Source),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Pmnt));
    }

    private static HashSet<(string Source, string Pmnt)> CollectNgSourcePmntKeys(IReadOnlyList<UnitRecord> units)
    {
        var keys = new HashSet<(string Source, string Pmnt)>(SourcePmntPairComparer.Instance);
        for (int i = 0; i < units.Count; i++)
        {
            var unit = units[i];
            if (unit is null || !unit.IsNg || string.IsNullOrWhiteSpace(unit.Pmnt))
            {
                continue;
            }

            keys.Add((unit.Source?.Trim() ?? string.Empty, unit.Pmnt.Trim()));
        }

        return keys;
    }

    private static IReadOnlyList<UnitRecord> BuildStreakSourceUnits(
        IReadOnlyList<UnitRecord> allUnits,
        UnitFilterSpec streakSpec,
        string expectedSrc,
        IReadOnlyList<MachineConfig> machines,
        HashSet<(string Source, string Pmnt)> ngKeys)
    {
        var filterService = new UnitFilterService(machines);
        var filtered = new List<UnitRecord>();
        for (int i = 0; i < allUnits.Count; i++)
        {
            var unit = allUnits[i];
            if (unit is null || string.IsNullOrWhiteSpace(unit.Pmnt))
            {
                continue;
            }

            string src = unit.Source?.Trim() ?? string.Empty;
            string pmnt = unit.Pmnt.Trim();
            if (!ngKeys.Contains((src, pmnt)))
            {
                continue;
            }

            if (filterService.IsUnitInScope(unit, streakSpec, expectedSrc))
            {
                filtered.Add(unit);
            }
        }

        return filtered;
    }

    public void UpdateMetrics(IReadOnlyList<UnitRecord> scopeUnits)
    {
        var displaySpec = BuildDisplayFilterSpec();
        var filterStatus = displaySpec.Status;
        bool hasSearchPanel = !string.IsNullOrWhiteSpace(SearchPanel);

        // When scopeUnits is small, check up-front if any NG unit even has a PMNT before scanning AllUnits.
        HashSet<(string Source, string Pmnt)>? precomputedNgKeys = null;
        bool needStreakSource = hasSearchPanel;
        if (hasSearchPanel && scopeUnits.Count <= 2000)
        {
            precomputedNgKeys = CollectNgSourcePmntKeys(scopeUnits);
            needStreakSource = precomputedNgKeys.Count > 0;
        }

        int consecThreshold = _tuning.ConsecutiveNgThreshold;
        int generation = Interlocked.Increment(ref _metricsGeneration);
        var dispatcher = ResolveUiDispatcher();
        bool offloadToThreadPool = dispatcher is not null &&
            (scopeUnits.Count > 2000 || (needStreakSource && DisplayState.AllUnits.Count > 2000));

        if (!offloadToThreadPool)
        {
            IReadOnlyList<UnitRecord>? streakSourceUnits = null;
            if (needStreakSource)
            {
                var ngKeys = precomputedNgKeys ?? CollectNgSourcePmntKeys(scopeUnits);
                if (ngKeys.Count > 0)
                {
                    var streakSpec = BuildStreakFilterSpec();
                    string expectedSrc = UnitFilterService.ResolveExpectedSourceCore(
                        streakSpec.SourceName,
                        _settings.Machines,
                        _settings.MachinesByName);
                    streakSourceUnits = BuildStreakSourceUnits(
                        DisplayState.AllUnits,
                        streakSpec,
                        expectedSrc,
                        _settings.Machines,
                        ngKeys);
                }
            }

            var stats = _statisticsService.GetUnitStatistics(
                scopeUnits,
                filterStatus,
                consecThreshold,
                displaySpec,
                streakSourceUnits);
            ApplyComputedMetrics(stats);
            return;
        }

        var scopeSnapshot = scopeUnits.ToArray();
        UnitRecord[]? allUnitsSnapshot = null;
        UnitFilterSpec streakSpecSnapshot = default!;
        string expectedSrcSnapshot = string.Empty;
        MachineConfig[]? machinesSnapshot = null;

        if (needStreakSource)
        {
            streakSpecSnapshot = BuildStreakFilterSpec();
            expectedSrcSnapshot = UnitFilterService.ResolveExpectedSourceCore(
                streakSpecSnapshot.SourceName,
                _settings.Machines,
                _settings.MachinesByName);
            allUnitsSnapshot = DisplayState.AllUnits.ToArray();
            machinesSnapshot = _settings.Machines.ToArray();
        }

        _ = ComputeAndApplyMetricsAsync(
            generation,
            scopeSnapshot,
            filterStatus,
            displaySpec,
            allUnitsSnapshot,
            streakSpecSnapshot,
            expectedSrcSnapshot,
            machinesSnapshot,
            precomputedNgKeys,
            consecThreshold,
            dispatcher!);
    }

    private async Task ComputeAndApplyMetricsAsync(
        int generation,
        UnitRecord[] scopeSnapshot,
        UnitStatusFilter filterStatus,
        UnitFilterSpec displaySpec,
        UnitRecord[]? allUnitsSnapshot,
        UnitFilterSpec? streakSpec,
        string expectedSrc,
        MachineConfig[]? machinesSnapshot,
        HashSet<(string Source, string Pmnt)>? precomputedNgKeys,
        int consecThreshold,
        Dispatcher dispatcher)
    {
        try
        {
            var stats = await Task.Run(() =>
            {
                IReadOnlyList<UnitRecord>? streakSourceUnits = null;
                if (allUnitsSnapshot is not null && streakSpec is not null && machinesSnapshot is not null)
                {
                    var ngKeys = precomputedNgKeys ?? CollectNgSourcePmntKeys(scopeSnapshot);
                    if (ngKeys.Count > 0)
                    {
                        streakSourceUnits = BuildStreakSourceUnits(
                            allUnitsSnapshot,
                            streakSpec,
                            expectedSrc,
                            machinesSnapshot,
                            ngKeys);
                    }
                }

                return _statisticsService.GetUnitStatistics(
                    scopeSnapshot,
                    filterStatus,
                    consecThreshold,
                    displaySpec,
                    streakSourceUnits);
            }).ConfigureAwait(false);

            if (_disposed ||
                Volatile.Read(ref _metricsGeneration) != generation ||
                Volatile.Read(ref _isFilterRebuildInFlight) != 0 ||
                dispatcher.HasShutdownStarted ||
                dispatcher.HasShutdownFinished)
            {
                return;
            }

            await dispatcher.InvokeAsync(() =>
            {
                if (_disposed ||
                    Volatile.Read(ref _metricsGeneration) != generation ||
                    Volatile.Read(ref _isFilterRebuildInFlight) != 0)
                {
                    return;
                }
                ApplyComputedMetrics(stats);
            }, DispatcherPriority.DataBind).Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _errorLogger.LogException(ex, "UpdateMetrics");
        }
    }

    private void ApplyComputedMetrics(UnitStatisticsResult stats)
    {
        if (_isUpdatingMetrics) return;
        _isUpdatingMetrics = true;

        try
        {
            TotalItemsText = stats.TotalScope.ToString("N0", CultureInfo.InvariantCulture);
            OkItemsText = stats.ScopeOkCount.ToString("N0", CultureInfo.InvariantCulture);
            NgItemsText = stats.ScopeNgCount.ToString("N0", CultureInfo.InvariantCulture);
            NgRateText = $"{stats.ScopeNgRate.ToString("F2", CultureInfo.InvariantCulture)}%";

            XylvCountText = stats.ScopeXylv.ToString(CultureInfo.InvariantCulture);
            PowerOnCountText = stats.ScopePowerOn.ToString(CultureInfo.InvariantCulture);
            PowerOffCountText = stats.ScopePowerOff.ToString(CultureInfo.InvariantCulture);
            FlickerCountText = stats.ScopeFlicker.ToString(CultureInfo.InvariantCulture);

            int totalOtpDefects = stats.ScopeXylv + stats.ScopePowerOn + stats.ScopePowerOff + stats.ScopeFlicker;
            if (totalOtpDefects > 0)
            {
                double invTotal = 1.0 / totalOtpDefects;
                XylvShareRatio = Math.Clamp(stats.ScopeXylv * invTotal, 0.0, 1.0);
                PowerOnShareRatio = Math.Clamp(stats.ScopePowerOn * invTotal, 0.0, 1.0);
                PowerOffShareRatio = Math.Clamp(stats.ScopePowerOff * invTotal, 0.0, 1.0);
                FlickerShareRatio = Math.Clamp(stats.ScopeFlicker * invTotal, 0.0, 1.0);

                XylvShareText = $"{(XylvShareRatio * 100.0).ToString("F1", CultureInfo.InvariantCulture)}%";
                PowerOnShareText = $"{(PowerOnShareRatio * 100.0).ToString("F1", CultureInfo.InvariantCulture)}%";
                PowerOffShareText = $"{(PowerOffShareRatio * 100.0).ToString("F1", CultureInfo.InvariantCulture)}%";
                FlickerShareText = $"{(FlickerShareRatio * 100.0).ToString("F1", CultureInfo.InvariantCulture)}%";
            }
            else
            {
                XylvShareRatio = 0.0;
                PowerOnShareRatio = 0.0;
                PowerOffShareRatio = 0.0;
                FlickerShareRatio = 0.0;

                XylvShareText = "0.0%";
                PowerOnShareText = "0.0%";
                PowerOffShareText = "0.0%";
                FlickerShareText = "0.0%";
            }

            // Update Desktop KPI metrics & threshold alert state (always grounded in Stage-2 Scope)
            double fpy = stats.TotalScope > 0 ? Math.Clamp(100.0 - stats.ScopeNgRate, 0.0, 100.0) : 100.0;
            FpyRate = Math.Round(fpy, 2);
            FpyRateText = $"{FpyRate.ToString("F2", CultureInfo.InvariantCulture)}%";

            ApplyLocalizedKpiText(stats);
            if (_lastShiftForecast is null || DisplayState.AllUnits.Count != _lastForecastAllUnitsCount)
            {
                RefreshShiftForecast();
            }
            _lastComputedStats = stats;

            // Tab 2 Chart: only re-render when scope NG count, Hourly/SPC scope total count, display mode, or scope filter changes
            bool chartNeedsUpdate =
                stats.ScopeNgCount != _lastRenderedChartNgCount ||
                ((Chart.DisplayMode == ChartDisplayMode.HourlyTrend || Chart.DisplayMode == ChartDisplayMode.SpcHistogram) &&
                 stats.TotalScope != _lastRenderedChartTotalCount) ||
                Chart.DisplayMode != _lastRenderedChartMode ||
                !string.Equals(DisplayState.ScopeSig, _lastRenderedChartScopeSig, StringComparison.Ordinal);

            if (chartNeedsUpdate)
            {
                _lastRenderedChartNgCount = stats.ScopeNgCount;
                _lastRenderedChartTotalCount = stats.TotalScope;
                _lastRenderedChartMode = Chart.DisplayMode;
                _lastRenderedChartScopeSig = DisplayState.ScopeSig;

                if (IsErrorTrendChartActive())
                {
                    if (Chart.DisplayMode == ChartDisplayMode.SpcHistogram &&
                        Volatile.Read(ref _isFilterRebuildInFlight) == 0)
                    {
                        TriggerSpcMesLoadIfNeeded(DisplayState.ScopeUnits);
                    }
                    RequestChartRefresh();
                }
                else
                {
                    _chartDirty = true;
                }
            }
            else if (IsSpcHistogramViewActive() &&
                     IsSpcMesCacheStale() &&
                     Volatile.Read(ref _isFilterRebuildInFlight) == 0)
            {
                TriggerSpcMesLoadIfNeeded(DisplayState.ScopeUnits);
            }

            if (!string.Equals(DisplayState.ScopeSig, _lastHeatmapObservedScopeSig, StringComparison.Ordinal))
            {
                bool hadObservedScope = _lastHeatmapObservedScopeSig is not null;
                _lastHeatmapObservedScopeSig = DisplayState.ScopeSig;
                if (hadObservedScope)
                {
                    MarkHeatmapRelevantMutation();
                }
            }

            RequestThrottledShiftHeatmapSync();
        }
        finally
        {
            _isUpdatingMetrics = false;
        }
    }

    private void RefreshLocalizedKpiTextFromCachedStats()
    {
        if (_lastComputedStats is { } cachedStats)
        {
            ApplyLocalizedKpiText(cachedStats);
            RefreshLocalizedForecastFromCache();
            return;
        }

        UpdateMetrics(DisplayState.ScopeUnits);
    }

    private void ApplyLocalizedKpiText(UnitStatisticsResult stats)
    {
        const double warningNgRatePercent = 2.0;
        const double criticalNgRatePercent = 5.0;
        int shiftTargetUnits = ResolveClampedShiftTargetMax();

        double shiftPct = Math.Clamp((stats.TotalScope * 100.0) / shiftTargetUnits, 0.0, 100.0);
        ShiftProgressPercent = Math.Round(shiftPct, 1);
        ShiftTargetText = _localization.Format("Kpi_ShiftTargetFormat", stats.TotalScope, shiftTargetUnits, ShiftProgressPercent);

        if (stats.ScopeNgRate >= criticalNgRatePercent || stats.AlarmPmnts.Count > 0)
        {
            KpiAlertLevel = _localization.Get("Kpi_AlertCritical");
            KpiHeroRateFg = "#EF4444";
        }
        else if (stats.ScopeNgRate >= warningNgRatePercent)
        {
            KpiAlertLevel = _localization.Get("Kpi_AlertWarning");
            KpiHeroRateFg = "#FBBF24";
        }
        else
        {
            KpiAlertLevel = _localization.Get("Kpi_AlertNormal");
            KpiHeroRateFg = "#10B981";
        }
    }

    public void ClearFilter()
    {
        bool chartFilterChanged = Chart.GroupFilter != PmntGroupFilter.All || Chart.DefectFilter != DefectFilterType.All;
        long refreshVersionBefore = _chartRefreshVersion;
        RunWithSuppressedFilterEvents(() =>
        {
            SelectedSourceIndex = 0;
            SelectedStatusIndex = 0;
            SelectedApiFilter = ApiResultFilter.All;
            SelectedDefectType = DefectFilterType.All;
            SearchPmnt = string.Empty;
            SearchPanel = string.Empty;
            SearchApiDefectCode = string.Empty;
            SetTimeFilterState(TimePresetFilter.None);
            Chart.GroupFilter = PmntGroupFilter.All;
            Chart.DefectFilter = DefectFilterType.All;
        });

        SetStatusLoc("Status_ClearedFilter", "#38BDF8");
        ApplyFilter();
        if (chartFilterChanged && _chartRefreshVersion == refreshVersionBefore)
        {
            OnChartFilterChanged(Chart, EventArgs.Empty);
        }
    }

    // --- Chart Interactions ---

    public void RequestChartRefresh()
    {
        _chartDirty = false;
        _chartRefreshVersion++;
        ChartRefreshRequested?.Invoke(this, EventArgs.Empty);
    }

    public void OnChartPmntClick(string? clickedPmnt)
    {
        if (string.IsNullOrWhiteSpace(clickedPmnt)) return;

        string currentPmnt = SearchPmnt.Trim();
        _suppressFilterEvents = true;
        try
        {
            SearchPmnt = string.Equals(currentPmnt, clickedPmnt, StringComparison.OrdinalIgnoreCase)
                ? string.Empty
                : clickedPmnt;
        }
        finally
        {
            _suppressFilterEvents = false;
        }

        ApplyFilter();

        if (string.IsNullOrEmpty(SearchPmnt))
        {
            SetStatusLoc("Status_ChartClearedPmnt", "#38BDF8");
        }
        else
        {
            SetStatusLoc("Status_ChartFilteringPmntFormat", "#3B82F6", clickedPmnt);
        }
    }

    public void OnChartPmntRightClick(string? clickedPmnt)
    {
        if (string.IsNullOrWhiteSpace(clickedPmnt)) return;

        _suppressFilterEvents = true;
        try
        {
            SearchPmnt = clickedPmnt;
        }
        finally
        {
            _suppressFilterEvents = false;
        }

        SelectedTabIndex = 0;
        ApplyFilter();
        SetStatusLoc("Status_ChartSwitchedLogFormat", "#38BDF8", clickedPmnt);
    }

    private void OnDisplayListReplaced(object? sender, EventArgs e)
    {
        DisplayList = DisplayState.DisplayList;
    }

    private void OnChartFilterChanged(object? sender, EventArgs e)
    {
        if (_suppressFilterEvents || _isUpdatingMetrics) return;
        _lastRenderedChartMode = Chart.DisplayMode;
        if (Chart.DisplayMode != ChartDisplayMode.SpcHistogram)
        {
            CancelActiveSpcMesLoad();
        }

        if (IsErrorTrendChartActive())
        {
            if (Chart.DisplayMode == ChartDisplayMode.SpcHistogram)
            {
                TriggerSpcMesLoadIfNeeded(DisplayState.ScopeUnits);
            }
            RequestChartRefresh();
        }
        else
        {
            _chartDirty = true;
        }
    }

    private void OnFilterDebounceTimerTick(object? sender, EventArgs e)
    {
        _filterDebounceTimer?.Stop();
        ApplyFilter();
    }
}

