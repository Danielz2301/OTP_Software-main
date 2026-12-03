using System.Buffers;
using System.Globalization;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;

namespace OTPSoftware.Core.Helpers;

/// <summary>
/// Parsed base identity of a rotating log file family (e.g. OTP_1.log and OTP_1.1.log..OTP_1.N.log).
/// </summary>
public sealed record LogFileIdentity(
    string Directory,
    string BaseName,
    string Extension,
    string ActiveFilePath,
    string WatcherFilter,
    int RequestedRotationIndex
);

/// <summary>
/// Discovered log file in a rotating file family along with ordering metadata.
/// </summary>
public sealed record LogFileFamilyEntry(
    string Path,
    int RotationIndex,
    DateTime LastWriteTimeUtc,
    DateTime? FirstLogTimestamp,
    long Length,
    bool Exists
);

/// <summary>
/// Resolved log file family ordered both chronologically (oldest to newest) and reverse-chronologically.
/// </summary>
public sealed record LogFileFamily(
    LogFileIdentity Identity,
    IReadOnlyList<LogFileFamilyEntry> OldestToNewest,
    IReadOnlyList<LogFileFamilyEntry> NewestToOldest
);

/// <summary>
/// Shared discovery and chronological sorting helper for rotating OTP_*.log and MES_*.log file chains.
/// </summary>
public static partial class LogFileFamilyHelper
{
    private const int InitialHeaderProbeBytes = 4096;
    private const int MaxHeaderProbeBytes = 64 * 1024;
    private const int MaxRotationIndex = 999;

