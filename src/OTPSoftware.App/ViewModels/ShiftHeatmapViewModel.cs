namespace OTPSoftware.App.ViewModels;

using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using OTPSoftware.App.Interfaces;
using OTPSoftware.App.Services;
using OTPSoftware.Core.Display;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;
using OTPSoftware.Core.Services;

/// <summary>
/// Standalone ViewModel for the modeless AOI Shift Defect Heatmap window.
/// Aggregates live-filtered NG scope panels across a 32x18 grid, supports 5-facet filtering,
/// spatial cell/marquee drill-down, live selected-panel crosshair preview, and launching View Details
/// for a selected hotspot panel. Uses C# 14 <c>field</c> contextual keyword in property setters.
/// </summary>
public sealed class ShiftHeatmapViewModel : ViewModelBase, IDisposable
{
    public const double MinZoom = 1.0;
    public const double MaxZoom = 8.0;
    private const int OffloadPanelThreshold = 500;

    private readonly IAoiDefectDictionaryService _defectDictionary;
    private readonly ILocalizationService _localization;
    private readonly AoiSpatialHeatmapBuilder _heatmapBuilder;
    private readonly Func<DisplayRowViewModel, Task>? _inspectPanelAsync;

    private IReadOnlyList<DisplayRowViewModel> _allScopeNgItems;
    private (int Col, int Row)? _activeSpatialCell;
    private bool _hasPendingFullRebuild;
    private bool _hasPendingSpatialOverride;
    private SpatialSelectionTarget? _pendingSpatialTarget;
    private bool _suppressHeatmapRebuild;
    private bool _isSyncingFilterOptions;
    private volatile bool _disposed;
    private int _rebuildGeneration;
    private CancellationTokenSource? _rebuildCts;
    private Task _activeRebuildTask = Task.CompletedTask;

    internal Dispatcher? UiDispatcherOverride { get; set; }
    internal Task ActiveRebuildTask => _activeRebuildTask;
    internal Action? BeforePass2InRebuildForTest { get; set; }

    public ShiftHeatmapViewModel(
        IReadOnlyList<DisplayRowViewModel> initialScopeNgItems,
        IAoiDefectDictionaryService? defectDictionary = null,
        ILocalizationService? localizationService = null,
        Func<DisplayRowViewModel, Task>? inspectPanelAsync = null,
        Dispatcher? uiDispatcher = null)
    {
        _allScopeNgItems = initialScopeNgItems ?? [];
        _defectDictionary = defectDictionary ?? AoiDefectDictionaryService.Default;
        _localization = localizationService ?? LocalizationService.Default;
        _heatmapBuilder = new AoiSpatialHeatmapBuilder(_defectDictionary);
        _inspectPanelAsync = inspectPanelAsync;
        UiDispatcherOverride = uiDispatcher;

        ZoomInCommand = new RelayCommand(() => ZoomBy(1.25));
        ZoomOutCommand = new RelayCommand(() => ZoomBy(1.0 / 1.25));
        ResetZoomCommand = new RelayCommand(ResetZoom);
        ResetHeatmapFiltersCommand = new RelayCommand(ResetHeatmapFilters);
        SetSortModeCommand = new RelayCommand(ExecuteSetSortMode);
        ClearSpatialFilterCommand = new RelayCommand(ClearSpatialFilter, () => HasSpatialFilter);
        SelectHeatmapCellCommand = new RelayCommand(param => SelectHeatmapCell(param as AoiHeatmapCell));
        SelectHeatmapRegionCommand = new RelayCommand(param =>
        {
            if (param is NormalizedRect rect)
            {
                SelectHeatmapRegion(rect);
            }
        });
        InspectHotspotPanelCommand = new AsyncRelayCommand(
            param => InspectHotspotPanelAsync(param as AoiHotspotPanelRowViewModel ?? SelectedHotspotPanel),
            param => !_disposed && _inspectPanelAsync is not null && (param is AoiHotspotPanelRowViewModel || SelectedHotspotPanel is not null),
            onError: ex => ErrorLoggerService.Default.LogException(ex, "ShiftHeatmapViewModel.InspectHotspotPanelCommand"));
        CloseCommand = new RelayCommand(() => RequestClose?.Invoke());

        RebuildHeatmap();

        LanguageChangedEventManager.AddHandler(_localization, OnLanguageChanged);
    }

