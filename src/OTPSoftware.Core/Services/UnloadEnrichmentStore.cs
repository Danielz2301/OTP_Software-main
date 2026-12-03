using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;

namespace OTPSoftware.Core.Services;

/// <summary>
/// Thread-safe enrichment store keyed by <c>(Machine, PanelName)</c> (case-insensitive),
/// LRU-bounded when <c>capacity &gt; 0</c> or unbounded when <c>capacity &lt;= 0</c>.
/// </summary>
public sealed class UnloadEnrichmentStore : IUnloadEnrichmentStore
{
    public const int DefaultCapacity = 50_000;
    public const int MaxRunsPerPanel = 20;
    internal static readonly TimeSpan MaxForwardMatchWindow = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan MaxBackwardClockSkew = TimeSpan.FromSeconds(60);

    private readonly int _capacity;
    private readonly bool _isUnbounded;
    private readonly TimeProvider _timeProvider;
    private readonly Lock _syncLock = new();
    private readonly Dictionary<MachinePanelKey, LinkedListNode<CacheEntry>> _map;
    private readonly LinkedList<CacheEntry> _lruList = new();
    private readonly Dictionary<string, List<MachinePanelKey>> _keysByPanel = new(StringComparer.OrdinalIgnoreCase);

    private readonly record struct MachinePanelKey(string Machine, string PanelName);

    private readonly record struct StoredRun(UnloadRecordInfo Record, long InsertedUtcTicks);

    private sealed record CacheEntry(MachinePanelKey Key, PanelRunBucket Bucket);

    private sealed class PanelRunBucket
    {
        private readonly List<StoredRun> _runs = [];

        public void AddOrUpdate(UnloadRecordInfo info, long insertedUtcTicks)
        {
            // Keep chronological ascending order capped at newest MaxRunsPerPanel runs.
            DateTime ts = info.Timestamp ?? DateTime.MinValue;
            for (int i = 0; i < _runs.Count; i++)
            {
                DateTime existingTs = _runs[i].Record.Timestamp ?? DateTime.MinValue;
                if (existingTs == ts)
                {
                    _runs[i] = new StoredRun(info, insertedUtcTicks);
                    return;
                }
            }

            int insertIdx = _runs.Count;
            while (insertIdx > 0 && (_runs[insertIdx - 1].Record.Timestamp ?? DateTime.MinValue) > ts)
            {
                insertIdx--;
            }

            _runs.Insert(insertIdx, new StoredRun(info, insertedUtcTicks));
            if (_runs.Count > MaxRunsPerPanel)
            {
                _runs.RemoveAt(0);
            }
        }

        public bool IsEmpty => _runs.Count == 0;

        public int PruneExpired(long cutoffTicks, long cutoffUtcTicks)
        {
            if (_runs.Count == 0)
                return 0;

            int removed = 0;
            for (int i = _runs.Count - 1; i >= 0; i--)
            {
                var run = _runs[i];
                bool expired = run.Record.Timestamp is { } ts
                    ? ts.Ticks < cutoffTicks
                    : run.InsertedUtcTicks < cutoffUtcTicks;
                if (expired)
                {
                    _runs.RemoveAt(i);
                    removed++;
                }
            }

            return removed;
        }

        public UnloadRecordInfo[] GetAllRuns()
        {
            if (_runs.Count == 0)
                return [];

            var result = new UnloadRecordInfo[_runs.Count];
            for (int i = 0; i < _runs.Count; i++)
            {
                result[i] = _runs[i].Record;
            }
            return result;
        }

        public UnloadRecordInfo? GetNewest() => _runs.Count > 0 ? _runs[^1].Record : null;

        public UnloadRecordInfo? GetClosest(DateTime targetTimestamp)
        {
            if (_runs.Count == 0)
                return null;

            if (targetTimestamp == DateTime.MinValue)
                return _runs[^1].Record;

            UnloadRecordInfo? bestForward = null;
            long bestForwardDelta = long.MaxValue;
            UnloadRecordInfo? bestBackward = null;
            long bestBackwardDelta = long.MaxValue;

            // Scan newest-to-oldest so exact timestamp ties prefer the newer run via strict '<'.
            for (int i = _runs.Count - 1; i >= 0; i--)
            {
                var candidate = _runs[i].Record;
                if (candidate.Timestamp is not { } candTs || candTs == DateTime.MinValue)
                    continue;

                long deltaTicks = ComputeSignedDeltaTicks(candTs, targetTimestamp);
                if (deltaTicks >= 0)
                {
                    if (deltaTicks <= MaxForwardMatchWindow.Ticks && deltaTicks < bestForwardDelta)
                    {
                        bestForward = candidate;
                        bestForwardDelta = deltaTicks;
                    }
                }
                else
                {
                    long backwardDelta = -deltaTicks;
                    if (backwardDelta <= MaxBackwardClockSkew.Ticks && backwardDelta < bestBackwardDelta)
                    {
                        bestBackward = candidate;
                        bestBackwardDelta = backwardDelta;
                    }
                }
            }

            return bestForward ?? bestBackward;
        }

