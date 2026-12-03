using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Unicode;
using OTPSoftware.Core.Helpers;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;

namespace OTPSoftware.Core.Services;

/// <summary>
/// CSOT GoArms AOI defect dictionary classifying defect codes and type IDs into canonical
/// <c>MESbelong</c> groups and priority tiers (1..17). Includes the complete verified
/// <c>.205</c>/<c>.206</c> embedded fallback dataset and asynchronously refreshes from reachable
/// <c>GeneralCfg\DefectType.json</c> and <c>GeneralCfg\defectGradeSetting.json</c> files.
/// </summary>
public sealed class AoiDefectDictionaryService : IAoiDefectDictionaryService
{
    public const string DefaultPicAbnormalCode = "MFFFO";
    public const string DefaultAlgAbnormalCode = "MFPTN";
    public const long MaxConfigFileBytes = 4L * 1024L * 1024L;
    private const int DefaultHostTimeoutMs = 1200;
    private const int MaxConcurrentMachineLoads = 4;

    private static readonly JsonDocumentOptions LenientJsonOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip
    };

    private static readonly Encoding? Gb18030Encoding = CodePagesEncodingProvider.Instance.GetEncoding(54936);

    private readonly ICameraImageService _cameraImageService;
    private readonly int _hostTimeoutMs;
    private IReadOnlyList<string>? _trustedRoots;
    private readonly bool _allowRemoteRefresh;
    private readonly Lock _defaultSnapshotLock = new();
    private readonly ConcurrentDictionary<string, TaxonomySnapshot> _machineSnapshots = new(StringComparer.OrdinalIgnoreCase);
    private TaxonomySnapshot _snapshot;

    internal Action<CancellationToken>? BeforeGeneralCfgFileLoadForTest { get; set; }

    internal TimeSpan? LoadTimeoutOverrideForTest { get; set; }

    public AoiDefectDictionaryService(
        ICameraImageService? cameraImageService = null,
        int hostTimeoutMs = DefaultHostTimeoutMs,
        IEnumerable<string>? trustedRoots = null)
        : this(cameraImageService, hostTimeoutMs, trustedRoots, allowRemoteRefresh: true)
    {
    }

    private AoiDefectDictionaryService(
        ICameraImageService? cameraImageService,
        int hostTimeoutMs,
        IEnumerable<string>? trustedRoots,
        bool allowRemoteRefresh)
    {
        _cameraImageService = cameraImageService ?? new CameraImageService();
        _hostTimeoutMs = hostTimeoutMs > 0 ? hostTimeoutMs : DefaultHostTimeoutMs;
        _trustedRoots = NormalizeTrustedRoots(trustedRoots);
        _allowRemoteRefresh = allowRemoteRefresh;
        _snapshot = EmbeddedDefaultSnapshot;
    }

    public void UpdateTrustedRoots(IEnumerable<string>? trustedRoots) =>
        Volatile.Write(ref _trustedRoots, NormalizeTrustedRoots(trustedRoots));

    private static IReadOnlyList<string>? NormalizeTrustedRoots(IEnumerable<string>? trustedRoots) =>
        trustedRoots?
            .Where(static r => !string.IsNullOrWhiteSpace(r))
            .Select(static r => r.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    public string PicAbnormalCode => Volatile.Read(ref _snapshot).PicAbnormalCode;

    public string AlgAbnormalCode => Volatile.Read(ref _snapshot).AlgAbnormalCode;

    public string GetPicAbnormalCode(string? machine) => GetSnapshotForMachine(machine).PicAbnormalCode;

    public string GetAlgAbnormalCode(string? machine) => GetSnapshotForMachine(machine).AlgAbnormalCode;

    public AoiAbnormalKind ResolveAbnormalKind(string? defectCode) =>
        ResolveAbnormalKind(machine: null, defectCode);

    public AoiAbnormalKind ResolveAbnormalKind(string? machine, string? defectCode)
    {
        if (string.IsNullOrWhiteSpace(defectCode))
            return AoiAbnormalKind.None;

        string trimmed = defectCode.Trim();
        var snap = GetSnapshotForMachine(machine);

        if (string.Equals(trimmed, snap.PicAbnormalCode, StringComparison.OrdinalIgnoreCase))
            return AoiAbnormalKind.PicAbnormal;

        if (string.Equals(trimmed, snap.AlgAbnormalCode, StringComparison.OrdinalIgnoreCase))
            return AoiAbnormalKind.AlgAbnormal;

        return AoiAbnormalKind.None;
    }

    public AoiDefectMetadata Classify(AoiDefectPoint point, string? fallbackCode = null) =>
        Classify(machine: null, point, fallbackCode);

    public AoiDefectMetadata Classify(string? machine, AoiDefectPoint point, string? fallbackCode = null)
    {
        var snap = GetSnapshotForMachine(machine);
        string? pointCode = TrimOrNull(point.DefectCode);
        string? panelFallbackCode = TrimOrNull(fallbackCode);

        // 1. Primary lookup: explicit point-level DefectCode
        if (pointCode is not null &&
            TryResolveCodeMetadata(snap, pointCode, point.DefectTypeId, out var pointCodeMeta))
        {
            return pointCodeMeta;
        }

        // 2. Secondary lookup: TotalDefectInfo.Type >= 0 before consulting panel-level fallbackCode
        if (point.DefectTypeId >= 0 && snap.MetadataByTypeId.TryGetValue(point.DefectTypeId, out var typeMeta))
        {
            if (pointCode is null || string.Equals(pointCode, typeMeta.Code, StringComparison.OrdinalIgnoreCase))
                return typeMeta;

            return typeMeta with { Code = pointCode };
        }

        // 3. Tertiary lookup: panel-level fallbackCode only when neither point.DefectCode nor DefectTypeId matched
        if (panelFallbackCode is not null &&
            TryResolveCodeMetadata(snap, panelFallbackCode, defectTypeId: -1, out var fallbackCodeMeta))
        {
            return fallbackCodeMeta;
        }

        // 4. Fallback: preserve raw trimmed code under Other (belong=4, priority=16)
        string? rawCode = pointCode ?? panelFallbackCode;
        if (rawCode is null)
            return snap.EmptyFallbackMetadata;

        return new AoiDefectMetadata
        {
            Code = rawCode,
            Name = rawCode,
            MesBelong = "Other",
            Belong = 4,
            TypeId = point.DefectTypeId,
            PriorityRank = 16,
            AbnormalKind = AoiAbnormalKind.None,
            Origin = "Fallback"
        };
    }

    private static bool TryResolveCodeMetadata(
        TaxonomySnapshot snap,
        string code,
        short defectTypeId,
        out AoiDefectMetadata metadata)
    {
        if (string.Equals(code, snap.PicAbnormalCode, StringComparison.OrdinalIgnoreCase))
        {
            metadata = snap.PicAbnormalMetadata;
            return true;
        }

        if (string.Equals(code, snap.AlgAbnormalCode, StringComparison.OrdinalIgnoreCase))
        {
            metadata = snap.AlgAbnormalMetadata;
            return true;
        }

        // Code -> defectGradeSetting -> IndexCode -> DefectType
        if (snap.MetadataByGradeCode.TryGetValue(code, out var gradeMeta))
        {
            metadata = gradeMeta;
            return true;
        }

        // Direct match against DefectType.Code (prefer exact TypeId match when Code repeats like "LCD" / "Line_Long")
        if (defectTypeId >= 0 &&
            snap.MetadataByTypeId.TryGetValue(defectTypeId, out var exactTypeMeta) &&
            string.Equals(exactTypeMeta.Code, code, StringComparison.OrdinalIgnoreCase))
        {
            metadata = exactTypeMeta;
            return true;
        }

        if (snap.MetadataByTypeCode.TryGetValue(code, out var typeCodeMeta))
        {
            metadata = typeCodeMeta;
            return true;
        }

        metadata = null!;
        return false;
    }

    public async Task EnsureLoadedForMachinesAsync(
        IReadOnlyList<MachineConfig> machines,
        CancellationToken cancellationToken = default)
    {
        if (!_allowRemoteRefresh || machines is null)
            return;

        cancellationToken.ThrowIfCancellationRequested();

        var enabledMachines = new List<MachineConfig>(machines.Count);
        var activeMachineNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < machines.Count; i++)
        {
            var machine = machines[i];
            if (machine is not null && machine.Enabled)
            {
                enabledMachines.Add(machine);
                string machineName = machine.Name?.Trim() ?? string.Empty;
                if (!string.IsNullOrEmpty(machineName))
                {
                    activeMachineNames.Add(machineName);
                }
            }
        }

        if (enabledMachines.Count > 0)
        {
            using var gate = new SemaphoreSlim(MaxConcurrentMachineLoads, MaxConcurrentMachineLoads);
            var probeCache = new Dictionary<string, Lazy<Task<GeneralCfgProbeResult>>>(StringComparer.OrdinalIgnoreCase);
            var tasks = new Task[enabledMachines.Count];
            for (int i = 0; i < enabledMachines.Count; i++)
            {
                tasks[i] = LoadMachineSnapshotAsync(enabledMachines[i], gate, probeCache, cancellationToken);
            }

            await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        foreach (var existingKey in _machineSnapshots.Keys)
        {
            if (!activeMachineNames.Contains(existingKey))
            {
                _machineSnapshots.TryRemove(existingKey, out _);
            }
        }

        RecomputeDefaultSnapshot();
    }

    private void RecomputeDefaultSnapshot()
    {
        lock (_defaultSnapshotLock)
        {
            if (_machineSnapshots.IsEmpty)
            {
                Volatile.Write(ref _snapshot, EmbeddedDefaultSnapshot);
                return;
            }

            var ordered = new List<KeyValuePair<string, TaxonomySnapshot>>(_machineSnapshots);
            ordered.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Key, b.Key));

            TaxonomySnapshot first = ordered[0].Value;
            for (int i = 1; i < ordered.Count; i++)
            {
                if (!AreSnapshotsEquivalent(first, ordered[i].Value))
                {
                    Volatile.Write(ref _snapshot, EmbeddedDefaultSnapshot);
                    return;
                }
            }

            Volatile.Write(ref _snapshot, first);
        }
    }

    private static bool AreSnapshotsEquivalent(TaxonomySnapshot a, TaxonomySnapshot b)
    {
        if (ReferenceEquals(a, b))
            return true;

        return string.Equals(a.PicAbnormalCode, b.PicAbnormalCode, StringComparison.Ordinal) &&
               string.Equals(a.AlgAbnormalCode, b.AlgAbnormalCode, StringComparison.Ordinal) &&
               AreDictionariesEqual(a.MetadataByGradeCode, b.MetadataByGradeCode) &&
               AreDictionariesEqual(a.MetadataByTypeId, b.MetadataByTypeId) &&
               AreDictionariesEqual(a.MetadataByTypeCode, b.MetadataByTypeCode);
    }

    private static bool AreDictionariesEqual<TKey>(
        Dictionary<TKey, AoiDefectMetadata> left,
        Dictionary<TKey, AoiDefectMetadata> right) where TKey : notnull
    {
        if (ReferenceEquals(left, right))
            return true;

        if (left.Count != right.Count)
            return false;

        foreach (var (key, value) in left)
        {
            if (!right.TryGetValue(key, out var otherValue) || value != otherValue)
                return false;
        }

        return true;
    }

    private TaxonomySnapshot GetSnapshotForMachine(string? machine)
    {
        if (string.IsNullOrWhiteSpace(machine))
            return Volatile.Read(ref _snapshot);

        return _machineSnapshots.TryGetValue(machine.Trim(), out var machineSnapshot)
            ? machineSnapshot
            : EmbeddedDefaultSnapshot;
    }

    private readonly record struct GeneralCfgProbeResult(TaxonomySnapshot? Snapshot, bool VerifiedAbsent);

    private readonly record struct ResolvedGeneralCfgTarget(
        string NormalizedGeneralCfgDir,
        string GoArmsRoot,
        string DefectTypePath,
        string DefectGradePath);

    private async Task LoadMachineSnapshotAsync(
        MachineConfig machine,
        SemaphoreSlim gate,
        Dictionary<string, Lazy<Task<GeneralCfgProbeResult>>> probeCache,
        CancellationToken cancellationToken)
    {
        bool entered = false;
        try
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            entered = true;

            GeneralCfgProbeResult primary = await TryLoadMachineGeneralCfgAsync(
                machine.LogPath,
                probeCache,
                cancellationToken).ConfigureAwait(false);
            bool hasDistinctUnload = !string.IsNullOrWhiteSpace(machine.UnloadLogPath) &&
                !string.Equals(machine.LogPath?.Trim(), machine.UnloadLogPath.Trim(), StringComparison.OrdinalIgnoreCase);

            GeneralCfgProbeResult secondary = default;
            if (primary.Snapshot is null && hasDistinctUnload)
            {
                secondary = await TryLoadMachineGeneralCfgAsync(
                    machine.UnloadLogPath,
                    probeCache,
                    cancellationToken).ConfigureAwait(false);
            }

            TaxonomySnapshot? loaded = primary.Snapshot ?? secondary.Snapshot;
            string machineName = machine.Name?.Trim() ?? string.Empty;

            if (loaded is not null)
            {
                if (!string.IsNullOrEmpty(machineName))
                {
                    _machineSnapshots[machineName] = loaded;
                }
            }
            else if (_allowRemoteRefresh && primary.VerifiedAbsent && (!hasDistinctUnload || secondary.VerifiedAbsent))
            {
                if (!string.IsNullOrEmpty(machineName))
                {
                    _machineSnapshots.TryRemove(machineName, out _);
                }
            }
        }
        finally
        {
            if (entered)
            {
                gate.Release();
            }
        }
    }

    private bool TryResolveGeneralCfgTarget(string? logPath, out ResolvedGeneralCfgTarget target)
    {
        target = default;
        if (string.IsNullOrWhiteSpace(logPath))
            return false;

        string trimmedLogPath = logPath.Trim();
        var trustedRoots = Volatile.Read(ref _trustedRoots);
        if (!SecurityPathValidator.IsTrustedLogPath(trimmedLogPath, trustedRoots))
            return false;

        string? logsDir = Path.GetDirectoryName(trimmedLogPath);
        string? goArmsRoot = !string.IsNullOrWhiteSpace(logsDir) ? Path.GetDirectoryName(logsDir) : null;
        if (string.IsNullOrWhiteSpace(goArmsRoot))
            return false;

        string generalCfgDir = Path.Combine(goArmsRoot, "GeneralCfg");
        string defectTypePath = Path.Combine(generalCfgDir, "DefectType.json");
        string defectGradePath = Path.Combine(generalCfgDir, "defectGradeSetting.json");

        if (!SecurityPathValidator.IsTrustedLogPath(generalCfgDir, trustedRoots) ||
            !SecurityPathValidator.IsPathWithinOrEqualRoot(generalCfgDir, defectTypePath) ||
            !SecurityPathValidator.IsPathWithinOrEqualRoot(generalCfgDir, defectGradePath))
        {
            return false;
        }

        if (trustedRoots is { Count: > 0 } &&
            (!IsPathWithinAnyTrustedRoot(trimmedLogPath, trustedRoots) ||
             !IsPathWithinAnyTrustedRoot(generalCfgDir, trustedRoots)))
        {
            return false;
        }

        string normalizedDir;
        try
        {
            normalizedDir = Path.GetFullPath(generalCfgDir)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(normalizedDir))
            return false;

        target = new ResolvedGeneralCfgTarget(normalizedDir, goArmsRoot, defectTypePath, defectGradePath);
        return true;
    }

    private async Task<GeneralCfgProbeResult> TryLoadMachineGeneralCfgAsync(
        string? logPath,
        Dictionary<string, Lazy<Task<GeneralCfgProbeResult>>> probeCache,
        CancellationToken cancellationToken)
    {
        if (!TryResolveGeneralCfgTarget(logPath, out var target))
            return default;

        // Deduplicate GeneralCfg directory probes (and SMB host reachability checks) strictly within
        // this EnsureLoadedForMachinesAsync call; never cache negative or positive state across calls.
        Lazy<Task<GeneralCfgProbeResult>> lazyProbe;
        lock (probeCache)
        {
            if (!probeCache.TryGetValue(target.NormalizedGeneralCfgDir, out lazyProbe!))
            {
                lazyProbe = new Lazy<Task<GeneralCfgProbeResult>>(
                    () => ProbeGeneralCfgDirectoryAsync(target, cancellationToken),
                    LazyThreadSafetyMode.ExecutionAndPublication);
                probeCache[target.NormalizedGeneralCfgDir] = lazyProbe;
            }
        }

        return await lazyProbe.Value.ConfigureAwait(false);
    }

    private async Task<GeneralCfgProbeResult> ProbeGeneralCfgDirectoryAsync(
        ResolvedGeneralCfgTarget target,
        CancellationToken cancellationToken)
    {
        if (_cameraImageService.IsHostCircuitOpen(target.NormalizedGeneralCfgDir))
            return default;

        bool isUnc = SecurityPathValidator.IsUncLikePath(target.NormalizedGeneralCfgDir);
        if (isUnc)
        {
            bool reachable = await _cameraImageService
                .TestHostReachableAsync(target.NormalizedGeneralCfgDir, _hostTimeoutMs, cancellationToken)
                .ConfigureAwait(false);
            if (!reachable)
                return default;
        }

        TimeSpan loadTimeout = LoadTimeoutOverrideForTest is { } overrideTimeout && overrideTimeout > TimeSpan.Zero
            ? overrideTimeout
            : TimeSpan.FromMilliseconds(Math.Max(_hostTimeoutMs * 2L, 1500));
        var loadCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        loadCts.CancelAfter(loadTimeout);

        Task<GeneralCfgProbeResult>? loadTask = null;
        bool deferDisposeToTask = false;
        try
        {
            loadTask = Task.Run(
                () => LoadSnapshotFromFiles(target.GoArmsRoot, target.DefectTypePath, target.DefectGradePath, loadCts.Token),
                loadCts.Token);

            return await loadTask.WaitAsync(loadCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (loadTask is not null)
            {
                ObserveFaultedTask(loadTask);
            }
            throw;
        }
        catch (OperationCanceledException)
        {
            if (loadTask is not null)
            {
                ObserveFaultedTask(loadTask);
            }
            return default;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return default;
        }
        catch (JsonException)
        {
            return default;
        }
        finally
        {
            if (loadTask is { IsCompleted: false })
            {
                deferDisposeToTask = true;
                _ = loadTask.ContinueWith(
                    static (_, state) => ((CancellationTokenSource)state!).Dispose(),
                    loadCts,
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }

            if (!deferDisposeToTask)
            {
                loadCts.Dispose();
            }
        }
    }

    private static void ObserveFaultedTask(Task task)
    {
        if (!task.IsCompleted)
        {
            _ = task.ContinueWith(
                static t => _ = t.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
        else if (task.IsFaulted)
        {
            _ = task.Exception;
        }
    }

    private GeneralCfgProbeResult LoadSnapshotFromFiles(
        string goArmsRoot,
        string defectTypePath,
        string defectGradePath,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        BeforeGeneralCfgFileLoadForTest?.Invoke(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        TryLoadSingleJsonFile(
            defectTypePath,
            cancellationToken,
            out JsonDocument? defectTypeDoc,
            out bool defectTypeMissing,
            out bool defectTypeFailed);
        using var defectTypeScope = defectTypeDoc;

        TryLoadSingleJsonFile(
            defectGradePath,
            cancellationToken,
            out JsonDocument? gradeSettingDoc,
            out bool gradeSettingMissing,
            out bool gradeSettingFailed);
        using var gradeSettingScope = gradeSettingDoc;

        IReadOnlyList<DefectTypeEntry>? parsedDefectTypes = defectTypeDoc is not null
            ? ParseDefectTypeJson(defectTypeDoc.RootElement)
            : null;
        ParsedGradeSettings? parsedGrades = gradeSettingDoc is not null
            ? ParseDefectGradeSettingJson(gradeSettingDoc.RootElement)
            : null;

        bool anyFileFailed =
            defectTypeFailed ||
            gradeSettingFailed ||
            (defectTypeDoc is not null && parsedDefectTypes is null) ||
            (gradeSettingDoc is not null && parsedGrades is null);

        bool hasNonEmptyDefectTypes = parsedDefectTypes is { Count: > 0 };
        bool hasNonEmptyGrades = parsedGrades is { Entries.Count: > 0 } ||
            (parsedGrades is not null &&
             (!string.Equals(parsedGrades.PicAbnormalCode, DefaultPicAbnormalCode, StringComparison.OrdinalIgnoreCase) ||
              !string.Equals(parsedGrades.AlgAbnormalCode, DefaultAlgAbnormalCode, StringComparison.OrdinalIgnoreCase)));

        if (!hasNonEmptyDefectTypes && !hasNonEmptyGrades)
        {
            bool verifiedAbsent =
                defectTypeMissing &&
                gradeSettingMissing &&
                !anyFileFailed &&
                Directory.Exists(goArmsRoot);
            return new GeneralCfgProbeResult(null, VerifiedAbsent: verifiedAbsent);
        }

        return new GeneralCfgProbeResult(
            BuildSnapshot(
                hasNonEmptyDefectTypes ? parsedDefectTypes! : EmbeddedDefectTypes,
                parsedGrades?.Entries is { Count: > 0 } ? parsedGrades.Entries : EmbeddedGradeEntries,
                parsedGrades?.PicAbnormalCode ?? DefaultPicAbnormalCode,
                parsedGrades?.AlgAbnormalCode ?? DefaultAlgAbnormalCode),
            VerifiedAbsent: false);
    }

    private static bool TryLoadSingleJsonFile(
        string path,
        CancellationToken ct,
        out JsonDocument? document,
        out bool fileMissing,
        out bool fileFailed)
    {
        document = null;
        fileMissing = false;
        fileFailed = false;
        ct.ThrowIfCancellationRequested();

        try
        {
            using var fs = FileIoRetryHelper.OpenSharedReadStreamWithRetry(path, cancellationToken: ct);
            if (!TryReadBoundedBytes(fs, MaxConfigFileBytes, ct, out byte[] rawBytes))
            {
                fileFailed = true;
                return false;
            }

            document = ParseJsonBytesWithEncodingFallback(rawBytes);
            return true;
        }
        catch (FileNotFoundException)
        {
            fileMissing = true;
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            fileMissing = true;
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            fileFailed = true;
            return false;
        }
    }

    /// <summary>
    /// Reads up to <paramref name="maxBytes"/> from <paramref name="stream"/> using both an initial
    /// length check (when seekable) and a bounded <c>maxBytes + 1</c> read cap in case the file grows mid-read.
    /// </summary>
    internal static bool TryReadBoundedBytes(
        Stream stream,
        long maxBytes,
        CancellationToken ct,
        out byte[] rawBytes)
    {
        ArgumentNullException.ThrowIfNull(stream);
        rawBytes = [];

        if (stream.CanSeek && stream.Length > maxBytes)
            return false;

        int initialCapacity = stream.CanSeek && stream.Length > 0 && stream.Length <= int.MaxValue
            ? (int)Math.Min(stream.Length, maxBytes)
            : 4096;

        using var ms = new MemoryStream(initialCapacity);
        byte[] buffer = new byte[81920];
        long totalRead = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            long remainingCap = (maxBytes + 1) - totalRead;
            if (remainingCap <= 0)
                return false;

            int toRead = (int)Math.Min(buffer.Length, remainingCap);
            int read = stream.Read(buffer, 0, toRead);
            if (read == 0)
                break;

            totalRead += read;
            if (totalRead > maxBytes)
                return false;

            ms.Write(buffer, 0, read);
        }

        rawBytes = ms.ToArray();
        return true;
    }

    /// <summary>
    /// Parses JSON configuration bytes using lenient options (trailing commas and comments) with
    /// UTF-8 BOM stripping, UTF-16 LE/BE BOM detection (excluding UTF-32 LE BOM), strict UTF-8 without BOM,
    /// and GB18030 (CP54936) fallback.
    /// </summary>
    internal static JsonDocument ParseJsonBytesWithEncodingFallback(byte[] rawBytes)
    {
        ArgumentNullException.ThrowIfNull(rawBytes);

        // 1. UTF-8 BOM (EF BB BF): strip BOM before passing ReadOnlyMemory<byte> to JsonDocument.Parse.
        if (rawBytes.Length >= 3 &&
            rawBytes[0] == 0xEF &&
            rawBytes[1] == 0xBB &&
            rawBytes[2] == 0xBF)
        {
            ReadOnlyMemory<byte> utf8Payload = rawBytes.AsMemory(3);
            if (!Utf8.IsValid(utf8Payload.Span))
                throw new JsonException("Invalid UTF-8 byte sequence after UTF-8 BOM.");

            return JsonDocument.Parse(utf8Payload, LenientJsonOptions);
        }

        // 2. UTF-16 LE BOM (FF FE, excluding UTF-32 LE BOM FF FE 00 00) or UTF-16 BE BOM (FE FF).
        bool isUtf16Le = rawBytes.Length >= 2 &&
            rawBytes[0] == 0xFF &&
            rawBytes[1] == 0xFE &&
            !(rawBytes.Length >= 4 && rawBytes[2] == 0x00 && rawBytes[3] == 0x00);
        bool isUtf16Be = rawBytes.Length >= 2 &&
            rawBytes[0] == 0xFE &&
            rawBytes[1] == 0xFF;

        if (isUtf16Le || isUtf16Be)
        {
            if ((rawBytes.Length & 1) != 0)
                throw new JsonException("Truncated UTF-16 JSON payload.");

            Encoding utf16 = isUtf16Le ? Encoding.Unicode : Encoding.BigEndianUnicode;
            string json = utf16.GetString(rawBytes, 2, rawBytes.Length - 2);
            return JsonDocument.Parse(json, LenientJsonOptions);
        }

        // 3. Strict UTF-8 without BOM.
        if (Utf8.IsValid(rawBytes))
        {
            return JsonDocument.Parse(rawBytes, LenientJsonOptions);
        }

        // 4. Fallback to GB18030 (CP54936) for un-BOM'd Chinese/Taiwan AOI files.
        if (Gb18030Encoding is not null)
        {
            string gbJson = Gb18030Encoding.GetString(rawBytes);
            return JsonDocument.Parse(gbJson, LenientJsonOptions);
        }

        return JsonDocument.Parse(rawBytes, LenientJsonOptions);
    }

    private static IReadOnlyList<DefectTypeEntry>? ParseDefectTypeJson(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return null;

        if (!TryGetPropertyIgnoreCase(root, "DefectType", out var defectTypeArr) ||
            defectTypeArr.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var list = new List<DefectTypeEntry>();
        foreach (var item in defectTypeArr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;

            if (!TryGetIntIgnoreCase(item, "Type", out int typeId))
                continue;

            string code = GetTrimmedStringIgnoreCase(item, "Code");
            if (string.IsNullOrEmpty(code))
                continue;

            string mesBelong = NormalizeMesBelong(GetTrimmedStringIgnoreCase(item, "MESbelong"));
            int belong = TryGetIntIgnoreCase(item, "belong", out int b) ? b : InferBelongFromMesBelong(mesBelong);
            string name = GetTrimmedStringIgnoreCase(item, "Name");

            list.Add(new DefectTypeEntry(typeId, code, mesBelong, belong, name));
        }

        return list;
    }

    private static ParsedGradeSettings? ParseDefectGradeSettingJson(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return null;

        string picCode = DefaultPicAbnormalCode;
        if (TryGetPropertyIgnoreCase(root, "PicAbnormal", out var picObj) && picObj.ValueKind == JsonValueKind.Object)
        {
            string parsedPic = GetTrimmedStringIgnoreCase(picObj, "code");
            if (!string.IsNullOrEmpty(parsedPic))
                picCode = parsedPic;
        }

        string algCode = DefaultAlgAbnormalCode;
        if (TryGetPropertyIgnoreCase(root, "AlgAbnormal", out var algObj) && algObj.ValueKind == JsonValueKind.Object)
        {
            string parsedAlg = GetTrimmedStringIgnoreCase(algObj, "code");
            if (!string.IsNullOrEmpty(parsedAlg))
                algCode = parsedAlg;
        }

        var entries = new List<GradeEntry>();
        var seenCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        ReadOnlySpan<(string JsonKey, string Origin)> categoryOrder =
        [
            ("Defect", "Module"),
            ("PointDefect", "Cell-Point"),
            ("LineDefect", "Cell-Line"),
            ("MuraDefect", "Cell-Mura"),
            ("BigDefect", "Cell-Big")
        ];

        foreach (var (jsonKey, origin) in categoryOrder)
        {
            if (!TryGetPropertyIgnoreCase(root, jsonKey, out var arr) || arr.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;

                string code = GetTrimmedStringIgnoreCase(item, "Code");
                if (string.IsNullOrEmpty(code) || !seenCodes.Add(code))
                    continue;

                int indexCode = TryGetIntIgnoreCase(item, "IndexCode", out int parsedIdx) ? parsedIdx : -1;
                string name = GetTrimmedStringIgnoreCase(item, "Name");

                entries.Add(new GradeEntry(code, indexCode, origin, name));
            }
        }

        return new ParsedGradeSettings(picCode, algCode, entries);
    }

    private static TaxonomySnapshot BuildSnapshot(
        IReadOnlyList<DefectTypeEntry> defectTypes,
        IReadOnlyList<GradeEntry> gradeEntries,
        string picAbnormalCode,
        string algAbnormalCode)
    {
        var metadataByTypeId = new Dictionary<int, AoiDefectMetadata>();
        var metadataByTypeCode = new Dictionary<string, AoiDefectMetadata>(StringComparer.OrdinalIgnoreCase);

        foreach (var dt in defectTypes)
        {
            string mesBelong = NormalizeMesBelong(dt.MesBelong);
            string code = dt.Code.Trim();
            string name = string.IsNullOrEmpty(dt.Name) ? code : dt.Name.Trim();

            var meta = new AoiDefectMetadata
            {
                Code = code,
                Name = name,
                MesBelong = mesBelong,
                Belong = dt.Belong,
                TypeId = dt.Type,
                PriorityRank = ResolvePriorityRank(code, mesBelong, picAbnormalCode, algAbnormalCode),
                AbnormalKind = AoiAbnormalKind.None,
                Origin = "DefectType"
            };

            metadataByTypeId.TryAdd(dt.Type, meta);
            if (!string.IsNullOrEmpty(code))
            {
                metadataByTypeCode.TryAdd(code, meta);
            }
        }

        var metadataByGradeCode = new Dictionary<string, AoiDefectMetadata>(StringComparer.OrdinalIgnoreCase);
        foreach (var ge in gradeEntries)
        {
            string code = ge.Code.Trim();
            if (string.IsNullOrEmpty(code) || metadataByGradeCode.ContainsKey(code))
                continue;

            AoiDefectMetadata? linkedType = null;
            if (ge.IndexCode >= 0)
            {
                metadataByTypeId.TryGetValue(ge.IndexCode, out linkedType);
            }

            string mesBelong = linkedType?.MesBelong ?? "Other";
            int belong = linkedType?.Belong ?? 4;
            int typeId = linkedType?.TypeId ?? ge.IndexCode;
            string name = !string.IsNullOrEmpty(ge.Name)
                ? ge.Name.Trim()
                : (linkedType?.Name ?? code);

            var meta = new AoiDefectMetadata
            {
                Code = code,
                Name = name,
                MesBelong = mesBelong,
                Belong = belong,
                TypeId = typeId,
                PriorityRank = ResolvePriorityRank(code, mesBelong, picAbnormalCode, algAbnormalCode),
                AbnormalKind = AoiAbnormalKind.None,
                Origin = ge.Origin
            };

            metadataByGradeCode[code] = meta;
        }

        var picMeta = new AoiDefectMetadata
        {
            Code = picAbnormalCode,
            Name = "PicAbnormal",
            MesBelong = "Other",
            Belong = 4,
            TypeId = -1,
            PriorityRank = 1,
            AbnormalKind = AoiAbnormalKind.PicAbnormal,
            Origin = "Abnormal"
        };

        var algMeta = new AoiDefectMetadata
        {
            Code = algAbnormalCode,
            Name = "AlgAbnormal",
            MesBelong = "Other",
            Belong = 4,
            TypeId = -1,
            PriorityRank = 1,
            AbnormalKind = AoiAbnormalKind.AlgAbnormal,
            Origin = "Abnormal"
        };

        var emptyFallback = new AoiDefectMetadata
        {
            Code = string.Empty,
            Name = string.Empty,
            MesBelong = "Other",
            Belong = 4,
            TypeId = -1,
            PriorityRank = 16,
            AbnormalKind = AoiAbnormalKind.None,
            Origin = "Fallback"
        };

        return new TaxonomySnapshot(
            picAbnormalCode,
            algAbnormalCode,
            picMeta,
            algMeta,
            emptyFallback,
            metadataByGradeCode,
            metadataByTypeId,
            metadataByTypeCode);
    }

    private static int ResolvePriorityRank(
        string code,
        string mesBelong,
        string picAbnormalCode,
        string algAbnormalCode)
    {
        if (string.Equals(code, picAbnormalCode, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(code, algAbnormalCode, StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }

        if (string.Equals(code, "MOPTN", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(code, "MBLTS", StringComparison.OrdinalIgnoreCase))
        {
            return 3;
        }

        if (string.Equals(code, "MOSTK", StringComparison.OrdinalIgnoreCase))
            return 5;

        if (string.Equals(code, "MCLCB", StringComparison.OrdinalIgnoreCase))
            return 6;

        return mesBelong switch
        {
            "Line" => 7,
            "BrightDot" => 9,
            "BlackDot" => 10,
            "LightLeak" or "DengYing" => 11,
            "Block" => 13,
            "Mura" => 15,
            _ => 16
        };
    }

    private static string NormalizeMesBelong(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "Other";

        string trimmed = raw.Trim();
        foreach (string canonical in AoiDefectMetadata.CanonicalMesBelongGroups)
        {
            if (string.Equals(trimmed, canonical, StringComparison.OrdinalIgnoreCase))
                return canonical;
        }

        return "Other";
    }

    private static int InferBelongFromMesBelong(string mesBelong) => mesBelong switch
    {
        "BrightDot" or "BlackDot" => 1,
        "Line" => 2,
        "Mura" or "LightLeak" => 3,
        _ => 4
    };

    private static string? TrimOrNull(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        return value.Trim();
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.TryGetProperty(name, out value))
            return true;

        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static string GetTrimmedStringIgnoreCase(JsonElement obj, string name)
    {
        if (!TryGetPropertyIgnoreCase(obj, name, out var prop))
            return string.Empty;

        return prop.ValueKind == JsonValueKind.String
            ? (prop.GetString()?.Trim() ?? string.Empty)
            : string.Empty;
    }

    private static bool TryGetIntIgnoreCase(JsonElement obj, string name, out int value)
    {
        value = 0;
        if (!TryGetPropertyIgnoreCase(obj, name, out var prop))
            return false;

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out value))
            return true;

        if (prop.ValueKind == JsonValueKind.String)
        {
            return int.TryParse(
                prop.GetString()?.Trim(),
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out value);
        }

        return false;
    }

    private readonly record struct DefectTypeEntry(int Type, string Code, string MesBelong, int Belong, string Name);

    private readonly record struct GradeEntry(string Code, int IndexCode, string Origin, string Name);

    private sealed record ParsedGradeSettings(string PicAbnormalCode, string AlgAbnormalCode, IReadOnlyList<GradeEntry> Entries);

    private sealed class TaxonomySnapshot(
        string picAbnormalCode,
        string algAbnormalCode,
        AoiDefectMetadata picAbnormalMetadata,
        AoiDefectMetadata algAbnormalMetadata,
        AoiDefectMetadata emptyFallbackMetadata,
        Dictionary<string, AoiDefectMetadata> metadataByGradeCode,
        Dictionary<int, AoiDefectMetadata> metadataByTypeId,
        Dictionary<string, AoiDefectMetadata> metadataByTypeCode)
    {
        public string PicAbnormalCode { get; } = picAbnormalCode;
        public string AlgAbnormalCode { get; } = algAbnormalCode;
        public AoiDefectMetadata PicAbnormalMetadata { get; } = picAbnormalMetadata;
        public AoiDefectMetadata AlgAbnormalMetadata { get; } = algAbnormalMetadata;
        public AoiDefectMetadata EmptyFallbackMetadata { get; } = emptyFallbackMetadata;
        public Dictionary<string, AoiDefectMetadata> MetadataByGradeCode { get; } = metadataByGradeCode;
        public Dictionary<int, AoiDefectMetadata> MetadataByTypeId { get; } = metadataByTypeId;
        public Dictionary<string, AoiDefectMetadata> MetadataByTypeCode { get; } = metadataByTypeCode;
    }

    // Verified verbatim against GoArms 192.168.3.205 / 192.168.3.206 GeneralCfg\DefectType.json (102 entries; 17 omitted intentionally).
    private static readonly DefectTypeEntry[] EmbeddedDefectTypes =
    [
        new(0, "Black_InLight", "BlackDot", 1, "暗点"),
        new(1, "White_InLight", "Block", 1, "白点"),
        new(2, "White_InDark", "BrightDot", 1, "亮点"),
        new(3, "Black_InDark", "BlackDot", 1, "黑色暗点"),
        new(4, "White_Stars", "BrightDot", 1, "漫天星"),
        new(5, "Line_Long", "Line", 2, "长线缺陷"),
        new(6, "ShortVSratch", "Block", 4, "短竖条纹"),
        new(7, "Sratch", "Block", 4, "划痕"),
        new(8, "Bubble", "Block", 4, "气泡"),
        new(9, "Region", "Mura", 3, "亮暗区"),
        new(10, "MuraDark", "Mura", 3, "mura黑团"),
        new(11, "MuraBright", "Mura", 3, "mura白团"),
        new(12, "MuraHV", "Mura", 3, "横竖mura"),
        new(13, "MuraBlob", "Mura", 1, "黑白团"),
        new(14, "MuraBlob_Black", "Mura", 3, "黑团"),
        new(15, "MuraBlob_White", "Mura", 3, "白团"),
        new(16, "MuraSideview_White", "Mura", 3, "斜视mura"),
        new(18, "NewtonRing", "Mura", 3, "牛顿环"),
        new(19, "LightLeakageSide", "LightLeak", 3, "边缘漏光"),
        new(20, "DimDft_InLight", "BrightDot", 1, "群聚亮点"),
        new(21, "DimDft_InDark", "BlackDot", 1, "群聚暗点"),
        new(22, "Pattern", "Other", 4, "喷码"),
        new(23, "Label", "Other", 4, "标签"),
        new(24, "QRcode", "Other", 4, "二维码"),
        new(25, "Portrait", "Other", 4, "人像图"),
        new(26, "BlackWhite", "Other", 4, "waku缺陷"),
        new(27, "Crosstalk", "Other", 4, "crosstalk缺陷"),
        new(28, "Strip", "Other", 4, "条纹缺陷"),
        new(29, "BlackHalf", "BrightDot", 1, "半黑半白缺陷"),
        new(30, "Leakage", "Other", 4, "漏光"),
        new(31, "ShortFi", "Other", 4, "膜短"),
        new(32, "TPLine", "Other", 4, "贴片偏移"),
        new(33, "dotInBoundary", "BlackDot", 1, "边缘点"),
        new(34, "TooLot", "Other", 4, "缺陷过多"),
        new(35, "POLTop", "BlackDot", 1, "面片异物"),
        new(36, "POLBottom", "BlackDot", 1, "底片异物"),
        new(37, "LCD", "BlackDot", 1, "cell异物"),
        new(38, "LCD", "BrightDot", 1, "黑画面亮点"),
        new(39, "AJD", "Block", 4, "按键灯"),
        new(40, "RedCross", "Other", 4, "红十字画面缺陷"),
        new(41, "ColorGreyStrip", "Other", 4, "彩阶灰阶画面缺陷"),
        new(42, "WBW", "BrightDot", 1, "WBW"),
        new(43, "BWB", "BrightDot", 1, "BWB"),
        new(44, "DarkRect", "Block", 4, "方格不良"),
        new(45, "MuraColor", "Mura", 3, "彩色mura"),
        new(46, "BYC", "Other", 4, "百叶窗"),
        new(47, "DengYing", "DengYing", 4, "灯影"),
        new(48, "QPGDFT", "Other", 4, "棋盘格"),
        new(49, "GreyScaleMura", "Mura", 3, "灰阶mura"),
        new(50, "YB", "Other", 4, "边缘发亮"),
        new(51, "BlackInvade", "Block", 1, "黑胶入侵"),
        new(52, "DarkMist", "Mura", 3, "黑雾mura"),
        new(53, "White_InDarkCircle", "BrightDot", 1, "圆孔漏光"),
        new(54, "BlackWhiteCircle", "Other", 4, "圆孔waku缺陷"),
        new(55, "dotInBoundaryCircle", "BlackDot", 1, "圆孔异物"),
        new(56, "BL", "Other", 1, "BL"),
        new(57, "DenseMura", "Mura", 3, "条纹mura"),
        new(58, "MuraHVInBlue", "Mura", 3, "横竖mura"),
        new(59, "Ear", "Other", 4, "Notch不良"),
        new(60, "MuraBlob_BlackView4", "Mura", 3, "黑团"),
        new(61, "MuraBlob_WhiteView4", "Mura", 3, "白团"),
        new(62, "VGreySacle", "Other", 4, "灰阶画面缺陷"),
        new(63, "FOFO", "Other", 4, "区块缺陷"),
        new(64, "TPYW", "BlackDot", 1, "TP异物"),
        new(65, "ColorStripDarkLine", "Line", 2, "彩条画面暗线"),
        new(66, "AntiPeep", "Other", 4, "防偷窥"),
        new(67, "Line_Long_Bound", "Line", 2, "侧边亮线"),
        new(68, "Circle_White", "Mura", 3, "白吸盘mura"),
        new(69, "Circle_Black", "Mura", 3, "暗吸盘mura"),
        new(70, "Line_Long_StepShape", "Other", 4, "分屏mura"),
        new(71, "DarkVShadow", "Mura", 3, "底部暗影"),
        new(72, "ThornsHLine", "Line", 2, "荆棘H线"),
        new(73, "Line_Long_Thin", "Line", 2, "细线"),
        new(74, "RedShift", "Other", 4, "画素偏移"),
        new(75, "Line_Long_Light", "Line", 2, "Line_Long_Light"),
        new(76, "MuraBlob_BlackSmall", "Mura", 3, "小黑团"),
        new(77, "StripStain", "Mura", 3, "红蓝斑"),
        new(81, "Defect_ROI", "Other", 4, "定位失败"),
        new(84, "Line_Long", "Line", 2, "线类不良"),
        new(85, "Line_Long", "Line", 2, "线类不良"),
        new(86, "Line_Long", "Line", 2, "线类不良"),
        new(90, "colorStep", "Other", 3, "彩色不良"),
        new(91, "Line_Long", "Line", 2, "线类不良_91"),
        new(92, "Line_Long", "Line", 2, "线类不良_92"),
        new(93, "Line_Long", "Line", 2, "线类不良_93"),
        new(94, "Line_Long", "Line", 2, "线类不良_94"),
        new(95, "Line_Long", "Line", 2, "线类不良_95"),
        new(96, "Line_Long", "Line", 2, "线类不良_96"),
        new(97, "Line_Long", "Line", 2, "线类不良_97"),
        new(98, "Line_Long", "Line", 2, "线类不良_98"),
        new(99, "Line_Long", "Line", 2, "线类不良_99"),
        new(100, "Line_Long", "Line", 2, "线类不良_100"),
        new(105, "FLICKER", "Other", 4, "FLICKER"),
        new(108, "ShortScratch", "Other", 4, "短划痕"),
        new(109, "Cluster", "Other", 4, "Cluster"),
        new(110, "TPRectLine", "Other", 4, "TPRectLine"),
        new(111, "DiagonalMura", "Mura", 3, "斜纹Mura"),
        new(112, "VerticalMura", "Mura", 3, "垂直Mura"),
        new(113, "PixelDarkDot", "BlackDot", 1, "像素暗点"),
        new(114, "WeakMura", "Mura", 3, "轻微Mura"),
        new(115, "DeepDarkRect", "Block", 4, "重载不良"),
        new(116, "LightRect", "Block", 4, "重载不良")
    ];

    // Verified verbatim against GoArms 192.168.3.205 / 192.168.3.206 GeneralCfg\defectGradeSetting.json
    // in exact precedence order: Defect -> PointDefect -> LineDefect -> MuraDefect -> BigDefect.
    private static readonly GradeEntry[] EmbeddedGradeEntries =
    [
        // Defect[] (Module)
        new("MOPTN", 81, "Module", "显示异常"),
        new("MMCIR", 13, "Module", "圈状Mura"),
        new("MMBLS", 14, "Module", "黑点Mura"),
        new("MMWHS", 15, "Module", "白点Mura"),
        new("MDBRP", 2, "Module", "亮点"),
        new("MDAB2", 2, "Module", "二连亮点"),
        new("MDAB3", 2, "Module", "三连亮点"),
        new("MDABO", 2, "Module", "3个以上连续亮点"),
        new("MDBTD", 4, "Module", "亮点点距"),
        new("MCPTB", 2, "Module", "Cell异物亮"),
        new("MPPTC", 2, "Module", "上偏光板异物亮"),
        new("MPPTT", 2, "Module", "下偏光板异物亮"),
        new("MPPT5", 2, "Module", "双侧偏光板异物亮"),
        new("MFBML", 2, "Module", "BM缺失"),
        new("MFGLS", 2, "Module", "绿色阻缺失"),
        new("MFBLS", 2, "Module", "蓝色阻缺失"),
        new("MFRLS", 2, "Module", "红色阻缺失"),
        new("MDWBP", 2, "Module", "微亮点"),
        new("MDLEK", 2, "Module", "Leak亮点"),
        new("MMBBS", 0, "Module", "黑阶黑点"),
        new("MMBWS", 1, "Module", "黑阶白点"),
        new("MDDPT", 0, "Module", "暗点"),
        new("MDAD2", 0, "Module", "二连暗点"),
        new("MDAD3", 0, "Module", "三连暗点"),
        new("MDADO", 0, "Module", "3个以上连续暗点"),
        new("MDGSP", 0, "Module", "灰阶暗点"),
        new("MDDKD", 0, "Module", "暗点点距"),
        new("MDBAD", 0, "Module", "亮暗并列"),
        new("MDBDT", 0, "Module", "亮暗点总数"),
        new("MCPTD", 0, "Module", "Cell异物暗"),
        new("MCDTC", 14, "Module", "Cell脏污"),
        new("MCSCC", 2, "Module", "Cell划伤"),
        new("MPPCD", 0, "Module", "偏光板异物暗"),
        new("MDSBP", 4, "Module", "碎亮点"),
        new("MLDCS", 91, "Module", "垂直渐变线"),
        new("MLGCS", 96, "Module", "水平渐变线"),
        new("MLDOP", 93, "Module", "垂直断线"),
        new("MLGOP", 98, "Module", "水平断线"),
        new("MLFDW", 96, "Module", "密集型水平淡线"),
        new("MLCRS", 5, "Module", "十字线"),
        new("MLDOT", 44, "Module", "线上有点"),
        new("MMVWL", 12, "Module", "垂直白线Mura"),
        new("MMVBL", 12, "Module", "垂直黑线Mura"),
        new("MMHWL", 12, "Module", "水平白线Mura"),
        new("MMHBL", 12, "Module", "水平黑线Mura"),
        new("MMVBB", 12, "Module", "垂直黑带Mura"),
        new("MMVWB", 12, "Module", "垂直白带Mura"),
        new("MMHBB", 12, "Module", "水平黑带Mura"),
        new("MMHWB", 12, "Module", "水平白带Mura"),
        new("MMBPB", 91, "Module", "黑阶黑线Mura"),
        new("MLDBT", 96, "Module", "垂直亮线"),
        new("MLDDK", 98, "Module", "垂直暗线"),
        new("MLDSH", 98, "Module", "垂直区块线"),
        new("MLGBT", 91, "Module", "水平亮线"),
        new("MLGDK", 93, "Module", "水平暗线"),
        new("MLGSH", 93, "Module", "水平区块线"),
        new("MLGSB", 93, "Module", "灰阶Bit线"),
        new("MMARD", 13, "Module", "周边Mura"),
        new("MMPSM", 70, "Module", "分屏Mura"),
        new("MMARC", 13, "Module", "弧状Mura"),
        new("MMSAN", 13, "Module", "沙沙状Mura"),
        new("MMWAT", 13, "Module", "水痕Mura"),
        new("MMWAV", 11, "Module", "波浪Mura"),
        new("MMOBL", 13, "Module", "斜纹Mura"),
        new("MMOTS", 13, "Module", "其他Mura"),
        new("MMCOG", 13, "Module", "COG mura"),
        new("MMBPS", 45, "Module", "黑阶色偏"),
        new("MMGPC", 45, "Module", "灰阶色偏"),
        new("MMGBC", 45, "Module", "灰阶渐变色偏"),
        new("MMRUA", 13, "Module", "非等间距Rub Mura"),
        new("MMRUB", 13, "Module", "等间距Rub Mura"),
        new("MMRUC", 13, "Module", "整面Rub Mura"),
        new("MMMSP", 13, "Module", "摩尔纹"),
        new("MMPSA", 13, "Module", "PS Mura"),
        new("MMGST", 13, "Module", "Ghosting（鬼影）"),
        new("MFUEC", 14, "Module", "颜色不均"),
        new("MOHCT", 45, "Module", "横向串扰"),
        new("MOVCT", 45, "Module", "纵向串扰"),
        new("MPBBC", 15, "Module", "上偏光板气泡"),
        new("MPBBT", 15, "Module", "下偏光板气泡"),
        new("MPBB5", 15, "Module", "双侧偏光板气泡"),
        new("MPDTC", 14, "Module", "上偏光板脏污"),
        new("MPDTT", 14, "Module", "下偏光板脏污"),
        new("MPDT5", 14, "Module", "双侧偏光板脏污"),
        new("MPMSC", 15, "Module", "上偏光板刺伤"),
        new("MPMST", 15, "Module", "下偏光板刺伤"),
        new("MPSC5", 15, "Module", "双侧偏光板划伤"),
        new("MPSCA", 15, "Module", "偏光板烫伤"),
        new("MMLLK", 30, "Module", "漏光"),
        new("MOLBZ", 30, "Module", "LCD blaze（顶白）"),
        new("MPPAC", 81, "Module", "上偏光板异常"),
        new("MPPAT", 81, "Module", "下偏光板异常"),
        new("MALCL", 81, "Module", "液晶泄露"),
        new("MCLCB", 81, "Module", "液晶气泡"),
        new("MOSTK", 303, "Module", "画面延迟"),
        new("MBSHD", 14, "Module", "BL暗影"),
        new("MBPWF", 0, "Module", "B/L异物"),
        new("MBFFS", 14, "Module", "B/L萤火虫"),
        new("MBLLG", 30, "Module", "B/L漏光"),
        new("MBWST", 1, "Module", "B/L白点"),
        new("MBWCD", 15, "Module", "B/L白团"),
        new("MBNTR", 15, "Module", "B/L牛顿环"),
        new("MBLTS", 81, "Module", "B/L不亮"),
        new("MBBGD", 14, "Module", "B/L黑胶不良"),
        new("MBOTD", 14, "Module", "B/L其他不良"),
        new("MBSCT", 14, "Module", "B/L 刮伤"),
        new("MBWVG", 15, "Module", "B/L 水波纹"),
        new("MBDRY", 14, "Module", "B/L脏污"),
        new("MBBFD", 14, "Module", "B/L褶皱"),
        new("MBCLT", 14, "Module", "LB线接口漏光"),
        new("MBMLO", 14, "Module", "B/L 灯条不亮"),

        // PointDefect[] (Cell-Point)
        new("CCBPT", 37, "Cell-Point", "发亮异物"),
        new("CDRB2", 38, "Cell-Point", "修补亮点"),
        new("CDGBP", 29, "Cell-Point", "Gomi亮点"),
        new("CDHBP", 2, "Cell-Point", "高频亮点"),
        new("CDLBP", 4, "Cell-Point", "群亮点"),
        new("CDDKP", 0, "Cell-Point", "单颗暗点"),
        new("CDAD2", 0, "Cell-Point", "2连暗点"),
        new("CDDP2", 0, "Cell-Point", "2颗暗点"),
        new("CDLDP", 0, "Cell-Point", "群暗点"),
        new("CDLBD", 0, "Cell-Point", "群亮暗点"),
        new("CDSBP", 4, "Cell-Point", "碎亮点"),
        new("CMBRS", 0, "Cell-Point", "圆形黑点"),
        new("CMWRS", 1, "Cell-Point", "圆形白点"),
        new("CMCLD", 1, "Cell-Point", "云状Mura"),
        new("CCSPT", 0, "Cell-Point", "有核异物"),
        new("COCSP", 4, "Cell-Point", "黑阶色斑"),

        // LineDefect[] (Cell-Line)
        new("CLDTL", 91, "Cell-Line", "垂直线"),
        new("CLGTL", 96, "Cell-Line", "水平线"),
        new("CLDOP", 93, "Cell-Line", "垂直断线"),
        new("CLGOP", 98, "Cell-Line", "水平断线"),
        new("COBPL", 5, "Cell-Line", "开机亮线"),
        new("COLTP", 44, "Cell-Line", "线状TP"),

        // MuraDefect[] (Cell-Mura)
        new("CMHMU", 12, "Cell-Mura", "水平Mura"),
        new("CMVMU", 12, "Cell-Mura", "垂直Mura"),
        new("CMARD", 13, "Cell-Mura", "周边Mura"),
        new("CMOBL", 13, "Cell-Mura", "斜纹Mura"),
        new("CMCIR", 13, "Cell-Mura", "圈状Mura"),
        new("CMACA", 45, "Cell-Mura", "对组色偏"),

        // BigDefect[] (Cell-Big)
        new("COFTP", 44, "Cell-Big", "Flicker小方格"),
        new("COBTP", 44, "Cell-Big", "块状TP1")
    ];

    private static readonly TaxonomySnapshot EmbeddedDefaultSnapshot = BuildSnapshot(
        EmbeddedDefectTypes,
        EmbeddedGradeEntries,
        DefaultPicAbnormalCode,
        DefaultAlgAbnormalCode);

    private static bool IsPathWithinAnyTrustedRoot(string candidatePath, IReadOnlyList<string> trustedRoots)
    {
        for (int i = 0; i < trustedRoots.Count; i++)
        {
            if (SecurityPathValidator.IsPathWithinOrEqualRoot(trustedRoots[i], candidatePath))
                return true;
        }
        return false;
    }

    public static AoiDefectDictionaryService Default { get; } = new(
        cameraImageService: null,
        hostTimeoutMs: DefaultHostTimeoutMs,
        trustedRoots: null,
        allowRemoteRefresh: false);
}
