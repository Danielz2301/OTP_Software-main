using System.IO;
using System.Text;
using OTPSoftware.App.Services;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;
using OTPSoftware.Core.Services;
using Xunit;

namespace OTPSoftware.Tests;

public sealed class MesLogScanningP1Tests : IDisposable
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

    private string CreateTempDir(string? subDir = null)
    {
        string root = Path.Combine(Path.GetTempPath(), "OTP_P1_T5_" + Guid.NewGuid().ToString("N"));
        string dir = string.IsNullOrWhiteSpace(subDir) ? root : Path.Combine(root, subDir);
        Directory.CreateDirectory(dir);
        _tempDirs.Add(root);
        return dir;
    }

    private static string BuildMesEntry(
        string prefix,
        string panelName,
        string otpDefectValue,
        string? transactionStartTime = null,
        string otpDefectCode = "[White_Lv]",
        string headerPadding = "",
        string returnBlock = "")
    {
        string txTag = transactionStartTime is null
            ? string.Empty
            : $"<TRANSACTIONSTARTTIME>{transactionStartTime}</TRANSACTIONSTARTTIME>";
        return $"{prefix}<MESSAGE><HEADER>{headerPadding}</HEADER><BODY><PANELNAME>{panelName}</PANELNAME>{txTag}<OTPDEFECTCODE>{otpDefectCode}</OTPDEFECTCODE><OTPDEFECTVALUE>{otpDefectValue}</OTPDEFECTVALUE><TESTRESULT>OK</TESTRESULT></BODY>{returnBlock}</MESSAGE>\n";
    }

    [Fact]
    public async Task FindMesPanelDetailsAsync_WhenTier2SqliteThrows_FallsBackToTier3MesLog()
    {
        string dir = CreateTempDir();
        string mesPath = Path.Combine(dir, "MES_1.log");
        File.WriteAllText(
            mesPath,
            BuildMesEntry("[2026-11-30 10:00:00] send[LUATHREAD] ", "PANEL_FALLBACK", "[White_Lv=325]"),
            Encoding.UTF8);

        var throwingStore = new ThrowingPanelHistoryStore(() => new InvalidOperationException("Simulated SQLite corruption"));
        var sut = new MesDetailService(historyStore: throwingStore);

        IReadOnlyList<MesPanelDetailRecord> asyncResults =
            await sut.FindMesPanelDetailsAsync(mesPath, "PANEL_FALLBACK", machine: "EQP-1");
        IReadOnlyList<MesPanelDetailRecord> syncResults =
            sut.FindMesPanelDetails(mesPath, "PANEL_FALLBACK", machine: "EQP-1");

        MesPanelDetailRecord asyncRecord = Assert.Single(asyncResults);
        Assert.Equal("PANEL_FALLBACK", asyncRecord.PanelName);
        Assert.Equal("[White_Lv=325]", asyncRecord.OtpDefectValue);
        Assert.Equal("EQP-1", asyncRecord.Machine);
        Assert.False(asyncRecord.HasUnloadAoiData);

        MesPanelDetailRecord syncRecord = Assert.Single(syncResults);
        Assert.Equal("PANEL_FALLBACK", syncRecord.PanelName);
        Assert.Equal("[White_Lv=325]", syncRecord.OtpDefectValue);
        Assert.True(throwingStore.QueryCallCount >= 2);

        // Also verify sync FindMesPanelDetails under an active SynchronizationContext (WPF STA dispatcher) does not deadlock.
        IReadOnlyList<MesPanelDetailRecord> staSyncResults = [];
        await WpfStaTestHelper.RunAsync(() =>
        {
            staSyncResults = sut.FindMesPanelDetails(mesPath, "PANEL_FALLBACK", machine: "EQP-1");
        });
        Assert.Single(staSyncResults);

        using var monitor = new BackgroundMonitorService(
            mesDetailService: new MesDetailService(historyStore: throwingStore),
            trustedLogRoots: [dir]);
        MesDetailSearchResult searchResult = await monitor.FindMesDetailsAsync(
            [mesPath],
            "PANEL_FALLBACK",
            timeoutSec: 5,
            machine: "EQP-1");
        Assert.True(searchResult.FoundFile);
        Assert.Single(searchResult.Details);
        Assert.Equal("[White_Lv=325]", searchResult.Details[0].OtpDefectValue);
    }

    [Fact]
    public void ExtractRecentPanelRecords_EmptyTransactionStartTimeOnSend_DoesNotDoubleCountPairedRecv()
    {
        string dir = CreateTempDir();
        string mesPath = Path.Combine(dir, "MES_1.log");

        var sb = new StringBuilder();
        sb.Append(BuildMesEntry(
            "[2026-11-30 10:00:00] send[LUATHREAD] ",
            "P1",
            "[White_Lv=320]",
            transactionStartTime: string.Empty));
        sb.Append(BuildMesEntry(
            "[2026-11-30 10:00:02] recv [MES] ",
            "P1",
            "[White_Lv=320]",
            transactionStartTime: "2026-11-30 10:00:02"));
        File.WriteAllText(mesPath, sb.ToString(), Encoding.UTF8);

        var sut = new MesDetailService();
        IReadOnlyList<MesPanelDetailRecord> recent = sut.ExtractRecentPanelRecords(mesPath, machine: "EQP-1");
        IReadOnlyList<MesPanelDetailRecord> windowed = sut.ExtractPanelRecordsInWindow(
            mesPath,
            new DateTime(2026, 11, 30, 9, 59, 0),
            new DateTime(2026, 11, 30, 10, 5, 0),
            machine: "EQP-1");

        MesPanelDetailRecord r1 = Assert.Single(recent);
        Assert.Equal("P1", r1.PanelName);
        Assert.Equal("[White_Lv=320]", r1.OtpDefectValue);

        MesPanelDetailRecord w1 = Assert.Single(windowed);
        Assert.Equal("P1", w1.PanelName);
        Assert.Equal("[White_Lv=320]", w1.OtpDefectValue);
    }

    [Fact]
    public void ExtractRecentPanelRecords_InterleavedDualTrackSendRecv_DeduplicatesBothPanels()
    {
        string dir = CreateTempDir();
        string mesPath = Path.Combine(dir, "MES_1.log");

        var sb = new StringBuilder();
        sb.Append(BuildMesEntry("[2026-11-30 10:00:00] send[LUATHREAD] ", "P1", "[White_Lv=321]", transactionStartTime: string.Empty));
        sb.Append(BuildMesEntry("[2026-11-30 10:00:01] send[LUATHREAD] ", "P2", "[White_Lv=322]", transactionStartTime: string.Empty));
        sb.Append(BuildMesEntry("[2026-11-30 10:00:03] recv ", "P1", "[White_Lv=321]", transactionStartTime: "2026-11-30 10:00:03"));
        sb.Append(BuildMesEntry("[2026-11-30 10:00:04] recv ", "P2", "[White_Lv=322]", transactionStartTime: "2026-11-30 10:00:04"));
        File.WriteAllText(mesPath, sb.ToString(), Encoding.UTF8);

        var sut = new MesDetailService();
        IReadOnlyList<MesPanelDetailRecord> recent = sut.ExtractRecentPanelRecords(mesPath, machine: "EQP-1");
        Assert.Equal(2, recent.Count);
        Assert.Equal(["P1", "P2"], recent.Select(static r => r.PanelName).ToArray());

        IReadOnlyList<MesPanelDetailRecord> windowed = sut.ExtractPanelRecordsInWindow(
            mesPath,
            new DateTime(2026, 11, 30, 9, 59, 0),
            new DateTime(2026, 11, 30, 10, 5, 0),
            machine: "EQP-1");
        Assert.Equal(2, windowed.Count);
        Assert.Equal(["P1", "P2"], windowed.Select(static r => r.PanelName).ToArray());
    }

    [Fact]
    public async Task ExtractRecentPanelRecords_NullTimestampOnHit_DoesNotBlindlyMergeDistinctRuns()
    {
        string dir = CreateTempDir();
        string noTsMesPath = Path.Combine(dir, "MES_no_ts.log");

        var noTsSb = new StringBuilder();
        noTsSb.Append(BuildMesEntry("send[LUATHREAD] ", "P1", "[White_Lv=320]", transactionStartTime: null));
        noTsSb.Append(BuildMesEntry("recv ", "P1", "[White_Lv=320]", transactionStartTime: null));
        File.WriteAllText(noTsMesPath, noTsSb.ToString(), Encoding.UTF8);

        var sut = new MesDetailService();
        IReadOnlyList<MesPanelDetailRecord> bulkNoTs = sut.ExtractRecentPanelRecords(noTsMesPath, machine: "EQP-1");
        Assert.Equal(2, bulkNoTs.Count);

        IReadOnlyList<MesPanelDetailRecord> detailNoTs = await sut.FindMesPanelDetailsAsync(noTsMesPath, "P1", machine: "EQP-1");
        Assert.Equal(2, detailNoTs.Count);

        // Negative delta (current < prev) must likewise never merge or deduplicate.
        string negDeltaMesPath = Path.Combine(dir, "MES_neg_delta.log");
        var negSb = new StringBuilder();
        negSb.Append(BuildMesEntry("[2026-11-30 10:00:10] send[LUATHREAD] ", "P1", "[White_Lv=320]", transactionStartTime: string.Empty));
        negSb.Append(BuildMesEntry("[2026-11-30 10:00:05] recv ", "P1", "[White_Lv=320]", transactionStartTime: "2026-11-30 10:00:05"));
        File.WriteAllText(negDeltaMesPath, negSb.ToString(), Encoding.UTF8);

        IReadOnlyList<MesPanelDetailRecord> bulkNeg = sut.ExtractRecentPanelRecords(negDeltaMesPath, machine: "EQP-1");
        Assert.Equal(2, bulkNeg.Count);

        IReadOnlyList<MesPanelDetailRecord> detailNeg = await sut.FindMesPanelDetailsAsync(negDeltaMesPath, "P1", machine: "EQP-1");
        Assert.Equal(2, detailNeg.Count);
    }

    [Fact]
    public void ExtractRecentPanelRecords_AndWindowScan_PopulateMachineAndLogTime_AndIsolateCacheByMaxBytesAndMachine()
    {
        string dir = CreateTempDir();
        string mesPath = Path.Combine(dir, "MES_1.log");

        // Build > 75 KB log so maxBytes: 250 (64 KB minimum window) truncates P_OLD while maxBytes: 100_000 captures all records.
        var sb = new StringBuilder(90_000);
        sb.Append(BuildMesEntry("[2026-11-30 10:00:00] send[LUATHREAD] ", "P_OLD", "[White_Lv=301]"));
        for (int i = 0; i < 220; i++)
        {
            string ts = new DateTime(2026, 11, 30, 10, 1, 0).AddSeconds(i).ToString("yyyy-MM-dd HH:mm:ss");
            sb.Append(BuildMesEntry(
                $"[{ts}] send[LUATHREAD] ",
                $"P_MID_{i:000}",
                $"[White_Lv={310 + (i % 10)}]",
                headerPadding: new string('X', 200)));
        }
        sb.Append(BuildMesEntry("[2026-11-30 10:05:00] send[LUATHREAD] ", "P_NEW", "[White_Lv=350]"));
        File.WriteAllText(mesPath, sb.ToString(), Encoding.UTF8);

        var sut = new MesDetailService();

        IReadOnlyList<MesPanelDetailRecord> tinyWindow = sut.ExtractRecentPanelRecords(mesPath, machine: "EQP-1", maxBytes: 250);
        Assert.NotEmpty(tinyWindow);
        Assert.DoesNotContain(tinyWindow, static r => r.PanelName == "P_OLD");
        Assert.Contains(tinyWindow, static r => r.PanelName == "P_NEW");
        Assert.All(tinyWindow, static r =>
        {
            Assert.Equal("EQP-1", r.Machine);
            Assert.False(string.IsNullOrWhiteSpace(r.LogTime));
        });

        IReadOnlyList<MesPanelDetailRecord> fullEqp1 = sut.ExtractRecentPanelRecords(mesPath, machine: "EQP-1", maxBytes: 100_000);
        Assert.Equal(222, fullEqp1.Count);
        Assert.Contains(fullEqp1, static r => r.PanelName == "P_OLD" && r.LogTime == "2026-11-30 10:00:00.000");
        Assert.All(fullEqp1, static r => Assert.Equal("EQP-1", r.Machine));

        IReadOnlyList<MesPanelDetailRecord> fullEqp2 = sut.ExtractRecentPanelRecords(mesPath, machine: "EQP-2", maxBytes: 100_000);
        Assert.Equal(222, fullEqp2.Count);
        Assert.All(fullEqp2, static r => Assert.Equal("EQP-2", r.Machine));

        IReadOnlyList<MesPanelDetailRecord> winEqp1 = sut.ExtractPanelRecordsInWindow(
            mesPath,
            new DateTime(2026, 11, 30, 9, 59, 0),
            new DateTime(2026, 11, 30, 10, 6, 0),
            machine: "EQP-1");
        Assert.Equal(222, winEqp1.Count);
        Assert.All(winEqp1, static r =>
        {
            Assert.Equal("EQP-1", r.Machine);
            Assert.False(string.IsNullOrWhiteSpace(r.LogTime));
        });

        IReadOnlyList<MesPanelDetailRecord> winEqp2 = sut.ExtractPanelRecordsInWindow(
            mesPath,
            new DateTime(2026, 11, 30, 9, 59, 0),
            new DateTime(2026, 11, 30, 10, 6, 0),
            machine: "EQP-2");
        Assert.Equal(222, winEqp2.Count);
        Assert.All(winEqp2, static r => Assert.Equal("EQP-2", r.Machine));
    }

    [Fact]
    public async Task ExtractRecentMesRecordsDetailedAsync_SharedFallbackFileAcrossTwoMachines_LeavesMachineEmptyForSharedFallback()
    {
        string rootDir = CreateTempDir();
        string sharedDir = Path.Combine(rootDir, "shared");
        string eqp3Dir = Path.Combine(rootDir, "eqp3");
        Directory.CreateDirectory(sharedDir);
        Directory.CreateDirectory(eqp3Dir);

        string missing1 = Path.Combine(rootDir, "missing1", "MES_1.log");
        string missing2 = Path.Combine(rootDir, "missing2", "MES_1.log");
        string sharedMes = Path.Combine(sharedDir, "MES_1.log");
        string exclusiveMes3 = Path.Combine(eqp3Dir, "MES_1.log");

        File.WriteAllText(
            sharedMes,
            BuildMesEntry("[2026-11-30 10:00:00] send[LUATHREAD] ", "P1", "[White_Lv=315]") +
            BuildMesEntry("[2026-11-30 10:00:05] send[LUATHREAD] ", "P2", "[White_Lv=325]"),
            Encoding.UTF8);
        File.WriteAllText(
            exclusiveMes3,
            BuildMesEntry("[2026-11-30 10:00:10] send[LUATHREAD] ", "P3", "[White_Lv=335]"),
            Encoding.UTF8);

        using var monitor = new BackgroundMonitorService(trustedLogRoots: [rootDir]);
        var groups = new List<SpcMachineCandidateGroup>
        {
            new("EQP-1", [missing1, sharedMes]),
            new("EQP-2", [missing2, sharedMes]),
            new("EQP-3", [exclusiveMes3])
        };

        SpcMesExtractResult recentResult = await monitor.ExtractRecentMesRecordsDetailedAsync(groups);
        Assert.True(recentResult.Completed);
        Assert.Equal(3, recentResult.Records.Count);

        MesPanelDetailRecord p1 = Assert.Single(recentResult.Records, static r => r.PanelName == "P1");
        MesPanelDetailRecord p2 = Assert.Single(recentResult.Records, static r => r.PanelName == "P2");
        MesPanelDetailRecord p3 = Assert.Single(recentResult.Records, static r => r.PanelName == "P3");
        Assert.Equal(string.Empty, p1.Machine);
        Assert.Equal(string.Empty, p2.Machine);
        Assert.Equal("EQP-3", p3.Machine);

        SpcMesExtractResult windowResult = await monitor.ExtractRecentMesRecordsDetailedAsync(
            groups,
            startTime: new DateTime(2026, 11, 30, 9, 59, 0),
            endTime: new DateTime(2026, 11, 30, 10, 5, 0));
        Assert.True(windowResult.Completed);
        Assert.Equal(3, windowResult.Records.Count);
        Assert.Equal(string.Empty, Assert.Single(windowResult.Records, static r => r.PanelName == "P1").Machine);
        Assert.Equal(string.Empty, Assert.Single(windowResult.Records, static r => r.PanelName == "P2").Machine);
        Assert.Equal("EQP-3", Assert.Single(windowResult.Records, static r => r.PanelName == "P3").Machine);
    }

    [Fact]
    public void BuildRecordFromUnload_PreservesAoiDefectsAbnormalKindAndHasUnloadAoiData()
    {
        var point = new AoiDefectPoint
        {
            NormX = 0.25f,
            NormY = 0.75f,
            PanelX = 480,
            PanelY = 810,
            DefectCode = "MFFFO",
            DefectGrade = "A"
        };

        var sut = new MesDetailService();
        sut.RegisterUnloadRecord(new UnloadRecordInfo
        {
            Machine = "EQP-1",
            PanelName = "PANEL_AOI",
            OtpDefectCode = "[White_Lv]",
            OtpDefectValue = "[White_Lv=320]",
            AoiResult = "NG",
            AoiDefectCode = "MFFFO",
            AoiDefectGrade = "A",
            AoiDefects = [point],
            AoiAbnormalKind = AoiAbnormalKind.PicAbnormal,
            SourceFile = "UnLoad_1.log",
            Timestamp = new DateTime(2026, 11, 30, 10, 0, 0)
        });

        IReadOnlyList<MesPanelDetailRecord> details = sut.GetCachedUnloadMesDetails("PANEL_AOI", "EQP-1");
        MesPanelDetailRecord record = Assert.Single(details);
        Assert.True(record.HasUnloadAoiData);
        Assert.Equal(AoiAbnormalKind.PicAbnormal, record.AoiAbnormalKind);
        Assert.Equal("NG", record.AoiResult);
        AoiDefectPoint preserved = Assert.Single(record.AoiDefects);
        Assert.Equal(point, preserved);
    }

    [Fact]
    public async Task MesLogScanning_IgnoresRecvLuaThreadCaseInsensitivelyAcrossLargeHeaders()
    {
        string dir = CreateTempDir();
        string mesPath = Path.Combine(dir, "MES_1.log");
        string largeHeader = new('H', 5000);

        var sb = new StringBuilder();
        sb.Append(BuildMesEntry(
            "[2026-11-30 10:00:00] send[LUATHREAD] ",
            "P_LARGE",
            "[White_Lv=333]",
            headerPadding: largeHeader));
        sb.Append(BuildMesEntry(
            "[2026-11-30 10:00:02] RECV[luathread]\n",
            "P_LARGE",
            "[White_Lv=333]",
            transactionStartTime: "2026-11-30 10:00:02",
            headerPadding: largeHeader));
        sb.Append(BuildMesEntry(
            "[2026-11-30 10:00:05] ReCv[LuAtHrEaD] ",
            "P_SKIP_ONLY",
            "[White_Lv=344]",
            transactionStartTime: "2026-11-30 10:00:05",
            headerPadding: largeHeader));
        File.WriteAllText(mesPath, sb.ToString(), Encoding.UTF8);

        var sut = new MesDetailService();

        IReadOnlyList<MesPanelDetailRecord> detailsLarge = await sut.FindMesPanelDetailsAsync(mesPath, "P_LARGE", machine: "EQP-1");
        MesPanelDetailRecord largeRec = Assert.Single(detailsLarge);
        Assert.Equal("2026-11-30 10:00:00", largeRec.LogTime);

        Assert.Empty(await sut.FindMesPanelDetailsAsync(mesPath, "P_SKIP_ONLY", machine: "EQP-1"));

        IReadOnlyList<MesPanelDetailRecord> recent = sut.ExtractRecentPanelRecords(mesPath, machine: "EQP-1");
        MesPanelDetailRecord recentRec = Assert.Single(recent);
        Assert.Equal("P_LARGE", recentRec.PanelName);

        IReadOnlyList<MesPanelDetailRecord> windowed = sut.ExtractPanelRecordsInWindow(
            mesPath,
            new DateTime(2026, 11, 30, 9, 59, 0),
            new DateTime(2026, 11, 30, 10, 1, 0),
            machine: "EQP-1");
        MesPanelDetailRecord winRec = Assert.Single(windowed);
        Assert.Equal("P_LARGE", winRec.PanelName);
    }

    [Fact]
    public async Task MesLogScanning_NonXmlRecvLuaThreadLine_DoesNotDropFollowingSendLuaThreadAcrossAllThreeScanners()
    {
        string dir = CreateTempDir();
        string mesPath = Path.Combine(dir, "MES_1.log");

        var sb = new StringBuilder();
        sb.Append("[2026-11-30 09:59:59] recv[LUATHREAD] OK\n");
        sb.Append(BuildMesEntry(
            "[2026-11-30 10:00:00] send[LUATHREAD] ",
            "P_AFTER_NONXML_RECV",
            "[White_Lv=345]"));
        File.WriteAllText(mesPath, sb.ToString(), Encoding.UTF8);

        var sut = new MesDetailService();

        IReadOnlyList<MesPanelDetailRecord> detail =
            await sut.FindMesPanelDetailsAsync(mesPath, "P_AFTER_NONXML_RECV", machine: "EQP-1");
        MesPanelDetailRecord detailRec = Assert.Single(detail);
        Assert.Equal("[White_Lv=345]", detailRec.OtpDefectValue);

        IReadOnlyList<MesPanelDetailRecord> recent =
            sut.ExtractRecentPanelRecords(mesPath, machine: "EQP-1");
        MesPanelDetailRecord recentRec = Assert.Single(recent);
        Assert.Equal("P_AFTER_NONXML_RECV", recentRec.PanelName);

        IReadOnlyList<MesPanelDetailRecord> windowed = sut.ExtractPanelRecordsInWindow(
            mesPath,
            new DateTime(2026, 11, 30, 9, 59, 0),
            new DateTime(2026, 11, 30, 10, 1, 0),
            machine: "EQP-1");
        MesPanelDetailRecord winRec = Assert.Single(windowed);
        Assert.Equal("P_AFTER_NONXML_RECV", winRec.PanelName);
    }

    private sealed class ThrowingPanelHistoryStore(Func<Exception> exceptionFactory) : IHistoryStore
    {
        private int _queryCallCount;

        public int QueryCallCount => Volatile.Read(ref _queryCallCount);

        public Task UpsertUnitsAsync(IReadOnlyList<UnitRecord> units, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task UpsertUnloadRunsAsync(IReadOnlyList<UnloadRecordInfo> runs, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task<IReadOnlyList<UnitRecord>> QueryUnitsAsync(
            IReadOnlyList<string>? machines,
            DateTime? startTime,
            DateTime? endTime,
            int maxRows = 0,
            CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<UnitRecord>>([]);

        public Task<IReadOnlyList<UnloadRecordInfo>> QueryUnloadRunsAsync(
            IReadOnlyList<string>? machines,
            DateTime? startTime,
            DateTime? endTime,
            CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<UnloadRecordInfo>>([]);

        public Task<IReadOnlyList<UnloadRecordInfo>> QueryUnloadRunsByPanelAsync(
            string? machine,
            string panelName,
            int maxRuns = 20,
            CancellationToken ct = default)
        {
            Interlocked.Increment(ref _queryCallCount);
            throw exceptionFactory();
        }

        public Task<HistoryPurgeResult> PurgeExpiredAsync(DateTime? asOfLocal = null, CancellationToken ct = default) =>
            Task.FromResult(new HistoryPurgeResult(0, 0, DateTime.Now));

        public Task FlushAsync(CancellationToken ct = default) => Task.CompletedTask;

        public void Dispose()
        {
        }
    }
}
