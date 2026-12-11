using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using OTPSoftware.Core.Helpers;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;
using OTPSoftware.Core.Services;

namespace OTPSoftware.Core.Display;

/// <summary>
/// Pure state machine managing result grid filtering, fixture counters and display collections.
/// Four-tier scope hierarchy:
/// <list type="number">
/// <item><see cref="AllUnits"/>: every parsed unit.</item>
/// <item><see cref="BaseScopeUnits"/>: Source, Panel, Date/Time (EXCLUDES PMNT so the Faulty PMNT tab keeps its full ranking).</item>
/// <item><see cref="ScopeUnits"/>: BaseScope + PMNT search; fixture run totals are computed over this tier.</item>
/// <item><see cref="ShownUnits"/> / <see cref="DisplayList"/>: ScopeUnits + status filter (All / NG / OK).</item>
/// </list>
/// Presentation rows are lazily materialized and bounded in an LRU cache by <see cref="VirtualizingDisplayRowList"/>.
/// </summary>
public sealed class GuiDisplayState : IDisposable
{
    private readonly VirtualizingDisplayRowList _displayList = new();
    private List<UnitRecord> _baseScopeUnits = [];
    private List<UnitRecord> _scopeUnits = [];
    private List<int> _shownPassCounts = [];
    private List<int> _shownConsecutiveNgs = [];
    private readonly Dictionary<string, MachineVisualStyle> _styleCache = new(StringComparer.OrdinalIgnoreCase);

