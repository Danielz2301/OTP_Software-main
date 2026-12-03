using System.IO;
using System.Text;
using System.Windows;
using OTPSoftware.App.ViewModels;
using OTPSoftware.App.Views.Inspectors;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;
using OTPSoftware.Core.Services;
using Xunit;

namespace OTPSoftware.Tests;

public sealed class AoiDictionaryAndHitTestP1Tests : IDisposable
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
        string root = Path.Combine(Path.GetTempPath(), "OTP_P1_T3_" + Guid.NewGuid().ToString("N"));
        string target = string.IsNullOrEmpty(subDir) ? root : Path.Combine(root, subDir);
        Directory.CreateDirectory(target);
        _tempDirs.Add(root);
        return target;
    }

    private static MachineConfig CreateMachineWithGeneralCfg(
        string name,
        string machineRoot,
        string picAbnormalCode,
        string algAbnormalCode = "MFPTN",
        bool enabled = true,
        bool useLoopbackUncLogPath = false)
    {
        string logsDir = Path.Combine(machineRoot, "logs");
        string generalCfgDir = Path.Combine(machineRoot, "GeneralCfg");
        Directory.CreateDirectory(logsDir);
        Directory.CreateDirectory(generalCfgDir);

        WriteGeneralCfgFiles(generalCfgDir, picAbnormalCode, algAbnormalCode);

        string localLogPath = Path.Combine(logsDir, "OTP_1.log");
        File.WriteAllText(localLogPath, string.Empty, Encoding.UTF8);

        string logPath = useLoopbackUncLogPath ? ToLoopbackUncPath(localLogPath) : localLogPath;
        return new MachineConfig
        {
            Name = name,
            Enabled = enabled,
            LogPath = logPath
        };
    }

    private static void WriteGeneralCfgFiles(
        string generalCfgDir,
        string picAbnormalCode,
        string algAbnormalCode = "MFPTN",
        string extraDefectCode = "MuraDark")
    {
        string defectTypeJson = $$"""
            {
              "DefectType": [
                { "Type": 10, "Code": "{{extraDefectCode}}", "MESbelong": "Mura", "belong": 3, "Name": "mura黑团" },
                { "Type": 2, "Code": "White_InDark", "MESbelong": "BrightDot", "belong": 1, "Name": "亮点" }
              ]
            }
            """;

        string defectGradeJson = $$"""
            {
              "PicAbnormal": { "code": "{{picAbnormalCode}}" },
              "AlgAbnormal": { "code": "{{algAbnormalCode}}" },
              "Defect": [
                { "Code": "MDBRP", "IndexCode": 2, "Name": "亮点" }
              ]
            }
            """;

        File.WriteAllText(Path.Combine(generalCfgDir, "DefectType.json"), defectTypeJson, Encoding.UTF8);
        File.WriteAllText(Path.Combine(generalCfgDir, "defectGradeSetting.json"), defectGradeJson, Encoding.UTF8);
    }

    private static string ToLoopbackUncPath(string localPath)
    {
        string full = Path.GetFullPath(localPath);
        if (full.Length >= 2 && full[1] == ':')
        {
            return $@"\\127.0.0.1\{char.ToUpperInvariant(full[0])}$\{full[2..].TrimStart(Path.DirectorySeparatorChar)}";
        }
        return full;
    }

    [Fact]
    public async Task EnsureLoadedForMachinesAsync_AclOrFileIoErrorOnGeneralCfg_DoesNotTripGlobalHostCircuitBreaker()
    {
        string machineRoot = CreateTempDir("MachineUncLock");
        MachineConfig machine = CreateMachineWithGeneralCfg("M_LOCK", machineRoot, "PIC_LOCK", useLoopbackUncLogPath: true);

        string localDefectTypePath = Path.Combine(machineRoot, "GeneralCfg", "DefectType.json");
        string uncLogPath = machine.LogPath;
        Assert.True(
            Directory.Exists(Path.GetDirectoryName(uncLogPath)),
            $"Expected loopback admin share to be reachable at '{Path.GetDirectoryName(uncLogPath)}'.");

        var fakeCamera = new TrackingCameraImageService();
        var service = new AoiDefectDictionaryService(cameraImageService: fakeCamera, hostTimeoutMs: 500);

        // 1. Hold GeneralCfg\DefectType.json open exclusively (FileShare.None) to trigger IOException on read.
        using (var exclusiveLock = new FileStream(localDefectTypePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await service.EnsureLoadedForMachinesAsync([machine]);
        }

        Assert.True(fakeCamera.TestHostReachableCalls >= 1);
        Assert.Equal(0, fakeCamera.MarkHostUnreachableCount);
        Assert.False(fakeCamera.IsHostCircuitOpen(machine.LogPath));

        // 2. Also verify corrupt JSON in GeneralCfg\DefectType.json never trips the global circuit breaker.
        File.WriteAllText(localDefectTypePath, "{ corrupt-json", Encoding.UTF8);
        await service.EnsureLoadedForMachinesAsync([machine]);

        Assert.Equal(0, fakeCamera.MarkHostUnreachableCount);
        Assert.False(fakeCamera.IsHostCircuitOpen(machine.LogPath));

        // 3. Also verify pre-canceled token cancels cleanly without marking host unreachable.
        using var canceledCts = new CancellationTokenSource();
        canceledCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.EnsureLoadedForMachinesAsync([machine], canceledCts.Token));

        Assert.Equal(0, fakeCamera.MarkHostUnreachableCount);
    }

    [Fact]
    public void Classify_PointWithDefectTypeIdAndEmptyCode_PrefersTypeIdOverPanelFallbackCode()
    {
        var dictionary = new AoiDefectDictionaryService();

        var pointWithTypeIdOnly = new AoiDefectPoint
        {
            DefectCode = string.Empty,
            DefectTypeId = 10 // MuraDark (Mura) in embedded CSOT dictionary
        };

        AoiDefectMetadata metaByType = dictionary.Classify(pointWithTypeIdOnly, fallbackCode: "MDBRP");
        Assert.Equal(10, metaByType.TypeId);
        Assert.Equal("Mura", metaByType.MesBelong);
        Assert.Equal("MuraDark", metaByType.Code);

        // Explicit point.DefectCode still takes precedence over both DefectTypeId and fallbackCode.
        var pointWithExplicitCode = new AoiDefectPoint
        {
            DefectCode = "MDDPT", // BlackDot
            DefectTypeId = 10
        };

        AoiDefectMetadata metaByCode = dictionary.Classify(pointWithExplicitCode, fallbackCode: "MDBRP");
        Assert.Equal("MDDPT", metaByCode.Code);
        Assert.Equal("BlackDot", metaByCode.MesBelong);

        // Repeated DefectType.Code ("LCD" appears at Type 37 BlackDot and Type 38 BrightDot) disambiguates via TypeId.
        var repeatedCodePoint = new AoiDefectPoint
        {
            DefectCode = "LCD",
            DefectTypeId = 38
        };

        AoiDefectMetadata repeatedMeta = dictionary.Classify(repeatedCodePoint, fallbackCode: "MDDPT");
        Assert.Equal(38, repeatedMeta.TypeId);
        Assert.Equal("BrightDot", repeatedMeta.MesBelong);

        // When both point.DefectCode is empty and DefectTypeId < 0, panel fallbackCode still applies.
        var fallbackOnlyPoint = new AoiDefectPoint
        {
            DefectCode = string.Empty,
            DefectTypeId = -1
        };

        AoiDefectMetadata fallbackMeta = dictionary.Classify(fallbackOnlyPoint, fallbackCode: "MDBRP");
        Assert.Equal("MDBRP", fallbackMeta.Code);
        Assert.Equal("BrightDot", fallbackMeta.MesBelong);
    }

    [Fact]
    public void UnloadLogParser_ItemWithDefectTypeIdAndBlankDefectCode_DoesNotCopyPanelFallbackCodeIntoPoint()
    {
        var dictionary = new AoiDefectDictionaryService();
        var parser = new UnloadLogParserService(dictionary);

        const string unloadLine =
            """[2026-11-30 08:15:30.123] Send UI information:{"panelName":"PANEL_T3","aoi":{"Result":false,"defectCode":"MDBRP","defectGrade":"A","workStation":"AOI1","TT":1.2,"TestData":{"Roi":"0,0,1920,1080","TotalDefectInfo":[{"X":960,"Y":540,"W":10,"H":10,"Type":10,"CameraName":"Cam1","PicName":"B0","AttachInfo":{"szReal":1.5,"areaReal":2.2}}]}}}""";

        bool parsed = parser.TryParseSendUiInformationLine(unloadLine, machine: "EQP1", sourceFile: "UnLoad_1.log", out var record);
        Assert.True(parsed);
        Assert.NotNull(record);

        AoiDefectPoint point = Assert.Single(record!.AoiDefects);
        Assert.Equal((short)10, point.DefectTypeId);
        Assert.Equal(string.Empty, point.DefectCode);

        AoiDefectMetadata classified = dictionary.Classify("EQP1", point, record.AoiDefectCode);
        Assert.Equal(10, classified.TypeId);
        Assert.Equal("Mura", classified.MesBelong);
        Assert.Equal("MuraDark", classified.Code);
    }

    [Fact]
    public async Task EnsureLoadedForMachinesAsync_ReloadUpdatesDefaultSnapshotAndPrunesDisabledMachines()
    {
        string rootA = CreateTempDir("MachineA");
        string rootB = CreateTempDir("MachineB");

        MachineConfig machineA = CreateMachineWithGeneralCfg("A", rootA, picAbnormalCode: "PIC_V1");
        MachineConfig machineB = CreateMachineWithGeneralCfg("B", rootB, picAbnormalCode: "PIC_B");

        var service = new AoiDefectDictionaryService(cameraImageService: new TrackingCameraImageService());

        // 1. Load Machine A v1 -> both GetPicAbnormalCode("A") and default PicAbnormalCode reflect PIC_V1.
        await service.EnsureLoadedForMachinesAsync([machineA]);
        Assert.Equal("PIC_V1", service.GetPicAbnormalCode("A"));
        Assert.Equal("PIC_V1", service.PicAbnormalCode);

        // 2. Update Machine A to PIC_V2 and reload -> default PicAbnormalCode also updates to PIC_V2.
        WriteGeneralCfgFiles(Path.Combine(rootA, "GeneralCfg"), picAbnormalCode: "PIC_V2");
        await service.EnsureLoadedForMachinesAsync([machineA]);
        Assert.Equal("PIC_V2", service.GetPicAbnormalCode("A"));
        Assert.Equal("PIC_V2", service.PicAbnormalCode);

        // 3. Add disagreeing Machine B (PIC_B) -> per-machine lookups stay isolated, unspecified falls back deterministically to default.
        await service.EnsureLoadedForMachinesAsync([machineA, machineB]);
        Assert.Equal("PIC_V2", service.GetPicAbnormalCode("A"));
        Assert.Equal("PIC_B", service.GetPicAbnormalCode("B"));
        Assert.Equal(AoiDefectDictionaryService.Default.PicAbnormalCode, service.PicAbnormalCode);

        // 3b. When Machine A and Machine B agree on identical GeneralCfg content, default PicAbnormalCode adopts that shared value.
        WriteGeneralCfgFiles(Path.Combine(rootA, "GeneralCfg"), picAbnormalCode: "PIC_B");
        await service.EnsureLoadedForMachinesAsync([machineA, machineB]);
        Assert.Equal("PIC_B", service.GetPicAbnormalCode("A"));
        Assert.Equal("PIC_B", service.GetPicAbnormalCode("B"));
        Assert.Equal("PIC_B", service.PicAbnormalCode);

        // Revert Machine A back to PIC_V2 before testing prune.
        WriteGeneralCfgFiles(Path.Combine(rootA, "GeneralCfg"), picAbnormalCode: "PIC_V2");
        await service.EnsureLoadedForMachinesAsync([machineA, machineB]);
        Assert.Equal(AoiDefectDictionaryService.Default.PicAbnormalCode, service.PicAbnormalCode);

        // 4. Disable Machine A and reload -> Machine A is pruned and default PicAbnormalCode matches sole active Machine B.
        MachineConfig machineADisabled = machineA with { Enabled = false };
        await service.EnsureLoadedForMachinesAsync([machineADisabled, machineB]);
        Assert.Equal(AoiDefectDictionaryService.Default.PicAbnormalCode, service.GetPicAbnormalCode("A"));
        Assert.Equal("PIC_B", service.GetPicAbnormalCode("B"));
        Assert.Equal("PIC_B", service.PicAbnormalCode);

        // 5. Disable all machines and reload -> all snapshots pruned back to embedded default.
        await service.EnsureLoadedForMachinesAsync([machineADisabled, machineB with { Enabled = false }]);
        Assert.Equal(AoiDefectDictionaryService.Default.PicAbnormalCode, service.GetPicAbnormalCode("B"));
        Assert.Equal(AoiDefectDictionaryService.Default.PicAbnormalCode, service.PicAbnormalCode);
    }

    [Fact]
    public async Task FindHitDefect_KillerDotInsideLargeMuraBbox_HitsKillerInsteadOfMura()
    {
        await WpfStaTestHelper.RunAsync(() =>
        {
            var panelRect = new Rect(0, 0, 800, 450);

            var muraRow = new AoiDefectRowViewModel(
                rank: 2,
                point: new AoiDefectPoint
                {
                    NormLeft = 0.2f,
                    NormTop = 0.2f,
                    NormWidth = 0.6f,
                    NormHeight = 0.6f,
                    NormX = 0.5f,
                    NormY = 0.5f,
                    DefectCode = "MMCIR"
                },
                metadata: new AoiDefectMetadata
                {
                    Code = "MMCIR",
                    Name = "Mura",
                    MesBelong = "Mura",
                    PriorityRank = 15
                });

            var killerPointOnlyRow = new AoiDefectRowViewModel(
                rank: 1,
                point: new AoiDefectPoint
                {
                    NormX = 0.5f,
                    NormY = 0.5f,
                    NormWidth = 0f,
                    NormHeight = 0f,
                    DefectCode = "MDBRP"
                },
                metadata: new AoiDefectMetadata
                {
                    Code = "MDBRP",
                    Name = "BrightDot",
                    MesBelong = "BrightDot",
                    PriorityRank = 9
                });

            Point center = AoiSpatialMapCanvas.NormalizedToDip(0.5f, 0.5f, panelRect);
            Point clickOffCenter = new(center.X + 3.0, center.Y);

            AoiDefectRowViewModel? hitMuraFirst = AoiSpatialMapCanvas.FindHitDefect(
                clickOffCenter,
                panelRect,
                [muraRow, killerPointOnlyRow],
                zoom: 1.0);
            AoiDefectRowViewModel? hitKillerFirst = AoiSpatialMapCanvas.FindHitDefect(
                clickOffCenter,
                panelRect,
                [killerPointOnlyRow, muraRow],
                zoom: 1.0);

            Assert.Same(killerPointOnlyRow, hitMuraFirst);
            Assert.Same(killerPointOnlyRow, hitKillerFirst);

            // Also verify an off-center killer dot sitting inside the giant Mura bbox beats the Mura bbox.
            var offCenterKiller = new AoiDefectRowViewModel(
                rank: 1,
                point: new AoiDefectPoint
                {
                    NormLeft = 0.3495f,
                    NormTop = 0.3495f,
                    NormWidth = 0.001f,
                    NormHeight = 0.001f,
                    NormX = 0.35f,
                    NormY = 0.35f,
                    DefectCode = "MDDPT"
                },
                metadata: new AoiDefectMetadata
                {
                    Code = "MDDPT",
                    Name = "BlackDot",
                    MesBelong = "BlackDot",
                    PriorityRank = 10
                });

            Point offCenter = AoiSpatialMapCanvas.NormalizedToDip(0.35f, 0.35f, panelRect);
            Point offCenterClick = new(offCenter.X + 3.0, offCenter.Y);

            Assert.Same(offCenterKiller, AoiSpatialMapCanvas.FindHitDefect(
                offCenterClick,
                panelRect,
                [muraRow, offCenterKiller],
                zoom: 1.0));
            Assert.Same(offCenterKiller, AoiSpatialMapCanvas.FindHitDefect(
                offCenterClick,
                panelRect,
                [offCenterKiller, muraRow],
                zoom: 1.0));

            // 3-way nested hierarchy (giant Mura [0.2..0.8] > medium Block [0.4..0.6] > killer at (0.5, 0.5))
            var mediumBlockRow = new AoiDefectRowViewModel(
                rank: 2,
                point: new AoiDefectPoint
                {
                    NormLeft = 0.4f,
                    NormTop = 0.4f,
                    NormWidth = 0.2f,
                    NormHeight = 0.2f,
                    NormX = 0.5f,
                    NormY = 0.5f,
                    DefectCode = "Bubble"
                },
                metadata: new AoiDefectMetadata
                {
                    Code = "Bubble",
                    Name = "Bubble",
                    MesBelong = "Block",
                    PriorityRank = 13
                });

            var muraRank3 = new AoiDefectRowViewModel(
                rank: 3,
                point: muraRow.Point,
                metadata: muraRow.Metadata);

            // Inside mediumBlock (center.X + 20.0 = 420 is inside [320..480]) but outside coreRadius (10 DIP) -> smaller boxArea wins over giant Mura.
            Point mediumInteriorClick = new(center.X + 20.0, center.Y);
            Assert.Same(mediumBlockRow, AoiSpatialMapCanvas.FindHitDefect(
                mediumInteriorClick,
                panelRect,
                [muraRank3, mediumBlockRow, killerPointOnlyRow],
                zoom: 1.0));
            Assert.Same(mediumBlockRow, AoiSpatialMapCanvas.FindHitDefect(
                mediumInteriorClick,
                panelRect,
                [killerPointOnlyRow, mediumBlockRow, muraRank3],
                zoom: 1.0));

            // Also verify zoomed + panned hit-test maintains Tier-0 killer priority inside panelRect.
            var pan = new Point(-200.0, -100.0);
            const double zoom = 2.0;
            Point zoomedCenter = AoiSpatialMapCanvas.TransformPanelToScreen(center, panelRect, zoom, pan);
            Point zoomedClick = new(zoomedCenter.X + 3.0, zoomedCenter.Y);
            Assert.True(panelRect.Contains(zoomedClick));
            Assert.Same(killerPointOnlyRow, AoiSpatialMapCanvas.FindHitDefect(
                zoomedClick,
                panelRect,
                [muraRank3, mediumBlockRow, killerPointOnlyRow],
                zoom,
                pan));
        });
    }

    [Fact]
    public async Task FindHitDefect_SmallClampedBbox_MatchesDrawnCenteredGeometry()
    {
        await WpfStaTestHelper.RunAsync(() =>
        {
            var panelRect = new Rect(0, 0, 800, 450);

            var tinyRow = new AoiDefectRowViewModel(
                rank: 1,
                point: new AoiDefectPoint
                {
                    NormLeft = 0.5f,
                    NormTop = 0.5f,
                    NormWidth = 0.001f,
                    NormHeight = 0.001f,
                    NormX = 0.5005f,
                    NormY = 0.5005f,
                    DefectCode = "MDBRP"
                },
                metadata: new AoiDefectMetadata
                {
                    Code = "MDBRP",
                    Name = "BrightDot",
                    MesBelong = "BrightDot",
                    PriorityRank = 9
                });

            Point center = AoiSpatialMapCanvas.NormalizedToDip(0.5005f, 0.5005f, panelRect);

            // Drawn clamped box is [center.X - 3, center.X + 3] x [center.Y - 3, center.Y + 3].
            Point[] insideDrawnBounds =
            [
                center,
                new Point(center.X - 3.0, center.Y),
                new Point(center.X + 3.0, center.Y),
                new Point(center.X, center.Y - 3.0),
                new Point(center.X, center.Y + 3.0),
                new Point(center.X - 3.0, center.Y - 3.0),
                new Point(center.X + 3.0, center.Y + 3.0)
            ];

            foreach (Point pt in insideDrawnBounds)
            {
                Assert.Same(tinyRow, AoiSpatialMapCanvas.FindHitDefect(pt, panelRect, [tinyRow], zoom: 1.0, minHitRadiusDip: 5.0));
            }

            // Verify symmetry relative to DrawDefectMarker's centered 6x6 bounds with minHitRadiusDip = 5.0:
            // Drawn left edge is center.X - 3.0; clicking 2.5 DIP further left (center.X - 5.5) must hit,
            // while clicking 5.1 DIP past drawn right edge (center.X + 8.1) must miss.
            Assert.Same(tinyRow, AoiSpatialMapCanvas.FindHitDefect(
                new Point(center.X - 5.5, center.Y),
                panelRect,
                [tinyRow],
                zoom: 1.0,
                minHitRadiusDip: 5.0));

            Assert.Null(AoiSpatialMapCanvas.FindHitDefect(
                new Point(center.X + 8.1, center.Y),
                panelRect,
                [tinyRow],
                zoom: 1.0,
                minHitRadiusDip: 5.0));
        });
    }

    [Fact]
    public async Task EnsureLoadedForMachinesAsync_WhenGeneralCfgLoadTimesOutDuringRetryWait_DisposesLoadCtsAfterTaskWithoutObjectDisposed()
    {
        string machineRoot = CreateTempDir("MachineTimeout");
        MachineConfig machine = CreateMachineWithGeneralCfg("M_TIMEOUT", machineRoot, "PIC_TIMEOUT");

        var fakeCamera = new TrackingCameraImageService();
        var service = new AoiDefectDictionaryService(cameraImageService: fakeCamera, hostTimeoutMs: 500)
        {
            LoadTimeoutOverrideForTest = TimeSpan.FromMilliseconds(20)
        };

        using var callbackEntered = new ManualResetEventSlim(false);
        using var allowRetryWaitTouch = new ManualResetEventSlim(false);
        using var callbackExited = new ManualResetEventSlim(false);
        bool observedCancellationRequested = false;
        Exception? capturedException = null;

        service.BeforeGeneralCfgFileLoadForTest = ct =>
        {
            callbackEntered.Set();
            try
            {
                // Hold until TryLoadMachineGeneralCfgAsync has already timed out and exited,
                // then touch ct.WaitHandle as FileIoRetryHelper does during retry wait.
                Assert.True(allowRetryWaitTouch.Wait(TimeSpan.FromSeconds(5)));
                observedCancellationRequested = ct.IsCancellationRequested;
                ct.WaitHandle.WaitOne(10);
            }
            catch (Exception ex)
            {
                capturedException = ex;
            }
            finally
            {
                callbackExited.Set();
            }
        };

        Task loadTask = service.EnsureLoadedForMachinesAsync([machine]);
        Assert.True(callbackEntered.Wait(TimeSpan.FromSeconds(5)));

        // Wait for EnsureLoadedForMachinesAsync to finish via loadTimeout before releasing the background WaitHandle check.
        await loadTask.WaitAsync(TimeSpan.FromSeconds(5));
        allowRetryWaitTouch.Set();

        Assert.True(callbackExited.Wait(TimeSpan.FromSeconds(5)));
        Assert.Null(capturedException);
        Assert.True(observedCancellationRequested);
        Assert.Equal(0, fakeCamera.MarkHostUnreachableCount);
        Assert.Equal(AoiDefectDictionaryService.Default.PicAbnormalCode, service.GetPicAbnormalCode("M_TIMEOUT"));
    }

    private sealed class TrackingCameraImageService : ICameraImageService
    {
        private int _markHostUnreachableCount;
        private int _testHostReachableCalls;

        public int MarkHostUnreachableCount => Volatile.Read(ref _markHostUnreachableCount);
        public int TestHostReachableCalls => Volatile.Read(ref _testHostReachableCalls);

        public Task<bool> TestHostReachableAsync(string? uncPath, int timeoutMs = 1200, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _testHostReachableCalls);
            return Task.FromResult(true);
        }

        public bool IsHostCircuitOpen(string? path) => false;

        public void MarkHostUnreachable(string? path) => Interlocked.Increment(ref _markHostUnreachableCount);

        public Task<string?> FindPanelImageFolderAsync(
            string rootPath,
            string panelName,
            string sideCode,
            DateTime? timestamp,
            bool skipHostCheck = false,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(null);

        public IReadOnlyList<CameraEndpointDescriptor> GetCameraEndpoints(OtpSettings settings) => [];

        public Task<IReadOnlyList<CameraHealthStatus>> CheckCameraEndpointsHealthAsync(
            IReadOnlyList<CameraEndpointDescriptor> endpoints,
            int timeoutMs = 600,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<CameraHealthStatus>>([]);
    }
}
