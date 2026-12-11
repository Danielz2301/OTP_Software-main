using System.Buffers;
using System.Text;
using OTPSoftware.Core.Helpers;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;

namespace OTPSoftware.Core.Services;

public sealed partial class LogTailReaderService
{
    public void ReadLogFamilyLinesFromStart(
        LogTailState state,
        Action<IReadOnlyList<string>, string> onChunkLines,
        long chunkBytes = 4 * 1024 * 1024,
        Action? onProgress = null,
        CancellationToken cancellationToken = default) =>
        ReadLogFamilyLinesFromStart(
            state,
            onChunkLines,
            chunkBytes,
            startTime: null,
            endTime: null,
            utf8LineContainsFilter: ReadOnlyMemory<byte>.Empty,
            onProgress: onProgress,
            cancellationToken: cancellationToken);

    public void ReadLogFamilyLinesFromStart(
        LogTailState state,
        Action<IReadOnlyList<string>, string> onChunkLines,
        long chunkBytes,
        DateTime? startTime,
        DateTime? endTime,
        ReadOnlyMemory<byte> utf8LineContainsFilter,
        Action? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(onChunkLines);
        cancellationToken.ThrowIfCancellationRequested();

        var workingState = new LogTailState
        {
            Path = state.Path,
            Source = state.Source,
            NextIndex = state.NextIndex,
            LastErrorWasNetworkIo = false
        };

        var family = LogFileFamilyHelper.ResolveLogFileFamily(
            workingState.Path,
            maxRotatedFiles: null,
            includeFirstTimestamps: true,
            cancellationToken: cancellationToken);
        if (family is not null && !string.IsNullOrEmpty(family.Identity.ActiveFilePath))
        {
            workingState.Path = family.Identity.ActiveFilePath;
        }

        var orderedEntries = family?.OldestToNewest ?? [];
        if (orderedEntries.Count == 0)
        {
            ReadSingleFileLinesFromStart(
                workingState,
                chunkBytes,
                flushIncompleteEofLine: false,
                onChunkLines,
                utf8LineContainsFilter,
                onProgress,
                pinnedStream: null,
                cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (workingState.Initialized && string.IsNullOrEmpty(workingState.ErrorText))
            {
                workingState.LoadedTotalBytes += workingState.FileLength;
                workingState.LoadedFilesCount++;
                onProgress?.Invoke();
            }
            CommitTailState(state, workingState);
            return;
        }

        bool hasDateFilter = startTime.HasValue || endTime.HasValue;
        bool hasMonotonicTimestamps = false;
        bool activeHandled = false;
        List<PinnedFamilyEntry>? pinnedEntries = null;

        try
        {
            pinnedEntries = OpenPinnedFamilyEntries(
                workingState.Path,
                family!,
                entries =>
                {
                    hasMonotonicTimestamps = hasDateFilter && HasMonotonicFirstTimestamps(entries);
                    var flags = new bool[entries.Count];
                    for (int idx = 0; idx < entries.Count; idx++)
                    {
                        flags[idx] = !hasDateFilter ||
                            ShouldReadEntryForTimeWindow(entries, idx, hasMonotonicTimestamps, startTime, endTime, UnloadPruneMargin);
                    }
                    return flags;
                },
                cancellationToken,
                out family);

            if (family is not null && !string.IsNullOrEmpty(family.Identity.ActiveFilePath))
            {
                workingState.Path = family.Identity.ActiveFilePath;
            }

            foreach (var pinned in pinnedEntries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var entry = pinned.Entry;

                if (entry.RotationIndex > 0)
                {
                    if (!pinned.ShouldRead)
                    {
                        continue;
                    }

                    if (!string.IsNullOrEmpty(pinned.OpenError))
                    {
                        MergeErrorState(workingState, pinned.OpenError, pinned.OpenErrorWasNetworkIo);
                        continue;
                    }

                    var archiveState = new LogTailState
                    {
                        Path = entry.Path,
                        Source = workingState.Source
                    };

                    ReadSingleFileLinesFromStart(
                        archiveState,
                        chunkBytes,
                        flushIncompleteEofLine: true,
                        onChunkLines,
                        utf8LineContainsFilter,
                        onProgress,
                        pinnedStream: pinned.Stream,
                        cancellationToken);

                    if (string.IsNullOrEmpty(archiveState.ErrorText) && archiveState.Initialized)
                    {
                        workingState.LoadedTotalBytes += archiveState.FileLength;
                        workingState.LoadedFilesCount++;
                        onProgress?.Invoke();
                    }
                    else if (!string.IsNullOrEmpty(archiveState.ErrorText))
                    {
                        MergeErrorState(workingState, archiveState.ErrorText, archiveState.LastErrorWasNetworkIo);
                    }
                }
                else
                {
                    activeHandled = true;
                    if (pinned.ShouldRead)
                    {
                        if (!string.IsNullOrEmpty(pinned.OpenError))
                        {
                            MergeErrorState(workingState, pinned.OpenError, pinned.OpenErrorWasNetworkIo);
                            continue;
                        }

                        workingState.Offset = 0;
                        workingState.FileLength = 0;
                        workingState.Initialized = false;
                        workingState.PendingLineBuffer.Clear();
                        string? archiveError = workingState.ErrorText;
                        bool archiveErrorWasNetworkIo = workingState.LastErrorWasNetworkIo;

                        ReadSingleFileLinesFromStart(
                            workingState,
                            chunkBytes,
                            flushIncompleteEofLine: false,
                            onChunkLines,
                            utf8LineContainsFilter,
                            onProgress,
                            pinnedStream: pinned.Stream,
                            cancellationToken);
                        bool activeReadOk = string.IsNullOrEmpty(workingState.ErrorText) && workingState.Initialized;
                        MergeErrorState(workingState, archiveError, archiveErrorWasNetworkIo);
                        if (activeReadOk)
                        {
                            workingState.LoadedTotalBytes += workingState.FileLength;
                            workingState.LoadedFilesCount++;
                            onProgress?.Invoke();
                        }
                    }
                    else
                    {
                        AnchorStateAtActiveTail(workingState, cancellationToken);
                    }
                }
            }
        }
        finally
        {
            DisposePinnedFamilyEntries(pinnedEntries);
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (!activeHandled)
        {
            if (File.Exists(workingState.Path))
            {
                if (hasDateFilter && hasMonotonicTimestamps &&
                    LogFileFamilyHelper.TryReadFirstLogTimestamp(workingState.Path, cancellationToken) is { } activeFirstTs &&
                    endTime.HasValue && activeFirstTs > endTime.Value + UnloadPruneMargin)
                {
                    AnchorStateAtActiveTail(workingState, cancellationToken);
                }
                else
                {
                    workingState.Offset = 0;
                    workingState.FileLength = 0;
                    workingState.Initialized = false;
                    workingState.PendingLineBuffer.Clear();
                    string? archiveError = workingState.ErrorText;
                    bool archiveErrorWasNetworkIo = workingState.LastErrorWasNetworkIo;

                    ReadSingleFileLinesFromStart(
                        workingState,
                        chunkBytes,
                        flushIncompleteEofLine: false,
                        onChunkLines,
                        utf8LineContainsFilter,
                        onProgress,
                        pinnedStream: null,
                        cancellationToken);
                    MergeErrorState(workingState, archiveError, archiveErrorWasNetworkIo);
                    if (workingState.Initialized)
                    {
                        workingState.LoadedTotalBytes += workingState.FileLength;
                        workingState.LoadedFilesCount++;
                        onProgress?.Invoke();
                    }
                }
            }
            else if (workingState.LoadedFilesCount > 0 || (hasDateFilter && orderedEntries.Count > 0))
            {
                AnchorMissingActiveStateAtZero(workingState);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        CommitTailState(state, workingState);
    }

    private static void ResetSafeCheckpoint(LogTailState state)
    {
        state.SafeCheckpointOffset = 0;
        state.SafeCheckpointTailSampleLength = 0;
        state.SafeCheckpointTailFingerprint = 0;
    }

    private static void AnchorMissingActiveStateAtZero(LogTailState state)
    {
        state.Offset = 0;
        state.FileLength = 0;
        state.HeadSampleLength = 0;
        state.HeadFingerprint = 0;
        state.FirstLineFingerprint = string.Empty;
        state.TailSampleLength = 0;
        state.TailFingerprint = 0;
        ResetSafeCheckpoint(state);
        state.CreationUtc = null;
        state.PendingLineBuffer.Clear();
        state.InBlock = false;
        state.BlockLines.Clear();
        state.Initialized = true;
    }

    private readonly record struct OpenedIdentity(
        FileStream Stream,
        int HeadLen,
        ulong HeadFp,
        string FirstLine,
        DateTime CreationUtc);

    private static readonly DateTime ZeroFileTimeUtc = DateTime.FromFileTimeUtc(0);

    private static bool HasRotationCollision(
        List<OpenedIdentity> seenIdentities,
        FileStream currentStream,
        int headLen,
        ulong headFp,
        string firstLine,
        DateTime created)
    {
        for (int i = 0; i < seenIdentities.Count; i++)
        {
            var existing = seenIdentities[i];
            if (!string.IsNullOrEmpty(existing.FirstLine) &&
                !string.IsNullOrEmpty(firstLine) &&
                !string.Equals(existing.FirstLine, firstLine, StringComparison.Ordinal))
            {
                continue;
            }

            // Re-check the live handle's CreationUtc when cached CreationUtc differs: Windows NTFS
            // filesystem tunneling during rapid log rotation can update a moved file's CreationUtc.
            if (existing.CreationUtc != created &&
                (created == ZeroFileTimeUtc || File.GetCreationTimeUtc(existing.Stream.SafeFileHandle) != created))
            {
                continue;
            }

            if (existing.HeadLen == headLen)
            {
                if (!string.Equals(existing.FirstLine, firstLine, StringComparison.Ordinal))
                {
                    continue;
                }

                if (existing.HeadFp == headFp)
                {
                    return true;
                }

                continue;
            }

            int minLen = Math.Min(existing.HeadLen, headLen);
            if (minLen <= 0)
            {
                continue;
            }

            ulong existingPrefixFp = existing.HeadLen == minLen
                ? existing.HeadFp
                : ComputeRegionFingerprint(existing.Stream, 0, minLen);
            ulong currentPrefixFp = headLen == minLen
                ? headFp
                : ComputeRegionFingerprint(currentStream, 0, minLen);

            if (existing.HeadLen != minLen)
            {
                existing.Stream.Seek(0, SeekOrigin.Begin);
            }
            if (headLen != minLen)
            {
                currentStream.Seek(0, SeekOrigin.Begin);
            }

            if (existingPrefixFp == currentPrefixFp)
            {
                return true;
            }
        }

        return false;
    }

    internal static List<PinnedFamilyEntry> OpenPinnedFamilyEntries(
        string logPath,
        LogFileFamily initialFamily,
        Func<IReadOnlyList<LogFileFamilyEntry>, bool[]> computeShouldRead,
        CancellationToken cancellationToken,
        out LogFileFamily? resolvedFamily)
    {
        resolvedFamily = initialFamily;
        var entries = initialFamily.OldestToNewest;

        for (int attempt = 0; attempt < MaxPinAttempts; attempt++)
        {
            if (attempt > 0)
            {
                var reResolved = LogFileFamilyHelper.ResolveLogFileFamily(
                    logPath,
                    includeFirstTimestamps: true,
                    cancellationToken: cancellationToken);
                if (reResolved is not null)
                {
                    resolvedFamily = reResolved;
                    entries = reResolved.OldestToNewest;
                }
            }

            bool[] shouldReadFlags = computeShouldRead(entries);
            int selectedCount = 0;
            for (int i = 0; i < entries.Count; i++)
            {
                if (shouldReadFlags[i])
                {
                    selectedCount++;
                }
            }

            if (selectedCount > MaxPinnedFamilyHandles)
            {
                var unpinned = new List<PinnedFamilyEntry>(entries.Count);
                for (int i = 0; i < entries.Count; i++)
                {
                    unpinned.Add(new PinnedFamilyEntry(entries[i], shouldReadFlags[i], Stream: null, OpenError: null));
                }
                return unpinned;
            }

            var pinned = new PinnedFamilyEntry?[entries.Count];
            var seenIdentities = new List<OpenedIdentity>();
            bool rotationCollisionDetected = false;

            try
            {
                // Open newest -> oldest so an active-to-.1 rename keeps existing handle pinned cleanly,
                // and any rename racing between two opens surfaces as a duplicate fingerprint to trigger retry/dedup.
                for (int i = entries.Count - 1; i >= 0; i--)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var entry = entries[i];
                    if (!shouldReadFlags[i])
                    {
                        pinned[i] = new PinnedFamilyEntry(entry, ShouldRead: false, Stream: null, OpenError: null);
                        continue;
                    }

                    FileStream? fs = null;
                    try
                    {
                        fs = FileIoRetryHelper.OpenSharedReadStreamWithRetry(
                            entry.Path,
                            FileShare.ReadWrite | FileShare.Delete,
                            4096,
                            FileOptions.SequentialScan,
                            cancellationToken: cancellationToken);

                        long len = fs.Length;
                        ProbeHeadSampleAndFirstLine(
                            fs,
                            len,
                            HeadFingerprintBytes,
                            includeFirstLine: true,
                            out int headLen,
                            out ulong headFp,
                            out string firstLine);
                        DateTime created = File.GetCreationTimeUtc(fs.SafeFileHandle);

                        if (headLen > 0 && HasRotationCollision(seenIdentities, fs, headLen, headFp, firstLine, created))
                        {
                            fs.Dispose();
                            fs = null;

                            if (attempt < MaxPinAttempts - 1)
                            {
                                rotationCollisionDetected = true;
                                break;
                            }

                            // Final attempt: dispose and skip the colliding duplicate entry instead of returning [].
                            continue;
                        }

                        fs.Seek(0, SeekOrigin.Begin);
                        if (headLen > 0)
                        {
                            seenIdentities.Add(new OpenedIdentity(fs, headLen, headFp, firstLine, created));
                        }

                        pinned[i] = new PinnedFamilyEntry(entry, ShouldRead: true, Stream: fs, OpenError: null);
                        fs = null;
                    }
                    catch (OperationCanceledException)
                    {
                        fs?.Dispose();
                        throw;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        fs?.Dispose();
                        pinned[i] = new PinnedFamilyEntry(
                            entry,
                            ShouldRead: true,
                            Stream: null,
                            OpenError: ex.Message,
                            OpenErrorWasNetworkIo: IsSmbNetworkIoError(ex));
                    }

                    if (pinned[i]?.Stream is not null)
                    {
                        OnPinnedEntryOpenedForTest?.Invoke(attempt, entry.RotationIndex);
                    }
                }

                if (!rotationCollisionDetected)
                {
                    var result = new List<PinnedFamilyEntry>(entries.Count);
                    for (int i = 0; i < pinned.Length; i++)
                    {
                        if (pinned[i] is { } item)
                        {
                            result.Add(item);
                        }
                    }
                    return result;
                }

                DisposePinnedFamilyEntries(pinned);
            }
            catch
            {
                DisposePinnedFamilyEntries(pinned);
                throw;
            }
        }

        return [];
    }

    internal static void DisposePinnedFamilyEntries(IEnumerable<PinnedFamilyEntry?>? entries)
    {
        if (entries is null)
            return;

        foreach (var entry in entries)
        {
            entry?.Stream?.Dispose();
        }
    }

    private static void CommitTailState(LogTailState target, LogTailState source) =>
        target.CopyFrom(source);

    private void ReadSingleFileUnitsFromStart(
        LogTailState state,
        List<UnitRecord> units,
        long chunkBytes,
        bool flushIncompleteEofLine,
        DateTime? startTime = null,
        DateTime? endTime = null,
        Action? onProgress = null,
        FileStream? pinnedStream = null,
        CancellationToken cancellationToken = default)
    {
        state.ErrorText = null;
        state.LastErrorWasNetworkIo = false;
        state.Rotated = false;
        state.DrainedFilesCount = 0;

        bool filterByTime = startTime.HasValue || endTime.HasValue;
        var lines = new List<string>();
        var unitFilter = Utf8UnitLineFilter.Create(_parser is LogParserService, state);
        var chunkUnits = filterByTime ? new List<UnitRecord>() : null;
        int unitsStartCount = units.Count;
        long lineBatchBytes = chunkBytes > 0 ? Math.Min(chunkBytes, 512L * 1024L) : 512L * 1024L;

        FileStream? ownedStream = null;
        try
        {
            FileStream fs = pinnedStream ?? (ownedStream = FileIoRetryHelper.OpenSharedReadStreamWithRetry(
                state.Path,
                FileShare.ReadWrite | FileShare.Delete,
                4096,
                FileOptions.SequentialScan,
                cancellationToken: cancellationToken));
            if (fs.Position != 0)
            {
                fs.Seek(0, SeekOrigin.Begin);
            }

            long initialLength = fs.Length;
            DateTime created = File.GetCreationTimeUtc(fs.SafeFileHandle);
            long offset = 0;
            int guardHeadLen = (int)Math.Min(initialLength, (long)HeadFingerprintBytes);
            ulong guardHeadFp = guardHeadLen > 0 ? ComputeRegionFingerprint(fs, 0, guardHeadLen) : 0UL;
            long nextHeadGuardVerifyOffset = HeadGuardVerifyIntervalBytes;

            void ResetForTruncationOrOverwrite(long currentLen)
            {
                if (units.Count > unitsStartCount)
                {
                    units.RemoveRange(unitsStartCount, units.Count - unitsStartCount);
                }
                state.PendingLineBuffer.Clear();
                state.InBlock = false;
                state.BlockLines.Clear();
                unitFilter.ResetBlock();
                unitFilter.SafeOffset = 0;
                state.Offset = 0;
                ResetSafeCheckpoint(state);
                state.FileLength = currentLen;
                state.Initialized = false;
                state.ErrorText = "Log file was truncated or overwritten while reading.";
                state.LastErrorWasNetworkIo = false;
            }

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                long currentLength = fs.Length;
                if (offset > 0)
                {
                    bool truncated = currentLength < offset;
                    bool headChanged = false;
                    if (!truncated && guardHeadLen > 0 && offset >= nextHeadGuardVerifyOffset)
                    {
                        headChanged = ComputeRegionFingerprint(fs, 0, guardHeadLen) != guardHeadFp;
                        nextHeadGuardVerifyOffset = offset + HeadGuardVerifyIntervalBytes;
                    }

                    if (truncated || headChanged)
                    {
                        ResetForTruncationOrOverwrite(currentLength);
                        return;
                    }
                }

                if (offset >= currentLength)
                {
                    break;
                }

                lines.Clear();
                long before = offset;
                offset = ReadStreamLines(
                    fs,
                    offset,
                    currentLength,
                    lineBatchBytes,
                    state.PendingLineBuffer,
                    lines,
                    ref unitFilter,
                    flushIncompleteEofLine: flushIncompleteEofLine,
                    onProgress: onProgress,
                    cancellationToken: cancellationToken);

                if (lines.Count > 0)
                {
                    if (chunkUnits is not null)
                    {
                        chunkUnits.Clear();
                        ConvertLogLinesToUnitsCore(state, lines, chunkUnits, cancellationToken);
                        foreach (var u in chunkUnits)
                        {
                            if (MatchesLoadTimeWindow(u, startTime, endTime))
                            {
                                units.Add(u);
                            }
                        }
                    }
                    else
                    {
                        ConvertLogLinesToUnitsCore(state, lines, units, cancellationToken);
                    }
                }

                if (offset > before)
                {
                    onProgress?.Invoke();
                }
                else
                {
                    break;
                }
            }

            long finalLength = fs.Length;
            if (offset > 0 &&
                (finalLength < offset || (guardHeadLen > 0 && ComputeRegionFingerprint(fs, 0, guardHeadLen) != guardHeadFp)))
            {
                ResetForTruncationOrOverwrite(finalLength);
                return;
            }

            state.SafeCheckpointOffset = !flushIncompleteEofLine
                ? unitFilter.ResolveSafeCheckpointOffset(offset, state.PendingLineBuffer)
                : 0;
            CaptureFingerprints(fs, finalLength, offset, state);
            state.Offset = offset;
            state.FileLength = finalLength;
            state.CreationUtc = created;
            state.Initialized = true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (units.Count > unitsStartCount)
            {
                units.RemoveRange(unitsStartCount, units.Count - unitsStartCount);
            }
            state.InBlock = false;
            state.BlockLines.Clear();
            state.Initialized = false;
            state.ErrorText = ex.Message;
            state.LastErrorWasNetworkIo = IsSmbNetworkIoError(ex);
        }
        finally
        {
            ownedStream?.Dispose();
        }
    }

    private static void ReadSingleFileLinesFromStart(
        LogTailState state,
        long chunkBytes,
        bool flushIncompleteEofLine,
        Action<IReadOnlyList<string>, string> onChunkLines,
        ReadOnlyMemory<byte> utf8LineContainsFilter,
        Action? onProgress,
        FileStream? pinnedStream,
        CancellationToken cancellationToken)
    {
        state.ErrorText = null;
        state.LastErrorWasNetworkIo = false;
        state.Rotated = false;
        state.DrainedFilesCount = 0;

        var lines = new List<string>();
        var lineFilter = Utf8UnitLineFilter.CreateLineContainsFilter(utf8LineContainsFilter);
        long lineBatchBytes = chunkBytes > 0 ? chunkBytes : 4L * 1024L * 1024L;

        FileStream? ownedStream = null;
        try
        {
            FileStream fs = pinnedStream ?? (ownedStream = FileIoRetryHelper.OpenSharedReadStreamWithRetry(
                state.Path,
                FileShare.ReadWrite | FileShare.Delete,
                4096,
                FileOptions.SequentialScan,
                cancellationToken: cancellationToken));
            if (fs.Position != 0)
            {
                fs.Seek(0, SeekOrigin.Begin);
            }

            long initialLength = fs.Length;
            DateTime created = File.GetCreationTimeUtc(fs.SafeFileHandle);
            long offset = 0;
            int guardHeadLen = (int)Math.Min(initialLength, (long)HeadFingerprintBytes);
            ulong guardHeadFp = guardHeadLen > 0 ? ComputeRegionFingerprint(fs, 0, guardHeadLen) : 0UL;
            long nextHeadGuardVerifyOffset = HeadGuardVerifyIntervalBytes;

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                long currentLength = fs.Length;
                if (offset > 0)
                {
                    bool truncated = currentLength < offset;
                    bool headChanged = false;
                    if (!truncated && guardHeadLen > 0 && offset >= nextHeadGuardVerifyOffset)
                    {
                        headChanged = ComputeRegionFingerprint(fs, 0, guardHeadLen) != guardHeadFp;
                        nextHeadGuardVerifyOffset = offset + HeadGuardVerifyIntervalBytes;
                    }

                    if (truncated || headChanged)
                    {
                        state.PendingLineBuffer.Clear();
                        state.Offset = 0;
                        ResetSafeCheckpoint(state);
                        state.FileLength = currentLength;
                        state.Initialized = false;
                        state.ErrorText = "Log file was truncated or overwritten while reading.";
                        state.LastErrorWasNetworkIo = false;
                        return;
                    }
                }

                if (offset >= currentLength)
                {
                    break;
                }

                lines.Clear();
                long before = offset;
                offset = ReadStreamLines(
                    fs,
                    offset,
                    currentLength,
                    lineBatchBytes,
                    state.PendingLineBuffer,
                    lines,
                    ref lineFilter,
                    flushIncompleteEofLine: flushIncompleteEofLine,
                    onProgress: onProgress,
                    cancellationToken: cancellationToken);

                if (lines.Count > 0)
                {
                    onChunkLines(lines, state.Path);
                }

                if (offset > before)
                {
                    onProgress?.Invoke();
                }
                else
                {
                    break;
                }
            }

            long finalLength = fs.Length;
            if (offset > 0 &&
                (finalLength < offset || (guardHeadLen > 0 && ComputeRegionFingerprint(fs, 0, guardHeadLen) != guardHeadFp)))
            {
                state.PendingLineBuffer.Clear();
                state.Offset = 0;
                ResetSafeCheckpoint(state);
                state.FileLength = finalLength;
                state.Initialized = false;
                state.ErrorText = "Log file was truncated or overwritten while reading.";
                state.LastErrorWasNetworkIo = false;
                return;
            }

            state.SafeCheckpointOffset = !flushIncompleteEofLine
                ? lineFilter.ResolveSafeCheckpointOffset(offset, state.PendingLineBuffer)
                : 0;
            CaptureFingerprints(fs, finalLength, offset, state);
            state.Offset = offset;
            state.FileLength = finalLength;
            state.CreationUtc = created;
            state.Initialized = true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            state.Initialized = false;
            state.ErrorText = ex.Message;
            state.LastErrorWasNetworkIo = IsSmbNetworkIoError(ex);
        }
        finally
        {
            ownedStream?.Dispose();
        }
    }

    private static bool MatchesLoadTimeWindow(UnitRecord unit, DateTime? startTime, DateTime? endTime)
    {
        if (!startTime.HasValue && !endTime.HasValue)
            return true;

        if (unit.Timestamp is not { } ts)
            return false;

        if (startTime.HasValue && ts < startTime.Value)
            return false;

        if (endTime.HasValue && ts > endTime.Value)
            return false;

        return true;
    }

    private static bool HasMonotonicFirstTimestamps(IReadOnlyList<LogFileFamilyEntry> orderedEntries)
    {
        DateTime? prev = null;
        int timestampedCount = 0;
        foreach (var entry in orderedEntries)
        {
            if (entry.FirstLogTimestamp is not { } ts)
            {
                // Require timestamps on all non-empty archives before relying on file-level skipping
                if (entry.RotationIndex > 0 && entry.Length > 0)
                    return false;
                continue;
            }

            timestampedCount++;
            if (prev.HasValue && ts < prev.Value)
                return false;

            prev = ts;
        }

        return timestampedCount > 0;
    }

    private static bool ShouldReadEntryForTimeWindow(
        IReadOnlyList<LogFileFamilyEntry> orderedEntries,
        int index,
        bool hasMonotonicTimestamps,
        DateTime? startTime,
        DateTime? endTime,
        TimeSpan? pruneMargin = null)
    {
        if (!hasMonotonicTimestamps)
            return true;

        TimeSpan effectiveMargin = pruneMargin ?? LoadPruneMargin;
        var entry = orderedEntries[index];
        if (endTime.HasValue &&
            entry.FirstLogTimestamp is { } firstTs &&
            firstTs > endTime.Value + effectiveMargin)
        {
            return false;
        }

        if (startTime.HasValue &&
            index + 1 < orderedEntries.Count &&
            orderedEntries[index + 1].FirstLogTimestamp is { } nextFirstTs &&
            nextFirstTs < startTime.Value - effectiveMargin)
        {
            return false;
        }

        return true;
    }

    private static void AnchorStateAtActiveTail(LogTailState state, CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var fs = FileIoRetryHelper.OpenSharedReadStreamWithRetry(
                state.Path,
                FileShare.ReadWrite | FileShare.Delete,
                4096,
                FileOptions.SequentialScan,
                cancellationToken: cancellationToken);
            long length = fs.Length;
            DateTime created = File.GetCreationTimeUtc(fs.SafeFileHandle);
            long offset = AlignSkipOffsetToNewline(fs, length);
            state.SafeCheckpointOffset = offset;
            CaptureFingerprints(fs, length, offset, state);

            state.Offset = offset;
            state.FileLength = length;
            state.CreationUtc = created;
            state.PendingLineBuffer.Clear();
            state.Initialized = true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            state.ErrorText ??= ex.Message;
            state.LastErrorWasNetworkIo |= IsSmbNetworkIoError(ex);
        }
    }

