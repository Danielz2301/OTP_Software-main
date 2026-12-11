using System.Buffers;
using System.Text;
using OTPSoftware.Core.Helpers;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;

namespace OTPSoftware.Core.Services;

public sealed partial class LogTailReaderService(ILogParserService? parser = null) : ILogTailReaderService
{
    private const int AlignWindowBytes = 64 * 1024;
    private const int MaxChunkBytes = 4 * 1024 * 1024;
    private const int HeadFingerprintBytes = 4096;
    private const int TailFingerprintBytes = 256;
    private const int MaxFirstLineFingerprintChars = 512;
    private const int MaxPendingLineChars = 2 * 1024 * 1024;
    internal const int MaxRolloverDrainRetries = 3;
    private const int MaxPinnedFamilyHandles = 32;
    private const int MaxPinAttempts = 3;
    private const long HeadGuardVerifyIntervalBytes = 8L * 1024L * 1024L;

    private static readonly AsyncLocal<Action<int, int>?> s_onPinnedEntryOpenedForTest = new();

    internal static Action<int, int>? OnPinnedEntryOpenedForTest
    {
        get => s_onPinnedEntryOpenedForTest.Value;
        set => s_onPinnedEntryOpenedForTest.Value = value;
    }

    private readonly ILogParserService _parser = parser ?? new LogParserService();

    /// <summary>
    /// Classifies Win32 SMB/network <see cref="IOException"/> HRESULTs as unreachable-host network I/O errors,
    /// explicitly excluding ordinary missing-file/directory errors and transient sharing/lock violations.
    /// </summary>
    internal static bool IsSmbNetworkIoError(Exception? exception)
    {
        if (exception is null or FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }

        if (exception is not IOException ioEx)
        {
            return false;
        }

        return ioEx.HResult switch
        {
            unchecked((int)0x80070020) // ERROR_SHARING_VIOLATION
                or unchecked((int)0x80070021) // ERROR_LOCK_VIOLATION
                => false,
            unchecked((int)0x80070033) // ERROR_REM_NOT_LIST
                or unchecked((int)0x80070035) // ERROR_BAD_NETPATH
                or unchecked((int)0x80070036) // ERROR_NETWORK_BUSY
                or unchecked((int)0x80070037) // ERROR_DEV_NOT_EXIST
                or unchecked((int)0x8007003A) // ERROR_BAD_NET_RESP
                or unchecked((int)0x8007003B) // ERROR_UNEXP_NET_ERR
                or unchecked((int)0x80070040) // ERROR_NETNAME_DELETED
                or unchecked((int)0x80070041) // ERROR_NETWORK_ACCESS_DENIED
                or unchecked((int)0x80070043) // ERROR_BAD_NET_NAME
                or unchecked((int)0x80070047) // ERROR_REQ_NOT_ACCEP
                or unchecked((int)0x80070079) // ERROR_SEM_TIMEOUT
                or unchecked((int)0x800704B3) // ERROR_NO_NET_OR_BAD_PATH
                or unchecked((int)0x800704CF) // ERROR_NETWORK_UNREACHABLE
                or unchecked((int)0x800704D0) // ERROR_HOST_UNREACHABLE
                or unchecked((int)0x800704D4) // ERROR_CONNECTION_ABORTED
                or unchecked((int)0x800704E8) // ERROR_HOST_DOWN
                or unchecked((int)0x800705B4) // ERROR_TIMEOUT
                => true,
            _ => false
        };
    }

    public LogTailState CreateTailState(string path, string source = "")
    {
        return new LogTailState
        {
            Path = LogFileFamilyHelper.ResolveActiveLogPath(path),
            Source = source
        };
    }

    public void ReadLogTailLines(
        LogTailState state,
        List<string> lines,
        bool skipExisting = false,
        long maxBytes = 0,
        bool enableRolloverDrain = true)
    {
        Utf8UnitLineFilter noFilter = default;
        ReadLogTailLinesCore(state, lines, skipExisting, maxBytes, enableRolloverDrain, ref noFilter, CancellationToken.None);
    }

