using System.IO;
using System.Text;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;
using OTPSoftware.Core.Services;
using Xunit;

namespace OTPSoftware.Tests;

public sealed class LogTailParserAndEnrichmentP3Tests : IDisposable
{
    private readonly List<string> _tempDirs = [];

    public void Dispose()
    {
        foreach (string dir in _tempDirs)
        {
            try
            {
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, recursive: true);
                }
            }
            catch
            {
            }
        }
    }

    private string CreateTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "OTP_P3_T6_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    private static string BuildOtpBlock(string panelName, DateTime ts, string? extraLine = null)
    {
        string stamp = ts.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        var sb = new StringBuilder();
        sb.Append($"[{stamp}.000] [GovionLogger.cpp:100] START***\r\n");
        sb.Append($"[{stamp}.100] [GovionLogger.cpp:101] PANELNAME:{panelName}\r\n");
        if (!string.IsNullOrEmpty(extraLine))
        {
            sb.Append($"[{stamp}.150] [GovionLogger.cpp:101] {extraLine}\r\n");
        }
        sb.Append($"[{stamp}.200] [GovionLogger.cpp:102] END***\r\n");
        return sb.ToString();
    }

    [Fact]
    public void LogTailReaderService_RolloverDrainExhaustedWithPartialDrainedCount_ResetsOpenBlockState()
    {
        string dir = CreateTempDir();
        string activePath = Path.Combine(dir, "OTP_1.log");
        string rot1Path = Path.Combine(dir, "OTP_1.1.log");
        string rot2Path = Path.Combine(dir, "OTP_1.2.log");
        var baseUtc = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        var baseTs = new DateTime(2026, 12, 1, 10, 0, 0);

        // Poll 0: active log has one complete unit and an unclosed block at EOF.
        string initialLog =
            BuildOtpBlock("INIT_001", baseTs) +
            "[2026-12-01 10:00:05.000] [GovionLogger.cpp:100] START***\r\n" +
            "[2026-12-01 10:00:05.100] [GovionLogger.cpp:101] PANELNAME: ARCH_OPEN\r\n";
        File.WriteAllText(activePath, initialLog, Encoding.UTF8);
        File.SetCreationTimeUtc(activePath, baseUtc);

        var reader = new LogTailReaderService();
        var state = reader.CreateTailState(activePath, "EQP1");
        var units = new List<UnitRecord>();

        int read0 = reader.ReadLogTailUnits(state, units);
        Assert.Equal(1, read0);
        Assert.True(state.InBlock);

        // Append another line to the open block, rotate active -> .2, create locked .1 (> 4096 bytes so header probe succeeds),
        // and create new active OTP_1.log starting mid-block (orphan PANELNAME + END***) followed by a clean block.
        File.AppendAllText(
            activePath,
            "[2026-12-01 10:00:05.150] [GovionLogger.cpp:101] OTP-POWERON NG\r\n",
            Encoding.UTF8);
        File.Move(activePath, rot2Path);

        var rot1Sb = new StringBuilder();
        for (int i = 0; i < 40; i++)
        {
            rot1Sb.Append(BuildOtpBlock($"LOCKED_{i:D3}", baseTs.AddSeconds(10 + i)));
        }
        File.WriteAllText(rot1Path, rot1Sb.ToString(), Encoding.UTF8);
        Assert.True(new FileInfo(rot1Path).Length > 5000);
        File.SetCreationTimeUtc(rot1Path, baseUtc.AddSeconds(20));

        string newActiveLog =
            "[2026-12-01 10:05:00.100] [GovionLogger.cpp:101] PANELNAME: ACTIVE_ORPHAN\r\n" +
            "[2026-12-01 10:05:00.200] [GovionLogger.cpp:102] END***\r\n";
        File.WriteAllText(activePath, newActiveLog, Encoding.UTF8);
        File.SetCreationTimeUtc(activePath, baseUtc.AddMinutes(5));

        using (var lockStream = new FileStream(rot1Path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        {
            lockStream.Lock(4500, 100);

            // Retry 1: drains OTP_1.2.log (drainedCount == 1), then hits byte-range lock on OTP_1.1.log.
            int r1 = reader.ReadLogTailUnits(state, units);
            Assert.Equal(0, r1);
            Assert.Equal(1, state.DrainedFilesCount);
            Assert.Equal(1, state.RolloverDrainRetryCount);
            Assert.False(string.IsNullOrEmpty(state.ErrorText));

            // Retry 2: still blocked by OTP_1.1.log lock.
            int r2 = reader.ReadLogTailUnits(state, units);
            Assert.Equal(0, r2);
            Assert.Equal(1, state.DrainedFilesCount);
            Assert.Equal(2, state.RolloverDrainRetryCount);

            // Retry 3: retries exhausted -> falls forward to active log WITHOUT stitching old open block into line 1.
            int r3 = reader.ReadLogTailUnits(state, units);
            Assert.Equal(0, r3);
            Assert.Equal(0, state.RolloverDrainRetryCount);
            Assert.False(state.InBlock);
            Assert.Empty(state.BlockLines);
            Assert.Equal(0, state.DroppedBlocks);
            Assert.False(string.IsNullOrEmpty(state.ErrorText));
        }

        // Subsequent clean block on the active log parses cleanly without inheriting any stale state.
        File.AppendAllText(activePath, BuildOtpBlock("ACTIVE_CLEAN", baseTs.AddMinutes(6)), Encoding.UTF8);
        int r4 = reader.ReadLogTailUnits(state, units);
        Assert.Equal(1, r4);

        Assert.Equal(["INIT_001", "ACTIVE_CLEAN"], units.Select(u => u.PanelName).ToArray());
        Assert.DoesNotContain(units, u => u.PanelName is "ARCH_OPEN" or "ACTIVE_ORPHAN");
        Assert.All(units, u => Assert.False(u.IsNg));
    }

    [Fact]
    public void LogTailReaderService_RolloverDrainCompleted_StillStitchesCrossFileBlock()
    {
        string dir = CreateTempDir();
        string activePath = Path.Combine(dir, "OTP_1.log");
        string rot1Path = Path.Combine(dir, "OTP_1.1.log");
        var baseUtc = new DateTime(2026, 12, 1, 11, 0, 0, DateTimeKind.Utc);

        File.WriteAllText(
            activePath,
            "[2026-12-01 11:00:00.000] [GovionLogger.cpp:100] START***\r\n" +
            "[2026-12-01 11:00:00.100] [GovionLogger.cpp:101] PANELNAME: SPLIT_PANEL\r\n",
            Encoding.UTF8);
        File.SetCreationTimeUtc(activePath, baseUtc);

        var reader = new LogTailReaderService();
        var state = reader.CreateTailState(activePath, "EQP1");
        var units = new List<UnitRecord>();

        Assert.Equal(0, reader.ReadLogTailUnits(state, units));
        Assert.True(state.InBlock);

        File.Move(activePath, rot1Path);
        File.WriteAllText(
            activePath,
            "[2026-12-01 11:00:00.200] [GovionLogger.cpp:102] END***\r\n",
            Encoding.UTF8);
        File.SetCreationTimeUtc(activePath, baseUtc.AddSeconds(10));

        int readAfterRotation = reader.ReadLogTailUnits(state, units);
        Assert.Equal(1, readAfterRotation);
        Assert.True(state.Rotated);
        Assert.Equal(1, state.DrainedFilesCount);
        UnitRecord stitched = Assert.Single(units);
        Assert.Equal("SPLIT_PANEL", stitched.PanelName);
    }

    [Fact]
    public void LogTailReaderService_ShrinkBelowHeadSampleLengthAtZeroOffset_DetectsRotation()
    {
        string dir = CreateTempDir();
        string logPath = Path.Combine(dir, "OTP_1.log");
        var fixedCreatedUtc = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        string initial100Bytes = new('A', 100);
        File.WriteAllText(logPath, initial100Bytes, utf8NoBom);
        File.SetCreationTimeUtc(logPath, fixedCreatedUtc);
        Assert.Equal(100, new FileInfo(logPath).Length);

        var reader = new LogTailReaderService();
        var state = reader.CreateTailState(logPath, "EQP1");
        var lines = new List<string>();

        reader.ReadLogTailLines(state, lines);
        Assert.Empty(lines);
        Assert.Equal(0, state.Offset);
        Assert.Equal(100, state.HeadSampleLength);
        Assert.True(state.Initialized);

        string rotatedLine = new('B', 39);
        File.WriteAllText(logPath, rotatedLine + "\n", utf8NoBom);
        File.SetCreationTimeUtc(logPath, fixedCreatedUtc);
        Assert.Equal(40, new FileInfo(logPath).Length);

        reader.ReadLogTailLines(state, lines);
        Assert.True(state.Rotated);
        Assert.Equal(40, state.Offset);
        Assert.Equal(40, state.HeadSampleLength);
        string emitted = Assert.Single(lines);
        Assert.Equal(rotatedLine, emitted);
    }

    [Fact]
    public void LogTailReaderService_Utf8LineMarker_MatchesCaseInsensitiveSendUiInformation()
    {
        string dir = CreateTempDir();
        string unloadPath = Path.Combine(dir, "UnLoad_1.log");

        string lineUpperI = "[2026-12-01 10:00:00.100] Send UI Information:{\"panelName\":\"P_UPPER\"}\r\n";
        string lineAllCaps = "[2026-12-01 10:00:01.100] SEND UI INFORMATION:{\"panelName\":\"P_CAPS\"}\r\n";
        string lineExact = "[2026-12-01 10:00:02.100] Send UI information:{\"panelName\":\"P_EXACT\"}\r\n";
        string lineNoise = "[2026-12-01 10:00:03.100] [SomeOtherMarker] ignore me\r\n";
        File.WriteAllText(unloadPath, lineUpperI + lineAllCaps + lineExact + lineNoise, Encoding.UTF8);

        var reader = new LogTailReaderService();
        var state = reader.CreateTailState(unloadPath, "EQP1");
        var lines = new List<string>();
        byte[] marker = "Send UI information:"u8.ToArray();

        reader.ReadLogTailLines(
            state,
            lines,
            skipExisting: false,
            maxBytes: 0,
            enableRolloverDrain: true,
            utf8LineContainsFilter: marker);

        Assert.Equal(3, lines.Count);
        Assert.Contains("P_UPPER", lines[0], StringComparison.Ordinal);
        Assert.Contains("P_CAPS", lines[1], StringComparison.Ordinal);
        Assert.Contains("P_EXACT", lines[2], StringComparison.Ordinal);

        Assert.False(LogTailReaderService.ContainsAsciiIgnoreCase("[2026-12-01] {Send UI information:"u8, "[Send UI information:"u8));
    }

    [Fact]
    public void LogParserService_BracketTimestamp_SkipsInvalidCalendarDateAndOver7FractionalDigits_AndIgnoresEmptyPanel()
    {
        var parser = new LogParserService();

        // Invalid calendar date (Feb 30) followed by valid timestamp with 7 fractional digits.
        UnitRecord unit1 = parser.ConvertLogBlockToUnit(
        [
            "[2026-02-30 10:00:00] [2026-12-01 10:00:00.1234567] [GovionLogger.cpp:101] PANELNAME: P01",
            "[2026-12-01 10:00:01.000] [GovionLogger.cpp:102] PANELNAME:   ",
            "[2026-12-01 10:00:01.100] [GovionLogger.cpp:103] BLUNAME: BLU01",
            "[2026-12-01 10:00:01.200] [GovionLogger.cpp:104] BLUNAME:   "
        ]);

        Assert.Equal(new DateTime(2026, 12, 1, 10, 0, 0).AddTicks(1234567), unit1.Timestamp);
        Assert.Equal("P01", unit1.PanelName);
        Assert.Equal("BLU01", unit1.BluName);

        // Over 7 fractional digits (9 digits) must be skipped without aborting search for subsequent valid timestamp.
        UnitRecord unit2 = parser.ConvertLogBlockToUnit(
        [
            "[2026-12-01 10:00:00.123456789] [2026-12-01 10:00:05.250] [GovionLogger.cpp:101] PANELNAME: P02"
        ]);

        Assert.Equal(new DateTime(2026, 12, 1, 10, 0, 5, 250), unit2.Timestamp);
        Assert.Equal("P02", unit2.PanelName);

        // Non-leap Feb 29 and invalid hour are skipped; leap-year Feb 29 is accepted.
        UnitRecord unit3 = parser.ConvertLogBlockToUnit(
        [
            "[2026-02-29 10:00:00] [2026-12-01 24:00:00] [2024-02-29 23:59:59.5] [GovionLogger.cpp:101] PANELNAME: P03"
        ]);

        Assert.Equal(new DateTime(2024, 2, 29, 23, 59, 59, 500), unit3.Timestamp);
    }

    [Fact]
    public void UnloadRecordInfo_ValueEquality_TreatsIdenticalAoiDefectsArraysAsEqual()
    {
        var ts = new DateTime(2026, 12, 1, 10, 30, 0);
        static AoiDefectPoint MakePoint(float x = 0.25f) => new()
        {
            NormX = x,
            NormY = 0.50f,
            NormLeft = 0.20f,
            NormTop = 0.45f,
            NormWidth = 0.10f,
            NormHeight = 0.10f,
            PanelX = 480,
            PanelY = 540,
            DefectTypeId = 10,
            DefectCode = "BrightDot",
            DefectGrade = "A",
            CameraName = "Cam1",
            PicName = "B0",
            SizeRealMm = 1.25f,
            AreaRealMm2 = 1.50f,
            Semu = 0.8f,
            YMean = 120f,
            YMax = 210f,
            IsFromMesFallback = false
        };

        var a = new UnloadRecordInfo
        {
            Machine = "EQP1",
            PanelName = "P01",
            CameraLogPath = @"C:\Logs\cam",
            OtpTotalTimeMs = 1234.5,
            AoiResult = "NG",
            AoiDefectCode = "BrightDot",
            AoiDefectGrade = "A",
            AoiWorkStation = "AOI1",
            AoiTaktTime = 2.4,
            OtpDefectCode = "D1",
            OtpDefectValue = "V1",
            TestResult = "NG",
            RoiLocation = "0,0,100,100",
            DefectCodes = "BrightDot",
            MesResult = "OK",
            MesTransactionTime = "2026-12-01 10:30:01",
            Timestamp = ts,
            SourceFile = "UnLoad_1.log",
            AoiDefects = [MakePoint(0.25f)],
            AoiAbnormalKind = AoiAbnormalKind.None
        };

        var b = a with { AoiDefects = [MakePoint(0.25f)] };
        Assert.NotSame(a.AoiDefects, b.AoiDefects);
        Assert.True(Equals(a, b));
        Assert.True(a == b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());

        var listBacked = a with { AoiDefects = new List<AoiDefectPoint> { MakePoint(0.25f) } };
        Assert.True(Equals(a, listBacked));
        Assert.Equal(a.GetHashCode(), listBacked.GetHashCode());

        var changedPoint = a with { AoiDefects = [MakePoint(0.75f)] };
        Assert.False(Equals(a, changedPoint));
        Assert.False(a == changedPoint);

        var nullDefects = a with { AoiDefects = null! };
        var emptyDefects = a with { AoiDefects = [] };
        Assert.True(Equals(nullDefects, emptyDefects));
        Assert.Equal(nullDefects.GetHashCode(), emptyDefects.GetHashCode());
        Assert.False(Equals(a, emptyDefects));
    }

    [Fact]
    public void UnloadEnrichmentStore_UnboundedCapacityZero_PrunesNullTimestampEntriesByInsertionTime()
    {
        var day1Local = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Local);
        var fakeTime = new MutableLocalTimeProvider(day1Local);
        var store = new UnloadEnrichmentStore(capacity: 0, timeProvider: fakeTime);

        store.Upsert(new UnloadRecordInfo
        {
            Machine = "M1",
            PanelName = "P_NULL_DAY1",
            Timestamp = null,
            AoiDefectCode = "DEF_DAY1"
        });

        // P1 contract: TryGet with a non-MinValue targetTimestamp must return false for null-timestamp entries.
        Assert.False(store.TryGet("M1", "P_NULL_DAY1", day1Local, out _));
        Assert.True(store.TryGet("M1", "P_NULL_DAY1", out var withoutTarget));
        Assert.Equal("DEF_DAY1", withoutTarget!.AoiDefectCode);

        // Advance to day 17 -> prune cutoff = day 17 - 15 days (day 2) removes day 1 null-TS entry completely.
        DateTime day17Local = day1Local.AddDays(16);
        fakeTime.SetLocalNow(day17Local);
        int prunedSingle = store.PruneExpired(day17Local.AddDays(-15));
        Assert.Equal(1, prunedSingle);
        Assert.Equal(0, store.Count);

        // Re-test mixed retention: day 1 null-TS record is pruned while day 16 null-TS record stays intact.
        fakeTime.SetLocalNow(day1Local);
        store.Upsert(new UnloadRecordInfo
        {
            Machine = "M1",
            PanelName = "P_NULL_OLD",
            Timestamp = null,
            AoiDefectCode = "OLD"
        });

        DateTime day16Local = day1Local.AddDays(15);
        fakeTime.SetLocalNow(day16Local);
        store.Upsert(new UnloadRecordInfo
        {
            Machine = "M1",
            PanelName = "P_NULL_FRESH",
            Timestamp = null,
            AoiDefectCode = "FRESH"
        });

        fakeTime.SetLocalNow(day17Local);
        int prunedMixed = store.PruneExpired(day17Local.AddDays(-15));

        Assert.Equal(1, prunedMixed);
        Assert.Equal(1, store.Count);
        Assert.False(store.TryGet("M1", "P_NULL_OLD", out _));
        Assert.True(store.TryGet("M1", "P_NULL_FRESH", out var fresh));
        Assert.Equal("FRESH", fresh!.AoiDefectCode);
        Assert.False(store.TryGet("M1", "P_NULL_FRESH", day16Local, out _));

        // PruneExpired(long cutoffTicks) also prunes null-TS entries by UTC-converted cutoff,
        // while preserving Timestamp-bearing entries whose Timestamp >= cutoff.
        store.Upsert(new UnloadRecordInfo
        {
            Machine = "M1",
            PanelName = "P_WITH_TS",
            Timestamp = day17Local,
            AoiDefectCode = "TS_FRESH"
        });
        int prunedByTicks = store.PruneExpired(day17Local.Ticks);
        Assert.Equal(1, prunedByTicks);
        Assert.Equal(1, store.Count);
        Assert.False(store.TryGet("M1", "P_NULL_FRESH", out _));
        Assert.True(store.TryGet("M1", "P_WITH_TS", day17Local, out var keptTs));
        Assert.Equal("TS_FRESH", keptTs!.AoiDefectCode);
    }

    [Fact]
    public void UnloadEnrichmentStore_PruneExpired_DstSpringForwardInvalidTime_AndCustomTimeZone_DoesNotThrowAndUsesTimeZone()
    {
        TimeZoneInfo dstZone = CreateTestDstTimeZone();
        var invalidSpringForwardLocal = new DateTime(2026, 3, 8, 2, 30, 0, DateTimeKind.Unspecified);
        Assert.True(dstZone.IsInvalidTime(invalidSpringForwardLocal));

        // 01:55 local (EST, UTC-5) = 06:55 UTC; 03:05 local (EDT, UTC-4) = 07:05 UTC.
        var beforeGapUtc = new DateTimeOffset(2026, 3, 8, 6, 55, 0, TimeSpan.Zero);
        var afterGapUtc = new DateTimeOffset(2026, 3, 8, 7, 5, 0, TimeSpan.Zero);

        var fakeTime = new ZoneAwareTimeProvider(beforeGapUtc, dstZone);
        var store = new UnloadEnrichmentStore(capacity: 0, timeProvider: fakeTime);
        store.Upsert(new UnloadRecordInfo { Machine = "M1", PanelName = "BEFORE_GAP", Timestamp = null, AoiDefectCode = "D_OLD" });

        fakeTime.SetUtcNow(afterGapUtc);
        store.Upsert(new UnloadRecordInfo { Machine = "M1", PanelName = "AFTER_GAP", Timestamp = null, AoiDefectCode = "D_NEW" });

        // Must not throw ArgumentException on invalid DST time; advances past gap to 03:00 EDT (07:00 UTC).
        int pruned = store.PruneExpired(invalidSpringForwardLocal);
        Assert.Equal(1, pruned);
        Assert.Equal(1, store.Count);
        Assert.False(store.TryGet("M1", "BEFORE_GAP", out _));
        Assert.True(store.TryGet("M1", "AFTER_GAP", out _));

        // Verify DateTimeKind.Local cutoff with custom TimeProvider.LocalTimeZone also does not throw on cross-TZ test hosts.
        var fakeTime2 = new ZoneAwareTimeProvider(beforeGapUtc, dstZone);
        var store2 = new UnloadEnrichmentStore(capacity: 0, timeProvider: fakeTime2);
        store2.Upsert(new UnloadRecordInfo { Machine = "M1", PanelName = "BEFORE_GAP_2", Timestamp = null });
        int prunedByTicks = store2.PruneExpired(invalidSpringForwardLocal.Ticks);
        Assert.Equal(1, prunedByTicks);
        Assert.Equal(0, store2.Count);
    }

    [Fact]
    public void UnloadEnrichmentStore_PruneExpired_UtcCutoff_MatchesEquivalentLocalCutoffForTimestampedAndNullRuns()
    {
        TimeZoneInfo dstZone = CreateTestDstTimeZone();
        // December is standard time (UTC-5): 09:30 UTC == 04:30 local; 10:00 UTC == 05:00 local; 10:30 UTC == 05:30 local.
        var oldUtc = new DateTimeOffset(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);
        var newUtc = new DateTimeOffset(2026, 12, 1, 10, 30, 0, TimeSpan.Zero);

        var fakeTime = new ZoneAwareTimeProvider(oldUtc, dstZone);
        var store = new UnloadEnrichmentStore(capacity: 0, timeProvider: fakeTime);
        store.Upsert(new UnloadRecordInfo { Machine = "M1", PanelName = "OLD_NULL", Timestamp = null });
        store.Upsert(new UnloadRecordInfo { Machine = "M1", PanelName = "OLD_TS", Timestamp = new DateTime(2026, 12, 1, 4, 30, 0) });

        fakeTime.SetUtcNow(newUtc);
        store.Upsert(new UnloadRecordInfo { Machine = "M1", PanelName = "NEW_NULL", Timestamp = null });
        store.Upsert(new UnloadRecordInfo { Machine = "M1", PanelName = "NEW_TS", Timestamp = new DateTime(2026, 12, 1, 5, 30, 0) });

        int pruned = store.PruneExpired(new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc));
        Assert.Equal(2, pruned);
        Assert.Equal(2, store.Count);
        Assert.False(store.TryGet("M1", "OLD_NULL", out _));
        Assert.False(store.TryGet("M1", "OLD_TS", out _));
        Assert.True(store.TryGet("M1", "NEW_NULL", out _));
        Assert.True(store.TryGet("M1", "NEW_TS", out _));
    }

    [Fact]
    public void LogTailReaderService_RolloverDrainExhausted_PreservesPreExistingBlockClosedInDrainedArchive()
    {
        string dir = CreateTempDir();
        string activePath = Path.Combine(dir, "OTP_1.log");
        string rot1Path = Path.Combine(dir, "OTP_1.1.log");
        string rot2Path = Path.Combine(dir, "OTP_1.2.log");
        var baseUtc = new DateTime(2026, 12, 1, 13, 0, 0, DateTimeKind.Utc);
        var baseTs = new DateTime(2026, 12, 1, 13, 0, 0);

        // Initial log > 4500 bytes ending with an unclosed block ARCH_PREV.
        var initSb = new StringBuilder();
        for (int i = 0; i < 40; i++)
        {
            initSb.Append(BuildOtpBlock($"PRE_{i:D3}", baseTs.AddSeconds(i)));
        }
        initSb.Append("[2026-12-01 13:01:00.000] [GovionLogger.cpp:100] START***\r\n");
        initSb.Append("[2026-12-01 13:01:00.100] [GovionLogger.cpp:101] PANELNAME: ARCH_PREV\r\n");
        File.WriteAllText(activePath, initSb.ToString(), Encoding.UTF8);
        Assert.True(new FileInfo(activePath).Length > 5000);
        File.SetCreationTimeUtc(activePath, baseUtc);

        var reader = new LogTailReaderService();
        var state = reader.CreateTailState(activePath, "EQP1");
        var units = new List<UnitRecord>();
        Assert.Equal(40, reader.ReadLogTailUnits(state, units));
        Assert.True(state.InBlock);

        // Rotate active -> .2, closing ARCH_PREV and adding a trailing partial open block ARCH_OPEN_DROPPED.
        File.AppendAllText(
            activePath,
            "[2026-12-01 13:01:00.200] [GovionLogger.cpp:102] END***\r\n" +
            "[2026-12-01 13:01:05.000] [GovionLogger.cpp:100] START***\r\n" +
            "[2026-12-01 13:01:05.100] [GovionLogger.cpp:101] PANELNAME: ARCH_OPEN_DROPPED\r\n" +
            "[2026-12-01 13:01:05.150] [GovionLogger.cpp:101] OTP-POWERON NG\r\n",
            Encoding.UTF8);
        File.Move(activePath, rot2Path);

        var rot1Sb = new StringBuilder();
        for (int i = 0; i < 40; i++)
        {
            rot1Sb.Append(BuildOtpBlock($"LOCKED_{i:D3}", baseTs.AddMinutes(2).AddSeconds(i)));
        }
        File.WriteAllText(rot1Path, rot1Sb.ToString(), Encoding.UTF8);
        Assert.True(new FileInfo(rot1Path).Length > 5000);
        File.SetCreationTimeUtc(rot1Path, baseUtc.AddMinutes(2));

        File.WriteAllText(
            activePath,
            "[2026-12-01 13:05:00.100] [GovionLogger.cpp:101] PANELNAME: ACTIVE_ORPHAN\r\n" +
            "[2026-12-01 13:05:00.200] [GovionLogger.cpp:102] END***\r\n" +
            BuildOtpBlock("ACTIVE_CLEAN", baseTs.AddMinutes(6)),
            Encoding.UTF8);
        File.SetCreationTimeUtc(activePath, baseUtc.AddMinutes(5));

        using var lock1 = new FileStream(rot1Path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        lock1.Lock(4500, 100);

        // Lock .2 during polls 1 and 2 so ARCH_PREV stays open in state.BlockLines until retry 3, when .2 unlocks.
        using (var lock2 = new FileStream(rot2Path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        {
            lock2.Lock(4500, 100_000);
            Assert.Equal(0, reader.ReadLogTailUnits(state, units));
            Assert.Equal(1, state.RolloverDrainRetryCount);
            Assert.Equal(0, reader.ReadLogTailUnits(state, units));
            Assert.Equal(2, state.RolloverDrainRetryCount);
        }

        // Poll 3: .2 unlocks and closes ARCH_PREV, trailing ARCH_OPEN_DROPPED is trimmed before locked .1,
        // and active log produces ACTIVE_CLEAN without stitching ACTIVE_ORPHAN.
        int r3 = reader.ReadLogTailUnits(state, units);
        Assert.Equal(2, r3);
        Assert.False(state.InBlock);
        Assert.Equal(0, state.RolloverDrainRetryCount);
        Assert.Equal(["ARCH_PREV", "ACTIVE_CLEAN"], units.Skip(40).Select(u => u.PanelName).ToArray());
    }

    [Fact]
    public void LogTailReaderService_RolloverDrainExhausted_WithCustomParserAndRawLines_TrimsTrailingOpenBlock()
    {
        var innerParser = new LogParserService();
        var customParser = new DelegatingLogParser(innerParser);

        string dir = CreateTempDir();
        string activePath = Path.Combine(dir, "OTP_1.log");
        string rot1Path = Path.Combine(dir, "OTP_1.1.log");
        string rot2Path = Path.Combine(dir, "OTP_1.2.log");
        var baseUtc = new DateTime(2026, 12, 1, 14, 0, 0, DateTimeKind.Utc);
        var baseTs = new DateTime(2026, 12, 1, 14, 0, 0);

        var initSb = new StringBuilder();
        for (int i = 0; i < 40; i++)
        {
            initSb.Append(BuildOtpBlock($"INIT_{i:D3}", baseTs.AddSeconds(i)));
        }
        File.WriteAllText(activePath, initSb.ToString(), Encoding.UTF8);
        Assert.True(new FileInfo(activePath).Length > 5000);
        File.SetCreationTimeUtc(activePath, baseUtc);

        var customReader = new LogTailReaderService(customParser);
        var unitState = customReader.CreateTailState(activePath, "EQP1");
        var units = new List<UnitRecord>();
        Assert.Equal(40, customReader.ReadLogTailUnits(unitState, units));

        var rawReader = new LogTailReaderService();
        var rawState = rawReader.CreateTailState(activePath, "EQP1");
        var rawInitLines = new List<string>();
        rawReader.ReadLogTailLines(rawState, rawInitLines);

        // Rotate active -> .2 with trailing partial open block drained on retry 3 itself.
        File.AppendAllText(
            activePath,
            "[2026-12-01 14:01:00.000] [GovionLogger.cpp:100] START***\r\n" +
            "[2026-12-01 14:01:00.100] [GovionLogger.cpp:101] PANELNAME: ARCH_OPEN\r\n" +
            "[2026-12-01 14:01:00.150] [GovionLogger.cpp:101] OTP-POWERON NG\r\n",
            Encoding.UTF8);
        File.Move(activePath, rot2Path);

        var rot1Sb = new StringBuilder();
        for (int i = 0; i < 40; i++)
        {
            rot1Sb.Append(BuildOtpBlock($"LOCKED_{i:D3}", baseTs.AddMinutes(2).AddSeconds(i)));
        }
        File.WriteAllText(rot1Path, rot1Sb.ToString(), Encoding.UTF8);
        File.SetCreationTimeUtc(rot1Path, baseUtc.AddMinutes(2));

        File.WriteAllText(
            activePath,
            "[2026-12-01 14:05:00.100] [GovionLogger.cpp:101] PANELNAME: ACTIVE_ORPHAN\r\n" +
            "[2026-12-01 14:05:00.200] [GovionLogger.cpp:102] END***\r\n" +
            BuildOtpBlock("ACTIVE_CLEAN", baseTs.AddMinutes(6)),
            Encoding.UTF8);
        File.SetCreationTimeUtc(activePath, baseUtc.AddMinutes(5));

        using var lock1 = new FileStream(rot1Path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        lock1.Lock(4500, 100);

        using (var lock2 = new FileStream(rot2Path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        {
            lock2.Lock(4500, 100_000);
            Assert.Equal(0, customReader.ReadLogTailUnits(unitState, units));
            Assert.Equal(0, customReader.ReadLogTailUnits(unitState, units));

            var rawTmp = new List<string>();
            rawReader.ReadLogTailLines(rawState, rawTmp);
            rawReader.ReadLogTailLines(rawState, rawTmp);
        }

        // Retry 3 with custom ILogParserService must trim the trailing open archive block and NOT stitch onto active log.
        int r3 = customReader.ReadLogTailUnits(unitState, units);
        Assert.Equal(1, r3);
        Assert.False(unitState.InBlock);
        Assert.Equal(0, unitState.DroppedBlocks);
        Assert.Equal("ACTIVE_CLEAN", units[^1].PanelName);
        Assert.DoesNotContain(units, u => u.PanelName is "ARCH_OPEN" or "ACTIVE_ORPHAN");

        // Retry 3 with ReadLogTailLines (!unitFilter.Enabled) must also trim the raw trailing open archive block.
        var rawAfter = new List<string>();
        rawReader.ReadLogTailLines(rawState, rawAfter);
        Assert.DoesNotContain(rawAfter, l => l.Contains("ARCH_OPEN", StringComparison.Ordinal));
        var rawUnits = new List<UnitRecord>();
        rawReader.ConvertLogLinesToUnits(rawState, rawAfter, rawUnits);
        UnitRecord rawClean = Assert.Single(rawUnits);
        Assert.Equal("ACTIVE_CLEAN", rawClean.PanelName);
    }

    [Fact]
    public void LogTailReaderService_RolloverDrainExhausted_WithLineContainsFilter_DoesNotTrimStartMarkerLines()
    {
        string dir = CreateTempDir();
        string activePath = Path.Combine(dir, "UnLoad_1.log");
        string rot1Path = Path.Combine(dir, "UnLoad_1.1.log");
        string rot2Path = Path.Combine(dir, "UnLoad_1.2.log");
        var baseUtc = new DateTime(2026, 12, 1, 15, 0, 0, DateTimeKind.Utc);

        var initSb = new StringBuilder();
        for (int i = 0; i < 80; i++)
        {
            initSb.Append($"[2026-12-01 15:00:{i % 60:D2}.000] Send UI information:{{\"panelName\":\"INIT_{i:D3}\",\"seq\":{i}}}\r\n");
        }
        File.WriteAllText(activePath, initSb.ToString(), Encoding.UTF8);
        Assert.True(new FileInfo(activePath).Length > 5000);
        File.SetCreationTimeUtc(activePath, baseUtc);

        var reader = new LogTailReaderService();
        var state = reader.CreateTailState(activePath, "EQP1");
        byte[] marker = "Send UI information:"u8.ToArray();
        var initLines = new List<string>();
        reader.ReadLogTailLines(
            state,
            initLines,
            skipExisting: false,
            maxBytes: 0,
            enableRolloverDrain: true,
            utf8LineContainsFilter: marker);
        Assert.Equal(80, initLines.Count);

        // Rotate active -> .2 with a line matching utf8LineContainsFilter whose payload contains "START***" (and no "END***").
        File.AppendAllText(
            activePath,
            "[2026-12-01 15:01:00.000] Send UI information:{\"panelName\":\"ARCH_WITH_START\",\"note\":\"START*** marker inside json\"}\r\n",
            Encoding.UTF8);
        File.Move(activePath, rot2Path);

        var rot1Sb = new StringBuilder();
        for (int i = 0; i < 80; i++)
        {
            rot1Sb.Append($"[2026-12-01 15:02:{i % 60:D2}.000] Send UI information:{{\"panelName\":\"LOCKED_{i:D3}\",\"seq\":{i}}}\r\n");
        }
        File.WriteAllText(rot1Path, rot1Sb.ToString(), Encoding.UTF8);
        File.SetCreationTimeUtc(rot1Path, baseUtc.AddMinutes(2));

        File.WriteAllText(
            activePath,
            "[2026-12-01 15:05:00.000] Send UI information:{\"panelName\":\"ACTIVE_AFTER\"}\r\n",
            Encoding.UTF8);
        File.SetCreationTimeUtc(activePath, baseUtc.AddMinutes(5));

        using var lock1 = new FileStream(rot1Path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        lock1.Lock(4500, 100);

        using (var lock2 = new FileStream(rot2Path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        {
            lock2.Lock(4500, 100_000);
            var tmp = new List<string>();
            reader.ReadLogTailLines(state, tmp, skipExisting: false, maxBytes: 0, enableRolloverDrain: true, utf8LineContainsFilter: marker);
            reader.ReadLogTailLines(state, tmp, skipExisting: false, maxBytes: 0, enableRolloverDrain: true, utf8LineContainsFilter: marker);
            Assert.Equal(2, state.RolloverDrainRetryCount);
        }

        // Retry 3 drains .2 then fails on locked .1 (exhausting retries): line-filtered stream must NOT trim START*** line.
        var after = new List<string>();
        reader.ReadLogTailLines(state, after, skipExisting: false, maxBytes: 0, enableRolloverDrain: true, utf8LineContainsFilter: marker);

        Assert.Equal(0, state.RolloverDrainRetryCount);
        Assert.Contains(after, l => l.Contains("ARCH_WITH_START", StringComparison.Ordinal));
        Assert.Contains(after, l => l.Contains("ACTIVE_AFTER", StringComparison.Ordinal));
    }

    [Fact]
    public void DrainRotatedArchives_WhenIntermediateArchiveFailsToOpen_DoesNotSkipItAndRecoversOnNextPoll()
    {
        string dir = CreateTempDir();
        string activePath = Path.Combine(dir, "OTP_1.log");
        string rot1Path = Path.Combine(dir, "OTP_1.1.log");
        string rot2Path = Path.Combine(dir, "OTP_1.2.log");
        var baseUtc = new DateTime(2026, 12, 1, 16, 0, 0, DateTimeKind.Utc);
        var baseTs = new DateTime(2026, 12, 1, 16, 0, 0);

        var initSb = new StringBuilder();
        for (int i = 0; i < 40; i++)
        {
            initSb.Append(BuildOtpBlock($"INIT_{i:D3}", baseTs.AddSeconds(i)));
        }
        File.WriteAllText(activePath, initSb.ToString(), Encoding.UTF8);
        File.SetCreationTimeUtc(activePath, baseUtc);

        var reader = new LogTailReaderService();
        var state = reader.CreateTailState(activePath, "EQP1");
        var units = new List<UnitRecord>();
        Assert.Equal(40, reader.ReadLogTailUnits(state, units));

        // Append trailing block to active -> rotate to .2, create .1 (locked exclusively so OpenSharedReadStreamWithRetry fails),
        // and create new active OTP_1.log.
        File.AppendAllText(activePath, BuildOtpBlock("ROT2_TAIL", baseTs.AddMinutes(1)), Encoding.UTF8);
        File.Move(activePath, rot2Path);

        File.WriteAllText(rot1Path, BuildOtpBlock("ROT1_MID", baseTs.AddMinutes(2)), Encoding.UTF8);
        File.SetCreationTimeUtc(rot1Path, baseUtc.AddMinutes(2));

        File.WriteAllText(activePath, BuildOtpBlock("ACTIVE_NEW", baseTs.AddMinutes(3)), Encoding.UTF8);
        File.SetCreationTimeUtc(activePath, baseUtc.AddMinutes(3));

        using (var exclusiveLock = new FileStream(rot1Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            // Poll 1: .2 drains cleanly, .1 fails to open -> must NOT skip .1 and advance to activePath.
            int poll1Count = reader.ReadLogTailUnits(state, units);
            Assert.Equal(1, poll1Count);
            Assert.Equal("ROT2_TAIL", units[^1].PanelName);
            Assert.Equal(1, state.RolloverDrainRetryCount);
            Assert.False(string.IsNullOrEmpty(state.ErrorText));
            Assert.DoesNotContain(units, u => u.PanelName == "ACTIVE_NEW");
        }

        // Poll 2: .1 is unlocked -> recovers ROT1_MID and then reads ACTIVE_NEW cleanly.
        int poll2Count = reader.ReadLogTailUnits(state, units);
        Assert.Equal(2, poll2Count);
        Assert.Equal(0, state.RolloverDrainRetryCount);
        Assert.Null(state.ErrorText);
        Assert.Equal(["ROT2_TAIL", "ROT1_MID", "ACTIVE_NEW"], units.Skip(40).Select(u => u.PanelName).ToArray());
    }

    [Fact]
    public void ReadLogUnitsFromFile_WhenIntermediateArchiveFailsToOpen_ResetsOpenBlockStateWithoutCrossGapStitching()
    {
        string dir = CreateTempDir();
        string activePath = Path.Combine(dir, "OTP_1.log");
        string rot1Path = Path.Combine(dir, "OTP_1.1.log");
        string rot2Path = Path.Combine(dir, "OTP_1.2.log");
        var baseUtc = new DateTime(2026, 12, 1, 17, 0, 0, DateTimeKind.Utc);
        var baseTs = new DateTime(2026, 12, 1, 17, 0, 0);

        File.WriteAllText(
            rot2Path,
            BuildOtpBlock("ROT2_OK", baseTs) +
            "[2026-12-01 17:00:10.000] [GovionLogger.cpp:100] START***\r\n" +
            "[2026-12-01 17:00:10.100] [GovionLogger.cpp:101] PANELNAME: ARCH_OPEN_UNCLOSED\r\n" +
            "[2026-12-01 17:00:10.150] [GovionLogger.cpp:101] OTP-POWERON NG\r\n",
            Encoding.UTF8);
        File.SetCreationTimeUtc(rot2Path, baseUtc);

        File.WriteAllText(rot1Path, BuildOtpBlock("ROT1_LOCKED", baseTs.AddMinutes(1)), Encoding.UTF8);
        File.SetCreationTimeUtc(rot1Path, baseUtc.AddMinutes(1));

        File.WriteAllText(
            activePath,
            "[2026-12-01 17:02:00.100] [GovionLogger.cpp:101] PANELNAME: ACTIVE_ORPHAN\r\n" +
            "[2026-12-01 17:02:00.200] [GovionLogger.cpp:102] END***\r\n" +
            BuildOtpBlock("ACTIVE_CLEAN", baseTs.AddMinutes(3)),
            Encoding.UTF8);
        File.SetCreationTimeUtc(activePath, baseUtc.AddMinutes(2));

        var reader = new LogTailReaderService();
        var state = reader.CreateTailState(activePath, "EQP1");
        var units = new List<UnitRecord>();

        using var exclusiveLock = new FileStream(rot1Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        reader.ReadLogUnitsFromFile(state, units);

        Assert.False(string.IsNullOrEmpty(state.ErrorText));
        Assert.Equal(["ROT2_OK", "ACTIVE_CLEAN"], units.Select(u => u.PanelName).ToArray());
        Assert.DoesNotContain(units, u => u.PanelName is "ARCH_OPEN_UNCLOSED" or "ACTIVE_ORPHAN");
        Assert.All(units, u => Assert.False(u.IsNg));
    }

    [Fact]
    public void ReadLogTailLines_WithOnProgressAndBatchCallback_StreamsRealMultiChunkUnloadDataWithoutBufferingAllLines()
    {
        string dir = CreateTempDir();
        string unloadPath = Path.Combine(dir, "UnLoad_1.log");

        // Write > 4.5 MB so ReadStreamLines executes multiple 4 MB chunks.
        string payloadPad = new('X', 2048);
        var sb = new StringBuilder(5 * 1024 * 1024);
        for (int i = 0; i < 2400; i++)
        {
            sb.Append($"[2026-12-01 18:00:00.000] Send UI information:{{\"panelName\":\"STREAM_{i:D4}\",\"pad\":\"{payloadPad}\"}}\r\n");
        }
        File.WriteAllText(unloadPath, sb.ToString(), Encoding.UTF8);

        var reader = new LogTailReaderService();
        var state = reader.CreateTailState(unloadPath, "EQP1");
        var lines = new List<string>();
        int progressCount = 0;
        int batchCallCount = 0;
        int streamedLineCount = 0;

        reader.ReadLogTailLines(
            state,
            lines,
            skipExisting: false,
            maxBytes: 0,
            enableRolloverDrain: true,
            utf8LineContainsFilter: "Send UI information:"u8.ToArray(),
            onProgress: () => progressCount++,
            onBatchLines: batch =>
            {
                batchCallCount++;
                streamedLineCount += batch.Count;
            });

        Assert.True(progressCount >= 2);
        Assert.True(batchCallCount >= 2);
        Assert.Equal(2400, streamedLineCount);
        Assert.Empty(lines);
        Assert.True(state.Initialized);
    }

    private static TimeZoneInfo CreateTestDstTimeZone()
    {
        var transitionStart = TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), month: 3, week: 2, dayOfWeek: DayOfWeek.Sunday);
        var transitionEnd = TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), month: 11, week: 1, dayOfWeek: DayOfWeek.Sunday);
        var rule = TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(
            new DateTime(2007, 1, 1),
            DateTime.MaxValue.Date,
            TimeSpan.FromHours(1),
            transitionStart,
            transitionEnd);
        return TimeZoneInfo.CreateCustomTimeZone(
            "Test-EST-EDT",
            TimeSpan.FromHours(-5),
            "Test Eastern Time",
            "Test EST",
            "Test EDT",
            [rule]);
    }

    private sealed class DelegatingLogParser(ILogParserService inner) : ILogParserService
    {
        public DateTime? ParseLogDateTime(string? text, bool allowCurrentCulture = false) =>
            inner.ParseLogDateTime(text, allowCurrentCulture);

        public UnitRecord ConvertLogBlockToUnit(IReadOnlyList<string> blockLines, int index = 0, string source = "") =>
            inner.ConvertLogBlockToUnit(blockLines, index, source);
    }

    private sealed class ZoneAwareTimeProvider(DateTimeOffset initialUtc, TimeZoneInfo localTimeZone) : TimeProvider
    {
        private DateTimeOffset _utcNow = initialUtc;

        public override TimeZoneInfo LocalTimeZone { get; } = localTimeZone;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void SetUtcNow(DateTimeOffset utcNow) => _utcNow = utcNow;
    }

    private sealed class MutableLocalTimeProvider(DateTime initialLocal) : TimeProvider
    {
        private DateTimeOffset _utcNow = new(DateTime.SpecifyKind(initialLocal, DateTimeKind.Local));

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void SetLocalNow(DateTime localTime) =>
            _utcNow = new DateTimeOffset(DateTime.SpecifyKind(localTime, DateTimeKind.Local));
    }
}