    [GeneratedRegex(@"\.(\d{1,3})$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex RotationSuffixRegex();

    [GeneratedRegex(@"\[(\d{4}[-/]\d{2}[-/]\d{2}[T\s]\d{2}:\d{2}:\d{2}(?:\.\d{1,7})?)\]", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex LogTimestampPrefixRegex();

    public static LogFileIdentity? ParseFileFamilyIdentity(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        string trimmed = path.Trim();
        if (trimmed.IndexOf('\0') >= 0)
            return null;

        string dir = Path.GetDirectoryName(trimmed) ?? string.Empty;
        string stem = Path.GetFileNameWithoutExtension(trimmed);
        string ext = Path.GetExtension(trimmed);

        if (string.IsNullOrWhiteSpace(stem))
            return null;

        string baseName = stem;
        int requestedIndex = 0;

        var match = RotationSuffixRegex().Match(stem);
        if (match.Success &&
            match.Index > 0 &&
            int.TryParse(match.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out int idx) &&
            idx is >= 1 and <= MaxRotationIndex)
        {
            baseName = stem[..match.Index];
            requestedIndex = idx;
        }

        string activeFileName = $"{baseName}{ext}";
        string activeFilePath = string.IsNullOrEmpty(dir) ? activeFileName : Path.Combine(dir, activeFileName);
        string watcherFilter = $"{baseName}*{ext}";

        return new LogFileIdentity(dir, baseName, ext, activeFilePath, watcherFilter, requestedIndex);
    }

    public static string ResolveActiveLogPath(string? path)
    {
        var identity = ParseFileFamilyIdentity(path);
        return identity?.ActiveFilePath ?? (path?.Trim() ?? string.Empty);
    }

    public static LogFileFamily? ResolveLogFileFamily(
        string? path,
        int? maxRotatedFiles = null,
        bool includeFirstTimestamps = false,
        CancellationToken cancellationToken = default) =>
        ResolveLogFileFamilyCore(
            path,
            Directory.GetCurrentDirectory(),
            maxRotatedFiles,
            includeFirstTimestamps,
            cancellationToken);

    internal static LogFileFamily? ResolveLogFileFamilyCore(
        string? path,
        string? currentDirectory,
        int? maxRotatedFiles = null,
        bool includeFirstTimestamps = false,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var identity = ParseFileFamilyIdentity(path);
        if (identity is null)
            return null;

        var discovered = new Dictionary<string, (int RotationIndex, FileInfo Info)>(StringComparer.OrdinalIgnoreCase);

        string searchDir = string.Empty;
        bool dirExists = false;
        try
        {
            searchDir = ResolveSearchDirectory(identity.Directory, currentDirectory);
            dirExists = !string.IsNullOrEmpty(searchDir) && Directory.Exists(searchDir);
        }
        catch (Exception ex) when (IsIgnoredFileSystemException(ex))
        {
        }

        if (dirExists)
        {
            try
            {
                var dirInfo = new DirectoryInfo(searchDir);
                foreach (var info in dirInfo.EnumerateFiles(identity.WatcherFilter))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (TryParseFamilyMemberRotationIndex(info.Name, identity.BaseName, identity.Extension, out int rotIdx))
                    {
                        discovered[info.FullName] = (rotIdx, info);
                    }
                }
            }
            catch (Exception ex) when (IsIgnoredFileSystemException(ex))
            {
            }
        }
        else
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                string activeCandidatePath = ResolveRelativePath(identity.ActiveFilePath, currentDirectory);
                var activeInfo = new FileInfo(activeCandidatePath);
                if (activeInfo.Exists)
                {
                    discovered[activeInfo.FullName] = (0, activeInfo);
                }

                string trimmed = path!.Trim();
                if (!string.Equals(trimmed, identity.ActiveFilePath, StringComparison.OrdinalIgnoreCase))
                {
                    string requestedCandidatePath = ResolveRelativePath(trimmed, currentDirectory);
                    var requestedInfo = new FileInfo(requestedCandidatePath);
                    if (requestedInfo.Exists)
                    {
                        discovered[requestedInfo.FullName] = (identity.RequestedRotationIndex, requestedInfo);
                    }
                }
            }
            catch (Exception ex) when (IsIgnoredFileSystemException(ex))
            {
            }
        }

        if (discovered.Count == 0)
        {
            return new LogFileFamily(identity, [], []);
        }

        // Apply maxRotatedFiles cap BEFORE probing file headers over SMB to avoid redundant RPCs.
        var allDiscovered = discovered.Values.ToList();
        var activeRaw = allDiscovered.FirstOrDefault(x => x.RotationIndex == 0);
        IEnumerable<(int RotationIndex, FileInfo Info)> archivedCandidates = allDiscovered
            .Where(x => x.RotationIndex > 0)
            .OrderByDescending(x => TryGetLastWriteTimeUtcTicks(x.Info) / (TimeSpan.TicksPerSecond * 2))
            .ThenBy(x => x.RotationIndex);

        if (maxRotatedFiles.HasValue)
        {
            int cap = Math.Max(0, maxRotatedFiles.Value);
            archivedCandidates = archivedCandidates.Take(cap);
        }

        var selectedRaw = new List<(int RotationIndex, FileInfo Info)>();
        if (activeRaw.Info is not null)
        {
            selectedRaw.Add(activeRaw);
        }
        selectedRaw.AddRange(archivedCandidates);

        bool needTimestampProbe = includeFirstTimestamps && selectedRaw.Count > 1;
        var entries = new List<LogFileFamilyEntry>(selectedRaw.Count);

        foreach (var (rotIdx, info) in selectedRaw)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long length;
            DateTime lastWriteUtc;
            try
            {
                length = info.Length;
                lastWriteUtc = info.LastWriteTimeUtc;
            }
            catch (Exception ex) when (IsIgnoredFileSystemException(ex))
            {
                continue;
            }

            DateTime? firstTs = needTimestampProbe && length > 0
                ? TryReadFirstLogTimestamp(info.FullName, cancellationToken)
                : null;

            entries.Add(new LogFileFamilyEntry(
                info.FullName,
                rotIdx,
                lastWriteUtc,
                firstTs,
                length,
                Exists: true));
        }

        if (entries.Count == 0)
        {
            return new LogFileFamily(identity, [], []);
        }

        // Compute a calibrated per-entry key so an untimestamped or 0-byte archive never disables timestamp sorting
        // for valid timestamped archives while preserving a strict weak ordering across mixed entries.
        long medianOffsetTicks = ComputeMedianArchiveOffsetTicks(entries, includeFirstTimestamps, out bool hasTimestampedArchive);

        var oldestToNewest = entries
            .OrderBy(e => e.RotationIndex == 0 ? 1 : 0)
            .ThenBy(e => ComputeEffectiveSortTicks(e, hasTimestampedArchive, medianOffsetTicks))
            .ThenBy(e => e.LastWriteTimeUtc.Ticks / (TimeSpan.TicksPerSecond * 2))
            .ThenByDescending(e => e.RotationIndex)
            .ToList();

        var newestToOldest = new List<LogFileFamilyEntry>(oldestToNewest.Count);
        var activeEntry = oldestToNewest.FirstOrDefault(e => e.RotationIndex == 0);
        if (activeEntry is not null)
        {
            newestToOldest.Add(activeEntry);
        }

        newestToOldest.AddRange(oldestToNewest
            .Where(e => e.RotationIndex > 0)
            .Reverse());

        return new LogFileFamily(identity, oldestToNewest, newestToOldest);
    }