    public List<UnitRecord> AllUnits { get; } = [];
    public VirtualizingDisplayRowList DisplayList => _displayList;
    public IReadOnlyList<UnitRecord> BaseScopeUnits => _baseScopeUnits;
    public IReadOnlyList<UnitRecord> ScopeUnits => _scopeUnits;
    public List<UnitRecord> ShownUnits { get; } = [];
    public Dictionary<string, int> ScopeTotals { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, int> ConsecutiveNg { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Raised if asynchronous sliding-window archive writing fails.</summary>
    public event EventHandler<Exception>? ArchiveError;

    public string? BaseScopeSig { get; private set; }
    public string? ScopeSig { get; private set; }
    public string? FilterSig { get; private set; }
    public UnitRecord? LastUnitRef { get; private set; }
    private UnitRecord? _firstUnitRef;
    public int AppliedCount { get; private set; }
    public int MaxRetainedUnits { get; set; } = 0;
    public int TrimBatch { get; set; } = 2000;
    public int EvictedCount { get; private set; }

    private readonly object _archiveQueueGate = new();
    private readonly SemaphoreSlim _archiveLock = new(1, 1);
    private Dictionary<UnitRecord, int> _scopedPassCounts = new(ReferenceEqualityComparer.Instance);
    private Dictionary<UnitRecord, int> _unitConsecutiveNgs = new(ReferenceEqualityComparer.Instance);
    private Task _pendingArchiveTask = Task.CompletedTask;
    private bool _baseScopeShared;
    private bool _scopeShared;
    private bool _disposed;
    public Task PendingArchiveTask => _pendingArchiveTask;

    public GuiDisplayState()
    {
        _displayList.BeforeReset += (_, e) => BeforeDisplayListReset?.Invoke(this, e);
    }

    /// <summary>Raised immediately before <see cref="DisplayList"/> emits a reset notification.</summary>
    public event EventHandler? BeforeDisplayListReset;

    /// <summary>Raised whenever <see cref="DisplayList"/> undergoes a full rebuild or batch replacement.</summary>
    public event EventHandler? DisplayListReplaced;

    /// <summary>True while the unit still has a cached presentation row.</summary>
    public bool HasDisplayRow(UnitRecord unit)
    {
        ArgumentNullException.ThrowIfNull(unit);
        return _displayList.TryGetCachedRow(unit, out _);
    }

    /// <summary>Gets the cached presentation row for <paramref name="unit"/> if present.</summary>
    public DisplayRowViewModel? GetCachedDisplayRow(UnitRecord unit)
    {
        ArgumentNullException.ThrowIfNull(unit);
        return _displayList.TryGetCachedRow(unit, out var row) ? row : null;
    }

    /// <summary>Gets the latest scope-computed consecutive NG streak for <paramref name="unit"/> without mutating the record.</summary>
    public int GetUnitConsecutiveNg(UnitRecord? unit)
    {
        if (unit is null) return 0;
        if (_unitConsecutiveNgs.TryGetValue(unit, out int count))
        {
            return count;
        }
        return unit.IsNg ? 1 : 0;
    }

    internal static readonly MachineVisualStyle[] CorporatePalette =
    [
        new("#55EFC4", "#1E463A"),
        new("#FDCB6E", "#4D381E"),
        new("#FD79A8", "#4A233E"),
        new("#81ECEC", "#1E3F4D"),
        new("#FF7675", "#4D2222"),
        new("#A3CB38", "#2E3D19"),
        new("#F8A5C2", "#4B2639"),
        new("#63CDDA", "#1B3B44"),
        new("#F7D794", "#4A3D1D"),
        new("#778BEB", "#252B4D")
    ];

    private static uint ComputeStableOrdinalHash(string text)
    {
        uint hash = 2166136261u;
        foreach (char ch in text)
        {
            hash ^= char.ToUpperInvariant(ch);
            hash *= 16777619u;
        }
        return hash;
    }

    // Resolves machine badge colors from active settings or the fallback palette.
    public static MachineVisualStyle GetMachineVisualStyle(
        string? source,
        IReadOnlyDictionary<string, MachineConfig>? settings = null)
    {
        string src = string.IsNullOrWhiteSpace(source) ? "MMAPI120" : source;

        if (settings is not null && settings.TryGetValue(src, out var machine) &&
            !string.IsNullOrWhiteSpace(machine.BgColor) && !string.IsNullOrWhiteSpace(machine.Color))
        {
            return new MachineVisualStyle(machine.Color, machine.BgColor);
        }

        if (string.Equals(src, "MMAPI110", StringComparison.OrdinalIgnoreCase)) return new MachineVisualStyle("#A29BFE", "#3A2A54");
        if (string.Equals(src, "MMAPI120", StringComparison.OrdinalIgnoreCase)) return new MachineVisualStyle("#74B9FF", "#1B3B52");

        // Fallback palette for additional machines (3rd, 4th, ...) if not specified in settings.json.
        uint hash = ComputeStableOrdinalHash(src);
        return CorporatePalette[hash % (uint)CorporatePalette.Length];
    }

    internal static MachineVisualStyle ResolveMachineVisualStyle(
        string? source,
        IReadOnlyDictionary<string, MachineConfig>? settings,
        Dictionary<string, MachineVisualStyle>? styleCache)
    {
        string src = string.IsNullOrWhiteSpace(source) ? "MMAPI120" : source;
        if (styleCache is null)
        {
            return GetMachineVisualStyle(src, settings);
        }

        if (!styleCache.TryGetValue(src, out var style))
        {
            style = GetMachineVisualStyle(src, settings);
            styleCache[src] = style;
        }
        return style;
    }

    public static MachineVisualStyle GetMachineVisualStyle(string? source, OtpSettings settings) =>
        GetMachineVisualStyle(source, settings?.MachinesByName);

    public static DisplayRowViewModel NewDisplayItem(
        int index,
        UnitRecord unit,
        IReadOnlyDictionary<string, MachineConfig>? settings = null,
        Dictionary<string, MachineVisualStyle>? styleCache = null,
        int? scopedPassCount = null,
        int? scopedTotalRuns = null,
        int consecutiveNg = 0)
    {
        ArgumentNullException.ThrowIfNull(unit);

        int passCount = scopedPassCount ?? unit.PassCount;
        int total = scopedTotalRuns ?? (unit.TotalRuns > 0 ? unit.TotalRuns : passCount);
        bool isOk = !unit.IsNg;
        string errors = string.Join(" | ", unit.Errors);

        string src = string.IsNullOrWhiteSpace(unit.Source) ? "MMAPI120" : unit.Source;
        MachineVisualStyle style = ResolveMachineVisualStyle(src, settings, styleCache);

        var row = new DisplayRowViewModel
        {
            SourceUnit = unit,
            No = index,
            Source = src,
            SourceBg = style.Background,
            SourceFg = style.Foreground,
            Timestamp = unit.Timestamp,
            TimeFormatted = unit.Timestamp?.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) ?? "Unknown",
            PMNT = unit.Pmnt,
            PassCount = passCount,
            TotalRuns = total,
            RunDisplay = FormatRun(passCount, total),
            PanelName = unit.PanelName,
            BluName = unit.BluName,
            MesResult = unit.MesResult ?? string.Empty,
            IsNG = !isOk,
            Errors = errors,
            StatusText = isOk ? "OK" : "NG",
            ConsecutiveNg = consecutiveNg
        };

        PopulateUnloadFields(row, unit);
        return row;
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="unit"/> carries an explicit AOI OK/PASS result.
    /// Mutually exclusive with <see cref="UnitHasAoiNg"/>.
    /// </summary>
    public static bool UnitHasAoiOk(UnitRecord? unit) =>
        unit is not null && UnloadHasAoiOk(unit.UnloadInfo);

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="unit"/> carries an AOI NG status,
    /// abnormal condition (<c>MFFFO</c>/<c>MFPTN</c>), or spatial defect points without an explicit OK/PASS result.
    /// </summary>
    public static bool UnitHasAoiNg(UnitRecord? unit) =>
        unit is not null && UnloadHasAoiNg(unit.UnloadInfo);

    private static bool UnloadHasAoiOk(UnloadRecordInfo? unload)
    {
        if (unload is null || string.IsNullOrWhiteSpace(unload.AoiResult))
            return false;

        ReadOnlySpan<char> aoiResult = unload.AoiResult.AsSpan().Trim();
        return aoiResult.Equals("OK", StringComparison.OrdinalIgnoreCase) ||
            aoiResult.Equals("PASS", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsMeaningfulAoiValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;

        ReadOnlySpan<char> trimmed = value.AsSpan().Trim();
        return !trimmed.Equals("-", StringComparison.Ordinal) &&
               !trimmed.Equals("N/A", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool UnloadHasAoiNg(UnloadRecordInfo? unload)
    {
        if (unload is null || UnloadHasAoiOk(unload))
            return false;

        if (unload.AoiAbnormalKind != AoiAbnormalKind.None || unload.AoiDefects.Count > 0)
            return true;

        return IsMeaningfulAoiValue(unload.AoiResult) || IsMeaningfulAoiValue(unload.AoiDefectCode);
    }

    /// <summary>
    /// Returns the cached presentation row for <paramref name="unit"/> (refreshing UnLoad/AOI fields in place),
    /// or materializes a standalone row with scope-computed run counts without mutating <see cref="DisplayList"/> or its LRU cache.
    /// </summary>
    public DisplayRowViewModel GetOrCreateDisplayRow(
        UnitRecord unit,
        IReadOnlyDictionary<string, MachineConfig>? settings = null,
        int fallbackRowNumber = 0)
    {
        ArgumentNullException.ThrowIfNull(unit);

        string? unitKey = !string.IsNullOrEmpty(unit.Pmnt) ? Key(unit) : null;
        int? scopedPass = unitKey is not null && _scopedPassCounts.TryGetValue(unit, out int sp)
            ? sp
            : null;
        int? scopedTotal = unitKey is not null && ScopeTotals.TryGetValue(unitKey, out int st)
            ? st
            : null;
        int consec = _unitConsecutiveNgs.TryGetValue(unit, out int unitConsec) ? unitConsec : 0;

        if (_displayList.TryGetCachedRow(unit, out var cached))
        {
            cached.ConsecutiveNg = consec;
            if (scopedPass is int p && scopedTotal is int t && (cached.PassCount != p || cached.TotalRuns != t))
            {
                cached.PassCount = p;
                cached.TotalRuns = t;
                cached.RunDisplay = FormatRun(p, t);
            }
            PopulateUnloadFields(cached, unit);
            return cached;
        }

        int no = fallbackRowNumber > 0 ? fallbackRowNumber : Math.Max(1, unit.Index + 1);

        return NewDisplayItem(
            no,
            unit,
            settings,
            styleCache: settings is null ? _styleCache : null,
            scopedPass,
            scopedTotal,
            consec);
    }

    /// <summary>
    /// Refreshes the UnLoad/AOI fields on a cached <see cref="DisplayRowViewModel"/> for <paramref name="unit"/> in-place.
    /// Returns <see langword="true"/> if a cached row existed and at least one UnLoad property changed.
    /// </summary>
    public bool RefreshUnitUnloadRow(UnitRecord? unit) =>
        unit is not null && _displayList.RefreshRowForUnit(unit);

    internal static bool PopulateUnloadFields(DisplayRowViewModel row, UnitRecord unit)
    {
        var unload = unit.UnloadInfo;
        string aoiResult = string.IsNullOrWhiteSpace(unload?.AoiResult) ? string.Empty : unload!.AoiResult.Trim();
        string aoiDefectCode = unload?.AoiDefectCode ?? string.Empty;
        string aoiDefectGrade = unload?.AoiDefectGrade ?? string.Empty;
        string aoiWorkStation = unload?.AoiWorkStation ?? string.Empty;
        double? otpTotalTimeMs = unload?.OtpTotalTimeMs;
        double? aoiTaktTime = unload?.AoiTaktTime;
        string cameraLogPath = unload?.CameraLogPath ?? string.Empty;
        IReadOnlyList<AoiDefectPoint> aoiDefects = unload?.AoiDefects ?? [];
        AoiAbnormalKind aoiAbnormalKind = unload?.AoiAbnormalKind ?? AoiAbnormalKind.None;

        bool isAoiOk = UnloadHasAoiOk(unload);
        bool isAoiNg = !isAoiOk && UnloadHasAoiNg(unload);

        string aoiStatusText = isAoiOk
            ? "OK"
            : (isAoiNg ? "NG" : string.Empty);

        string taktTimeText = FormatTaktTime(aoiTaktTime, otpTotalTimeMs);

        bool changed =
            !string.Equals(row.AoiResult, aoiResult, StringComparison.Ordinal) ||
            !string.Equals(row.AoiDefectCode, aoiDefectCode, StringComparison.Ordinal) ||
            !string.Equals(row.AoiDefectGrade, aoiDefectGrade, StringComparison.Ordinal) ||
            !string.Equals(row.AoiStatusText, aoiStatusText, StringComparison.Ordinal) ||
            row.IsAoiNg != isAoiNg ||
            row.IsAoiOk != isAoiOk ||
            !string.Equals(row.AoiWorkStation, aoiWorkStation, StringComparison.Ordinal) ||
            !Nullable.Equals(row.OtpTotalTimeMs, otpTotalTimeMs) ||
            !Nullable.Equals(row.AoiTaktTime, aoiTaktTime) ||
            !string.Equals(row.TaktTimeText, taktTimeText, StringComparison.Ordinal) ||
            !string.Equals(row.CameraLogPath, cameraLogPath, StringComparison.Ordinal) ||
            row.AoiAbnormalKind != aoiAbnormalKind ||
            !ReferenceEquals(row.AoiDefects, aoiDefects);

        if (!changed)
            return false;

        row.AoiResult = aoiResult;
        row.AoiDefectCode = aoiDefectCode;
        row.AoiDefectGrade = aoiDefectGrade;
        row.AoiStatusText = aoiStatusText;
        row.IsAoiNg = isAoiNg;
        row.IsAoiOk = isAoiOk;
        row.AoiWorkStation = aoiWorkStation;
        row.OtpTotalTimeMs = otpTotalTimeMs;
        row.AoiTaktTime = aoiTaktTime;
        row.TaktTimeText = taktTimeText;
        row.CameraLogPath = cameraLogPath;
        row.AoiAbnormalKind = aoiAbnormalKind;
        row.AoiDefects = aoiDefects;
        return true;
    }

    private static string FormatTaktTime(double? aoiTaktTime, double? otpTotalTimeMs)
    {
        bool hasAoi = aoiTaktTime is { } tt && double.IsFinite(tt);
        bool hasOtp = otpTotalTimeMs is { } ms && double.IsFinite(ms);

        if (hasAoi && hasOtp)
            return $"{aoiTaktTime!.Value.ToString("0.##", CultureInfo.InvariantCulture)}s / {otpTotalTimeMs!.Value.ToString("0", CultureInfo.InvariantCulture)}ms";

        if (hasAoi)
            return $"{aoiTaktTime!.Value.ToString("0.##", CultureInfo.InvariantCulture)}s";

        if (hasOtp)
            return $"{otpTotalTimeMs!.Value.ToString("0", CultureInfo.InvariantCulture)}ms";

        return string.Empty;
    }

    internal static string FormatRun(int pass, int total) => $"{pass:D2}/{total:D2}";

    /// <summary>
    /// Clears the Stage-3 display projection signature so the next <see cref="Update"/> re-evaluates
    /// <see cref="ShownUnits"/> against current unit state (for example after UnLoad enrichment)
    /// without resetting Stage-1 or Stage-2 scope caches.
    /// </summary>
    public void InvalidateShownProjection() => FilterSig = null;

    private void EnsureBaseScopeMutable(bool preserveContents)
    {
        if (!_baseScopeShared)
            return;

        _baseScopeUnits = preserveContents ? new List<UnitRecord>(_baseScopeUnits) : [];
        _baseScopeShared = false;
    }

    private void EnsureScopeMutable(bool preserveContents)
    {
        if (!_scopeShared)
            return;

        if (preserveContents)
        {
            _scopeUnits = new List<UnitRecord>(_scopeUnits);
            _scopedPassCounts = new Dictionary<UnitRecord, int>(_scopedPassCounts, ReferenceEqualityComparer.Instance);
            _unitConsecutiveNgs = new Dictionary<UnitRecord, int>(_unitConsecutiveNgs, ReferenceEqualityComparer.Instance);
        }
        else
        {
            _scopeUnits = [];
            _scopedPassCounts = new Dictionary<UnitRecord, int>(ReferenceEqualityComparer.Instance);
            _unitConsecutiveNgs = new Dictionary<UnitRecord, int>(ReferenceEqualityComparer.Instance);
        }

        _scopeShared = false;
    }

    public void Clear()
    {
        AllUnits.Clear();
        _displayList.ClearItems();
        _styleCache.Clear();
        EnsureBaseScopeMutable(preserveContents: false);
        EnsureScopeMutable(preserveContents: false);
        _baseScopeUnits.Clear();
        _scopeUnits.Clear();
        ShownUnits.Clear();
        _shownPassCounts.Clear();
        _shownConsecutiveNgs.Clear();
        ScopeTotals.Clear();
        _scopedPassCounts.Clear();
        _unitConsecutiveNgs.Clear();
        ConsecutiveNg.Clear();
        BaseScopeSig = null;
        ScopeSig = null;
        FilterSig = null;
        _firstUnitRef = null;
        LastUnitRef = null;
        AppliedCount = 0;
        EvictedCount = 0;
    }

    public void RecordPreTrimmedEvicted(int count)
    {
        if (count > 0)
        {
            EvictedCount += count;
        }
    }

    /// <summary>
    /// Enforces the RAM sliding window cap on <see cref="AllUnits"/>: evicts the oldest records (optionally archiving
    /// them to CSV first), releases cached rows and invalidates scope signatures for a clean rebuild.
    /// Returns the number of evicted units.
    /// </summary>
    public int InvokeSlidingWindowTrim(
        int maxUnits = 0,
        int trimBatch = -1,
        string? archivePath = "",
        IExportService? exportService = null)
    {
        int limit = maxUnits > 0 ? maxUnits : MaxRetainedUnits > 0 ? MaxRetainedUnits : 0;
        if (limit <= 0 || AllUnits.Count <= limit) return 0;

        int batch = trimBatch >= 0 ? trimBatch : TrimBatch >= 0 ? TrimBatch : 0;
        int excess = AllUnits.Count - limit;
        int removeCount = excess + batch;
        if (AllUnits.Count - removeCount < 1) removeCount = excess;

        var evicted = AllUnits.GetRange(0, removeCount);
        if (!string.IsNullOrWhiteSpace(archivePath))
        {
            lock (_archiveQueueGate)
            {
                if (!_disposed)
                {
                    var exporter = exportService ?? new ExportService();
                    var previous = _pendingArchiveTask;
                    _pendingArchiveTask = ArchiveEvictedUnitsAsync(previous, exporter, evicted, archivePath);
                }
            }
        }

        if (removeCount > 0)
        {
            EnsureScopeMutable(preserveContents: true);
        }

        for (int k = 0; k < removeCount; k++)
        {
            var evictedUnit = evicted[k];
            _unitConsecutiveNgs.Remove(evictedUnit);
            _scopedPassCounts.Remove(evictedUnit);
        }
        _displayList.EvictUnits(evicted);

        AllUnits.RemoveRange(0, removeCount);
        for (int i = 0; i < AllUnits.Count; i++) AllUnits[i].Index = i;

        EvictedCount += removeCount;
        AppliedCount = 0;
        BaseScopeSig = null;
        ScopeSig = null;
        FilterSig = null;
        _firstUnitRef = null;
        LastUnitRef = null;

        return removeCount;
    }

    /// <summary>
    /// Removes any units in <see cref="AllUnits"/> whose timestamp ticks are strictly less than <paramref name="cutoffTicks"/>
    /// in O(N) in-place without modifying <see cref="EvictedCount"/>, clearing per-unit caches and resetting scope
    /// signatures when at least one unit is removed.
    /// </summary>
    public int PruneExpiredUnits(long cutoffTicks)
    {
        int count = AllUnits.Count;
        if (count == 0 || cutoffTicks <= 0)
            return 0;

        int firstExpired = -1;
        for (int i = 0; i < count; i++)
        {
            if (AllUnits[i].Timestamp is { } ts && ts.Ticks < cutoffTicks)
            {
                firstExpired = i;
                break;
            }
        }

        if (firstExpired < 0)
            return 0;

        EnsureScopeMutable(preserveContents: true);

        for (int i = 0; i < firstExpired; i++)
        {
            AllUnits[i].Index = i;
        }

        int writeIndex = firstExpired;
        int removed = 0;
        List<UnitRecord>? removedUnits = null;
        for (int i = firstExpired; i < count; i++)
        {
            var unit = AllUnits[i];
            if (unit.Timestamp is { } ts && ts.Ticks < cutoffTicks)
            {
                removedUnits ??= [];
                removedUnits.Add(unit);
                _unitConsecutiveNgs.Remove(unit);
                _scopedPassCounts.Remove(unit);
                removed++;
            }
            else
            {
                unit.Index = writeIndex;
                AllUnits[writeIndex++] = unit;
            }
        }

        if (removedUnits is { Count: > 0 })
        {
            _displayList.EvictUnits(removedUnits);
        }

        if (writeIndex == 0)
        {
            AllUnits.Clear();
        }
        else
        {
            AllUnits.RemoveRange(writeIndex, count - writeIndex);
        }

        AppliedCount = 0;
        BaseScopeSig = null;
        ScopeSig = null;
        FilterSig = null;
        _firstUnitRef = null;
        LastUnitRef = null;

        return removed;
    }

    private async Task ArchiveEvictedUnitsAsync(
        Task previousTask,
        IExportService exporter,
        IReadOnlyList<UnitRecord> evicted,
        string archivePath)
    {
        try
        {
            await previousTask.ConfigureAwait(false);
        }
        catch
        {
            // Keep subsequent archive batches running even if a prior batch failed.
        }

        await _archiveLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await FileIoRetryHelper.ExecuteWithSharingRetryAsync(
                () => exporter.ExportUnitDataAsync(evicted, archivePath, append: true, includeMachine: true))
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ArchiveError?.Invoke(this, ex);
        }
        finally
        {
            _archiveLock.Release();
        }
    }

    /// <summary>
    /// Waits for all previously queued sliding-window archive writes to finish.
    /// </summary>
    public async Task FlushArchiveAsync()
    {
        Task pending;
        lock (_archiveQueueGate)
        {
            pending = _pendingArchiveTask;
        }
        await pending.ConfigureAwait(false);
    }

    public void Dispose()
    {
        Task pending;
        lock (_archiveQueueGate)
        {
            if (_disposed) return;
            _disposed = true;
            pending = _pendingArchiveTask;
        }

        if (pending.IsCompleted)
        {
            _archiveLock.Dispose();
            return;
        }

        _ = pending.ContinueWith(
            (t, state) =>
            {
                _ = t.Exception;
                ((SemaphoreSlim)state!).Dispose();
            },
            _archiveLock,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private static string ResolveExpectedSource(
        UnitFilterSpec spec,
        IReadOnlyList<MachineConfig>? machines,
        IReadOnlyDictionary<string, MachineConfig>? machinesByName) =>
        UnitFilterService.ResolveExpectedSourceCore(spec.SourceName, machines, machinesByName);

    private static bool Contains(string? text, string pattern) =>
        !string.IsNullOrEmpty(text) && text.Contains(pattern, StringComparison.OrdinalIgnoreCase);

    internal static string Key(UnitRecord u) => $"{u.Source}_{u.Pmnt}";

    internal readonly record struct FixtureKey(string Source, string Pmnt);

    private sealed class FixtureKeyComparer : IEqualityComparer<FixtureKey>
    {
        public static readonly FixtureKeyComparer Instance = new();

        public bool Equals(FixtureKey x, FixtureKey y) =>
            string.Equals(x.Source, y.Source, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(x.Pmnt, y.Pmnt, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode(FixtureKey obj) =>
            HashCode.Combine(
                obj.Source is null ? 0 : StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Source),
                obj.Pmnt is null ? 0 : StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Pmnt));
    }

    private struct FixtureAccumulator
    {
        public string? StringKey;
        public int TotalRuns;
        public int ConsecutiveNg;
    }

    /// <summary>
    /// Captures an immutable snapshot of the current base scope when <see cref="AllUnits"/> and
    /// <see cref="BaseScopeUnits"/> are synchronized, enabling off-thread filter passes to skip rescanning
    /// <see cref="AllUnits"/> when only PMNT or Status filters change.
    /// </summary>
    public BaseScopeCache? CreateBaseScopeCacheSnapshot()
    {
        if (BaseScopeSig is null || AppliedCount != AllUnits.Count)
            return null;

        int count = AllUnits.Count;
        UnitRecord? first = count > 0 ? AllUnits[0] : null;
        UnitRecord? last = count > 0 ? AllUnits[count - 1] : null;
        if (!ReferenceEquals(_firstUnitRef, first) || !ReferenceEquals(LastUnitRef, last))
            return null;

        UnitRecord[] allUnitsCopy = count == 0 ? [] : AllUnits.ToArray();
        UnitRecord[] baseScopeCopy = _baseScopeUnits.Count == 0 ? [] : _baseScopeUnits.ToArray();
        return new BaseScopeCache(allUnitsCopy, baseScopeCopy, BaseScopeSig, first, last);
    }

    /// <summary>
    /// Captures a zero-copy Stage-1 / Stage-2 snapshot via copy-on-write when existing scope signatures match
    /// <paramref name="targetSpec"/>, avoiding eager copying of <see cref="AllUnits"/> or 500k+ scope collections
    /// on the UI thread.
    /// </summary>
    public ReusableFilterCache? CreateReusableFilterCache(UnitFilterSpec targetSpec) =>
        CreateReusableFilterCache(targetSpec, settings: null, machines: null);

    /// <inheritdoc cref="CreateReusableFilterCache(UnitFilterSpec)"/>
    public ReusableFilterCache? CreateReusableFilterCache(
        UnitFilterSpec targetSpec,
        IReadOnlyDictionary<string, MachineConfig>? settings,
        IReadOnlyList<MachineConfig>? machines = null)
    {
        ArgumentNullException.ThrowIfNull(targetSpec);

        if (BaseScopeSig is null || AppliedCount != AllUnits.Count)
            return null;

        int count = AllUnits.Count;
        UnitRecord? first = count > 0 ? AllUnits[0] : null;
        UnitRecord? last = count > 0 ? AllUnits[count - 1] : null;
        if (!ReferenceEquals(_firstUnitRef, first) || !ReferenceEquals(LastUnitRef, last))
            return null;

        string expectedSrc = ResolveExpectedSource(targetSpec, machines, settings);
        string targetBaseScopeSig = BuildBaseScopeSig(
            expectedSrc,
            targetSpec.PanelPattern ?? string.Empty,
            targetSpec.StartTime,
            targetSpec.EndTime);
        if (!string.Equals(BaseScopeSig, targetBaseScopeSig, StringComparison.Ordinal))
            return null;

        _baseScopeShared = true;

        string targetScopeSig = BuildScopeSig(targetBaseScopeSig, targetSpec.PmntPattern ?? string.Empty);
        if (string.Equals(ScopeSig, targetScopeSig, StringComparison.Ordinal))
        {
            _scopeShared = true;
            return new ReusableFilterCache(
                SourceUnitCount: count,
                FirstUnitRef: first,
                LastUnitRef: last,
                BaseScopeSig: BaseScopeSig,
                BaseScopeUnits: _baseScopeUnits,
                ScopeSig: ScopeSig,
                ScopeUnits: _scopeUnits,
                ScopeTotals: new Dictionary<string, int>(ScopeTotals, StringComparer.OrdinalIgnoreCase),
                ConsecutiveNg: new Dictionary<string, int>(ConsecutiveNg, StringComparer.OrdinalIgnoreCase),
                ScopedPassCounts: _scopedPassCounts,
                UnitConsecutiveNgs: _unitConsecutiveNgs);
        }

        return new ReusableFilterCache(
            SourceUnitCount: count,
            FirstUnitRef: first,
            LastUnitRef: last,
            BaseScopeSig: BaseScopeSig,
            BaseScopeUnits: _baseScopeUnits);
    }

    /// <summary>
    /// Pure, thread-safe filter projection pass intended for off-thread computation against an immutable
    /// <paramref name="allUnitsSnapshot"/>. Honors <paramref name="cancellationToken"/> every 4,096 items.
    /// </summary>
    public static DisplayFilterSnapshot ComputeFilterSnapshot(
        IReadOnlyList<UnitRecord> allUnitsSnapshot,
        UnitFilterSpec spec,
        IReadOnlyDictionary<string, MachineConfig>? settings,
        IReadOnlyList<MachineConfig>? machines,
        BaseScopeCache? reusableBaseScope,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(allUnitsSnapshot);
        ArgumentNullException.ThrowIfNull(spec);

        ReusableFilterCache? reusable = reusableBaseScope is null
            ? null
            : new ReusableFilterCache(
                SourceUnitCount: reusableBaseScope.AllUnits.Count,
                FirstUnitRef: reusableBaseScope.FirstUnitRef,
                LastUnitRef: reusableBaseScope.LastUnitRef,
                BaseScopeSig: reusableBaseScope.BaseScopeSig,
                BaseScopeUnits: reusableBaseScope.BaseScopeUnits);

        return ComputeFilterSnapshotCore(
            allUnitsSnapshot,
            spec,
            settings,
            machines,
            reusable,
            allowEmptySnapshotReuse: false,
            cancellationToken);
    }

    /// <summary>
    /// Pure, thread-safe filter projection pass supporting Stage-1 and Stage-2 reuse from
    /// <paramref name="reusableCache"/> without copying or scanning <paramref name="allUnitsSnapshot"/>.
    /// </summary>
    public static DisplayFilterSnapshot ComputeFilterSnapshot(
        IReadOnlyList<UnitRecord> allUnitsSnapshot,
        UnitFilterSpec spec,
        IReadOnlyDictionary<string, MachineConfig>? settings,
        IReadOnlyList<MachineConfig>? machines,
        ReusableFilterCache? reusableCache,
        CancellationToken cancellationToken = default) =>
        ComputeFilterSnapshotCore(
            allUnitsSnapshot,
            spec,
            settings,
            machines,
            reusableCache,
            allowEmptySnapshotReuse: true,
            cancellationToken);

    private static DisplayFilterSnapshot ComputeFilterSnapshotCore(
        IReadOnlyList<UnitRecord> allUnitsSnapshot,
        UnitFilterSpec spec,
        IReadOnlyDictionary<string, MachineConfig>? settings,
        IReadOnlyList<MachineConfig>? machines,
        ReusableFilterCache? reusableCache,
        bool allowEmptySnapshotReuse,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(allUnitsSnapshot);
        ArgumentNullException.ThrowIfNull(spec);
        cancellationToken.ThrowIfCancellationRequested();

        string expectedSrc = ResolveExpectedSource(spec, machines, settings);
        bool hasSrc = expectedSrc.Length > 0;
        string pmntPat = spec.PmntPattern ?? string.Empty;
        bool hasPmnt = pmntPat.Length > 0;
        string panelPat = spec.PanelPattern ?? string.Empty;
        bool hasPanel = panelPat.Length > 0;
        DateTime? startDt = spec.StartTime;
        DateTime? endDt = spec.EndTime;

        string baseScopeSig = BuildBaseScopeSig(expectedSrc, panelPat, startDt, endDt);
        string scopeSig = BuildScopeSig(baseScopeSig, pmntPat);
        string effectiveFilterSig = BuildEffectiveFilterSig(spec, expectedSrc);

        int sourceCount;
        UnitRecord? firstUnit;
        UnitRecord? lastUnit;
        bool cacheMatchesSource;

        if (allowEmptySnapshotReuse &&
            allUnitsSnapshot.Count == 0 &&
            reusableCache is not null &&
            string.Equals(reusableCache.BaseScopeSig, baseScopeSig, StringComparison.Ordinal) &&
            (reusableCache.BaseScopeUnits is not null ||
             (string.Equals(reusableCache.ScopeSig, scopeSig, StringComparison.Ordinal) &&
              reusableCache.ScopeUnits is not null &&
              reusableCache.ScopeTotals is not null &&
              reusableCache.ConsecutiveNg is not null &&
              reusableCache.ScopedPassCounts is not null &&
              reusableCache.UnitConsecutiveNgs is not null)))
        {
            sourceCount = reusableCache.SourceUnitCount;
            firstUnit = reusableCache.FirstUnitRef;
            lastUnit = reusableCache.LastUnitRef;
            cacheMatchesSource = true;
        }
        else
        {
            sourceCount = allUnitsSnapshot.Count;
            firstUnit = sourceCount > 0 ? allUnitsSnapshot[0] : null;
            lastUnit = sourceCount > 0 ? allUnitsSnapshot[sourceCount - 1] : null;
            cacheMatchesSource = reusableCache is not null &&
                                 sourceCount == reusableCache.SourceUnitCount &&
                                 ReferenceEquals(reusableCache.FirstUnitRef, firstUnit) &&
                                 ReferenceEquals(reusableCache.LastUnitRef, lastUnit);
        }

        List<UnitRecord> baseScopeUnits;
        List<UnitRecord> scopeUnits;
        Dictionary<string, int> scopeTotals;
        Dictionary<string, int> consecutiveNg;
        Dictionary<UnitRecord, int> scopedPassCounts;
        Dictionary<UnitRecord, int> unitConsecutiveNgs;
        bool reusedStage1 = false;
        bool reusedStage2 = false;

        if (cacheMatchesSource &&
            reusableCache is not null &&
            string.Equals(reusableCache.ScopeSig, scopeSig, StringComparison.Ordinal) &&
            reusableCache.ScopeUnits is not null &&
            reusableCache.ScopeTotals is not null &&
            reusableCache.ConsecutiveNg is not null &&
            reusableCache.ScopedPassCounts is not null &&
            reusableCache.UnitConsecutiveNgs is not null)
        {
            reusedStage2 = true;
            baseScopeUnits = [];
            scopeUnits = reusableCache.ScopeUnits as List<UnitRecord> ?? [.. reusableCache.ScopeUnits];
            scopeTotals = reusableCache.ScopeTotals is Dictionary<string, int> stDict &&
                          Equals(stDict.Comparer, StringComparer.OrdinalIgnoreCase)
                ? stDict
                : new Dictionary<string, int>(reusableCache.ScopeTotals, StringComparer.OrdinalIgnoreCase);
            consecutiveNg = reusableCache.ConsecutiveNg is Dictionary<string, int> cnDict &&
                            Equals(cnDict.Comparer, StringComparer.OrdinalIgnoreCase)
                ? cnDict
                : new Dictionary<string, int>(reusableCache.ConsecutiveNg, StringComparer.OrdinalIgnoreCase);
            scopedPassCounts = reusableCache.ScopedPassCounts is Dictionary<UnitRecord, int> spDict &&
                               ReferenceEquals(spDict.Comparer, ReferenceEqualityComparer.Instance)
                ? spDict
                : CloneUnitDictionary(reusableCache.ScopedPassCounts);
            unitConsecutiveNgs = reusableCache.UnitConsecutiveNgs is Dictionary<UnitRecord, int> ucDict &&
                                 ReferenceEquals(ucDict.Comparer, ReferenceEqualityComparer.Instance)
                ? ucDict
                : CloneUnitDictionary(reusableCache.UnitConsecutiveNgs);
        }
        else
        {
            if (cacheMatchesSource &&
                reusableCache is not null &&
                reusableCache.BaseScopeUnits is not null &&
                string.Equals(reusableCache.BaseScopeSig, baseScopeSig, StringComparison.Ordinal))
            {
                if (allowEmptySnapshotReuse && reusableCache.BaseScopeUnits is List<UnitRecord> reusableBaseList)
                {
                    baseScopeUnits = reusableBaseList;
                    reusedStage1 = true;
                }
                else
                {
                    baseScopeUnits = new List<UnitRecord>(reusableCache.BaseScopeUnits.Count);
                    CopyReadOnlyList(reusableCache.BaseScopeUnits, baseScopeUnits, cancellationToken);
                }
            }
            else
            {
                baseScopeUnits = new List<UnitRecord>(sourceCount);
                PopulateBaseScope(allUnitsSnapshot, baseScopeUnits, hasSrc, expectedSrc, hasPanel, panelPat, startDt, endDt, cancellationToken);
            }

            int baseCount = baseScopeUnits.Count;
            scopeUnits = new List<UnitRecord>(baseCount);
            scopeTotals = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            consecutiveNg = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            scopedPassCounts = new Dictionary<UnitRecord, int>(baseCount, ReferenceEqualityComparer.Instance);
            unitConsecutiveNgs = new Dictionary<UnitRecord, int>(baseCount, ReferenceEqualityComparer.Instance);

            PopulateScopeAndCounters(
                baseScopeUnits,
                scopeUnits,
                scopeTotals,
                consecutiveNg,
                scopedPassCounts,
                unitConsecutiveNgs,
                hasPmnt,
                pmntPat,
                cancellationToken);
        }

        int scopeCount = scopeUnits.Count;
        var shownUnits = new List<UnitRecord>(scopeCount);
        var shownPassCounts = new List<int>(scopeCount);
        var shownConsecutiveNgs = new List<int>(scopeCount);

        PopulateShownProjection(
            scopeUnits,
            scopedPassCounts,
            unitConsecutiveNgs,
            spec,
            shownUnits,
            shownPassCounts,
            shownConsecutiveNgs,
            cancellationToken);

        cancellationToken.ThrowIfCancellationRequested();

        return new DisplayFilterSnapshot(
            spec,
            expectedSrc,
            baseScopeSig,
            scopeSig,
            effectiveFilterSig,
            firstUnit,
            lastUnit,
            sourceCount,
            baseScopeUnits,
            scopeUnits,
            scopeTotals,
            consecutiveNg,
            scopedPassCounts,
            unitConsecutiveNgs,
            shownUnits,
            shownPassCounts,
            shownConsecutiveNgs,
            reusedStage2,
            reusedStage1);
    }

    private static Dictionary<UnitRecord, int> CloneUnitDictionary(IReadOnlyDictionary<UnitRecord, int> source)
    {
        var clone = new Dictionary<UnitRecord, int>(source.Count, ReferenceEqualityComparer.Instance);
        foreach (var kv in source)
        {
            clone[kv.Key] = kv.Value;
        }
        return clone;
    }

    /// <summary>
    /// Applies a precomputed <see cref="DisplayFilterSnapshot"/> onto this UI-owned state machine if
    /// <see cref="AllUnits"/> still matches the snapshot's backing head and source boundary.
    /// </summary>
    public bool ApplyPrecomputedSnapshot(
        DisplayFilterSnapshot snapshot,
        IReadOnlyDictionary<string, MachineConfig>? settings = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        int count = AllUnits.Count;
        if (snapshot.SourceUnitCount > count)
            return false;

        if (snapshot.SourceUnitCount > 0 &&
            (!ReferenceEquals(AllUnits[0], snapshot.FirstUnitRef) ||
             !ReferenceEquals(AllUnits[snapshot.SourceUnitCount - 1], snapshot.LastUnitRef)))
        {
            return false;
        }

        if (snapshot.ReusedStage2)
        {
            bool canRetainBaseScope =
                AppliedCount == snapshot.SourceUnitCount &&
                string.Equals(BaseScopeSig, snapshot.BaseScopeSig, StringComparison.Ordinal) &&
                ReferenceEquals(_firstUnitRef, snapshot.FirstUnitRef) &&
                ReferenceEquals(LastUnitRef, snapshot.LastUnitRef);

            if (canRetainBaseScope)
            {
                BaseScopeSig = snapshot.BaseScopeSig;
                _baseScopeShared |= snapshot.ReusedStage1;
            }
            else
            {
                EnsureBaseScopeMutable(preserveContents: false);
                _baseScopeUnits.Clear();
                BaseScopeSig = null;
            }
        }
        else
        {
            if (ReferenceEquals(_baseScopeUnits, snapshot.BaseScopeUnits))
            {
                _baseScopeShared |= snapshot.ReusedStage1;
            }
            else
            {
                _baseScopeUnits = snapshot.BaseScopeUnits;
                _baseScopeShared = snapshot.ReusedStage1;
            }

            BaseScopeSig = snapshot.BaseScopeSig;
        }

        if (ReferenceEquals(_scopeUnits, snapshot.ScopeUnits) &&
            ReferenceEquals(_scopedPassCounts, snapshot.ScopedPassCounts) &&
            ReferenceEquals(_unitConsecutiveNgs, snapshot.UnitConsecutiveNgs))
        {
            _scopeShared |= snapshot.ReusedStage2;
        }
        else
        {
            _scopeUnits = snapshot.ScopeUnits;
            _scopedPassCounts = snapshot.ScopedPassCounts;
            _unitConsecutiveNgs = snapshot.UnitConsecutiveNgs;
            _scopeShared = snapshot.ReusedStage2;
        }

        _shownPassCounts = snapshot.ShownPassCounts;
        _shownConsecutiveNgs = snapshot.ShownConsecutiveNgs;

        ShownUnits.Clear();
        ShownUnits.EnsureCapacity(snapshot.ShownUnits.Count);
        ShownUnits.AddRange(snapshot.ShownUnits);

        ScopeTotals.Clear();
        ScopeTotals.EnsureCapacity(snapshot.ScopeTotals.Count);
        foreach (var kv in snapshot.ScopeTotals)
        {
            ScopeTotals[kv.Key] = kv.Value;
        }

        ConsecutiveNg.Clear();
        ConsecutiveNg.EnsureCapacity(snapshot.ConsecutiveNg.Count);
        foreach (var kv in snapshot.ConsecutiveNg)
        {
            ConsecutiveNg[kv.Key] = kv.Value;
        }

        AppliedCount = snapshot.SourceUnitCount;
        _firstUnitRef = snapshot.FirstUnitRef;
        LastUnitRef = snapshot.LastUnitRef;
        ScopeSig = snapshot.ScopeSig;
        FilterSig = snapshot.EffectiveFilterSig;

        _displayList.Reset(ShownUnits, _shownPassCounts, _shownConsecutiveNgs, ScopeTotals, settings);
        DisplayListReplaced?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public void Rebuild(UnitFilterSpec spec, OtpSettings settings) =>
        RebuildCore(spec, settings?.MachinesByName, settings?.Machines);

    // Rebuild entire display table (on filter change or new log load), reusing cached rows and backing buffers.
    public void Rebuild(UnitFilterSpec spec, IReadOnlyDictionary<string, MachineConfig>? settings = null) =>
        RebuildCore(spec, settings, machines: null);

    private void RebuildCore(
        UnitFilterSpec spec,
        IReadOnlyDictionary<string, MachineConfig>? settings,
        IReadOnlyList<MachineConfig>? machines)
    {
        ArgumentNullException.ThrowIfNull(spec);

        string expectedSrc = ResolveExpectedSource(spec, machines, settings);
        bool hasSrc = expectedSrc.Length > 0;
        string pmntPat = spec.PmntPattern ?? string.Empty;
        bool hasPmnt = pmntPat.Length > 0;
        string panelPat = spec.PanelPattern ?? string.Empty;
        bool hasPanel = panelPat.Length > 0;
        DateTime? startDt = spec.StartTime;
        DateTime? endDt = spec.EndTime;

        string baseScopeSig = BuildBaseScopeSig(expectedSrc, panelPat, startDt, endDt);
        string scopeSig = BuildScopeSig(baseScopeSig, pmntPat);
        UnitRecord? firstUnit = AllUnits.Count > 0 ? AllUnits[0] : null;
        UnitRecord? lastUnit = AllUnits.Count > 0 ? AllUnits[^1] : null;
        bool dataChanged = AppliedCount != AllUnits.Count
            || !ReferenceEquals(_firstUnitRef, firstUnit)
            || !ReferenceEquals(LastUnitRef, lastUnit);

        // 1. Base scope (Machine, Panel, Time - excludes PMNT filter to retain faulty PMNT stats on Tab 2)
        bool baseRebuilt = false;
        if (dataChanged || BaseScopeSig != baseScopeSig)
        {
            baseRebuilt = true;
            EnsureBaseScopeMutable(preserveContents: false);
            PopulateBaseScope(AllUnits, _baseScopeUnits, hasSrc, expectedSrc, hasPanel, panelPat, startDt, endDt, CancellationToken.None);
            BaseScopeSig = baseScopeSig;
        }

        // 2. Full scope (adds PMNT filter) + total runs and consecutive NG streak per machine & PMNT
        if (baseRebuilt || ScopeSig != scopeSig)
        {
            EnsureScopeMutable(preserveContents: false);
            PopulateScopeAndCounters(
                _baseScopeUnits,
                _scopeUnits,
                ScopeTotals,
                ConsecutiveNg,
                _scopedPassCounts,
                _unitConsecutiveNgs,
                hasPmnt,
                pmntPat,
                CancellationToken.None);
            ScopeSig = scopeSig;
        }

        // 3. Display projection from the Stage-3 filter spec (Status / API / DefectType / API Defect Code); row view-models are materialized lazily by DisplayList
        PopulateShownProjection(
            _scopeUnits,
            _scopedPassCounts,
            _unitConsecutiveNgs,
            spec,
            ShownUnits,
            _shownPassCounts,
            _shownConsecutiveNgs,
            CancellationToken.None);

        _displayList.Reset(ShownUnits, _shownPassCounts, _shownConsecutiveNgs, ScopeTotals, settings);

        AppliedCount = AllUnits.Count;
        _firstUnitRef = firstUnit;
        LastUnitRef = lastUnit;
        FilterSig = BuildEffectiveFilterSig(spec, expectedSrc);
        DisplayListReplaced?.Invoke(this, EventArgs.Empty);
    }

    private static string BuildBaseScopeSig(string expectedSrc, string panelPat, DateTime? startDt, DateTime? endDt) =>
        $"{UnitFilterSpec.EscapeSignaturePart(expectedSrc)}|{UnitFilterSpec.EscapeSignaturePart(panelPat)}|{UnitFilterSpec.FormatSignatureTimestamp(startDt)}|{UnitFilterSpec.FormatSignatureTimestamp(endDt)}";

    private static string BuildScopeSig(string baseScopeSig, string pmntPat) =>
        $"{baseScopeSig}|{UnitFilterSpec.EscapeSignaturePart(pmntPat)}";

    private static string BuildEffectiveFilterSig(UnitFilterSpec spec, string expectedSrc) =>
        $"{UnitFilterSpec.EscapeSignaturePart(expectedSrc)}|{spec.Signature}";

    private static void PopulateBaseScope(
        IReadOnlyList<UnitRecord> allUnits,
        List<UnitRecord> destination,
        bool hasSrc,
        string expectedSrc,
        bool hasPanel,
        string panelPat,
        DateTime? startDt,
        DateTime? endDt,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        destination.Clear();
        int count = allUnits.Count;
        destination.EnsureCapacity(count);

        if (!hasSrc && !hasPanel && startDt is null && endDt is null)
        {
            CopyReadOnlyList(allUnits, destination, cancellationToken);
            return;
        }

        for (int i = 0; i < count; i++)
        {
            if ((i & 4095) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            var u = allUnits[i];
            if (PassesBase(u, hasSrc, expectedSrc, hasPanel, panelPat, startDt, endDt))
            {
                destination.Add(u);
            }
        }
    }

    private static void CopyReadOnlyList(
        IReadOnlyList<UnitRecord> source,
        List<UnitRecord> destination,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (source is List<UnitRecord> list)
        {
            destination.AddRange(list);
            return;
        }

        if (source is UnitRecord[] array)
        {
            destination.AddRange(array);
            return;
        }

        int count = source.Count;
        for (int i = 0; i < count; i++)
        {
            if ((i & 4095) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            destination.Add(source[i]);
        }
    }

    private static void PopulateScopeAndCounters(
        IReadOnlyList<UnitRecord> baseScopeUnits,
        List<UnitRecord> scopeUnits,
        Dictionary<string, int> scopeTotals,
        Dictionary<string, int> consecutiveNg,
        Dictionary<UnitRecord, int> scopedPassCounts,
        Dictionary<UnitRecord, int> unitConsecutiveNgs,
        bool hasPmnt,
        string pmntPat,
        CancellationToken cancellationToken)
    {
        int baseCount = baseScopeUnits.Count;
        scopeUnits.Clear();
        scopeUnits.EnsureCapacity(baseCount);
        scopeTotals.Clear();
        scopedPassCounts.Clear();
        scopedPassCounts.EnsureCapacity(baseCount);
        unitConsecutiveNgs.Clear();
        unitConsecutiveNgs.EnsureCapacity(baseCount);
        consecutiveNg.Clear();

        string[] pmntTokens = hasPmnt ? UnitFilterService.ParsePmntTokens(pmntPat) : [];
        var fixtureStats = new Dictionary<FixtureKey, FixtureAccumulator>(FixtureKeyComparer.Instance);

        for (int i = 0; i < baseCount; i++)
        {
            if ((i & 4095) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            var u = baseScopeUnits[i];
            if (pmntTokens.Length > 0 && !UnitFilterService.MatchesPmntTokens(u.Pmnt, pmntTokens)) continue;

            scopeUnits.Add(u);
            if (!string.IsNullOrEmpty(u.Pmnt))
            {
                var fk = new FixtureKey(u.Source, u.Pmnt);
                ref var acc = ref CollectionsMarshal.GetValueRefOrAddDefault(fixtureStats, fk, out bool exists);
                if (!exists)
                {
                    acc.StringKey = Key(u);
                }

                int cnt = ++acc.TotalRuns;
                scopedPassCounts[u] = cnt;

                int stCnt;
                if (u.IsNg)
                {
                    stCnt = ++acc.ConsecutiveNg;
                }
                else
                {
                    acc.ConsecutiveNg = 0;
                    stCnt = 0;
                }
                unitConsecutiveNgs[u] = stCnt;
            }
            else
            {
                unitConsecutiveNgs[u] = 0;
            }
        }

        scopeTotals.EnsureCapacity(fixtureStats.Count);
        consecutiveNg.EnsureCapacity(fixtureStats.Count);
        foreach (var entry in fixtureStats.Values)
        {
            if (entry.StringKey is { } key)
            {
                scopeTotals[key] = entry.TotalRuns;
                consecutiveNg[key] = entry.ConsecutiveNg;
            }
        }
    }

    private static void PopulateShownProjection(
        IReadOnlyList<UnitRecord> scopeUnits,
        Dictionary<UnitRecord, int> scopedPassCounts,
        Dictionary<UnitRecord, int> unitConsecutiveNgs,
        UnitFilterSpec spec,
        List<UnitRecord> shownUnits,
        List<int> shownPassCounts,
        List<int> shownConsecutiveNgs,
        CancellationToken cancellationToken)
    {
        int scopeCount = scopeUnits.Count;
        shownUnits.Clear();
        shownUnits.EnsureCapacity(scopeCount);
        shownPassCounts.Clear();
        shownPassCounts.EnsureCapacity(scopeCount);
        shownConsecutiveNgs.Clear();
        shownConsecutiveNgs.EnsureCapacity(scopeCount);

        for (int i = 0; i < scopeCount; i++)
        {
            if ((i & 4095) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            var u = scopeUnits[i];
            if (!UnitFilterService.MatchesDisplayFilter(u, spec)) continue;

            shownUnits.Add(u);
            int pass = !string.IsNullOrEmpty(u.Pmnt) && scopedPassCounts.TryGetValue(u, out int scopedPass)
                ? scopedPass
                : u.PassCount;
            int consec = unitConsecutiveNgs.TryGetValue(u, out int unitConsec) ? unitConsec : 0;
            shownPassCounts.Add(pass);
            shownConsecutiveNgs.Add(consec);
        }
    }

    private static bool PassesBase(
        UnitRecord u, bool hasSrc, string expectedSrc, bool hasPanel, string panelPat, DateTime? startDt, DateTime? endDt)
    {
        if (hasSrc && !string.Equals(u.Source, expectedSrc, StringComparison.OrdinalIgnoreCase)) return false;
        if (hasPanel && !Contains(u.PanelName, panelPat)) return false;
        if ((startDt is not null || endDt is not null) && u.Timestamp is { } ts)
        {
            if (startDt is { } s && ts < s) return false;
            if (endDt is { } e && ts > e) return false;
        }
        return true;
    }

    public bool AddIncremental(UnitFilterSpec spec, OtpSettings settings) =>
        AddIncrementalCore(spec, settings?.MachinesByName, settings?.Machines);

    // Process NEW records only (AllUnits from AppliedCount onwards). Returns true if the filter scope changed.
    public bool AddIncremental(UnitFilterSpec spec, IReadOnlyDictionary<string, MachineConfig>? settings = null) =>
        AddIncrementalCore(spec, settings, machines: null);

    private bool AddIncrementalCore(
        UnitFilterSpec spec,
        IReadOnlyDictionary<string, MachineConfig>? settings,
        IReadOnlyList<MachineConfig>? machines)
    {
        ArgumentNullException.ThrowIfNull(spec);

        bool changed = false;
        HashSet<string>? dirtyKeys = null;
        string expectedSrc = ResolveExpectedSource(spec, machines, settings);
        bool hasSrc = expectedSrc.Length > 0;
        string pmntPat = spec.PmntPattern ?? string.Empty;
        string[] pmntTokens = pmntPat.Length > 0 ? UnitFilterService.ParsePmntTokens(pmntPat) : [];
        string panelPat = spec.PanelPattern ?? string.Empty;
        bool hasPanel = panelPat.Length > 0;
        int previousShownCount = ShownUnits.Count;

        for (int i = AppliedCount; i < AllUnits.Count; i++)
        {
            var u = AllUnits[i];
            if (!PassesBase(u, hasSrc, expectedSrc, hasPanel, panelPat, spec.StartTime, spec.EndTime)) continue;

            if (_baseScopeShared)
            {
                EnsureBaseScopeMutable(preserveContents: true);
            }
            _baseScopeUnits.Add(u);
            changed = true;

            if (pmntTokens.Length > 0 && !UnitFilterService.MatchesPmntTokens(u.Pmnt, pmntTokens)) continue;
            if (_scopeShared)
            {
                EnsureScopeMutable(preserveContents: true);
            }
            _scopeUnits.Add(u);

            int scopedPass = u.PassCount;
            int consec = 0;
            if (!string.IsNullOrEmpty(u.Pmnt))
            {
                string key = Key(u);
                ScopeTotals.TryGetValue(key, out int cnt);
                ScopeTotals[key] = ++cnt;
                scopedPass = cnt;
                _scopedPassCounts[u] = cnt;
                dirtyKeys ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                dirtyKeys.Add(key);

                if (u.IsNg)
                {
                    ConsecutiveNg.TryGetValue(key, out int stCnt);
                    ConsecutiveNg[key] = ++stCnt;
                    consec = stCnt;
                }
                else
                {
                    ConsecutiveNg[key] = 0;
                    consec = 0;
                }
            }
            _unitConsecutiveNgs[u] = consec;

            if (!UnitFilterService.MatchesDisplayFilter(u, spec)) continue;

            ShownUnits.Add(u);
            _shownPassCounts.Add(scopedPass);
            _shownConsecutiveNgs.Add(consec);
        }

        AppliedCount = AllUnits.Count;
        _firstUnitRef ??= AllUnits.Count > 0 ? AllUnits[0] : null;
        LastUnitRef = AllUnits.Count > 0 ? AllUnits[^1] : null;

        // "Run Count" column is n/TOTAL: when the total changes, cached rows and backing totals update in place.
        if (dirtyKeys is { Count: > 0 })
        {
            _displayList.RefreshTotalRunsForKeys(dirtyKeys, ScopeTotals);
        }

        if (ShownUnits.Count > previousShownCount)
        {
            _displayList.AppendBatch(
                previousShownCount,
                ShownUnits,
                _shownPassCounts,
                _shownConsecutiveNgs,
                ScopeTotals,
                settings);
        }

        return changed;
    }

    public bool CanApplyIncremental(
        UnitFilterSpec spec,
        IReadOnlyDictionary<string, MachineConfig>? settings = null,
        int maxUnits = 0) =>
        CanApplyIncrementalCore(spec, settings, machines: null, maxUnits);

    public bool CanApplyIncremental(
        UnitFilterSpec spec,
        OtpSettings settings,
        int maxUnits = 0) =>
        CanApplyIncrementalCore(spec, settings?.MachinesByName, settings?.Machines, maxUnits);

    private bool CanApplyIncrementalCore(
        UnitFilterSpec spec,
        IReadOnlyDictionary<string, MachineConfig>? settings,
        IReadOnlyList<MachineConfig>? machines,
        int maxUnits)
    {
        ArgumentNullException.ThrowIfNull(spec);

        int limit = maxUnits > 0 ? maxUnits : MaxRetainedUnits > 0 ? MaxRetainedUnits : 0;
        if (limit > 0 && AllUnits.Count > limit)
            return false;

        if (BaseScopeSig is null || ScopeSig is null || FilterSig is null || AllUnits.Count < AppliedCount)
            return false;

        string expectedSrc = ResolveExpectedSource(spec, machines, settings);
        string effectiveFilterSig = BuildEffectiveFilterSig(spec, expectedSrc);
        if (!string.Equals(effectiveFilterSig, FilterSig, StringComparison.Ordinal))
            return false;

        bool sameHead = AppliedCount == 0 || (AllUnits.Count > 0 && ReferenceEquals(AllUnits[0], _firstUnitRef));
        bool sameTail = AppliedCount == 0 || (AppliedCount <= AllUnits.Count && ReferenceEquals(AllUnits[AppliedCount - 1], LastUnitRef));
        return sameHead && sameTail;
    }

    public bool Update(
        UnitFilterSpec spec,
        OtpSettings settings,
        int maxUnits = 0,
        int trimBatch = -1,
        string? archivePath = "",
        IExportService? exportService = null) =>
        UpdateCore(spec, settings?.MachinesByName, settings?.Machines, maxUnits, trimBatch, archivePath, exportService);

    public bool Update(
        UnitFilterSpec spec,
        IReadOnlyDictionary<string, MachineConfig>? settings = null,
        int maxUnits = 0,
        int trimBatch = -1,
        string? archivePath = "",
        IExportService? exportService = null) =>
        UpdateCore(spec, settings, machines: null, maxUnits, trimBatch, archivePath, exportService);

    private bool UpdateCore(
        UnitFilterSpec spec,
        IReadOnlyDictionary<string, MachineConfig>? settings,
        IReadOnlyList<MachineConfig>? machines,
        int maxUnits,
        int trimBatch,
        string? archivePath,
        IExportService? exportService)
    {
        ArgumentNullException.ThrowIfNull(spec);

        InvokeSlidingWindowTrim(maxUnits, trimBatch, archivePath, exportService);
        if (CanApplyIncrementalCore(spec, settings, machines, maxUnits))
        {
            return AddIncrementalCore(spec, settings, machines);
        }
        RebuildCore(spec, settings, machines);
        return true;
    }
}
