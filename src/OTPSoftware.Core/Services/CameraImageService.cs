using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using OTPSoftware.Core.Caching;
using OTPSoftware.Core.Helpers;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;

namespace OTPSoftware.Core.Services;

/// <summary>
/// Locates panel optical inspection image folders across dual-camera SMB network shares.
/// Includes SMB hang prevention via non-blocking TCP port 445 reachability probes, per-host circuit breaker,
/// 3-tier hierarchical search, and in-memory LRU caching to eliminate redundant SMB lookups.
/// </summary>
public sealed partial class CameraImageService : ICameraImageService
{
    private static readonly TimeSpan DefaultNegativeCacheTtl = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DefaultHostCooldown = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DefaultSearchTimeout = TimeSpan.FromSeconds(3);

    [GeneratedRegex(@"\.(\d+)$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex HostLastOctetRegex();

    private readonly record struct HostProbeKey(string HostName, int TimeoutMs, bool BypassCircuitBreaker);

    private sealed class HostProbeKeyComparer : IEqualityComparer<HostProbeKey>
    {
        public static readonly HostProbeKeyComparer Instance = new();

        public bool Equals(HostProbeKey x, HostProbeKey y) =>
            x.TimeoutMs == y.TimeoutMs &&
            x.BypassCircuitBreaker == y.BypassCircuitBreaker &&
            string.Equals(x.HostName, y.HostName, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode(HostProbeKey obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.HostName),
                obj.TimeoutMs,
                obj.BypassCircuitBreaker);
    }

    private readonly LruMemoryCache<string, string> _imageFolderCache = new(capacity: 100, StringComparer.OrdinalIgnoreCase);
    private readonly LruMemoryCache<string, DateTime> _missingFolderCache = new(capacity: 256, StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long> _unreachableHostUntilTick = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long> _lastSuccessfulProbeTick = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<HostProbeKey, Lazy<Task<bool>>> _inFlightHostProbes = new(HostProbeKeyComparer.Instance);
    private readonly TimeSpan _negativeCacheTtl;
    private readonly TimeSpan _hostCooldown;
    private readonly TimeProvider _timeProvider;
    private int _probeExecutionCount;

    internal int ProbeExecutionCount => Volatile.Read(ref _probeExecutionCount);

    internal Func<string, string, string, DateTime?, DateTime, CancellationToken, string?> SearchFolderCore { get; init; } =
        SearchImageFolderInternal;

    internal Func<string, int, CancellationToken, Task<bool>>? TcpHostProbeOverride { get; init; }

    internal Func<string, bool>? LocalPathExistsOverride { get; init; }

    public CameraImageService(
        TimeSpan? negativeCacheTtl = null,
        TimeSpan? hostCooldown = null,
        TimeProvider? timeProvider = null)
    {
        _negativeCacheTtl = negativeCacheTtl is { } ttl && ttl > TimeSpan.Zero
            ? ttl
            : DefaultNegativeCacheTtl;
        _hostCooldown = hostCooldown is { } cooldown && cooldown > TimeSpan.Zero
            ? cooldown
            : DefaultHostCooldown;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public LruMemoryCache<string, string> ImageFolderCache => _imageFolderCache;

    public Task<bool> TestHostReachableAsync(
        string? uncPath,
        int timeoutMs = 1200,
        CancellationToken cancellationToken = default) =>
        TestHostReachableAsync(uncPath, timeoutMs, bypassCircuitBreaker: false, cancellationToken);

    public async Task<bool> TestHostReachableAsync(
        string? uncPath,
        int timeoutMs,
        bool bypassCircuitBreaker,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(uncPath))
            return false;

        cancellationToken.ThrowIfCancellationRequested();

        string trimmed = uncPath.Trim();
        if (SecurityPathValidator.HasUnsafePathChars(trimmed) ||
            SecurityPathValidator.IsDeviceNamespacePrefix(trimmed) ||
            SecurityPathValidator.ContainsRelativeTraversalSegment(trimmed))
        {
            return false;
        }

        int effectiveTimeoutMs = Math.Max(1, timeoutMs);

        if (SecurityPathValidator.IsUncLikePath(trimmed))
        {
            if (!SecurityPathValidator.HasUncShareSegment(trimmed))
                return false;

            string hostName = SettingsService.GetUncServerName(trimmed);
            if (string.IsNullOrEmpty(hostName) || !SecurityPathValidator.IsValidUncHostSyntax(hostName))
                return false;

            if (!bypassCircuitBreaker &&
                _unreachableHostUntilTick.TryGetValue(hostName, out long blockedUntilTick) &&
                _timeProvider.GetUtcNow().UtcTicks < blockedUntilTick)
            {
                return false;
            }

            var probeKey = new HostProbeKey(hostName, effectiveTimeoutMs, bypassCircuitBreaker);
            while (true)
            {
                if (_inFlightHostProbes.TryGetValue(probeKey, out var existing))
                {
                    return await AwaitProbeWithCancellationAsync(existing.Value, cancellationToken).ConfigureAwait(false);
                }

                Lazy<Task<bool>>? created = null;
                created = new Lazy<Task<bool>>(
                    () => ExecuteCoalescedHostProbeAsync(probeKey, created!),
                    LazyThreadSafetyMode.ExecutionAndPublication);

                if (_inFlightHostProbes.TryAdd(probeKey, created))
                {
                    return await AwaitProbeWithCancellationAsync(created.Value, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        if (!Path.IsPathFullyQualified(trimmed))
            return false;

        return await DirectoryExistsBoundedAsync(trimmed, effectiveTimeoutMs, cancellationToken, checkFileAlso: true)
            .ConfigureAwait(false);
    }

    private async Task<bool> ExecuteCoalescedHostProbeAsync(
        HostProbeKey probeKey,
        Lazy<Task<bool>> entry)
    {
        string hostName = probeKey.HostName;
        int effectiveTimeoutMs = probeKey.TimeoutMs;
        long probeStartedTick = _timeProvider.GetUtcNow().UtcTicks;
        Interlocked.Increment(ref _probeExecutionCount);
        try
        {
            bool connected;
            using var timeoutCts = new CancellationTokenSource(effectiveTimeoutMs);
            if (TcpHostProbeOverride is not null)
            {
                connected = await TcpHostProbeOverride(hostName, effectiveTimeoutMs, timeoutCts.Token)
                    .WaitAsync(TimeSpan.FromMilliseconds(effectiveTimeoutMs), _timeProvider, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            else
            {
                using var client = new TcpClient();
                await client.ConnectAsync(hostName, 445, timeoutCts.Token).ConfigureAwait(false);
                connected = client.Connected;
            }

            if (connected)
            {
                long completedTick = _timeProvider.GetUtcNow().UtcTicks;
                _lastSuccessfulProbeTick.AddOrUpdate(hostName, completedTick, (_, prev) => Math.Max(prev, completedTick));
                _unreachableHostUntilTick.TryRemove(hostName, out _);
                return true;
            }

            MarkHostNameUnreachableIfNoNewerSuccess(hostName, probeStartedTick);
            return false;
        }
        catch
        {
            MarkHostNameUnreachableIfNoNewerSuccess(hostName, probeStartedTick);
            return false;
        }
        finally
        {
            _inFlightHostProbes.TryRemove(KeyValuePair.Create(probeKey, entry));
        }
    }

    private void MarkHostNameUnreachableIfNoNewerSuccess(string hostName, long probeStartedTick)
    {
        if (_lastSuccessfulProbeTick.TryGetValue(hostName, out long lastSuccessTick) &&
            lastSuccessTick > probeStartedTick)
        {
            return;
        }

        MarkHostNameUnreachable(hostName);
    }

    private async Task<bool> DirectoryExistsBoundedAsync(
        string path,
        int timeoutMs,
        CancellationToken cancellationToken,
        bool checkFileAlso = false)
    {
        int effectiveTimeoutMs = Math.Max(1, timeoutMs);
        Task<bool> opTask = Task.Run(
            () => LocalPathExistsOverride is not null
                ? LocalPathExistsOverride(path)
                : (checkFileAlso ? (Directory.Exists(path) || File.Exists(path)) : Directory.Exists(path)),
            CancellationToken.None);

        try
        {
            return await opTask
                .WaitAsync(TimeSpan.FromMilliseconds(effectiveTimeoutMs), _timeProvider, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            ObserveFaultedTask(opTask);
            throw;
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException or IOException or UnauthorizedAccessException)
        {
            ObserveFaultedTask(opTask);
            return false;
        }
    }

    private static async Task<bool> AwaitProbeWithCancellationAsync(Task<bool> probeTask, CancellationToken cancellationToken)
    {
        if (!cancellationToken.CanBeCanceled)
            return await probeTask.ConfigureAwait(false);

        try
        {
            return await probeTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            ObserveFaultedTask(probeTask);
            throw;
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

    private void MarkHostNameUnreachable(string hostName)
    {
        long unblockAt = _timeProvider.GetUtcNow().UtcTicks + Math.Max(1L, _hostCooldown.Ticks);
        _unreachableHostUntilTick[hostName] = unblockAt;
    }

    private void MarkHostUnreachableFromPath(string path)
    {
        string hostName = SettingsService.GetUncServerName(path);
        if (!string.IsNullOrEmpty(hostName))
        {
            MarkHostNameUnreachable(hostName);
        }
    }

    internal bool IsHostBlockedForPath(string path) => IsHostBlocked(path);

    public bool IsHostCircuitOpen(string? path) =>
        !string.IsNullOrWhiteSpace(path) && IsHostBlocked(path);

    public void MarkHostUnreachable(string? path)
    {
        if (!string.IsNullOrWhiteSpace(path))
        {
            MarkHostUnreachableFromPath(path);
        }
    }

    public IReadOnlyList<CameraHostCircuitSnapshot> GetHostCircuitSnapshots()
    {
        var hostKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string key in _unreachableHostUntilTick.Keys)
        {
            hostKeys.Add(key);
        }
        foreach (string key in _lastSuccessfulProbeTick.Keys)
        {
            hostKeys.Add(key);
        }

        if (hostKeys.Count == 0)
            return [];

        long nowUtcTicks = _timeProvider.GetUtcNow().UtcTicks;
        TimeZoneInfo localTz = _timeProvider.LocalTimeZone;
        var list = new List<CameraHostCircuitSnapshot>(hostKeys.Count);

        foreach (string hostName in hostKeys)
        {
            bool isOpen = _unreachableHostUntilTick.TryGetValue(hostName, out long blockedUntilTick) &&
                          nowUtcTicks < blockedUntilTick;
            double remainingSec = isOpen
                ? Math.Round((double)(blockedUntilTick - nowUtcTicks) / TimeSpan.TicksPerSecond, 1)
                : 0.0;

            DateTime? lastSuccessLocal = null;
            if (_lastSuccessfulProbeTick.TryGetValue(hostName, out long successUtcTicks) && successUtcTicks > 0)
            {
                lastSuccessLocal = TimeZoneInfo.ConvertTimeFromUtc(
                    new DateTime(successUtcTicks, DateTimeKind.Utc),
                    localTz);
            }

            list.Add(new CameraHostCircuitSnapshot(hostName, isOpen, remainingSec, lastSuccessLocal));
        }

        list.Sort(static (a, b) =>
        {
            int cmp = b.IsOpen.CompareTo(a.IsOpen);
            return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.HostName, b.HostName);
        });
        return list;
    }

    private bool IsHostBlocked(string path)
    {
        string hostName = SettingsService.GetUncServerName(path);
        return !string.IsNullOrEmpty(hostName) &&
               _unreachableHostUntilTick.TryGetValue(hostName, out long blockedUntilTick) &&
               _timeProvider.GetUtcNow().UtcTicks < blockedUntilTick;
    }

    public Task<string?> FindPanelImageFolderAsync(
        string rootPath,
        string panelName,
        string sideCode,
        DateTime? timestamp,
        bool skipHostCheck = false,
        CancellationToken cancellationToken = default) =>
        FindPanelImageFolderAsync(
            rootPath,
            panelName,
            sideCode,
            timestamp,
            preferredFolderPath: null,
            skipHostCheck: skipHostCheck,
            cancellationToken: cancellationToken);

    public Task<string?> FindPanelImageFolderAsync(
        string rootPath,
        string panelName,
        string sideCode,
        DateTime? timestamp,
        string? preferredFolderPath,
        bool skipHostCheck = false,
        CancellationToken cancellationToken = default) =>
        FindPanelImageFolderAsync(
            rootPath,
            panelName,
            sideCode,
            timestamp,
            preferredFolderPath,
            allowedRoots: null,
            skipHostCheck: skipHostCheck,
            cancellationToken: cancellationToken);

    public async Task<string?> FindPanelImageFolderAsync(
        string rootPath,
        string panelName,
        string sideCode,
        DateTime? timestamp,
        string? preferredFolderPath,
        IReadOnlyList<string>? allowedRoots,
        bool skipHostCheck = false,
        CancellationToken cancellationToken = default)
    {
        bool hasPreferred = !string.IsNullOrWhiteSpace(preferredFolderPath);
        if ((!hasPreferred && string.IsNullOrWhiteSpace(rootPath)) ||
            (!hasPreferred && string.IsNullOrWhiteSpace(panelName)) ||
            (!string.IsNullOrWhiteSpace(panelName) && !SecurityPathValidator.IsSafeIdentifierToken(panelName)) ||
            (!string.IsNullOrWhiteSpace(sideCode) && !SecurityPathValidator.IsSafeIdentifierToken(sideCode)))
        {
            return null;
        }

        string safePanelName = string.IsNullOrWhiteSpace(panelName) ? string.Empty : panelName.Trim();
        string safeSideCode = string.IsNullOrWhiteSpace(sideCode) ? string.Empty : sideCode.Trim();

        cancellationToken.ThrowIfCancellationRequested();

        if (!string.IsNullOrWhiteSpace(rootPath) &&
            !SecurityPathValidator.IsTrustedFactoryPath(rootPath, allowedRoots))
        {
            return null;
        }

        if (hasPreferred)
        {
            string? resolvedPreferred = await TryResolvePreferredFolderAsync(
                preferredFolderPath!,
                rootPath,
                allowedRoots,
                skipHostCheck,
                cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(resolvedPreferred))
            {
                if (!string.IsNullOrWhiteSpace(rootPath) && !string.IsNullOrWhiteSpace(safePanelName))
                {
                    string prefCacheKey = BuildPanelCacheKey(rootPath, safePanelName, safeSideCode, timestamp);
                    _missingFolderCache.Remove(prefCacheKey);
                    _imageFolderCache.Set(prefCacheKey, resolvedPreferred);
                }

                return resolvedPreferred;
            }
        }

        if (string.IsNullOrWhiteSpace(rootPath) || string.IsNullOrWhiteSpace(safePanelName))
        {
            return null;
        }

        if (!skipHostCheck)
        {
            bool reachable = await TestHostReachableAsync(rootPath, 1200, cancellationToken).ConfigureAwait(false);
            if (!reachable)
                return null;
        }
        else if (IsHostBlocked(rootPath) || (SecurityPathValidator.IsUncLikePath(rootPath) && string.IsNullOrEmpty(SettingsService.GetUncServerName(rootPath))))
        {
            return null;
        }

        string cacheKey = BuildPanelCacheKey(rootPath, safePanelName, safeSideCode, timestamp);
        if (_imageFolderCache.TryGetValue(cacheKey, out var cachedFolder))
        {
            bool isUnc = SecurityPathValidator.IsUncLikePath(cachedFolder);
            if (isUnc && IsHostBlocked(cachedFolder))
            {
                return null;
            }

            bool exists;
            try
            {
                exists = isUnc
                    ? await RunBoundedDirectoryOpAsync(() => Directory.Exists(cachedFolder), cachedFolder, cancellationToken).ConfigureAwait(false)
                    : await DirectoryExistsBoundedAsync(cachedFolder, (int)DefaultSearchTimeout.TotalMilliseconds, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                MarkHostUnreachableFromPath(cachedFolder);
                return null;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                MarkHostUnreachableFromPath(cachedFolder);
                return null;
            }
            catch (IOException)
            {
                MarkHostUnreachableFromPath(cachedFolder);
                return null;
            }

            if (exists)
            {
                return cachedFolder;
            }
            _imageFolderCache.Remove(cacheKey);
        }

        if (_missingFolderCache.TryGetValue(cacheKey, out var missingCachedUtc))
        {
            if (_timeProvider.GetUtcNow().UtcDateTime - missingCachedUtc < _negativeCacheTtl)
            {
                return null;
            }
            _missingFolderCache.Remove(cacheKey);
        }

        using var searchCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        CancellationToken searchToken = searchCts.Token;
        DateTime localNow = _timeProvider.GetLocalNow().DateTime;

        Task<string?> searchTask = Task.Run(
            () => SearchFolderCore(rootPath, safePanelName, safeSideCode, timestamp, localNow, searchToken),
            cancellationToken);

        string? found;
        try
        {
            found = await searchTask.WaitAsync(DefaultSearchTimeout, _timeProvider, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            CancelSafe(searchCts);
            ObserveFaultedTask(searchTask);
            MarkHostUnreachableFromPath(rootPath);
            return null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            CancelSafe(searchCts);
            ObserveFaultedTask(searchTask);
            MarkHostUnreachableFromPath(rootPath);
            return null;
        }
        catch (OperationCanceledException)
        {
            CancelSafe(searchCts);
            ObserveFaultedTask(searchTask);
            throw;
        }
        catch (IOException)
        {
            MarkHostUnreachableFromPath(rootPath);
            return null;
        }

        if (!string.IsNullOrWhiteSpace(found))
        {
            _missingFolderCache.Remove(cacheKey);
            _imageFolderCache.Set(cacheKey, found);
        }
        else
        {
            _missingFolderCache.Set(cacheKey, _timeProvider.GetUtcNow().UtcDateTime);
        }
        return found;
    }

    private async Task<string?> TryResolvePreferredFolderAsync(
        string preferredFolderPath,
        string rootPath,
        IReadOnlyList<string>? allowedRoots,
        bool skipHostCheck,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(preferredFolderPath))
            return null;

        string rawCandidate = preferredFolderPath.Trim();
        if (SecurityPathValidator.ContainsRelativeTraversalSegment(rawCandidate))
            return null;

        IReadOnlyList<string>? effectiveRoots = BuildEffectiveAllowedRoots(rootPath, allowedRoots);
        if (effectiveRoots is not { Count: > 0 })
            return null;

        if (!SecurityPathValidator.IsTrustedFactoryPath(rawCandidate, effectiveRoots))
            return null;

        if (!string.IsNullOrWhiteSpace(rootPath) &&
            !SecurityPathValidator.IsPathWithinOrEqualRoot(rootPath, rawCandidate))
        {
            return null;
        }

        if (!effectiveRoots.Any(r => SecurityPathValidator.IsPathWithinOrEqualRoot(r, rawCandidate)))
            return null;

        string candidate = Path.GetFullPath(rawCandidate);
        bool isUnc = SecurityPathValidator.IsUncLikePath(candidate);
        if (!skipHostCheck)
        {
            bool reachable = await TestHostReachableAsync(candidate, 1200, cancellationToken).ConfigureAwait(false);
            if (!reachable)
                return null;
        }
        else if (isUnc && (IsHostBlocked(candidate) || string.IsNullOrEmpty(SettingsService.GetUncServerName(candidate))))
        {
            return null;
        }

        try
        {
            bool exists = isUnc
                ? await RunBoundedDirectoryOpAsync(() => Directory.Exists(candidate), candidate, cancellationToken).ConfigureAwait(false)
                : await DirectoryExistsBoundedAsync(candidate, (int)DefaultSearchTimeout.TotalMilliseconds, cancellationToken).ConfigureAwait(false);

            return exists ? candidate : null;
        }
        catch (TimeoutException)
        {
            MarkHostUnreachableFromPath(candidate);
            return null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            MarkHostUnreachableFromPath(candidate);
            return null;
        }
        catch (IOException)
        {
            MarkHostUnreachableFromPath(candidate);
            return null;
        }
    }

    private async Task<bool> RunBoundedDirectoryOpAsync(
        Func<bool> probe,
        string pathForCircuitBreaker,
        CancellationToken cancellationToken)
    {
        Task<bool> opTask = Task.Run(probe, cancellationToken);
        try
        {
            return await opTask.WaitAsync(DefaultSearchTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            ObserveFaultedTask(opTask);
            throw;
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            ObserveFaultedTask(opTask);
            MarkHostUnreachableFromPath(pathForCircuitBreaker);
            throw;
        }
    }

    private static IReadOnlyList<string>? BuildEffectiveAllowedRoots(
        string rootPath,
        IReadOnlyList<string>? allowedRoots)
    {
        bool hasRoot = !string.IsNullOrWhiteSpace(rootPath);
        bool hasAllowed = allowedRoots is { Count: > 0 };
        if (!hasRoot && !hasAllowed)
            return null;

        var merged = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (hasRoot && SecurityPathValidator.IsTrustedFactoryPath(rootPath, allowedRoots))
        {
            string trimmedRoot = rootPath.Trim();
            if (seen.Add(trimmedRoot))
                merged.Add(trimmedRoot);
        }

        if (hasAllowed)
        {
            foreach (string raw in allowedRoots!)
            {
                if (string.IsNullOrWhiteSpace(raw))
                    continue;

                string trimmed = raw.Trim();
                if (SecurityPathValidator.IsTrustedFactoryPath(trimmed, allowedRoots) && seen.Add(trimmed))
                    merged.Add(trimmed);
            }
        }

        return merged.Count > 0 ? merged : null;
    }

    private static void CancelSafe(CancellationTokenSource cts)
    {
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static string BuildPanelCacheKey(string rootPath, string panelName, string sideCode, DateTime? timestamp)
    {
        string tsKey = timestamp.HasValue && timestamp.Value != DateTime.MinValue
            ? timestamp.Value.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture)
            : string.Empty;
        return $"{rootPath}|{panelName}|{sideCode}|{tsKey}";
    }

    private static string? SearchImageFolderInternal(
        string rootPath,
        string panelName,
        string sideCode,
        DateTime? timestamp,
        DateTime localNow,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Directory.Exists(rootPath))
            return null;

        var strictSidePatterns = !string.IsNullOrWhiteSpace(sideCode)
            ? new List<string> { $"*{panelName}*{sideCode}*" }
            : new List<string> { $"*{panelName}*" };

        // Tier 1 Fast path: Exact probe if timestamp is known and sideCode is present
        // Format: <OK|NG>_<Panel>_<MMddHHmmss>_<Side>
        if (!string.IsNullOrWhiteSpace(sideCode) && timestamp.HasValue && timestamp.Value != DateTime.MinValue)
        {
            string stamp = timestamp.Value.ToString("MMddHHmmss", CultureInfo.InvariantCulture);
            string dayDir = Path.Combine(
                rootPath,
                timestamp.Value.ToString("yyyyMM", CultureInfo.InvariantCulture),
                timestamp.Value.ToString("dd", CultureInfo.InvariantCulture));
            string[] probeFolders = [dayDir, rootPath];
            string[] prefixes = ["NG", "OK"];

            foreach (var folder in probeFolders)
            {
                foreach (var prefix in prefixes)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string exact = Path.Combine(folder, $"{prefix}_{panelName}_{stamp}_{sideCode}");
                    if (Directory.Exists(exact))
                        return exact;
                }
            }
        }

        // Tier 2: Prioritized candidate search folders
        var checkedFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // a. Date directories derived from record Timestamp (±1 day for midnight crossovers)
        bool timestampFolderExisted = false;
        if (timestamp.HasValue && timestamp.Value != DateTime.MinValue)
        {
            var timestampFolders = new List<string>();
            AddCandidateDateFolders(timestampFolders, rootPath, timestamp.Value);
            DateTime firstNeighbor = timestamp.Value.Hour >= 12
                ? timestamp.Value.AddDays(1)
                : timestamp.Value.AddDays(-1);
            DateTime secondNeighbor = timestamp.Value.Hour >= 12
                ? timestamp.Value.AddDays(-1)
                : timestamp.Value.AddDays(1);
            AddCandidateDateFolders(timestampFolders, rootPath, firstNeighbor);
            AddCandidateDateFolders(timestampFolders, rootPath, secondNeighbor);

            foreach (var folder in timestampFolders)
            {
                checkedFolders.Add(folder);
            }

            string? matchedTimestampDir = TryFindBestMatchingDirectoryAcrossFolders(
                timestampFolders,
                panelName,
                sideCode,
                strictSidePatterns,
                timestamp,
                cancellationToken,
                out timestampFolderExisted);
            if (matchedTimestampDir is not null)
                return matchedTimestampDir;
        }

        // b. Date directories derived from injected TimeProvider local time + root path
        var fallbackFolders = new List<string>();
        var now = localNow;
        string stdNow = Path.Combine(
            rootPath,
            now.ToString("yyyyMM", CultureInfo.InvariantCulture),
            now.ToString("dd", CultureInfo.InvariantCulture));
        if (!checkedFolders.Contains(stdNow))
        {
            fallbackFolders.Add(stdNow);
        }
        string[] nowFormats = ["yyyy-MM", "yyyy-MM-dd", "yyyyMMdd", "yyyyMM"];
        foreach (var fmt in nowFormats)
        {
            string candPath = Path.Combine(rootPath, now.ToString(fmt, CultureInfo.InvariantCulture));
            if (!checkedFolders.Contains(candPath) && !fallbackFolders.Contains(candPath, StringComparer.OrdinalIgnoreCase))
            {
                fallbackFolders.Add(candPath);
            }
        }
        if (!checkedFolders.Contains(rootPath) && !fallbackFolders.Contains(rootPath, StringComparer.OrdinalIgnoreCase))
        {
            fallbackFolders.Add(rootPath);
        }

        foreach (var folder in fallbackFolders)
        {
            checkedFolders.Add(folder);
        }

        string? matchedFallback = TryFindBestMatchingDirectoryAcrossFolders(
            fallbackFolders,
            panelName,
            sideCode,
            strictSidePatterns,
            timestamp,
            cancellationToken,
            out _);
        if (matchedFallback is not null)
            return matchedFallback;

        // Avoid crawling legacy containers on every wrong-side/missing-image miss when the timestamp's date folder already existed.
        if (timestampFolderExisted)
            return null;

        // Tier 3: Bounded scan of newest level-1/level-2 container subdirectories (SKIP folders starting with OK_ or NG_)
        try
        {
            var containerDirs = GetRecentContainerSubdirectories(rootPath, maxCount: 3, cancellationToken);
            var tier3Candidates = new List<string>();
            foreach (var cDir in containerDirs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!checkedFolders.Contains(cDir))
                {
                    tier3Candidates.Add(cDir);
                }

                // Inspect level-2 inside container (e.g. 2026-11\2026-11-06)
                try
                {
                    var l2Dirs = GetRecentContainerSubdirectories(cDir, maxCount: 3, cancellationToken);
                    foreach (var l2Dir in l2Dirs)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (!checkedFolders.Contains(l2Dir))
                        {
                            tier3Candidates.Add(l2Dir);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (ex is DirectoryNotFoundException or UnauthorizedAccessException or PathTooLongException)
                {
                }
            }

            if (tier3Candidates.Count > 0)
            {
                string? matchedTier3 = TryFindBestMatchingDirectoryAcrossFolders(
                    tier3Candidates,
                    panelName,
                    sideCode,
                    strictSidePatterns,
                    timestamp,
                    cancellationToken,
                    out _);
                if (matchedTier3 is not null)
                    return matchedTier3;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or UnauthorizedAccessException or PathTooLongException)
        {
        }

        return null;
    }

    private static void AddCandidateDateFolders(List<string> searchFolders, string rootPath, DateTime date)
    {
        string stdPath = Path.Combine(
            rootPath,
            date.ToString("yyyyMM", CultureInfo.InvariantCulture),
            date.ToString("dd", CultureInfo.InvariantCulture));
        if (!searchFolders.Contains(stdPath, StringComparer.OrdinalIgnoreCase))
        {
            searchFolders.Add(stdPath);
        }

        string[] formats = ["yyyy-MM", "yyyy-MM-dd", "yyyyMMdd", "yyyyMM", "yyyy_MM_dd", "yyyy_MM", "MMdd", "MM-dd"];
        foreach (var fmt in formats)
        {
            string candPath = Path.Combine(rootPath, date.ToString(fmt, CultureInfo.InvariantCulture));
            if (!searchFolders.Contains(candPath, StringComparer.OrdinalIgnoreCase))
            {
                searchFolders.Add(candPath);
            }
        }
    }

    private static string? TryFindBestMatchingDirectoryAcrossFolders(
        IReadOnlyList<string> candidateFolders,
        string panelName,
        string sideCode,
        IReadOnlyList<string> patterns,
        DateTime? targetTimestamp,
        CancellationToken cancellationToken,
        out bool anyFolderExisted)
    {
        bool hasTargetTs = targetTimestamp.HasValue && targetTimestamp.Value != DateTime.MinValue;
        string? bestDir = null;
        long bestDeltaTicks = long.MaxValue;
        bool bestUsedNameTimestamp = false;
        anyFolderExisted = false;

        foreach (string folder in candidateFolders)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Directory.Exists(folder))
                continue;
            anyFolderExisted = true;

            foreach (string pat in patterns)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    foreach (string dir in Directory.EnumerateDirectories(folder, pat))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        ReadOnlySpan<char> leafName = Path.GetFileName(dir.AsSpan());
                        if (!IsMatchingPanelFolderName(leafName, panelName, sideCode))
                            continue;

                        if (!hasTargetTs)
                            return dir;

                        bool hasNameTs = TryParseFolderTimestamp(leafName, targetTimestamp, panelName, sideCode, out DateTime parsedTs);
                        DateTime candTs = hasNameTs ? parsedTs : Directory.GetLastWriteTime(dir);
                        long deltaTicks = Math.Abs(candTs.Ticks - targetTimestamp!.Value.Ticks);

                        if (bestDir is null ||
                            deltaTicks < bestDeltaTicks ||
                            (deltaTicks == bestDeltaTicks && hasNameTs && !bestUsedNameTimestamp))
                        {
                            bestDir = dir;
                            bestDeltaTicks = deltaTicks;
                            bestUsedNameTimestamp = hasNameTs;
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (ex is DirectoryNotFoundException or UnauthorizedAccessException or PathTooLongException)
                {
                }
            }
        }

        return bestDir;
    }

    internal static bool IsMatchingPanelFolderName(ReadOnlySpan<char> folderLeafName, string panelName, string sideCode)
    {
        if (folderLeafName.IsEmpty || string.IsNullOrWhiteSpace(panelName))
            return false;

        int searchStart = 0;
        while (searchStart <= folderLeafName.Length - panelName.Length)
        {
            int relIdx = folderLeafName[searchStart..].IndexOf(panelName.AsSpan(), StringComparison.OrdinalIgnoreCase);
            if (relIdx < 0)
                return false;

            int matchStart = searchStart + relIdx;
            int matchEnd = matchStart + panelName.Length;
            if (HasTokenBoundaries(folderLeafName, matchStart, matchEnd))
            {
                if (string.IsNullOrWhiteSpace(sideCode) ||
                    ContainsTokenWithBoundaries(folderLeafName[matchEnd..], sideCode))
                {
                    return true;
                }
            }

            searchStart = matchStart + 1;
        }

        return false;
    }

    internal static bool ContainsTokenWithBoundaries(ReadOnlySpan<char> span, string token)
    {
        if (span.IsEmpty || string.IsNullOrWhiteSpace(token))
            return false;

        int searchStart = 0;
        while (searchStart <= span.Length - token.Length)
        {
            int relIdx = span[searchStart..].IndexOf(token.AsSpan(), StringComparison.OrdinalIgnoreCase);
            if (relIdx < 0)
                return false;

            int matchStart = searchStart + relIdx;
            int matchEnd = matchStart + token.Length;
            if (HasTokenBoundaries(span, matchStart, matchEnd))
                return true;

            searchStart = matchStart + 1;
        }

        return false;
    }

    private static bool HasTokenBoundaries(ReadOnlySpan<char> text, int start, int end)
    {
        bool leftOk = start == 0 || IsTokenDelimiter(text[start - 1]);
        bool rightOk = end == text.Length || IsTokenDelimiter(text[end]);
        return leftOk && rightOk;
    }

    private static bool IsTokenDelimiter(char c) => c is '_' or '-' or '.' or ' ';

    private static bool TryParseFolderTimestamp(
        ReadOnlySpan<char> leafName,
        DateTime? referenceTimestamp,
        string panelName,
        string sideCode,
        out DateTime parsedTimestamp)
    {
        parsedTimestamp = default;
        if (leafName.IsEmpty)
            return false;

        int refYear = referenceTimestamp is { } r && r != DateTime.MinValue ? r.Year : DateTime.Now.Year;
        ReadOnlySpan<char> prev8DigitToken = default;

        int i = 0;
        while (i < leafName.Length)
        {
            while (i < leafName.Length && IsTokenDelimiter(leafName[i]))
            {
                i++;
            }
            if (i >= leafName.Length)
                break;

            int start = i;
            while (i < leafName.Length && !IsTokenDelimiter(leafName[i]))
            {
                i++;
            }

            ReadOnlySpan<char> token = leafName[start..i];
            if (token.Equals(panelName.AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrEmpty(sideCode) && token.Equals(sideCode.AsSpan(), StringComparison.OrdinalIgnoreCase)))
            {
                prev8DigitToken = default;
                continue;
            }

            if (token.Length == 14 && IsAllAsciiDigits(token) &&
                TryParseDateTimeDigits(token[..4], token.Slice(4, 2), token.Slice(6, 2), token.Slice(8, 2), token.Slice(10, 2), token.Slice(12, 2), out parsedTimestamp))
            {
                return true;
            }

            if (token.Length == 10 && IsAllAsciiDigits(token) &&
                TryParseMonthDayTimeClosestYear(token[..2], token.Slice(2, 2), token.Slice(4, 2), token.Slice(6, 2), token.Slice(8, 2), refYear, referenceTimestamp, out parsedTimestamp))
            {
                return true;
            }

            if (token.Length == 6 && prev8DigitToken.Length == 8 && IsAllAsciiDigits(token) &&
                TryParseDateTimeDigits(prev8DigitToken[..4], prev8DigitToken.Slice(4, 2), prev8DigitToken.Slice(6, 2), token[..2], token.Slice(2, 2), token.Slice(4, 2), out parsedTimestamp))
            {
                return true;
            }

            prev8DigitToken = token.Length == 8 && IsAllAsciiDigits(token) ? token : default;
        }

        return false;
    }

    private static bool IsAllAsciiDigits(ReadOnlySpan<char> span)
    {
        for (int i = 0; i < span.Length; i++)
        {
            if ((uint)(span[i] - '0') > 9)
                return false;
        }
        return !span.IsEmpty;
    }

    private static bool TryParseDateTimeDigits(
        ReadOnlySpan<char> ySpan,
        ReadOnlySpan<char> mSpan,
        ReadOnlySpan<char> dSpan,
        ReadOnlySpan<char> hSpan,
        ReadOnlySpan<char> minSpan,
        ReadOnlySpan<char> sSpan,
        out DateTime result)
    {
        result = default;
        if (!int.TryParse(ySpan, NumberStyles.None, CultureInfo.InvariantCulture, out int year) ||
            !int.TryParse(mSpan, NumberStyles.None, CultureInfo.InvariantCulture, out int month) ||
            !int.TryParse(dSpan, NumberStyles.None, CultureInfo.InvariantCulture, out int day) ||
            !int.TryParse(hSpan, NumberStyles.None, CultureInfo.InvariantCulture, out int hour) ||
            !int.TryParse(minSpan, NumberStyles.None, CultureInfo.InvariantCulture, out int minute) ||
            !int.TryParse(sSpan, NumberStyles.None, CultureInfo.InvariantCulture, out int second))
        {
            return false;
        }

        if (year is < 2000 or > 2099 ||
            month is < 1 or > 12 ||
            hour is < 0 or > 23 ||
            minute is < 0 or > 59 ||
            second is < 0 or > 59 ||
            day < 1 || day > DateTime.DaysInMonth(year, month))
        {
            return false;
        }

        result = new DateTime(year, month, day, hour, minute, second, DateTimeKind.Unspecified);
        return true;
    }

    private static bool TryParseMonthDayTimeClosestYear(
        ReadOnlySpan<char> mSpan,
        ReadOnlySpan<char> dSpan,
        ReadOnlySpan<char> hSpan,
        ReadOnlySpan<char> minSpan,
        ReadOnlySpan<char> sSpan,
        int baseYear,
        DateTime? referenceTimestamp,
        out DateTime result)
    {
        result = default;
        if (!int.TryParse(mSpan, NumberStyles.None, CultureInfo.InvariantCulture, out int month) ||
            !int.TryParse(dSpan, NumberStyles.None, CultureInfo.InvariantCulture, out int day) ||
            !int.TryParse(hSpan, NumberStyles.None, CultureInfo.InvariantCulture, out int hour) ||
            !int.TryParse(minSpan, NumberStyles.None, CultureInfo.InvariantCulture, out int minute) ||
            !int.TryParse(sSpan, NumberStyles.None, CultureInfo.InvariantCulture, out int second))
        {
            return false;
        }

        if (month is < 1 or > 12 || hour is < 0 or > 23 || minute is < 0 or > 59 || second is < 0 or > 59 || day < 1)
            return false;

        long bestDelta = long.MaxValue;
        bool foundAny = false;
        for (int offset = -1; offset <= 1; offset++)
        {
            int candYear = baseYear + offset;
            if (candYear is < 2000 or > 2099 || day > DateTime.DaysInMonth(candYear, month))
                continue;

            var cand = new DateTime(candYear, month, day, hour, minute, second, DateTimeKind.Unspecified);
            if (!referenceTimestamp.HasValue || referenceTimestamp.Value == DateTime.MinValue)
            {
                if (offset == 0)
                {
                    result = cand;
                    return true;
                }
                if (!foundAny)
                {
                    result = cand;
                    foundAny = true;
                }
                continue;
            }

            long delta = Math.Abs(cand.Ticks - referenceTimestamp.Value.Ticks);
            if (!foundAny || delta < bestDelta)
            {
                bestDelta = delta;
                result = cand;
                foundAny = true;
            }
        }

        return foundAny;
    }

    private static List<string> GetRecentContainerSubdirectories(
        string parentDir,
        int maxCount,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Directory.EnumerateDirectories(parentDir)
            .Where(d =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                ReadOnlySpan<char> leaf = Path.GetFileName(d.AsSpan());
                return !leaf.StartsWith("OK_", StringComparison.OrdinalIgnoreCase) &&
                       !leaf.StartsWith("NG_", StringComparison.OrdinalIgnoreCase);
            })
            .OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase)
            .Take(maxCount)
            .ToList();
    }

    public IReadOnlyList<CameraEndpointDescriptor> GetCameraEndpoints(OtpSettings settings)
    {
        var list = new List<CameraEndpointDescriptor>();
        if (settings?.Machines == null)
            return list;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in settings.Machines)
        {
            if (m?.Images == null) continue;
            string mName = m.Name;

            foreach (var img in m.Images)
            {
                if (img == null || string.IsNullOrWhiteSpace(img.Root) || string.IsNullOrWhiteSpace(img.Code))
                    continue;

                string key = $"{img.Code}|{img.Root}";
                if (!seen.Add(key))
                    continue;

                string hostIp = SettingsService.GetUncServerName(img.Root);

                string shortIp;
                var dotMatch = HostLastOctetRegex().Match(hostIp);
                if (dotMatch.Success)
                    shortIp = $".{dotMatch.Groups[1].Value}";
                else if (!string.IsNullOrEmpty(hostIp))
                    shortIp = hostIp;
                else
                    shortIp = "Local";

                string label = $"{img.Code} ({shortIp})";

                list.Add(new CameraEndpointDescriptor(
                    img.Code,
                    mName,
                    img.Root,
                    hostIp,
                    shortIp,
                    label
                ));
            }
        }

        return list.OrderBy(x => x.Code, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public Task<IReadOnlyList<CameraHealthStatus>> CheckCameraEndpointsHealthAsync(
        IReadOnlyList<CameraEndpointDescriptor> endpoints,
        int timeoutMs = 600,
        CancellationToken cancellationToken = default) =>
        CheckCameraEndpointsHealthAsync(endpoints, timeoutMs, bypassCircuitBreaker: false, cancellationToken);

    public async Task<IReadOnlyList<CameraHealthStatus>> CheckCameraEndpointsHealthAsync(
        IReadOnlyList<CameraEndpointDescriptor> endpoints,
        int timeoutMs,
        bool bypassCircuitBreaker,
        CancellationToken cancellationToken = default)
    {
        if (endpoints == null || endpoints.Count == 0)
            return [];

        var tasks = endpoints.Select(async ep =>
        {
            bool online = await TestHostReachableAsync(ep.Root, timeoutMs, bypassCircuitBreaker, cancellationToken)
                .ConfigureAwait(false);
            return new CameraHealthStatus
            {
                Code = ep.Code,
                Machine = ep.Machine,
                Root = ep.Root,
                Host = ep.Host,
                Label = ep.Label,
                Online = online
            };
        });

        return await Task.WhenAll(tasks).ConfigureAwait(false);
    }
}
