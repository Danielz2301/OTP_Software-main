using System.Buffers;
using System.Globalization;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using OTPSoftware.Core.Caching;
using OTPSoftware.Core.Helpers;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;

namespace OTPSoftware.Core.Services;

/// <summary>
/// Reverse chunked stream parser for MES_1.log XML messages and optical measurement specification evaluator.
/// Employs backwards chunked file streaming with overlap to avoid loading large log files into memory,
/// self-invalidating LRU cache (capacity 100) keyed by file length and timestamp, and full Lua spec evaluation.
/// </summary>
public sealed partial class MesDetailService : IMesDetailService
{
    public sealed record CacheEntry(
        string PrimaryStamp,
        string SourceFile,
        string SourceStamp,
        IReadOnlyList<MesPanelDetailRecord> Results
    );

    private sealed record RawMesHit(
        string? CodeRaw,
        string? ValRaw,
        string OtpDefectCode,
        string OtpDefectValue,
        string TestResult,
        string MesResult,
        string RoiLocation,
        string DefectCodes,
        string TxTime,
        string LogTime,
        DateTime? HeaderTimestamp,
        bool IsResponseOrCompleted,
        bool HasReturnCode
    );

    private sealed record RangeRule(double? Min, double? Max, string SpecDisplay);

    private static readonly Dictionary<string, RangeRule> DefaultRangeRules = new(StringComparer.OrdinalIgnoreCase)
    {
        ["White_lv"] = new(300.0, null, ">= 300.000"),
        ["whitex"] = new(0.288, 0.338, "0.288 ~ 0.338"),
        ["whitey"] = new(0.304, 0.354, "0.304 ~ 0.354"),
        ["cct"] = new(5500.0, 8000.0, "5500 ~ 8000"),
        ["redx"] = new(0.645, 0.695, "0.645 ~ 0.695"),
        ["redy"] = new(0.292, 0.342, "0.292 ~ 0.342"),
        ["greenx"] = new(0.272, 0.322, "0.272 ~ 0.322"),
        ["greeny"] = new(0.585, 0.635, "0.585 ~ 0.635"),
        ["bluex"] = new(0.116, 0.166, "0.116 ~ 0.166"),
        ["bluey"] = new(0.035, 0.085, "0.035 ~ 0.085"),
        ["flk"] = new(0.0, 30.0, "0.0 ~ 30.0")
    };

    private static readonly HashSet<string> ReferenceParameters = new(StringComparer.OrdinalIgnoreCase)
    {
        "Red_LV", "Green_LV", "Blue_LV", "Black_LV", "L0_LV", "measured_area"
    };

    private static readonly HashSet<string> ResultParameters = new(StringComparer.OrdinalIgnoreCase)
    {
        "opticsresult", "afresult", "result", "testresult"
    };

    private readonly LruMemoryCache<string, CacheEntry> _cache = new(capacity: 100, StringComparer.OrdinalIgnoreCase);
    private readonly LruMemoryCache<string, CacheEntry> _spcScanCache = new(capacity: 4, StringComparer.OrdinalIgnoreCase);
    private readonly IUnloadEnrichmentStore _unloadStore;
    private readonly IHistoryStore? _historyStore;
    private readonly Dictionary<string, RangeRule> _rangeRules;
    private readonly double _contrastMin = 1050.0;
    private readonly double? _contrastMax;
    private readonly string _contrastSpec = ">= 1050";
    private readonly double _ntscMinRatio = 0.42;
    private readonly double _ntscMinPct = 42.0;
    private readonly double? _ntscMaxRatio;
    private readonly double? _ntscMaxPct;
    private readonly string _ntscSpec = ">= 0.42 (or >= 42%)";

    internal Func<string, Stream>? OpenReadStreamOverride { get; init; }

