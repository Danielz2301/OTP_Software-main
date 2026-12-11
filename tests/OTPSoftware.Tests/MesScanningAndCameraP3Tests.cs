using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Text.Json;
using OTPSoftware.App.Interfaces;
using OTPSoftware.App.Services;
using OTPSoftware.App.ViewModels;
using OTPSoftware.Core.Display;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;
using OTPSoftware.Core.Services;
using Xunit;

namespace OTPSoftware.Tests;

public sealed class MesScanningAndCameraP3Tests : IDisposable
{
    private readonly List<string> _tempDirs = [];
    private readonly List<IDisposable> _disposables = [];

    public void Dispose()
    {
        for (int i = _disposables.Count - 1; i >= 0; i--)
        {
            try
            {
                _disposables[i].Dispose();
            }
            catch
            {
            }
        }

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
        string root = Path.Combine(Path.GetTempPath(), "OTP_P3_T10_" + Guid.NewGuid().ToString("N"));
        string dir = string.IsNullOrWhiteSpace(subDir) ? root : Path.Combine(root, subDir);
        Directory.CreateDirectory(dir);
        _tempDirs.Add(root);
        return dir;
    }

    private T Track<T>(T disposable) where T : IDisposable
    {
        _disposables.Add(disposable);
        return disposable;
    }

    private static AoiDefectPoint CreateDefectPoint(float normX, float normY, string defectCode = "MDBRP") =>
        new()
        {
            NormX = normX,
            NormY = normY,
            PanelX = (ushort)(normX * 1000),
            PanelY = (ushort)(normY * 1000),
            DefectCode = defectCode,
            DefectGrade = "A",
            CameraName = "Cam1",
            PicName = "B0",
            SizeRealMm = 0.8f,
            AreaRealMm2 = 0.64f
        };

    private static UnloadRecordInfo CreateUnloadRun(
        string machine,
        string panelName,
        DateTime timestamp,
        string otpDefectValue,
        string testResult = "OK",
        IReadOnlyList<AoiDefectPoint>? defects = null,
        string aoiResult = "OK",
        string sourceFile = "UnLoad_1.log") =>
        new()
        {
            Machine = machine,
            PanelName = panelName,
            Timestamp = timestamp,
            MesTransactionTime = timestamp.ToString("yyyy-MM-dd HH:mm:ss.fff"),
            MesResult = "Successful",
            TestResult = testResult,
            OtpDefectCode = testResult == "NG" ? "[OTP-XYLV-NG]" : "[OTP-XYLV-OK]",
            OtpDefectValue = otpDefectValue,
            AoiResult = aoiResult,
            AoiDefectCode = defects is { Count: > 0 } ? defects[0].DefectCode : string.Empty,
            AoiDefectGrade = defects is { Count: > 0 } ? defects[0].DefectGrade : string.Empty,
            AoiWorkStation = "AOI1",
            AoiDefects = defects ?? [],
            SourceFile = sourceFile
        };