    public event Action? RequestClose;

    public event EventHandler? ZoomChanged;

    public event EventHandler? ResetZoomRequested;

    public event EventHandler? Disposed;

    public ILocalizationService Localization => _localization;

    public bool IsDisposed => _disposed;

    public double ZoomFactor
    {
        get => field;
        set
        {
            double clamped = Math.Clamp(value, MinZoom, MaxZoom);
            if (Math.Abs(field - clamped) > 0.0001)
            {
                field = clamped;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ZoomText));
                ZoomChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    } = MinZoom;

    public string ZoomText => $"{(int)Math.Round(ZoomFactor * 100)}%";

    public void ZoomBy(double multiplier)
    {
        ZoomFactor = Math.Clamp(ZoomFactor * multiplier, MinZoom, MaxZoom);
    }

    public void ResetZoom()
    {
        ResetZoomRequested?.Invoke(this, EventArgs.Empty);
        bool changed = Math.Abs(ZoomFactor - MinZoom) > 0.0001;
        ZoomFactor = MinZoom;
        if (!changed)
        {
            ZoomChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public AoiSpatialHeatmapResult HeatmapResult
    {
        get => field;
        private set
        {
            if (!ReferenceEquals(field, value))
            {
                field = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasHeatmapData));
                OnPropertyChanged(nameof(HeatmapSummaryText));
                OnPropertyChanged(nameof(HeatmapPicAbnormalCount));
                OnPropertyChanged(nameof(HeatmapAlgAbnormalCount));
                OnPropertyChanged(nameof(HasAbnormalBadges));
                OnPropertyChanged(nameof(AbnormalBadgeText));
            }
        }
    } = AoiSpatialHeatmapResult.Empty;

    public bool HasHeatmapData => HeatmapResult.TotalPlottedDefects > 0;

    public bool ShowScatterOverlay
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

    public ObservableCollection<string> FilterMachines { get; } = [AoiHeatmapFilterSpec.AllValue];

    public string SelectedMachine
    {
        get => field;
        set => SetHeatmapFilterProperty(ref field, value);
    } = AoiHeatmapFilterSpec.AllValue;

    public ObservableCollection<string> FilterWorkStations { get; } = [AoiHeatmapFilterSpec.AllValue];

    public string SelectedWorkStation
    {
        get => field;
        set => SetHeatmapFilterProperty(ref field, value);
    } = AoiHeatmapFilterSpec.AllValue;

    public ObservableCollection<string> FilterCameras { get; } = [AoiHeatmapFilterSpec.AllValue];

    public string SelectedCamera
    {
        get => field;
        set => SetHeatmapFilterProperty(ref field, value);
    } = AoiHeatmapFilterSpec.AllValue;

    public ObservableCollection<string> FilterDefectNames { get; } = [AoiHeatmapFilterSpec.AllValue];

    public string SelectedDefectName
    {
        get => field;
        set => SetHeatmapFilterProperty(ref field, value);
    } = AoiHeatmapFilterSpec.AllValue;

    public ObservableCollection<string> FilterPicNames { get; } = [AoiHeatmapFilterSpec.AllValue];

    public string SelectedPicName
    {
        get => field;
        set => SetHeatmapFilterProperty(ref field, value);
    } = AoiHeatmapFilterSpec.AllValue;