    public MesDetailService(
        IReadOnlyDictionary<string, MesParameterSpec>? customSpecs = null,
        IUnloadEnrichmentStore? unloadStore = null,
        IHistoryStore? historyStore = null)
    {
        _unloadStore = unloadStore ?? new UnloadEnrichmentStore(capacity: 10_000);
        _historyStore = historyStore;

        if (customSpecs is null || customSpecs.Count == 0)
        {
            _rangeRules = DefaultRangeRules;
            return;
        }

        var merged = new Dictionary<string, RangeRule>(DefaultRangeRules, StringComparer.OrdinalIgnoreCase);
        foreach (var (rawKey, spec) in customSpecs)
        {
            if (string.IsNullOrWhiteSpace(rawKey) || spec is null)
                continue;

            string canonical = CanonicalizeName(rawKey.AsSpan().Trim());
            string key = canonical.Length > 0 ? canonical : rawKey.Trim();
            if (key.Equals("contrast", StringComparison.OrdinalIgnoreCase))
            {
                ApplyContrastSpec(spec, ref _contrastMin, ref _contrastMax, ref _contrastSpec);
                continue;
            }

            if (key.Equals("ntsc", StringComparison.OrdinalIgnoreCase))
            {
                ApplyNtscSpec(
                    spec,
                    ref _ntscMinRatio,
                    ref _ntscMinPct,
                    ref _ntscMaxRatio,
                    ref _ntscMaxPct,
                    ref _ntscSpec);
                continue;
            }

            DefaultRangeRules.TryGetValue(key, out var fallback);
            double? min = spec.Min is { } customMin && double.IsFinite(customMin) ? customMin : fallback?.Min;
            double? max = spec.Max is { } customMax && double.IsFinite(customMax) ? customMax : fallback?.Max;
            if (min.HasValue && max.HasValue && min.Value > max.Value)
            {
                continue;
            }
            string display = !string.IsNullOrWhiteSpace(spec.SpecDisplay)
                ? spec.SpecDisplay
                : (fallback is not null && min == fallback.Min && max == fallback.Max
                    ? fallback.SpecDisplay
                    : FormatSpecRange(min, max));

            merged[key] = new RangeRule(min, max, display);
        }

        _rangeRules = merged;
    }

    private static void ApplyContrastSpec(
        MesParameterSpec spec,
        ref double contrastMin,
        ref double? contrastMax,
        ref string contrastSpec)
    {
        double effMin = spec.Min is { } minVal && double.IsFinite(minVal) ? minVal : contrastMin;
        double? effMax = spec.Max is { } maxVal && double.IsFinite(maxVal) ? maxVal : contrastMax;
        if (effMax.HasValue && effMin > effMax.Value)
        {
            return;
        }

        bool hasBoundOverride =
            (spec.Min is { } m1 && double.IsFinite(m1)) ||
            (spec.Max is { } m2 && double.IsFinite(m2));
        if (hasBoundOverride)
        {
            contrastMin = effMin;
            contrastMax = effMax;
            contrastSpec = !string.IsNullOrWhiteSpace(spec.SpecDisplay)
                ? spec.SpecDisplay
                : FormatSpecRange(contrastMin, contrastMax);
        }
        else if (!string.IsNullOrWhiteSpace(spec.SpecDisplay))
        {
            contrastSpec = spec.SpecDisplay;
        }
    }

    private static (double Ratio, double Pct) NormalizeNtscBound(double value) =>
        value > 1.0 ? (value / 100.0, value) : (value, value * 100.0);

