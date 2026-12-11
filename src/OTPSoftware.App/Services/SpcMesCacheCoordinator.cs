namespace OTPSoftware.App.Services;

using System.IO;
using OTPSoftware.Core.Models;

/// <summary>
/// Coordinates bounded SPC MES bulk extraction, epoch/invalidation versioning,
/// request coalescing, cancellation, and O(1) UI render memoization.
/// </summary>
internal sealed class SpcMesCacheCoordinator : IDisposable
{
    internal static readonly TimeSpan FailureCooldown = TimeSpan.FromSeconds(10);

    private sealed record SpcMesScopePlan(
        long Epoch,
        string CacheKey,
        DateTime? StartTime,
        DateTime? EndTime,
        long StartTicks,
        long EndTicks,
        IReadOnlyList<string> SourceGroupKeys,
        IReadOnlyList<SpcMachineCandidateGroup> CandidateGroups);

    private struct MachineCoverageStats
    {
        public int Total;
        public int Embedded;
        public int GroupATotal;
        public int GroupAEmbedded;
        public int GroupBTotal;
        public int GroupBEmbedded;
        public int GroupOtherTotal;
        public int GroupOtherEmbedded;

        public void Record(string? pmnt, bool isEmbedded)
        {
            Total++;
            if (isEmbedded) Embedded++;

            string trimmedPmnt = string.IsNullOrWhiteSpace(pmnt) ? string.Empty : pmnt.Trim();
            if (trimmedPmnt.EndsWith("A", StringComparison.OrdinalIgnoreCase))
            {
                GroupATotal++;
                if (isEmbedded) GroupAEmbedded++;
            }
            else if (trimmedPmnt.EndsWith("B", StringComparison.OrdinalIgnoreCase))
            {
                GroupBTotal++;
                if (isEmbedded) GroupBEmbedded++;
            }
            else
            {
                GroupOtherTotal++;
                if (isEmbedded) GroupOtherEmbedded++;
            }
        }

        public readonly bool MeetsZeroSmbCoverageGate() =>
            Total > 0 &&
            MeetsThreshold(Total, Embedded) &&
            (GroupATotal == 0 || MeetsThreshold(GroupATotal, GroupAEmbedded)) &&
            (GroupBTotal == 0 || MeetsThreshold(GroupBTotal, GroupBEmbedded)) &&
            (GroupOtherTotal == 0 || MeetsThreshold(GroupOtherTotal, GroupOtherEmbedded));

        private static bool MeetsThreshold(int total, int embedded) =>
            (total - embedded) <= 2 && (embedded * 100L) >= (99L * total);
    }

    private readonly BackgroundMonitorService _backgroundMonitor;
    private readonly ErrorLoggerService _errorLogger;
    private readonly TuningOptions _tuning;
    private readonly string _appRootDir;
    private readonly Func<string, IReadOnlyList<string>> _getMachineMesLogCandidates;
    private readonly Func<IReadOnlyList<(string Name, bool Enabled)>> _getMachinesSnapshot;
    private readonly Func<int> _getSelectedSourceIndex;
    private readonly Func<DateTime?> _getSelectedStartDateTime;
    private readonly Func<DateTime?> _getSelectedEndDateTime;
    private readonly Func<IReadOnlyList<UnitRecord>> _getDisplayScopeUnits;
    private readonly Func<string?> _getDisplayScopeSig;
    private readonly Func<int> _getAllUnitsCount;
    private readonly Func<bool> _isSpcHistogramViewActive;
    private readonly Func<bool> _hasDirectChartMesData;
    private readonly Action _requestChartRefresh;
    private readonly Func<string, bool>? _isUnloadHealthyForMachine;
    private readonly Action<bool>? _onLoadingStateChanged;
    private readonly TimeProvider _timeProvider;

