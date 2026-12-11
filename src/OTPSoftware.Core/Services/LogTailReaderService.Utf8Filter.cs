using System.Buffers;
using System.Text;
using OTPSoftware.Core.Helpers;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;

namespace OTPSoftware.Core.Services;

public sealed partial class LogTailReaderService
{
    private const string StartMarkerSentinel = "START*";
    private const string EndMarkerSentinel = "END*";

    private struct Utf8UnitLineFilter
    {
        public readonly bool Enabled;
        public readonly ReadOnlyMemory<byte> LineContainsFilter;
        private readonly bool _filterInsideBlock;
        public bool InBlock;
        public long SafeOffset;
        private bool _blockHasTimestamp;

        private Utf8UnitLineFilter(
            bool enabled,
            bool filterInsideBlock,
            bool inBlock,
            bool blockHasTimestamp,
            ReadOnlyMemory<byte> lineContainsFilter = default,
            long safeOffset = 0)
        {
            Enabled = enabled;
            _filterInsideBlock = filterInsideBlock;
            InBlock = inBlock;
            _blockHasTimestamp = blockHasTimestamp;
            LineContainsFilter = lineContainsFilter;
            SafeOffset = safeOffset;
        }

        public long ResolveSafeCheckpointOffset(long currentOffset, StringBuilder pendingLineBuffer) =>
            (!InBlock && pendingLineBuffer.Length == 0) ? currentOffset : SafeOffset;

        public static Utf8UnitLineFilter CreateLineContainsFilter(ReadOnlyMemory<byte> lineContainsFilter) =>
            new(
                enabled: false,
                filterInsideBlock: false,
                inBlock: false,
                blockHasTimestamp: false,
                lineContainsFilter: lineContainsFilter);

        public static Utf8UnitLineFilter Create(bool filterInsideBlock, LogTailState state)
        {
            bool hasTs = false;
            if (state.InBlock && state.BlockLines.Count > 0)
            {
                for (int i = 0; i < state.BlockLines.Count; i++)
                {
                    if (ContainsValidBracketTimestampFromChars(state.BlockLines[i].AsSpan()))
                    {
                        hasTs = true;
                        break;
                    }
                }
            }

            return new Utf8UnitLineFilter(
                enabled: true,
                filterInsideBlock: filterInsideBlock,
                inBlock: state.InBlock,
                blockHasTimestamp: hasTs);
        }

        public void OnBlockStart()
        {
            InBlock = true;
            _blockHasTimestamp = false;
        }

        public void OnBlockEnd()
        {
            InBlock = false;
            _blockHasTimestamp = false;
        }

        public void ResetBlock()
        {
            InBlock = false;
            _blockHasTimestamp = false;
        }

        public bool ShouldKeepUtf8InsideBlock(ReadOnlySpan<byte> lineBytes)
        {
            int loggerIdx = lineBytes.IndexOf("[GovionLogger.cpp:"u8);
            if (loggerIdx >= 0)
            {
                ReadOnlySpan<byte> afterLogger = lineBytes[(loggerIdx + 18)..];
                if (afterLogger.IndexOf("PMNT"u8) >= 0 ||
                    afterLogger.IndexOf("PANELNAME:"u8) >= 0 ||
                    afterLogger.IndexOf("BLUNAME:"u8) >= 0 ||
                    afterLogger.IndexOf("OTP-"u8) >= 0 ||
                    afterLogger.IndexOf("Query"u8) >= 0 ||
                    afterLogger.IndexOf("MES debt collection"u8) >= 0)
                {
                    if (!_blockHasTimestamp && ContainsValidUtf8BracketTimestamp(lineBytes))
                    {
                        _blockHasTimestamp = true;
                    }
                    return true;
                }
            }

            if (!_filterInsideBlock)
            {
                return true;
            }

            if (!_blockHasTimestamp && ContainsValidUtf8BracketTimestamp(lineBytes))
            {
                _blockHasTimestamp = true;
                return true;
            }

            return false;
        }
    }