    public void ReadLogTailLines(
        LogTailState state,
        List<string> lines,
        bool skipExisting,
        long maxBytes,
        bool enableRolloverDrain,
        CancellationToken cancellationToken)
    {
        Utf8UnitLineFilter noFilter = default;
        ReadLogTailLinesCore(state, lines, skipExisting, maxBytes, enableRolloverDrain, ref noFilter, cancellationToken);
    }

    public void ReadLogTailLines(
        LogTailState state,
        List<string> lines,
        bool skipExisting,
        long maxBytes,
        bool enableRolloverDrain,
        ReadOnlyMemory<byte> utf8LineContainsFilter,
        CancellationToken cancellationToken = default)
    {
        var lineFilter = Utf8UnitLineFilter.CreateLineContainsFilter(utf8LineContainsFilter);
        ReadLogTailLinesCore(state, lines, skipExisting, maxBytes, enableRolloverDrain, ref lineFilter, onProgress: null, onBatchLines: null, cancellationToken);
    }

    public void ReadLogTailLines(
        LogTailState state,
        List<string> lines,
        bool skipExisting,
        long maxBytes,
        bool enableRolloverDrain,
        ReadOnlyMemory<byte> utf8LineContainsFilter,
        Action? onProgress,
        Action<IReadOnlyList<string>>? onBatchLines = null,
        CancellationToken cancellationToken = default)
    {
        var lineFilter = Utf8UnitLineFilter.CreateLineContainsFilter(utf8LineContainsFilter);
        ReadLogTailLinesCore(state, lines, skipExisting, maxBytes, enableRolloverDrain, ref lineFilter, onProgress, onBatchLines, cancellationToken);
    }

    private static void ReadLogTailLinesCore(
        LogTailState state,
        List<string> lines,
        bool skipExisting,
        long maxBytes,
        bool enableRolloverDrain,
        ref Utf8UnitLineFilter unitFilter,
        CancellationToken cancellationToken) =>
        ReadLogTailLinesCore(state, lines, skipExisting, maxBytes, enableRolloverDrain, ref unitFilter, onProgress: null, onBatchLines: null, cancellationToken);

