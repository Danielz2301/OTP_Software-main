using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;
using OTPSoftware.Core.Display;

namespace OTPSoftware.Core.Models;

/// <summary>
/// Enrichment payload parsed from a GoArms <c>UnLoad_1.log</c> <c>Send UI information:{...}</c> line.
/// </summary>
public sealed record UnloadRecordInfo
{
    public string Machine { get; init; } = string.Empty;
    public string PanelName { get; init; } = string.Empty;
    public string CameraLogPath { get; init; } = string.Empty;
    public double? OtpTotalTimeMs { get; init; }
    public string AoiResult { get; init; } = string.Empty;
    public string AoiDefectCode { get; init; } = string.Empty;
    public string AoiDefectGrade { get; init; } = string.Empty;
    public string AoiWorkStation { get; init; } = string.Empty;
    public double? AoiTaktTime { get; init; }
    public string OtpDefectCode { get; init; } = string.Empty;
    public string OtpDefectValue { get; init; } = string.Empty;
    public string TestResult { get; init; } = string.Empty;
    public string RoiLocation { get; init; } = string.Empty;
    public string DefectCodes { get; init; } = string.Empty;
    public string MesResult { get; init; } = string.Empty;
    public string MesTransactionTime { get; init; } = string.Empty;
    public DateTime? Timestamp { get; init; }
    public string SourceFile { get; init; } = string.Empty;
    public IReadOnlyList<AoiDefectPoint> AoiDefects { get; init; } = [];
    public AoiAbnormalKind AoiAbnormalKind { get; init; } = AoiAbnormalKind.None;

    public bool Equals(UnloadRecordInfo? other)
    {
        if (ReferenceEquals(this, other))
            return true;

        if (other is null)
            return false;

        return string.Equals(Machine, other.Machine, StringComparison.Ordinal) &&
               string.Equals(PanelName, other.PanelName, StringComparison.Ordinal) &&
               string.Equals(CameraLogPath, other.CameraLogPath, StringComparison.Ordinal) &&
               Nullable.Equals(OtpTotalTimeMs, other.OtpTotalTimeMs) &&
               string.Equals(AoiResult, other.AoiResult, StringComparison.Ordinal) &&
               string.Equals(AoiDefectCode, other.AoiDefectCode, StringComparison.Ordinal) &&
               string.Equals(AoiDefectGrade, other.AoiDefectGrade, StringComparison.Ordinal) &&
               string.Equals(AoiWorkStation, other.AoiWorkStation, StringComparison.Ordinal) &&
               Nullable.Equals(AoiTaktTime, other.AoiTaktTime) &&
               string.Equals(OtpDefectCode, other.OtpDefectCode, StringComparison.Ordinal) &&
               string.Equals(OtpDefectValue, other.OtpDefectValue, StringComparison.Ordinal) &&
               string.Equals(TestResult, other.TestResult, StringComparison.Ordinal) &&
               string.Equals(RoiLocation, other.RoiLocation, StringComparison.Ordinal) &&
               string.Equals(DefectCodes, other.DefectCodes, StringComparison.Ordinal) &&
               string.Equals(MesResult, other.MesResult, StringComparison.Ordinal) &&
               string.Equals(MesTransactionTime, other.MesTransactionTime, StringComparison.Ordinal) &&
               Nullable.Equals(Timestamp, other.Timestamp) &&
               string.Equals(SourceFile, other.SourceFile, StringComparison.Ordinal) &&
               AoiAbnormalKind == other.AoiAbnormalKind &&
               AoiDefectsEqual(AoiDefects, other.AoiDefects);
    }

