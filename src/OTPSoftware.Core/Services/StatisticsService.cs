namespace OTPSoftware.Core.Services;

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;

/// <summary>
/// Calculation engine for KPI statistics, PMNT fixture defect rankings, and cumulative error chart data.
/// </summary>
public sealed partial class StatisticsService : IStatisticsService
{
    private static readonly SearchValues<char> DefectParamSeparators = SearchValues.Create(",|;");
    private static readonly SearchValues<char> DefectKeyValueDelimiters = SearchValues.Create("=:");
    private static readonly SearchValues<char> DefectTokenTrimChars = SearchValues.Create("[] \t\r\n");

    private readonly Dictionary<string, MesParameterSpec>? _customSpecs;

    public StatisticsService(IReadOnlyDictionary<string, MesParameterSpec>? customSpecs = null)
    {
        if (customSpecs is null || customSpecs.Count == 0)
        {
            return;
        }

        var normalized = new Dictionary<string, MesParameterSpec>(StringComparer.OrdinalIgnoreCase);
        foreach (var (rawKey, spec) in customSpecs)
        {
            if (string.IsNullOrWhiteSpace(rawKey) || spec is null)
            {
                continue;
            }

            ReadOnlySpan<char> trimmed = rawKey.AsSpan().Trim();
            string canonical = TryCanonicalizeOpticalKey(trimmed);
            string key = canonical.Length > 0 ? canonical : trimmed.ToString();
            normalized[key] = spec;
        }

        if (normalized.Count > 0)
        {
            _customSpecs = normalized;
        }
    }
    private readonly record struct TrackStreakKey(string Machine, string Pmnt);

    private sealed class TrackStreakKeyComparer : IEqualityComparer<TrackStreakKey>
    {
        public static readonly TrackStreakKeyComparer Instance = new();

