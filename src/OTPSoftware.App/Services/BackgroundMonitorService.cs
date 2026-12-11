using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Threading;
using OTPSoftware.Core.Helpers;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;
using OTPSoftware.Core.Services;

namespace OTPSoftware.App.Services;

/// <summary>
/// Manages asynchronous SMB file I/O, PeriodicTimer real-time log tail polling, camera health probing,
/// and image/MES lookups without blocking the WPF STA UI Dispatcher thread.
/// </summary>
public sealed partial class BackgroundMonitorService : IDisposable
{
    private readonly ILogTailReaderService _tailReader;
    private readonly ICameraImageService _cameraImageService;
    private readonly IMesDetailService _mesDetailService;
    private readonly IUnloadLogParserService _unloadLogParser;
    private readonly IUnloadEnrichmentStore _unloadEnrichmentStore;
    private readonly ErrorLoggerService _errorLogger;
    private readonly TuningOptions _tuning;
    private readonly TimeProvider _timeProvider;
    private IReadOnlyList<string>? _trustedLogRoots;
    private readonly ConcurrentDictionary<LogTailState, byte> _inFlightStates = new(ReferenceEqualityComparer.Instance);

    public const long RealtimeCatchUpMaxBytes = 16L * 1024 * 1024;
    private const int WatcherRetryCooldownSec = 30;
    private const int WatcherErrorRetryCooldownSec = 5;
    private static readonly byte[] UnloadLineMarkerUtf8 = "Send UI information:"u8.ToArray();

    internal int WatcherErrorRetryCooldownMs { get; set; } = WatcherErrorRetryCooldownSec * 1000;
    internal int UnloadRealtimeJoinTimeoutMs { get; set; } = 2000;
    internal int UnloadStopDrainTimeoutMs { get; set; } = 2000;
    internal int WatcherCreateTimeoutMs { get; set; } = -1;
    internal Func<string, string, FileSystemWatcher>? WatcherFactory { get; init; }
    internal Func<string, string, CancellationToken, Action<FileSystemWatcher>, Task<FileSystemWatcher>>? WatcherFactoryOverrideForTest { get; set; }
    internal TimeSpan WatcherDebounceDelayOverrideForTest { get; set; } = TimeSpan.Zero;

    private readonly Dictionary<string, FileSystemWatcher> _watchersByKey = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _watcherRetryAfterUtc = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<FileSystemWatcher, string> _pendingWatchers = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<FileSystemWatcher> _failedPendingWatchers = new(ReferenceEqualityComparer.Instance);
    private ITimer? _watcherDebounceTimer;
    private bool _watcherSignalScheduled;
    private readonly Lock _watcherLock = new();
    private readonly Lock _realtimeLifecycleLock = new();
    private long _realtimeSessionId;
    private Func<Task>? _triggerPollAsync;

    internal ITimer? WatcherDebounceTimerForTest
    {
        get
        {
            lock (_watcherLock)
            {
                return _watcherDebounceTimer;
            }
        }
    }

    internal int ActiveWatcherCount
    {
        get
        {
            lock (_watcherLock)
            {
                return _watchersByKey.Count;
            }
        }
    }

    internal int PendingWatcherCount
    {
        get
        {
            lock (_watcherLock)
            {
                return _pendingWatchers.Count + _failedPendingWatchers.Count;
            }
        }
    }

    private CancellationTokenSource? _tailJobCts;
    private CancellationTokenSource? _unloadJobCts;
    private long _unloadLoadGeneration;
    private CancellationTokenSource? _realtimeLoopCts;
    private PeriodicTimer? _realtimeTimer;
    private Task? _realtimeLoopTask;

    private CancellationTokenSource? _cameraLoopCts;
    private PeriodicTimer? _cameraTimer;
    private Task? _cameraLoopTask;

    private bool _disposed;

    public int ActiveLogWatchersCount
    {
        get
        {
            List<FileSystemWatcher>? staleWatchers;
            int count;
            lock (_watcherLock)
            {
                staleWatchers = CollectInactiveWatchersLocked();
                count = _watchersByKey.Count;
            }

            DisposeWatcherInstances(staleWatchers);
            return count;
        }
    }