    public override int GetHashCode()
    {
        var hc = new HashCode();
        hc.Add(Machine);
        hc.Add(PanelName);
        hc.Add(CameraLogPath);
        hc.Add(OtpTotalTimeMs);
        hc.Add(AoiResult);
        hc.Add(AoiDefectCode);
        hc.Add(AoiDefectGrade);
        hc.Add(AoiWorkStation);
        hc.Add(AoiTaktTime);
        hc.Add(OtpDefectCode);
        hc.Add(OtpDefectValue);
        hc.Add(TestResult);
        hc.Add(RoiLocation);
        hc.Add(DefectCodes);
        hc.Add(MesResult);
        hc.Add(MesTransactionTime);
        hc.Add(Timestamp);
        hc.Add(SourceFile);
        hc.Add(AoiAbnormalKind);

        int defectCount = AoiDefects?.Count ?? 0;
        hc.Add(defectCount);
        for (int i = 0; i < defectCount; i++)
        {
            hc.Add(AoiDefects![i]);
        }

        return hc.ToHashCode();
    }

    private static bool AoiDefectsEqual(IReadOnlyList<AoiDefectPoint>? left, IReadOnlyList<AoiDefectPoint>? right)
    {
        if (ReferenceEquals(left, right))
            return true;

        int leftCount = left?.Count ?? 0;
        int rightCount = right?.Count ?? 0;
        if (leftCount != rightCount)
            return false;

        if (leftCount == 0)
            return true;

        if (left is AoiDefectPoint[] leftArray && right is AoiDefectPoint[] rightArray)
            return leftArray.AsSpan().SequenceEqual(rightArray);

        for (int i = 0; i < leftCount; i++)
        {
            if (!left![i].Equals(right![i]))
                return false;
        }

        return true;
    }
}

/// <summary>
/// Represents a single panel inspection cycle parsed from a START*** to END*** log block.
/// Payload fields are immutable (<c>init</c>) for safe handoff from background readers to UI/statistics threads;
/// <see cref="Index"/> is the sole mutable sequence coordinate, managed on the UI thread by <c>GuiDisplayState</c>,
/// while <see cref="UnloadInfo"/> is atomically attached via <c>Volatile</c> semantics when <c>UnLoad_1.log</c> arrives.
/// </summary>
public sealed class UnitRecord
{
    private int _index;
    private UnloadRecordInfo? _unloadInfo;

    /// <summary>
    /// Sequential position assigned and updated on the UI thread upon ingestion or eviction.
    /// Uses Volatile acquire/release semantics so concurrent background analytics/exports observe consistent values.
    /// </summary>
    public int Index
    {
        get => Volatile.Read(ref _index);
        set => Volatile.Write(ref _index, value);
    }
    public string Source { get; init; } = string.Empty;
    public string Pmnt { get; init; } = string.Empty;
    public int PassCount { get; init; }
    public int TotalRuns { get; init; }
    public string PanelName { get; init; } = string.Empty;
    public string BluName { get; init; } = string.Empty;
    public IReadOnlyList<string> Errors { get; init; } = [];
    public DateTime? Timestamp { get; init; }
    public string MesResult { get; init; } = string.Empty;

    public UnloadRecordInfo? UnloadInfo
    {
        get => Volatile.Read(ref _unloadInfo);
        init => Volatile.Write(ref _unloadInfo, value);
    }

    /// <summary>Atomically attaches or updates enrichment data from <c>UnLoad_1.log</c>.</summary>
    public void ApplyUnloadInfo(UnloadRecordInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        Volatile.Write(ref _unloadInfo, info);
    }

    [JsonIgnore]
    public string CameraLogPath => UnloadInfo?.CameraLogPath ?? string.Empty;

    [JsonIgnore]
    public double? OtpTotalTimeMs => UnloadInfo?.OtpTotalTimeMs;

    [JsonIgnore]
    public string AoiResult => UnloadInfo?.AoiResult ?? string.Empty;

    [JsonIgnore]
    public string AoiDefectCode => UnloadInfo?.AoiDefectCode ?? string.Empty;

    [JsonIgnore]
    public string AoiDefectGrade => UnloadInfo?.AoiDefectGrade ?? string.Empty;

    [JsonIgnore]
    public string AoiWorkStation => UnloadInfo?.AoiWorkStation ?? string.Empty;

    [JsonIgnore]
    public double? AoiTaktTime => UnloadInfo?.AoiTaktTime;