    private static void ApplyNtscSpec(
        MesParameterSpec spec,
        ref double ntscMinRatio,
        ref double ntscMinPct,
        ref double? ntscMaxRatio,
        ref double? ntscMaxPct,
        ref string ntscSpec)
    {
        bool hasValidMin = spec.Min is { } minVal && double.IsFinite(minVal) && minVal > 0.0;
        bool hasValidMax = spec.Max is { } maxVal && double.IsFinite(maxVal) && maxVal > 0.0;
        if (spec.Min.HasValue && !hasValidMin)
            return;
        if (spec.Max.HasValue && !hasValidMax)
            return;

        (double effMinRatio, double effMinPct) = hasValidMin
            ? NormalizeNtscBound(spec.Min!.Value)
            : (ntscMinRatio, ntscMinPct);
        (double? effMaxRatio, double? effMaxPct) = hasValidMax
            ? NormalizeNtscBound(spec.Max!.Value)
            : (ntscMaxRatio, ntscMaxPct);

        if (effMaxRatio.HasValue && effMinRatio > effMaxRatio.Value)
        {
            return;
        }

        if (hasValidMin || hasValidMax)
        {
            ntscMinRatio = effMinRatio;
            ntscMinPct = effMinPct;
            ntscMaxRatio = effMaxRatio;
            ntscMaxPct = effMaxPct;
            ntscSpec = !string.IsNullOrWhiteSpace(spec.SpecDisplay)
                ? spec.SpecDisplay
                : (ntscMaxRatio.HasValue
                    ? $"{ntscMinRatio.ToString(CultureInfo.InvariantCulture)} ~ {ntscMaxRatio.Value.ToString(CultureInfo.InvariantCulture)} ({ntscMinPct.ToString(CultureInfo.InvariantCulture)}% ~ {ntscMaxPct!.Value.ToString(CultureInfo.InvariantCulture)}%)"
                    : $">= {ntscMinRatio.ToString(CultureInfo.InvariantCulture)} (or >= {ntscMinPct.ToString(CultureInfo.InvariantCulture)}%)");
        }
        else if (!string.IsNullOrWhiteSpace(spec.SpecDisplay))
        {
            ntscSpec = spec.SpecDisplay;
        }
    }

    private static string CanonicalizeName(ReadOnlySpan<char> name) =>
        StatisticsService.TryCanonicalizeOpticalKey(name);

    private static string FormatSpecRange(double? min, double? max)
    {
        if (min.HasValue && max.HasValue)
        {
            return $"{min.Value.ToString(CultureInfo.InvariantCulture)} ~ {max.Value.ToString(CultureInfo.InvariantCulture)}";
        }

        if (min.HasValue)
        {
            return $">= {min.Value.ToString(CultureInfo.InvariantCulture)}";
        }

        if (max.HasValue)
        {
            return $"<= {max.Value.ToString(CultureInfo.InvariantCulture)}";
        }

        return "-";
    }

    public LruMemoryCache<string, CacheEntry> Cache => _cache;

    public LruMemoryCache<string, CacheEntry> SpcScanCache => _spcScanCache;

    public void ClearSpcScanCache() => _spcScanCache.Clear();

    internal bool SharesUnloadStore(IUnloadEnrichmentStore store) =>
        ReferenceEquals(_unloadStore, store);

    internal bool SharesHistoryStore(IHistoryStore? store) =>
        store is not null && ReferenceEquals(_historyStore, store);

    internal IReadOnlyList<MesPanelDetailRecord> ConvertPublicUnloadRunsToDetails(
        IReadOnlyList<UnloadRecordInfo> runs,
        bool ensureChronologicalOrder = true) =>
        ConvertMesRunsToDetails(runs, ensureChronologicalOrder);

    internal static IReadOnlyList<UnloadRecordInfo> MergeTier1AndTier2UnloadRuns(
        IReadOnlyList<UnloadRecordInfo>? tier1Runs,
        IReadOnlyList<UnloadRecordInfo>? tier2Runs) =>
        MergeTier1AndTier2Records(
            tier1Runs,
            tier2Runs,
            HasMesParameters,
            static r => r.Machine,
            GetUnloadTimestampTicks);

    internal static IReadOnlyList<MesPanelDetailRecord> MergePanelDetailRecords(
        IReadOnlyList<MesPanelDetailRecord>? tier1Details,
        IReadOnlyList<MesPanelDetailRecord>? tier2Details) =>
        MergeTier1AndTier2Records(
            tier1Details,
            tier2Details,
            static r => r is not null && !string.IsNullOrWhiteSpace(r.PanelName),
            static r => r.Machine,
            GetDetailTimestampTicks);