    [Fact]
    public async Task MesDetailService_MergesTier1RamAndTier2SqliteRetestRuns_AndSurvivesSqliteException()
    {
        string dir = CreateTempDir();
        string dbPath = Path.Combine(dir, "history.db");
        var sqliteStore = Track(new SqliteHistoryStore(dbPath));
        var unloadStore = new UnloadEnrichmentStore(capacity: 0);

        DateTime run1Time = new(2026, 12, 1, 9, 0, 0);
        DateTime run2Time = new(2026, 12, 2, 10, 0, 0);
        var tier1Point = CreateDefectPoint(0.45f, 0.55f, "MDBRP");

        UnloadRecordInfo run1Db = CreateUnloadRun(
            "M1",
            "PANEL_RETEST_T10",
            run1Time,
            "[White_Lv=250]",
            testResult: "NG",
            aoiResult: "NG",
            sourceFile: "UnLoad_db_run1.log");
        UnloadRecordInfo run2DbCopy = CreateUnloadRun(
            "M1",
            "PANEL_RETEST_T10",
            run2Time,
            "[White_Lv=355]",
            testResult: "OK",
            defects: [],
            aoiResult: "OK",
            sourceFile: "UnLoad_db_run2.log");
        await sqliteStore.UpsertUnloadRunsAsync([run1Db, run2DbCopy]);

        // Tier-1 RAM has Run 2 with richer AOI spatial point at the exact same (Machine, TimestampTicks)
        UnloadRecordInfo run2RamRicher = CreateUnloadRun(
            "M1",
            "PANEL_RETEST_T10",
            run2Time,
            "[White_Lv=360]",
            testResult: "OK",
            defects: [tier1Point],
            aoiResult: "NG",
            sourceFile: "UnLoad_ram_run2.log");
        unloadStore.Upsert(run2RamRicher);

        var mesService = new MesDetailService(unloadStore: unloadStore, historyStore: sqliteStore);

        // 1. MesDetailService async + sync must NOT stop after Tier-1 RAM; must merge Run 1 (Tier-2) + Run 2 (Tier-1, richer) chronologically.
        IReadOnlyList<MesPanelDetailRecord> asyncMerged =
            await mesService.FindMesPanelDetailsAsync(string.Empty, "PANEL_RETEST_T10", machine: "M1");
        Assert.Equal(2, asyncMerged.Count);
        Assert.Equal("[White_Lv=250]", asyncMerged[0].OtpDefectValue);
        Assert.Equal("[White_Lv=360]", asyncMerged[1].OtpDefectValue);
        Assert.Single(asyncMerged[1].AoiDefects);

        IReadOnlyList<MesPanelDetailRecord> syncMerged =
            mesService.FindMesPanelDetails(string.Empty, "PANEL_RETEST_T10", machine: "M1");
        Assert.Equal(2, syncMerged.Count);
        Assert.Equal("[White_Lv=250]", syncMerged[0].OtpDefectValue);
        Assert.Equal("[White_Lv=360]", syncMerged[1].OtpDefectValue);

        // 2. BackgroundMonitorService.FindMesDetailsAsync must likewise merge Tier-1 + Tier-2 even when MES_1.log candidates are empty.
        using var monitor = Track(new BackgroundMonitorService(
            mesDetailService: mesService,
            unloadEnrichmentStore: unloadStore,
            trustedLogRoots: [dir]));
        MesDetailSearchResult monitorMerged = await monitor.FindMesDetailsAsync(
            [],
            "PANEL_RETEST_T10",
            timeoutSec: 5,
            machine: "M1");
        Assert.True(monitorMerged.FoundFile);
        Assert.Equal(2, monitorMerged.Details.Count);
        Assert.Equal("[White_Lv=250]", monitorMerged.Details[0].OtpDefectValue);
        Assert.Equal("[White_Lv=360]", monitorMerged.Details[1].OtpDefectValue);

        // 3. MainViewModel.ShowMesDetailsForItemAsync fast path & LoadMesDetailPayloadForRowAsync must also merge Tier-1 + Tier-2.
        await WpfStaTestHelper.RunAsync(async () =>
        {
            string appDir = CreateTempDir("app_merge");
            string cfgDir = Path.Combine(appDir, "config");
            Directory.CreateDirectory(cfgDir);
            File.WriteAllText(
                Path.Combine(cfgDir, "settings.json"),
                JsonSerializer.Serialize(new
                {
                    machines = new[]
                    {
                        new { name = "M1", enabled = true, logPath = Path.Combine(appDir, "OTP_1.log") }
                    }
                }),
                Encoding.UTF8);

            var capturingDialog = new CapturingDialogService();
            var mainVm = Track(new MainViewModel(
                appRootDir: appDir,
                dialogService: capturingDialog,
                localizationService: new LocalizationService("en"),
                unloadEnrichmentStore: unloadStore,
                historyStore: sqliteStore,
                enableHistoryPersistence: true));
            mainVm.PersistUserStateOnClose = false;
            mainVm.UiDispatcherOverride = WpfStaTestHelper.Dispatcher;

            var row = GuiDisplayState.NewDisplayItem(1, new UnitRecord
            {
                Index = 1,
                Source = "M1",
                Pmnt = "PMNT-1",
                PanelName = "PANEL_RETEST_T10",
                Timestamp = run2Time,
                MesResult = "Successful",
                UnloadInfo = run2RamRicher
            });

            await mainVm.ShowMesDetailsForItemAsync(row);
            Assert.NotNull(capturingDialog.LastDetails);
            Assert.Equal(2, capturingDialog.LastDetails!.Count);
            Assert.Equal("[White_Lv=250]", capturingDialog.LastDetails[0].OtpDefectValue);
            Assert.Equal("[White_Lv=360]", capturingDialog.LastDetails[1].OtpDefectValue);

            Assert.NotNull(capturingDialog.LastFallbackLoader);
            MesDetailLoadPayload? payload = await capturingDialog.LastFallbackLoader!(row, CancellationToken.None);
            Assert.NotNull(payload);
            Assert.Equal(2, payload!.Details.Count);
            Assert.Equal("[White_Lv=250]", payload.Details[0].OtpDefectValue);
            Assert.Equal("[White_Lv=360]", payload.Details[1].OtpDefectValue);
        });

        // 4. When SQLite throws, Tier-1 RAM must still return cleanly across MesDetailService, BackgroundMonitorService, and MainViewModel.
        var throwingStore = new ThrowingHistoryStore();
        var resilientMes = new MesDetailService(unloadStore: unloadStore, historyStore: throwingStore);
        IReadOnlyList<MesPanelDetailRecord> survived =
            await resilientMes.FindMesPanelDetailsAsync(string.Empty, "PANEL_RETEST_T10", machine: "M1");
        MesPanelDetailRecord singleRam = Assert.Single(survived);
        Assert.Equal("[White_Lv=360]", singleRam.OtpDefectValue);
        Assert.True(throwingStore.QueryCallCount >= 1);

        using var resilientMonitor = Track(new BackgroundMonitorService(
            mesDetailService: resilientMes,
            unloadEnrichmentStore: unloadStore,
            trustedLogRoots: [dir]));
        MesDetailSearchResult survivedMonitor = await resilientMonitor.FindMesDetailsAsync(
            [],
            "PANEL_RETEST_T10",
            timeoutSec: 5,
            machine: "M1");
        Assert.True(survivedMonitor.FoundFile);
        Assert.Single(survivedMonitor.Details);
        Assert.Equal("[White_Lv=360]", survivedMonitor.Details[0].OtpDefectValue);

        await WpfStaTestHelper.RunAsync(async () =>
        {
            string appDir = CreateTempDir("app_throw_merge");
            string cfgDir = Path.Combine(appDir, "config");
            Directory.CreateDirectory(cfgDir);
            File.WriteAllText(
                Path.Combine(cfgDir, "settings.json"),
                JsonSerializer.Serialize(new
                {
                    machines = new[]
                    {
                        new { name = "M1", enabled = true, logPath = Path.Combine(appDir, "OTP_1.log") }
                    }
                }),
                Encoding.UTF8);

            var capturingDialog = new CapturingDialogService();
            var vm = Track(new MainViewModel(
                appRootDir: appDir,
                dialogService: capturingDialog,
                localizationService: new LocalizationService("en"),
                unloadEnrichmentStore: unloadStore,
                historyStore: throwingStore,
                enableHistoryPersistence: true));
            vm.PersistUserStateOnClose = false;
            vm.UiDispatcherOverride = WpfStaTestHelper.Dispatcher;

            var row = GuiDisplayState.NewDisplayItem(1, new UnitRecord
            {
                Index = 1,
                Source = "M1",
                Pmnt = "PMNT-1",
                PanelName = "PANEL_RETEST_T10",
                Timestamp = run2Time,
                MesResult = "Successful",
                UnloadInfo = run2RamRicher
            });

            await vm.ShowMesDetailsForItemAsync(row);
            Assert.NotNull(capturingDialog.LastDetails);
            MesPanelDetailRecord vmRamOnly = Assert.Single(capturingDialog.LastDetails!);
            Assert.Equal("[White_Lv=360]", vmRamOnly.OtpDefectValue);

            MesDetailLoadPayload? payload = await capturingDialog.LastFallbackLoader!(row, CancellationToken.None);
            Assert.NotNull(payload);
            MesPanelDetailRecord payloadRamOnly = Assert.Single(payload!.Details);
            Assert.Equal("[White_Lv=360]", payloadRamOnly.OtpDefectValue);
        });
    }