    [JsonIgnore]
    public IReadOnlyList<AoiDefectPoint> AoiDefects => UnloadInfo?.AoiDefects ?? [];

    [JsonIgnore]
    public AoiAbnormalKind AoiAbnormalKind => UnloadInfo?.AoiAbnormalKind ?? AoiAbnormalKind.None;

    [JsonIgnore]
    public bool HasUnloadInfo => UnloadInfo is not null;

    [JsonIgnore]
    public bool HasAoiOrUnloadData
    {
        get
        {
            var unload = UnloadInfo;
            if (unload is null)
                return false;

            return unload.AoiDefects.Count > 0 ||
                   unload.AoiAbnormalKind != AoiAbnormalKind.None ||
                   GuiDisplayState.IsMeaningfulAoiValue(unload.AoiDefectCode) ||
                   GuiDisplayState.IsMeaningfulAoiValue(unload.AoiResult);
        }
    }

    public bool IsNg => Errors.Count > 0;

    /// <summary>Returns a copy with <see cref="Source"/> populated when an <c>ILogParserService</c> implementation omits it.</summary>
    public UnitRecord WithSource(string source) => new()
    {
        Index = Index,
        Source = source,
        Pmnt = Pmnt,
        PassCount = PassCount,
        TotalRuns = TotalRuns,
        PanelName = PanelName,
        BluName = BluName,
        Errors = Errors,
        Timestamp = Timestamp,
        MesResult = MesResult,
        UnloadInfo = UnloadInfo
    };
}

/// <summary>
/// Immutable two-stage filter specification for evaluating base scope, PMNT scope, and status presentation.
/// </summary>
public sealed record UnitFilterSpec
{
    private string? _baseScopeSignature;
    private string? _scopeSignature;
    private string? _signature;

    public UnitFilterSpec()
    {
    }

    private UnitFilterSpec(UnitFilterSpec original)
    {
        SourceName = original.SourceName;
        PmntPattern = original.PmntPattern;
        PanelPattern = original.PanelPattern;
        StartTime = original.StartTime;
        EndTime = original.EndTime;
        Status = original.Status;
        ApiFilter = original.ApiFilter;
        DefectType = original.DefectType;
        ApiDefectCodePattern = original.ApiDefectCodePattern;
    }

    public string SourceName { get; init; } = string.Empty;
    public string PmntPattern { get; init; } = string.Empty;
    public string PanelPattern { get; init; } = string.Empty;
    public DateTime? StartTime { get; init; }
    public DateTime? EndTime { get; init; }
    public UnitStatusFilter Status { get; init; } = UnitStatusFilter.All;
    public ApiResultFilter ApiFilter { get; init; } = ApiResultFilter.All;
    public DefectFilterType DefectType { get; init; } = DefectFilterType.All;
    public string ApiDefectCodePattern { get; init; } = string.Empty;

    public string BaseScopeSignature => _baseScopeSignature ??=
        $"{EscapeSignaturePart(SourceName)}|{EscapeSignaturePart(PanelPattern)}|{FormatSignatureTimestamp(StartTime)}|{FormatSignatureTimestamp(EndTime)}";
    public string ScopeSignature => _scopeSignature ??=
        $"{BaseScopeSignature}|{EscapeSignaturePart(PmntPattern)}";
    public string Signature => _signature ??=
        $"{ScopeSignature}|{(int)Status}|{(int)ApiFilter}|{(int)DefectType}|{EscapeSignaturePart(ApiDefectCodePattern)}";

    internal static string EscapeSignaturePart(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        if (!value.Contains('\\') && !value.Contains('|'))
            return value;

        return value.Replace("\\", "\\\\", StringComparison.Ordinal)
                    .Replace("|", "\\|", StringComparison.Ordinal);
    }

    internal static string FormatSignatureTimestamp(DateTime? value) =>
        value?.Ticks.ToString(CultureInfo.InvariantCulture) ?? string.Empty;