    private static IReadOnlyList<T> MergeTier1AndTier2Records<T>(
        IReadOnlyList<T>? tier1Records,
        IReadOnlyList<T>? tier2Records,
        Func<T, bool> isValid,
        Func<T, string> getMachine,
        Func<T, long> getTimestampTicks)
    {
        var byKey = new Dictionary<(string Machine, long TimestampTicks), T>(MachineTimestampKeyComparer.Instance);

        void AddRange(IReadOnlyList<T>? source)
        {
            if (source is null || source.Count == 0)
                return;

            for (int i = 0; i < source.Count; i++)
            {
                T item = source[i];
                if (item is null || !isValid(item))
                    continue;

                string machine = (getMachine(item) ?? string.Empty).Trim();
                long tsTicks = getTimestampTicks(item);
                byKey.TryAdd((machine, tsTicks), item);
            }
        }

        // Insert Tier-1 first so richer RAM records always take precedence on (Machine, TimestampTicks) collisions.
        AddRange(tier1Records);
        AddRange(tier2Records);

        if (byKey.Count == 0)
            return [];

        var merged = new List<T>(byKey.Count);
        foreach (T record in byKey.Values)
        {
            merged.Add(record);
        }

        if (merged.Count > 1)
        {
            merged.Sort((a, b) => getTimestampTicks(a).CompareTo(getTimestampTicks(b)));
        }

        return merged;
    }

    private sealed class MachineTimestampKeyComparer : IEqualityComparer<(string Machine, long TimestampTicks)>
    {
        public static readonly MachineTimestampKeyComparer Instance = new();