    private readonly Lock _spcMesCacheLock = new();
    private readonly Lock _loadingNotifyLock = new();
    private IReadOnlyList<MesPanelDetailRecord> _cachedSpcMesRecords = [];
    private string? _cachedSpcMesKey;
    private long _cachedSpcEpoch = -1;
    private long _cachedSpcStartTicks = long.MinValue;
    private long _cachedSpcEndTicks = long.MinValue;
    private long _cachedSpcDataVersion;
    private HashSet<string>? _cachedSpcSourceGroupKeys;
    private long _spcMesCacheEpoch;
    private long _spcMesInvalidationVersion;
    private long _spcMesConfigVersion;
    private bool _spcMesCacheStale = true;
    private CancellationTokenSource? _spcMesLoadCts;
    private long _spcMesLoadGeneration;
    private string? _inflightSpcMesKey;
    private long _inflightSpcInvalidationVersion = -1;
    private bool _hasPendingTrailingRefresh;
    private SpcMesScopePlan? _pendingTrailingPlan;
    private Task _activeSpcMesLoadTask = Task.CompletedTask;
    private IReadOnlyList<UnitRecord>? _lastSpcResolveScopeRef;
    private int _lastSpcResolveScopeCount = -1;
    private string? _lastSpcResolveScopeSig;
    private int _lastSpcResolveSourceIndex = -1;
    private long _lastSpcResolveStartTicks = long.MinValue;
    private long _lastSpcResolveEndTicks = long.MinValue;
    private long _lastSpcResolveConfigVersion = -1;
    private long _lastSpcResolveEpoch = -1;
    private long _lastSpcResolveDataVersion = -1;
    private IReadOnlyList<MesPanelDetailRecord>? _lastSpcResolveRecords;
    private Dictionary<string, IReadOnlyList<string>>? _machineMesCandidatesCache;
    private long _machineMesCandidatesCacheVersion = -1;
    private int _machineMesCandidatesRowCount = -1;
    private bool _isLoading;
    private bool _lastNotifiedLoading;
    private string? _lastFailureKey;
    private DateTimeOffset _lastFailureUntilUtc = DateTimeOffset.MinValue;
    private bool _disposed;

