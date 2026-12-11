using OTPSoftware.Core.Models;

namespace OTPSoftware.Core.Interfaces;

/// <summary>
/// Provides non-locking SMB tail reading (FileShare.ReadWrite | FileShare.Delete) with line-boundary preservation,
/// rotated file family resolution, and rollover draining.
/// </summary>
public interface ILogTailReaderService
{
    LogTailState CreateTailState(string path, string source = "");
    void ReadLogTailLines(LogTailState state, List<string> lines, bool skipExisting = false, long maxBytes = 0, bool enableRolloverDrain = true);
    void ReadLogTailLines(
        LogTailState state,
        List<string> lines,
        bool skipExisting,
        long maxBytes,
        bool enableRolloverDrain,
        CancellationToken cancellationToken) =>
        ReadLogTailLines(state, lines, skipExisting, maxBytes, enableRolloverDrain);
    void ReadLogTailLines(
        LogTailState state,
        List<string> lines,
        bool skipExisting,
        long maxBytes,
        bool enableRolloverDrain,
        ReadOnlyMemory<byte> utf8LineContainsFilter,
        CancellationToken cancellationToken = default) =>
        ReadLogTailLines(state, lines, skipExisting, maxBytes, enableRolloverDrain, cancellationToken);
    void ReadLogTailLines(
        LogTailState state,
        List<string> lines,
        bool skipExisting,
        long maxBytes,
        bool enableRolloverDrain,
        ReadOnlyMemory<byte> utf8LineContainsFilter,
        Action? onProgress,
        Action<IReadOnlyList<string>>? onBatchLines = null,
        CancellationToken cancellationToken = default) =>
        ReadLogTailLines(state, lines, skipExisting, maxBytes, enableRolloverDrain, utf8LineContainsFilter, cancellationToken);
    void ReadLogFamilyLinesFromStart(
        LogTailState state,
        Action<IReadOnlyList<string>, string> onChunkLines,
        long chunkBytes = 4 * 1024 * 1024,
        Action? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(onChunkLines);
        long prevOffset = -1;
        var lines = new List<string>();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lines.Clear();
            ReadLogTailLines(state, lines, skipExisting: false, maxBytes: chunkBytes, enableRolloverDrain: true, cancellationToken: cancellationToken);
            if (lines.Count > 0)
            {
                onChunkLines(lines, state.Path);
            }

            if (!state.Initialized || !string.IsNullOrEmpty(state.ErrorText) || state.Offset >= state.FileLength || state.Offset == prevOffset)
            {
                break;
            }

            prevOffset = state.Offset;
        }
    }
    void ReadLogFamilyLinesFromStart(
        LogTailState state,
        Action<IReadOnlyList<string>, string> onChunkLines,
        long chunkBytes,
        DateTime? startTime,
        DateTime? endTime,
        ReadOnlyMemory<byte> utf8LineContainsFilter,
        Action? onProgress = null,
        CancellationToken cancellationToken = default) =>
        ReadLogFamilyLinesFromStart(state, onChunkLines, chunkBytes, onProgress, cancellationToken);
    void ConvertLogLinesToUnits(LogTailState state, IReadOnlyList<string> lines, List<UnitRecord> units);
    int ReadLogTailUnits(
        LogTailState state,
        List<UnitRecord> units,
        bool skipExisting = false,
        long maxBytes = 0,
        CancellationToken cancellationToken = default);
    int ReadLogTailUnits(
        LogTailState state,
        List<UnitRecord> units,
        bool skipExisting,
        long maxBytes,
        Action? onProgress,
        CancellationToken cancellationToken = default) =>
        ReadLogTailUnits(state, units, skipExisting, maxBytes, cancellationToken);
    void ReadLogUnitsFromFile(
        LogTailState state,
        List<UnitRecord> units,
        long chunkBytes = 16 * 1024 * 1024,
        DateTime? startTime = null,
        DateTime? endTime = null,
        Action? onProgress = null,
        CancellationToken cancellationToken = default);
}