        public bool Equals((string Machine, long TimestampTicks) x, (string Machine, long TimestampTicks) y) =>
            x.TimestampTicks == y.TimestampTicks &&
            string.Equals(x.Machine, y.Machine, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Machine, long TimestampTicks) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Machine),
                obj.TimestampTicks);
    }

    private static long GetUnloadTimestampTicks(UnloadRecordInfo info) =>
        info.Timestamp is { } ts && ts != DateTime.MinValue
            ? ts.Ticks
            : TryParseTimestampTextTicks(info.MesTransactionTime);

    private static long GetDetailTimestampTicks(MesPanelDetailRecord record) =>
        TryParseTimestampTextTicks(record.LogTime);

    private static long TryParseTimestampTextTicks(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return 0;

        ReadOnlySpan<char> trimmed = text.AsSpan().Trim();
        int maxBytes = Encoding.UTF8.GetMaxByteCount(trimmed.Length);
        if (maxBytes <= 128)
        {
            Span<byte> utf8 = stackalloc byte[128];
            int written = Encoding.UTF8.GetBytes(trimmed, utf8);
            if (TryParseFlexibleTimestampUtf8(utf8[..written], out DateTime parsedUtf8))
                return parsedUtf8.Ticks;
        }

        return DateTime.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out DateTime parsed)
            ? parsed.Ticks
            : 0;
    }

    public void RegisterUnloadRecord(UnloadRecordInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        if (!HasMesParameters(info))
            return;

        _unloadStore.Upsert(info);
    }

    public void RegisterUnloadRecords(IEnumerable<UnloadRecordInfo> records)
    {
        if (records is null)
            return;

        List<UnloadRecordInfo>? batch = null;
        foreach (var record in records)
        {
            if (record is not null && HasMesParameters(record))
            {
                batch ??= [];
                batch.Add(record);
            }
        }

        if (batch is { Count: > 0 })
        {
            _unloadStore.UpsertRange(batch);
        }
    }

    public IReadOnlyList<MesPanelDetailRecord> GetCachedUnloadMesDetails(string panelName, string? machine = null)
    {
        if (string.IsNullOrWhiteSpace(panelName))
            return [];

        string targetPanel = panelName.Trim();
        var runs = _unloadStore.GetRuns(machine, targetPanel);
        return ConvertMesRunsToDetails(runs, ensureChronologicalOrder: false);
    }

    public void ClearUnloadCache()
    {
        _unloadStore.Clear();
    }

    private static bool HasMesParameters(UnloadRecordInfo info) =>
        !string.IsNullOrWhiteSpace(info.PanelName) &&
        (!string.IsNullOrWhiteSpace(info.OtpDefectCode) || !string.IsNullOrWhiteSpace(info.OtpDefectValue));

    private IReadOnlyList<MesPanelDetailRecord> ConvertMesRunsToDetails(
        IReadOnlyList<UnloadRecordInfo> runs,
        bool ensureChronologicalOrder)
    {
        if (runs is null || runs.Count == 0)
            return [];

        List<UnloadRecordInfo>? eligible = null;
        for (int i = 0; i < runs.Count; i++)
        {
            var run = runs[i];
            if (run is not null && HasMesParameters(run))
            {
                eligible ??= new List<UnloadRecordInfo>(runs.Count);
                eligible.Add(run);
            }
        }

        if (eligible is null || eligible.Count == 0)
            return [];

        if (ensureChronologicalOrder && eligible.Count > 1)
        {
            if ((eligible[0].Timestamp ?? DateTime.MinValue) > (eligible[^1].Timestamp ?? DateTime.MinValue))
            {
                eligible.Reverse();
            }

            for (int i = 1; i < eligible.Count; i++)
            {
                if ((eligible[i - 1].Timestamp ?? DateTime.MinValue) > (eligible[i].Timestamp ?? DateTime.MinValue))
                {
                    eligible = eligible.OrderBy(static r => r.Timestamp ?? DateTime.MinValue).ToList();
                    break;
                }
            }
        }

        var records = new MesPanelDetailRecord[eligible.Count];
        for (int i = 0; i < eligible.Count; i++)
        {
            records[i] = BuildRecordFromUnload(eligible[i]);
        }

        return records;
    }

    private MesPanelDetailRecord BuildRecordFromUnload(UnloadRecordInfo info)
    {
        string targetPanel = info.PanelName?.Trim() ?? string.Empty;
        string logTime = !string.IsNullOrWhiteSpace(info.MesTransactionTime)
            ? info.MesTransactionTime.Trim()
            : info.Timestamp?.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture) ?? string.Empty;
        string mesResult = !string.IsNullOrWhiteSpace(info.MesResult)
            ? info.MesResult.Trim()
            : "Successful";

        return new MesPanelDetailRecord
        {
            Machine = info.Machine?.Trim() ?? string.Empty,
            PanelName = targetPanel,
            LogTime = logTime,
            TestResult = info.TestResult ?? string.Empty,
            MesResult = mesResult,
            RoiLocation = info.RoiLocation ?? string.Empty,
            DefectCodes = info.DefectCodes ?? string.Empty,
            OtpDefectCode = info.OtpDefectCode ?? string.Empty,
            OtpDefectValue = info.OtpDefectValue ?? string.Empty,
            SourceFile = info.SourceFile ?? string.Empty,
            Parameters = ConvertFromOtpDefectDetail(info.OtpDefectCode, info.OtpDefectValue),
            WorkStation = info.AoiWorkStation ?? string.Empty,
            AoiResult = info.AoiResult ?? string.Empty,
            AoiDefectCode = info.AoiDefectCode ?? string.Empty,
            AoiDefectGrade = info.AoiDefectGrade ?? string.Empty,
            OtpTotalTimeMs = info.OtpTotalTimeMs,
            AoiTaktTime = info.AoiTaktTime,
            AoiDefects = info.AoiDefects ?? [],
            AoiAbnormalKind = info.AoiAbnormalKind,
            HasUnloadAoiData = true
        };
    }

    private const int MesRegexTimeoutMs = 250;

    [GeneratedRegex(@"<OTPDEFECTCODE>(.*?)</OTPDEFECTCODE>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: MesRegexTimeoutMs)]
    private static partial Regex OtpDefectCodeRegex();

    [GeneratedRegex(@"<OTPDEFECTVALUE>(.*?)</OTPDEFECTVALUE>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: MesRegexTimeoutMs)]
    private static partial Regex OtpDefectValueRegex();

    [GeneratedRegex(@"<TESTRESULT>(.*?)</TESTRESULT>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: MesRegexTimeoutMs)]
    private static partial Regex TestResultRegex();

    [GeneratedRegex(@"<ROILOCATION>(.*?)</ROILOCATION>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: MesRegexTimeoutMs)]
    private static partial Regex RoiLocationRegex();

    [GeneratedRegex(@"<DEFECTCODES>(.*?)</DEFECTCODES>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: MesRegexTimeoutMs)]
    private static partial Regex DefectCodesRegex();

    [GeneratedRegex(@"<TRANSACTIONSTARTTIME>(.*?)</TRANSACTIONSTARTTIME>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: MesRegexTimeoutMs)]
    private static partial Regex TransactionStartTimeRegex();

    [GeneratedRegex(@"<RETURNCODE>(.*?)</RETURNCODE>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: MesRegexTimeoutMs)]
    private static partial Regex ReturnCodeRegex();

    [GeneratedRegex(@"<RETURNMESSAGE>(.*?)</RETURNMESSAGE>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: MesRegexTimeoutMs)]
    private static partial Regex ReturnMessageRegex();

    [GeneratedRegex(@"\[(\d{4}[-/]\d{2}[-/]\d{2}[T\s]\d{2}:\d{2}:\d{2}(?:\.\d{1,7})?)\]", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: MesRegexTimeoutMs)]
    private static partial Regex LogTimeRegex();

    private static bool IsExplicitNgToken(ReadOnlySpan<char> v) =>
        v.Equals("NG", StringComparison.OrdinalIgnoreCase) ||
        v.Equals("FAIL", StringComparison.OrdinalIgnoreCase) ||
        v.Equals("ERROR", StringComparison.OrdinalIgnoreCase) ||
        v.Equals("FALSE", StringComparison.OrdinalIgnoreCase);

    private static bool IsNonFiniteToken(ReadOnlySpan<char> v)
    {
        ReadOnlySpan<char> s = v.EndsWith('%') ? v[..^1].Trim() : v;
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) &&
               !double.IsFinite(d);
    }

    private static string EvaluateRange(ReadOnlySpan<char> valStr, bool isNum, bool isNonFinite, bool inRange, bool groupIsNg)
    {
        if (isNonFinite) return "NG";
        if (isNum) return inRange ? "OK" : "NG";
        if (IsExplicitNgToken(valStr)) return "NG";
        if (valStr.Equals("OK", StringComparison.OrdinalIgnoreCase)) return "OK";
        return groupIsNg ? "NG" : "N/A";
    }

    public MesParameterEvaluation EvaluateParameter(string? paramName, string? paramValue, bool groupIsNg = false)
    {
        return EvaluateParameter(
            paramName is null ? default : paramName.AsSpan(),
            paramValue is null ? default : paramValue.AsSpan(),
            groupIsNg);
    }

    public MesParameterEvaluation EvaluateParameter(ReadOnlySpan<char> paramName, ReadOnlySpan<char> paramValue, bool groupIsNg = false)
    {
        ReadOnlySpan<char> rawName = paramName.Trim();
        string canonical = CanonicalizeName(rawName);
        ReadOnlySpan<char> name = canonical.Length > 0 ? canonical.AsSpan() : rawName;
        ReadOnlySpan<char> cleanVal = paramValue.Trim("[] \t\r\n");
        string spec = "-";
        string status = "OK";

        bool hasPercent = cleanVal.EndsWith('%');
        bool isNum = StatisticsService.TryParseOpticalNumericValue(cleanVal, requirePositive: false, out double num);
        bool isNonFinite = !isNum && IsNonFiniteToken(cleanVal);

        if (_rangeRules.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(name, out var rule))
        {
            spec = rule.SpecDisplay;
            bool inRange = (!rule.Min.HasValue || num >= rule.Min.Value) &&
                           (!rule.Max.HasValue || num <= rule.Max.Value);
            status = EvaluateRange(cleanVal, isNum, isNonFinite, inRange, groupIsNg);
        }
        else if (name.Equals("contrast", StringComparison.OrdinalIgnoreCase))
        {
            spec = _contrastSpec;
            if (isNonFinite) status = "NG";
            else if (isNum)
            {
                status = num <= 0.0
                    ? "N/A"
                    : (num < _contrastMin || (_contrastMax.HasValue && num > _contrastMax.Value) ? "NG" : "OK");
            }
            else if (IsExplicitNgToken(cleanVal)) status = "NG";
            else if (cleanVal.Equals("OK", StringComparison.OrdinalIgnoreCase)) status = "OK";
            else status = "N/A";
        }
        else if (name.Equals("ntsc", StringComparison.OrdinalIgnoreCase))
        {
            spec = _ntscSpec;
            if (isNonFinite) status = "NG";
            else if (isNum)
            {
                if (num <= 0.0) status = "N/A";
                else if (hasPercent || num > 1.0)
                {
                    status = (num < _ntscMinPct || (_ntscMaxPct.HasValue && num > _ntscMaxPct.Value)) ? "NG" : "OK";
                }
                else
                {
                    status = (num < _ntscMinRatio || (_ntscMaxRatio.HasValue && num > _ntscMaxRatio.Value)) ? "NG" : "OK";
                }
            }
            else if (IsExplicitNgToken(cleanVal)) status = "NG";
            else if (cleanVal.Equals("OK", StringComparison.OrdinalIgnoreCase)) status = "OK";
            else status = "N/A";
        }
        else if (ReferenceParameters.GetAlternateLookup<ReadOnlySpan<char>>().Contains(name))
        {
            spec = "Ref";
            status = IsExplicitNgToken(cleanVal) ? "NG" : "OK";
        }
        else if (ResultParameters.GetAlternateLookup<ReadOnlySpan<char>>().Contains(name))
        {
            spec = "OK";
            status = cleanVal.Equals("OK", StringComparison.OrdinalIgnoreCase)
                ? "OK"
                : (IsExplicitNgToken(cleanVal) || groupIsNg ? "NG" : "OK");
        }
        else
        {
            spec = "-";
            if (IsExplicitNgToken(cleanVal)) status = "NG";
            else if (cleanVal.Equals("OK", StringComparison.OrdinalIgnoreCase)) status = "OK";
            else status = groupIsNg ? "NG" : "OK";
        }

        MesEvaluationStatus evalStatus = status switch
        {
            "NG" => MesEvaluationStatus.Ng,
            "OK" => MesEvaluationStatus.Ok,
            _ => MesEvaluationStatus.Neutral
        };

        return new MesParameterEvaluation(spec, status, evalStatus);
    }

    public IReadOnlyList<MesParameterRow> ConvertFromOtpDefectDetail(string? otpDefectCode, string? otpDefectValue)
    {
        var rows = new List<MesParameterRow>();
        ReadOnlySpan<char> cleanCode = otpDefectCode is null ? default : otpDefectCode.AsSpan().Trim().Trim("[]").Trim();
        ReadOnlySpan<char> cleanVal = otpDefectValue is null ? default : otpDefectValue.AsSpan().Trim().Trim("[]").Trim();

        if (cleanCode.IsWhiteSpace() && cleanVal.IsWhiteSpace())
        {
            rows.Add(new MesParameterRow(1, "(Empty)", "OTPDEFECTVALUE", "[]", "-", "N/A", MesEvaluationStatus.Neutral));
            return rows;
        }

        var codeReader = new PipeSectionReader(cleanCode);
        var valReader = new PipeSectionReader(cleanVal);

        int idx = 1;
        int sectionIndex = 0;
        while (codeReader.HasMore || valReader.HasMore)
        {
            ReadOnlySpan<char> rawCodeSeg = codeReader.Next().Trim().Trim("[]").Trim();
            ReadOnlySpan<char> sectionSpan = valReader.Next().Trim().Trim("[]").Trim();

            bool groupIsNg = false;
            string groupCode;
            if (rawCodeSeg.IsEmpty)
            {
                groupCode = $"OTP-GROUP-{sectionIndex + 1}";
            }
            else
            {
                groupIsNg = rawCodeSeg.Equals("NG", StringComparison.OrdinalIgnoreCase) ||
                            rawCodeSeg.EndsWith("-NG", StringComparison.OrdinalIgnoreCase);

                bool hasOkOrNgSuffix = rawCodeSeg.EndsWith("-OK", StringComparison.OrdinalIgnoreCase) ||
                                       rawCodeSeg.EndsWith("-NG", StringComparison.OrdinalIgnoreCase);
                groupCode = hasOkOrNgSuffix ? rawCodeSeg[..^3].ToString() : rawCodeSeg.ToString();
            }

            sectionIndex++;

            if (sectionSpan.IsWhiteSpace())
            {
                rows.Add(new MesParameterRow(
                    idx++,
                    groupCode,
                    "(No parameters)",
                    "-",
                    "-",
                    groupIsNg ? "NG" : "OK",
                    groupIsNg ? MesEvaluationStatus.Ng : MesEvaluationStatus.Ok
                ));
                continue;
            }

            if (sectionSpan.Equals("Empty", StringComparison.OrdinalIgnoreCase))
            {
                rows.Add(new MesParameterRow(
                    idx++,
                    groupCode,
                    "(Empty)",
                    "[Empty]",
                    "-",
                    groupIsNg ? "NG" : "N/A",
                    groupIsNg ? MesEvaluationStatus.Ng : MesEvaluationStatus.Neutral
                ));
                continue;
            }

            foreach (Range pairRange in sectionSpan.Split(','))
            {
                ReadOnlySpan<char> trimmed = sectionSpan[pairRange].Trim();
                if (trimmed.IsEmpty) continue;

                int eqPos = trimmed.IndexOf('=');
                ReadOnlySpan<char> pNameSpan;
                ReadOnlySpan<char> pValSpan;
                if (eqPos > 0)
                {
                    pNameSpan = trimmed[..eqPos].Trim().Trim("[]").Trim();
                    pValSpan = trimmed[(eqPos + 1)..].Trim().Trim("[]").Trim();
                }
                else
                {
                    pNameSpan = trimmed.Trim("[]").Trim();
                    pValSpan = default;
                }

                var eval = EvaluateParameter(pNameSpan, pValSpan, groupIsNg);
                rows.Add(new MesParameterRow(
                    idx++,
                    groupCode,
                    pNameSpan.ToString(),
                    pValSpan.IsEmpty ? string.Empty : pValSpan.ToString(),
                    eval.Spec,
                    eval.StatusText,
                    eval.EvaluationStatus
                ));
            }
        }

        return rows;
    }

    private ref struct PipeSectionReader(ReadOnlySpan<char> span)
    {
        private ReadOnlySpan<char> _remaining = span;
        public bool HasMore { get; private set; } = !span.IsWhiteSpace();

        public ReadOnlySpan<char> Next()
        {
            if (!HasMore)
            {
                return default;
            }

            int idx = _remaining.IndexOf('|');
            if (idx < 0)
            {
                HasMore = false;
                return _remaining;
            }

            ReadOnlySpan<char> segment = _remaining[..idx];
            _remaining = _remaining[(idx + 1)..];
            return segment;
        }
    }

    private static string BuildStreamStamp(FileStream fs) =>
        $"{fs.Length}|{File.GetLastWriteTimeUtc(fs.SafeFileHandle).Ticks}";

    private static bool TryGetFileStamp(
        FileInfo info,
        out long length,
        out string stamp,
        CancellationToken cancellationToken = default)
    {
        long localLength = 0;
        string localStamp = string.Empty;
        try
        {
            bool exists = FileIoRetryHelper.ExecuteWithSharingRetry(() =>
            {
                info.Refresh();
                if (!info.Exists)
                    return false;

                localLength = info.Length;
                localStamp = $"{localLength}|{info.LastWriteTimeUtc.Ticks}";
                return true;
            }, cancellationToken: cancellationToken);

            length = localLength;
            stamp = localStamp;
            return exists;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            length = 0;
            stamp = string.Empty;
            return false;
        }
    }
}