    private static bool TryParse2AsciiDigits(byte b0, byte b1, out int value)
    {
        uint d0 = (uint)(b0 - '0');
        uint d1 = (uint)(b1 - '0');
        if (d0 <= 9 && d1 <= 9)
        {
            value = (int)(d0 * 10 + d1);
            return true;
        }
        value = 0;
        return false;
    }

    private static bool TryParse4AsciiDigits(ReadOnlySpan<byte> span, int offset, out int value)
    {
        uint d0 = (uint)(span[offset] - '0');
        uint d1 = (uint)(span[offset + 1] - '0');
        uint d2 = (uint)(span[offset + 2] - '0');
        uint d3 = (uint)(span[offset + 3] - '0');
        if (d0 <= 9 && d1 <= 9 && d2 <= 9 && d3 <= 9)
        {
            value = (int)(d0 * 1000 + d1 * 100 + d2 * 10 + d3);
            return true;
        }
        value = 0;
        return false;
    }

    private static bool IsValidTimestampCalendarValues(int year, int month, int day, int hour, int minute, int second) =>
        year >= 1 &&
        month is >= 1 and <= 12 &&
        day >= 1 && day <= DateTime.DaysInMonth(year, month) &&
        hour <= 23 &&
        minute <= 59 &&
        second <= 59;