    [Fact]
    public async Task BackgroundMonitorService_StandaloneUnloadStore_Tier1RamWinsOverTier2SqliteOnCollision()
    {
        string dir = CreateTempDir();
        string dbPath = Path.Combine(dir, "history.db");
        var sqliteStore = Track(new SqliteHistoryStore(dbPath));

        // Separate stores: MesDetailService holds an empty unloadStore; BackgroundMonitorService holds the populated standalone store.
        var mesUnloadStore = new UnloadEnrichmentStore(capacity: 0);
        var standaloneUnloadStore = new UnloadEnrichmentStore(capacity: 0);

        DateTime run1Time = new(2026, 12, 1, 9, 0, 0);
        DateTime run2Time = new(2026, 12, 2, 10, 0, 0);
        var tier1Point = CreateDefectPoint(0.45f, 0.55f, "MDBRP");

        UnloadRecordInfo run1Db = CreateUnloadRun(
            "M1",
            "PANEL_COLLIDE_T1",
            run1Time,
            "[White_Lv=250]",
            testResult: "NG",
            aoiResult: "NG",
            sourceFile: "UnLoad_db_run1.log");
        UnloadRecordInfo run2DbStale = CreateUnloadRun(
            "M1",
            "PANEL_COLLIDE_T1",
            run2Time,
            "[White_Lv=355]",
            testResult: "OK",
            defects: [],
            aoiResult: "OK",
            sourceFile: "UnLoad_db_run2.log");
        await sqliteStore.UpsertUnloadRunsAsync([run1Db, run2DbStale]);

        // Tier-1 RAM on standalone store has richer data at exact same (Machine, TimestampTicks) as run2DbStale
        UnloadRecordInfo run2RamRicher = CreateUnloadRun(
            "M1",
            "PANEL_COLLIDE_T1",
            run2Time,
            "[White_Lv=360]",
            testResult: "OK",
            defects: [tier1Point],
            aoiResult: "NG",
            sourceFile: "UnLoad_ram_run2.log");
        standaloneUnloadStore.Upsert(run2RamRicher);

        var mesService = new MesDetailService(unloadStore: mesUnloadStore, historyStore: sqliteStore);
        using var monitor = Track(new BackgroundMonitorService(
            mesDetailService: mesService,
            unloadEnrichmentStore: standaloneUnloadStore,
            trustedLogRoots: [dir]));

        MesDetailSearchResult result = await monitor.FindMesDetailsAsync(
            [],
            "PANEL_COLLIDE_T1",
            timeoutSec: 5,
            machine: "M1");

        Assert.True(result.FoundFile);
        Assert.Equal(2, result.Details.Count);
        Assert.Equal("[White_Lv=250]", result.Details[0].OtpDefectValue);
        Assert.Equal("[White_Lv=360]", result.Details[1].OtpDefectValue);
        Assert.Single(result.Details[1].AoiDefects);
        Assert.Equal("UnLoad_ram_run2.log", result.Details[1].SourceFile);
    }

