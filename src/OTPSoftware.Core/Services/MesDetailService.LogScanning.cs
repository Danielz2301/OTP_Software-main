using System.Buffers;
using System.Globalization;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using OTPSoftware.Core.Caching;
using OTPSoftware.Core.Helpers;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;

namespace OTPSoftware.Core.Services;

public sealed partial class MesDetailService
{
    public IReadOnlyList<MesPanelDetailRecord> FindMesPanelDetails(
        string mesLogPath,
        string panelName,
        int maxRotatedFiles = 5,
        long chunkBytes = 4 * 1024 * 1024,
        CancellationToken cancellationToken = default) =>
        FindMesPanelDetails(mesLogPath, panelName, machine: null, maxRotatedFiles, chunkBytes, cancellationToken);

    public Task<IReadOnlyList<MesPanelDetailRecord>> FindMesPanelDetailsAsync(
        string mesLogPath,
        string panelName,
        string? machine = null,
        int maxRotatedFiles = 5,
        long chunkBytes = 4 * 1024 * 1024,
        CancellationToken cancellationToken = default) =>
        FindMesPanelDetailsCoreAsync(mesLogPath, panelName, machine, maxRotatedFiles, chunkBytes, cancellationToken);

    public IReadOnlyList<MesPanelDetailRecord> FindMesPanelDetails(
        string mesLogPath,
        string panelName,
        string? machine,
        int maxRotatedFiles = 5,
        long chunkBytes = 4 * 1024 * 1024,
        CancellationToken cancellationToken = default)
    {
        if (!TryNormalizePanelLookup(panelName, machine, cancellationToken, out string targetPanel, out string trimmedMachine))
        {
            return [];
        }

        var unloadOrHistory = FindCachedOrHistoryMesDetailsSync(targetPanel, trimmedMachine, cancellationToken);
        if (unloadOrHistory.Count > 0)
        {
            return unloadOrHistory;
        }

        return ScanMesFamilyForPanel(mesLogPath, targetPanel, trimmedMachine, maxRotatedFiles, chunkBytes, cancellationToken);
    }

    public Task<IReadOnlyList<MesPanelDetailRecord>> FindCachedOrHistoryMesDetailsAsync(
        string panelName,
        string? machine = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryNormalizePanelLookup(panelName, machine, cancellationToken, out string targetPanel, out string trimmedMachine))
        {
            return Task.FromResult<IReadOnlyList<MesPanelDetailRecord>>([]);
        }