    public SpcMesCacheCoordinator(
        BackgroundMonitorService backgroundMonitor,
        ErrorLoggerService errorLogger,
        TuningOptions tuning,
        string appRootDir,
        Func<string, IReadOnlyList<string>> getMachineMesLogCandidates,
        Func<IReadOnlyList<(string Name, bool Enabled)>> getMachinesSnapshot,
        Func<int> getSelectedSourceIndex,
        Func<DateTime?> getSelectedStartDateTime,
        Func<DateTime?> getSelectedEndDateTime,
        Func<IReadOnlyList<UnitRecord>> getDisplayScopeUnits,
        Func<string?> getDisplayScopeSig,
        Func<int> getAllUnitsCount,
        Func<bool> isSpcHistogramViewActive,
        Func<bool> hasDirectChartMesData,
        Action requestChartRefresh,
        Func<string, bool>? isUnloadHealthyForMachine = null,
        Action<bool>? onLoadingStateChanged = null,
        TimeProvider? timeProvider = null)
    {
        _backgroundMonitor = backgroundMonitor ?? throw new ArgumentNullException(nameof(backgroundMonitor));
        _errorLogger = errorLogger ?? throw new ArgumentNullException(nameof(errorLogger));
        _tuning = tuning ?? throw new ArgumentNullException(nameof(tuning));
        _appRootDir = appRootDir ?? string.Empty;
        _getMachineMesLogCandidates = getMachineMesLogCandidates ?? throw new ArgumentNullException(nameof(getMachineMesLogCandidates));
        _getMachinesSnapshot = getMachinesSnapshot ?? throw new ArgumentNullException(nameof(getMachinesSnapshot));
        _getSelectedSourceIndex = getSelectedSourceIndex ?? throw new ArgumentNullException(nameof(getSelectedSourceIndex));
        _getSelectedStartDateTime = getSelectedStartDateTime ?? throw new ArgumentNullException(nameof(getSelectedStartDateTime));
        _getSelectedEndDateTime = getSelectedEndDateTime ?? throw new ArgumentNullException(nameof(getSelectedEndDateTime));
        _getDisplayScopeUnits = getDisplayScopeUnits ?? throw new ArgumentNullException(nameof(getDisplayScopeUnits));
        _getDisplayScopeSig = getDisplayScopeSig ?? throw new ArgumentNullException(nameof(getDisplayScopeSig));
        _getAllUnitsCount = getAllUnitsCount ?? throw new ArgumentNullException(nameof(getAllUnitsCount));
        _isSpcHistogramViewActive = isSpcHistogramViewActive ?? throw new ArgumentNullException(nameof(isSpcHistogramViewActive));
        _hasDirectChartMesData = hasDirectChartMesData ?? throw new ArgumentNullException(nameof(hasDirectChartMesData));
        _requestChartRefresh = requestChartRefresh ?? throw new ArgumentNullException(nameof(requestChartRefresh));
        _isUnloadHealthyForMachine = isUnloadHealthyForMachine;
        _onLoadingStateChanged = onLoadingStateChanged;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public bool IsLoading
    {
        get
        {
            lock (_spcMesCacheLock)
            {
                return _isLoading;
            }
        }
    }

    internal bool IsCacheLockHeldByCurrentThread => _spcMesCacheLock.IsHeldByCurrentThread;

    internal bool HasCachedRecords
    {
        get
        {
            lock (_spcMesCacheLock)
            {
                return _cachedSpcMesRecords.Count > 0 ||
                       _cachedSpcMesKey is not null ||
                       _lastSpcResolveRecords is { Count: > 0 };
            }
        }
    }

    public bool IsCacheStale()
    {
        lock (_spcMesCacheLock)
        {
            return _spcMesCacheStale;
        }
    }

    public void Invalidate(bool clearRecords)
    {
        CancellationTokenSource? ctsToCancel = null;
        bool loadingChanged = false;
        lock (_spcMesCacheLock)
        {
            _spcMesInvalidationVersion++;
            _spcMesCacheStale = true;

            if (clearRecords)
            {
                _spcMesConfigVersion++;
                ctsToCancel = ClearCachedRecordsLocked(out loadingChanged, clearCandidateCache: true);
            }
        }

        CancelCtsSafe(ctsToCancel);
        if (clearRecords)
        {
            _backgroundMonitor.ClearSpcScanCache();
        }
        if (loadingChanged)
        {
            NotifyLoadingStateSafe();
        }
    }

    internal void ReleaseCachedRecords()
    {
        CancellationTokenSource? ctsToCancel;
        bool loadingChanged;
        lock (_spcMesCacheLock)
        {
            _spcMesInvalidationVersion++;
            _spcMesCacheStale = true;
            ctsToCancel = ClearCachedRecordsLocked(out loadingChanged, clearCandidateCache: false);
        }

        CancelCtsSafe(ctsToCancel);
        _backgroundMonitor.ClearSpcScanCache();
        if (loadingChanged)
        {
            NotifyLoadingStateSafe();
        }
    }

    private CancellationTokenSource? ClearCachedRecordsLocked(out bool loadingChanged, bool clearCandidateCache)
    {
        _spcMesCacheEpoch++;
        var ctsToCancel = CancelInflightLoadStateLocked(out loadingChanged);
        _cachedSpcMesRecords = [];
        _cachedSpcMesKey = null;
        _cachedSpcEpoch = -1;
        _cachedSpcStartTicks = long.MinValue;
        _cachedSpcEndTicks = long.MinValue;
        _cachedSpcDataVersion++;
        _cachedSpcSourceGroupKeys = null;
        _lastFailureKey = null;
        _lastFailureUntilUtc = DateTimeOffset.MinValue;
        if (clearCandidateCache)
        {
            _machineMesCandidatesCache?.Clear();
        }
        ResetResolveMemoLocked();
        return ctsToCancel;
    }

    public void TriggerLoadIfNeeded(IReadOnlyList<UnitRecord>? scopeUnits = null)
    {
        if (Volatile.Read(ref _disposed))
        {
            return;
        }

        if (_hasDirectChartMesData() || _getAllUnitsCount() == 0 || scopeUnits is null || scopeUnits.Count == 0)
        {
            CancelActiveLoad();
            return;
        }

        _ = RefreshAsync(scopeUnits);
    }

    public Task WaitForActiveLoadAsync()
    {
        lock (_spcMesCacheLock)
        {
            return _activeSpcMesLoadTask;
        }
    }

    public Task RefreshAsync(IReadOnlyList<UnitRecord>? scopeUnits = null, bool forceRefresh = false)
    {
        if (Volatile.Read(ref _disposed))
        {
            return Task.CompletedTask;
        }

        SpcMesScopePlan plan = BuildScopePlan(scopeUnits);
        CancellationTokenSource? previousCts = null;
        CancellationTokenSource localCts;
        long generation;
        long invalidationVersion;
        bool loadingChanged = false;
        TaskCompletionSource activeTcs;

        for (int attempt = 0; attempt < 2; attempt++)
        {
            bool needRebuild = false;
            lock (_spcMesCacheLock)
            {
                if (_disposed)
                {
                    return Task.CompletedTask;
                }

                if (plan.Epoch != _spcMesCacheEpoch)
                {
                    if (attempt == 0)
                    {
                        needRebuild = true;
                    }
                    else
                    {
                        return Task.CompletedTask;
                    }
                }
                else
                {
                    if (!forceRefresh &&
                        !_spcMesCacheStale &&
                        string.Equals(_cachedSpcMesKey, plan.CacheKey, StringComparison.Ordinal))
                    {
                        if (_spcMesLoadCts is null &&
                            !_isLoading &&
                            string.IsNullOrEmpty(_inflightSpcMesKey) &&
                            !_hasPendingTrailingRefresh)
                        {
                            return Task.CompletedTask;
                        }

                        previousCts = CancelInflightLoadStateLocked(out loadingChanged);
                        goto CancelAndCompleteEmpty;
                    }

                    if (!string.IsNullOrEmpty(_inflightSpcMesKey) &&
                        string.Equals(_inflightSpcMesKey, plan.CacheKey, StringComparison.Ordinal) &&
                        !_activeSpcMesLoadTask.IsCompleted &&
                        _spcMesLoadCts is { IsCancellationRequested: false })
                    {
                        if (!forceRefresh && _inflightSpcInvalidationVersion == _spcMesInvalidationVersion)
                        {
                            return _activeSpcMesLoadTask;
                        }

                        // Coalesce into a trailing pass for the same scope instead of canceling/starving the active read.
                        _hasPendingTrailingRefresh = true;
                        _pendingTrailingPlan = plan;
                        return _activeSpcMesLoadTask;
                    }

                    if (plan.CandidateGroups.Count == 0)
                    {
                        previousCts = CancelInflightLoadStateLocked(out loadingChanged);
                        _cachedSpcMesRecords = [];
                        _cachedSpcMesKey = plan.CacheKey;
                        _cachedSpcEpoch = plan.Epoch;
                        _cachedSpcStartTicks = plan.StartTicks;
                        _cachedSpcEndTicks = plan.EndTicks;
                        _cachedSpcDataVersion++;
                        _cachedSpcSourceGroupKeys = new HashSet<string>(plan.SourceGroupKeys, StringComparer.OrdinalIgnoreCase);
                        _spcMesCacheStale = false;
                        ResetResolveMemoLocked();
                        goto CancelAndCompleteEmpty;
                    }

                    if (!forceRefresh &&
                        _lastFailureUntilUtc != DateTimeOffset.MinValue &&
                        string.Equals(_lastFailureKey, plan.CacheKey, StringComparison.Ordinal) &&
                        _timeProvider.GetUtcNow() < _lastFailureUntilUtc)
                    {
                        return Task.CompletedTask;
                    }

                    _spcMesLoadGeneration++;
                    generation = _spcMesLoadGeneration;
                    invalidationVersion = _spcMesInvalidationVersion;
                    previousCts = _spcMesLoadCts;
                    localCts = new CancellationTokenSource();
                    _spcMesLoadCts = localCts;
                    _inflightSpcMesKey = plan.CacheKey;
                    _inflightSpcInvalidationVersion = invalidationVersion;
                    _hasPendingTrailingRefresh = false;
                    _pendingTrailingPlan = null;
                    activeTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    _activeSpcMesLoadTask = activeTcs.Task;
                    loadingChanged = SetLoadingLocked(true);
                    goto StartExecution;
                }
            }

            if (needRebuild)
            {
                plan = BuildScopePlan(scopeUnits);
            }
        }

        return Task.CompletedTask;

    StartExecution:
        CancelCtsSafe(previousCts);
        if (loadingChanged)
        {
            NotifyLoadingStateSafe();
        }

        _ = ExecuteLoadAsync(plan, generation, invalidationVersion, localCts, activeTcs);
        return activeTcs.Task;

    CancelAndCompleteEmpty:
        CancelCtsSafe(previousCts);
        if (loadingChanged)
        {
            NotifyLoadingStateSafe();
        }
        return Task.CompletedTask;
    }

    public IReadOnlyList<MesPanelDetailRecord> ResolveForChartScope(IReadOnlyList<UnitRecord> scopeUnits)
    {
        if (Volatile.Read(ref _disposed))
        {
            return [];
        }

        if (scopeUnits is null || scopeUnits.Count == 0)
        {
            return [];
        }

        var displayScopeRef = _getDisplayScopeUnits();
        string? currentScopeSig = _getDisplayScopeSig();
        int currentSourceIndex = _getSelectedSourceIndex();
        bool isDisplayScopeRef = ReferenceEquals(scopeUnits, displayScopeRef);
        long currentStartTicks = _getSelectedStartDateTime()?.Ticks ?? long.MinValue;
        long currentEndTicks = _getSelectedEndDateTime()?.Ticks ?? long.MinValue;
        long configVersionBeforePlan;

        lock (_spcMesCacheLock)
        {
            if (_cachedSpcMesKey is null || _cachedSpcMesRecords.Count == 0)
            {
                return [];
            }

            if (isDisplayScopeRef &&
                ReferenceEquals(scopeUnits, _lastSpcResolveScopeRef) &&
                scopeUnits.Count == _lastSpcResolveScopeCount &&
                string.Equals(currentScopeSig, _lastSpcResolveScopeSig, StringComparison.Ordinal) &&
                currentSourceIndex == _lastSpcResolveSourceIndex &&
                currentStartTicks == _lastSpcResolveStartTicks &&
                currentEndTicks == _lastSpcResolveEndTicks &&
                _spcMesConfigVersion == _lastSpcResolveConfigVersion &&
                _spcMesCacheEpoch == _lastSpcResolveEpoch &&
                _cachedSpcDataVersion == _lastSpcResolveDataVersion &&
                _lastSpcResolveRecords is not null)
            {
                return _lastSpcResolveRecords;
            }

            configVersionBeforePlan = _spcMesConfigVersion;
        }

        var plan = BuildScopePlan(scopeUnits);

        lock (_spcMesCacheLock)
        {
            IReadOnlyList<MesPanelDetailRecord> resolved = [];

            if (string.Equals(_cachedSpcMesKey, plan.CacheKey, StringComparison.Ordinal))
            {
                resolved = _cachedSpcMesRecords;
            }
            else if (_cachedSpcEpoch == plan.Epoch &&
                     _cachedSpcStartTicks == plan.StartTicks &&
                     _cachedSpcEndTicks == plan.EndTicks &&
                     _cachedSpcSourceGroupKeys is { Count: > 0 } &&
                     plan.SourceGroupKeys.Count > 0)
            {
                bool allCovered = true;
                for (int i = 0; i < plan.SourceGroupKeys.Count; i++)
                {
                    if (!IsGroupKeyCovered(_cachedSpcSourceGroupKeys, plan.SourceGroupKeys[i]))
                    {
                        allCovered = false;
                        break;
                    }
                }

                if (allCovered)
                {
                    resolved = _cachedSpcMesRecords;
                }
            }

            if (isDisplayScopeRef &&
                plan.Epoch == _spcMesCacheEpoch &&
                configVersionBeforePlan == _spcMesConfigVersion)
            {
                _lastSpcResolveScopeRef = scopeUnits;
                _lastSpcResolveScopeCount = scopeUnits.Count;
                _lastSpcResolveScopeSig = currentScopeSig;
                _lastSpcResolveSourceIndex = currentSourceIndex;
                _lastSpcResolveStartTicks = plan.StartTicks;
                _lastSpcResolveEndTicks = plan.EndTicks;
                _lastSpcResolveConfigVersion = _spcMesConfigVersion;
                _lastSpcResolveEpoch = _spcMesCacheEpoch;
                _lastSpcResolveDataVersion = _cachedSpcDataVersion;
                _lastSpcResolveRecords = resolved;
            }

            return resolved;
        }
    }

    public void CancelActiveLoad()
    {
        CancellationTokenSource? cts;
        bool loadingChanged;
        lock (_spcMesCacheLock)
        {
            cts = CancelInflightLoadStateLocked(out loadingChanged);
        }

        CancelCtsSafe(cts);
        if (loadingChanged)
        {
            NotifyLoadingStateSafe();
        }
    }

    public void Dispose()
    {
        CancellationTokenSource? cts;
        bool loadingChanged;
        lock (_spcMesCacheLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            cts = CancelInflightLoadStateLocked(out loadingChanged);
        }

        // ExecuteLoadAsync's finally block retains sole ownership of disposing localCts, avoiding races.
        CancelCtsSafe(cts);
        if (loadingChanged)
        {
            NotifyLoadingStateSafe();
        }
    }

    private CancellationTokenSource? CancelInflightLoadStateLocked(out bool loadingChanged)
    {
        _spcMesLoadGeneration++;
        var cts = _spcMesLoadCts;
        _spcMesLoadCts = null;
        _inflightSpcMesKey = null;
        _inflightSpcInvalidationVersion = -1;
        _hasPendingTrailingRefresh = false;
        _pendingTrailingPlan = null;
        loadingChanged = SetLoadingLocked(false);
        return cts;
    }

    private IReadOnlyList<string> GetCachedMachineMesLogCandidates(string source, int rowCount)
    {
        lock (_spcMesCacheLock)
        {
            if (_machineMesCandidatesCache is not null &&
                _machineMesCandidatesCacheVersion == _spcMesConfigVersion &&
                _machineMesCandidatesRowCount == rowCount &&
                _machineMesCandidatesCache.TryGetValue(source, out var cached))
            {
                return cached;
            }
        }

        var candidates = _getMachineMesLogCandidates(source);
        lock (_spcMesCacheLock)
        {
            if (_machineMesCandidatesCache is null ||
                _machineMesCandidatesCacheVersion != _spcMesConfigVersion ||
                _machineMesCandidatesRowCount != rowCount)
            {
                _machineMesCandidatesCache = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
                _machineMesCandidatesCacheVersion = _spcMesConfigVersion;
                _machineMesCandidatesRowCount = rowCount;
            }
            _machineMesCandidatesCache[source] = candidates;
        }

        return candidates;
    }

    private static bool HasEmbeddedOtpValue(UnitRecord unit)
    {
        string? raw = unit.UnloadInfo?.OtpDefectValue;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        ReadOnlySpan<char> trimmed = raw.AsSpan().Trim();
        if (trimmed.IsEmpty ||
            trimmed.SequenceEqual("[]") ||
            trimmed.Equals("[Empty]", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("Empty", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return trimmed.IndexOfAny('=', ':') >= 0;
    }

    private SpcMesScopePlan BuildScopePlan(IReadOnlyList<UnitRecord>? scopeUnits)
    {
        long epoch;
        lock (_spcMesCacheLock)
        {
            epoch = _spcMesCacheEpoch;
        }

        var machines = _getMachinesSnapshot();
        int selectedSourceIndex = _getSelectedSourceIndex();
        var activeSources = new List<string>();
        var seenSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var coverageBySource = new Dictionary<string, MachineCoverageStats>(StringComparer.OrdinalIgnoreCase);

        if (scopeUnits is { Count: > 0 })
        {
            string? lastRawSource = null;
            string? lastTrimmedSource = null;

            for (int i = 0; i < scopeUnits.Count; i++)
            {
                var u = scopeUnits[i];
                if (u is null || string.IsNullOrWhiteSpace(u.Source))
                {
                    continue;
                }

                string raw = u.Source;
                if (!ReferenceEquals(raw, lastRawSource) && !string.Equals(raw, lastRawSource, StringComparison.Ordinal))
                {
                    lastRawSource = raw;
                    lastTrimmedSource = raw.Trim();
                    if (seenSources.Add(lastTrimmedSource))
                    {
                        activeSources.Add(lastTrimmedSource);
                    }
                }

                if (lastTrimmedSource is not null)
                {
                    coverageBySource.TryGetValue(lastTrimmedSource, out MachineCoverageStats stats);
                    stats.Record(u.Pmnt, HasEmbeddedOtpValue(u));
                    coverageBySource[lastTrimmedSource] = stats;
                }
            }
        }

        if (activeSources.Count == 0)
        {
            if (selectedSourceIndex > 0 && selectedSourceIndex - 1 < machines.Count)
            {
                string selected = machines[selectedSourceIndex - 1].Name;
                if (!string.IsNullOrWhiteSpace(selected) && seenSources.Add(selected))
                {
                    activeSources.Add(selected);
                }
            }
            else
            {
                foreach (var (name, enabled) in machines)
                {
                    if (!enabled || string.IsNullOrWhiteSpace(name)) continue;
                    string trimmed = name.Trim();
                    if (seenSources.Add(trimmed))
                    {
                        activeSources.Add(trimmed);
                    }
                }
            }
        }

        activeSources.Sort(StringComparer.OrdinalIgnoreCase);

        var groups = new List<SpcMachineCandidateGroup>(activeSources.Count + 1);
        var sourceGroupKeys = new List<string>(activeSources.Count + 1);
        bool anySkippedByZeroSmb = false;

        foreach (string src in activeSources)
        {
            bool meetsCoverage = coverageBySource.TryGetValue(src, out MachineCoverageStats stats) &&
                                 stats.MeetsZeroSmbCoverageGate();
            bool isHealthy = _isUnloadHealthyForMachine?.Invoke(src) ?? true;
            string stateTag = $"[C={(meetsCoverage ? 1 : 0)},H={(isHealthy ? 1 : 0)}]";

            if (meetsCoverage && isHealthy)
            {
                anySkippedByZeroSmb = true;
                sourceGroupKeys.Add($"{src.ToUpperInvariant()}{stateTag}=__ZERO_SMB__");
                continue;
            }

            var candidates = GetCachedMachineMesLogCandidates(src, machines.Count);
            if (candidates.Count > 0)
            {
                groups.Add(new SpcMachineCandidateGroup(src, candidates));
                sourceGroupKeys.Add($"{src.ToUpperInvariant()}{stateTag}={string.Join("|", candidates)}");
            }
            else
            {
                sourceGroupKeys.Add($"{src.ToUpperInvariant()}{stateTag}=__NO_CANDIDATES__");
            }
        }

        DateTime? startDt = _getSelectedStartDateTime();
        DateTime? endDt = _getSelectedEndDateTime();
        long startTicks = startDt?.Ticks ?? long.MinValue;
        long endTicks = endDt?.Ticks ?? long.MinValue;
        bool invalidTimeWindow = startDt.HasValue && endDt.HasValue && startDt.Value > endDt.Value;

        if (!anySkippedByZeroSmb && groups.Count == 0 && machines.Count == 0 && !string.IsNullOrWhiteSpace(_appRootDir))
        {
            string fallback = Path.Combine(_appRootDir, "logs", "MES_1.log");
            groups.Add(new SpcMachineCandidateGroup(string.Empty, [fallback]));
            sourceGroupKeys.Add($"__APP_DEFAULT__={fallback}");
        }

        if (invalidTimeWindow)
        {
            groups.Clear();
        }

        string cacheKey = $"{epoch}::{startTicks}::{endTicks}::{string.Join(";;", sourceGroupKeys)}";
        return new SpcMesScopePlan(epoch, cacheKey, startDt, endDt, startTicks, endTicks, sourceGroupKeys, groups);
    }

    private static bool IsGroupKeyCovered(IReadOnlySet<string> cachedKeys, string requestedKey)
    {
        if (cachedKeys.Contains(requestedKey))
        {
            return true;
        }

        if (!requestedKey.EndsWith("[C=1,H=1]=__ZERO_SMB__", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string? requestedPrefix = ExtractMachinePrefixWithBracket(requestedKey);
        if (requestedPrefix is null)
        {
            return false;
        }

        foreach (string cachedKey in cachedKeys)
        {
            if (cachedKey.StartsWith("__APP_DEFAULT__=", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string? cachedPrefix = ExtractMachinePrefixWithBracket(cachedKey);
            if (cachedPrefix is not null &&
                string.Equals(cachedPrefix, requestedPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string? ExtractMachinePrefixWithBracket(string groupKey)
    {
        if (string.IsNullOrEmpty(groupKey) ||
            groupKey.StartsWith("__APP_DEFAULT__=", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        int tagIndex = groupKey.IndexOf("[C=", StringComparison.OrdinalIgnoreCase);
        if (tagIndex <= 0)
        {
            tagIndex = groupKey.IndexOf('[');
        }

        if (tagIndex <= 0)
        {
            return null;
        }

        int equalsIndex = groupKey.IndexOf('=');
        if (equalsIndex >= 0 && equalsIndex < tagIndex)
        {
            return null;
        }

        return groupKey[..(tagIndex + 1)];
    }

    private void ResetResolveMemoLocked()
    {
        _lastSpcResolveScopeRef = null;
        _lastSpcResolveScopeCount = -1;
        _lastSpcResolveScopeSig = null;
        _lastSpcResolveSourceIndex = -1;
        _lastSpcResolveStartTicks = long.MinValue;
        _lastSpcResolveEndTicks = long.MinValue;
        _lastSpcResolveConfigVersion = -1;
        _lastSpcResolveEpoch = -1;
        _lastSpcResolveDataVersion = -1;
        _lastSpcResolveRecords = null;
    }

    private async Task ExecuteLoadAsync(
        SpcMesScopePlan plan,
        long generation,
        long invalidationVersion,
        CancellationTokenSource localCts,
        TaskCompletionSource activeTcs)
    {
        var currentPlan = plan;
        long currentInvalidationVersion = invalidationVersion;

        try
        {
            while (true)
            {
                var token = localCts.Token;
                if (Volatile.Read(ref _disposed) || token.IsCancellationRequested)
                {
                    break;
                }

                var result = await _backgroundMonitor
                    .ExtractRecentMesRecordsDetailedAsync(
                        currentPlan.CandidateGroups,
                        startTime: currentPlan.StartTime,
                        endTime: currentPlan.EndTime,
                        timeoutSec: _tuning.ImageSearchTimeoutSec,
                        cancellationToken: token)
                    .ConfigureAwait(false);

                if (Volatile.Read(ref _disposed) || token.IsCancellationRequested)
                {
                    break;
                }

                if (!result.Completed)
                {
                    bool retryTrailing = false;
                    lock (_spcMesCacheLock)
                    {
                        if (!_disposed &&
                            !token.IsCancellationRequested &&
                            generation == _spcMesLoadGeneration)
                        {
                            if (TryConsumeTrailingRefreshLocked(generation, token, ref currentPlan, ref currentInvalidationVersion))
                            {
                                retryTrailing = true;
                            }
                            else
                            {
                                _lastFailureKey = currentPlan.CacheKey;
                                _lastFailureUntilUtc = _timeProvider.GetUtcNow() + FailureCooldown;
                            }
                        }
                    }

                    if (retryTrailing)
                    {
                        continue;
                    }

                    break;
                }

                bool updated = false;
                bool runTrailingPass = false;
                lock (_spcMesCacheLock)
                {
                    if (!_disposed &&
                        generation == _spcMesLoadGeneration &&
                        currentPlan.Epoch == _spcMesCacheEpoch)
                    {
                        _cachedSpcMesRecords = result.Records;
                        _cachedSpcMesKey = currentPlan.CacheKey;
                        _cachedSpcEpoch = currentPlan.Epoch;
                        _cachedSpcStartTicks = currentPlan.StartTicks;
                        _cachedSpcEndTicks = currentPlan.EndTicks;
                        _cachedSpcDataVersion++;
                        _cachedSpcSourceGroupKeys = new HashSet<string>(currentPlan.SourceGroupKeys, StringComparer.OrdinalIgnoreCase);
                        _spcMesCacheStale = currentInvalidationVersion != _spcMesInvalidationVersion;
                        _lastFailureKey = null;
                        _lastFailureUntilUtc = DateTimeOffset.MinValue;
                        ResetResolveMemoLocked();
                        updated = true;

                        runTrailingPass = TryConsumeTrailingRefreshLocked(
                            generation,
                            token,
                            ref currentPlan,
                            ref currentInvalidationVersion);
                    }
                }

                if (updated && _isSpcHistogramViewActive())
                {
                    await BackgroundMonitorService.InvokeOnUiThreadAsync(() =>
                    {
                        if (!Volatile.Read(ref _disposed) && _isSpcHistogramViewActive())
                        {
                            _requestChartRefresh();
                        }
                    }).ConfigureAwait(false);
                }

                if (!runTrailingPass)
                {
                    lock (_spcMesCacheLock)
                    {
                        if (TryConsumeTrailingRefreshLocked(
                                generation,
                                token,
                                ref currentPlan,
                                ref currentInvalidationVersion))
                        {
                            continue;
                        }

                        // Clear in-flight state in the same lock so concurrent RefreshAsync cannot latch onto an exiting loop.
                        bool unusedLoadingChanged = false;
                        ClearInflightExitLocked(localCts, generation, ref unusedLoadingChanged);
                        break;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer scope/filter/reload or shutdown.
        }
        catch (Exception ex)
        {
            lock (_spcMesCacheLock)
            {
                if (!_disposed &&
                    generation == _spcMesLoadGeneration &&
                    !localCts.IsCancellationRequested)
                {
                    _lastFailureKey = currentPlan.CacheKey;
                    _lastFailureUntilUtc = _timeProvider.GetUtcNow() + FailureCooldown;
                }
            }
            _errorLogger.LogException(ex, "ExecuteSpcMesLoadAsync");
        }
        finally
        {
            bool loadingChanged = false;
            lock (_spcMesCacheLock)
            {
                ClearInflightExitLocked(localCts, generation, ref loadingChanged);
            }

            DisposeCtsSafe(localCts);
            if (loadingChanged)
            {
                NotifyLoadingStateSafe();
            }
            activeTcs.TrySetResult();
        }
    }

    private bool TryConsumeTrailingRefreshLocked(
        long generation,
        CancellationToken token,
        ref SpcMesScopePlan currentPlan,
        ref long currentInvalidationVersion)
    {
        if (_disposed ||
            token.IsCancellationRequested ||
            generation != _spcMesLoadGeneration ||
            !_hasPendingTrailingRefresh ||
            _pendingTrailingPlan is not { } nextPlan ||
            nextPlan.Epoch != _spcMesCacheEpoch ||
            !string.Equals(nextPlan.CacheKey, currentPlan.CacheKey, StringComparison.Ordinal))
        {
            return false;
        }

        _hasPendingTrailingRefresh = false;
        _pendingTrailingPlan = null;
        currentPlan = nextPlan;
        currentInvalidationVersion = _spcMesInvalidationVersion;
        _inflightSpcInvalidationVersion = currentInvalidationVersion;
        return true;
    }

    private void ClearInflightExitLocked(
        CancellationTokenSource localCts,
        long generation,
        ref bool loadingChanged)
    {
        if (ReferenceEquals(_spcMesLoadCts, localCts))
        {
            _spcMesLoadCts = null;
        }

        if (_spcMesLoadGeneration == generation)
        {
            _inflightSpcMesKey = null;
            _inflightSpcInvalidationVersion = -1;
            _hasPendingTrailingRefresh = false;
            _pendingTrailingPlan = null;
            if (SetLoadingLocked(false))
            {
                loadingChanged = true;
            }
        }
    }

    private bool SetLoadingLocked(bool isLoading)
    {
        if (_isLoading == isLoading)
        {
            return false;
        }

        _isLoading = isLoading;
        return true;
    }

    private void NotifyLoadingStateSafe()
    {
        var callback = _onLoadingStateChanged;
        if (callback is null)
        {
            return;
        }

        lock (_loadingNotifyLock)
        {
            while (true)
            {
                bool targetState;
                lock (_spcMesCacheLock)
                {
                    targetState = _isLoading;
                }

                if (targetState == _lastNotifiedLoading)
                {
                    return;
                }

                _lastNotifiedLoading = targetState;
                try
                {
                    callback(targetState);
                }
                catch
                {
                    // Swallow callback exceptions so finally/cleanup paths never fail.
                }
            }
        }
    }

    private static void CancelCtsSafe(CancellationTokenSource? cts)
    {
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static void DisposeCtsSafe(CancellationTokenSource? cts)
    {
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }
    }
}