    private static long AlignSkipOffsetToNewline(FileStream fs, long length)
    {
        long offset = length;
        int back = (int)Math.Min((long)AlignWindowBytes, length);
        if (back <= 0)
            return offset;

        fs.Seek(length - back, SeekOrigin.Begin);
        byte[] tailBuf = ArrayPool<byte>.Shared.Rent(back);
        try
        {
            int got = ReadExactUpTo(fs, tailBuf, back);
            if (got > 0)
            {
                int lf = Array.LastIndexOf(tailBuf, (byte)10, got - 1);
                if (lf >= 0)
                {
                    offset = (length - back) + lf + 1;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(tailBuf);
        }

        return offset;
    }

    private static bool DetectFileRotated(FileStream fs, long length, DateTime created, LogTailState state)
    {
        long offset = state.Offset;
        bool truncatedBelowHead = state.HeadSampleLength > 0 && length < state.HeadSampleLength;
        if (length < offset || truncatedBelowHead)
            return true;

        if (state.CreationUtc.HasValue && created != state.CreationUtc.Value)
            return true;

        bool checkHeadFp = state.HeadSampleLength > 0 && length >= state.HeadSampleLength;
        bool checkFirstLine = !string.IsNullOrEmpty(state.FirstLineFingerprint);
        if (checkHeadFp || checkFirstLine)
        {
            int fpTargetLen = checkHeadFp ? state.HeadSampleLength : 0;
            ProbeHeadSampleAndFirstLine(
                fs,
                length,
                fpTargetLen,
                includeFirstLine: checkFirstLine,
                out int sampledLen,
                out ulong headFingerprint,
                out string currentFirstLine);

            if (checkHeadFp && sampledLen >= state.HeadSampleLength && headFingerprint != state.HeadFingerprint)
                return true;

            if (checkFirstLine &&
                !string.IsNullOrEmpty(currentFirstLine) &&
                !string.Equals(currentFirstLine, state.FirstLineFingerprint, StringComparison.Ordinal))
            {
                return true;
            }
        }

        if (state.TailSampleLength > 0 &&
            offset >= state.TailSampleLength &&
            length >= offset)
        {
            ulong tailFingerprint = ComputeRegionFingerprint(fs, offset - state.TailSampleLength, state.TailSampleLength);
            if (tailFingerprint != state.TailFingerprint)
                return true;
        }

        return false;
    }

    private static int DrainRotatedArchives(
        LogTailState state,
        List<string> lines,
        long previousOffset,
        int prevHeadLen,
        ulong prevHeadFp,
        string prevFirstLine,
        int prevTailLen,
        ulong prevTailFp,
        DateTime? prevCreationUtc,
        ref long remainingBytes,
        bool hasMaxBytes,
        ref Utf8UnitLineFilter unitFilter,
        Action? onProgress,
        Action<IReadOnlyList<string>>? onBatchLines,
        CancellationToken cancellationToken,
        out bool drainCompleted,
        out bool hadTransientAccessError,
        out string? errorText,
        out bool errorWasNetworkIo)
    {
        drainCompleted = true;
        hadTransientAccessError = false;
        errorText = null;
        errorWasNetworkIo = false;
        bool canMatchByCreationUtc = prevHeadLen <= 0 && previousOffset == 0 && prevCreationUtc.HasValue;
        if (prevHeadLen <= 0 && !canMatchByCreationUtc)
            return 0;

        cancellationToken.ThrowIfCancellationRequested();

        var family = LogFileFamilyHelper.ResolveLogFileFamily(
            state.Path,
            maxRotatedFiles: MaxPinnedFamilyHandles,
            includeFirstTimestamps: false,
            cancellationToken: cancellationToken);
        if (family is null || family.NewestToOldest.Count == 0)
            return 0;

        var archivedNewestFirst = family.NewestToOldest
            .Where(e => e.RotationIndex > 0)
            .ToList();

        if (archivedNewestFirst.Count == 0)
            return 0;

        var openedArchives = new List<(int ArchivedIdx, FileStream Stream, long Length, ulong HeadFp, int HeadLen, string FirstLine, DateTime CreationUtc)>();
        int matchedIdx = -1;
        string? probeError = null;
        bool probeErrorWasNetworkIo = false;

        try
        {
            for (int i = 0; i < archivedNewestFirst.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                FileStream? afs = null;
                try
                {
                    afs = FileIoRetryHelper.OpenSharedReadStreamWithRetry(
                        archivedNewestFirst[i].Path,
                        FileShare.ReadWrite | FileShare.Delete,
                        4096,
                        FileOptions.SequentialScan,
                        cancellationToken: cancellationToken);

                    long archiveLength = afs.Length;
                    DateTime archiveCreatedUtc = File.GetCreationTimeUtc(afs.SafeFileHandle);
                    ProbeHeadSampleAndFirstLine(
                        afs,
                        archiveLength,
                        HeadFingerprintBytes,
                        includeFirstLine: true,
                        out int headLen,
                        out ulong headFp,
                        out string firstLine);

                    openedArchives.Add((i, afs, archiveLength, headFp, headLen, firstLine, archiveCreatedUtc));
                    afs = null; // Ownership transferred to openedArchives

                    var cur = openedArchives[^1];
                    if (MatchesOpenedRolloverSource(
                        cur.Stream,
                        cur.Length,
                        cur.HeadLen,
                        cur.HeadFp,
                        cur.FirstLine,
                        cur.CreationUtc,
                        previousOffset,
                        prevHeadLen,
                        prevHeadFp,
                        prevFirstLine,
                        prevTailLen,
                        prevTailFp,
                        prevCreationUtc))
                    {
                        matchedIdx = openedArchives.Count - 1;
                        break;
                    }
                }
                catch (FileNotFoundException ex)
                {
                    probeError ??= ex.Message;
                    afs?.Dispose();
                }
                catch (DirectoryNotFoundException ex)
                {
                    probeError ??= ex.Message;
                    afs?.Dispose();
                }
                catch (IOException ex)
                {
                    hadTransientAccessError = true;
                    probeError ??= ex.Message;
                    if (IsSmbNetworkIoError(ex))
                    {
                        probeErrorWasNetworkIo = true;
                    }
                    afs?.Dispose();
                }
                catch (UnauthorizedAccessException ex)
                {
                    hadTransientAccessError = true;
                    probeError ??= ex.Message;
                    afs?.Dispose();
                }
            }

            if (matchedIdx < 0)
            {
                errorText = probeError;
                errorWasNetworkIo = probeErrorWasNetworkIo;
                if (hadTransientAccessError)
                {
                    drainCompleted = false;
                }
                return 0;
            }

            int drainedCount = 0;
            int linesBeforeDrain = lines.Count;
            int linesAfterCompleted = linesBeforeDrain;
            Utf8UnitLineFilter filterAfterCompleted = unitFilter;
            int lastCompletedIdx = -1;
            long lastCompletedLen = 0;
            int expectedArchivedIdx = openedArchives[matchedIdx].ArchivedIdx;
            var seenArchives = new HashSet<(int HeadLen, ulong HeadFp, string FirstLine, long Length)>();

            for (int idx = matchedIdx; idx >= 0; idx--)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (archivedIdx, archiveFs, initialLength, headFp, headLen, firstLine, archiveCreatedUtc) = openedArchives[idx];
                if (archivedIdx != expectedArchivedIdx)
                {
                    // A newer archive between lastCompletedIdx and this archive failed to open/probe: pause before the gap.
                    hadTransientAccessError = true;
                    errorText ??= probeError ?? "Rotated archive could not be opened.";
                    errorWasNetworkIo |= probeErrorWasNetworkIo;
                    drainCompleted = false;
                    AnchorToLastCompletedArchive(
                        state, lines, openedArchives, drainedCount, lastCompletedIdx, lastCompletedLen,
                        linesBeforeDrain, linesAfterCompleted, filterAfterCompleted, ref unitFilter);
                    return drainedCount;
                }
                expectedArchivedIdx--;

                var identityKey = (headLen, headFp, firstLine, initialLength);
                if (!seenArchives.Add(identityKey))
                    continue;

                long startPos = idx == matchedIdx ? previousOffset : 0;
                if (idx != matchedIdx)
                {
                    state.PendingLineBuffer.Clear();
                }

                try
                {
                    long archiveLen = archiveFs.Length;
                    long endPos = startPos;
                    if (archiveLen > startPos)
                    {
                        long readLimit = hasMaxBytes ? remainingBytes : 0;
                        endPos = ReadStreamLines(
                            archiveFs,
                            startPos,
                            archiveLen,
                            readLimit,
                            state.PendingLineBuffer,
                            lines,
                            ref unitFilter,
                            flushIncompleteEofLine: true,
                            onProgress: onProgress,
                            onBatchLines: onBatchLines,
                            cancellationToken: cancellationToken);
                        if (hasMaxBytes)
                        {
                            remainingBytes = Math.Max(0, remainingBytes - Math.Max(0, endPos - startPos));
                        }
                    }

                    if (endPos < archiveLen || (idx > 0 && hasMaxBytes && remainingBytes <= 0))
                    {
                        drainedCount++;
                        // Mid-archive or multi-archive budget stop: anchor state here so next poll resumes cleanly.
                        ResetSafeCheckpoint(state);
                        CaptureFingerprints(archiveFs, archiveLen, endPos, state);
                        state.Offset = endPos;
                        state.FileLength = archiveLen;
                        state.CreationUtc = archiveCreatedUtc;
                        state.Initialized = true;
                        drainCompleted = false;
                        break;
                    }

                    drainedCount++;
                    lastCompletedIdx = idx;
                    lastCompletedLen = endPos;
                    linesAfterCompleted = lines.Count;
                    filterAfterCompleted = unitFilter;
                    onProgress?.Invoke();
                }
                catch (IOException ex)
                {
                    if (ex is not FileNotFoundException and not DirectoryNotFoundException)
                    {
                        hadTransientAccessError = true;
                    }
                    errorText ??= ex.Message;
                    if (IsSmbNetworkIoError(ex))
                    {
                        errorWasNetworkIo = true;
                    }
                    drainCompleted = false;
                    AnchorToLastCompletedArchive(
                        state, lines, openedArchives, drainedCount, lastCompletedIdx, lastCompletedLen,
                        linesBeforeDrain, linesAfterCompleted, filterAfterCompleted, ref unitFilter);
                    break;
                }
                catch (UnauthorizedAccessException ex)
                {
                    hadTransientAccessError = true;
                    errorText ??= ex.Message;
                    drainCompleted = false;
                    AnchorToLastCompletedArchive(
                        state, lines, openedArchives, drainedCount, lastCompletedIdx, lastCompletedLen,
                        linesBeforeDrain, linesAfterCompleted, filterAfterCompleted, ref unitFilter);
                    break;
                }
            }

            if (drainCompleted && openedArchives[0].ArchivedIdx > 0)
            {
                // A newer archive (e.g., *.1.log) failed to open/probe before reaching the active log.
                hadTransientAccessError = true;
                errorText ??= probeError ?? "Rotated archive could not be opened.";
                errorWasNetworkIo |= probeErrorWasNetworkIo;
                drainCompleted = false;
                AnchorToLastCompletedArchive(
                    state, lines, openedArchives, drainedCount, lastCompletedIdx, lastCompletedLen,
                    linesBeforeDrain, linesAfterCompleted, filterAfterCompleted, ref unitFilter);
            }

            return drainedCount;
        }
        finally
        {
            foreach (var item in openedArchives)
            {
                item.Stream.Dispose();
            }
        }
    }

    private static void AnchorToLastCompletedArchive(
        LogTailState state,
        List<string> lines,
        List<(int ArchivedIdx, FileStream Stream, long Length, ulong HeadFp, int HeadLen, string FirstLine, DateTime CreationUtc)> openedArchives,
        int drainedCount,
        int lastCompletedIdx,
        long lastCompletedLen,
        int linesBeforeDrain,
        int linesAfterCompleted,
        Utf8UnitLineFilter filterAfterCompleted,
        ref Utf8UnitLineFilter unitFilter)
    {
        if (drainedCount > 0 && lastCompletedIdx >= 0)
        {
            int safeTrimIdx = Math.Min(linesAfterCompleted, lines.Count);
            if (lines.Count > safeTrimIdx)
            {
                lines.RemoveRange(safeTrimIdx, lines.Count - safeTrimIdx);
            }
            unitFilter = filterAfterCompleted;
            state.PendingLineBuffer.Clear();
            var completed = openedArchives[lastCompletedIdx];
            ResetSafeCheckpoint(state);
            CaptureFingerprints(completed.Stream, lastCompletedLen, lastCompletedLen, state);
            state.Offset = lastCompletedLen;
            state.FileLength = lastCompletedLen;
            state.CreationUtc = completed.CreationUtc;
            state.Initialized = true;
        }
        else
        {
            int safeTrimIdx = Math.Min(linesBeforeDrain, lines.Count);
            if (lines.Count > safeTrimIdx)
            {
                lines.RemoveRange(safeTrimIdx, lines.Count - safeTrimIdx);
            }
        }
    }

    private static bool MatchesOpenedRolloverSource(
        FileStream afs,
        long archiveLength,
        int candidateHeadLen,
        ulong candidateHeadFp,
        string candidateFirstLine,
        DateTime archiveCreatedUtc,
        long previousOffset,
        int prevHeadLen,
        ulong prevHeadFp,
        string prevFirstLine,
        int prevTailLen,
        ulong prevTailFp,
        DateTime? prevCreationUtc)
    {
        if (prevHeadLen <= 0)
        {
            return previousOffset == 0 &&
                   prevCreationUtc.HasValue &&
                   archiveLength > 0 &&
                   archiveCreatedUtc == prevCreationUtc.Value;
        }

        if (archiveLength < previousOffset || archiveLength < prevHeadLen)
            return false;

        if (candidateHeadLen == prevHeadLen)
        {
            if (candidateHeadFp != prevHeadFp)
                return false;
        }
        else if (ComputeRegionFingerprint(afs, 0, prevHeadLen) != prevHeadFp)
        {
            return false;
        }

        if (!string.IsNullOrEmpty(prevFirstLine) &&
            !string.Equals(candidateFirstLine, prevFirstLine, StringComparison.Ordinal))
        {
            return false;
        }

        if (prevTailLen > 0 && previousOffset >= prevTailLen)
        {
            if (ComputeRegionFingerprint(afs, previousOffset - prevTailLen, prevTailLen) != prevTailFp)
                return false;
        }

        return true;
    }
}