    [Fact]
    public async Task MesDetailService_LogTimeRegexAndLongReturnMessage_ParsesSlashIsoMicros_AndPreservesNgReturn()
    {
        string dir = CreateTempDir();
        string mesPath = Path.Combine(dir, "MES_1.log");
        string longNgMessage = "NG_REASON_" + new string('E', 1490);
        Assert.Equal(1500, longNgMessage.Length);

        string entry =
            $"[2026/12/01T23:59:59.123456] send[LUATHREAD] <MESSAGE><HEADER></HEADER><BODY><PANELNAME>PANEL_SLASH_ISO</PANELNAME><OTPDEFECTCODE>[OTP-XYLV-NG]</OTPDEFECTCODE><OTPDEFECTVALUE>[White_Lv=280]</OTPDEFECTVALUE><TESTRESULT>NG</TESTRESULT></BODY><RETURN><RETURNCODE>1</RETURNCODE><RETURNMESSAGE>{longNgMessage}</RETURNMESSAGE></RETURN></MESSAGE>\n";
        File.WriteAllText(mesPath, entry, Encoding.UTF8);

        var sut = new MesDetailService();
        IReadOnlyList<MesPanelDetailRecord> records =
            await sut.FindMesPanelDetailsAsync(mesPath, "PANEL_SLASH_ISO", machine: "M1");

        MesPanelDetailRecord rec = Assert.Single(records);
        Assert.Equal("2026/12/01T23:59:59.123456", rec.LogTime);
        Assert.StartsWith("Fail (", rec.MesResult, StringComparison.Ordinal);
        Assert.Contains(longNgMessage, rec.MesResult, StringComparison.Ordinal);

        // Short-read / premature EOF must set hadReadError = true and NEVER cache truncated results across all 3 scan modes.
        byte[] fullBytes = Encoding.UTF8.GetBytes(entry);
        var shortReadService = new MesDetailService
        {
            OpenReadStreamOverride = _ => new ShortReadStream(fullBytes, maxBytesReadable: fullBytes.Length / 2)
        };

        _ = await shortReadService.FindMesPanelDetailsAsync(mesPath, "PANEL_SLASH_ISO", machine: "M1");
        Assert.Equal(0, shortReadService.Cache.Count);

        _ = shortReadService.ExtractRecentPanelRecords(mesPath, machine: "M1");
        Assert.Equal(0, shortReadService.SpcScanCache.Count);

        _ = shortReadService.ExtractPanelRecordsInWindow(
            mesPath,
            new DateTime(2026, 12, 1, 0, 0, 0),
            new DateTime(2026, 12, 2, 23, 59, 59),
            machine: "M1");
        Assert.Equal(0, shortReadService.SpcScanCache.Count);
    }

    [Fact]
    public void MesDetailService_MesSpecs_SupportsMaxForContrastAndNtsc_AndRejectsInvertedMinMax()
    {
        var specs = new Dictionary<string, MesParameterSpec>(StringComparer.OrdinalIgnoreCase)
        {
            ["contrast"] = new MesParameterSpec { Min = 1050, Max = 2000 },
            ["ntsc"] = new MesParameterSpec { Min = 42, Max = 85 },
            ["cct"] = new MesParameterSpec { Min = 9000, Max = 5000 }
        };

        var sut = new MesDetailService(specs);

        MesParameterEvaluation contrastTooHigh = sut.EvaluateParameter("Contrast", "2500");
        Assert.Equal("NG", contrastTooHigh.StatusText);
        Assert.Equal(MesEvaluationStatus.Ng, contrastTooHigh.EvaluationStatus);

        MesParameterEvaluation contrastValid = sut.EvaluateParameter("Contrast", "1500");
        Assert.Equal("OK", contrastValid.StatusText);
        Assert.Equal(MesEvaluationStatus.Ok, contrastValid.EvaluationStatus);

        MesParameterEvaluation ntscTooHighPct = sut.EvaluateParameter("NTSC", "90%");
        Assert.Equal("NG", ntscTooHighPct.StatusText);
        Assert.Equal(MesEvaluationStatus.Ng, ntscTooHighPct.EvaluationStatus);

        MesParameterEvaluation ntscValidPct = sut.EvaluateParameter("NTSC", "72%");
        Assert.Equal("OK", ntscValidPct.StatusText);
        Assert.Equal(MesEvaluationStatus.Ok, ntscValidPct.EvaluationStatus);

        MesParameterEvaluation ntscZeroPct = sut.EvaluateParameter("NTSC", "0%");
        Assert.Equal("N/A", ntscZeroPct.StatusText);
        Assert.Equal(MesEvaluationStatus.Neutral, ntscZeroPct.EvaluationStatus);

        MesParameterEvaluation ntscTooHighRatio = sut.EvaluateParameter("NTSC", "0.90");
        Assert.Equal("NG", ntscTooHighRatio.StatusText);
        Assert.Equal(MesEvaluationStatus.Ng, ntscTooHighRatio.EvaluationStatus);

        MesParameterEvaluation ntscValidRatio = sut.EvaluateParameter("NTSC", "0.72");
        Assert.Equal("OK", ntscValidRatio.StatusText);
        Assert.Equal(MesEvaluationStatus.Ok, ntscValidRatio.EvaluationStatus);

        MesParameterEvaluation ntscZero = sut.EvaluateParameter("NTSC", "0");
        Assert.Equal("N/A", ntscZero.StatusText);
        Assert.Equal(MesEvaluationStatus.Neutral, ntscZero.EvaluationStatus);

        MesParameterEvaluation cctValidDefault = sut.EvaluateParameter("CCT", "6500K");
        Assert.Equal("OK", cctValidDefault.StatusText);
        Assert.Equal(MesEvaluationStatus.Ok, cctValidDefault.EvaluationStatus);

        // Also verify inverted contrast and ntsc specs fall back to defaults cleanly
        var invertedOpticalSpecs = new Dictionary<string, MesParameterSpec>(StringComparer.OrdinalIgnoreCase)
        {
            ["contrast"] = new MesParameterSpec { Min = 3000, Max = 1000 },
            ["ntsc"] = new MesParameterSpec { Min = 85, Max = 42 }
        };
        var invertedSut = new MesDetailService(invertedOpticalSpecs);
        Assert.Equal("OK", invertedSut.EvaluateParameter("Contrast", "1500").StatusText);
        Assert.Equal("OK", invertedSut.EvaluateParameter("NTSC", "90%").StatusText);
    }