    private static void ReadLogTailLinesCore(
        LogTailState state,
        List<string> lines,
        bool skipExisting,
        long maxBytes,
        bool enableRolloverDrain,
        ref Utf8UnitLineFilter unitFilter,
        Action? onProgress,
        Action<IReadOnlyList<string>>? onBatchLines,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(lines);

        cancellationToken.ThrowIfCancellationRequested();

        var workingState = state.Clone();
        workingState.Rotated = false;
        workingState.HadRolloverGap = false;
        workingState.DrainedFilesCount = 0;
        workingState.ErrorText = null;
        workingState.LastErrorWasNetworkIo = false;
        int startCount = lines.Count;
        int savedPendingLen = workingState.PendingLineBuffer.Length;
        char[]? savedPendingBuf = savedPendingLen > 0 ? ArrayPool<char>.Shared.Rent(savedPendingLen) : null;
        if (savedPendingBuf is not null)
        {
            workingState.PendingLineBuffer.CopyTo(0, savedPendingBuf, 0, savedPendingLen);
        }
        Utf8UnitLineFilter savedUnitFilter = unitFilter;
        FileStream? fs = null;

        try
        {
            fs = FileIoRetryHelper.OpenSharedReadStreamWithRetry(
                workingState.Path,
                FileShare.ReadWrite | FileShare.Delete,
                4096,
                FileOptions.SequentialScan,
                cancellationToken: cancellationToken);
            long length = fs.Length;
            DateTime created = File.GetCreationTimeUtc(fs.SafeFileHandle);
            long previousOffset = workingState.Offset;
            long offset = previousOffset;
            bool wasInitialized = workingState.Initialized;
            bool rotated = false;

            if (!wasInitialized)
            {
                offset = 0;
                if (skipExisting)
                {
                    offset = AlignSkipOffsetToNewline(fs, length);
                }
                unitFilter.SafeOffset = offset;
            }
            else if (DetectFileRotated(fs, length, created, workingState))
            {
                rotated = true;
                offset = 0;
                unitFilter.SafeOffset = 0;
            }
            else
            {
                unitFilter.SafeOffset = (!unitFilter.InBlock && workingState.PendingLineBuffer.Length == 0)
                    ? offset
                    : workingState.SafeCheckpointOffset;
            }

            bool hasMaxBytes = maxBytes > 0;
            long remainingBytes = maxBytes;
            string? drainError = null;
            bool drainErrorWasNetworkIo = false;
            bool drainCompleted = true;
            bool hadTransientAccessError = false;

            if (rotated)
            {
                workingState.Rotated = true;
                int prevHeadLen = workingState.HeadSampleLength;
                ulong prevHeadFp = workingState.HeadFingerprint;
                string prevFirstLine = workingState.FirstLineFingerprint;
                int prevTailLen = workingState.TailSampleLength;
                ulong prevTailFp = workingState.TailFingerprint;
                DateTime? prevCreationUtc = workingState.CreationUtc;

                int drainedCount = enableRolloverDrain && !skipExisting
                    ? DrainRotatedArchives(
                        workingState,
                        lines,
                        previousOffset,
                        prevHeadLen,
                        prevHeadFp,
                        prevFirstLine,
                        prevTailLen,
                        prevTailFp,
                        prevCreationUtc,
                        ref remainingBytes,
                        hasMaxBytes,
                        ref unitFilter,
                        onProgress,
                        onBatchLines,
                        cancellationToken,
                        out drainCompleted,
                        out hadTransientAccessError,
                        out drainError,
                        out drainErrorWasNetworkIo)
                    : 0;

                workingState.DrainedFilesCount = drainedCount;

                if (!drainCompleted)
                {
                    if (hadTransientAccessError)
                    {
                        int nextRetry = workingState.RolloverDrainRetryCount + 1;
                        if (nextRetry < MaxRolloverDrainRetries)
                        {
                            workingState.RolloverDrainRetryCount = nextRetry;
                            if (drainedCount == 0)
                            {
                                RestorePendingBuffer(workingState.PendingLineBuffer, savedPendingBuf, savedPendingLen);
                                unitFilter = savedUnitFilter;
                            }
                            if (!string.IsNullOrEmpty(drainError))
                            {
                                workingState.ErrorText = drainError;
                                workingState.LastErrorWasNetworkIo = drainErrorWasNetworkIo;
                            }
                            cancellationToken.ThrowIfCancellationRequested();
                            state.CopyFrom(workingState);
                            return;
                        }

                        // Bounded retries exhausted: fall forward to new active log while surfacing the error.
                        workingState.RolloverDrainRetryCount = 0;
                        workingState.HadRolloverGap = true;
                        FinalizeExhaustedRolloverBlockState(lines, Math.Min(startCount, lines.Count), workingState, ref unitFilter);
                    }
                    else
                    {
                        workingState.RolloverDrainRetryCount = 0;
                        if (!string.IsNullOrEmpty(drainError))
                        {
                            workingState.ErrorText = drainError;
                            workingState.LastErrorWasNetworkIo = drainErrorWasNetworkIo;
                        }
                        cancellationToken.ThrowIfCancellationRequested();
                        state.CopyFrom(workingState);
                        return;
                    }
                }
                else
                {
                    workingState.RolloverDrainRetryCount = 0;
                    if (drainedCount > 0)
                    {
                        // Avoid gluing an unterminated trailing archive fragment onto line 1 of the new active log
                        workingState.PendingLineBuffer.Clear();
                    }
                    else
                    {
                        if (enableRolloverDrain && !skipExisting)
                        {
                            workingState.HadRolloverGap = true;
                        }
                        ResetOpenBlockState(workingState, ref unitFilter);
                    }
                }
            }
            else
            {
                workingState.RolloverDrainRetryCount = 0;
            }

            cancellationToken.ThrowIfCancellationRequested();

            if (rotated)
            {
                // Archive draining may have updated SafeOffset to an archive offset; anchor fresh active read at 0.
                unitFilter.SafeOffset = 0;
            }

            if (offset < length && (!hasMaxBytes || remainingBytes > 0))
            {
                offset = ReadStreamLines(fs, offset, length, hasMaxBytes ? remainingBytes : 0, workingState.PendingLineBuffer, lines, ref unitFilter, onProgress: onProgress, onBatchLines: onBatchLines, cancellationToken: cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();

            if (rotated || offset != previousOffset || !wasInitialized)
            {
                workingState.SafeCheckpointOffset = unitFilter.ResolveSafeCheckpointOffset(offset, workingState.PendingLineBuffer);
                CaptureFingerprints(fs, length, offset, workingState);
            }

            workingState.Offset = offset;
            workingState.FileLength = length;
            workingState.CreationUtc = created;
            workingState.Initialized = true;
            if (!string.IsNullOrEmpty(drainError))
            {
                workingState.ErrorText = drainError;
                workingState.LastErrorWasNetworkIo = drainErrorWasNetworkIo;
            }

            cancellationToken.ThrowIfCancellationRequested();
            state.CopyFrom(workingState);
        }
        catch (OperationCanceledException)
        {
            int safeStart = Math.Min(startCount, lines.Count);
            if (lines.Count > safeStart)
            {
                lines.RemoveRange(safeStart, lines.Count - safeStart);
            }
            unitFilter = savedUnitFilter;
            throw;
        }
        catch (Exception ex)
        {
            state.Rotated = false;
            state.HadRolloverGap = false;
            state.DrainedFilesCount = 0;
            state.ErrorText = ex.Message;
            state.LastErrorWasNetworkIo = IsSmbNetworkIoError(ex);
            int safeStart = Math.Min(startCount, lines.Count);
            if (lines.Count > safeStart)
            {
                lines.RemoveRange(safeStart, lines.Count - safeStart);
            }
            unitFilter = savedUnitFilter;
        }
        finally
        {
            if (savedPendingBuf is not null)
            {
                ArrayPool<char>.Shared.Return(savedPendingBuf);
            }
            fs?.Dispose();
        }
    }

    private static void RestorePendingBuffer(StringBuilder buffer, char[]? savedBuf, int savedLen)
    {
        buffer.Clear();
        if (savedLen > 0 && savedBuf is not null)
        {
            buffer.Append(savedBuf, 0, savedLen);
        }
    }

    private static void ResetOpenBlockState(LogTailState state, ref Utf8UnitLineFilter unitFilter)
    {
        state.InBlock = false;
        state.BlockLines.Clear();
        state.PendingLineBuffer.Clear();
        unitFilter.ResetBlock();
    }

    private static void FinalizeExhaustedRolloverBlockState(
        List<string> lines,
        int startCount,
        LogTailState workingState,
        ref Utf8UnitLineFilter unitFilter)
    {
        if (!unitFilter.LineContainsFilter.IsEmpty)
        {
            ResetOpenBlockState(workingState, ref unitFilter);
            return;
        }

        bool openBlock = workingState.InBlock;
        int openStartIdx = openBlock ? startCount : -1;
        bool sawMarkerAfterPreExisting = false;
        bool preExistingClosedInDrain = false;

        for (int i = startCount; i < lines.Count; i++)
        {
            string line = lines[i];
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            if (line.Contains(StartMarkerSentinel, StringComparison.Ordinal))
            {
                if (workingState.InBlock && !sawMarkerAfterPreExisting)
                {
                    sawMarkerAfterPreExisting = true;
                }
                openBlock = true;
                openStartIdx = i;
            }
            else if (openBlock && line.Contains(EndMarkerSentinel, StringComparison.Ordinal))
            {
                if (workingState.InBlock && !sawMarkerAfterPreExisting)
                {
                    sawMarkerAfterPreExisting = true;
                    preExistingClosedInDrain = true;
                }
                openBlock = false;
                openStartIdx = -1;
            }
        }

        if (openBlock && openStartIdx >= startCount && openStartIdx < lines.Count)
        {
            lines.RemoveRange(openStartIdx, lines.Count - openStartIdx);
        }

        if (preExistingClosedInDrain)
        {
            // Keep workingState.InBlock/BlockLines only up through ConvertLogLinesToUnitsCore
            // consuming the END* already in lines[startCount..]; reset unitFilter & PendingLineBuffer
            // so the subsequent active log read cannot stitch onto any stale state.
            workingState.PendingLineBuffer.Clear();
            unitFilter.ResetBlock();
        }
        else
        {
            ResetOpenBlockState(workingState, ref unitFilter);
        }
    }

    public int ReadLogTailUnits(
        LogTailState state,
        List<UnitRecord> units,
        bool skipExisting = false,
        long maxBytes = 0,
        CancellationToken cancellationToken = default) =>
        ReadLogTailUnits(state, units, skipExisting, maxBytes, onProgress: null, cancellationToken);

    public int ReadLogTailUnits(
        LogTailState state,
        List<UnitRecord> units,
        bool skipExisting,
        long maxBytes,
        Action? onProgress,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(units);

        cancellationToken.ThrowIfCancellationRequested();

        int before = units.Count;
        var workingState = state.Clone();
        var lines = new List<string>();
        var unitFilter = Utf8UnitLineFilter.Create(_parser is LogParserService, workingState);

        try
        {
            ReadLogTailLinesCore(workingState, lines, skipExisting: skipExisting, maxBytes: maxBytes, enableRolloverDrain: true, ref unitFilter, onProgress: onProgress, onBatchLines: null, cancellationToken: cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            if (lines.Count > 0)
            {
                ConvertLogLinesToUnitsCore(workingState, lines, units, cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            state.CopyFrom(workingState);
            return units.Count - before;
        }
        catch (OperationCanceledException)
        {
            if (units.Count > before)
            {
                units.RemoveRange(before, units.Count - before);
            }
            throw;
        }
    }

    public void ConvertLogLinesToUnits(LogTailState state, IReadOnlyList<string> lines, List<UnitRecord> units) =>
        ConvertLogLinesToUnitsCore(state, lines, units, CancellationToken.None);

    private void ConvertLogLinesToUnitsCore(
        LogTailState state,
        IReadOnlyList<string> lines,
        List<UnitRecord> units,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(lines);
        ArgumentNullException.ThrowIfNull(units);

        if (lines.Count >= 64)
        {
            units.EnsureCapacity(units.Count + Math.Clamp(lines.Count / 16, 4, 4096));
        }

        for (int i = 0; i < lines.Count; i++)
        {
            if ((i & 0xFF) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            string line = lines[i];
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            if (line.Contains("START*", StringComparison.Ordinal))
            {
                if (state.InBlock)
                {
                    state.DroppedBlocks++;
                }
                state.InBlock = true;
                state.BlockLines.Clear();
                continue;
            }

            if (state.InBlock && line.Contains("END*", StringComparison.Ordinal))
            {
                var unit = _parser.ConvertLogBlockToUnit(state.BlockLines, state.NextIndex++, state.Source);
                if (!string.IsNullOrEmpty(state.Source) && string.IsNullOrEmpty(unit.Source))
                {
                    unit = unit.WithSource(state.Source);
                }
                units.Add(unit);
                state.InBlock = false;
                continue;
            }

            if (state.InBlock)
            {
                state.BlockLines.Add(line);
            }
        }
    }

    private static readonly TimeSpan LoadPruneMargin = TimeSpan.FromHours(12);
    private static readonly TimeSpan UnloadPruneMargin = TimeSpan.FromMinutes(5);

    internal sealed record PinnedFamilyEntry(
        LogFileFamilyEntry Entry,
        bool ShouldRead,
        FileStream? Stream,
        string? OpenError,
        bool OpenErrorWasNetworkIo = false);

    private static void MergeErrorState(LogTailState target, string? errorText, bool wasNetworkIo)
    {
        if (!string.IsNullOrEmpty(errorText))
        {
            target.ErrorText ??= errorText;
        }
        target.LastErrorWasNetworkIo |= wasNetworkIo;
    }

    public void ReadLogUnitsFromFile(
        LogTailState state,
        List<UnitRecord> units,
        long chunkBytes = 16 * 1024 * 1024,
        DateTime? startTime = null,
        DateTime? endTime = null,
        Action? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(units);

        var workingState = new LogTailState
        {
            Path = state.Path,
            Source = state.Source,
            NextIndex = state.NextIndex,
            LastErrorWasNetworkIo = false
        };
        var parsedUnits = new List<UnitRecord>();

        var family = LogFileFamilyHelper.ResolveLogFileFamily(
            workingState.Path,
            includeFirstTimestamps: true,
            cancellationToken: cancellationToken);
        if (family is not null && !string.IsNullOrEmpty(family.Identity.ActiveFilePath))
        {
            workingState.Path = family.Identity.ActiveFilePath;
        }

        var orderedEntries = family?.OldestToNewest ?? [];
        if (orderedEntries.Count == 0)
        {
            ReadSingleFileUnitsFromStart(
                workingState,
                parsedUnits,
                chunkBytes,
                flushIncompleteEofLine: false,
                startTime,
                endTime,
                onProgress,
                pinnedStream: null,
                cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            units.AddRange(parsedUnits);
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
                            ShouldReadEntryForTimeWindow(entries, idx, hasMonotonicTimestamps, startTime, endTime);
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
                        workingState.InBlock = false;
                        workingState.BlockLines.Clear();
                        continue;
                    }

                    if (!string.IsNullOrEmpty(pinned.OpenError))
                    {
                        MergeErrorState(workingState, pinned.OpenError, pinned.OpenErrorWasNetworkIo);
                        workingState.InBlock = false;
                        workingState.BlockLines.Clear();
                        continue;
                    }

                    var archiveState = new LogTailState
                    {
                        Path = entry.Path,
                        Source = workingState.Source,
                        NextIndex = workingState.NextIndex,
                        InBlock = workingState.InBlock
                    };
                    if (workingState.BlockLines.Count > 0)
                    {
                        archiveState.BlockLines.AddRange(workingState.BlockLines);
                    }

                    ReadSingleFileUnitsFromStart(
                        archiveState,
                        parsedUnits,
                        chunkBytes,
                        flushIncompleteEofLine: true,
                        startTime,
                        endTime,
                        onProgress,
                        pinnedStream: pinned.Stream,
                        cancellationToken);

                    workingState.NextIndex = archiveState.NextIndex;
                    workingState.DroppedBlocks += archiveState.DroppedBlocks;

                    if (string.IsNullOrEmpty(archiveState.ErrorText) && archiveState.Initialized)
                    {
                        workingState.InBlock = archiveState.InBlock;
                        workingState.BlockLines.Clear();
                        if (archiveState.BlockLines.Count > 0)
                        {
                            workingState.BlockLines.AddRange(archiveState.BlockLines);
                        }
                        workingState.LoadedTotalBytes += archiveState.FileLength;
                        workingState.LoadedFilesCount++;
                        onProgress?.Invoke();
                    }
                    else
                    {
                        workingState.InBlock = false;
                        workingState.BlockLines.Clear();
                        if (!string.IsNullOrEmpty(archiveState.ErrorText))
                        {
                            MergeErrorState(workingState, archiveState.ErrorText, archiveState.LastErrorWasNetworkIo);
                        }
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
                            workingState.InBlock = false;
                            workingState.BlockLines.Clear();
                            continue;
                        }

                        workingState.Offset = 0;
                        workingState.FileLength = 0;
                        workingState.Initialized = false;
                        workingState.PendingLineBuffer.Clear();
                        string? archiveError = workingState.ErrorText;
                        bool archiveErrorWasNetworkIo = workingState.LastErrorWasNetworkIo;

                        ReadSingleFileUnitsFromStart(
                            workingState,
                            parsedUnits,
                            chunkBytes,
                            flushIncompleteEofLine: false,
                            startTime,
                            endTime,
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
                        workingState.InBlock = false;
                        workingState.BlockLines.Clear();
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
                    endTime.HasValue && activeFirstTs > endTime.Value + LoadPruneMargin)
                {
                    workingState.InBlock = false;
                    workingState.BlockLines.Clear();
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

                    ReadSingleFileUnitsFromStart(
                        workingState,
                        parsedUnits,
                        chunkBytes,
                        flushIncompleteEofLine: false,
                        startTime,
                        endTime,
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
                // Rotated backups exist while active file has not been recreated yet: anchor state to active file start
                AnchorMissingActiveStateAtZero(workingState);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        units.AddRange(parsedUnits);
        CommitTailState(state, workingState);
    }

}
