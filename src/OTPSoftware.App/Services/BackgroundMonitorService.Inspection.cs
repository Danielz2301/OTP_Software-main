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

internal readonly record struct SpcMachineCandidateGroup(string Machine, IReadOnlyList<string> Candidates);

public sealed partial class BackgroundMonitorService
{
    private readonly Lock _cameraLifecycleLock = new();
    private long _cameraSessionId;

    /// <summary>
    /// Starts a PeriodicTimer loop (default 15000ms) that probes camera SMB endpoints in the background
    /// and marshals health statuses onto the UI thread via Application.Current.Dispatcher.InvokeAsync.
    /// </summary>
    public void StartCameraHealthPolling(
        Func<IReadOnlyList<CameraEndpointDescriptor>> endpointsProvider,
        Action<IReadOnlyList<CameraHealthStatus>> onHealthUpdated)
    {
        ArgumentNullException.ThrowIfNull(endpointsProvider);
        ArgumentNullException.ThrowIfNull(onHealthUpdated);

        lock (_cameraLifecycleLock)
        {
            if (_disposed) return;

            StopCameraHealthPollingLocked();

            long sessionId = Interlocked.Increment(ref _cameraSessionId);
            var cts = new CancellationTokenSource();
            var ct = cts.Token;
            int intervalMs = Math.Max(1000, _tuning.CameraHealthPollMs);
            var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(intervalMs));
            _cameraLoopCts = cts;
            _cameraTimer = timer;

            _cameraLoopTask = RunCameraHealthLoopAsync(sessionId, cts, timer, endpointsProvider, onHealthUpdated, ct);
        }
    }

    private Task RunCameraHealthLoopAsync(
        long sessionId,
        CancellationTokenSource cts,
        PeriodicTimer timer,
        Func<IReadOnlyList<CameraEndpointDescriptor>> endpointsProvider,
        Action<IReadOnlyList<CameraHealthStatus>> onHealthUpdated,
        CancellationToken ct)
    {
        return Task.Run(async () =>
        {
            try
            {
                while (!ct.IsCancellationRequested &&
                       Volatile.Read(ref _cameraSessionId) == sessionId &&
                       await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                {
                    if (ct.IsCancellationRequested || Volatile.Read(ref _cameraSessionId) != sessionId)
                        break;

                    try
                    {
                        IReadOnlyList<CameraEndpointDescriptor> endpoints = [];
                        await InvokeOnUiThreadAsync(() =>
                        {
                            if (!ct.IsCancellationRequested && Volatile.Read(ref _cameraSessionId) == sessionId)
                            {
                                endpoints = endpointsProvider();
                            }
                        }).ConfigureAwait(false);
                        if (ct.IsCancellationRequested || Volatile.Read(ref _cameraSessionId) != sessionId)
                            break;
                        if (endpoints.Count == 0) continue;

                        var statuses = await CheckCameraHealthAsync(endpoints, _tuning.CameraHealthTimeoutMs, ct).ConfigureAwait(false);
                        if (ct.IsCancellationRequested || Volatile.Read(ref _cameraSessionId) != sessionId)
                            break;

                        await InvokeOnUiThreadAsync(() => onHealthUpdated(statuses)).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        _errorLogger.LogException(ex, "Periodic camera health probe failed");
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Clean shutdown
            }
            catch (Exception ex)
            {
                _errorLogger.LogException(ex, "CameraHealth PeriodicTimer loop faulted");
            }
            finally
            {
                lock (_cameraLifecycleLock)
                {
                    Interlocked.CompareExchange(ref _cameraTimer, null, timer);
                    Interlocked.CompareExchange(ref _cameraLoopCts, null, cts);
                }

                try { timer.Dispose(); } catch { }
                try { cts.Dispose(); } catch { }
            }
        });
    }

    public void StopCameraHealthPolling()
    {
        lock (_cameraLifecycleLock)
        {
            try
            {
                StopCameraHealthPollingLocked();
            }
            catch (Exception ex)
            {
                _errorLogger.LogException(ex, "StopCameraHealthPolling");
            }
        }
    }

    private void StopCameraHealthPollingLocked()
    {
        Interlocked.Increment(ref _cameraSessionId);
        CancelCtsOnly(ref _cameraLoopCts);
        Interlocked.Exchange(ref _cameraTimer, null);
        _cameraLoopTask = null;
    }

    public Task<IReadOnlyList<CameraHealthStatus>> CheckCameraHealthAsync(
        IReadOnlyList<CameraEndpointDescriptor> endpoints,
        int timeoutMs = 0,
        CancellationToken cancellationToken = default) =>
        CheckCameraHealthAsync(endpoints, timeoutMs, bypassCircuitBreaker: false, cancellationToken);

    /// <summary>
    /// Checks camera SMB endpoint reachability asynchronously without blocking the UI thread.
    /// </summary>
    public async Task<IReadOnlyList<CameraHealthStatus>> CheckCameraHealthAsync(
        IReadOnlyList<CameraEndpointDescriptor> endpoints,
        int timeoutMs,
        bool bypassCircuitBreaker,
        CancellationToken cancellationToken = default)
    {
        if (endpoints is null || endpoints.Count == 0)
            return [];

        int effectiveTimeout = timeoutMs > 0 ? timeoutMs : _tuning.CameraHealthTimeoutMs;
        try
        {
            return await _cameraImageService
                .CheckCameraEndpointsHealthAsync(endpoints, effectiveTimeout, bypassCircuitBreaker, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return [];
        }
        catch (Exception ex)
        {
            _errorLogger.LogException(ex, "CheckCameraHealthAsync");
            return [];
        }
    }

    internal async Task<FileSystemWatcher> TryCreateWatcherBoundedAsync(
        string dir,
        string filter,
        CancellationToken sessionCt,
        Action<FileSystemWatcher> attachEvents)
    {
        ArgumentNullException.ThrowIfNull(attachEvents);

        int timeoutMs = WatcherCreateTimeoutMs > 0
            ? WatcherCreateTimeoutMs
            : Math.Max(_tuning.LogHostTimeoutMs * 2, 2500);

        int timedOutOrCanceled = 0;
        Task<FileSystemWatcher>? createTask = null;
        try
        {
            createTask = WatcherFactoryOverrideForTest is not null
                ? WatcherFactoryOverrideForTest(dir, filter, sessionCt, attachEvents)
                : Task.Run(() =>
                {
                    FileSystemWatcher watcher = WatcherFactory is not null
                        ? WatcherFactory(dir, filter)
                        : new FileSystemWatcher(dir, filter)
                        {
                            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName | NotifyFilters.CreationTime,
                            IncludeSubdirectories = false,
                            InternalBufferSize = 65536
                        };

                    try
                    {
                        attachEvents(watcher);
                        bool shouldEnable;
                        lock (_watcherLock)
                        {
                            shouldEnable = Volatile.Read(ref timedOutOrCanceled) == 0 &&
                                           !sessionCt.IsCancellationRequested &&
                                           !_failedPendingWatchers.Contains(watcher);
                        }

                        if (shouldEnable)
                        {
                            try
                            {
                                if (!watcher.EnableRaisingEvents)
                                {
                                    watcher.EnableRaisingEvents = true;
                                }
                            }
                            catch (ObjectDisposedException)
                            {
                            }
                        }
                        else
                        {
                            lock (_watcherLock)
                            {
                                _pendingWatchers.Remove(watcher);
                                _failedPendingWatchers.Remove(watcher);
                            }
                            DisposeWatcherInstance(watcher);
                        }

                        return watcher;
                    }
                    catch
                    {
                        lock (_watcherLock)
                        {
                            _pendingWatchers.Remove(watcher);
                            _failedPendingWatchers.Remove(watcher);
                        }
                        DisposeWatcherInstance(watcher);
                        throw;
                    }
                }, CancellationToken.None);

            return await createTask.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs), sessionCt).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Volatile.Write(ref timedOutOrCanceled, 1);
            if (createTask is not null)
            {
                _ = createTask.ContinueWith(
                    t =>
                    {
                        if (t.IsCompletedSuccessfully)
                        {
                            FileSystemWatcher lateWatcher = t.Result;
                            lock (_watcherLock)
                            {
                                _pendingWatchers.Remove(lateWatcher);
                                _failedPendingWatchers.Remove(lateWatcher);
                            }
                            DisposeWatcherInstance(lateWatcher);
                        }
                        else
                        {
                            _ = t.Exception;
                        }
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }

            if (SecurityPathValidator.IsUncLikePath(dir) &&
                !sessionCt.IsCancellationRequested &&
                (ex is TimeoutException || LogTailReaderService.IsSmbNetworkIoError(ex)))
            {
                _cameraImageService.MarkHostUnreachable(dir);
            }

            throw;
        }
    }

    /// <summary>
    /// Searches configured camera SMB roots for a panel's inspection image folder with a timeout (default 30s),
    /// prioritizing an optional <paramref name="cameraLogPath"/> from UnLoad_1.log and falling back to date folders.
    /// </summary>
    public async Task<IReadOnlyList<PanelImageSearchResult>> FindPanelImagesAsync(
        IReadOnlyList<PanelImageSearchTarget> targets,
        string panelName,
        DateTime? timestamp,
        int timeoutSec = 0,
        CancellationToken cancellationToken = default,
        string? cameraLogPath = null)
    {
        if (targets is null || targets.Count == 0)
            return [];

        IReadOnlyList<string>? trustedRoots = Volatile.Read(ref _trustedLogRoots);

        int effectiveTimeoutSec = timeoutSec > 0 ? timeoutSec : _tuning.ImageSearchTimeoutSec;
        var cts = CreateLinkedCtsSafe(cancellationToken);
        if (effectiveTimeoutSec > 0)
        {
            cts.CancelAfter(TimeSpan.FromSeconds(effectiveTimeoutSec));
        }
        var token = cts.Token;
        var backgroundTasks = new ConcurrentBag<Task>();

        try
        {
            var tasks = targets.Select(async tgt =>
            {
                string root = tgt.Path;
                try
                {
                    token.ThrowIfCancellationRequested();

                    if (!SecurityPathValidator.IsTrustedFactoryPath(root, trustedRoots))
                    {
                        _errorLogger.LogDiagnostic($"Rejected untrusted camera image root for side '{tgt.Side}': '{root}'.");
                        return new PanelImageSearchResult(tgt.Side, root, Offline: false, DirectoryPath: null, IsFallback: false, Error: $"Blocked untrusted path: {root}");
                    }

                    bool reachable = await _cameraImageService
                        .TestHostReachableAsync(root, _tuning.ImageHostTimeoutMs, token)
                        .ConfigureAwait(false);

                    if (!reachable)
                    {
                        return new PanelImageSearchResult(tgt.Side, root, Offline: true, DirectoryPath: null, IsFallback: false);
                    }

                    string? found = await FindPanelImageFolderWithTimeoutAsync(
                        root,
                        panelName,
                        tgt.Code,
                        timestamp,
                        cameraLogPath,
                        trustedRoots,
                        backgroundTasks,
                        token).ConfigureAwait(false);

                    if (!string.IsNullOrWhiteSpace(found))
                    {
                        return new PanelImageSearchResult(tgt.Side, root, Offline: false, DirectoryPath: found, IsFallback: false);
                    }

                    string? fallbackDir = null;
                    if (timestamp.HasValue && timestamp.Value != DateTime.MinValue)
                    {
                        var ts = timestamp.Value;
                        string[] candidates =
                        [
                            Path.Combine(root, ts.ToString("yyyyMM", CultureInfo.InvariantCulture), ts.ToString("dd", CultureInfo.InvariantCulture)),
                            Path.Combine(root, ts.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
                            Path.Combine(root, ts.ToString("yyyyMM", CultureInfo.InvariantCulture)),
                            Path.Combine(root, ts.ToString("yyyy-MM", CultureInfo.InvariantCulture))
                        ];

                        Task<string?> probeFallbackTask = Task.Run(() =>
                        {
                            foreach (var cand in candidates)
                            {
                                token.ThrowIfCancellationRequested();
                                if (SecurityPathValidator.IsTrustedFactoryPath(cand, trustedRoots) &&
                                    SecurityPathValidator.IsPathWithinOrEqualRoot(root, cand) &&
                                    Directory.Exists(cand))
                                {
                                    return cand;
                                }
                            }

                            return null;
                        }, token);

                        try
                        {
                            fallbackDir = await probeFallbackTask.WaitAsync(token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                        {
                            backgroundTasks.Add(probeFallbackTask);
                            ObserveFaultedTask(probeFallbackTask);
                            if (SecurityPathValidator.IsUncLikePath(root))
                            {
                                _cameraImageService.MarkHostUnreachable(root);
                            }
                            throw;
                        }
                        catch (OperationCanceledException)
                        {
                            backgroundTasks.Add(probeFallbackTask);
                            ObserveFaultedTask(probeFallbackTask);
                            throw;
                        }
                    }

                    return new PanelImageSearchResult(
                        tgt.Side,
                        root,
                        Offline: false,
                        DirectoryPath: fallbackDir,
                        IsFallback: fallbackDir is not null);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    if (SecurityPathValidator.IsUncLikePath(root))
                    {
                        _cameraImageService.MarkHostUnreachable(root);
                    }
                    string timeoutMsg = $"Operation timed out ({effectiveTimeoutSec}s)";
                    _errorLogger.LogDiagnostic($"Image search timed out for panel '{panelName}' side '{tgt.Side}' after {effectiveTimeoutSec}s.");
                    return new PanelImageSearchResult(tgt.Side, root, Offline: false, DirectoryPath: null, IsFallback: false, Error: timeoutMsg);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _errorLogger.LogException(ex, $"FindPanelImagesAsync[{tgt.Side}:{root}]");
                    return new PanelImageSearchResult(tgt.Side, root, Offline: false, DirectoryPath: null, IsFallback: false, Error: ex.Message);
                }
            });

            return await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        finally
        {
            DisposeCtsAfterTasks(cts, [.. backgroundTasks]);
        }
    }

    private async Task<string?> FindPanelImageFolderWithTimeoutAsync(
        string root,
        string panelName,
        string sideCode,
        DateTime? timestamp,
        string? cameraLogPath,
        IReadOnlyList<string>? allowedRoots,
        ConcurrentBag<Task> backgroundTasks,
        CancellationToken timeoutToken)
    {
        Task<string?> findTask = _cameraImageService.FindPanelImageFolderAsync(
            root,
            panelName,
            sideCode,
            timestamp,
            preferredFolderPath: cameraLogPath,
            allowedRoots: allowedRoots,
            skipHostCheck: true,
            cancellationToken: timeoutToken);

        try
        {
            return await findTask.WaitAsync(timeoutToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            backgroundTasks.Add(findTask);
            ObserveFaultedTask(findTask);
            throw;
        }
    }

    /// <summary>
    /// Searches merged Tier-1 RAM and Tier-2 SQLite UnLoad_1.log MES payloads first, then falls back to candidate
    /// MES_1.log paths in the background with reachability checks and timeout.
    /// </summary>
    public async Task<MesDetailSearchResult> FindMesDetailsAsync(
        IEnumerable<string> candidatePaths,
        string panelName,
        int timeoutSec = 0,
        CancellationToken cancellationToken = default,
        string? machine = null)
    {
        int effectiveTimeoutSec = timeoutSec > 0 ? timeoutSec : _tuning.ImageSearchTimeoutSec;
        var cts = CreateLinkedCtsSafe(cancellationToken);
        if (effectiveTimeoutSec > 0)
        {
            cts.CancelAfter(TimeSpan.FromSeconds(effectiveTimeoutSec));
        }
        var token = cts.Token;

        var flatCandidates = new List<string>();
        if (candidatePaths is not null)
        {
            foreach (var cand in candidatePaths)
            {
                if (string.IsNullOrWhiteSpace(cand)) continue;
                var parts = JoinedPathSplitRegex().Split(cand);
                foreach (var p in parts)
                {
                    string trimmed = p.Trim();
                    if (!string.IsNullOrWhiteSpace(trimmed) &&
                        !flatCandidates.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                    {
                        flatCandidates.Add(trimmed);
                    }
                }
            }
        }

        string? activeUncPath = null;
        Task<MesDetailSearchResult>? searchTask = null;
        try
        {
            // Fast path: merge Tier-1 RAM + Tier-2 SQLite UnLoad_1.log MES details first even when MES_1.log is unconfigured or offline
            if (!string.IsNullOrWhiteSpace(panelName))
            {
                IReadOnlyList<MesPanelDetailRecord> unloadOrHistory = _mesDetailService is MesDetailService concreteMes
                    ? await concreteMes.FindCachedOrHistoryMesDetailsAsync(panelName, machine, token).ConfigureAwait(false)
                    : _mesDetailService.GetCachedUnloadMesDetails(panelName, machine);

                if (_mesDetailService is MesDetailService concrete && !concrete.SharesUnloadStore(_unloadEnrichmentStore))
                {
                    var storeRuns = _unloadEnrichmentStore.GetRuns(
                        string.IsNullOrWhiteSpace(machine) ? null : machine.Trim(),
                        panelName.Trim());
                    if (storeRuns.Count > 0)
                    {
                        var storeDetails = concrete.ConvertPublicUnloadRunsToDetails(storeRuns);
                        unloadOrHistory = MesDetailService.MergePanelDetailRecords(storeDetails, unloadOrHistory);
                    }
                }

                if (unloadOrHistory.Count > 0)
                {
                    string cachedSource = !string.IsNullOrWhiteSpace(unloadOrHistory[0].SourceFile)
                        ? unloadOrHistory[0].SourceFile
                        : "UnLoad_1.log";
                    return new MesDetailSearchResult(
                        cachedSource,
                        FoundFile: true,
                        Unreachable: false,
                        Details: unloadOrHistory);
                }
            }

            searchTask = Task.Run(async () =>
            {
                string resolvedPath = string.Empty;
                bool unreachable = false;

                foreach (var c in flatCandidates)
                {
                    token.ThrowIfCancellationRequested();
                    if (string.IsNullOrWhiteSpace(c)) continue;

                    if (!IsTrustedLogPathSafe(c))
                    {
                        _errorLogger.LogDiagnostic($"Rejected untrusted MES log path for panel '{panelName}': '{c}'.");
                        unreachable = true;
                        continue;
                    }

                    bool isUnc = SecurityPathValidator.IsUncLikePath(c);
                    Volatile.Write(ref activeUncPath, isUnc ? c : null);

                    if (isUnc)
                    {
                        bool reachable = await _cameraImageService
                            .TestHostReachableAsync(c, _tuning.LogHostTimeoutMs, token)
                            .ConfigureAwait(false);
                        if (!reachable)
                        {
                            unreachable = true;
                            continue;
                        }
                    }

                    if (File.Exists(c))
                    {
                        resolvedPath = c;
                        unreachable = false;
                        break;
                    }

                    var resolvedFamily = LogFileFamilyHelper.ResolveLogFileFamily(
                        c,
                        maxRotatedFiles: 5,
                        includeFirstTimestamps: false,
                        cancellationToken: token);
                    if (resolvedFamily is { NewestToOldest.Count: > 0 })
                    {
                        resolvedPath = c;
                        unreachable = false;
                        break;
                    }
                }

                if (string.IsNullOrWhiteSpace(resolvedPath))
                {
                    return new MesDetailSearchResult(
                        string.Join("\n", flatCandidates),
                        FoundFile: false,
                        Unreachable: unreachable,
                        Details: []);
                }

                Volatile.Write(ref activeUncPath, SecurityPathValidator.IsUncLikePath(resolvedPath) ? resolvedPath : null);
                var details = await _mesDetailService.FindMesPanelDetailsAsync(
                    resolvedPath,
                    panelName,
                    machine: machine,
                    cancellationToken: token).ConfigureAwait(false);
                Volatile.Write(ref activeUncPath, null);
                string actualPath = details.Count > 0 && !string.IsNullOrWhiteSpace(details[0].SourceFile)
                    ? details[0].SourceFile
                    : resolvedPath;

                return new MesDetailSearchResult(
                    actualPath,
                    FoundFile: true,
                    Unreachable: false,
                    Details: details);
            }, token);

            return await searchTask.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (searchTask is not null) ObserveFaultedTask(searchTask);
            if (Volatile.Read(ref activeUncPath) is { } unc)
            {
                _cameraImageService.MarkHostUnreachable(unc);
            }
            string msg = $"Operation timed out ({effectiveTimeoutSec}s)";
            _errorLogger.LogDiagnostic($"MES search timed out for panel '{panelName}' after {effectiveTimeoutSec}s.");
            return new MesDetailSearchResult(
                string.Join("\n", flatCandidates),
                FoundFile: false,
                Unreachable: true,
                Details: [],
                Error: msg);
        }
        catch (OperationCanceledException)
        {
            if (searchTask is not null) ObserveFaultedTask(searchTask);
            throw;
        }
        catch (Exception ex)
        {
            _errorLogger.LogException(ex, $"FindMesDetailsAsync[{panelName}]");
            return new MesDetailSearchResult(
                string.Join("\n", flatCandidates),
                FoundFile: false,
                Unreachable: false,
                Details: [],
                Error: ex.Message);
        }
        finally
        {
            DisposeCtsAfterTasks(cts, searchTask);
        }
    }

    public Task<IReadOnlyList<MesPanelDetailRecord>> ExtractRecentMesRecordsAsync(
        IEnumerable<string> candidatePaths,
        int timeoutSec = 0,
        int maxBytes = 8 * 1024 * 1024,
        CancellationToken cancellationToken = default)
    {
        if (candidatePaths is null)
        {
            return Task.FromResult<IReadOnlyList<MesPanelDetailRecord>>([]);
        }

        var groups = new List<IReadOnlyList<string>>();
        foreach (string path in candidatePaths)
        {
            if (!string.IsNullOrWhiteSpace(path))
            {
                groups.Add([path]);
            }
        }

        return ExtractRecentMesRecordsAsync(groups, timeoutSec, maxBytes, cancellationToken);
    }

    public Task<IReadOnlyList<MesPanelDetailRecord>> ExtractRecentMesRecordsAsync(
        IEnumerable<IReadOnlyList<string>> candidateGroups,
        int timeoutSec = 0,
        int maxBytes = 8 * 1024 * 1024,
        CancellationToken cancellationToken = default) =>
        ExtractRecentMesRecordsAsync(
            candidateGroups,
            startTime: null,
            endTime: null,
            timeoutSec: timeoutSec,
            maxBytes: maxBytes,
            cancellationToken: cancellationToken);

    public async Task<IReadOnlyList<MesPanelDetailRecord>> ExtractRecentMesRecordsAsync(
        IEnumerable<IReadOnlyList<string>> candidateGroups,
        DateTime? startTime,
        DateTime? endTime,
        int timeoutSec = 0,
        int maxBytes = 8 * 1024 * 1024,
        CancellationToken cancellationToken = default)
    {
        var result = await ExtractRecentMesRecordsDetailedAsync(
            candidateGroups,
            startTime,
            endTime,
            timeoutSec,
            maxBytes,
            cancellationToken).ConfigureAwait(false);
        return result.Records;
    }

    internal void ClearSpcScanCache() => _mesDetailService.ClearSpcScanCache();

    internal Task<SpcMesExtractResult> ExtractRecentMesRecordsDetailedAsync(
        IEnumerable<IReadOnlyList<string>> candidateGroups,
        int timeoutSec = 0,
        int maxBytes = 8 * 1024 * 1024,
        CancellationToken cancellationToken = default) =>
        ExtractRecentMesRecordsDetailedAsync(
            candidateGroups,
            startTime: null,
            endTime: null,
            timeoutSec: timeoutSec,
            maxBytes: maxBytes,
            cancellationToken: cancellationToken);

    internal Task<SpcMesExtractResult> ExtractRecentMesRecordsDetailedAsync(
        IEnumerable<IReadOnlyList<string>> candidateGroups,
        DateTime? startTime,
        DateTime? endTime,
        int timeoutSec = 0,
        int maxBytes = 8 * 1024 * 1024,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || cancellationToken.IsCancellationRequested)
        {
            return Task.FromResult(new SpcMesExtractResult([], Completed: false));
        }

        if (candidateGroups is null)
        {
            return Task.FromResult(new SpcMesExtractResult([], Completed: true));
        }

        var machineGroups = new List<SpcMachineCandidateGroup>();
        foreach (var group in candidateGroups)
        {
            if (group is { Count: > 0 })
            {
                machineGroups.Add(new SpcMachineCandidateGroup(string.Empty, group));
            }
        }

        return ExtractRecentMesRecordsDetailedAsync(
            machineGroups,
            startTime,
            endTime,
            maxBytes,
            timeoutSec,
            cancellationToken);
    }

    internal async Task<SpcMesExtractResult> ExtractRecentMesRecordsDetailedAsync(
        IReadOnlyList<SpcMachineCandidateGroup> machineGroups,
        DateTime? startTime = null,
        DateTime? endTime = null,
        int maxBytes = 8 * 1024 * 1024,
        int timeoutSec = 0,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || cancellationToken.IsCancellationRequested)
        {
            return new SpcMesExtractResult([], Completed: false);
        }

        if (machineGroups is null || machineGroups.Count == 0)
        {
            return new SpcMesExtractResult([], Completed: true);
        }

        if (startTime.HasValue && endTime.HasValue && startTime.Value > endTime.Value)
        {
            return new SpcMesExtractResult([], Completed: true);
        }

        bool hasDateWindow = startTime.HasValue || endTime.HasValue;

        var normalizedGroups = new List<(string Machine, List<string> Candidates)>(machineGroups.Count);
        var pathClaims = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var group in machineGroups)
        {
            if (group.Candidates is null || group.Candidates.Count == 0)
                continue;

            string trimmedMachine = string.IsNullOrWhiteSpace(group.Machine) ? string.Empty : group.Machine.Trim();
            var expanded = new List<string>();
            foreach (var cand in group.Candidates)
            {
                if (string.IsNullOrWhiteSpace(cand)) continue;
                var parts = JoinedPathSplitRegex().Split(cand);
                foreach (var p in parts)
                {
                    string trimmed = p.Trim();
                    if (!string.IsNullOrWhiteSpace(trimmed) &&
                        !expanded.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                    {
                        expanded.Add(trimmed);
                    }
                }
            }

            if (expanded.Count > 0)
            {
                normalizedGroups.Add((trimmedMachine, expanded));

                string claimId = string.IsNullOrEmpty(trimmedMachine) ? "__UNTAGGED__" : trimmedMachine;
                foreach (string c in expanded)
                {
                    if (!IsTrustedLogPathSafe(c))
                        continue;

                    string normC = NormalizeCandidatePathKey(c);
                    string normActive = NormalizeCandidatePathKey(LogFileFamilyHelper.ResolveActiveLogPath(normC));
                    RegisterMachineClaim(pathClaims, normC, claimId);
                    RegisterMachineClaim(pathClaims, normActive, claimId);
                }
            }
        }

        if (normalizedGroups.Count == 0)
        {
            return new SpcMesExtractResult([], Completed: true);
        }

        int effectiveTimeoutSec = timeoutSec > 0 ? timeoutSec : _tuning.ImageSearchTimeoutSec;
        var cts = CreateLinkedCtsSafe(cancellationToken);
        if (effectiveTimeoutSec > 0)
        {
            cts.CancelAfter(TimeSpan.FromSeconds(effectiveTimeoutSec));
        }
        var token = cts.Token;

        string? activeUncPath = null;
        Task<IReadOnlyList<MesPanelDetailRecord>>? extractTask = null;
        try
        {
            extractTask = Task.Run(async () =>
            {
                var records = new List<MesPanelDetailRecord>();
                var extractedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var checkedMissingPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var (groupMachine, candidates) in normalizedGroups)
                {
                    token.ThrowIfCancellationRequested();

                    foreach (var c in candidates)
                    {
                        token.ThrowIfCancellationRequested();
                        if (string.IsNullOrWhiteSpace(c)) continue;

                        if (!IsTrustedLogPathSafe(c))
                        {
                            if (checkedMissingPaths.Add(c))
                            {
                                _errorLogger.LogDiagnostic($"Rejected untrusted bulk MES log path: '{c}'.");
                            }
                            continue;
                        }

                        string normC = NormalizeCandidatePathKey(c);
                        if (extractedPaths.Contains(normC))
                        {
                            break;
                        }

                        if (checkedMissingPaths.Contains(normC))
                        {
                            continue;
                        }

                        bool isUnc = SecurityPathValidator.IsUncLikePath(c);
                        Volatile.Write(ref activeUncPath, isUnc ? c : null);

                        if (isUnc)
                        {
                            bool reachable = await _cameraImageService
                                .TestHostReachableAsync(c, _tuning.LogHostTimeoutMs, token)
                                .ConfigureAwait(false);
                            if (!reachable)
                            {
                                checkedMissingPaths.Add(normC);
                                continue;
                            }
                        }

                        string activeLookupPath = LogFileFamilyHelper.ResolveActiveLogPath(c);
                        string normActive = NormalizeCandidatePathKey(activeLookupPath);
                        if (extractedPaths.Contains(normActive))
                        {
                            extractedPaths.Add(normC);
                            break;
                        }

                        bool exists = File.Exists(activeLookupPath) || File.Exists(c);
                        if (!exists && hasDateWindow)
                        {
                            var probeFamily = LogFileFamilyHelper.ResolveLogFileFamily(
                                c,
                                maxRotatedFiles: 1,
                                includeFirstTimestamps: false,
                                cancellationToken: token);
                            exists = probeFamily is { OldestToNewest.Count: > 0 };
                        }

                        if (!exists)
                        {
                            checkedMissingPaths.Add(normC);
                            continue;
                        }

                        extractedPaths.Add(normC);
                        extractedPaths.Add(normActive);

                        // Shared multi-machine fallback logs (e.g., {AppRootDir}\logs\MES_1.log) must stay untagged
                        // so every referencing machine can match against them later without starving subsequent groups.
                        bool isSharedPath = IsMultiMachineClaim(pathClaims, normC) || IsMultiMachineClaim(pathClaims, normActive);
                        string effectiveMachine = isSharedPath ? string.Empty : groupMachine;

                        var extracted = hasDateWindow
                            ? _mesDetailService.ExtractPanelRecordsInWindow(
                                c,
                                startTime,
                                endTime,
                                effectiveMachine,
                                maxRotatedFiles: 15,
                                maxBytes: maxBytes,
                                cancellationToken: token)
                            : _mesDetailService.ExtractRecentPanelRecords(
                                c,
                                effectiveMachine,
                                maxBytes: maxBytes,
                                cancellationToken: token);
                        Volatile.Write(ref activeUncPath, null);
                        if (extracted.Count > 0)
                        {
                            records.AddRange(extracted);
                        }

                        break;
                    }
                }

                return (IReadOnlyList<MesPanelDetailRecord>)records;
            }, token);

            IReadOnlyList<MesPanelDetailRecord> combined = await extractTask.WaitAsync(token).ConfigureAwait(false);
            return new SpcMesExtractResult(combined, Completed: true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await AwaitCooperativeCancelAsync(extractTask).ConfigureAwait(false);
            return new SpcMesExtractResult([], Completed: false);
        }
        catch (OperationCanceledException)
        {
            if (extractTask is not null) ObserveFaultedTask(extractTask);
            if (Volatile.Read(ref activeUncPath) is { } unc)
            {
                _cameraImageService.MarkHostUnreachable(unc);
            }
            _errorLogger.LogDiagnostic($"Bulk MES extraction timed out after {effectiveTimeoutSec}s.");
            return new SpcMesExtractResult([], Completed: false);
        }
        catch (Exception ex)
        {
            _errorLogger.LogException(ex, "ExtractRecentMesRecordsAsync");
            return new SpcMesExtractResult([], Completed: false);
        }
        finally
        {
            DisposeCtsAfterTasks(cts, extractTask);
        }
    }

    private static string NormalizeCandidatePathKey(string path)
    {
        string trimmed = path.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return string.Empty;

        try
        {
            return Path.GetFullPath(trimmed);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return trimmed;
        }
    }

    private static void RegisterMachineClaim(
        Dictionary<string, HashSet<string>> claims,
        string normalizedPath,
        string claimId)
    {
        if (string.IsNullOrEmpty(normalizedPath) || string.IsNullOrEmpty(claimId))
            return;

        if (!claims.TryGetValue(normalizedPath, out HashSet<string>? machines))
        {
            machines = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            claims[normalizedPath] = machines;
        }

        machines.Add(claimId);
    }

    private static bool IsMultiMachineClaim(
        Dictionary<string, HashSet<string>> claims,
        string normalizedPath) =>
        !string.IsNullOrEmpty(normalizedPath) &&
        claims.TryGetValue(normalizedPath, out HashSet<string>? machines) &&
        machines.Count > 1;

    private static async Task AwaitCooperativeCancelAsync(Task? task)
    {
        if (task is null)
            return;

        if (!task.IsCompleted)
        {
            try
            {
                await task.WaitAsync(TimeSpan.FromMilliseconds(150)).ConfigureAwait(false);
            }
            catch
            {
                ObserveFaultedTask(task);
            }
        }
        else
        {
            ObserveFaultedTask(task);
        }
    }

    public void StopPendingTailJobs()
    {
        try
        {
            Interlocked.Increment(ref _unloadLoadGeneration);
            CancelCtsOnly(ref _tailJobCts);
            CancelCtsOnly(ref _unloadJobCts);
        }
        catch (Exception ex)
        {
            _errorLogger.LogException(ex, "StopPendingTailJobs");
        }
    }

    private static CancellationTokenSource CreateLinkedCtsSafe(CancellationToken externalToken)
    {
        try
        {
            return CancellationTokenSource.CreateLinkedTokenSource(externalToken);
        }
        catch (ObjectDisposedException)
        {
            var canceled = new CancellationTokenSource();
            canceled.Cancel();
            return canceled;
        }
    }

    private static void CancelCtsOnly(ref CancellationTokenSource? cts)
    {
        var local = Interlocked.Exchange(ref cts, null);
        if (local is null)
            return;

        try
        {
            local.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public static bool IsUncLikePath(string? path) =>
        SecurityPathValidator.IsUncLikePath(path);

    public static bool IsTrustedFactoryPath(string? path, IEnumerable<string>? allowedRoots = null) =>
        SecurityPathValidator.IsTrustedFactoryPath(path, allowedRoots);

    public static bool IsPathWithinOrEqualRoot(string? root, string? candidatePath) =>
        SecurityPathValidator.IsPathWithinOrEqualRoot(root, candidatePath);

    public void StopAll()
    {
        StopPendingTailJobs();
        StopRealtimePolling();
        StopCameraHealthPolling();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopAll();
    }
}