    [Fact]
    public async Task CameraImageService_MidnightPlusMinusOneDay_StrictWildcardBoundary_AndRunScopedCache()
    {
        string root = CreateTempDir();
        string dec01Dir = Path.Combine(root, "202612", "01");
        string dec02Dir = Path.Combine(root, "202612", "02");
        Directory.CreateDirectory(dec01Dir);
        Directory.CreateDirectory(dec02Dir);

        // 1. Midnight +1 day: panel timestamp 2026-12-01 23:59:55 saved into 202612\02
        string midnightFolder = Path.Combine(dec02Dir, "OK_P_MIDNIGHT_1202000003_A1");
        Directory.CreateDirectory(midnightFolder);

        // 1b. Midnight -1 day: panel timestamp 2026-12-02 00:00:05 saved into 202612\01
        string midnightMinusFolder = Path.Combine(dec01Dir, "OK_P_MIDNIGHTREV_1201235958_A1");
        Directory.CreateDirectory(midnightMinusFolder);

        // 2. Strict token boundary: P1234_A1 must NOT match panel P123
        Directory.CreateDirectory(Path.Combine(dec01Dir, "OK_P1234_1201100000_A1"));
        Directory.CreateDirectory(Path.Combine(dec01Dir, "OK_P123_1201100000_A10"));

        // 3. Same-day retest runs at different timestamps must NOT collide in cache or tie-break
        string run1Folder = Path.Combine(dec01Dir, "OK_P_RETEST_CAM_1201090000_A1");
        string run2Folder = Path.Combine(dec01Dir, "OK_P_RETEST_CAM_1201143005_A1");
        Directory.CreateDirectory(run1Folder);
        Directory.CreateDirectory(run2Folder);

        var fixedTime = new FixedTimeProvider(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.FromHours(7)));
        var service = new CameraImageService(timeProvider: fixedTime);

        string? foundMidnight = await service.FindPanelImageFolderAsync(
            root,
            "P_MIDNIGHT",
            "A1",
            new DateTime(2026, 12, 1, 23, 59, 55));
        Assert.Equal(midnightFolder, foundMidnight);

        string? foundMidnightMinus = await service.FindPanelImageFolderAsync(
            root,
            "P_MIDNIGHTREV",
            "A1",
            new DateTime(2026, 12, 2, 0, 0, 5));
        Assert.Equal(midnightMinusFolder, foundMidnightMinus);

        string? boundaryMiss = await service.FindPanelImageFolderAsync(
            root,
            "P123",
            "A1",
            new DateTime(2026, 12, 1, 10, 0, 0));
        Assert.Null(boundaryMiss);

        string? foundRun1 = await service.FindPanelImageFolderAsync(
            root,
            "P_RETEST_CAM",
            "A1",
            new DateTime(2026, 12, 1, 9, 0, 1));
        Assert.Equal(run1Folder, foundRun1);