    public static bool TryParseFamilyMemberRotationIndex(
        string? fileName,
        string baseName,
        string extension,
        out int rotationIndex)
    {
        rotationIndex = -1;
        if (string.IsNullOrEmpty(fileName) || string.IsNullOrEmpty(baseName))
            return false;

        int minLen = baseName.Length + extension.Length;
        if (fileName.Length < minLen ||
            !fileName.StartsWith(baseName, StringComparison.OrdinalIgnoreCase) ||
            !fileName.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        ReadOnlySpan<char> middle = fileName.AsSpan(baseName.Length, fileName.Length - baseName.Length - extension.Length);
        if (middle.IsEmpty)
        {
            rotationIndex = 0;
            return true;
        }

        if (middle.Length >= 2 &&
            middle.Length <= 4 &&
            middle[0] == '.' &&
            int.TryParse(middle[1..], NumberStyles.None, CultureInfo.InvariantCulture, out int n) &&
            n is >= 1 and <= MaxRotationIndex)
        {
            rotationIndex = n;
            return true;
        }

        return false;
    }

    public static DateTime? TryReadFirstLogTimestamp(string filePath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return null;

        byte[]? byteBuf = null;
        char[]? charBuf = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var fs = FileIoRetryHelper.OpenSharedReadStreamWithRetry(
                filePath,
                FileShare.ReadWrite | FileShare.Delete,
                InitialHeaderProbeBytes,
                FileOptions.SequentialScan,
                cancellationToken: cancellationToken);

            int maxToRead = (int)Math.Min(MaxHeaderProbeBytes, fs.Length);
            if (maxToRead <= 0)
                return null;

            int targetLimit = Math.Min(InitialHeaderProbeBytes, maxToRead);
            byteBuf = ArrayPool<byte>.Shared.Rent(targetLimit);

            int totalRead = 0;
            while (true)
            {
                bool eof = false;
                while (totalRead < targetLimit)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int n = fs.Read(byteBuf, totalRead, targetLimit - totalRead);
                    if (n <= 0)
                    {
                        eof = true;
                        break;
                    }

                    totalRead += n;
                }

                if (totalRead <= 0)
                    return null;

                int requiredChars = Encoding.UTF8.GetMaxCharCount(totalRead);
                if (charBuf is null || charBuf.Length < requiredChars)
                {
                    if (charBuf is not null)
                        ArrayPool<char>.Shared.Return(charBuf);
                    charBuf = ArrayPool<char>.Shared.Rent(requiredChars);
                }

                int charCount = Encoding.UTF8.GetChars(byteBuf.AsSpan(0, totalRead), charBuf);
                if (TryParseFirstTimestamp(charBuf.AsSpan(0, charCount), out DateTime parsed))
                    return parsed;

                if (eof || targetLimit >= maxToRead)
                    return null;

                int nextLimit = Math.Min(maxToRead, targetLimit * 2);
                if (byteBuf.Length < nextLimit)
                {
                    byte[] expanded = ArrayPool<byte>.Shared.Rent(maxToRead);
                    byteBuf.AsSpan(0, totalRead).CopyTo(expanded);
                    ArrayPool<byte>.Shared.Return(byteBuf);
                    byteBuf = expanded;
                }

                targetLimit = nextLimit;
            }
        }
        catch (Exception ex) when (IsIgnoredFileSystemException(ex) || ex is RegexMatchTimeoutException)
        {
        }
        finally
        {
            if (byteBuf is not null)
                ArrayPool<byte>.Shared.Return(byteBuf);
            if (charBuf is not null)
                ArrayPool<char>.Shared.Return(charBuf);
        }