    public bool Equals(UnitFilterSpec? other) =>
        other is not null &&
        string.Equals(SourceName, other.SourceName, StringComparison.Ordinal) &&
        string.Equals(PmntPattern, other.PmntPattern, StringComparison.Ordinal) &&
        string.Equals(PanelPattern, other.PanelPattern, StringComparison.Ordinal) &&
        Nullable.Equals(StartTime, other.StartTime) &&
        Nullable.Equals(EndTime, other.EndTime) &&
        Status == other.Status &&
        ApiFilter == other.ApiFilter &&
        DefectType == other.DefectType &&
        string.Equals(ApiDefectCodePattern, other.ApiDefectCodePattern, StringComparison.Ordinal);

    public override int GetHashCode()
    {
        var hc = new HashCode();
        hc.Add(SourceName);
        hc.Add(PmntPattern);
        hc.Add(PanelPattern);
        hc.Add(StartTime);
        hc.Add(EndTime);
        hc.Add(Status);
        hc.Add(ApiFilter);
        hc.Add(DefectType);
        hc.Add(ApiDefectCodePattern);
        return hc.ToHashCode();
    }
}

/// <summary>
/// Immutable point-in-time snapshot of <see cref="LogTailState"/> I/O cursor and fingerprint state.
/// </summary>
public sealed record TailCheckpointSnapshot(
    string Source,
    string Path,
    long Offset,
    long SafeCheckpointOffset,
    long FileLength,
    DateTime? CreationUtc,
    bool Initialized,
    bool SkipFirst,
    bool Rotated,
    int DrainedFilesCount,
    int HeadSampleLength,
    ulong HeadFingerprint,
    string FirstLineFingerprint,
    int SafeCheckpointTailSampleLength,
    ulong SafeCheckpointTailFingerprint,
    string? ErrorText,
    bool HadRolloverGap = false);

/// <summary>
/// Stateful tracker for non-locking SMB tail reading of an active OTP_1.log file.
/// </summary>
public sealed class LogTailState
{
    private TailIoState _io = new() { Path = string.Empty };
    private TailFingerprintState _fingerprints = new() { FirstLineFingerprint = string.Empty };
    private TailMetricsState _metrics;

    private struct TailIoState
    {
        public string Path;
        public long Offset;
        public long SafeCheckpointOffset;
        public long FileLength;
        public DateTime? CreationUtc;
        public bool Initialized;
        public bool SkipFirst;
        public bool InBlock;
        public bool Rotated;
        public bool HadRolloverGap;
        public string? ErrorText;
        public bool LastErrorWasNetworkIo;
    }

    private struct TailFingerprintState
    {
        public int HeadSampleLength;
        public ulong HeadFingerprint;
        public string FirstLineFingerprint;
        public int TailSampleLength;
        public ulong TailFingerprint;
        public int SafeCheckpointTailSampleLength;
        public ulong SafeCheckpointTailFingerprint;
    }

    private struct TailMetricsState
    {
        public int DroppedBlocks;
        public int NextIndex;
        public int LoadedFilesCount;
        public long LoadedTotalBytes;
        public int DrainedFilesCount;
        public int RolloverDrainRetryCount;
    }