        string? foundRun2 = await service.FindPanelImageFolderAsync(
            root,
            "P_RETEST_CAM",
            "A1",
            new DateTime(2026, 12, 1, 14, 30, 0));
        Assert.Equal(run2Folder, foundRun2);
    }

    [Fact]
    public async Task CameraImageService_ProbeCoalescing_IsolatesShortVsLongTimeouts_AndForceProbeBypassesCooldown()
    {
        string localDir = CreateTempDir();
        var probeEntered600 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release600 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var observedTimeouts = new ConcurrentQueue<int>();
        int blockFirst600 = 0;

        var service = new CameraImageService
        {
            TcpHostProbeOverride = async (_, timeoutMs, _) =>
            {
                observedTimeouts.Enqueue(timeoutMs);
                if (timeoutMs == 600 && Interlocked.CompareExchange(ref blockFirst600, 1, 0) == 0)
                {
                    probeEntered600.TrySetResult();
                    return await release600.Task;
                }

                return true;
            }
        };

        // Local path must keep ProbeExecutionCount == 0
        Assert.True(await service.TestHostReachableAsync(localDir, timeoutMs: 200));
        Assert.Equal(0, service.ProbeExecutionCount);

        // Slow non-UNC mapped drive check must respect bounded timeout and keep ProbeExecutionCount == 0
        var slowMappedGate = new ManualResetEventSlim(false);
        try
        {
            var slowLocalService = new CameraImageService
            {
                LocalPathExistsOverride = _ =>
                {
                    slowMappedGate.Wait(TimeSpan.FromSeconds(5));
                    return true;
                }
            };
            bool timedOutLocal = await slowLocalService.TestHostReachableAsync(@"Z:\MappedShare\LOG", timeoutMs: 40);
            Assert.False(timedOutLocal);
            Assert.Equal(0, slowLocalService.ProbeExecutionCount);
        }
        finally
        {
            slowMappedGate.Set();
            slowMappedGate.Dispose();
        }

        // Concurrent 600ms health probe and 1500ms log probe must NOT coalesce down to 600ms
        string uncPath = @"\\10.10.20.30\e\LOG";
        Task<bool> probe600a = service.TestHostReachableAsync(uncPath, timeoutMs: 600);
        Task<bool> probe600b = service.TestHostReachableAsync(uncPath, timeoutMs: 600);
        await probeEntered600.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Task<bool> probe1500 = service.TestHostReachableAsync(uncPath, timeoutMs: 1500);
        Assert.True(await probe1500);

        release600.SetResult(false);
        await Task.WhenAll(probe600a, probe600b);

        Assert.Equal(2, service.ProbeExecutionCount);
        Assert.Contains(600, observedTimeouts);
        Assert.Contains(1500, observedTimeouts);

        // Mark host unreachable: normal probe skips TCP, bypassCircuitBreaker: true executes fresh probe immediately
        int beforeBypass = service.ProbeExecutionCount;
        service.MarkHostUnreachable(uncPath);
        Assert.False(await service.TestHostReachableAsync(uncPath, timeoutMs: 600, bypassCircuitBreaker: false));
        Assert.Equal(beforeBypass, service.ProbeExecutionCount);

        Assert.True(await service.TestHostReachableAsync(uncPath, timeoutMs: 600, bypassCircuitBreaker: true));
        Assert.Equal(beforeBypass + 1, service.ProbeExecutionCount);

        // Also verify MainViewModel.UpdateCameraHealthAsync(force: true) wires bypassCircuitBreaker: true
        int beforeForce = service.ProbeExecutionCount;
        service.MarkHostUnreachable(uncPath);

        string appDir = CreateTempDir("app_force");
        string cfgDir = Path.Combine(appDir, "config");
        Directory.CreateDirectory(cfgDir);
        File.WriteAllText(
            Path.Combine(cfgDir, "settings.json"),
            JsonSerializer.Serialize(new
            {
                machines = new[]
                {
                    new
                    {
                        name = "M1",
                        enabled = true,
                        logPath = Path.Combine(appDir, "OTP_1.log"),
                        images = new[]
                        {
                            new { root = uncPath, code = "A1" }
                        }
                    }
                }
            }),
            Encoding.UTF8);

        await WpfStaTestHelper.RunAsync(async () =>
        {
            var vm = Track(new MainViewModel(
                appRootDir: appDir,
                cameraImageService: service,
                dialogService: new CapturingDialogService(),
                localizationService: new LocalizationService("en"),
                tuning: new TuningOptions { CameraHealthTimeoutMs = 1500 },
                enableHistoryPersistence: false));
            vm.PersistUserStateOnClose = false;
            vm.UiDispatcherOverride = WpfStaTestHelper.Dispatcher;

            await vm.UpdateCameraHealthAsync(force: true);
        });

        Assert.True(service.ProbeExecutionCount > beforeForce);
    }

    [Fact]
    public async Task MainViewModel_OpenPanelImages_RespectsTargetSide_AndLocalizesCameraHealthTooltip()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            string dir = CreateTempDir();
            string camLeftRoot = Path.Combine(dir, "CamA1");
            string camRightRoot = Path.Combine(dir, "CamB1");
            string leftPanelDir = Path.Combine(camLeftRoot, "202612", "03", "OK_P_SIDE_1203100000_A1");
            string rightPanelDir = Path.Combine(camRightRoot, "202612", "03", "OK_P_SIDE_1203100000_B1");
            Directory.CreateDirectory(leftPanelDir);
            Directory.CreateDirectory(rightPanelDir);

            string cfgDir = Path.Combine(dir, "config");
            Directory.CreateDirectory(cfgDir);
            File.WriteAllText(
                Path.Combine(cfgDir, "settings.json"),
                JsonSerializer.Serialize(new
                {
                    machines = new[]
                    {
                        new
                        {
                            name = "M1",
                            enabled = true,
                            logPath = Path.Combine(dir, "OTP_1.log"),
                            images = new[]
                            {
                                new { root = camLeftRoot, code = "A1" },
                                new { root = camRightRoot, code = "B1" }
                            }
                        }
                    }
                }),
                Encoding.UTF8);

            var loc = new LocalizationService("en");
            var vm = Track(new MainViewModel(
                appRootDir: dir,
                dialogService: new CapturingDialogService(),
                localizationService: loc,
                enableHistoryPersistence: false));
            vm.PersistUserStateOnClose = false;
            vm.UiDispatcherOverride = WpfStaTestHelper.Dispatcher;

            var openedFolders = new ConcurrentQueue<string>();
            vm.LaunchExplorerFolderOverride = path => openedFolders.Enqueue(path);

            var row = GuiDisplayState.NewDisplayItem(1, new UnitRecord
            {
                Index = 1,
                Source = "M1",
                Pmnt = "PMNT-1",
                PanelName = "P_SIDE",
                Timestamp = new DateTime(2026, 12, 3, 10, 0, 0),
                MesResult = "Successful",
                UnloadInfo = CreateUnloadRun(
                    "M1",
                    "P_SIDE",
                    new DateTime(2026, 12, 3, 10, 0, 0),
                    "[White_Lv=350]") with
                {
                    CameraLogPath = leftPanelDir
                }
            });

            // Request Right side even though CameraLogPath points to Left (A1)
            await vm.OpenPanelImagesForRowAsync(row, CameraTargetSide.Right);
            string openedRight = Assert.Single(openedFolders);
            Assert.Equal(Path.GetFullPath(rightPanelDir), openedRight);

            // Request Left side uses Left (A1) cleanly
            while (openedFolders.TryDequeue(out _)) { }
            await vm.OpenPanelImagesForRowAsync(row, CameraTargetSide.Left);
            string openedLeft = Assert.Single(openedFolders);
            Assert.Equal(Path.GetFullPath(leftPanelDir), openedLeft);

            // Check CameraHealthStatus tooltip localization across EN -> VI -> ZH
            await vm.UpdateCameraHealthAsync(force: true);
            Assert.NotEmpty(vm.CameraHealthItems);
            Assert.Contains("Online", vm.CameraHealthItems[0].ToolTip, StringComparison.Ordinal);
            Assert.Contains("Path:", vm.CameraHealthItems[0].ToolTip, StringComparison.Ordinal);

            Assert.True(loc.SetLanguage("vi"));
            string viTooltip = vm.CameraHealthItems[0].ToolTip;
            Assert.DoesNotContain("Path:", viTooltip, StringComparison.Ordinal);
            Assert.Contains("Đường dẫn:", viTooltip, StringComparison.Ordinal);

            Assert.True(loc.SetLanguage("zh"));
            string zhTooltip = vm.CameraHealthItems[0].ToolTip;
            Assert.Contains("路径:", zhTooltip, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task CameraImageService_SkipsTier3WhenDateFolderExists_AndBoundsTier3AndHandlesDuplicateCodes()
    {
        string dir = CreateTempDir();
        string camRoot = Path.Combine(dir, "CamB2");
        Directory.CreateDirectory(Path.Combine(camRoot, "202612", "03"));
        Directory.CreateDirectory(Path.Combine(camRoot, "202501", "01", "OK_P_WRONG_SIDE_1203100000_B2"));

        var svc = new CameraImageService();

        // Standard date layout exists for timestamp -> Tier 3 must NOT crawl historical 202501 container.
        string? skippedTier3 = await svc.FindPanelImageFolderAsync(
            camRoot,
            "P_WRONG_SIDE",
            "B2",
            new DateTime(2026, 12, 3, 10, 0, 0));
        Assert.Null(skippedTier3);

        // When timestamp is null, Tier 3 caps level-1 container scan to top 3 newest months.
        string unknownRoot = Path.Combine(dir, "CamUnknown");
        for (int m = 1; m <= 6; m++)
        {
            Directory.CreateDirectory(Path.Combine(unknownRoot, $"2026{m:D2}", "01"));
        }
        Directory.CreateDirectory(Path.Combine(unknownRoot, "202601", "01", "OK_P_OLD_MONTH_B2"));
        Directory.CreateDirectory(Path.Combine(unknownRoot, "202606", "01", "OK_P_RECENT_MONTH_B2"));

        Assert.Null(await svc.FindPanelImageFolderAsync(unknownRoot, "P_OLD_MONTH", "B2", timestamp: null));
        Assert.NotNull(await svc.FindPanelImageFolderAsync(unknownRoot, "P_RECENT_MONTH", "B2", timestamp: null));

        // Duplicate camera Code across enabled machines + shared endpoint with disabled earlier machine must not crash or hide.
        string appDir = CreateTempDir("cam_dup");
        string sharedCam = Path.Combine(appDir, "CamShared");
        string otherCam = Path.Combine(appDir, "CamOther");
        Directory.CreateDirectory(sharedCam);
        Directory.CreateDirectory(otherCam);

        string cfgDir = Path.Combine(appDir, "config");
        Directory.CreateDirectory(cfgDir);
        File.WriteAllText(
            Path.Combine(cfgDir, "settings.json"),
            JsonSerializer.Serialize(new
            {
                machines = new[]
                {
                    new { name = "M1", enabled = false, logPath = Path.Combine(appDir, "M1.log"), images = new[] { new { root = sharedCam, code = "A1" } } },
                    new { name = "M2", enabled = true,  logPath = Path.Combine(appDir, "M2.log"), images = new[] { new { root = sharedCam, code = "A1" } } },
                    new { name = "M3", enabled = true,  logPath = Path.Combine(appDir, "M3.log"), images = new[] { new { root = otherCam,  code = "A1" } } }
                }
            }),
            Encoding.UTF8);

        await WpfStaTestHelper.RunAsync(() =>
        {
            var vm = Track(new MainViewModel(
                appRootDir: appDir,
                dialogService: new CapturingDialogService(),
                localizationService: new LocalizationService("en"),
                enableHistoryPersistence: false));
            vm.PersistUserStateOnClose = false;
            vm.UiDispatcherOverride = WpfStaTestHelper.Dispatcher;

            vm.MachineRows[0].Enabled = true;
            vm.MachineRows[0].Enabled = false;

            Assert.Equal(2, vm.CameraHealthItems.Count);
            Assert.Contains(vm.CameraHealthItems, c => string.Equals(c.Root, sharedCam, StringComparison.OrdinalIgnoreCase));
            Assert.Contains(vm.CameraHealthItems, c => string.Equals(c.Root, otherCam, StringComparison.OrdinalIgnoreCase));
        });
    }

    [Fact]
    public async Task MesDetailService_SpcScansUseDedicatedBoundedCacheWithoutEvictingPanelLookups()
    {
        string dir = CreateTempDir();
        string mesPath = Path.Combine(dir, "MES_1.log");

        var sb = new StringBuilder();
        sb.Append("[2026-12-01 10:00:00] send[LUATHREAD] <MESSAGE><HEADER></HEADER><BODY><PANELNAME>PANEL_KEEP</PANELNAME><OTPDEFECTCODE>[White_Lv]</OTPDEFECTCODE><OTPDEFECTVALUE>[White_Lv=330]</OTPDEFECTVALUE><TESTRESULT>OK</TESTRESULT></BODY></MESSAGE>\n");
        for (int i = 0; i < 110; i++)
        {
            string stamp = new DateTime(2026, 12, 1, 10, 1, 0).AddMinutes(i).ToString("yyyy-MM-dd HH:mm:ss");
            sb.Append($"[{stamp}] send[LUATHREAD] <MESSAGE><HEADER></HEADER><BODY><PANELNAME>P_{i:D3}</PANELNAME><OTPDEFECTCODE>[White_Lv]</OTPDEFECTCODE><OTPDEFECTVALUE>[White_Lv=335]</OTPDEFECTVALUE><TESTRESULT>OK</TESTRESULT></BODY></MESSAGE>\n");
        }
        File.WriteAllText(mesPath, sb.ToString(), Encoding.UTF8);

        var sut = new MesDetailService();
        IReadOnlyList<MesPanelDetailRecord> panelHits = await sut.FindMesPanelDetailsAsync(mesPath, "PANEL_KEEP", machine: "M1");
        Assert.Single(panelHits);
        Assert.Equal(1, sut.Cache.Count);

        for (int i = 0; i < 105; i++)
        {
            DateTime start = new DateTime(2026, 12, 1, 10, 1, 0).AddMinutes(i);
            _ = sut.ExtractPanelRecordsInWindow(mesPath, start, start.AddSeconds(30), machine: "M1");
        }

        // Single-panel lookup cache must NOT be evicted by 105 SPC window scans.
        Assert.Equal(1, sut.Cache.Count);
        Assert.True(sut.Cache.TryGetValue($"{Path.GetFullPath(mesPath)}|M1|PANEL_KEEP", out _));
        Assert.InRange(sut.SpcScanCache.Count, 1, 4);

        sut.ClearSpcScanCache();
        Assert.Equal(0, sut.SpcScanCache.Count);
        Assert.Equal(1, sut.Cache.Count);
    }

    private sealed class ShortReadStream(byte[] payload, int maxBytesReadable) : Stream
    {
        private int _position;

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => payload.Length;
        public override long Position
        {
            get => _position;
            set => _position = (int)Math.Clamp(value, 0, payload.Length);
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int remainingAllowed = Math.Max(0, maxBytesReadable - _position);
            int toCopy = Math.Min(count, remainingAllowed);
            if (toCopy <= 0)
                return 0;

            Buffer.BlockCopy(payload, _position, buffer, offset, toCopy);
            _position += toCopy;
            return toCopy;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            long target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => payload.Length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            _position = (int)Math.Clamp(target, 0, payload.Length);
            return _position;
        }

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class ThrowingHistoryStore : IHistoryStore
    {
        private int _queryCallCount;
        public int QueryCallCount => Volatile.Read(ref _queryCallCount);

        public Task UpsertUnitsAsync(IReadOnlyList<UnitRecord> units, CancellationToken ct = default) => Task.CompletedTask;
        public Task UpsertUnloadRunsAsync(IReadOnlyList<UnloadRecordInfo> runs, CancellationToken ct = default) => Task.CompletedTask;
        public Task<IReadOnlyList<UnitRecord>> QueryUnitsAsync(IReadOnlyList<string>? machines, DateTime? startTime, DateTime? endTime, int maxRows = 0, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<UnitRecord>>([]);
        public Task<IReadOnlyList<UnloadRecordInfo>> QueryUnloadRunsAsync(IReadOnlyList<string>? machines, DateTime? startTime, DateTime? endTime, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<UnloadRecordInfo>>([]);

        public Task<IReadOnlyList<UnloadRecordInfo>> QueryUnloadRunsByPanelAsync(string? machine, string panelName, int maxRuns = 20, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _queryCallCount);
            throw new InvalidOperationException("Simulated SQLite read failure");
        }

        public Task<HistoryPurgeResult> PurgeExpiredAsync(DateTime? asOfLocal = null, CancellationToken ct = default) =>
            Task.FromResult(new HistoryPurgeResult(0, 0, DateTime.Now));
        public Task FlushAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    private sealed class CapturingDialogService : IDialogService
    {
        public IReadOnlyList<MesPanelDetailRecord>? LastDetails { get; private set; }
        public Func<DisplayRowViewModel, CancellationToken, Task<MesDetailLoadPayload?>>? LastFallbackLoader { get; private set; }

        public string? ShowOpenFileDialog(string title, string filter, string? initialDirectory = null) => null;
        public string? ShowSaveFileDialog(string title, string filter, string defaultExt, string initialFileName, string? initialDirectory = null) => null;
        public void ShowMessage(string message, string title, DialogMessageSeverity severity = DialogMessageSeverity.Information) { }

        public void ShowMesDetailDialog(
            DisplayRowViewModel item,
            IReadOnlyList<MesPanelDetailRecord> details,
            string mesLogPath,
            BackgroundMonitorService? backgroundMonitor = null,
            IReadOnlyList<CameraImageConfig>? cameraConfigs = null)
        {
            LastDetails = details;
        }

        public void ShowMesDetailDialog(
            DisplayRowViewModel item,
            IReadOnlyList<MesPanelDetailRecord> details,
            string mesLogPath,
            BackgroundMonitorService? backgroundMonitor,
            IReadOnlyList<CameraImageConfig>? cameraConfigs,
            IAoiDefectDictionaryService? defectDictionary,
            Func<DisplayRowViewModel, Task>? openImageFolderAsync,
            Func<DisplayRowViewModel, CancellationToken, Task<MesDetailLoadPayload?>>? mesFallbackLoaderAsync,
            ILocalizationService? localizationService,
            Func<DisplayRowViewModel, Action<string, DialogMessageSeverity>?, CancellationToken, Task>? openImageFolderWithFeedbackAsync)
        {
            LastDetails = details;
            LastFallbackLoader = mesFallbackLoaderAsync;
        }
    }
}