    private static bool ContainsValidBracketTimestampFromChars(ReadOnlySpan<char> line)
    {
        if (line.Length < 21 || line.IndexOf('[') < 0)
        {
            return false;
        }

        int maxBytes = Encoding.UTF8.GetMaxByteCount(line.Length);
        Span<byte> stackBuf = stackalloc byte[512];
        if (maxBytes <= stackBuf.Length)
        {
            int written = Encoding.UTF8.GetBytes(line, stackBuf);
            return ContainsValidUtf8BracketTimestamp(stackBuf[..written]);
        }

        byte[] rented = ArrayPool<byte>.Shared.Rent(maxBytes);
        try
        {
            int written = Encoding.UTF8.GetBytes(line, rented);
            return ContainsValidUtf8BracketTimestamp(rented.AsSpan(0, written));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static bool ContainsValidUtf8BracketTimestamp(ReadOnlySpan<byte> lineBytes)
    {
        ReadOnlySpan<byte> remaining = lineBytes;
        while (true)
        {
            int openIdx = remaining.IndexOf((byte)'[');
            if (openIdx < 0)
            {
                return false;
            }

            remaining = remaining[(openIdx + 1)..];
            if (remaining.Length < 20)
            {
                return false;
            }

            if (!TryParse4AsciiDigits(remaining, 0, out int year) ||
                remaining[4] != (byte)'-' ||
                !TryParse2AsciiDigits(remaining[5], remaining[6], out int month) ||
                remaining[7] != (byte)'-' ||
                !TryParse2AsciiDigits(remaining[8], remaining[9], out int day) ||
                (remaining[10] != (byte)' ' && remaining[10] != (byte)'\t'))
            {
                continue;
            }

            int pos = 11;
            while (pos < remaining.Length && (remaining[pos] == (byte)' ' || remaining[pos] == (byte)'\t'))
            {
                pos++;
            }

            if (pos + 8 >= remaining.Length ||
                !TryParse2AsciiDigits(remaining[pos], remaining[pos + 1], out int hour) ||
                remaining[pos + 2] != (byte)':' ||
                !TryParse2AsciiDigits(remaining[pos + 3], remaining[pos + 4], out int minute) ||
                remaining[pos + 5] != (byte)':' ||
                !TryParse2AsciiDigits(remaining[pos + 6], remaining[pos + 7], out int second))
            {
                continue;
            }

            int endPos = pos + 8;
            if (endPos < remaining.Length && remaining[endPos] == (byte)'.')
            {
                int fracStart = endPos + 1;
                int fracEnd = fracStart;
                while (fracEnd < remaining.Length && (uint)(remaining[fracEnd] - '0') <= 9)
                {
                    fracEnd++;
                }

                int fracDigits = fracEnd - fracStart;
                if (fracDigits is 0 or > 7)
                {
                    continue;
                }
                endPos = fracEnd;
            }

            if (endPos < remaining.Length &&
                remaining[endPos] == (byte)']' &&
                IsValidTimestampCalendarValues(year, month, day, hour, minute, second))
            {
                return true;
            }
        }
    }

    private static byte ToAsciiLower(byte b) =>
        (uint)(b - (byte)'A') <= (byte)'Z' - (byte)'A' ? (byte)(b | 0x20) : b;

    /// <summary>
    /// Zero-allocation ASCII case-insensitive substring check over UTF-8 byte spans,
    /// using SIMD exact matching as fast path and ASCII-folded scanning as fallback.
    /// </summary>
    internal static bool ContainsAsciiIgnoreCase(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle)
    {
        if (needle.IsEmpty)
        {
            return true;
        }

        if (haystack.Length < needle.Length)
        {
            return false;
        }

        if (haystack.IndexOf(needle) >= 0)
        {
            return true;
        }

        byte firstLower = ToAsciiLower(needle[0]);
        bool firstIsLetter = (uint)(firstLower - (byte)'a') <= (byte)'z' - (byte)'a';
        byte firstUpper = firstIsLetter ? (byte)(firstLower & ~0x20) : firstLower;

        int maxStart = haystack.Length - needle.Length;
        int pos = 0;
        while (pos <= maxStart)
        {
            ReadOnlySpan<byte> searchWindow = haystack[pos..(maxStart + 1)];
            int hit = firstIsLetter
                ? searchWindow.IndexOfAny(firstLower, firstUpper)
                : searchWindow.IndexOf(firstLower);
            if (hit < 0)
            {
                return false;
            }

            int candidateStart = pos + hit;
            bool allMatch = true;
            for (int j = 1; j < needle.Length; j++)
            {
                if (ToAsciiLower(haystack[candidateStart + j]) != ToAsciiLower(needle[j]))
                {
                    allMatch = false;
                    break;
                }
            }

            if (allMatch)
            {
                return true;
            }

            pos = candidateStart + 1;
        }

        return false;
    }

    private static bool IsAsciiWhitespaceOnlyUtf8(ReadOnlySpan<byte> lineBytes)
    {
        for (int i = 0; i < lineBytes.Length; i++)
        {
            byte b = lineBytes[i];
            if (b != (byte)' ' && (uint)(b - (byte)'\t') > (byte)'\r' - (byte)'\t')
            {
                return false;
            }
        }
        return true;
    }

    private static void EmitUtf8Line(
        List<string> lines,
        ReadOnlySpan<byte> lineBytes,
        ref Utf8UnitLineFilter unitFilter,
        string? preDecodedLine = null,
        long lineEndOffset = -1)
    {
        if (!unitFilter.Enabled)
        {
            if (lineEndOffset >= 0)
            {
                unitFilter.SafeOffset = lineEndOffset;
            }

            ReadOnlySpan<byte> lineMarker = unitFilter.LineContainsFilter.Span;
            if (!lineMarker.IsEmpty && (lineBytes.IsEmpty || !ContainsAsciiIgnoreCase(lineBytes, lineMarker)))
            {
                return;
            }

            lines.Add(preDecodedLine ?? (lineBytes.IsEmpty ? string.Empty : Encoding.UTF8.GetString(lineBytes)));
            return;
        }

        if (lineBytes.IsEmpty || IsAsciiWhitespaceOnlyUtf8(lineBytes))
        {
            if (lineEndOffset >= 0 && !unitFilter.InBlock)
            {
                unitFilter.SafeOffset = lineEndOffset;
            }
            return;
        }

        if (lineBytes.IndexOf("START*"u8) >= 0)
        {
            unitFilter.OnBlockStart();
            lines.Add(StartMarkerSentinel);
            return;
        }

        if (!unitFilter.InBlock)
        {
            if (lineEndOffset >= 0)
            {
                unitFilter.SafeOffset = lineEndOffset;
            }
            return;
        }

        if (lineBytes.IndexOf("END*"u8) >= 0)
        {
            unitFilter.OnBlockEnd();
            if (lineEndOffset >= 0)
            {
                unitFilter.SafeOffset = lineEndOffset;
            }
            lines.Add(EndMarkerSentinel);
            return;
        }

        if (unitFilter.ShouldKeepUtf8InsideBlock(lineBytes))
        {
            lines.Add(preDecodedLine ?? Encoding.UTF8.GetString(lineBytes));
        }
    }

    private static void EmitDecodedLine(
        List<string> lines,
        string line,
        ref Utf8UnitLineFilter unitFilter,
        long lineEndOffset = -1)
    {
        if (!unitFilter.Enabled && unitFilter.LineContainsFilter.IsEmpty)
        {
            if (lineEndOffset >= 0)
            {
                unitFilter.SafeOffset = lineEndOffset;
            }
            lines.Add(line);
            return;
        }

        if (string.IsNullOrEmpty(line) || (unitFilter.Enabled && string.IsNullOrWhiteSpace(line)))
        {
            if (lineEndOffset >= 0 && (!unitFilter.Enabled || !unitFilter.InBlock))
            {
                unitFilter.SafeOffset = lineEndOffset;
            }
            return;
        }

        int maxBytes = Encoding.UTF8.GetMaxByteCount(line.Length);
        Span<byte> stackBuf = stackalloc byte[512];
        if (maxBytes <= stackBuf.Length)
        {
            int written = Encoding.UTF8.GetBytes(line, stackBuf);
            EmitUtf8Line(lines, stackBuf[..written], ref unitFilter, line, lineEndOffset);
            return;
        }

        byte[] rented = ArrayPool<byte>.Shared.Rent(maxBytes);
        try
        {
            int written = Encoding.UTF8.GetBytes(line, rented);
            EmitUtf8Line(lines, rented.AsSpan(0, written), ref unitFilter, line, lineEndOffset);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static long ReadStreamLines(
        FileStream fs,
        long offset,
        long length,
        long maxBytes,
        StringBuilder pendingLineBuffer,
        List<string> lines,
        ref Utf8UnitLineFilter unitFilter,
        bool flushIncompleteEofLine = false,
        Action? onProgress = null,
        Action<IReadOnlyList<string>>? onBatchLines = null,
        CancellationToken cancellationToken = default)
    {
        if (offset >= length)
        {
            return offset;
        }

        long startOffset = offset;
        long remainingAvailable = length - offset;
        long boundedBytes = maxBytes > 0 ? Math.Min(remainingAvailable, maxBytes) : remainingAvailable;
        // Estimate ~96 bytes per log line for raw tails, or a compact capacity when UTF-8 pre-filtering drops noise lines.
        int estimatedLines = (unitFilter.Enabled || !unitFilter.LineContainsFilter.IsEmpty)
            ? (int)Math.Clamp(boundedBytes / 1024L, 16L, 2_048L)
            : (int)Math.Clamp(boundedBytes / 96L, 16L, 16_384L);
        lines.EnsureCapacity(lines.Count + estimatedLines);

        int maxChunk = MaxChunkBytes;
        if (maxBytes > 0 && maxBytes < maxChunk)
        {
            maxChunk = (int)Math.Max(8L, maxBytes);
        }
        int bufSize = (int)Math.Min((long)maxChunk, remainingAvailable);

        byte[] buffer = ArrayPool<byte>.Shared.Rent(bufSize);
        try
        {
            while (offset < length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                long remaining = maxBytes > 0 ? maxBytes - (offset - startOffset) : long.MaxValue;
                if (remaining <= 0)
                    break;

                if (fs.Position != offset)
                {
                    fs.Seek(offset, SeekOrigin.Begin);
                }
                int want = (int)Math.Min(Math.Min((long)bufSize, length - offset), remaining);
                int got = ReadExactUpTo(fs, buffer, want);
                if (got <= 0)
                    break;

                int lf = buffer.AsSpan(0, got).LastIndexOf((byte)'\n');
                if (lf < 0)
                {
                    if (offset + got >= length)
                    {
                        if (flushIncompleteEofLine)
                        {
                            ReadOnlySpan<byte> eofSpan = buffer.AsSpan(0, got).TrimEnd((byte)'\r');
                            if (pendingLineBuffer.Length > 0)
                            {
                                AppendUtf8BytesWithCap(pendingLineBuffer, eofSpan, lines, ref unitFilter);
                                if (pendingLineBuffer.Length > 0)
                                {
                                    EmitDecodedLine(lines, pendingLineBuffer.ToString().TrimEnd('\r'), ref unitFilter);
                                    pendingLineBuffer.Clear();
                                }
                            }
                            else if (eofSpan.Length <= 32 * 1024)
                            {
                                EmitUtf8Line(lines, eofSpan, ref unitFilter);
                            }
                            else
                            {
                                AppendUtf8BytesWithCap(pendingLineBuffer, eofSpan, lines, ref unitFilter);
                                if (pendingLineBuffer.Length > 0)
                                {
                                    EmitDecodedLine(lines, pendingLineBuffer.ToString().TrimEnd('\r'), ref unitFilter);
                                    pendingLineBuffer.Clear();
                                }
                            }
                            offset += got;
                            if (onBatchLines is not null && lines.Count > 0)
                            {
                                onBatchLines(lines);
                                lines.Clear();
                            }
                            onProgress?.Invoke();
                        }
                        break;
                    }

                    int cut = FindSafeUtf8Boundary(buffer.AsSpan(0, got));
                    if (cut <= 0)
                    {
                        break;
                    }

                    AppendUtf8BytesWithCap(pendingLineBuffer, buffer.AsSpan(0, cut), lines, ref unitFilter);
                    offset += cut;
                    if (onBatchLines is not null && lines.Count > 0)
                    {
                        onBatchLines(lines);
                        lines.Clear();
                    }
                    onProgress?.Invoke();
                    if (maxBytes > 0 && (offset - startOffset) >= maxBytes)
                        break;
                    continue;
                }

                // Slice lines directly on UTF-8 bytes to avoid multi-megabyte LOH UTF-16 string allocations.
                ReadOnlySpan<byte> chunkBytes = buffer.AsSpan(0, lf + 1);
                int consumedInBuffer = 0;
                if (pendingLineBuffer.Length > 0)
                {
                    int firstNl = chunkBytes.IndexOf((byte)'\n');
                    if (firstNl >= 0)
                    {
                        ReadOnlySpan<byte> firstSegment = chunkBytes[..firstNl].TrimEnd((byte)'\r');
                        if (!firstSegment.IsEmpty)
                        {
                            AppendUtf8BytesWithCap(pendingLineBuffer, firstSegment, lines, ref unitFilter);
                        }
                        if (pendingLineBuffer.Length > 0)
                        {
                            EmitDecodedLine(lines, pendingLineBuffer.ToString().TrimEnd('\r'), ref unitFilter, offset + firstNl + 1);
                            pendingLineBuffer.Clear();
                        }
                        consumedInBuffer = firstNl + 1;
                        chunkBytes = chunkBytes[(firstNl + 1)..];
                    }
                }

                while (true)
                {
                    int nl = chunkBytes.IndexOf((byte)'\n');
                    if (nl < 0)
                        break;

                    consumedInBuffer += nl + 1;
                    ReadOnlySpan<byte> lineBytes = chunkBytes[..nl].TrimEnd((byte)'\r');
                    EmitUtf8Line(lines, lineBytes, ref unitFilter, lineEndOffset: offset + consumedInBuffer);
                    chunkBytes = chunkBytes[(nl + 1)..];
                }

                offset += lf + 1;
                if (onBatchLines is not null && lines.Count > 0)
                {
                    onBatchLines(lines);
                    lines.Clear();
                }
                onProgress?.Invoke();
                if (maxBytes > 0 && (offset - startOffset) >= maxBytes)
                    break;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return offset;
    }

    private static void AppendUtf8BytesWithCap(
        StringBuilder pendingLineBuffer,
        ReadOnlySpan<byte> utf8Bytes,
        List<string> lines,
        ref Utf8UnitLineFilter unitFilter)
    {
        if (utf8Bytes.IsEmpty)
        {
            return;
        }

        // Keep slice <= 32 KB so rented char[] stays well under the 85 KB LOH threshold.
        const int maxSliceBytes = 32 * 1024;
        Span<char> stackCharBuf = stackalloc char[1024];

        while (!utf8Bytes.IsEmpty)
        {
            int sliceLen = utf8Bytes.Length;
            if (sliceLen > maxSliceBytes)
            {
                sliceLen = FindSafeUtf8Boundary(utf8Bytes[..maxSliceBytes]);
                if (sliceLen <= 0)
                {
                    sliceLen = Math.Min(maxSliceBytes, utf8Bytes.Length);
                }
            }

            ReadOnlySpan<byte> slice = utf8Bytes[..sliceLen];
            int maxChars = Encoding.UTF8.GetMaxCharCount(slice.Length);
            if (maxChars <= stackCharBuf.Length)
            {
                int written = Encoding.UTF8.GetChars(slice, stackCharBuf);
                AppendPendingFragmentWithCap(pendingLineBuffer, stackCharBuf[..written], lines, ref unitFilter);
            }
            else
            {
                char[] rented = ArrayPool<char>.Shared.Rent(maxChars);
                try
                {
                    int written = Encoding.UTF8.GetChars(slice, rented);
                    AppendPendingFragmentWithCap(pendingLineBuffer, rented.AsSpan(0, written), lines, ref unitFilter);
                }
                finally
                {
                    ArrayPool<char>.Shared.Return(rented);
                }
            }

            utf8Bytes = utf8Bytes[sliceLen..];
        }
    }

    private static void AppendPendingFragmentWithCap(
        StringBuilder pendingLineBuffer,
        ReadOnlySpan<char> fragment,
        List<string> lines,
        ref Utf8UnitLineFilter unitFilter)
    {
        int available = MaxPendingLineChars - pendingLineBuffer.Length;
        if (fragment.Length <= available)
        {
            pendingLineBuffer.Append(fragment);
            return;
        }

        if (pendingLineBuffer.Length > 0)
        {
            EmitDecodedLine(lines, pendingLineBuffer.ToString().TrimEnd('\r'), ref unitFilter);
            pendingLineBuffer.Clear();
        }

        if (fragment.Length > MaxPendingLineChars)
        {
            EmitDecodedLine(lines, new string(fragment[..MaxPendingLineChars]).TrimEnd('\r'), ref unitFilter);
        }
        else
        {
            pendingLineBuffer.Append(fragment);
        }
    }

    private static int ReadExactUpTo(FileStream fs, byte[] buffer, int count)
    {
        int got = 0;
        while (got < count)
        {
            int n = fs.Read(buffer, got, count - got);
            if (n <= 0) break;
            got += n;
        }
        return got;
    }

    private static int FindSafeUtf8Boundary(ReadOnlySpan<byte> buffer)
    {
        if (buffer.Length <= 0)
            return 0;

        int idx = buffer.Length - 1;
        if (buffer[idx] < 0x80)
            return buffer.Length;

        int contBytes = 0;
        while (idx > 0 && (buffer[idx] & 0xC0) == 0x80 && contBytes < 3)
        {
            contBytes++;
            idx--;
        }

        byte lead = buffer[idx];
        if (lead < 0xC0)
        {
            return idx > 0 ? idx : buffer.Length;
        }

        int expectedLen = lead switch
        {
            >= 0xF0 => 4,
            >= 0xE0 => 3,
            _ => 2
        };

        return (1 + contBytes) < expectedLen ? idx : buffer.Length;
    }

    private static void CaptureFingerprints(FileStream fs, long length, long currentOffset, LogTailState state)
    {
        ProbeHeadSampleAndFirstLine(
            fs,
            length,
            HeadFingerprintBytes,
            includeFirstLine: true,
            out int newHeadLen,
            out ulong headFingerprint,
            out string firstLine);

        state.HeadSampleLength = newHeadLen;
        state.HeadFingerprint = headFingerprint;
        state.FirstLineFingerprint = firstLine;

        int newTailLen = currentOffset > 0 ? (int)Math.Min(currentOffset, (long)TailFingerprintBytes) : 0;
        state.TailSampleLength = newTailLen;
        state.TailFingerprint = newTailLen > 0
            ? ComputeRegionFingerprint(fs, currentOffset - newTailLen, newTailLen)
            : 0UL;

        long safeOffset = state.SafeCheckpointOffset;
        if (safeOffset <= 0 || safeOffset > length)
        {
            state.SafeCheckpointTailSampleLength = 0;
            state.SafeCheckpointTailFingerprint = 0UL;
        }
        else if (safeOffset == currentOffset)
        {
            state.SafeCheckpointTailSampleLength = state.TailSampleLength;
            state.SafeCheckpointTailFingerprint = state.TailFingerprint;
        }
        else
        {
            int safeTailLen = (int)Math.Min(safeOffset, (long)TailFingerprintBytes);
            state.SafeCheckpointTailSampleLength = safeTailLen;
            state.SafeCheckpointTailFingerprint = safeTailLen > 0
                ? ComputeRegionFingerprint(fs, safeOffset - safeTailLen, safeTailLen)
                : 0UL;
        }
    }

    private static int ReadUnbufferedAt(FileStream fs, long startOffset, byte[] buffer, int byteCount)
    {
        int got = 0;
        while (got < byteCount)
        {
            int n = RandomAccess.Read(fs.SafeFileHandle, buffer.AsSpan(got, byteCount - got), startOffset + got);
            if (n <= 0)
                break;
            got += n;
        }
        return got;
    }

    private static ulong ComputeRegionFingerprint(FileStream fs, long startOffset, int byteCount)
    {
        if (byteCount <= 0 || startOffset < 0)
            return 0UL;

        byte[] buf = ArrayPool<byte>.Shared.Rent(byteCount);
        try
        {
            int got = ReadUnbufferedAt(fs, startOffset, buf, byteCount);
            return ComputeFnv1a64(buf.AsSpan(0, got));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    private static ulong ComputeFnv1a64(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
            return 0UL;

        ulong hash = 14695981039346656037UL;
        for (int i = 0; i < data.Length; i++)
        {
            hash ^= data[i];
            hash *= 1099511628211UL;
        }
        return hash;
    }

    private static void ProbeHeadSampleAndFirstLine(
        FileStream fs,
        long length,
        int fingerprintBytes,
        bool includeFirstLine,
        out int sampledFingerprintLen,
        out ulong headFingerprint,
        out string firstLine)
    {
        sampledFingerprintLen = 0;
        headFingerprint = 0UL;
        firstLine = string.Empty;

        int targetReadBytes = includeFirstLine
            ? Math.Max(HeadFingerprintBytes, fingerprintBytes)
            : fingerprintBytes;
        int probeLen = (int)Math.Min(length, (long)targetReadBytes);
        if (probeLen <= 0)
            return;

        byte[] buf = ArrayPool<byte>.Shared.Rent(probeLen);
        try
        {
            int got = ReadUnbufferedAt(fs, 0, buf, probeLen);
            if (got <= 0)
                return;

            if (fingerprintBytes > 0)
            {
                sampledFingerprintLen = Math.Min(got, fingerprintBytes);
                headFingerprint = ComputeFnv1a64(buf.AsSpan(0, sampledFingerprintLen));
            }

            if (includeFirstLine)
            {
                int scanStart = 0;
                while (scanStart < got)
                {
                    int lf = Array.IndexOf(buf, (byte)10, scanStart, got - scanStart);
                    if (lf < 0)
                        break;

                    string line = Encoding.UTF8.GetString(buf, scanStart, lf - scanStart).TrimEnd('\r');
                    if (!string.IsNullOrWhiteSpace(line))
                    {
                        firstLine = line.Length > MaxFirstLineFingerprintChars
                            ? line[..MaxFirstLineFingerprintChars]
                            : line;
                        break;
                    }

                    scanStart = lf + 1;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }
}