        return FindCachedOrHistoryMesDetailsCoreAsync(targetPanel, trimmedMachine, cancellationToken);
    }

    private async Task<IReadOnlyList<MesPanelDetailRecord>> FindMesPanelDetailsCoreAsync(
        string mesLogPath,
        string panelName,
        string? machine,
        int maxRotatedFiles,
        long chunkBytes,
        CancellationToken cancellationToken)
    {
        if (!TryNormalizePanelLookup(panelName, machine, cancellationToken, out string targetPanel, out string trimmedMachine))
        {
            return [];
        }

        var unloadOrHistory = await FindCachedOrHistoryMesDetailsCoreAsync(targetPanel, trimmedMachine, cancellationToken)
            .ConfigureAwait(false);
        if (unloadOrHistory.Count > 0)
        {
            return unloadOrHistory;
        }

        return ScanMesFamilyForPanel(mesLogPath, targetPanel, trimmedMachine, maxRotatedFiles, chunkBytes, cancellationToken);
    }

    private IReadOnlyList<MesPanelDetailRecord> FindCachedOrHistoryMesDetailsSync(
        string targetPanel,
        string trimmedMachine,
        CancellationToken cancellationToken)
    {
        string? queryMachine = trimmedMachine.Length > 0 ? trimmedMachine : null;
        IReadOnlyList<UnloadRecordInfo> tier1Runs = _unloadStore.GetRuns(queryMachine, targetPanel);
        IReadOnlyList<UnloadRecordInfo> tier2Runs = [];

        if (_historyStore is not null)
        {
            try
            {
                tier2Runs = SynchronizationContext.Current is not null
                    ? Task.Run(
                        () => _historyStore.QueryUnloadRunsByPanelAsync(
                            queryMachine,
                            targetPanel,
                            maxRuns: UnloadEnrichmentStore.MaxRunsPerPanel,
                            ct: cancellationToken),
                        cancellationToken).GetAwaiter().GetResult()
                    : _historyStore.QueryUnloadRunsByPanelAsync(
                        queryMachine,
                        targetPanel,
                        maxRuns: UnloadEnrichmentStore.MaxRunsPerPanel,
                        ct: cancellationToken).GetAwaiter().GetResult();

                cancellationToken.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                // Tier-2 SQLite failure must never block Tier-1 RAM or Tier-3 MES_1.log fallback.
            }
        }

        return BuildMergedUnloadDetails(tier1Runs, tier2Runs);
    }

    private async Task<IReadOnlyList<MesPanelDetailRecord>> FindCachedOrHistoryMesDetailsCoreAsync(
        string targetPanel,
        string trimmedMachine,
        CancellationToken cancellationToken)
    {
        string? queryMachine = trimmedMachine.Length > 0 ? trimmedMachine : null;
        IReadOnlyList<UnloadRecordInfo> tier1Runs = _unloadStore.GetRuns(queryMachine, targetPanel);
        IReadOnlyList<UnloadRecordInfo> tier2Runs = [];

        if (_historyStore is not null)
        {
            try
            {
                tier2Runs = await _historyStore
                    .QueryUnloadRunsByPanelAsync(
                        queryMachine,
                        targetPanel,
                        maxRuns: UnloadEnrichmentStore.MaxRunsPerPanel,
                        ct: cancellationToken)
                    .ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                // Tier-2 SQLite failure must never block Tier-1 RAM or Tier-3 MES_1.log fallback.
            }
        }

        return BuildMergedUnloadDetails(tier1Runs, tier2Runs);
    }

    private IReadOnlyList<MesPanelDetailRecord> BuildMergedUnloadDetails(
        IReadOnlyList<UnloadRecordInfo> tier1Runs,
        IReadOnlyList<UnloadRecordInfo> tier2Runs)
    {
        IReadOnlyList<UnloadRecordInfo> mergedRuns = MergeTier1AndTier2UnloadRuns(tier1Runs, tier2Runs);
        return mergedRuns.Count > 0
            ? ConvertMesRunsToDetails(mergedRuns, ensureChronologicalOrder: false)
            : [];
    }

    private static bool TryNormalizePanelLookup(
        string panelName,
        string? machine,
        CancellationToken cancellationToken,
        out string targetPanel,
        out string trimmedMachine)
    {
        targetPanel = string.Empty;
        trimmedMachine = string.Empty;

        if (string.IsNullOrWhiteSpace(panelName))
            return false;

        targetPanel = panelName.Trim();
        if (string.IsNullOrEmpty(targetPanel))
            return false;

        trimmedMachine = string.IsNullOrWhiteSpace(machine) ? string.Empty : machine.Trim();

        cancellationToken.ThrowIfCancellationRequested();
        return true;
    }

    private IReadOnlyList<MesPanelDetailRecord> ScanMesFamilyForPanel(
        string mesLogPath,
        string targetPanel,
        string trimmedMachine,
        int maxRotatedFiles,
        long chunkBytes,
        CancellationToken cancellationToken)
    {
        var results = new List<MesPanelDetailRecord>();
        if (string.IsNullOrWhiteSpace(mesLogPath))
            return results;

        var resolvedFamily = LogFileFamilyHelper.ResolveLogFileFamily(
            mesLogPath,
            maxRotatedFiles,
            includeFirstTimestamps: false,
            cancellationToken: cancellationToken);

        string activeLookupPath = LogFileFamilyHelper.ResolveActiveLogPath(mesLogPath);
        var primaryInfo = new FileInfo(activeLookupPath);
        if (!primaryInfo.Exists && !string.Equals(activeLookupPath, mesLogPath, StringComparison.OrdinalIgnoreCase))
        {
            primaryInfo = new FileInfo(mesLogPath);
        }

        // Order oldest -> newest so multi-run panels spanning rotated + active files preserve chronological order
        // and cross-file adjacent SEND/RECV payloads merge cleanly.
        var filesToSearch = new List<string>();
        if (resolvedFamily is { OldestToNewest.Count: > 0 })
        {
            foreach (var entry in resolvedFamily.OldestToNewest)
            {
                filesToSearch.Add(entry.Path);
            }
        }
        else if (primaryInfo.Exists)
        {
            filesToSearch.Add(primaryInfo.FullName);
        }

        if (filesToSearch.Count == 0)
            return results;

        FileInfo anchorInfo = primaryInfo.Exists ? primaryInfo : new FileInfo(filesToSearch[^1]);
        var familyStampBuilder = new StringBuilder();
        var fileStamps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (string candidatePath in filesToSearch)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fi = string.Equals(candidatePath, anchorInfo.FullName, StringComparison.OrdinalIgnoreCase)
                ? anchorInfo
                : new FileInfo(candidatePath);
            if (TryGetFileStamp(fi, out long len, out string curStamp, cancellationToken) && len > 0)
            {
                fileStamps[candidatePath] = curStamp;
                familyStampBuilder.Append(candidatePath).Append('=').Append(curStamp).Append(';');
            }
        }

        if (fileStamps.Count == 0 && !TryGetFileStamp(anchorInfo, out _, out _, cancellationToken))
            return results;

        string primaryStamp = $"{familyStampBuilder}|{maxRotatedFiles}";
        string cacheKey = $"{anchorInfo.FullName}|{trimmedMachine}|{targetPanel}";

        if (_cache.TryGetValue(cacheKey, out var cachedEntry) &&
            cachedEntry is not null &&
            string.Equals(cachedEntry.PrimaryStamp, primaryStamp, StringComparison.Ordinal))
        {
            return cachedEntry.Results;
        }

        string needle = $"<PANELNAME>{targetPanel}</PANELNAME>";
        byte[]? lowerAsciiNeedle = Ascii.IsValid(needle)
            ? Encoding.ASCII.GetBytes(needle.ToLowerInvariant())
            : null;
        long effectiveChunk = Math.Max(64 * 1024, chunkBytes);
        const int headGuardBytes = 8192;
        // Must exceed headGuardBytes (8192) + max body (32768) + max return tail (4000) so records near boundaries keep their return tail.
        const int overlapBytes = 49152;
        string matchedSourceFile = "";
        string matchedSourceStamp = "";
        var observedStampBuilder = new StringBuilder();
        bool hadReadError = false;
        RawMesHit? lastRawHit = null;

        foreach (string currentPath in filesToSearch)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!fileStamps.TryGetValue(currentPath, out string? preOpenStamp))
                continue;

            var chunkGroups = new List<List<RawMesHit>>();
            string observedStamp = preOpenStamp;

            try
            {
                using Stream fs = OpenSharedReadStream(currentPath, preOpenStamp, out observedStamp, cancellationToken);
                long fileLen = fs.Length;
                if (fileLen <= 0)
                    continue;

                long chunkEnd = fileLen;
                long processedFromByte = fileLen + 1;
                int maxBufSize = (int)Math.Min(fileLen, effectiveChunk);
                byte[] buffer = ArrayPool<byte>.Shared.Rent(maxBufSize);
                try
                {
                    while (chunkEnd > 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        long chunkStart = Math.Max(0, chunkEnd - effectiveChunk);
                        int readLen = (int)(chunkEnd - chunkStart);

                        fs.Seek(chunkStart, SeekOrigin.Begin);
                        int got = ReadFullyUpTo(fs, buffer, readLen, cancellationToken, out bool hadShortRead);
                        if (hadShortRead)
                        {
                            hadReadError = true;
                        }
                        if (got <= 0) break;

                        int decodeStart = 0;
                        if (chunkStart > 0)
                        {
                            while (decodeStart < 4 && decodeStart < got && (buffer[decodeStart] & 0xC0) == 0x80)
                            {
                                decodeStart++;
                            }
                        }

                        long minValidByte = chunkStart == 0 ? 0 : chunkStart + headGuardBytes;
                        long maxValidByte = processedFromByte;
                        long nextProcessedFromByte = minValidByte;

                        var chunkHits = new List<RawMesHit>();

                        ReadOnlySpan<byte> chunkSpan = buffer.AsSpan(decodeStart, got - decodeStart);
                        int searchPos = 0;
                        while (TryFindNextPanelMatch(chunkSpan, searchPos, lowerAsciiNeedle, targetPanel, out int matchBytePos, out int nextSearchPos))
                        {
                            searchPos = nextSearchPos;

                            long absByte = chunkStart + decodeStart + matchBytePos;
                            if (absByte < minValidByte || absByte >= maxValidByte) continue;

                            int bodyEndRel = IndexOfAsciiIgnoreCase(chunkSpan[matchBytePos..], BodyEndTagLower);
                            if (bodyEndRel < 0)
                            {
                                continue;
                            }

                            int bodyEndByte = matchBytePos + bodyEndRel;
                            if (bodyEndRel > 32768)
                                continue;

                            ReadOnlySpan<byte> headerWindow = SliceMessageHeaderWindow(chunkSpan, matchBytePos);
                            if (IsRecvLuaThreadInHeader(chunkSpan, matchBytePos, headerWindow))
                                continue;

                            ReadOnlySpan<byte> bodySpanBytes = chunkSpan[matchBytePos..bodyEndByte];
                            if (IndexOfAsciiIgnoreCase(bodySpanBytes, OtpDefectCodeOpenLower) < 0 &&
                                IndexOfAsciiIgnoreCase(bodySpanBytes, OtpDefectValueOpenLower) < 0)
                            {
                                continue;
                            }

                            // Decode ONLY the small enclosing message slice (~1-9 KB) instead of the entire 4 MB buffer (zero LOH allocation).
                            string bodyChunk = Encoding.UTF8.GetString(bodySpanBytes);

                            string? returnChunk = null;
                            int msgTailLimit = Math.Min(chunkSpan.Length - bodyEndByte, 4000);
                            if (msgTailLimit > 0)
                            {
                                ReadOnlySpan<byte> msgTailSearch = chunkSpan.Slice(bodyEndByte, msgTailLimit);
                                int msgRelEnd = IndexOfAsciiIgnoreCase(msgTailSearch, MessageEndTagLower);
                                if (msgRelEnd > 0)
                                {
                                    returnChunk = Encoding.UTF8.GetString(msgTailSearch[..msgRelEnd]);
                                }
                            }

                            int utf8SafeOffset = 0;
                            while (utf8SafeOffset < headerWindow.Length && (headerWindow[utf8SafeOffset] & 0xC0) == 0x80)
                            {
                                utf8SafeOffset++;
                            }
                            string headerChunk = Encoding.UTF8.GetString(headerWindow[utf8SafeOffset..]);

                            if (TryExtractRawMesHit(bodyChunk, returnChunk, headerChunk) is { } hit)
                            {
                                chunkHits.Add(hit);
                            }
                        }

                        if (chunkHits.Count > 0)
                        {
                            chunkGroups.Add(chunkHits);
                        }

                        if (chunkStart <= 0) break;
                        processedFromByte = nextProcessedFromByte;
                        chunkEnd = Math.Min(fileLen, chunkStart + overlapBytes);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }

                observedStampBuilder.Append(currentPath).Append('=').Append(observedStamp).Append(';');
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                // Transient share lock or file rotation between enumeration and read; continue remaining files.
                hadReadError = true;
                observedStampBuilder.Append(currentPath).Append('=').Append(preOpenStamp).Append(';');
            }

            if (chunkGroups.Count > 0)
            {
                int addedForFile = 0;
                for (int g = chunkGroups.Count - 1; g >= 0; g--)
                {
                    foreach (var raw in chunkGroups[g])
                    {
                        if (results.Count > 0 &&
                            lastRawHit is not null &&
                            ShouldMergeSendRecvHit(lastRawHit, raw, results[^1]))
                        {
                            var merged = results[^1];
                            if (!string.IsNullOrEmpty(raw.TxTime))
                            {
                                merged = merged with { LogTime = raw.TxTime };
                            }
                            if (raw.HasReturnCode || raw.MesResult != "Successful")
                            {
                                merged = merged with { MesResult = raw.MesResult };
                            }
                            results[^1] = merged;
                            lastRawHit = raw;
                            continue;
                        }

                        var entry = new MesPanelDetailRecord
                        {
                            Machine = trimmedMachine,
                            PanelName = targetPanel,
                            LogTime = raw.LogTime,
                            TestResult = raw.TestResult,
                            MesResult = raw.MesResult,
                            RoiLocation = raw.RoiLocation,
                            DefectCodes = raw.DefectCodes,
                            OtpDefectCode = raw.OtpDefectCode,
                            OtpDefectValue = raw.OtpDefectValue,
                            SourceFile = currentPath,
                            Parameters = ConvertFromOtpDefectDetail(raw.CodeRaw, raw.ValRaw)
                        };
                        results.Add(entry);
                        lastRawHit = raw;
                        addedForFile++;
                    }
                }

                if (addedForFile > 0)
                {
                    matchedSourceFile = currentPath;
                    matchedSourceStamp = observedStamp;
                }
            }
        }

        var finalArray = results.ToArray();
        if (finalArray.Length > 0 && !hadReadError)
        {
            string finalPrimaryStamp = $"{observedStampBuilder}|{maxRotatedFiles}";
            _cache.Set(
                cacheKey,
                new CacheEntry(
                    finalPrimaryStamp,
                    matchedSourceFile,
                    matchedSourceStamp,
                    finalArray
                )
            );
        }

        return finalArray;
    }

    public IReadOnlyList<MesPanelDetailRecord> ExtractRecentPanelRecords(
        string mesLogPath,
        int maxBytes = 8 * 1024 * 1024) =>
        ExtractRecentPanelRecords(mesLogPath, machine: null, maxBytes, CancellationToken.None);

    public IReadOnlyList<MesPanelDetailRecord> ExtractRecentPanelRecords(
        string mesLogPath,
        int maxBytes,
        CancellationToken cancellationToken) =>
        ExtractRecentPanelRecords(mesLogPath, machine: null, maxBytes, cancellationToken);

    public IReadOnlyList<MesPanelDetailRecord> ExtractRecentPanelRecords(
        string mesLogPath,
        string? machine,
        int maxBytes = 8 * 1024 * 1024,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(mesLogPath))
        {
            return [];
        }

        cancellationToken.ThrowIfCancellationRequested();

        string trimmedMachine = string.IsNullOrWhiteSpace(machine) ? string.Empty : machine.Trim();

        string activeLookupPath = LogFileFamilyHelper.ResolveActiveLogPath(mesLogPath);
        var info = new FileInfo(activeLookupPath);
        if (!info.Exists && !string.Equals(activeLookupPath, mesLogPath, StringComparison.OrdinalIgnoreCase))
        {
            info = new FileInfo(mesLogPath);
        }

        if (!TryGetFileStamp(info, out long preOpenLen, out string preOpenStamp, cancellationToken) || preOpenLen <= 0)
        {
            return [];
        }

        string cacheKey = $"BULK_SPC|{info.FullName}|{maxBytes}|{trimmedMachine}";
        if (_spcScanCache.TryGetValue(cacheKey, out var cached) && cached is not null && cached.PrimaryStamp == preOpenStamp)
        {
            return cached.Results;
        }

        var results = new List<MesPanelDetailRecord>();
        byte[]? buffer = null;
        string actualStamp = preOpenStamp;
        bool hadReadError = false;

        try
        {
            using Stream fs = OpenSharedReadStream(info.FullName, preOpenStamp, out actualStamp, cancellationToken);

            // Compute actual length & stamp directly from the opened stream to prevent FileInfo vs FileStream TOCTOU.
            long fileLen = fs.Length;
            if (fileLen <= 0)
            {
                return [];
            }

            if (_spcScanCache.TryGetValue(cacheKey, out cached) && cached is not null && cached.PrimaryStamp == actualStamp)
            {
                return cached.Results;
            }

            int readLen = (int)Math.Min(fileLen, Math.Max(64 * 1024, maxBytes));
            long startOffset = fileLen - readLen;
            buffer = ArrayPool<byte>.Shared.Rent(readLen);

            fs.Seek(startOffset, SeekOrigin.Begin);
            int got = ReadFullyUpTo(fs, buffer, readLen, cancellationToken, out bool hadShortRead);
            if (hadShortRead)
            {
                hadReadError = true;
            }

            if (got <= 0)
            {
                return [];
            }

            int decodeStart = 0;
            if (startOffset > 0)
            {
                while (decodeStart < 4 && decodeStart < got && (buffer[decodeStart] & 0xC0) == 0x80)
                {
                    decodeStart++;
                }

                // Skip the leading mid-line fragment so line-prefix guards (e.g. recv[LUATHREAD]) are never sliced off.
                int firstNl = buffer.AsSpan(decodeStart, got - decodeStart).IndexOf((byte)'\n');
                if (firstNl >= 0 && firstNl < Math.Min(got - decodeStart - 1, 65536))
                {
                    decodeStart += firstNl + 1;
                }
            }

            ReadOnlySpan<byte> chunkSpan = buffer.AsSpan(decodeStart, got - decodeStart);
            int searchPos = 0;
            var recentPanelStates = new Dictionary<string, RecentPanelSendRecvState>(StringComparer.OrdinalIgnoreCase);
            int stateSequence = 0;
            while (searchPos < chunkSpan.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int relPanelOpen = IndexOfAsciiIgnoreCase(chunkSpan[searchPos..], PanelNameOpenLower);
                if (relPanelOpen < 0)
                {
                    break;
                }

                int panelOpenPos = searchPos + relPanelOpen;
                int panelContentStart = panelOpenPos + PanelNameOpenLower.Length;
                if (panelContentStart >= chunkSpan.Length)
                {
                    break;
                }

                int panelSearchWin = Math.Min(chunkSpan.Length - panelContentStart, 256);
                int relPanelClose = IndexOfAsciiIgnoreCase(chunkSpan.Slice(panelContentStart, panelSearchWin), PanelNameCloseLower);
                if (relPanelClose < 0)
                {
                    searchPos = panelContentStart;
                    continue;
                }

                int bodyEndRel = IndexOfAsciiIgnoreCase(chunkSpan[panelOpenPos..], BodyEndTagLower);
                if (bodyEndRel < 0 || bodyEndRel > 32768)
                {
                    searchPos = panelContentStart + relPanelClose + PanelNameCloseLower.Length;
                    continue;
                }

                int bodyEndByte = panelOpenPos + bodyEndRel;
                ReadOnlySpan<byte> headerWindow = SliceMessageHeaderWindow(chunkSpan, panelOpenPos);
                if (IsRecvLuaThreadInHeader(chunkSpan, panelOpenPos, headerWindow))
                {
                    searchPos = bodyEndByte + BodyEndTagLower.Length;
                    continue;
                }

                ReadOnlySpan<byte> bodySpanBytes = chunkSpan[panelOpenPos..bodyEndByte];
                if (HasProhibitedDtdBytes(headerWindow) || HasProhibitedDtdBytes(bodySpanBytes))
                {
                    searchPos = bodyEndByte + BodyEndTagLower.Length;
                    continue;
                }

                int valOpenRel = IndexOfAsciiIgnoreCase(bodySpanBytes, OtpDefectValueOpenLower);
                if (valOpenRel < 0)
                {
                    searchPos = bodyEndByte + BodyEndTagLower.Length;
                    continue;
                }

                int valContentStart = valOpenRel + OtpDefectValueOpenLower.Length;
                int valCloseRel = IndexOfAsciiIgnoreCase(bodySpanBytes[valContentStart..], OtpDefectValueCloseLower);
                if (valCloseRel <= 0)
                {
                    searchPos = bodyEndByte + BodyEndTagLower.Length;
                    continue;
                }

                string panelName = Encoding.UTF8.GetString(chunkSpan.Slice(panelContentStart, relPanelClose)).Trim();
                string otpDefectVal = Encoding.UTF8.GetString(bodySpanBytes.Slice(valContentStart, valCloseRel)).Trim();

                if (!string.IsNullOrEmpty(panelName) && !string.IsNullOrEmpty(otpDefectVal) && otpDefectVal != "[]")
                {
                    TryRecordBulkMesHit(
                        recentPanelStates,
                        ref stateSequence,
                        trimmedMachine,
                        panelName,
                        otpDefectVal,
                        info.FullName,
                        headerWindow,
                        bodySpanBytes,
                        fallbackBlockTimestamp: null,
                        results);
                }

                searchPos = bodyEndByte + BodyEndTagLower.Length;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            return [];
        }
        finally
        {
            if (buffer is not null)
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        var arr = results.ToArray();
        if (!hadReadError)
        {
            _spcScanCache.Set(cacheKey, new CacheEntry(actualStamp, info.FullName, actualStamp, arr));
        }
        return arr;
    }

    private const int WindowChunkBytes = 4 * 1024 * 1024;
    private const int WindowHeaderLookbackBytes = 8192;

    private static ReadOnlySpan<byte> SliceMessageHeaderWindow(ReadOnlySpan<byte> chunkSpan, int panelOpenPos)
    {
        int lookbackStart = Math.Max(0, panelOpenPos - WindowHeaderLookbackBytes);
        ReadOnlySpan<byte> headerWindow = chunkSpan[lookbackStart..panelOpenPos];
        int prevMsgEnd = IndexOfLastAsciiIgnoreCase(headerWindow, MessageEndTagLower);
        if (prevMsgEnd >= 0)
        {
            headerWindow = headerWindow[(prevMsgEnd + MessageEndTagLower.Length)..];
        }

        int prevBodyEnd = IndexOfLastAsciiIgnoreCase(headerWindow, BodyEndTagLower);
        if (prevBodyEnd >= 0)
        {
            headerWindow = headerWindow[(prevBodyEnd + BodyEndTagLower.Length)..];
        }

        return headerWindow;
    }
    private const int MaxWindowScanRecords = 100_000;
    private const long MaxWindowScanBytes = 256L * 1024 * 1024;
    private static readonly TimeSpan WindowPruneMargin = TimeSpan.FromHours(1);

    private static ReadOnlySpan<byte> OtpDefectValueCloseLower => "</otpdefectvalue>"u8;
    private static ReadOnlySpan<byte> TransactionStartTimeOpenLower => "<transactionstarttime>"u8;
    private static ReadOnlySpan<byte> TransactionStartTimeCloseLower => "</transactionstarttime>"u8;

    /// <summary>
    /// Streams MES panel records across rotated archives and the active log within [startTime, endTime].
    /// </summary>
    public IReadOnlyList<MesPanelDetailRecord> ExtractPanelRecordsInWindow(
        string mesLogPath,
        DateTime? startTime,
        DateTime? endTime,
        int maxRotatedFiles = 15,
        int maxBytes = 8 * 1024 * 1024,
        CancellationToken cancellationToken = default) =>
        ExtractPanelRecordsInWindow(mesLogPath, startTime, endTime, machine: null, maxRotatedFiles, maxBytes, cancellationToken);

    public IReadOnlyList<MesPanelDetailRecord> ExtractPanelRecordsInWindow(
        string mesLogPath,
        DateTime? startTime,
        DateTime? endTime,
        string? machine,
        int maxRotatedFiles = 15,
        int maxBytes = 8 * 1024 * 1024,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(mesLogPath))
        {
            return [];
        }

        cancellationToken.ThrowIfCancellationRequested();

        string trimmedMachine = string.IsNullOrWhiteSpace(machine) ? string.Empty : machine.Trim();

        if (!startTime.HasValue && !endTime.HasValue)
        {
            return ExtractRecentPanelRecords(mesLogPath, trimmedMachine, maxBytes, cancellationToken);
        }

        if (startTime.HasValue && endTime.HasValue && startTime.Value > endTime.Value)
        {
            return [];
        }

        var family = LogFileFamilyHelper.ResolveLogFileFamily(
            mesLogPath,
            maxRotatedFiles: Math.Max(0, maxRotatedFiles),
            includeFirstTimestamps: true,
            cancellationToken: cancellationToken);
        if (family is null || family.OldestToNewest.Count == 0)
        {
            return [];
        }

        var candidateEntries = SelectWindowEntries(family.OldestToNewest, startTime, endTime);
        if (candidateEntries.Count == 0)
        {
            return [];
        }

        var liveEntries = new List<(string Path, long Length, string PreStamp)>(candidateEntries.Count);
        var stampBuilder = new StringBuilder();
        foreach (var entry in candidateEntries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fi = new FileInfo(entry.Path);
            if (!TryGetFileStamp(fi, out long len, out string entryStamp, cancellationToken) || len <= 0)
            {
                continue;
            }

            liveEntries.Add((fi.FullName, len, entryStamp));
            stampBuilder.Append(fi.FullName).Append('|').Append(entryStamp).Append(';');
        }

        if (liveEntries.Count == 0)
        {
            return [];
        }

        string combinedStamp = stampBuilder.ToString();
        string cacheKey = $"WIN_SPC|{family.Identity.ActiveFilePath}|{startTime?.Ticks ?? -1}|{endTime?.Ticks ?? -1}|{maxRotatedFiles}|{trimmedMachine}";
        if (_spcScanCache.TryGetValue(cacheKey, out var cached) &&
            cached is not null &&
            string.Equals(cached.PrimaryStamp, combinedStamp, StringComparison.Ordinal))
        {
            return cached.Results;
        }

        var results = new List<MesPanelDetailRecord>();
        long remainingScanBytes = MaxWindowScanBytes;
        var observedStampBuilder = new StringBuilder();
        bool hadReadError = false;
        var recentPanelStates = new Dictionary<string, RecentPanelSendRecvState>(StringComparer.OrdinalIgnoreCase);
        int stateSequence = 0;

        foreach (var (filePath, _, preStamp) in liveEntries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (remainingScanBytes <= 0 || results.Count >= MaxWindowScanRecords)
            {
                break;
            }

            string observedFileStamp = ScanMesFileInWindow(
                filePath,
                preStamp,
                trimmedMachine,
                startTime,
                endTime,
                results,
                ref remainingScanBytes,
                recentPanelStates,
                ref stateSequence,
                out bool readSucceeded,
                cancellationToken);
            if (!readSucceeded)
            {
                hadReadError = true;
            }
            if (!string.IsNullOrEmpty(observedFileStamp))
            {
                observedStampBuilder.Append(filePath).Append('|').Append(observedFileStamp).Append(';');
            }
        }

        string finalCombinedStamp = observedStampBuilder.Length > 0 ? observedStampBuilder.ToString() : combinedStamp;
        var arr = results.ToArray();
        if (!hadReadError)
        {
            _spcScanCache.Set(cacheKey, new CacheEntry(finalCombinedStamp, family.Identity.ActiveFilePath, finalCombinedStamp, arr));
        }
        return arr;
    }

    private static List<LogFileFamilyEntry> SelectWindowEntries(
        IReadOnlyList<LogFileFamilyEntry> oldestToNewest,
        DateTime? startTime,
        DateTime? endTime)
    {
        bool monotonicFirstTimestamps = HasMonotonicFirstTimestamps(oldestToNewest);
        var selected = new List<LogFileFamilyEntry>(oldestToNewest.Count);

        for (int i = 0; i < oldestToNewest.Count; i++)
        {
            var entry = oldestToNewest[i];
            if (!entry.Exists || entry.Length <= 0)
            {
                continue;
            }

            if (endTime.HasValue &&
                monotonicFirstTimestamps &&
                entry.FirstLogTimestamp.HasValue &&
                entry.FirstLogTimestamp.Value > endTime.Value + WindowPruneMargin)
            {
                continue;
            }

            if (startTime.HasValue)
            {
                if (entry.LastWriteTimeUtc.ToLocalTime() < startTime.Value - WindowPruneMargin)
                {
                    continue;
                }

                if (monotonicFirstTimestamps && HasSubsequentFileStartingBeforeCutoff(oldestToNewest, i, startTime.Value - WindowPruneMargin))
                {
                    continue;
                }
            }

            selected.Add(entry);
        }

        return selected;
    }

    private static bool HasMonotonicFirstTimestamps(IReadOnlyList<LogFileFamilyEntry> oldestToNewest)
    {
        DateTime? prev = null;
        for (int i = 0; i < oldestToNewest.Count; i++)
        {
            var ts = oldestToNewest[i].FirstLogTimestamp;
            if (!ts.HasValue)
            {
                continue;
            }

            if (prev.HasValue && ts.Value + WindowPruneMargin < prev.Value)
            {
                return false;
            }

            prev = ts.Value;
        }

        return true;
    }

    private static bool HasSubsequentFileStartingBeforeCutoff(
        IReadOnlyList<LogFileFamilyEntry> oldestToNewest,
        int currentIndex,
        DateTime cutoff)
    {
        for (int j = currentIndex + 1; j < oldestToNewest.Count; j++)
        {
            var nextTs = oldestToNewest[j].FirstLogTimestamp;
            if (nextTs.HasValue)
            {
                return nextTs.Value <= cutoff;
            }
        }

        return false;
    }

    private Stream OpenSharedReadStream(
        string path,
        string fallbackStamp,
        out string observedStamp,
        CancellationToken cancellationToken)
    {
        if (OpenReadStreamOverride is not null)
        {
            Stream custom = OpenReadStreamOverride(path);
            observedStamp = custom is FileStream customFs ? BuildStreamStamp(customFs) : fallbackStamp;
            return custom;
        }

        FileStream fs = FileIoRetryHelper.OpenSharedReadStreamWithRetry(
            path,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 65536,
            options: FileOptions.SequentialScan,
            cancellationToken: cancellationToken);
        observedStamp = BuildStreamStamp(fs);
        return fs;
    }

    private static int ReadFullyUpTo(
        Stream stream,
        byte[] buffer,
        int requestedBytes,
        CancellationToken cancellationToken,
        out bool hadShortRead)
    {
        int got = 0;
        while (got < requestedBytes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int n = stream.Read(buffer, got, requestedBytes - got);
            if (n <= 0)
                break;
            got += n;
        }

        hadShortRead = got < requestedBytes;
        return got;
    }

    private string ScanMesFileInWindow(
        string filePath,
        string fallbackStamp,
        string machine,
        DateTime? startTime,
        DateTime? endTime,
        List<MesPanelDetailRecord> results,
        ref long remainingScanBytes,
        Dictionary<string, RecentPanelSendRecvState> recentPanelStates,
        ref int stateSequence,
        out bool readSucceeded,
        CancellationToken cancellationToken)
    {
        readSucceeded = false;
        byte[]? buffer = null;
        try
        {
            using Stream fs = OpenSharedReadStream(filePath, fallbackStamp, out string actualStreamStamp, cancellationToken);

            long fileLength = fs.Length;
            if (fileLength <= 0)
            {
                readSucceeded = true;
                return string.Empty;
            }

            int bufSize = (int)Math.Min(fileLength, WindowChunkBytes);
            buffer = ArrayPool<byte>.Shared.Rent(bufSize);

            long chunkStart = 0;
            bool hadShortReadInFile = false;
            while (chunkStart < fileLength && remainingScanBytes > 0 && results.Count < MaxWindowScanRecords)
            {
                cancellationToken.ThrowIfCancellationRequested();

                int toRead = (int)Math.Min(bufSize, fileLength - chunkStart);
                fs.Seek(chunkStart, SeekOrigin.Begin);

                int got = ReadFullyUpTo(fs, buffer, toRead, cancellationToken, out bool hadShortRead);
                if (hadShortRead)
                {
                    hadShortReadInFile = true;
                }

                if (got <= 0)
                {
                    break;
                }

                remainingScanBytes -= got;
                bool isAtEof = chunkStart + got >= fileLength;
                ReadOnlySpan<byte> chunkSpan = buffer.AsSpan(0, got);

                int searchPos = 0;
                int consumedEnd = 0;
                long nextChunkStart = chunkStart + got;
                bool stoppedForSplitBlock = false;

                while (searchPos < got)
                {
                    int relPanelOpen = IndexOfAsciiIgnoreCase(chunkSpan[searchPos..], PanelNameOpenLower);
                    if (relPanelOpen < 0)
                    {
                        break;
                    }

                    int panelOpenPos = searchPos + relPanelOpen;
                    int panelContentStart = panelOpenPos + PanelNameOpenLower.Length;
                    if (panelContentStart >= got)
                    {
                        stoppedForSplitBlock = TryDeferSplitBlock(chunkStart, panelOpenPos, consumedEnd, isAtEof, ref nextChunkStart);
                        break;
                    }

                    int bodyEndRel = IndexOfAsciiIgnoreCase(chunkSpan[panelContentStart..], BodyEndTagLower);
                    if (bodyEndRel < 0)
                    {
                        if (TryDeferSplitBlock(chunkStart, panelOpenPos, consumedEnd, isAtEof, ref nextChunkStart))
                        {
                            stoppedForSplitBlock = true;
                            break;
                        }

                        searchPos = panelContentStart;
                        continue;
                    }

                    int bodyEndByte = panelContentStart + bodyEndRel;
                    int afterBodyEnd = bodyEndByte + BodyEndTagLower.Length;

                    int panelSearchWin = Math.Min(bodyEndByte - panelContentStart, 256);
                    int relPanelClose = IndexOfAsciiIgnoreCase(chunkSpan.Slice(panelContentStart, panelSearchWin), PanelNameCloseLower);
                    if (relPanelClose < 0)
                    {
                        searchPos = panelContentStart;
                        continue;
                    }

                    if (bodyEndByte - panelOpenPos > 32768)
                    {
                        searchPos = panelContentStart + relPanelClose + PanelNameCloseLower.Length;
                        consumedEnd = Math.Max(consumedEnd, searchPos);
                        continue;
                    }

                    ReadOnlySpan<byte> headerWindow = SliceMessageHeaderWindow(chunkSpan, panelOpenPos);
                    if (IsRecvLuaThreadInHeader(chunkSpan, panelOpenPos, headerWindow))
                    {
                        consumedEnd = afterBodyEnd;
                        searchPos = afterBodyEnd;
                        continue;
                    }

                    ReadOnlySpan<byte> bodySpan = chunkSpan[panelOpenPos..bodyEndByte];
                    int valOpenRel = IndexOfAsciiIgnoreCase(bodySpan, OtpDefectValueOpenLower);
                    if (valOpenRel < 0)
                    {
                        consumedEnd = afterBodyEnd;
                        searchPos = afterBodyEnd;
                        continue;
                    }

                    int valContentStart = valOpenRel + OtpDefectValueOpenLower.Length;
                    int valCloseRel = IndexOfAsciiIgnoreCase(bodySpan[valContentStart..], OtpDefectValueCloseLower);
                    if (valCloseRel <= 0)
                    {
                        consumedEnd = afterBodyEnd;
                        searchPos = afterBodyEnd;
                        continue;
                    }

                    ReadOnlySpan<byte> panelBytes = TrimAsciiWhitespace(chunkSpan.Slice(panelContentStart, relPanelClose));
                    ReadOnlySpan<byte> valBytes = TrimAsciiWhitespace(bodySpan.Slice(valContentStart, valCloseRel));
                    if (panelBytes.IsEmpty || valBytes.IsEmpty || valBytes.SequenceEqual("[]"u8))
                    {
                        consumedEnd = afterBodyEnd;
                        searchPos = afterBodyEnd;
                        continue;
                    }

                    if (HasProhibitedDtdBytes(headerWindow) || HasProhibitedDtdBytes(bodySpan))
                    {
                        consumedEnd = afterBodyEnd;
                        searchPos = afterBodyEnd;
                        continue;
                    }

                    if (!(TryResolveBlockTimestampUtf8(headerWindow, out DateTime blockTime) ||
                          TryResolveTransactionStartTimeUtf8(bodySpan, out blockTime)) ||
                        (startTime.HasValue && blockTime < startTime.Value) ||
                        (endTime.HasValue && blockTime > endTime.Value))
                    {
                        consumedEnd = afterBodyEnd;
                        searchPos = afterBodyEnd;
                        continue;
                    }

                    string panelName = Encoding.UTF8.GetString(panelBytes);
                    string otpDefectVal = Encoding.UTF8.GetString(valBytes);
                    if (TryRecordBulkMesHit(
                        recentPanelStates,
                        ref stateSequence,
                        machine,
                        panelName,
                        otpDefectVal,
                        filePath,
                        headerWindow,
                        bodySpan,
                        fallbackBlockTimestamp: blockTime,
                        results) &&
                        results.Count >= MaxWindowScanRecords)
                    {
                        break;
                    }

                    consumedEnd = afterBodyEnd;
                    searchPos = afterBodyEnd;
                }

                if (!stoppedForSplitBlock && !isAtEof)
                {
                    int tailOverlapStart = Math.Max(consumedEnd, got - WindowHeaderLookbackBytes);
                    if (tailOverlapStart > 0)
                    {
                        nextChunkStart = chunkStart + tailOverlapStart;
                    }
                }

                if (nextChunkStart <= chunkStart)
                {
                    nextChunkStart = chunkStart + Math.Max(1, got);
                }

                chunkStart = nextChunkStart;
            }

            readSucceeded = !hadShortReadInFile;
            return actualStreamStamp;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            // Keep already-collected records from prior accessible files; skip locked/unreadable file.
            return fallbackStamp;
        }
        finally
        {
            if (buffer is not null)
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }

    private static bool TryDeferSplitBlock(
        long chunkStart,
        int panelOpenPos,
        int consumedEnd,
        bool isAtEof,
        ref long nextChunkStart)
    {
        if (isAtEof)
        {
            return false;
        }

        int overlapStart = Math.Max(consumedEnd, panelOpenPos - WindowHeaderLookbackBytes);
        if (overlapStart <= 0)
        {
            return false;
        }

        nextChunkStart = chunkStart + overlapStart;
        return true;
    }

    private static bool HasProhibitedDtdBytes(ReadOnlySpan<byte> utf8Bytes) =>
        IndexOfAsciiIgnoreCase(utf8Bytes, "<!doctype"u8) >= 0 ||
        IndexOfAsciiIgnoreCase(utf8Bytes, "<!entity"u8) >= 0;

    private static ReadOnlySpan<byte> TrimAsciiWhitespace(ReadOnlySpan<byte> span)
    {
        int start = 0;
        while (start < span.Length && span[start] <= (byte)' ')
        {
            start++;
        }

        int end = span.Length - 1;
        while (end >= start && span[end] <= (byte)' ')
        {
            end--;
        }

        return start <= end ? span.Slice(start, end - start + 1) : ReadOnlySpan<byte>.Empty;
    }

    private static int IndexOfLastAsciiIgnoreCase(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> lowerAsciiNeedle)
    {
        if (lowerAsciiNeedle.IsEmpty || haystack.Length < lowerAsciiNeedle.Length)
        {
            return -1;
        }

        int lastIdx = -1;
        int offset = 0;
        while (offset <= haystack.Length - lowerAsciiNeedle.Length)
        {
            int rel = IndexOfAsciiIgnoreCase(haystack[offset..], lowerAsciiNeedle);
            if (rel < 0)
            {
                break;
            }

            lastIdx = offset + rel;
            offset = lastIdx + 1;
        }

        return lastIdx;
    }

    private static bool TryResolveBlockTimestampUtf8(ReadOnlySpan<byte> headerWindow, out DateTime timestamp) =>
        TryFindLastBracketTimestampUtf8(headerWindow, out timestamp) ||
        TryResolveTransactionStartTimeUtf8(headerWindow, out timestamp);

    private static bool TryResolveTransactionStartTimeUtf8(ReadOnlySpan<byte> span, out DateTime timestamp)
    {
        int txOpenRel = IndexOfLastAsciiIgnoreCase(span, TransactionStartTimeOpenLower);
        if (txOpenRel >= 0)
        {
            int contentStart = txOpenRel + TransactionStartTimeOpenLower.Length;
            int txCloseRel = IndexOfAsciiIgnoreCase(span[contentStart..], TransactionStartTimeCloseLower);
            if (txCloseRel > 0)
            {
                ReadOnlySpan<byte> txSpan = TrimAsciiWhitespace(span.Slice(contentStart, txCloseRel));
                if (TryParseFlexibleTimestampUtf8(txSpan, out timestamp))
                {
                    return true;
                }
            }
        }

        timestamp = default;
        return false;
    }

    private static ReadOnlySpan<byte> SliceHeaderFromLastBracketTimestampUtf8(
        ReadOnlySpan<byte> headerWindow,
        out DateTime? headerTimestamp)
    {
        if (TryFindLastBracketTimestampUtf8(headerWindow, out DateTime parsedTs, out int openBracketIdx))
        {
            headerTimestamp = parsedTs;
            return headerWindow[openBracketIdx..];
        }

        headerTimestamp = null;
        return headerWindow;
    }

    private static bool TryFindLastBracketTimestampUtf8(ReadOnlySpan<byte> span, out DateTime timestamp) =>
        TryFindLastBracketTimestampUtf8(span, out timestamp, out _);

    private static bool TryFindLastBracketTimestampUtf8(
        ReadOnlySpan<byte> span,
        out DateTime timestamp,
        out int openBracketIndex)
    {
        int pos = span.Length - 1;
        while (pos >= 20)
        {
            int closeIdx = span[..(pos + 1)].LastIndexOf((byte)']');
            if (closeIdx < 20)
            {
                break;
            }

            int searchOpenFrom = Math.Max(0, closeIdx - 32);
            int relOpen = span[searchOpenFrom..closeIdx].LastIndexOf((byte)'[');
            if (relOpen >= 0)
            {
                int openIdx = searchOpenFrom + relOpen;
                ReadOnlySpan<byte> inner = span.Slice(openIdx + 1, closeIdx - openIdx - 1);
                if (TryParseDelimitedTimestampUtf8(inner, out timestamp))
                {
                    openBracketIndex = openIdx;
                    return true;
                }
            }

            pos = closeIdx - 1;
        }

        timestamp = default;
        openBracketIndex = -1;
        return false;
    }

    private static bool TryParseFlexibleTimestampUtf8(ReadOnlySpan<byte> span, out DateTime timestamp)
    {
        if (TryParseDelimitedTimestampUtf8(span, out timestamp))
        {
            return true;
        }

        // Compact MES format: yyyyMMddHHmmss or yyyyMMddHHmmssfff
        if (span.Length is 14 or 17 &&
            TryParseFixedDigits(span.Slice(0, 4), out int year) &&
            TryParseFixedDigits(span.Slice(4, 2), out int month) &&
            TryParseFixedDigits(span.Slice(6, 2), out int day) &&
            TryParseFixedDigits(span.Slice(8, 2), out int hour) &&
            TryParseFixedDigits(span.Slice(10, 2), out int minute) &&
            TryParseFixedDigits(span.Slice(12, 2), out int second))
        {
            int ms = 0;
            if (span.Length == 17 && !TryParseFixedDigits(span.Slice(14, 3), out ms))
            {
                timestamp = default;
                return false;
            }

            return TryBuildLocalDateTime(year, month, day, hour, minute, second, ms, out timestamp);
        }

        timestamp = default;
        return false;
    }

    private static bool TryParseDelimitedTimestampUtf8(ReadOnlySpan<byte> span, out DateTime timestamp)
    {
        if (span.Length < 19 ||
            (span[4] != (byte)'-' && span[4] != (byte)'/') ||
            span[7] != span[4] ||
            (span[10] != (byte)' ' && span[10] != (byte)'T' && span[10] != (byte)'t') ||
            span[13] != (byte)':' ||
            span[16] != (byte)':')
        {
            timestamp = default;
            return false;
        }

        if (!TryParseFixedDigits(span.Slice(0, 4), out int year) ||
            !TryParseFixedDigits(span.Slice(5, 2), out int month) ||
            !TryParseFixedDigits(span.Slice(8, 2), out int day) ||
            !TryParseFixedDigits(span.Slice(11, 2), out int hour) ||
            !TryParseFixedDigits(span.Slice(14, 2), out int minute) ||
            !TryParseFixedDigits(span.Slice(17, 2), out int second))
        {
            timestamp = default;
            return false;
        }

        int ms = 0;
        if (span.Length > 19)
        {
            if (span[19] != (byte)'.' || span.Length == 20 || span.Length > 27)
            {
                timestamp = default;
                return false;
            }

            ReadOnlySpan<byte> frac = span[20..];
            int weight = 100;
            for (int i = 0; i < frac.Length; i++)
            {
                byte b = frac[i];
                if ((uint)(b - '0') > 9)
                {
                    timestamp = default;
                    return false;
                }

                if (weight > 0)
                {
                    ms += (b - '0') * weight;
                    weight /= 10;
                }
            }
        }

        return TryBuildLocalDateTime(year, month, day, hour, minute, second, ms, out timestamp);
    }

    private static bool TryParseFixedDigits(ReadOnlySpan<byte> digits, out int value)
    {
        int acc = 0;
        for (int i = 0; i < digits.Length; i++)
        {
            uint d = (uint)(digits[i] - '0');
            if (d > 9)
            {
                value = 0;
                return false;
            }

            acc = (acc * 10) + (int)d;
        }

        value = acc;
        return true;
    }

    private static bool TryBuildLocalDateTime(
        int year,
        int month,
        int day,
        int hour,
        int minute,
        int second,
        int millisecond,
        out DateTime timestamp)
    {
        if (year is < 2000 or > 2099 ||
            month is < 1 or > 12 ||
            hour is < 0 or > 23 ||
            minute is < 0 or > 59 ||
            second is < 0 or > 59 ||
            millisecond is < 0 or > 999 ||
            day < 1 || day > DateTime.DaysInMonth(year, month))
        {
            timestamp = default;
            return false;
        }

        timestamp = new DateTime(year, month, day, hour, minute, second, millisecond, DateTimeKind.Unspecified);
        return true;
    }

    private static ReadOnlySpan<byte> PanelNameOpenLower => "<panelname>"u8;
    private static ReadOnlySpan<byte> PanelNameCloseLower => "</panelname>"u8;
    private static ReadOnlySpan<byte> BodyEndTagLower => "</body>"u8;
    private static ReadOnlySpan<byte> MessageEndTagLower => "</message>"u8;
    private static ReadOnlySpan<byte> OtpDefectCodeOpenLower => "<otpdefectcode>"u8;
    private static ReadOnlySpan<byte> OtpDefectValueOpenLower => "<otpdefectvalue>"u8;

    private static bool TryFindNextPanelMatch(
        ReadOnlySpan<byte> chunkSpan,
        int searchPos,
        byte[]? lowerAsciiNeedle,
        string targetPanel,
        out int matchBytePos,
        out int nextSearchPos)
    {
        if (lowerAsciiNeedle is not null)
        {
            int relIdx = IndexOfAsciiIgnoreCase(chunkSpan[searchPos..], lowerAsciiNeedle);
            if (relIdx < 0)
            {
                matchBytePos = 0;
                nextSearchPos = searchPos;
                return false;
            }

            matchBytePos = searchPos + relIdx;
            nextSearchPos = matchBytePos + lowerAsciiNeedle.Length;
            return true;
        }

        // Byte-level scan on raw UTF-8 buffer for non-ASCII panel names without decoding the entire 4 MB chunk onto LOH.
        int maxPanelByteWindow = Math.Max(64, Encoding.UTF8.GetMaxByteCount(targetPanel.Length) + 32);
        int pos = searchPos;
        while (pos < chunkSpan.Length)
        {
            int relOpen = IndexOfAsciiIgnoreCase(chunkSpan[pos..], PanelNameOpenLower);
            if (relOpen < 0)
                break;

            int openPos = pos + relOpen;
            int contentStart = openPos + PanelNameOpenLower.Length;
            if (contentStart >= chunkSpan.Length)
                break;

            int searchWindowLen = Math.Min(chunkSpan.Length - contentStart, maxPanelByteWindow);
            int relClose = IndexOfAsciiIgnoreCase(chunkSpan.Slice(contentStart, searchWindowLen), PanelNameCloseLower);
            if (relClose < 0)
            {
                pos = contentStart;
                continue;
            }

            if (MatchesUtf8IgnoreCase(chunkSpan.Slice(contentStart, relClose), targetPanel))
            {
                matchBytePos = openPos;
                nextSearchPos = contentStart + relClose + PanelNameCloseLower.Length;
                return true;
            }

            pos = contentStart + relClose + PanelNameCloseLower.Length;
        }

        matchBytePos = 0;
        nextSearchPos = pos;
        return false;
    }

    private static bool MatchesUtf8IgnoreCase(ReadOnlySpan<byte> utf8Bytes, string expected)
    {
        int maxChars = Encoding.UTF8.GetMaxCharCount(utf8Bytes.Length);
        char[]? rented = maxChars > 256 ? ArrayPool<char>.Shared.Rent(maxChars) : null;
        try
        {
            Span<char> charBuf = rented is not null ? rented.AsSpan(0, maxChars) : stackalloc char[256];
            int written = Encoding.UTF8.GetChars(utf8Bytes, charBuf);
            return charBuf[..written].Equals(expected.AsSpan(), StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<char>.Shared.Return(rented);
            }
        }
    }

    private static bool HasProhibitedDtd(ReadOnlySpan<char> text) =>
        text.Contains("<!DOCTYPE", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("<!ENTITY", StringComparison.OrdinalIgnoreCase);

    private static ReadOnlySpan<char> SliceCurrentMessageHeader(string headerChunk)
    {
        ReadOnlySpan<char> span = headerChunk.AsSpan();
        int prevEnd = span.LastIndexOf("</MESSAGE>", StringComparison.OrdinalIgnoreCase);
        return prevEnd >= 0 ? span[(prevEnd + "</MESSAGE>".Length)..] : span;
    }

    private const double MaxSendRecvPairGapSeconds = 30.0;
    private const int MaxTrackedSendRecvPanels = 512;
    private const int RetainedSendRecvPanels = 256;

    private static ReadOnlySpan<byte> RecvLuaThreadLower => "recv[luathread]"u8;
    private static ReadOnlySpan<byte> ReturnCodeOpenLower => "<returncode>"u8;
    private static ReadOnlySpan<byte> ReturnCodeCloseLower => "</returncode>"u8;

    private readonly record struct RecentPanelSendRecvState(
        bool IsRecv,
        DateTime? Timestamp,
        string OtpDefectValue,
        int Sequence);

    private static bool IsRecvLuaThreadInHeader(
        ReadOnlySpan<byte> chunkSpan,
        int panelOpenPos,
        ReadOnlySpan<byte> headerWindow)
    {
        ReadOnlySpan<byte> entryHeader = SliceHeaderFromLastBracketTimestampUtf8(headerWindow, out _);
        int lastSendIdx = IndexOfLastAsciiIgnoreCase(entryHeader, "send[luathread]"u8);
        if (lastSendIdx >= 0)
        {
            entryHeader = entryHeader[lastSendIdx..];
        }

        if (IndexOfAsciiIgnoreCase(entryHeader, RecvLuaThreadLower) >= 0)
        {
            return true;
        }

        if (lastSendIdx < 0 &&
            entryHeader.Length == headerWindow.Length &&
            headerWindow.Length >= WindowHeaderLookbackBytes)
        {
            int lineStartByte = chunkSpan[..panelOpenPos].LastIndexOf((byte)'\n');
            int lineStart = lineStartByte < 0 ? 0 : lineStartByte + 1;
            int headerWindowStart = panelOpenPos - headerWindow.Length;
            if (lineStart < headerWindowStart &&
                IndexOfAsciiIgnoreCase(chunkSpan[lineStart..headerWindowStart], RecvLuaThreadLower) >= 0)
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryRecordBulkMesHit(
        Dictionary<string, RecentPanelSendRecvState> recentPanelStates,
        ref int stateSequence,
        string machine,
        string panelName,
        string otpDefectValue,
        string sourceFile,
        ReadOnlySpan<byte> headerWindow,
        ReadOnlySpan<byte> bodySpan,
        DateTime? fallbackBlockTimestamp,
        List<MesPanelDetailRecord> results)
    {
        ReadOnlySpan<byte> entryHeader = SliceHeaderFromLastBracketTimestampUtf8(headerWindow, out DateTime? parsedHeaderTs);
        bool currentIsRecv = IsRecvHeaderOrTransactionUtf8(entryHeader, bodySpan);

        DateTime? currentHeaderTs = parsedHeaderTs ?? fallbackBlockTimestamp;
        if (!currentHeaderTs.HasValue)
        {
            if (TryResolveBlockTimestampUtf8(headerWindow, out DateTime headerBlockTs))
            {
                currentHeaderTs = headerBlockTs;
            }
            else if (TryResolveTransactionStartTimeUtf8(bodySpan, out DateTime bodyTxTs))
            {
                currentHeaderTs = bodyTxTs;
            }
        }

        bool isDuplicatePair =
            recentPanelStates.TryGetValue(panelName, out RecentPanelSendRecvState prevState) &&
            string.Equals(prevState.OtpDefectValue, otpDefectValue, StringComparison.Ordinal) &&
            ShouldSkipSendRecvDuplicate(prevState.IsRecv, prevState.Timestamp, currentIsRecv, currentHeaderTs);

        int seq = ++stateSequence;
        recentPanelStates[panelName] = new RecentPanelSendRecvState(currentIsRecv, currentHeaderTs, otpDefectValue, seq);
        if (recentPanelStates.Count > MaxTrackedSendRecvPanels)
        {
            PruneRecentPanelStates(recentPanelStates, seq);
        }

        if (isDuplicatePair)
        {
            return false;
        }

        results.Add(new MesPanelDetailRecord
        {
            Machine = machine,
            PanelName = panelName,
            LogTime = currentHeaderTs?.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture) ?? string.Empty,
            OtpDefectValue = otpDefectValue,
            SourceFile = sourceFile
        });
        return true;
    }

    private static void PruneRecentPanelStates(
        Dictionary<string, RecentPanelSendRecvState> states,
        int currentSequence)
    {
        int cutoff = currentSequence - RetainedSendRecvPanels;
        List<string>? toRemove = null;
        foreach (var (key, state) in states)
        {
            if (state.Sequence <= cutoff)
            {
                toRemove ??= [];
                toRemove.Add(key);
            }
        }

        if (toRemove is null)
            return;

        foreach (string key in toRemove)
        {
            states.Remove(key);
        }
    }

    private static bool ShouldMergeSendRecvHit(RawMesHit prev, RawMesHit current, MesPanelDetailRecord prevRecord)
    {
        if (prev.IsResponseOrCompleted || !current.IsResponseOrCompleted)
            return false;

        if (!string.Equals(prevRecord.OtpDefectCode, current.OtpDefectCode, StringComparison.Ordinal) ||
            !string.Equals(prevRecord.OtpDefectValue, current.OtpDefectValue, StringComparison.Ordinal))
        {
            return false;
        }

        if (!prev.HeaderTimestamp.HasValue || !current.HeaderTimestamp.HasValue)
            return false;

        double gapSec = (current.HeaderTimestamp.Value - prev.HeaderTimestamp.Value).TotalSeconds;
        return gapSec >= 0.0 && gapSec <= MaxSendRecvPairGapSeconds;
    }

    private static bool HasNonEmptyTransactionStartTimeUtf8(ReadOnlySpan<byte> span) =>
        HasNonEmptyTagUtf8(span, TransactionStartTimeOpenLower, TransactionStartTimeCloseLower);

    private static bool HasNonEmptyTagUtf8(
        ReadOnlySpan<byte> span,
        ReadOnlySpan<byte> openTagLower,
        ReadOnlySpan<byte> closeTagLower)
    {
        int offset = 0;
        while (offset < span.Length)
        {
            int openRel = IndexOfAsciiIgnoreCase(span[offset..], openTagLower);
            if (openRel < 0)
                return false;

            int contentStart = offset + openRel + openTagLower.Length;
            int closeRel = IndexOfAsciiIgnoreCase(span[contentStart..], closeTagLower);
            if (closeRel < 0)
                return false;

            if (!TrimAsciiWhitespace(span.Slice(contentStart, closeRel)).IsEmpty)
                return true;

            offset = contentStart + closeRel + closeTagLower.Length;
        }

        return false;
    }

    private static bool IsRecvHeaderOrTransactionUtf8(ReadOnlySpan<byte> entryHeader, ReadOnlySpan<byte> bodySpan) =>
        IndexOfAsciiIgnoreCase(entryHeader, "recv"u8) >= 0 ||
        IndexOfAsciiIgnoreCase(entryHeader, "{xmldata"u8) >= 0 ||
        HasNonEmptyTransactionStartTimeUtf8(entryHeader) ||
        HasNonEmptyTransactionStartTimeUtf8(bodySpan) ||
        HasNonEmptyTagUtf8(entryHeader, ReturnCodeOpenLower, ReturnCodeCloseLower) ||
        HasNonEmptyTagUtf8(bodySpan, ReturnCodeOpenLower, ReturnCodeCloseLower);

    private static bool ShouldSkipSendRecvDuplicate(
        bool prevWasRecv,
        DateTime? prevHeaderTs,
        bool currentIsRecv,
        DateTime? currentHeaderTs)
    {
        if (prevWasRecv || !currentIsRecv)
            return false;

        if (!prevHeaderTs.HasValue || !currentHeaderTs.HasValue)
            return false;

        double gapSec = (currentHeaderTs.Value - prevHeaderTs.Value).TotalSeconds;
        return gapSec >= 0.0 && gapSec <= MaxSendRecvPairGapSeconds;
    }

    private static RawMesHit? TryExtractRawMesHit(string bodyChunk, string? returnChunk, string headerChunk)
    {
        ReadOnlySpan<char> currentHeaderSpan = SliceCurrentMessageHeader(headerChunk);
        if (HasProhibitedDtd(currentHeaderSpan) ||
            HasProhibitedDtd(bodyChunk) ||
            (returnChunk is not null && HasProhibitedDtd(returnChunk)))
        {
            return null;
        }

        try
        {
            var codeMatch = OtpDefectCodeRegex().Match(bodyChunk);
            string? code = codeMatch.Success ? codeMatch.Groups[1].Value.Trim() : null;

            var valMatch = OtpDefectValueRegex().Match(bodyChunk);
            string? val = valMatch.Success ? valMatch.Groups[1].Value.Trim() : null;

            string testRes = TestResultRegex().Match(bodyChunk).Groups[1].Value.Trim();
            string roi = RoiLocationRegex().Match(bodyChunk).Groups[1].Value.Trim();
            string defectCds = DefectCodesRegex().Match(bodyChunk).Groups[1].Value.Trim();
            string txTime = TransactionStartTimeRegex().Match(bodyChunk).Groups[1].Value.Trim();

            bool hasReturnCode = false;
            string mesResult = "Successful";
            if (returnChunk is not null)
            {
                var retMatch = ReturnCodeRegex().Match(returnChunk);
                if (retMatch.Success)
                {
                    string retCode = retMatch.Groups[1].Value.Trim();
                    if (!string.IsNullOrEmpty(retCode))
                    {
                        hasReturnCode = true;
                        if (retCode != "0")
                        {
                            string retMsg = ReturnMessageRegex().Match(returnChunk).Groups[1].Value.Trim();
                            mesResult = !string.IsNullOrEmpty(retMsg)
                                ? $"Fail ({retMsg})"
                                : $"Fail (Code: {retCode})";
                        }
                    }
                }
            }

            string currentHeader = currentHeaderSpan.ToString();
            if (string.IsNullOrEmpty(txTime) && currentHeader.Length > 0)
            {
                txTime = TransactionStartTimeRegex().Match(currentHeader).Groups[1].Value.Trim();
            }

            ReadOnlySpan<char> activeEntryHeaderSpan = currentHeaderSpan;
            string headerLogTime = string.Empty;
            DateTime? headerTimestamp = null;
            if (currentHeader.Length > 0)
            {
                var tsMatches = LogTimeRegex().Matches(currentHeader);
                if (tsMatches.Count > 0)
                {
                    var lastMatch = tsMatches[^1];
                    headerLogTime = lastMatch.Groups[1].Value;
                    activeEntryHeaderSpan = currentHeaderSpan[lastMatch.Index..];
                }
            }

            if (string.IsNullOrEmpty(headerLogTime) && headerChunk.Length > 0)
            {
                var tsMatches = LogTimeRegex().Matches(headerChunk);
                if (tsMatches.Count > 0)
                {
                    headerLogTime = tsMatches[^1].Groups[1].Value;
                }
            }

            if (!string.IsNullOrEmpty(headerLogTime) &&
                TryParseFlexibleTimestampUtf8(Encoding.UTF8.GetBytes(headerLogTime), out DateTime parsedHeaderTs))
            {
                headerTimestamp = parsedHeaderTs;
            }
            else if (!string.IsNullOrEmpty(txTime) &&
                     TryParseFlexibleTimestampUtf8(Encoding.UTF8.GetBytes(txTime), out DateTime parsedTxTs))
            {
                headerTimestamp = parsedTxTs;
            }

            string logTime = !string.IsNullOrEmpty(txTime) ? txTime : headerLogTime;
            bool isResponseOrCompleted =
                hasReturnCode ||
                !string.IsNullOrEmpty(txTime) ||
                activeEntryHeaderSpan.Contains("RECV", StringComparison.OrdinalIgnoreCase) ||
                activeEntryHeaderSpan.Contains("{xmlData", StringComparison.OrdinalIgnoreCase);

            return new RawMesHit(
                code,
                val,
                code ?? string.Empty,
                val ?? string.Empty,
                testRes,
                mesResult,
                roi,
                defectCds,
                txTime,
                logTime,
                headerTimestamp,
                isResponseOrCompleted,
                hasReturnCode
            );
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    private static int IndexOfAsciiIgnoreCase(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> lowerAsciiNeedle)
    {
        int needleLen = lowerAsciiNeedle.Length;
        if (needleLen == 0 || haystack.Length < needleLen)
            return -1;

        byte firstLower = lowerAsciiNeedle[0];
        bool isFirstLetter = (uint)(firstLower - 'a') <= ('z' - 'a');
        byte firstUpper = isFirstLetter ? (byte)(firstLower - 32) : firstLower;

        if (needleLen == 1)
        {
            return isFirstLetter
                ? haystack.IndexOfAny(firstLower, firstUpper)
                : haystack.IndexOf(firstLower);
        }

        int lastOffset = needleLen - 1;
        byte lastLower = lowerAsciiNeedle[lastOffset];
        int searchOffset = 0;

        while (searchOffset <= haystack.Length - needleLen)
        {
            int rel = isFirstLetter
                ? haystack[searchOffset..].IndexOfAny(firstLower, firstUpper)
                : haystack[searchOffset..].IndexOf(firstLower);
            if (rel < 0)
                return -1;

            int pos = searchOffset + rel;
            if (pos > haystack.Length - needleLen)
                return -1;

            // Fast O(1) last-byte precheck skips >90% of '<...>' non-matching XML tags before scanning inside
            byte lastByte = haystack[pos + lastOffset];
            if ((uint)(lastByte - 'A') <= ('Z' - 'A'))
            {
                lastByte = (byte)(lastByte + 32);
            }
            if (lastByte != lastLower)
            {
                searchOffset = pos + 1;
                continue;
            }

            bool matched = true;
            for (int j = 1; j < lastOffset; j++)
            {
                byte b = haystack[pos + j];
                if ((uint)(b - 'A') <= ('Z' - 'A'))
                {
                    b = (byte)(b + 32);
                }
                if (b != lowerAsciiNeedle[j])
                {
                    matched = false;
                    break;
                }
            }

            if (matched)
                return pos;

            searchOffset = pos + 1;
        }

        return -1;
    }
}