    [GeneratedRegex(@"(?<=\.log|\.txt|\.json)\s+(?=[A-Za-z]:|\\\\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex JoinedPathSplitRegex();

    public BackgroundMonitorService(
        ILogTailReaderService? tailReader = null,
        ICameraImageService? cameraImageService = null,
        IMesDetailService? mesDetailService = null,
        ErrorLoggerService? errorLogger = null,
        TuningOptions? tuning = null,
        IUnloadLogParserService? unloadLogParser = null,
        IUnloadEnrichmentStore? unloadEnrichmentStore = null,
        IEnumerable<string>? trustedLogRoots = null,
        TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _tailReader = tailReader ?? new LogTailReaderService();
        _cameraImageService = cameraImageService ?? new CameraImageService(timeProvider: _timeProvider);
        _mesDetailService = mesDetailService ?? new MesDetailService();
        _unloadLogParser = unloadLogParser ?? new UnloadLogParserService();
        _unloadEnrichmentStore = unloadEnrichmentStore ?? new UnloadEnrichmentStore();
        _errorLogger = errorLogger ?? ErrorLoggerService.Default;
        _tuning = tuning ?? new TuningOptions();
        _trustedLogRoots = NormalizeTrustedLogRoots(trustedLogRoots);
    }

    public void UpdateTrustedLogRoots(IEnumerable<string>? trustedLogRoots) =>
        Volatile.Write(ref _trustedLogRoots, NormalizeTrustedLogRoots(trustedLogRoots));

    private static IReadOnlyList<string>? NormalizeTrustedLogRoots(IEnumerable<string>? trustedLogRoots) =>
        trustedLogRoots?
            .Where(static p => !string.IsNullOrWhiteSpace(p))
            .Select(static p => p.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private bool IsTrustedLogPathSafe(string? path) =>
        SecurityPathValidator.IsTrustedLogPath(path, Volatile.Read(ref _trustedLogRoots));

    private void UpsertUnloadRunsToStores(IReadOnlyList<UnloadRecordInfo> runs)
    {
        _unloadEnrichmentStore.UpsertRange(runs);
        if (_mesDetailService is not MesDetailService mds || !mds.SharesUnloadStore(_unloadEnrichmentStore))
        {
            _mesDetailService.RegisterUnloadRecords(runs);
        }
    }

    private static void ObserveFaultedTask(Task task)
    {
        if (task.IsCompleted)
        {
            _ = task.Exception;
            return;
        }

        _ = task.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    public int RealtimePollMs => _tuning.RealtimePollMs;

    public int CameraHealthPollMs => _tuning.CameraHealthPollMs;

    public IReadOnlyList<MachineIoHealthSnapshot> GetMachineIoHealthSnapshots(
        IReadOnlyList<MachineIoStreamDescriptor>? configuredStreams = null,
        int slowThresholdMs = 5000)
    {
        int effectiveSlowMs = Math.Max(1, slowThresholdMs);
        if (configuredStreams is not null)
        {
            var result = new List<MachineIoHealthSnapshot>(configuredStreams.Count);
            var seen = new HashSet<(string Machine, string StreamKind)>(StreamTelemetryKeyComparer.Instance);
            for (int i = 0; i < configuredStreams.Count; i++)
            {
                MachineIoStreamDescriptor? desc = configuredStreams[i];
                if (desc is null || string.IsNullOrWhiteSpace(desc.Machine) || string.IsNullOrWhiteSpace(desc.Path))
                    continue;

                var key = (desc.Machine.Trim(), desc.StreamKind?.Trim() ?? "OTP");
                if (!seen.Add(key))
                    continue;

                string cleanPath = desc.Path.Trim();
                if (_ioTelemetry.TryGetValue(key, out MachineIoTelemetryEntry? entry) &&
                    entry.TryCreateSnapshotForPath(cleanPath, effectiveSlowMs, out MachineIoHealthSnapshot? snap))
                {
                    result.Add(snap);
                }
                else
                {
                    if (entry is not null)
                    {
                        entry.ResetForPath(cleanPath);
                    }
                    result.Add(new MachineIoHealthSnapshot
                    {
                        Machine = key.Item1,
                        StreamKind = key.Item2,
                        Path = cleanPath,
                        IsUnc = SecurityPathValidator.IsUncLikePath(cleanPath),
                        Status = MachineIoHealthStatus.Idle
                    });
                }
            }
            return result;
        }

        var all = new List<MachineIoHealthSnapshot>(_ioTelemetry.Count);
        foreach (var kvp in _ioTelemetry)
        {
            all.Add(kvp.Value.CreateSnapshot(effectiveSlowMs));
        }
        all.Sort(static (a, b) =>
        {
            int cmp = StringComparer.OrdinalIgnoreCase.Compare(a.Machine, b.Machine);
            return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.StreamKind, b.StreamKind);
        });
        return all;
    }

    private readonly ConcurrentDictionary<(string Machine, string StreamKind), MachineIoTelemetryEntry> _ioTelemetry = new(StreamTelemetryKeyComparer.Instance);

    private sealed class StreamTelemetryKeyComparer : IEqualityComparer<(string Machine, string StreamKind)>
    {
        public static readonly StreamTelemetryKeyComparer Instance = new();

        public bool Equals((string Machine, string StreamKind) x, (string Machine, string StreamKind) y) =>
            string.Equals(x.Machine, y.Machine, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(x.StreamKind, y.StreamKind, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Machine, string StreamKind) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Machine),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.StreamKind));
    }

    private sealed class MachineIoTelemetryEntry(string machine, string streamKind, string path)
    {
        private readonly Lock _lock = new();
        private string _path = path;
        private double _lastLatencyMs;
        private double _maxLatencyMs;
        private double _totalLatencyMs;
        private long _pollCount;
        private long _timeoutCount;
        private long _unreachableCount;
        private long _errorCount;
        private DateTime? _lastSuccessLocal;
        private DateTime? _lastFailureLocal;
        private string _lastError = string.Empty;
        private bool _lastTimedOut;
        private bool _lastUnreachable;
        private bool _hasFailed;
        private bool _missingOptionalUnload;

        public void Record(
            string path,
            bool isRealtimeLatencyEligible,
            bool isFastSkip,
            bool missingOptionalUnload,
            double elapsedMs,
            bool timedOut,
            bool unreachable,
            string? errorMessage,
            DateTime localNow)
        {
            lock (_lock)
            {
                if (!string.Equals(_path, path, StringComparison.OrdinalIgnoreCase))
                {
                    ResetLocked(path);
                }

                if (missingOptionalUnload)
                {
                    _missingOptionalUnload = true;
                    _lastTimedOut = false;
                    _lastUnreachable = false;
                    _lastError = string.Empty;
                    return;
                }

                _missingOptionalUnload = false;
                if (isFastSkip)
                {
                    _lastFailureLocal = localNow;
                    _lastTimedOut = timedOut;
                    _lastUnreachable = unreachable;
                    _lastError = errorMessage ?? string.Empty;
                    _hasFailed = timedOut || unreachable || !string.IsNullOrEmpty(_lastError);
                    return;
                }

                if (timedOut)
                {
                    _timeoutCount++;
                    _lastFailureLocal = localNow;
                    _lastTimedOut = true;
                    _lastUnreachable = unreachable;
                    _lastError = errorMessage ?? string.Empty;
                    _hasFailed = true;
                }
                else if (unreachable)
                {
                    _unreachableCount++;
                    _lastFailureLocal = localNow;
                    _lastTimedOut = false;
                    _lastUnreachable = true;
                    _lastError = errorMessage ?? string.Empty;
                    _hasFailed = true;
                }
                else if (!string.IsNullOrEmpty(errorMessage))
                {
                    _errorCount++;
                    _lastFailureLocal = localNow;
                    _lastTimedOut = false;
                    _lastUnreachable = false;
                    _lastError = errorMessage;
                    _hasFailed = true;
                }
                else
                {
                    _lastSuccessLocal = localNow;
                    _lastTimedOut = false;
                    _lastUnreachable = false;
                    _lastError = string.Empty;
                    _hasFailed = false;
                }

                if (isRealtimeLatencyEligible)
                {
                    double clampedMs = Math.Max(0.0, elapsedMs);
                    _pollCount++;
                    _lastLatencyMs = clampedMs;
                    _totalLatencyMs += clampedMs;
                    if (clampedMs > _maxLatencyMs)
                    {
                        _maxLatencyMs = clampedMs;
                    }
                }
            }
        }

        public void ResetForPath(string newPath)
        {
            lock (_lock)
            {
                ResetLocked(newPath);
            }
        }

        private void ResetLocked(string newPath)
        {
            _path = newPath;
            _lastLatencyMs = 0;
            _maxLatencyMs = 0;
            _totalLatencyMs = 0;
            _pollCount = 0;
            _timeoutCount = 0;
            _unreachableCount = 0;
            _errorCount = 0;
            _lastSuccessLocal = null;
            _lastFailureLocal = null;
            _lastError = string.Empty;
            _lastTimedOut = false;
            _lastUnreachable = false;
            _hasFailed = false;
            _missingOptionalUnload = false;
        }

        public bool TryCreateSnapshotForPath(string expectedPath, int slowThresholdMs, out MachineIoHealthSnapshot snapshot)
        {
            lock (_lock)
            {
                if (!string.Equals(_path, expectedPath, StringComparison.OrdinalIgnoreCase))
                {
                    snapshot = null!;
                    return false;
                }

                snapshot = CreateSnapshotLocked(slowThresholdMs);
                return true;
            }
        }

        public MachineIoHealthSnapshot CreateSnapshot(int slowThresholdMs)
        {
            lock (_lock)
            {
                return CreateSnapshotLocked(slowThresholdMs);
            }
        }

        private MachineIoHealthSnapshot CreateSnapshotLocked(int slowThresholdMs)
        {
            MachineIoHealthStatus status;
            if (_lastTimedOut)
            {
                status = MachineIoHealthStatus.Timeout;
            }
            else if (_lastUnreachable)
            {
                status = MachineIoHealthStatus.Unreachable;
            }
            else if (_hasFailed || !string.IsNullOrEmpty(_lastError))
            {
                status = MachineIoHealthStatus.Error;
            }
            else if (_pollCount == 0 || _missingOptionalUnload)
            {
                status = MachineIoHealthStatus.Idle;
            }
            else if (_lastLatencyMs >= slowThresholdMs)
            {
                status = MachineIoHealthStatus.Slow;
            }
            else
            {
                status = MachineIoHealthStatus.Healthy;
            }

            double avg = _pollCount > 0 ? Math.Round(_totalLatencyMs / _pollCount, 1) : 0.0;
            return new MachineIoHealthSnapshot
            {
                Machine = machine,
                StreamKind = streamKind,
                Path = _path,
                IsUnc = SecurityPathValidator.IsUncLikePath(_path),
                Status = status,
                LastLatencyMs = Math.Round(_lastLatencyMs, 1),
                MaxLatencyMs = Math.Round(_maxLatencyMs, 1),
                AvgLatencyMs = avg,
                PollCount = _pollCount,
                TimeoutCount = _timeoutCount,
                UnreachableCount = _unreachableCount,
                ErrorCount = _errorCount,
                LastSuccessLocal = _lastSuccessLocal,
                LastFailureLocal = _lastFailureLocal,
                LastError = _lastError
            };
        }
    }

    private void RecordStreamIoTelemetry(
        string? machine,
        string streamKind,
        string? path,
        bool isRealtimeLatencyEligible,
        bool isFastSkip,
        bool missingOptionalUnload,
        long startedTimestamp,
        bool timedOut,
        bool unreachable,
        string? errorMessage)
    {
        if (string.IsNullOrWhiteSpace(machine) || string.IsNullOrWhiteSpace(path))
            return;

        string cleanMachine = machine.Trim();
        string cleanPath = path.Trim();
        var key = (cleanMachine, streamKind);
        MachineIoTelemetryEntry entry = _ioTelemetry.GetOrAdd(
            key,
            static (k, p) => new MachineIoTelemetryEntry(k.Machine, k.StreamKind, p),
            cleanPath);

        double elapsedMs = startedTimestamp != 0
            ? Math.Max(0.0, _timeProvider.GetElapsedTime(startedTimestamp).TotalMilliseconds)
            : 0.0;

        entry.Record(
            cleanPath,
            isRealtimeLatencyEligible,
            isFastSkip,
            missingOptionalUnload,
            elapsedMs,
            timedOut,
            unreachable,
            errorMessage,
            _timeProvider.GetLocalNow().DateTime);
    }

    public bool IsCameraHealthPolling
    {
        get
        {
            var cts = Volatile.Read(ref _cameraLoopCts);
            if (cts is null)
                return false;

            try
            {
                return !cts.IsCancellationRequested;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Marshals an action onto the WPF UI Dispatcher thread using Application.Current.Dispatcher.InvokeAsync,
    /// or executes inline when running in a headless test environment without an active WPF Application.
    /// </summary>
    public static Task InvokeOnUiThreadAsync(Action action, DispatcherPriority priority = DispatcherPriority.Background) =>
        InvokeOnDispatcherAsync(Application.Current?.Dispatcher, action, priority);

    internal static async Task InvokeOnDispatcherAsync(
        Dispatcher? dispatcher,
        Action action,
        DispatcherPriority priority = DispatcherPriority.Background)
    {
        if (dispatcher is null)
        {
            action();
            return;
        }

        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            return;

        if (dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            try
            {
                await dispatcher.InvokeAsync(action, priority).Task.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Dispatcher shutting down before queued callback ran
            }
        }
    }

    /// <summary>
    /// Performs initial/full log loading across all enabled machines in parallel on background threads.
    /// </summary>
    public Task<IReadOnlyList<MachineTailReadResult>> LoadMachinesLogsAsync(
        IEnumerable<LogTailState> states,
        int timeoutSec = 30,
        DateTime? startTime = null,
        DateTime? endTime = null,
        CancellationToken cancellationToken = default) =>
        RunTailJobAsync(
            states,
            isFullLoad: true,
            isIncrementalCatchUp: false,
            timeoutSec: timeoutSec,
            startTime: startTime,
            endTime: endTime,
            cancellationToken: cancellationToken);

    /// <summary>
    /// Performs unbounded incremental catch-up tailing (including rollover drain) from persisted checkpoints across enabled machines.
    /// </summary>
    public Task<IReadOnlyList<MachineTailReadResult>> CatchUpMachinesLogsAsync(
        IEnumerable<LogTailState> states,
        int timeoutSec = 30,
        CancellationToken cancellationToken = default) =>
        RunTailJobAsync(
            states,
            isFullLoad: false,
            isIncrementalCatchUp: true,
            timeoutSec: timeoutSec,
            startTime: null,
            endTime: null,
            cancellationToken: cancellationToken);

    private async Task<IReadOnlyList<MachineTailReadResult>> RunTailJobAsync(
        IEnumerable<LogTailState> states,
        bool isFullLoad,
        bool isIncrementalCatchUp,
        int timeoutSec,
        DateTime? startTime,
        DateTime? endTime,
        CancellationToken cancellationToken)
    {
        using var newCts = CreateLinkedCtsSafe(cancellationToken);
        var previousCts = Interlocked.Exchange(ref _tailJobCts, newCts);
        CancelCtsOnly(ref previousCts);
        var linkedToken = newCts.Token;

        try
        {
            if (_disposed || linkedToken.IsCancellationRequested)
                return [];

            var stateList = states?.Where(s => s is not null).ToList() ?? [];
            if (stateList.Count == 0)
                return [];

            var tasks = stateList.Select(st => ExecuteSingleMachineReadAsync(
                st,
                isFullLoad: isFullLoad,
                timeoutSec: timeoutSec,
                startTime: startTime,
                endTime: endTime,
                cancellationToken: linkedToken,
                isIncrementalCatchUp: isIncrementalCatchUp));
            return await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.CompareExchange(ref _tailJobCts, null, newCts);
        }
    }

    /// <summary>
    /// Performs incremental tail polling across all active machines in parallel on background threads.
    /// </summary>
    public Task<IReadOnlyList<MachineTailReadResult>> PollMachinesTailAsync(
        IEnumerable<LogTailState> states,
        int timeoutSec = 30,
        CancellationToken cancellationToken = default) =>
        PollMachinesTailAsync(states, timeoutSec, activeWorkerTasks: null, cancellationToken);

    private async Task<IReadOnlyList<MachineTailReadResult>> PollMachinesTailAsync(
        IEnumerable<LogTailState> states,
        int timeoutSec,
        ConcurrentDictionary<Task, byte>? activeWorkerTasks,
        CancellationToken cancellationToken)
    {
        var stateList = states?.Where(s => s is not null).ToList() ?? [];
        if (stateList.Count == 0)
            return [];

        using var pollCts = CreateLinkedCtsSafe(cancellationToken);
        var tasks = stateList.Select(st => ExecuteSingleMachineReadAsync(
            st,
            isFullLoad: false,
            timeoutSec,
            startTime: null,
            endTime: null,
            pollCts.Token,
            activeWorkerTasks: activeWorkerTasks));
        return await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    /// <summary>
    /// Performs initial parallel loading of UnLoad_1.log files across enabled machines on background threads,
    /// populating the shared <see cref="IUnloadEnrichmentStore"/> and <see cref="IMesDetailService"/> UnLoad cache.
    /// Never throws on missing or unreachable optional UnLoad_1.log files.
    /// </summary>
    public Task<IReadOnlyList<MachineUnloadReadResult>> LoadUnloadLogsAsync(
        IEnumerable<LogTailState> states,
        int timeoutSec = 20,
        CancellationToken cancellationToken = default) =>
        LoadUnloadLogsAsync(states, startTime: null, endTime: null, timeoutSec, cancellationToken);

    /// <summary>
    /// Performs initial parallel loading of UnLoad_1.log files across enabled machines on background threads
    /// within the optional <paramref name="startTime"/>..<paramref name="endTime"/> archive window,
    /// populating the shared <see cref="IUnloadEnrichmentStore"/> and <see cref="IMesDetailService"/> UnLoad cache.
    /// Never throws on missing or unreachable optional UnLoad_1.log files.
    /// </summary>
    public Task<IReadOnlyList<MachineUnloadReadResult>> LoadUnloadLogsAsync(
        IEnumerable<LogTailState> states,
        DateTime? startTime,
        DateTime? endTime,
        int timeoutSec = 20,
        CancellationToken cancellationToken = default) =>
        RunUnloadJobAsync(
            states,
            isFullLoad: true,
            isIncrementalCatchUp: false,
            startTime: startTime,
            endTime: endTime,
            timeoutSec: timeoutSec,
            cancellationToken: cancellationToken);

    /// <summary>
    /// Performs unbounded incremental catch-up tailing (including rollover drain and UTF-8 marker filtering)
    /// across enabled machines' UnLoad_1.log streams from persisted checkpoints.
    /// </summary>
    public Task<IReadOnlyList<MachineUnloadReadResult>> CatchUpUnloadLogsAsync(
        IEnumerable<LogTailState> states,
        int timeoutSec = 20,
        CancellationToken cancellationToken = default) =>
        RunUnloadJobAsync(
            states,
            isFullLoad: false,
            isIncrementalCatchUp: true,
            startTime: null,
            endTime: null,
            timeoutSec: timeoutSec,
            cancellationToken: cancellationToken);

    private async Task<IReadOnlyList<MachineUnloadReadResult>> RunUnloadJobAsync(
        IEnumerable<LogTailState> states,
        bool isFullLoad,
        bool isIncrementalCatchUp,
        DateTime? startTime,
        DateTime? endTime,
        int timeoutSec,
        CancellationToken cancellationToken)
    {
        using var newCts = CreateLinkedCtsSafe(cancellationToken);
        var previousCts = Interlocked.Exchange(ref _unloadJobCts, newCts);
        CancelCtsOnly(ref previousCts);
        var linkedToken = newCts.Token;
        long loadGeneration = Interlocked.Increment(ref _unloadLoadGeneration);

        try
        {
            if (_disposed || linkedToken.IsCancellationRequested)
                return [];

            var stateList = states?.Where(s => s is not null).ToList() ?? [];
            if (stateList.Count == 0)
                return [];

            var tasks = stateList.Select(st => ExecuteSingleUnloadReadAsync(
                st,
                isFullLoad: isFullLoad,
                timeoutSec: timeoutSec,
                cancellationToken: linkedToken,
                startTime: startTime,
                endTime: endTime,
                expectedLoadGeneration: loadGeneration,
                isIncrementalCatchUp: isIncrementalCatchUp));
            return await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.CompareExchange(ref _unloadJobCts, null, newCts);
        }
    }

    /// <summary>
    /// Performs incremental parallel tail polling of UnLoad_1.log files on background threads,
    /// updating <see cref="IUnloadEnrichmentStore"/> and <see cref="IMesDetailService"/> UnLoad cache.
    /// </summary>
    public Task<IReadOnlyList<MachineUnloadReadResult>> PollUnloadTailAsync(
        IEnumerable<LogTailState> states,
        int timeoutSec = 10,
        CancellationToken cancellationToken = default) =>
        PollUnloadTailAsync(states, timeoutSec, activeWorkerTasks: null, cancellationToken);

    private async Task<IReadOnlyList<MachineUnloadReadResult>> PollUnloadTailAsync(
        IEnumerable<LogTailState> states,
        int timeoutSec,
        ConcurrentDictionary<Task, byte>? activeWorkerTasks,
        CancellationToken cancellationToken)
    {
        var stateList = states?.Where(s => s is not null).ToList() ?? [];
        if (stateList.Count == 0)
            return [];

        using var pollCts = CreateLinkedCtsSafe(cancellationToken);
        var tasks = stateList.Select(st => ExecuteSingleUnloadReadAsync(
            st,
            isFullLoad: false,
            timeoutSec,
            pollCts.Token,
            activeWorkerTasks: activeWorkerTasks));
        return await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private static void TrackActiveWorkerTask(ConcurrentDictionary<Task, byte> tracker, Task task)
    {
        if (task.IsCompleted)
            return;

        if (tracker.TryAdd(task, 0))
        {
            _ = task.ContinueWith(
                static (t, state) => ((ConcurrentDictionary<Task, byte>)state!).TryRemove(t, out _),
                tracker,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private static void DisposeCtsAfterTasks(CancellationTokenSource? cts, params Task?[] tasks)
    {
        if (cts is null)
            return;

        Task? singlePending = null;
        List<Task>? multiplePending = null;

        foreach (Task? task in tasks)
        {
            if (task is not { IsCompleted: false })
            {
                if (task is { IsFaulted: true })
                {
                    _ = task.Exception;
                }
                continue;
            }

            if (singlePending is null)
            {
                singlePending = task;
            }
            else
            {
                multiplePending ??= [singlePending];
                multiplePending.Add(task);
            }
        }

        if (singlePending is null)
        {
            try
            {
                cts.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }
            return;
        }

        Task waitTarget = multiplePending is not null
            ? Task.WhenAll(multiplePending)
            : singlePending;

        _ = waitTarget.ContinueWith(
            static (t, state) =>
            {
                _ = t.Exception;
                try
                {
                    ((CancellationTokenSource)state!).Dispose();
                }
                catch (ObjectDisposedException)
                {
                }
            },
            cts,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task<bool> CheckUncHostReachableAsync(string path, CancellationToken token)
    {
        if (_cameraImageService.IsHostCircuitOpen(path))
            return false;

        return await _cameraImageService
            .TestHostReachableAsync(path, _tuning.LogHostTimeoutMs, token)
            .ConfigureAwait(false);
    }

    private bool TryMarkNetworkIoFailure(bool isUnc, string statePath, LogTailState workingState)
    {
        if (!isUnc || !workingState.LastErrorWasNetworkIo)
            return false;

        _cameraImageService.MarkHostUnreachable(statePath);
        if (string.IsNullOrEmpty(workingState.ErrorText))
        {
            workingState.ErrorText = "Cannot connect to server";
        }
        return true;
    }

    private MachineUnloadReadResult FinalizeUnloadReadResult(
        bool isUnc,
        LogTailState state,
        LogTailState workingState,
        IReadOnlyList<UnloadRecordInfo> records,
        bool missingUnloadedFile,
        bool upsertRecords)
    {
        bool networkIoFailure = TryMarkNetworkIoFailure(isUnc, state.Path, workingState);

        if (missingUnloadedFile)
        {
            workingState.ErrorText = null;
            state.CopyFrom(workingState);
            return new MachineUnloadReadResult(state, [], Unreachable: false, Snapshot: workingState.CreateSnapshot());
        }

        state.CopyFrom(workingState);
        if (upsertRecords && records.Count > 0)
        {
            UpsertUnloadRunsToStores(records);
        }

        bool unreachable = networkIoFailure || (!string.IsNullOrEmpty(workingState.ErrorText) && !workingState.Initialized);
        return new MachineUnloadReadResult(state, records, unreachable, workingState.ErrorText, Snapshot: workingState.CreateSnapshot());
    }

    private async Task<TResult> AwaitCommittedReadResultAsync<TResult>(
        Task<TResult> readTask,
        LogTailState state,
        CancellationToken cancellationToken,
        Func<string?, TResult> onCancel,
        Func<Exception, TResult> onFault)
    {
        try
        {
            return await readTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            ObserveFaultedTask(readTask);
            return onCancel(_inFlightStates.ContainsKey(state) ? null : state.ErrorText);
        }
        catch (Exception ex)
        {
            if (!_inFlightStates.ContainsKey(state))
            {
                state.ErrorText = ex.Message;
            }
            return onFault(ex);
        }
    }

    private async Task<MachineUnloadReadResult> ExecuteSingleUnloadReadAsync(
        LogTailState state,
        bool isFullLoad,
        int timeoutSec,
        CancellationToken cancellationToken,
        DateTime? startTime = null,
        DateTime? endTime = null,
        long? expectedLoadGeneration = null,
        bool isIncrementalCatchUp = false,
        ConcurrentDictionary<Task, byte>? activeWorkerTasks = null)
    {
        if (string.IsNullOrWhiteSpace(state.Path))
        {
            return new MachineUnloadReadResult(state, [], Unreachable: false, Snapshot: null);
        }

        if (!IsTrustedLogPathSafe(state.Path))
        {
            _errorLogger.LogDiagnostic($"Rejected untrusted UnLoad log path for {state.Source}: '{state.Path}'.");
            state.ErrorText = "Cannot connect to server";
            RecordStreamIoTelemetry(state.Source, "UnLoad", state.Path, isRealtimeLatencyEligible: false, isFastSkip: true, missingOptionalUnload: false, startedTimestamp: 0, timedOut: false, unreachable: true, state.ErrorText);
            return new MachineUnloadReadResult(state, [], Unreachable: true, state.ErrorText, Snapshot: state.CreateSnapshot());
        }

        bool isUnc = SecurityPathValidator.IsUncLikePath(state.Path);
        if (isUnc && _cameraImageService.IsHostCircuitOpen(state.Path))
        {
            state.ErrorText = "Cannot connect to server";
            RecordStreamIoTelemetry(state.Source, "UnLoad", state.Path, isRealtimeLatencyEligible: false, isFastSkip: true, missingOptionalUnload: false, startedTimestamp: 0, timedOut: false, unreachable: true, state.ErrorText);
            return new MachineUnloadReadResult(state, [], Unreachable: true, state.ErrorText, Snapshot: state.CreateSnapshot());
        }

        if (!_inFlightStates.TryAdd(state, 0))
        {
            const string inFlightMsg = "Previous UnLoad read still in flight";
            RecordStreamIoTelemetry(state.Source, "UnLoad", state.Path, isRealtimeLatencyEligible: false, isFastSkip: true, missingOptionalUnload: false, startedTimestamp: 0, timedOut: true, unreachable: false, inFlightMsg);
            return new MachineUnloadReadResult(
                state,
                [],
                Unreachable: false,
                ErrorMessage: inFlightMsg,
                TimedOut: true,
                Snapshot: null);
        }

        bool isRealtimeAttempt = !isFullLoad && !isIncrementalCatchUp;
        long ioStartTs = _timeProvider.GetTimestamp();

        CancellationTokenSource? timeoutCts = null;
        Task<MachineUnloadReadResult>? readTask = null;
        bool workerStarted = false;
        int completionState = 0; // 0 = pending, 1 = workerCommitted, 2 = callerAborted
        try
        {
            timeoutCts = CreateLinkedCtsSafe(cancellationToken);
            if (timeoutSec > 0)
            {
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));
            }

            var token = timeoutCts.Token;
            Action? onProgress = (isFullLoad || isIncrementalCatchUp) && timeoutSec > 0
                ? CreateSlidingTimeoutProgressCallback(timeoutCts, timeoutSec, cancellationToken)
                : null;

            workerStarted = true;
            readTask = Task.Run(async () =>
            {
                try
                {
                    token.ThrowIfCancellationRequested();

                    var workingState = state.Clone();
                    workingState.LastErrorWasNetworkIo = false;

                    if (isUnc)
                    {
                        bool reachable = await CheckUncHostReachableAsync(workingState.Path, token).ConfigureAwait(false);
                        if (!reachable)
                        {
                            workingState.ErrorText = "Cannot connect to server";
                            token.ThrowIfCancellationRequested();
                            if (Interlocked.CompareExchange(ref completionState, 1, 0) != 0)
                            {
                                return new MachineUnloadReadResult(state, [], Unreachable: false, Snapshot: null);
                            }

                            state.CopyFrom(workingState);
                            return new MachineUnloadReadResult(state, [], Unreachable: true, workingState.ErrorText, Snapshot: workingState.CreateSnapshot());
                        }
                    }

                    if (!isIncrementalCatchUp && isFullLoad && !workingState.SkipFirst)
                    {
                        var allRecords = new List<UnloadRecordInfo>();
                        _tailReader.ReadLogFamilyLinesFromStart(
                            workingState,
                            (chunkLines, sourceFile) =>
                            {
                                if (chunkLines.Count == 0 || Volatile.Read(ref completionState) != 0)
                                    return;

                                var parsed = _unloadLogParser.ParseUnloadLines(chunkLines, workingState.Source, sourceFile);
                                if (parsed.Count > 0)
                                {
                                    token.ThrowIfCancellationRequested();
                                    if (Volatile.Read(ref completionState) != 0 ||
                                        _disposed ||
                                        (expectedLoadGeneration.HasValue && Volatile.Read(ref _unloadLoadGeneration) != expectedLoadGeneration.Value))
                                        return;

                                    UpsertUnloadRunsToStores(parsed);
                                    allRecords.AddRange(parsed);
                                }
                            },
                            chunkBytes: 4L * 1024 * 1024,
                            startTime: startTime,
                            endTime: endTime,
                            utf8LineContainsFilter: UnloadLineMarkerUtf8,
                            onProgress: onProgress,
                            cancellationToken: token);

                        bool missingUnloadedFile = !workingState.LastErrorWasNetworkIo &&
                                                   !workingState.Initialized &&
                                                   workingState.LoadedFilesCount == 0 &&
                                                   !File.Exists(workingState.Path);

                        token.ThrowIfCancellationRequested();
                        if (Interlocked.CompareExchange(ref completionState, 1, 0) != 0)
                        {
                            return new MachineUnloadReadResult(state, [], Unreachable: false, Snapshot: null);
                        }

                        return FinalizeUnloadReadResult(
                            isUnc,
                            state,
                            workingState,
                            allRecords,
                            missingUnloadedFile,
                            upsertRecords: false);
                    }
                    else
                    {
                        bool skipExisting = !isIncrementalCatchUp && workingState.SkipFirst && !workingState.Initialized;
                        long maxBytes = isIncrementalCatchUp ? 0 : RealtimeCatchUpMaxBytes;
                        var lines = new List<string>();
                        var parsed = new List<UnloadRecordInfo>();
                        Action<IReadOnlyList<string>>? onBatchLines = isIncrementalCatchUp
                            ? batch =>
                            {
                                if (batch.Count == 0 || Volatile.Read(ref completionState) != 0)
                                    return;

                                var chunkParsed = _unloadLogParser.ParseUnloadLines(batch, workingState.Source, workingState.Path);
                                if (chunkParsed.Count > 0)
                                {
                                    parsed.AddRange(chunkParsed);
                                }
                            }
                            : null;

                        if (onProgress is not null || onBatchLines is not null)
                        {
                            _tailReader.ReadLogTailLines(
                                workingState,
                                lines,
                                skipExisting: skipExisting,
                                maxBytes: maxBytes,
                                enableRolloverDrain: true,
                                utf8LineContainsFilter: UnloadLineMarkerUtf8,
                                onProgress: onProgress,
                                onBatchLines: onBatchLines,
                                cancellationToken: token);
                        }
                        else
                        {
                            _tailReader.ReadLogTailLines(
                                workingState,
                                lines,
                                skipExisting: skipExisting,
                                maxBytes: maxBytes,
                                enableRolloverDrain: true,
                                utf8LineContainsFilter: UnloadLineMarkerUtf8,
                                cancellationToken: token);
                        }

                        if (lines.Count > 0)
                        {
                            var trailingParsed = _unloadLogParser.ParseUnloadLines(lines, workingState.Source, workingState.Path);
                            if (trailingParsed.Count > 0)
                            {
                                parsed.AddRange(trailingParsed);
                            }
                        }

                        bool missingUnloadedFile = !workingState.LastErrorWasNetworkIo &&
                                                   !workingState.Initialized &&
                                                   !File.Exists(workingState.Path);

                        token.ThrowIfCancellationRequested();
                        if (parsed.Count > 0 &&
                            (_disposed || (expectedLoadGeneration.HasValue && Volatile.Read(ref _unloadLoadGeneration) != expectedLoadGeneration.Value)))
                        {
                            return new MachineUnloadReadResult(state, [], Unreachable: false, workingState.ErrorText, Snapshot: null);
                        }

                        if (Interlocked.CompareExchange(ref completionState, 1, 0) != 0)
                        {
                            return new MachineUnloadReadResult(state, [], Unreachable: false, Snapshot: null);
                        }

                        return FinalizeUnloadReadResult(
                            isUnc,
                            state,
                            workingState,
                            parsed,
                            missingUnloadedFile,
                            upsertRecords: true);
                    }
                }
                finally
                {
                    _inFlightStates.TryRemove(state, out _);
                }
            }, CancellationToken.None);

            if (activeWorkerTasks is not null)
            {
                TrackActiveWorkerTask(activeWorkerTasks, readTask);
            }

            var unloadResult = await readTask.WaitAsync(token).ConfigureAwait(false);
            if (!cancellationToken.IsCancellationRequested)
            {
                bool missingOpt = isRealtimeAttempt &&
                                  !unloadResult.Unreachable &&
                                  !unloadResult.TimedOut &&
                                  string.IsNullOrEmpty(unloadResult.ErrorMessage) &&
                                  !(unloadResult.Snapshot?.Initialized ?? false);
                RecordStreamIoTelemetry(
                    state.Source,
                    "UnLoad",
                    state.Path,
                    isRealtimeAttempt,
                    isFastSkip: false,
                    missingOptionalUnload: missingOpt,
                    ioStartTs,
                    unloadResult.TimedOut,
                    unloadResult.Unreachable,
                    unloadResult.ErrorMessage);
            }
            return unloadResult;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeoutSec > 0)
        {
            bool callerWonAbort = Interlocked.CompareExchange(ref completionState, 2, 0) == 0;
            if (!callerWonAbort && Volatile.Read(ref completionState) == 1 && readTask is not null)
            {
                var committedUnload = await AwaitCommittedReadResultAsync(
                    readTask,
                    state,
                    cancellationToken,
                    onCancel: err => new MachineUnloadReadResult(state, [], Unreachable: false, err, Snapshot: null),
                    onFault: ex =>
                    {
                        _errorLogger.LogDiagnostic($"UnLoad read error for {state.Source} ({state.Path}): {ex.Message}");
                        return new MachineUnloadReadResult(state, [], Unreachable: true, ex.Message, Snapshot: null);
                    }).ConfigureAwait(false);
                if (!cancellationToken.IsCancellationRequested)
                {
                    RecordStreamIoTelemetry(state.Source, "UnLoad", state.Path, isRealtimeAttempt, isFastSkip: false, missingOptionalUnload: false, ioStartTs, committedUnload.TimedOut, committedUnload.Unreachable, committedUnload.ErrorMessage);
                }
                return committedUnload;
            }

            if (readTask is not null)
            {
                ObserveFaultedTask(readTask);
            }
            if (isUnc)
            {
                _cameraImageService.MarkHostUnreachable(state.Path);
            }

            string msg = $"UnLoad read timed out ({timeoutSec}s)";
            if (callerWonAbort && !_inFlightStates.ContainsKey(state))
            {
                state.ErrorText = msg;
            }
            _errorLogger.LogDiagnostic($"UnLoad tail read timed out for {state.Source} ({state.Path}) after {timeoutSec}s.");
            RecordStreamIoTelemetry(state.Source, "UnLoad", state.Path, isRealtimeAttempt, isFastSkip: false, missingOptionalUnload: false, ioStartTs, timedOut: true, unreachable: isUnc, msg);
            return new MachineUnloadReadResult(state, [], Unreachable: isUnc, ErrorMessage: msg, TimedOut: true, Snapshot: null);
        }
        catch (OperationCanceledException)
        {
            Interlocked.CompareExchange(ref completionState, 2, 0);
            if (readTask is not null)
            {
                ObserveFaultedTask(readTask);
            }
            return new MachineUnloadReadResult(state, [], Unreachable: false, _inFlightStates.ContainsKey(state) ? null : state.ErrorText, Snapshot: null);
        }
        catch (Exception ex)
        {
            Interlocked.CompareExchange(ref completionState, 2, 0);
            if (!workerStarted)
            {
                _inFlightStates.TryRemove(state, out _);
            }
            if (isUnc && LogTailReaderService.IsSmbNetworkIoError(ex))
            {
                _cameraImageService.MarkHostUnreachable(state.Path);
            }
            if (!_inFlightStates.ContainsKey(state))
            {
                state.ErrorText = ex.Message;
            }
            _errorLogger.LogDiagnostic($"UnLoad read error for {state.Source} ({state.Path}): {ex.Message}");
            RecordStreamIoTelemetry(state.Source, "UnLoad", state.Path, isRealtimeAttempt, isFastSkip: false, missingOptionalUnload: false, ioStartTs, timedOut: false, unreachable: true, ex.Message);
            return new MachineUnloadReadResult(state, [], Unreachable: true, ex.Message, Snapshot: null);
        }
        finally
        {
            DisposeCtsAfterTasks(timeoutCts, readTask);
        }
    }

    private static Action CreateSlidingTimeoutProgressCallback(
        CancellationTokenSource timeoutCts,
        int timeoutSec,
        CancellationToken cancellationToken) =>
        () =>
        {
            try
            {
                if (!cancellationToken.IsCancellationRequested)
                {
                    timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));
                }
            }
            catch (ObjectDisposedException)
            {
            }
        };

    private async Task<MachineTailReadResult> ExecuteSingleMachineReadAsync(
        LogTailState state,
        bool isFullLoad,
        int timeoutSec,
        DateTime? startTime,
        DateTime? endTime,
        CancellationToken cancellationToken,
        bool isIncrementalCatchUp = false,
        ConcurrentDictionary<Task, byte>? activeWorkerTasks = null)
    {
        if (string.IsNullOrWhiteSpace(state.Path))
        {
            return new MachineTailReadResult(state, [], 0, Unreachable: false, Snapshot: null);
        }

        if (!IsTrustedLogPathSafe(state.Path))
        {
            _errorLogger.LogDiagnostic($"Rejected untrusted OTP log path for {state.Source}: '{state.Path}'.");
            state.ErrorText = "Cannot connect to server";
            RecordStreamIoTelemetry(state.Source, "OTP", state.Path, isRealtimeLatencyEligible: false, isFastSkip: true, missingOptionalUnload: false, startedTimestamp: 0, timedOut: false, unreachable: true, state.ErrorText);
            return new MachineTailReadResult(state, [], 0, Unreachable: true, state.ErrorText, Snapshot: state.CreateSnapshot());
        }

        bool isUnc = SecurityPathValidator.IsUncLikePath(state.Path);
        if (isUnc && _cameraImageService.IsHostCircuitOpen(state.Path))
        {
            state.ErrorText = "Cannot connect to server";
            RecordStreamIoTelemetry(state.Source, "OTP", state.Path, isRealtimeLatencyEligible: false, isFastSkip: true, missingOptionalUnload: false, startedTimestamp: 0, timedOut: false, unreachable: true, state.ErrorText);
            return new MachineTailReadResult(state, [], 0, Unreachable: true, state.ErrorText, Snapshot: state.CreateSnapshot());
        }

        if (!_inFlightStates.TryAdd(state, 0))
        {
            const string inFlightMsg = "Read timed out (previous read still in flight)";
            RecordStreamIoTelemetry(state.Source, "OTP", state.Path, isRealtimeLatencyEligible: false, isFastSkip: true, missingOptionalUnload: false, startedTimestamp: 0, timedOut: true, unreachable: false, inFlightMsg);
            return new MachineTailReadResult(
                state,
                [],
                0,
                Unreachable: false,
                ErrorMessage: inFlightMsg,
                TimedOut: true,
                Snapshot: null);
        }

        bool isRealtimeAttempt = !isFullLoad && !isIncrementalCatchUp;
        long ioStartTs = _timeProvider.GetTimestamp();

        CancellationTokenSource? timeoutCts = null;
        Task<MachineTailReadResult>? readTask = null;
        bool workerStarted = false;
        int completionState = 0; // 0 = pending, 1 = workerCommitted, 2 = callerAborted
        try
        {
            timeoutCts = CreateLinkedCtsSafe(cancellationToken);
            if (timeoutSec > 0)
            {
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));
            }

            var token = timeoutCts.Token;
            Action? onProgress = (isFullLoad || isIncrementalCatchUp) && timeoutSec > 0
                ? CreateSlidingTimeoutProgressCallback(timeoutCts, timeoutSec, cancellationToken)
                : null;

            workerStarted = true;
            readTask = Task.Run(async () =>
            {
                try
                {
                    token.ThrowIfCancellationRequested();

                    var workingState = state.Clone();
                    workingState.LastErrorWasNetworkIo = false;

                    bool reachable = !isUnc || await CheckUncHostReachableAsync(workingState.Path, token).ConfigureAwait(false);

                    if (!reachable)
                    {
                        workingState.ErrorText = "Cannot connect to server";
                        token.ThrowIfCancellationRequested();
                        if (Interlocked.CompareExchange(ref completionState, 1, 0) != 0)
                        {
                            return new MachineTailReadResult(state, [], 0, Unreachable: false, Snapshot: null);
                        }

                        state.CopyFrom(workingState);
                        return new MachineTailReadResult(state, [], 0, Unreachable: true, workingState.ErrorText, Snapshot: workingState.CreateSnapshot());
                    }

                    var units = new List<UnitRecord>();
                    int droppedBefore = workingState.DroppedBlocks;

                    if (!isIncrementalCatchUp && (isFullLoad || !workingState.Initialized) && !workingState.SkipFirst)
                    {
                        _tailReader.ReadLogUnitsFromFile(
                            workingState,
                            units,
                            cancellationToken: token,
                            startTime: startTime,
                            endTime: endTime,
                            onProgress: onProgress);
                    }
                    else
                    {
                        bool skipExisting = !isIncrementalCatchUp && workingState.SkipFirst && !workingState.Initialized;
                        long maxBytes = isIncrementalCatchUp ? 0 : RealtimeCatchUpMaxBytes;
                        if (onProgress is not null)
                        {
                            _tailReader.ReadLogTailUnits(workingState, units, skipExisting: skipExisting, maxBytes: maxBytes, onProgress: onProgress, cancellationToken: token);
                        }
                        else
                        {
                            _tailReader.ReadLogTailUnits(workingState, units, skipExisting: skipExisting, maxBytes: maxBytes, cancellationToken: token);
                        }
                    }

                    token.ThrowIfCancellationRequested();
                    if (Interlocked.CompareExchange(ref completionState, 1, 0) != 0)
                    {
                        return new MachineTailReadResult(state, [], 0, Unreachable: false, Snapshot: null);
                    }

                    bool networkIoFailure = TryMarkNetworkIoFailure(isUnc, state.Path, workingState);

                    state.CopyFrom(workingState);
                    int droppedNew = workingState.DroppedBlocks - droppedBefore;
                    bool unreachable = networkIoFailure || (!string.IsNullOrEmpty(workingState.ErrorText) && !workingState.Initialized);
                    return new MachineTailReadResult(state, units, droppedNew, unreachable, workingState.ErrorText, Snapshot: workingState.CreateSnapshot());
                }
                finally
                {
                    _inFlightStates.TryRemove(state, out _);
                }
            }, CancellationToken.None);

            if (activeWorkerTasks is not null)
            {
                TrackActiveWorkerTask(activeWorkerTasks, readTask);
            }

            var otpResult = await readTask.WaitAsync(token).ConfigureAwait(false);
            if (!cancellationToken.IsCancellationRequested)
            {
                RecordStreamIoTelemetry(
                    state.Source,
                    "OTP",
                    state.Path,
                    isRealtimeAttempt,
                    isFastSkip: false,
                    missingOptionalUnload: false,
                    ioStartTs,
                    otpResult.TimedOut,
                    otpResult.Unreachable,
                    otpResult.ErrorMessage);
            }
            return otpResult;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeoutSec > 0)
        {
            bool callerWonAbort = Interlocked.CompareExchange(ref completionState, 2, 0) == 0;
            if (!callerWonAbort && Volatile.Read(ref completionState) == 1 && readTask is not null)
            {
                var committedOtp = await AwaitCommittedReadResultAsync(
                    readTask,
                    state,
                    cancellationToken,
                    onCancel: err => new MachineTailReadResult(state, [], 0, Unreachable: false, err, Snapshot: null),
                    onFault: ex =>
                    {
                        _errorLogger.LogException(ex, $"TailRead error for {state.Source} ({state.Path})");
                        return new MachineTailReadResult(state, [], 0, Unreachable: true, ex.Message, Snapshot: null);
                    }).ConfigureAwait(false);
                if (!cancellationToken.IsCancellationRequested)
                {
                    RecordStreamIoTelemetry(state.Source, "OTP", state.Path, isRealtimeAttempt, isFastSkip: false, missingOptionalUnload: false, ioStartTs, committedOtp.TimedOut, committedOtp.Unreachable, committedOtp.ErrorMessage);
                }
                return committedOtp;
            }

            if (readTask is not null)
            {
                ObserveFaultedTask(readTask);
            }
            if (isUnc)
            {
                _cameraImageService.MarkHostUnreachable(state.Path);
            }

            string msg = isFullLoad
                ? $"Read timed out after {timeoutSec}s without progress"
                : $"Operation timed out ({timeoutSec}s)";
            if (callerWonAbort && !_inFlightStates.ContainsKey(state))
            {
                state.ErrorText = msg;
            }
            _errorLogger.LogDiagnostic($"Tail read timed out for {state.Source} ({state.Path}) after {timeoutSec}s.");
            RecordStreamIoTelemetry(state.Source, "OTP", state.Path, isRealtimeAttempt, isFastSkip: false, missingOptionalUnload: false, ioStartTs, timedOut: true, unreachable: false, msg);
            return new MachineTailReadResult(state, [], 0, Unreachable: false, ErrorMessage: msg, TimedOut: true, Snapshot: null);
        }
        catch (OperationCanceledException)
        {
            Interlocked.CompareExchange(ref completionState, 2, 0);
            if (readTask is not null)
            {
                ObserveFaultedTask(readTask);
            }
            return new MachineTailReadResult(state, [], 0, Unreachable: false, _inFlightStates.ContainsKey(state) ? null : state.ErrorText, Snapshot: null);
        }
        catch (Exception ex)
        {
            Interlocked.CompareExchange(ref completionState, 2, 0);
            if (!workerStarted)
            {
                _inFlightStates.TryRemove(state, out _);
            }
            if (isUnc && LogTailReaderService.IsSmbNetworkIoError(ex))
            {
                _cameraImageService.MarkHostUnreachable(state.Path);
            }
            if (!_inFlightStates.ContainsKey(state))
            {
                state.ErrorText = ex.Message;
            }
            _errorLogger.LogException(ex, $"TailRead error for {state.Source} ({state.Path})");
            RecordStreamIoTelemetry(state.Source, "OTP", state.Path, isRealtimeAttempt, isFastSkip: false, missingOptionalUnload: false, ioStartTs, timedOut: false, unreachable: true, ex.Message);
            return new MachineTailReadResult(state, [], 0, Unreachable: true, ex.Message, Snapshot: null);
        }
        finally
        {
            DisposeCtsAfterTasks(timeoutCts, readTask);
        }
    }
}