        private static long ComputeSignedDeltaTicks(DateTime candidateTs, DateTime targetTs)
        {
            bool hasMixedUtcAndLocal =
                (candidateTs.Kind == DateTimeKind.Utc && targetTs.Kind == DateTimeKind.Local) ||
                (candidateTs.Kind == DateTimeKind.Local && targetTs.Kind == DateTimeKind.Utc);

            long candTicks = hasMixedUtcAndLocal ? candidateTs.ToUniversalTime().Ticks : candidateTs.Ticks;
            long targetTicks = hasMixedUtcAndLocal ? targetTs.ToUniversalTime().Ticks : targetTs.Ticks;
            return candTicks - targetTicks;
        }
    }

    private sealed class MachinePanelKeyComparer : IEqualityComparer<MachinePanelKey>
    {
        internal static readonly MachinePanelKeyComparer Instance = new();

        public bool Equals(MachinePanelKey x, MachinePanelKey y) =>
            string.Equals(x.Machine, y.Machine, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(x.PanelName, y.PanelName, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode(MachinePanelKey obj)
        {
            var hc = new HashCode();
            hc.Add(obj.Machine, StringComparer.OrdinalIgnoreCase);
            hc.Add(obj.PanelName, StringComparer.OrdinalIgnoreCase);
            return hc.ToHashCode();
        }
    }

    public UnloadEnrichmentStore(int capacity = DefaultCapacity, TimeProvider? timeProvider = null)
    {
        _isUnbounded = capacity <= 0;
        _capacity = _isUnbounded ? 0 : capacity;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _map = new Dictionary<MachinePanelKey, LinkedListNode<CacheEntry>>(
            _isUnbounded ? 256 : _capacity,
            MachinePanelKeyComparer.Instance);
    }

    public int Count
    {
        get
        {
            lock (_syncLock)
            {
                return _map.Count;
            }
        }
    }

    public void Upsert(UnloadRecordInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        if (string.IsNullOrWhiteSpace(info.PanelName))
            return;

        long insertedUtcTicks = _timeProvider.GetUtcNow().UtcTicks;
        var key = CreateKey(info.Machine, info.PanelName);
        lock (_syncLock)
        {
            UpsertLocked(key, info, insertedUtcTicks);
        }
    }

    public void UpsertRange(IEnumerable<UnloadRecordInfo> infos)
    {
        if (infos is null)
            return;

        long insertedUtcTicks = _timeProvider.GetUtcNow().UtcTicks;
        lock (_syncLock)
        {
            foreach (var info in infos)
            {
                if (info is null || string.IsNullOrWhiteSpace(info.PanelName))
                    continue;

                var key = CreateKey(info.Machine, info.PanelName);
                UpsertLocked(key, info, insertedUtcTicks);
            }
        }
    }

    public bool TryGet(string machine, string panelName, out UnloadRecordInfo? info) =>
        TryGet(machine, panelName, targetTimestamp: null, out info);

    public bool TryGet(string machine, string panelName, DateTime? targetTimestamp, out UnloadRecordInfo? info)
    {
        if (string.IsNullOrWhiteSpace(panelName))
        {
            info = null;
            return false;
        }

        var key = CreateKey(machine, panelName);
        lock (_syncLock)
        {
            if (_map.TryGetValue(key, out var node))
            {
                TouchNodeLocked(node);
                var bucket = node.Value.Bucket;
                info = targetTimestamp is { } ts && ts != DateTime.MinValue
                    ? bucket.GetClosest(ts)
                    : bucket.GetNewest();
                return info is not null;
            }
        }

        info = null;
        return false;
    }

    public IReadOnlyList<UnloadRecordInfo> GetRuns(string? machine, string panelName)
    {
        if (string.IsNullOrWhiteSpace(panelName))
            return [];

        string targetPanel = panelName.Trim();
        lock (_syncLock)
        {
            if (!string.IsNullOrWhiteSpace(machine))
            {
                var key = CreateKey(machine, targetPanel);
                if (_map.TryGetValue(key, out var node))
                {
                    TouchNodeLocked(node);
                    return node.Value.Bucket.GetAllRuns();
                }

                return [];
            }

            if (!_keysByPanel.TryGetValue(targetPanel, out var keys) || keys.Count == 0)
                return [];

            if (keys.Count == 1)
            {
                if (_map.TryGetValue(keys[0], out var singleNode))
                {
                    TouchNodeLocked(singleNode);
                    return singleNode.Value.Bucket.GetAllRuns();
                }

                return [];
            }

            var combined = new List<UnloadRecordInfo>();
            for (int i = 0; i < keys.Count; i++)
            {
                if (_map.TryGetValue(keys[i], out var node))
                {
                    TouchNodeLocked(node);
                    combined.AddRange(node.Value.Bucket.GetAllRuns());
                }
            }

            if (combined.Count > 1)
            {
                combined.Sort(static (a, b) =>
                    (a.Timestamp ?? DateTime.MinValue).CompareTo(b.Timestamp ?? DateTime.MinValue));
            }

            return combined;
        }
    }

    public int EnrichUnits(IEnumerable<UnitRecord> units)
    {
        if (units is null)
            return 0;

        int updated = 0;
        foreach (var unit in units)
        {
            if (unit is null || string.IsNullOrWhiteSpace(unit.PanelName))
                continue;

            if (!TryGet(unit.Source, unit.PanelName, unit.Timestamp, out var info) || info is null)
                continue;

            if (Equals(unit.UnloadInfo, info))
                continue;

            unit.ApplyUnloadInfo(info);
            updated++;
        }

        return updated;
    }

    public int PruneExpired(long cutoffTicks)
    {
        if (cutoffTicks <= 0)
            return 0;

        DateTime cutoffLocal = new(Math.Min(cutoffTicks, DateTime.MaxValue.Ticks), DateTimeKind.Unspecified);
        return PruneExpired(cutoffLocal);
    }

    public int PruneExpired(DateTime cutoffLocal)
    {
        if (cutoffLocal.Ticks <= 0)
            return 0;

        TimeZoneInfo tz = _timeProvider.LocalTimeZone ?? TimeZoneInfo.Local;
        long cutoffLocalTicks;
        long cutoffUtcTicks;

        if (cutoffLocal.Kind == DateTimeKind.Utc)
        {
            cutoffUtcTicks = cutoffLocal.Ticks;
            cutoffLocalTicks = ConvertUtcToLocalTicks(cutoffLocal, tz);
        }
        else
        {
            cutoffLocalTicks = cutoffLocal.Ticks;
            cutoffUtcTicks = ComputeCutoffUtcTicks(cutoffLocal, tz);
        }

        return PruneExpiredCore(cutoffLocalTicks, cutoffUtcTicks);
    }

    private int PruneExpiredCore(long cutoffTicks, long cutoffUtcTicks)
    {
        if (cutoffTicks <= 0 && cutoffUtcTicks <= 0)
            return 0;

        lock (_syncLock)
        {
            if (_map.Count == 0)
                return 0;

            int totalRemoved = 0;
            List<LinkedListNode<CacheEntry>>? emptyNodes = null;

            foreach (var pair in _map)
            {
                var node = pair.Value;
                var entry = node.Value;
                int removed = entry.Bucket.PruneExpired(cutoffTicks, cutoffUtcTicks);
                if (removed <= 0)
                    continue;

                totalRemoved += removed;
                if (entry.Bucket.IsEmpty)
                {
                    emptyNodes ??= [];
                    emptyNodes.Add(node);
                }
            }

            if (emptyNodes is not null)
            {
                for (int i = 0; i < emptyNodes.Count; i++)
                {
                    var node = emptyNodes[i];
                    var key = node.Value.Key;
                    _map.Remove(key);
                    if (!_isUnbounded && node.List is not null)
                    {
                        _lruList.Remove(node);
                    }
                    RemoveKeyFromPanelIndexLocked(key);
                }
            }

            return totalRemoved;
        }
    }

    private static long ComputeCutoffUtcTicks(DateTime cutoffLocal, TimeZoneInfo tz)
    {
        DateTime unspecified = DateTime.SpecifyKind(cutoffLocal, DateTimeKind.Unspecified);
        DateTime validLocal = ResolveValidLocalTime(unspecified, tz);

        try
        {
            return TimeZoneInfo.ConvertTimeToUtc(validLocal, tz).Ticks;
        }
        catch (ArgumentOutOfRangeException)
        {
            return validLocal.Ticks <= TimeSpan.TicksPerDay ? DateTime.MinValue.Ticks : DateTime.MaxValue.Ticks;
        }
    }

    private static long ConvertUtcToLocalTicks(DateTime cutoffUtc, TimeZoneInfo tz)
    {
        DateTime utc = DateTime.SpecifyKind(cutoffUtc, DateTimeKind.Utc);
        try
        {
            return TimeZoneInfo.ConvertTimeFromUtc(utc, tz).Ticks;
        }
        catch (ArgumentOutOfRangeException)
        {
            return utc.Ticks <= TimeSpan.TicksPerDay ? DateTime.MinValue.Ticks : DateTime.MaxValue.Ticks;
        }
    }

    private static DateTime ResolveValidLocalTime(DateTime unspecified, TimeZoneInfo tz)
    {
        if (!tz.IsInvalidTime(unspecified))
            return unspecified;

        DateTime candidate = unspecified;
        const int maxGapMinutes = 24 * 60;
        for (int i = 0; i < maxGapMinutes && candidate <= DateTime.MaxValue.AddMinutes(-1); i++)
        {
            candidate = candidate.AddMinutes(1);
            if (!tz.IsInvalidTime(candidate))
            {
                return candidate;
            }
        }

        return unspecified;
    }

    public void Clear()
    {
        lock (_syncLock)
        {
            _map.Clear();
            _lruList.Clear();
            _keysByPanel.Clear();
        }
    }

    private void TouchNodeLocked(LinkedListNode<CacheEntry> node)
    {
        if (_isUnbounded)
            return;

        if (!ReferenceEquals(_lruList.First, node))
        {
            _lruList.Remove(node);
            _lruList.AddFirst(node);
        }
    }

    private void UpsertLocked(MachinePanelKey key, UnloadRecordInfo info, long insertedUtcTicks)
    {
        if (_map.TryGetValue(key, out var existingNode))
        {
            TouchNodeLocked(existingNode);
            existingNode.Value.Bucket.AddOrUpdate(info, insertedUtcTicks);
            return;
        }

        if (!_isUnbounded && _map.Count >= _capacity && _lruList.Last is { } reusedNode)
        {
            MachinePanelKey evictedKey = reusedNode.Value.Key;
            _lruList.RemoveLast();
            _map.Remove(evictedKey);
            RemoveKeyFromPanelIndexLocked(evictedKey);

            var recycledBucket = new PanelRunBucket();
            recycledBucket.AddOrUpdate(info, insertedUtcTicks);
            reusedNode.Value = new CacheEntry(key, recycledBucket);
            _lruList.AddFirst(reusedNode);
            _map[key] = reusedNode;
            AddKeyToPanelIndexLocked(key);
            return;
        }

        var bucket = new PanelRunBucket();
        bucket.AddOrUpdate(info, insertedUtcTicks);
        var newNode = new LinkedListNode<CacheEntry>(new CacheEntry(key, bucket));
        if (!_isUnbounded)
        {
            _lruList.AddFirst(newNode);
        }
        _map[key] = newNode;
        AddKeyToPanelIndexLocked(key);
    }

    private void AddKeyToPanelIndexLocked(MachinePanelKey key)
    {
        if (!_keysByPanel.TryGetValue(key.PanelName, out var list))
        {
            list = new List<MachinePanelKey>(1);
            _keysByPanel[key.PanelName] = list;
        }

        list.Add(key);
    }

    private void RemoveKeyFromPanelIndexLocked(MachinePanelKey key)
    {
        if (!_keysByPanel.TryGetValue(key.PanelName, out var list))
            return;

        for (int i = list.Count - 1; i >= 0; i--)
        {
            if (MachinePanelKeyComparer.Instance.Equals(list[i], key))
            {
                list.RemoveAt(i);
                break;
            }
        }

        if (list.Count == 0)
        {
            _keysByPanel.Remove(key.PanelName);
        }
    }

    private static MachinePanelKey CreateKey(string? machine, string panelName) =>
        new((machine ?? string.Empty).Trim(), panelName.Trim());
}