        return null;
    }

    private static bool TryParseFirstTimestamp(ReadOnlySpan<char> headSpan, out DateTime parsed)
    {
        foreach (ValueMatch match in LogTimestampPrefixRegex().EnumerateMatches(headSpan))
        {
            ReadOnlySpan<char> tokenSpan = headSpan.Slice(match.Index, match.Length);
            if (tokenSpan.Length > 2 &&
                DateTime.TryParse(tokenSpan[1..^1], CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed))
            {
                return true;
            }
        }

        parsed = default;
        return false;
    }

    private static string ResolveSearchDirectory(string identityDirectory, string? currentDirectory)
    {
        if (string.IsNullOrEmpty(identityDirectory))
            return currentDirectory ?? string.Empty;

        if (!Path.IsPathRooted(identityDirectory) && !string.IsNullOrEmpty(currentDirectory))
            return Path.Combine(currentDirectory, identityDirectory);

        return identityDirectory;
    }

    private static string ResolveRelativePath(string path, string? currentDirectory)
    {
        if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(currentDirectory))
            return path;

        return Path.IsPathRooted(path) ? path : Path.Combine(currentDirectory, path);
    }

    private static long TryGetLastWriteTimeUtcTicks(FileInfo info)
    {
        try
        {
            return info.LastWriteTimeUtc.Ticks;
        }
        catch (Exception ex) when (IsIgnoredFileSystemException(ex))
        {
            return 0L;
        }
    }

    private static long ComputeMedianArchiveOffsetTicks(
        List<LogFileFamilyEntry> entries,
        bool includeFirstTimestamps,
        out bool hasTimestampedArchive)
    {
        hasTimestampedArchive = false;
        if (!includeFirstTimestamps)
            return 0L;

        List<long>? offsets = null;
        foreach (var entry in entries)
        {
            if (entry.RotationIndex > 0 && entry.FirstLogTimestamp is { } firstTs)
            {
                offsets ??= [];
                offsets.Add(firstTs.Ticks - entry.LastWriteTimeUtc.ToLocalTime().Ticks);
            }
        }

        if (offsets is null || offsets.Count == 0)
            return 0L;

        hasTimestampedArchive = true;
        offsets.Sort();
        int mid = offsets.Count / 2;
        if ((offsets.Count & 1) == 1)
            return offsets[mid];

        long lower = offsets[mid - 1];
        long upper = offsets[mid];
        return lower + ((upper - lower) / 2);
    }

    private static long ComputeEffectiveSortTicks(
        LogFileFamilyEntry entry,
        bool hasTimestampedArchive,
        long medianOffsetTicks)
    {
        if (!hasTimestampedArchive || entry.RotationIndex == 0)
            return 0L;

        if (entry.FirstLogTimestamp is { } firstTs)
            return firstTs.Ticks;

        return entry.LastWriteTimeUtc.ToLocalTime().Ticks + medianOffsetTicks;
    }

    private static bool IsIgnoredFileSystemException(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or SecurityException;
}