        public bool Equals(TrackStreakKey x, TrackStreakKey y) =>
            string.Equals(x.Machine, y.Machine, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(x.Pmnt, y.Pmnt, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode(TrackStreakKey obj)
        {
            var hc = new HashCode();
            hc.Add(obj.Machine, StringComparer.OrdinalIgnoreCase);
            hc.Add(obj.Pmnt, StringComparer.OrdinalIgnoreCase);
            return hc.ToHashCode();
        }
    }

    private sealed class MachinePmntStreakInfo
    {
        public string Machine { get; init; } = string.Empty;
        public string Pmnt { get; init; } = string.Empty;
        public int CurrentStreak { get; set; }
        public int MaxStreak { get; set; }
        public int ScopeNgCount { get; set; }
        public int ScopeMaxIndex { get; set; }
        public DateTime LastTimestamp { get; set; }
        public int LastIndex { get; set; }
        public bool HasPrevious { get; set; }
    }

    private sealed class PmntDisplayCountInfo
    {
        public int Count { get; set; }
        public int MaxIndex { get; set; }
    }

    private static string TrimOrEmpty(string? value) =>
        string.IsNullOrWhiteSpace(value) ? string.Empty : value.Trim();

    private static void AccumulateDefectCounts(
        IReadOnlyList<string>? errors,
        ref int xylv,
        ref int powerOn,
        ref int powerOff,
        ref int flicker)
    {
        if (errors is null)
        {
            return;
        }

        for (int i = 0; i < errors.Count; i++)
        {
            string e = errors[i];
            if (string.Equals(e, "XYLV", StringComparison.OrdinalIgnoreCase))
            {
                xylv++;
            }
            else if (string.Equals(e, "POWERON", StringComparison.OrdinalIgnoreCase))
            {
                powerOn++;
            }
            else if (string.Equals(e, "POWEROFF", StringComparison.OrdinalIgnoreCase))
            {
                powerOff++;
            }
            else if (string.Equals(e, "FLICKER", StringComparison.OrdinalIgnoreCase))
            {
                flicker++;
            }
        }
    }

    private static void AccumulateUnitStreak(
        UnitRecord unit,
        Dictionary<TrackStreakKey, MachinePmntStreakInfo> streakDict,
        ref HashSet<TrackStreakKey>? outOfOrderKeys,
        bool checkOrder)
    {
        string pmnt = TrimOrEmpty(unit.Pmnt);
        if (pmnt.Length == 0)
        {
            return;
        }

        string machine = TrimOrEmpty(unit.Source);
        var key = new TrackStreakKey(machine, pmnt);
        ref var info = ref CollectionsMarshal.GetValueRefOrAddDefault(streakDict, key, out bool exists);
        if (!exists || info is null)
        {
            info = new MachinePmntStreakInfo
            {
                Machine = machine,
                Pmnt = pmnt
            };
        }

        if (checkOrder)
        {
            DateTime ts = unit.Timestamp ?? DateTime.MinValue;
            if (info.HasPrevious && (ts < info.LastTimestamp || (ts == info.LastTimestamp && unit.Index < info.LastIndex)))
            {
                outOfOrderKeys ??= new HashSet<TrackStreakKey>(TrackStreakKeyComparer.Instance);
                outOfOrderKeys.Add(key);
                return;
            }

            info.LastTimestamp = ts;
            info.LastIndex = unit.Index;
            info.HasPrevious = true;
        }

        if (!unit.IsNg)
        {
            info.CurrentStreak = 0;
            return;
        }

        int curStreak = ++info.CurrentStreak;
        if (curStreak > info.MaxStreak)
        {
            info.MaxStreak = curStreak;
        }

        info.ScopeNgCount++;
        if (unit.Index > info.ScopeMaxIndex)
        {
            info.ScopeMaxIndex = unit.Index;
        }
    }

    private static Dictionary<TrackStreakKey, MachinePmntStreakInfo> ComputeStreakDictionary(
        IReadOnlyList<UnitRecord> sourceUnits,
        out int resortedUnitsCount)
    {
        resortedUnitsCount = 0;
        var streakDict = new Dictionary<TrackStreakKey, MachinePmntStreakInfo>(TrackStreakKeyComparer.Instance);
        if (sourceUnits.Count == 0)
        {
            return streakDict;
        }

        HashSet<TrackStreakKey>? outOfOrderKeys = null;
        for (int i = 0; i < sourceUnits.Count; i++)
        {
            var u = sourceUnits[i];
            if (u is not null)
            {
                AccumulateUnitStreak(u, streakDict, ref outOfOrderKeys, checkOrder: true);
            }
        }

        if (outOfOrderKeys is { Count: > 0 })
        {
            resortedUnitsCount = FixOutOfOrderStreaks(sourceUnits, outOfOrderKeys, streakDict);
        }

        return streakDict;
    }

    private static int FixOutOfOrderStreaks(
        IReadOnlyList<UnitRecord> sourceUnits,
        HashSet<TrackStreakKey> outOfOrderKeys,
        Dictionary<TrackStreakKey, MachinePmntStreakInfo> streakDict)
    {
        foreach (var key in outOfOrderKeys)
        {
            if (streakDict.TryGetValue(key, out var info))
            {
                info.CurrentStreak = 0;
                info.MaxStreak = 0;
                info.ScopeNgCount = 0;
                info.ScopeMaxIndex = 0;
                info.HasPrevious = false;
            }
        }

        var ordered = new List<(UnitRecord Unit, DateTime Timestamp, int Index, int Sequence)>();
        for (int i = 0; i < sourceUnits.Count; i++)
        {
            var u = sourceUnits[i];
            if (u is null)
            {
                continue;
            }

            string pmnt = TrimOrEmpty(u.Pmnt);
            if (pmnt.Length == 0)
            {
                continue;
            }

            var key = new TrackStreakKey(TrimOrEmpty(u.Source), pmnt);
            if (outOfOrderKeys.Contains(key))
            {
                ordered.Add((u, u.Timestamp ?? DateTime.MinValue, u.Index, i));
            }
        }

        ordered.Sort(static (a, b) =>
        {
            int cmp = a.Timestamp.CompareTo(b.Timestamp);
            if (cmp != 0)
            {
                return cmp;
            }

            cmp = a.Index.CompareTo(b.Index);
            return cmp != 0 ? cmp : a.Sequence.CompareTo(b.Sequence);
        });

        HashSet<TrackStreakKey>? unused = null;
        for (int i = 0; i < ordered.Count; i++)
        {
            AccumulateUnitStreak(ordered[i].Unit, streakDict, ref unused, checkOrder: false);
        }

        return ordered.Count;
    }

    public UnitStatisticsResult GetUnitStatistics(
        IReadOnlyList<UnitRecord> units,
        UnitStatusFilter filterStatus = UnitStatusFilter.All,
        int consecutiveNgThreshold = 3) =>
        GetUnitStatistics(units, filterStatus, consecutiveNgThreshold, displayFilter: null, streakSourceUnits: null);

    public UnitStatisticsResult GetUnitStatistics(
        IReadOnlyList<UnitRecord> units,
        UnitStatusFilter filterStatus,
        int consecutiveNgThreshold,
        UnitFilterSpec? displayFilter) =>
        GetUnitStatistics(units, filterStatus, consecutiveNgThreshold, displayFilter, streakSourceUnits: null);

    public UnitStatisticsResult GetUnitStatistics(
        IReadOnlyList<UnitRecord> units,
        UnitStatusFilter filterStatus,
        int consecutiveNgThreshold,
        UnitFilterSpec? displayFilter,
        IReadOnlyList<UnitRecord>? streakSourceUnits) =>
        ComputeUnitStatistics(units, filterStatus, consecutiveNgThreshold, displayFilter, streakSourceUnits, out _);

    internal UnitStatisticsResult ComputeUnitStatistics(
        IReadOnlyList<UnitRecord> units,
        UnitStatusFilter filterStatus,
        int consecutiveNgThreshold,
        UnitFilterSpec? displayFilter,
        IReadOnlyList<UnitRecord>? streakSourceUnits,
        out int resortedUnitsCount)
    {
        resortedUnitsCount = 0;
        int totalScope = 0;
        int scopeNgCount = 0;
        int scopeXylv = 0;
        int scopePon = 0;
        int scopePoff = 0;
        int scopeFlick = 0;
        int displayTotal = 0;
        int okCount = 0;
        int ngCount = 0;
        int xylv = 0;
        int pon = 0;
        int poff = 0;
        int flick = 0;

        UnitFilterSpec? effectiveSpec = displayFilter is not null
            ? (displayFilter.Status == UnitStatusFilter.All && filterStatus != UnitStatusFilter.All
                ? displayFilter with { Status = filterStatus }
                : displayFilter)
            : (filterStatus == UnitStatusFilter.All
                ? null
                : new UnitFilterSpec { Status = filterStatus });

        var displayPmntDict = new Dictionary<string, PmntDisplayCountInfo>(StringComparer.OrdinalIgnoreCase);
        var inlineStreakDict = streakSourceUnits is null
            ? new Dictionary<TrackStreakKey, MachinePmntStreakInfo>(TrackStreakKeyComparer.Instance)
            : null;
        var scopeNgKeys = streakSourceUnits is not null
            ? new HashSet<TrackStreakKey>(TrackStreakKeyComparer.Instance)
            : null;

        HashSet<TrackStreakKey>? outOfOrderKeys = null;

        if (units != null)
        {
            for (int i = 0; i < units.Count; i++)
            {
                var u = units[i];
                if (u == null)
                {
                    continue;
                }

                totalScope++;
                bool hasErr = u.IsNg;
                string pmnt = TrimOrEmpty(u.Pmnt);

                if (hasErr)
                {
                    scopeNgCount++;
                    AccumulateDefectCounts(u.Errors, ref scopeXylv, ref scopePon, ref scopePoff, ref scopeFlick);
                    if (scopeNgKeys is not null && pmnt.Length > 0)
                    {
                        scopeNgKeys.Add(new TrackStreakKey(TrimOrEmpty(u.Source), pmnt));
                    }
                }

                if (inlineStreakDict is not null)
                {
                    AccumulateUnitStreak(u, inlineStreakDict, ref outOfOrderKeys, checkOrder: true);
                }

                if (effectiveSpec is not null && !UnitFilterService.MatchesDisplayFilter(u, effectiveSpec))
                {
                    continue;
                }

                displayTotal++;
                if (!hasErr)
                {
                    okCount++;
                    continue;
                }

                ngCount++;
                AccumulateDefectCounts(u.Errors, ref xylv, ref pon, ref poff, ref flick);

                if (pmnt.Length > 0)
                {
                    ref var dispInfo = ref CollectionsMarshal.GetValueRefOrAddDefault(displayPmntDict, pmnt, out bool exists);
                    if (!exists || dispInfo is null)
                    {
                        dispInfo = new PmntDisplayCountInfo();
                    }

                    int idx = u.Index;
                    if (dispInfo.Count == 0 || idx > dispInfo.MaxIndex)
                    {
                        dispInfo.MaxIndex = idx;
                    }
                    dispInfo.Count++;
                }
            }
        }

        Dictionary<TrackStreakKey, MachinePmntStreakInfo> streakDict;
        if (streakSourceUnits is not null)
        {
            streakDict = ComputeStreakDictionary(streakSourceUnits, out resortedUnitsCount);
        }
        else
        {
            if (outOfOrderKeys is { Count: > 0 } && units is not null)
            {
                resortedUnitsCount = FixOutOfOrderStreaks(units, outOfOrderKeys, inlineStreakDict!);
            }
            streakDict = inlineStreakDict!;
        }

        int scopeOkCount = totalScope - scopeNgCount;
        double scopeNgRate = totalScope > 0 ? ((double)scopeNgCount / totalScope) * 100.0 : 0.0;

        int maxA = 1;
        int maxB = 1;
        int maxOther = 1;
        int sumA = 0;
        int sumB = 0;

        foreach (var (pKey, info) in displayPmntDict)
        {
            if (info.Count == 0)
            {
                continue;
            }

            if (pKey.EndsWith("A", StringComparison.OrdinalIgnoreCase))
            {
                if (info.Count > maxA)
                {
                    maxA = info.Count;
                }
                sumA += info.Count;
            }
            else if (pKey.EndsWith("B", StringComparison.OrdinalIgnoreCase))
            {
                if (info.Count > maxB)
                {
                    maxB = info.Count;
                }
                sumB += info.Count;
            }
            else if (info.Count > maxOther)
            {
                maxOther = info.Count;
            }
        }

        // Aggregate per-PMNT max streak across machines for backward-compatible PmntA/PmntB/PmntOther items.
        var pmntStreakSummary = new Dictionary<string, (int CurrentStreak, int MaxStreak)>(StringComparer.OrdinalIgnoreCase);
        int effectiveThreshold = Math.Max(1, consecutiveNgThreshold);
        var alarmPmnts = new List<PmntDefectRankItem>();
        int alarmMaxA = 1;
        int alarmMaxB = 1;
        int alarmMaxOther = 1;

        foreach (var (key, entry) in streakDict)
        {
            ref var summary = ref CollectionsMarshal.GetValueRefOrAddDefault(pmntStreakSummary, entry.Pmnt, out _);
            if (entry.CurrentStreak > summary.CurrentStreak)
            {
                summary.CurrentStreak = entry.CurrentStreak;
            }
            if (entry.MaxStreak > summary.MaxStreak)
            {
                summary.MaxStreak = entry.MaxStreak;
            }

            if (entry.Pmnt.EndsWith("A", StringComparison.OrdinalIgnoreCase))
            {
                if (entry.ScopeNgCount > alarmMaxA) alarmMaxA = entry.ScopeNgCount;
            }
            else if (entry.Pmnt.EndsWith("B", StringComparison.OrdinalIgnoreCase))
            {
                if (entry.ScopeNgCount > alarmMaxB) alarmMaxB = entry.ScopeNgCount;
            }
            else if (entry.ScopeNgCount > alarmMaxOther)
            {
                alarmMaxOther = entry.ScopeNgCount;
            }
        }

        foreach (var (key, entry) in streakDict)
        {
            if (entry.CurrentStreak < effectiveThreshold)
            {
                continue;
            }

            if (scopeNgKeys is not null && !scopeNgKeys.Contains(key))
            {
                continue;
            }

            int maxCount = entry.Pmnt.EndsWith("A", StringComparison.OrdinalIgnoreCase)
                ? alarmMaxA
                : entry.Pmnt.EndsWith("B", StringComparison.OrdinalIgnoreCase)
                    ? alarmMaxB
                    : alarmMaxOther;

            alarmPmnts.Add(new PmntDefectRankItem
            {
                Machine = entry.Machine,
                Name = entry.Pmnt,
                Count = entry.ScopeNgCount,
                Streak = entry.CurrentStreak,
                MaxStreak = entry.MaxStreak,
                IsAlarm = true,
                MaxCount = maxCount,
                MaxIndex = entry.ScopeMaxIndex
            });
        }

        var listA = new List<PmntDefectRankItem>();
        var listB = new List<PmntDefectRankItem>();
        var listOther = new List<PmntDefectRankItem>();

        foreach (var (pKey, info) in displayPmntDict)
        {
            if (info.Count == 0)
            {
                continue;
            }

            pmntStreakSummary.TryGetValue(pKey, out var streakInfo);
            bool isAlarm = streakInfo.CurrentStreak >= effectiveThreshold;

            int maxCount = maxOther;
            if (pKey.EndsWith("A", StringComparison.OrdinalIgnoreCase))
            {
                maxCount = maxA;
            }
            else if (pKey.EndsWith("B", StringComparison.OrdinalIgnoreCase))
            {
                maxCount = maxB;
            }

            var item = new PmntDefectRankItem
            {
                Name = pKey,
                Count = info.Count,
                Streak = streakInfo.CurrentStreak,
                MaxStreak = streakInfo.MaxStreak,
                IsAlarm = isAlarm,
                MaxCount = maxCount,
                MaxIndex = info.MaxIndex
            };

            if (pKey.EndsWith("A", StringComparison.OrdinalIgnoreCase))
            {
                listA.Add(item);
            }
            else if (pKey.EndsWith("B", StringComparison.OrdinalIgnoreCase))
            {
                listB.Add(item);
            }
            else
            {
                listOther.Add(item);
            }
        }

        listA.Sort((x, y) => x.MaxIndex.CompareTo(y.MaxIndex));
        listB.Sort((x, y) => x.MaxIndex.CompareTo(y.MaxIndex));
        listOther.Sort((x, y) => x.MaxIndex.CompareTo(y.MaxIndex));
        alarmPmnts.Sort((x, y) => x.MaxIndex.CompareTo(y.MaxIndex));

        return new UnitStatisticsResult
        {
            TotalScope = totalScope,
            ScopeOkCount = scopeOkCount,
            ScopeNgCount = scopeNgCount,
            ScopeNgRate = scopeNgRate,
            DisplayTotal = displayTotal,
            OkCount = okCount,
            NgCount = ngCount,
            NgRate = scopeNgRate,
            ScopeXylv = scopeXylv,
            ScopePowerOn = scopePon,
            ScopePowerOff = scopePoff,
            ScopeFlicker = scopeFlick,
            Xylv = xylv,
            PowerOn = pon,
            PowerOff = poff,
            Flicker = flick,
            PmntA = listA,
            PmntB = listB,
            PmntOther = listOther,
            PmntAErrorSum = sumA,
            PmntBErrorSum = sumB,
            AlarmPmnts = alarmPmnts
        };
    }

    internal static bool MatchesPmntGroupFilter(string pmnt, PmntGroupFilter groupFilter) =>
        groupFilter switch
        {
            PmntGroupFilter.A => pmnt.EndsWith("A", StringComparison.OrdinalIgnoreCase),
            PmntGroupFilter.B => pmnt.EndsWith("B", StringComparison.OrdinalIgnoreCase),
            PmntGroupFilter.Other => !pmnt.EndsWith("A", StringComparison.OrdinalIgnoreCase) &&
                                     !pmnt.EndsWith("B", StringComparison.OrdinalIgnoreCase),
            _ => true
        };

    public ErrorChartData GetErrorChartData(
        IReadOnlyList<UnitRecord> units,
        PmntGroupFilter groupFilter = PmntGroupFilter.All,
        DefectFilterType defectFilter = DefectFilterType.All)
    {
        if (units == null || units.Count == 0)
        {
            return new ErrorChartData();
        }

        var rawNgUnits = new List<(UnitRecord Unit, string Pmnt, DateTime Timestamp, int OrderIndex)>();
        var totalsByPmnt = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        bool needsSort = false;
        long prevTicks = long.MinValue;

        foreach (var u in units)
        {
            if (u == null || !u.IsNg || u.Timestamp is not { } ts)
            {
                continue;
            }

            if (defectFilter != DefectFilterType.All)
            {
                string target = defectFilter switch
                {
                    DefectFilterType.Xylv => "XYLV",
                    DefectFilterType.PowerOn => "POWERON",
                    DefectFilterType.PowerOff => "POWEROFF",
                    DefectFilterType.Flicker => "FLICKER",
                    _ => string.Empty
                };

                bool hasTargetDefect = false;
                foreach (var err in u.Errors)
                {
                    if (string.Equals(err, target, StringComparison.OrdinalIgnoreCase))
                    {
                        hasTargetDefect = true;
                        break;
                    }
                }

                if (!hasTargetDefect)
                {
                    continue;
                }
            }

            string pmnt = string.IsNullOrWhiteSpace(u.Pmnt) ? "UNKNOWN" : u.Pmnt.Trim();
            if (!MatchesPmntGroupFilter(pmnt, groupFilter))
            {
                continue;
            }

            if (ts.Ticks < prevTicks)
            {
                needsSort = true;
            }
            prevTicks = ts.Ticks;

            totalsByPmnt[pmnt] = totalsByPmnt.GetValueOrDefault(pmnt) + 1;
            rawNgUnits.Add((u, pmnt, ts, rawNgUnits.Count));
        }

        if (rawNgUnits.Count == 0)
        {
            return new ErrorChartData();
        }

        // Stable chronological sort in-place only when input is non-monotonic
        if (needsSort)
        {
            rawNgUnits.Sort(static (a, b) =>
            {
                int cmp = a.Timestamp.Ticks.CompareTo(b.Timestamp.Ticks);
                return cmp != 0 ? cmp : a.OrderIndex.CompareTo(b.OrderIndex);
            });
        }

        // Build cumulative points and per-PMNT series using already-normalized PMNT & non-null Timestamp
        var runningCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var seriesPointsMap = new Dictionary<string, List<ErrorChartPoint>>(StringComparer.OrdinalIgnoreCase);
        var seriesGroupMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var pointsList = new List<ErrorChartPoint>(rawNgUnits.Count);

        DateTime? minTime = null;
        DateTime? maxTime = null;
        int maxErrCount = 0;

        foreach (var (u, pmnt, ts, _) in rawNgUnits)
        {
            int cumCount = runningCounts.GetValueOrDefault(pmnt) + 1;
            runningCounts[pmnt] = cumCount;

            int totalForPmnt = totalsByPmnt[pmnt];
            if (cumCount > maxErrCount)
            {
                maxErrCount = cumCount;
            }

            if (minTime == null || ts < minTime.Value)
            {
                minTime = ts;
            }

            if (maxTime == null || ts > maxTime.Value)
            {
                maxTime = ts;
            }

            string grp = pmnt.EndsWith("A", StringComparison.OrdinalIgnoreCase) ? "A"
                       : pmnt.EndsWith("B", StringComparison.OrdinalIgnoreCase) ? "B"
                       : "Other";

            string src = !string.IsNullOrWhiteSpace(u.Source) ? u.Source : "MMAPI120";

            var pt = new ErrorChartPoint
            {
                PointIndex = pointsList.Count,
                UnitIndex = u.Index,
                Pmnt = pmnt,
                Group = grp,
                Timestamp = ts,
                TimeFormatted = ts.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                ShortTime = ts.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                ErrorCount = cumCount,
                TotalPmntError = totalForPmnt,
                IsPeakForPmnt = (cumCount == totalForPmnt),
                Errors = u.Errors,
                ErrorText = string.Join(" | ", u.Errors),
                PanelName = u.PanelName ?? string.Empty,
                BluName = u.BluName ?? string.Empty,
                Source = src
            };

            pointsList.Add(pt);

            if (!seriesPointsMap.TryGetValue(pmnt, out var seriesPoints))
            {
                seriesPoints = [];
                seriesPointsMap[pmnt] = seriesPoints;
                seriesGroupMap[pmnt] = grp;
            }
            seriesPoints.Add(pt);
        }

        var seriesList = seriesPointsMap
            .Select(kvp => new ErrorChartSeries(
                kvp.Key,
                seriesGroupMap[kvp.Key],
                totalsByPmnt[kvp.Key],
                kvp.Value
            ))
            .OrderByDescending(s => s.TotalErrors)
            .ThenBy(s => s.Pmnt, StringComparer.OrdinalIgnoreCase)
            .ToList();

        string topPmnt = seriesList.Count > 0 ? seriesList[0].Pmnt : string.Empty;
        int topPmntCount = seriesList.Count > 0 ? seriesList[0].TotalErrors : 0;

        return new ErrorChartData
        {
            Points = pointsList,
            Series = seriesList,
            TotalErrors = pointsList.Count,
            UniquePmntCount = seriesPointsMap.Count,
            MaxErrorCount = maxErrCount,
            MinTime = minTime,
            MaxTime = maxTime,
            TopPmnt = topPmnt,
            TopPmntCount = topPmntCount
        };
    }

    public ParetoChartData GetParetoChartData(
        IReadOnlyList<UnitRecord> units,
        PmntGroupFilter groupFilter = PmntGroupFilter.All,
        DefectFilterType defectFilter = DefectFilterType.All,
        int topN = 10)
    {
        if (units == null || units.Count == 0)
        {
            return new ParetoChartData();
        }

        var countsByPmnt = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int totalDefects = 0;

        foreach (var u in units)
        {
            if (u == null) continue;
            if (!u.IsNg) continue;

            if (defectFilter != DefectFilterType.All)
            {
                string target = defectFilter switch
                {
                    DefectFilterType.Xylv => "XYLV",
                    DefectFilterType.PowerOn => "POWERON",
                    DefectFilterType.PowerOff => "POWEROFF",
                    DefectFilterType.Flicker => "FLICKER",
                    _ => string.Empty
                };

                bool hasTargetDefect = false;
                foreach (var err in u.Errors)
                {
                    if (string.Equals(err, target, StringComparison.OrdinalIgnoreCase))
                    {
                        hasTargetDefect = true;
                        break;
                    }
                }

                if (!hasTargetDefect) continue;
            }

            string pmnt = string.IsNullOrWhiteSpace(u.Pmnt) ? "UNKNOWN" : u.Pmnt.Trim();
            if (!MatchesPmntGroupFilter(pmnt, groupFilter))
            {
                continue;
            }

            countsByPmnt[pmnt] = countsByPmnt.GetValueOrDefault(pmnt) + 1;
            totalDefects++;
        }

        if (totalDefects == 0)
        {
            return new ParetoChartData();
        }

        var sortedPmnts = countsByPmnt
            .OrderByDescending(kvp => kvp.Value)
            .ThenBy(kvp => kvp.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        int vitalFewCount = 0;
        int runningVitalCount = 0;
        foreach (var kvp in sortedPmnts)
        {
            runningVitalCount += kvp.Value;
            vitalFewCount++;
            if ((double)runningVitalCount * 100.0 / totalDefects >= 80.0 - 1e-6)
            {
                break;
            }
        }

        var displayPmnts = topN > 0 ? sortedPmnts.Take(topN).ToList() : sortedPmnts;

        var items = new List<ParetoChartItem>(displayPmnts.Count);
        int runningCount = 0;

        foreach (var kvp in displayPmnts)
        {
            runningCount += kvp.Value;
            double pct = Math.Round((double)kvp.Value * 100.0 / totalDefects, 2);
            double cumPct = Math.Round((double)runningCount * 100.0 / totalDefects, 2);

            string grp = kvp.Key.EndsWith("A", StringComparison.OrdinalIgnoreCase) ? "A"
                       : kvp.Key.EndsWith("B", StringComparison.OrdinalIgnoreCase) ? "B"
                       : "Other";

            items.Add(new ParetoChartItem
            {
                Label = kvp.Key,
                Group = grp,
                Count = kvp.Value,
                Percentage = pct,
                CumulativePercentage = cumPct
            });
        }

        return new ParetoChartData
        {
            Items = items,
            TotalDefects = totalDefects,
            MaxCount = items.Count > 0 ? items[0].Count : 0,
            TopLabel = items.Count > 0 ? items[0].Label : string.Empty,
            VitalFewCount = vitalFewCount,
            TotalDistinctPmnts = sortedPmnts.Count
        };
    }

    private struct HourlyAccumulator(long hourTicks)
    {
        public readonly long HourTicks = hourTicks;
        public int TotalCount;
        public int NgCount;
    }

    public HourlyTrendData GetHourlyTrendData(IReadOnlyList<UnitRecord> units) =>
        GetHourlyTrendData(units, 8, 30, 20, 30, PmntGroupFilter.All);

    public HourlyTrendData GetHourlyTrendData(
        IReadOnlyList<UnitRecord> units,
        int dayShiftStartHour,
        int nightShiftStartHour) =>
        GetHourlyTrendData(units, dayShiftStartHour, 0, nightShiftStartHour, 0, PmntGroupFilter.All);

    public HourlyTrendData GetHourlyTrendData(
        IReadOnlyList<UnitRecord> units,
        int dayShiftStartHour,
        int dayShiftStartMinute,
        int nightShiftStartHour,
        int nightShiftStartMinute) =>
        GetHourlyTrendData(units, dayShiftStartHour, dayShiftStartMinute, nightShiftStartHour, nightShiftStartMinute, PmntGroupFilter.All);

    public HourlyTrendData GetHourlyTrendData(
        IReadOnlyList<UnitRecord> units,
        int dayShiftStartHour,
        int dayShiftStartMinute,
        int nightShiftStartHour,
        int nightShiftStartMinute,
        PmntGroupFilter groupFilter)
    {
        if (units == null || units.Count == 0)
        {
            return new HourlyTrendData();
        }

        var dayStart = new TimeSpan(Math.Clamp(dayShiftStartHour, 0, 23), Math.Clamp(dayShiftStartMinute, 0, 59), 0);
        var nightStart = new TimeSpan(Math.Clamp(nightShiftStartHour, 0, 23), Math.Clamp(nightShiftStartMinute, 0, 59), 0);
        if (dayStart == nightStart)
        {
            dayStart = new TimeSpan(8, 30, 0);
            nightStart = new TimeSpan(20, 30, 0);
        }

        // Single-pass aggregation without LINQ GroupBy allocations or second enumeration pass.
        var accumulators = new List<HourlyAccumulator>(24);
        Dictionary<long, int>? hourToSlot = null;
        long lastHourTicks = -1;
        int lastSlotIdx = -1;

        bool hasAnyShift = false;
        bool hasMultipleShifts = false;
        DateTime firstShiftStart = default;
        bool firstIsDayShift = false;
        DateTime minShiftStart = DateTime.MaxValue;
        DateTime maxShiftStart = DateTime.MinValue;

        for (int i = 0; i < units.Count; i++)
        {
            var u = units[i];
            if (u?.Timestamp == null)
            {
                continue;
            }

            if (groupFilter != PmntGroupFilter.All &&
                !MatchesPmntGroupFilter(TrimOrEmpty(u.Pmnt), groupFilter))
            {
                continue;
            }

            DateTime ts = u.Timestamp.Value;
            ResolveShiftBucket(ts, dayStart, nightStart, out DateTime shiftStart, out DateTime bucketStart, out bool isDayShift);

            if (!hasAnyShift)
            {
                hasAnyShift = true;
                firstShiftStart = shiftStart;
                firstIsDayShift = isDayShift;
                minShiftStart = shiftStart;
                maxShiftStart = shiftStart;
            }
            else
            {
                if (shiftStart != firstShiftStart || isDayShift != firstIsDayShift)
                {
                    hasMultipleShifts = true;
                }
                if (shiftStart < minShiftStart)
                {
                    minShiftStart = shiftStart;
                }
                if (shiftStart > maxShiftStart)
                {
                    maxShiftStart = shiftStart;
                }
            }

            long hourTicks = bucketStart.Ticks;
            int slotIdx;
            if (hourTicks == lastHourTicks && lastSlotIdx >= 0)
            {
                slotIdx = lastSlotIdx;
            }
            else
            {
                hourToSlot ??= new Dictionary<long, int>(24);
                if (!hourToSlot.TryGetValue(hourTicks, out slotIdx))
                {
                    slotIdx = accumulators.Count;
                    hourToSlot[hourTicks] = slotIdx;
                    accumulators.Add(new HourlyAccumulator(hourTicks));
                }
                lastHourTicks = hourTicks;
                lastSlotIdx = slotIdx;
            }

            var acc = accumulators[slotIdx];
            acc.TotalCount++;
            if (u.IsNg)
            {
                acc.NgCount++;
            }
            accumulators[slotIdx] = acc;
        }

        if (accumulators.Count == 0)
        {
            return new HourlyTrendData();
        }

        accumulators.Sort(static (a, b) => a.HourTicks.CompareTo(b.HourTicks));
        string labelFormat = hasMultipleShifts ? "MM-dd HH:mm" : "HH:mm";

        var buckets = new List<HourlyThroughputBucket>(accumulators.Count);
        int totalUnits = 0;
        int totalOk = 0;
        int totalNg = 0;
        int maxHourlyTotal = 0;
        double maxNgRatePercent = 0.0;

        foreach (var acc in accumulators)
        {
            var hourStart = new DateTime(acc.HourTicks);
            int totalInHour = acc.TotalCount;
            int ngInHour = acc.NgCount;
            int okInHour = totalInHour - ngInHour;
            double ngRate = totalInHour > 0 ? Math.Round((double)ngInHour * 100.0 / totalInHour, 2) : 0.0;
            double fpy = Math.Round(100.0 - ngRate, 2);

            totalUnits += totalInHour;
            totalOk += okInHour;
            totalNg += ngInHour;

            if (totalInHour > maxHourlyTotal)
            {
                maxHourlyTotal = totalInHour;
            }

            if (ngRate > maxNgRatePercent)
            {
                maxNgRatePercent = ngRate;
            }

            buckets.Add(new HourlyThroughputBucket
            {
                HourStart = hourStart,
                HourLabel = hourStart.ToString(labelFormat, CultureInfo.InvariantCulture),
                TotalCount = totalInHour,
                OkCount = okInHour,
                NgCount = ngInHour,
                NgRatePercent = ngRate,
                FpyPercent = fpy
            });
        }

        string shiftLabel = !hasAnyShift
            ? string.Empty
            : !hasMultipleShifts
                ? (firstIsDayShift ? "DAY SHIFT" : "NIGHT SHIFT")
                : minShiftStart.Date == maxShiftStart.Date
                    ? "MULTI-SHIFT"
                    : $"{minShiftStart.ToString("MM-dd", CultureInfo.InvariantCulture)} ~ {maxShiftStart.ToString("MM-dd", CultureInfo.InvariantCulture)}";

        return new HourlyTrendData
        {
            Buckets = buckets,
            TotalUnits = totalUnits,
            TotalOk = totalOk,
            TotalNg = totalNg,
            MaxHourlyTotal = maxHourlyTotal,
            MaxNgRatePercent = maxNgRatePercent,
            ShiftLabel = shiftLabel
        };
    }

    private static void ResolveShiftBucket(
        DateTime ts,
        TimeSpan dayStart,
        TimeSpan nightStart,
        out DateTime shiftStart,
        out DateTime bucketStart,
        out bool isDayShift)
    {
        TimeSpan tod = ts.TimeOfDay;
        DateTime date = ts.Date;

        if (dayStart < nightStart)
        {
            if (tod >= dayStart && tod < nightStart)
            {
                isDayShift = true;
                shiftStart = date + dayStart;
            }
            else if (tod >= nightStart)
            {
                isDayShift = false;
                shiftStart = date + nightStart;
            }
            else
            {
                isDayShift = false;
                shiftStart = date > DateTime.MinValue ? date.AddDays(-1) + nightStart : DateTime.MinValue;
            }
        }
        else
        {
            if (tod >= dayStart)
            {
                isDayShift = true;
                shiftStart = date + dayStart;
            }
            else if (tod < nightStart)
            {
                isDayShift = true;
                shiftStart = date > DateTime.MinValue ? date.AddDays(-1) + dayStart : DateTime.MinValue;
            }
            else
            {
                isDayShift = false;
                shiftStart = date + nightStart;
            }
        }

        int hourOffset = Math.Max(0, (int)((ts - shiftStart).Ticks / TimeSpan.TicksPerHour));
        bucketStart = shiftStart.AddHours(hourOffset);
    }
}