    public required string Path { get => _io.Path; set => _io.Path = value; }
    public string Source { get; init; } = string.Empty;
    public long Offset { get => _io.Offset; set => _io.Offset = value; }
    public long SafeCheckpointOffset { get => _io.SafeCheckpointOffset; set => _io.SafeCheckpointOffset = value; }
    public long FileLength { get => _io.FileLength; set => _io.FileLength = value; }
    public DateTime? CreationUtc { get => _io.CreationUtc; set => _io.CreationUtc = value; }
    public bool Initialized { get => _io.Initialized; set => _io.Initialized = value; }
    public bool SkipFirst { get => _io.SkipFirst; set => _io.SkipFirst = value; }
    public bool InBlock { get => _io.InBlock; set => _io.InBlock = value; }
    public List<string> BlockLines { get; } = [];
    public bool Rotated { get => _io.Rotated; set => _io.Rotated = value; }
    public bool HadRolloverGap { get => _io.HadRolloverGap; set => _io.HadRolloverGap = value; }
    public string? ErrorText { get => _io.ErrorText; set => _io.ErrorText = value; }
    public bool LastErrorWasNetworkIo { get => _io.LastErrorWasNetworkIo; set => _io.LastErrorWasNetworkIo = value; }
    public int DroppedBlocks { get => _metrics.DroppedBlocks; set => _metrics.DroppedBlocks = value; }
    public int NextIndex { get => _metrics.NextIndex; set => _metrics.NextIndex = value; }
    public int HeadSampleLength { get => _fingerprints.HeadSampleLength; set => _fingerprints.HeadSampleLength = value; }
    public ulong HeadFingerprint { get => _fingerprints.HeadFingerprint; set => _fingerprints.HeadFingerprint = value; }
    public string FirstLineFingerprint { get => _fingerprints.FirstLineFingerprint; set => _fingerprints.FirstLineFingerprint = value; }
    public int TailSampleLength { get => _fingerprints.TailSampleLength; set => _fingerprints.TailSampleLength = value; }
    public ulong TailFingerprint { get => _fingerprints.TailFingerprint; set => _fingerprints.TailFingerprint = value; }
    public int SafeCheckpointTailSampleLength { get => _fingerprints.SafeCheckpointTailSampleLength; set => _fingerprints.SafeCheckpointTailSampleLength = value; }
    public ulong SafeCheckpointTailFingerprint { get => _fingerprints.SafeCheckpointTailFingerprint; set => _fingerprints.SafeCheckpointTailFingerprint = value; }
    public int LoadedFilesCount { get => _metrics.LoadedFilesCount; set => _metrics.LoadedFilesCount = value; }
    public long LoadedTotalBytes { get => _metrics.LoadedTotalBytes; set => _metrics.LoadedTotalBytes = value; }
    public int DrainedFilesCount { get => _metrics.DrainedFilesCount; set => _metrics.DrainedFilesCount = value; }
    public int RolloverDrainRetryCount { get => _metrics.RolloverDrainRetryCount; set => _metrics.RolloverDrainRetryCount = value; }
    public StringBuilder PendingLineBuffer { get; } = new();

    /// <summary>Atomically copies all I/O cursor, fingerprint, metric, and partial-line state from <paramref name="source"/>.</summary>
    public void CopyFrom(LogTailState source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (ReferenceEquals(source, this))
        {
            return;
        }

        _io = source._io;
        _fingerprints = source._fingerprints;
        _metrics = source._metrics;

        BlockLines.Clear();
        if (source.BlockLines.Count > 0)
        {
            BlockLines.AddRange(source.BlockLines);
        }

        PendingLineBuffer.Clear();
        if (source.PendingLineBuffer.Length > 0)
        {
            PendingLineBuffer.Append(source.PendingLineBuffer);
        }
    }

    /// <summary>Creates a deep working copy of this tail state for isolated background execution.</summary>
    public LogTailState Clone()
    {
        var copy = new LogTailState
        {
            Path = _io.Path,
            Source = Source
        };
        copy.CopyFrom(this);
        return copy;
    }

    /// <summary>Captures an immutable point-in-time snapshot of this tail state's I/O cursor and fingerprints.</summary>
    public TailCheckpointSnapshot CreateSnapshot(string? overrideErrorText = null) => new(
        Source,
        _io.Path,
        _io.Offset,
        _io.SafeCheckpointOffset,
        _io.FileLength,
        _io.CreationUtc,
        _io.Initialized,
        _io.SkipFirst,
        _io.Rotated,
        _metrics.DrainedFilesCount,
        _fingerprints.HeadSampleLength,
        _fingerprints.HeadFingerprint,
        _fingerprints.FirstLineFingerprint,
        _fingerprints.SafeCheckpointTailSampleLength,
        _fingerprints.SafeCheckpointTailFingerprint,
        overrideErrorText ?? _io.ErrorText,
        _io.HadRolloverGap);
}