    public AoiHeatmapSortMode SortMode
    {
        get => field;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsSortByHits));
                OnPropertyChanged(nameof(IsSortByLatest));
                OnPropertyChanged(nameof(CurrentHeatmapFilter));
                if (!_suppressHeatmapRebuild && !_disposed)
                {
                    RebuildHeatmap();
                }
            }
        }
    } = AoiHeatmapSortMode.MostHits;

    public bool IsSortByHits => SortMode == AoiHeatmapSortMode.MostHits;

    public bool IsSortByLatest => SortMode == AoiHeatmapSortMode.Latest;

    public AoiHeatmapFilterSpec CurrentHeatmapFilter => new()
    {
        Machine = SelectedMachine,
        WorkStation = SelectedWorkStation,
        CameraName = SelectedCamera,
        DefectName = SelectedDefectName,
        PicName = SelectedPicName,
        SortMode = SortMode
    };

    public string HeatmapSummaryText => _localization.Format(
        "MesDetail_HeatmapSummaryFormat",
        HeatmapResult.PlottedPanels,
        HeatmapResult.TotalPlottedDefects,
        HeatmapResult.HotspotCellCount);

    public int HeatmapPicAbnormalCount => HeatmapResult.PicAbnormalCount;

    public int HeatmapAlgAbnormalCount => HeatmapResult.AlgAbnormalCount;

    public bool HasAbnormalBadges =>
        HeatmapResult.PicAbnormalCount > 0 || HeatmapResult.AlgAbnormalCount > 0;

    public string AbnormalBadgeText
    {
        get
        {
            bool hasPic = HeatmapResult.PicAbnormalCount > 0;
            bool hasAlg = HeatmapResult.AlgAbnormalCount > 0;
            if (!hasPic && !hasAlg)
                return string.Empty;

            string? picCode = hasPic ? _defectDictionary.GetPicAbnormalCode(HeatmapResult.SinglePicAbnormalMachine) : null;
            string? algCode = hasAlg ? _defectDictionary.GetAlgAbnormalCode(HeatmapResult.SingleAlgAbnormalMachine) : null;

            if (hasPic && hasAlg)
            {
                return string.Concat(
                    _localization.Format("MesDetail_AbnormalPicBadgeFormat", picCode!, HeatmapResult.PicAbnormalCount),
                    " • ",
                    _localization.Format("MesDetail_AbnormalAlgBadgeFormat", algCode!, HeatmapResult.AlgAbnormalCount));
            }
            if (hasPic)
            {
                return _localization.Format("MesDetail_AbnormalPicBadgeFormat", picCode!, HeatmapResult.PicAbnormalCount);
            }
            return _localization.Format("MesDetail_AbnormalAlgBadgeFormat", algCode!, HeatmapResult.AlgAbnormalCount);
        }
    }

    public NormalizedRect? ActiveSpatialRegion
    {
        get => field;
        private set
        {
            if (!Nullable.Equals(field, value))
            {
                field = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasSpatialFilter));
                OnPropertyChanged(nameof(SpatialFilterChipText));
                (ClearSpatialFilterCommand as RelayCommand)?.RaiseCanExecuteChanged();
            }
        }
    }

    public bool HasSpatialFilter => ActiveSpatialRegion.HasValue;

    public int TotalMatchedHotspotPanels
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

    public string SpatialFilterChipText
    {
        get
        {
            if (ActiveSpatialRegion is not { } rect)
                return string.Empty;

            int shownCount = MatchedHotspotPanels.Count;
            int totalCount = Math.Max(shownCount, TotalMatchedHotspotPanels);
            if (totalCount > shownCount)
            {
                return _localization.Format(
                    "MesDetail_SpatialChipCappedFormat",
                    rect.ToPanelCoordinateLabel(),
                    totalCount,
                    shownCount);
            }

            return _localization.Format(
                "MesDetail_SpatialChipFormat",
                rect.ToPanelCoordinateLabel(),
                shownCount);
        }
    }

    public ObservableCollection<AoiHotspotPanelRowViewModel> MatchedHotspotPanels
    {
        get => field;
        private set
        {
            if (!ReferenceEquals(field, value))
            {
                field = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(SpatialFilterChipText));
            }
        }
    } = [];

    public AoiHotspotPanelRowViewModel? SelectedHotspotPanel
    {
        get => field;
        set
        {
            if (!ReferenceEquals(field, value))
            {
                field = value;
                OnPropertyChanged();
                RebuildSelectedPanelDefectRows();
                (InspectHotspotPanelCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
            }
        }
    }

    public ObservableCollection<AoiDefectRowViewModel> SelectedPanelDefectRows
    {
        get => field;
        private set { if (!ReferenceEquals(field, value)) { field = value; OnPropertyChanged(); } }
    } = [];

    public ICommand ZoomInCommand { get; }

    public ICommand ZoomOutCommand { get; }

    public ICommand ResetZoomCommand { get; }

    public ICommand ResetHeatmapFiltersCommand { get; }

    public ICommand SetSortModeCommand { get; }

    public ICommand ClearSpatialFilterCommand { get; }

    public ICommand SelectHeatmapCellCommand { get; }

    public ICommand SelectHeatmapRegionCommand { get; }

    public ICommand InspectHotspotPanelCommand { get; }

    public ICommand CloseCommand { get; }

    public void UpdateScopeItems(IReadOnlyList<DisplayRowViewModel> scopeNgItems)
    {
        if (_disposed)
            return;

        _allScopeNgItems = scopeNgItems ?? [];
        RebuildHeatmap();
    }

    private void SetHeatmapFilterProperty(
        ref string backingField,
        string? value,
        [System.Runtime.CompilerServices.CallerMemberName] string? propertyName = null)
    {
        if (_isSyncingFilterOptions && string.IsNullOrWhiteSpace(value))
            return;

        string normalized = string.IsNullOrWhiteSpace(value) ? AoiHeatmapFilterSpec.AllValue : value.Trim();
        if (!string.Equals(backingField, normalized, StringComparison.Ordinal))
        {
            backingField = normalized;
            OnPropertyChanged(propertyName);
            OnPropertyChanged(nameof(CurrentHeatmapFilter));
            if (!_suppressHeatmapRebuild && !_disposed)
            {
                RebuildHeatmap();
            }
        }
    }

    private void ExecuteSetSortMode(object? parameter)
    {
        if (_disposed)
            return;

        AoiHeatmapSortMode? target = parameter switch
        {
            AoiHeatmapSortMode mode when Enum.IsDefined(mode) => mode,
            int intVal when Enum.IsDefined((AoiHeatmapSortMode)intVal) => (AoiHeatmapSortMode)intVal,
            string s => ParseSortModeString(s),
            _ => null
        };

        if (target.HasValue)
        {
            SortMode = target.Value;
        }
    }

    private static AoiHeatmapSortMode? ParseSortModeString(string raw)
    {
        string trimmed = raw.Trim();
        if (string.Equals(trimmed, "0", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "Hits", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "MostHits", StringComparison.OrdinalIgnoreCase))
        {
            return AoiHeatmapSortMode.MostHits;
        }

        if (string.Equals(trimmed, "1", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "Latest", StringComparison.OrdinalIgnoreCase))
        {
            return AoiHeatmapSortMode.Latest;
        }

        return null;
    }

    private void ResetHeatmapFilters()
    {
        _suppressHeatmapRebuild = true;
        try
        {
            SelectedMachine = AoiHeatmapFilterSpec.AllValue;
            SelectedWorkStation = AoiHeatmapFilterSpec.AllValue;
            SelectedCamera = AoiHeatmapFilterSpec.AllValue;
            SelectedDefectName = AoiHeatmapFilterSpec.AllValue;
            SelectedPicName = AoiHeatmapFilterSpec.AllValue;
        }
        finally
        {
            _suppressHeatmapRebuild = false;
        }

        if (!_disposed)
        {
            RebuildHeatmap();
        }
    }

    private sealed record SpatialSelectionTarget(NormalizedRect Region, (int Col, int Row)? Cell);

    private sealed record HeatmapBuildPayload(
        AoiSpatialHeatmapResult? Result,
        IReadOnlyList<AoiHeatmapPanelHit> Hits,
        int TotalMatchedPanels,
        (int Col, int Row)? AppliedCell,
        NormalizedRect? AppliedRegion,
        bool ApplySpatialState,
        bool PreserveSelection);

    private void GetEffectiveSpatialTarget(
        out bool hasSpatial,
        out (int Col, int Row)? activeCell,
        out NormalizedRect? activeRegion)
    {
        if (_hasPendingSpatialOverride)
        {
            if (_pendingSpatialTarget is { } pending)
            {
                hasSpatial = true;
                activeCell = pending.Cell;
                activeRegion = pending.Region;
            }
            else
            {
                hasSpatial = false;
                activeCell = null;
                activeRegion = null;
            }
            return;
        }

        hasSpatial = HasSpatialFilter;
        activeCell = _activeSpatialCell;
        activeRegion = ActiveSpatialRegion;
    }

    private void RebuildHeatmap()
    {
        if (_disposed)
            return;

        _hasPendingFullRebuild = true;
        GetEffectiveSpatialTarget(out bool hasSpatialFilter, out var activeCell, out var activeRegion);

        ExecuteHeatmapOperation(
            includeFullBuild: true,
            hasSpatialFilter: hasSpatialFilter,
            activeCell: activeCell,
            activeRegion: activeRegion,
            preserveSelection: true);
    }

    private void ExecuteHeatmapOperation(
        bool includeFullBuild,
        bool hasSpatialFilter,
        (int Col, int Row)? activeCell,
        NormalizedRect? activeRegion,
        bool preserveSelection)
    {
        var filter = CurrentHeatmapFilter;
        int gridColumns = HeatmapResult.Columns;
        int gridRows = HeatmapResult.Rows;
        AoiHeatmapPanelSnapshot[] itemsSnapshot = AoiSpatialHeatmapBuilder.CreateSnapshots(_allScopeNgItems);

        var dispatcher = UiDispatcherOverride ?? Application.Current?.Dispatcher;
        if (dispatcher is null || _allScopeNgItems.Count <= OffloadPanelThreshold)
        {
            CancelPendingRebuild();
            var payload = ComputeHeatmapBuild(
                itemsSnapshot,
                filter,
                includeFullBuild,
                hasSpatialFilter,
                activeCell,
                activeRegion,
                gridColumns,
                gridRows,
                preserveSelection,
                CancellationToken.None);
            ApplyRebuiltHeatmap(payload);
            _activeRebuildTask = Task.CompletedTask;
            return;
        }

        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
        {
            CancelPendingRebuild();
            return;
        }

        int gen = Interlocked.Increment(ref _rebuildGeneration);
        var localCts = new CancellationTokenSource();
        var prevCts = Interlocked.Exchange(ref _rebuildCts, localCts);
        CancelCtsOnlySafe(prevCts);
        CancellationToken token = localCts.Token;

        _activeRebuildTask = RebuildHeatmapOffloadedAsync(
            gen,
            localCts,
            token,
            itemsSnapshot,
            filter,
            includeFullBuild,
            hasSpatialFilter,
            activeCell,
            activeRegion,
            gridColumns,
            gridRows,
            preserveSelection,
            dispatcher);
    }

    private HeatmapBuildPayload ComputeHeatmapBuild(
        IReadOnlyList<AoiHeatmapPanelSnapshot> items,
        AoiHeatmapFilterSpec filter,
        bool includeFullBuild,
        bool hasSpatialFilter,
        (int Col, int Row)? activeCell,
        NormalizedRect? activeRegion,
        int gridColumns,
        int gridRows,
        bool preserveSelection,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var dedupedItems = _heatmapBuilder.DeduplicatePanels(items);
        AoiSpatialHeatmapResult? result = null;
        if (includeFullBuild)
        {
            result = _heatmapBuilder.BuildDeduped(dedupedItems, filter);
            cancellationToken.ThrowIfCancellationRequested();
            BeforePass2InRebuildForTest?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
        }

        int effectiveColumns = result?.Columns ?? gridColumns;
        int effectiveRows = result?.Rows ?? gridRows;

        if (hasSpatialFilter)
        {
            AoiHeatmapPanelMatchResult spatialMatch = activeCell is { } cellCoord
                ? _heatmapBuilder.FilterPanelsByCellWithTotalDeduped(dedupedItems, filter, cellCoord.Col, cellCoord.Row, effectiveColumns, effectiveRows)
                : _heatmapBuilder.FilterPanelsByRegionWithTotalDeduped(dedupedItems, filter, activeRegion!.Value, columns: effectiveColumns, rows: effectiveRows);

            if (spatialMatch.Hits.Count > 0)
            {
                return new HeatmapBuildPayload(
                    Result: result,
                    Hits: spatialMatch.Hits,
                    TotalMatchedPanels: spatialMatch.TotalMatchedPanels,
                    AppliedCell: activeCell,
                    AppliedRegion: activeRegion,
                    ApplySpatialState: true,
                    PreserveSelection: preserveSelection);
            }

            if (!includeFullBuild)
            {
                return new HeatmapBuildPayload(
                    Result: null,
                    Hits: [],
                    TotalMatchedPanels: 0,
                    AppliedCell: null,
                    AppliedRegion: null,
                    ApplySpatialState: false,
                    PreserveSelection: preserveSelection);
            }

            cancellationToken.ThrowIfCancellationRequested();
            var fallbackTop = _heatmapBuilder.GetTopPanelsInFilterWithTotalDeduped(dedupedItems, filter, columns: effectiveColumns, rows: effectiveRows);
            return new HeatmapBuildPayload(
                Result: result,
                Hits: fallbackTop.Hits,
                TotalMatchedPanels: fallbackTop.TotalMatchedPanels,
                AppliedCell: null,
                AppliedRegion: null,
                ApplySpatialState: true,
                PreserveSelection: preserveSelection);
        }

        var topMatch = _heatmapBuilder.GetTopPanelsInFilterWithTotalDeduped(dedupedItems, filter, columns: effectiveColumns, rows: effectiveRows);
        return new HeatmapBuildPayload(
            Result: result,
            Hits: topMatch.Hits,
            TotalMatchedPanels: topMatch.TotalMatchedPanels,
            AppliedCell: null,
            AppliedRegion: null,
            ApplySpatialState: true,
            PreserveSelection: preserveSelection);
    }

    private async Task RebuildHeatmapOffloadedAsync(
        int generation,
        CancellationTokenSource localCts,
        CancellationToken token,
        AoiHeatmapPanelSnapshot[] itemsSnapshot,
        AoiHeatmapFilterSpec filter,
        bool includeFullBuild,
        bool hasSpatialFilter,
        (int Col, int Row)? activeCell,
        NormalizedRect? activeRegion,
        int gridColumns,
        int gridRows,
        bool preserveSelection,
        Dispatcher dispatcher)
    {
        try
        {
            var payload = await Task.Run(
                () => ComputeHeatmapBuild(
                    itemsSnapshot,
                    filter,
                    includeFullBuild,
                    hasSpatialFilter,
                    activeCell,
                    activeRegion,
                    gridColumns,
                    gridRows,
                    preserveSelection,
                    token),
                token).ConfigureAwait(false);

            if (_disposed || token.IsCancellationRequested || Volatile.Read(ref _rebuildGeneration) != generation)
                return;

            await dispatcher.InvokeAsync(() =>
            {
                if (_disposed || token.IsCancellationRequested || Volatile.Read(ref _rebuildGeneration) != generation)
                    return;

                if (includeFullBuild)
                {
                    _hasPendingFullRebuild = false;
                }
                _hasPendingSpatialOverride = false;
                _pendingSpatialTarget = null;

                ApplyRebuiltHeatmap(payload);
            }, DispatcherPriority.DataBind).Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (
            _disposed ||
            token.IsCancellationRequested ||
            Volatile.Read(ref _rebuildGeneration) != generation ||
            dispatcher.HasShutdownStarted ||
            dispatcher.HasShutdownFinished)
        {
        }
        catch (Exception ex)
        {
            ErrorLoggerService.Default.LogException(ex, "ShiftHeatmapViewModel.RebuildHeatmap");
        }
        finally
        {
            Interlocked.CompareExchange(ref _rebuildCts, null, localCts);
            localCts.Dispose();
        }
    }

    private void ApplyRebuiltHeatmap(HeatmapBuildPayload payload)
    {
        var liveSelectedRow = SelectedHotspotPanel?.Row;

        if (payload.Result is { } result)
        {
            HeatmapResult = result;

            _suppressHeatmapRebuild = true;
            try
            {
                _isSyncingFilterOptions = true;
                SyncFilterOptions(FilterMachines, result.Machines, SelectedMachine, nameof(SelectedMachine));
                SyncFilterOptions(FilterWorkStations, result.WorkStations, SelectedWorkStation, nameof(SelectedWorkStation));
                SyncFilterOptions(FilterCameras, result.Cameras, SelectedCamera, nameof(SelectedCamera));
                SyncFilterOptions(FilterDefectNames, result.DefectNames, SelectedDefectName, nameof(SelectedDefectName));
                SyncFilterOptions(FilterPicNames, result.PicNames, SelectedPicName, nameof(SelectedPicName));
            }
            finally
            {
                _isSyncingFilterOptions = false;
                _suppressHeatmapRebuild = false;
            }
        }

        if (!payload.ApplySpatialState)
            return;

        _activeSpatialCell = payload.AppliedCell;
        TotalMatchedHotspotPanels = payload.TotalMatchedPanels;

        UpdateHotspotPanelsCollection(payload.Hits);

        ActiveSpatialRegion = payload.AppliedRegion;

        if (payload.PreserveSelection)
        {
            RestoreSelectedHotspotPanel(liveSelectedRow);
        }
        else
        {
            SelectedHotspotPanel = MatchedHotspotPanels.Count > 0 ? MatchedHotspotPanels[0] : null;
        }
    }

    private bool CancelPendingRebuild()
    {
        _hasPendingFullRebuild = false;
        _hasPendingSpatialOverride = false;
        _pendingSpatialTarget = null;
        Interlocked.Increment(ref _rebuildGeneration);
        var prevCts = Interlocked.Exchange(ref _rebuildCts, null);
        if (prevCts is null)
            return false;

        CancelCtsOnlySafe(prevCts);
        return true;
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

    private void SyncFilterOptions(
        ObservableCollection<string> target,
        IReadOnlyList<string> dynamicOptions,
        string selectedValue,
        string selectedPropertyName)
    {
        var desired = new List<string>(dynamicOptions.Count + 2)
        {
            AoiHeatmapFilterSpec.AllValue
        };

        for (int i = 0; i < dynamicOptions.Count; i++)
        {
            string opt = dynamicOptions[i];
            if (!string.IsNullOrWhiteSpace(opt) &&
                !desired.Contains(opt, StringComparer.OrdinalIgnoreCase))
            {
                desired.Add(opt);
            }
        }

        if (!AoiHeatmapFilterSpec.IsUnfiltered(selectedValue))
        {
            int caseMatchIdx = -1;
            for (int i = 0; i < desired.Count; i++)
            {
                if (string.Equals(desired[i], selectedValue, StringComparison.OrdinalIgnoreCase))
                {
                    caseMatchIdx = i;
                    break;
                }
            }

            if (caseMatchIdx < 0)
            {
                desired.Add(selectedValue);
            }
            else if (!string.Equals(desired[caseMatchIdx], selectedValue, StringComparison.Ordinal))
            {
                desired[caseMatchIdx] = selectedValue;
            }
        }

        if (desired.Count == target.Count)
        {
            bool identical = true;
            for (int i = 0; i < desired.Count; i++)
            {
                if (!string.Equals(desired[i], target[i], StringComparison.Ordinal))
                {
                    identical = false;
                    break;
                }
            }
            if (identical)
                return;
        }

        for (int i = target.Count - 1; i >= 0; i--)
        {
            if (!desired.Contains(target[i], StringComparer.Ordinal))
            {
                target.RemoveAt(i);
            }
        }

        for (int i = 0; i < desired.Count; i++)
        {
            string item = desired[i];
            int existingIdx = -1;
            for (int j = i; j < target.Count; j++)
            {
                if (string.Equals(target[j], item, StringComparison.Ordinal))
                {
                    existingIdx = j;
                    break;
                }
            }

            if (existingIdx < 0)
            {
                target.Insert(i, item);
            }
            else if (existingIdx != i)
            {
                target.Move(existingIdx, i);
            }
        }

        OnPropertyChanged(selectedPropertyName);
    }

    private void SelectHeatmapCell(AoiHeatmapCell? cell)
    {
        if (_disposed || cell is null || cell.PanelCount <= 0)
            return;

        _hasPendingSpatialOverride = true;
        _pendingSpatialTarget = new SpatialSelectionTarget(cell.NormalizedBounds, (cell.Col, cell.Row));

        ExecuteHeatmapOperation(
            includeFullBuild: _hasPendingFullRebuild,
            hasSpatialFilter: true,
            activeCell: (cell.Col, cell.Row),
            activeRegion: cell.NormalizedBounds,
            preserveSelection: false);
    }

    private void SelectHeatmapRegion(NormalizedRect region)
    {
        if (_disposed)
            return;

        _hasPendingSpatialOverride = true;
        _pendingSpatialTarget = new SpatialSelectionTarget(region, null);

        ExecuteHeatmapOperation(
            includeFullBuild: _hasPendingFullRebuild,
            hasSpatialFilter: true,
            activeCell: null,
            activeRegion: region,
            preserveSelection: false);
    }

    private void ClearSpatialFilter()
    {
        if (_disposed)
            return;

        _hasPendingSpatialOverride = true;
        _pendingSpatialTarget = null;

        ExecuteHeatmapOperation(
            includeFullBuild: _hasPendingFullRebuild,
            hasSpatialFilter: false,
            activeCell: null,
            activeRegion: null,
            preserveSelection: true);
    }

    private void UpdateHotspotPanelsCollection(IReadOnlyList<AoiHeatmapPanelHit> hits)
    {
        var rows = new ObservableCollection<AoiHotspotPanelRowViewModel>();
        for (int i = 0; i < hits.Count; i++)
        {
            rows.Add(new AoiHotspotPanelRowViewModel(i + 1, hits[i]));
        }
        MatchedHotspotPanels = rows;
    }

    private void RestoreSelectedHotspotPanel(DisplayRowViewModel? previousRow)
    {
        if (MatchedHotspotPanels.Count == 0)
        {
            SelectedHotspotPanel = null;
            return;
        }

        if (previousRow is not null)
        {
            for (int i = 0; i < MatchedHotspotPanels.Count; i++)
            {
                var candidate = MatchedHotspotPanels[i];
                if (ReferenceEquals(candidate.Row, previousRow) ||
                    (string.Equals(candidate.PanelName, previousRow.PanelName, StringComparison.OrdinalIgnoreCase) &&
                     string.Equals(candidate.Row.Source, previousRow.Source, StringComparison.OrdinalIgnoreCase) &&
                     candidate.Row.Timestamp == previousRow.Timestamp))
                {
                    SelectedHotspotPanel = candidate;
                    return;
                }
            }
        }

        SelectedHotspotPanel = MatchedHotspotPanels[0];
    }

    private void RebuildSelectedPanelDefectRows()
    {
        var row = SelectedHotspotPanel?.Row;
        SelectedPanelDefectRows = row is null
            ? []
            : AoiSpatialPalette.BuildSortedDefectRows(row, null, _defectDictionary, _localization, out _);
    }

    private async Task InspectHotspotPanelAsync(AoiHotspotPanelRowViewModel? panelRow)
    {
        if (_disposed || panelRow is null || _inspectPanelAsync is null)
            return;

        SelectedHotspotPanel = panelRow;
        await _inspectPanelAsync(panelRow.Row);
    }

    private void OnLanguageChanged(object? sender, LanguageChangedEventArgs e)
    {
        foreach (var row in SelectedPanelDefectRows)
        {
            row.RefreshLocalization(_localization);
        }

        OnPropertyChanged(nameof(HeatmapSummaryText));
        OnPropertyChanged(nameof(SpatialFilterChipText));
        OnPropertyChanged(nameof(HasAbnormalBadges));
        OnPropertyChanged(nameof(AbnormalBadgeText));
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        CancelPendingRebuild();
        LanguageChangedEventManager.RemoveHandler(_localization, OnLanguageChanged);
        (InspectHotspotPanelCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        Disposed?.Invoke(this, EventArgs.Empty);
    }
}
