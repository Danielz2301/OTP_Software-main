using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using OTPSoftware.App.Interfaces;
using OTPSoftware.App.Services;
using OTPSoftware.App.ViewModels;
using OTPSoftware.App.Views.Inspectors;
using OTPSoftware.Core.Display;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;
using OTPSoftware.Core.Services;
using Xunit;

namespace OTPSoftware.Tests;

public sealed class AoiHeatmapAndCanvasP3Tests : IDisposable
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

    private string CreateTempDir(string prefix = "OTP_P3_T12_")
    {
        string dir = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    private T Track<T>(T disposable) where T : IDisposable
    {
        _disposables.Add(disposable);
        return disposable;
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
    public async Task AoiDefectDictionaryService_SameGeneralCfgDirectory_ProbesSmbOnlyOnceAcrossOtpAndUnloadPaths()
    {
        string shareRoot = CreateTempDir("OTP_P3_T12_Dict_");
        string logsDir = Path.Combine(shareRoot, "logs");
        string generalCfgDir = Path.Combine(shareRoot, "GeneralCfg");
        Directory.CreateDirectory(logsDir);

        string otpLog = Path.Combine(logsDir, "OTP_1.log");
        string unloadLog = Path.Combine(logsDir, "UnLoad_1.log");
        File.WriteAllText(otpLog, string.Empty, Encoding.UTF8);
        File.WriteAllText(unloadLog, string.Empty, Encoding.UTF8);

        string uncOtpLog = ToLoopbackUncPath(otpLog);
        string uncUnloadLog = ToLoopbackUncPath(unloadLog);

        var machine1 = new MachineConfig
        {
            Name = "M1",
            Enabled = true,
            LogPath = uncOtpLog,
            UnloadLogPath = uncUnloadLog
        };
        var machine2 = new MachineConfig
        {
            Name = "M2",
            Enabled = true,
            LogPath = uncOtpLog,
            UnloadLogPath = uncUnloadLog
        };

        var fakeCamera = new TrackingCameraImageService();
        var service = new AoiDefectDictionaryService(cameraImageService: fakeCamera, hostTimeoutMs: 500);

        // First call: GeneralCfg does not exist -> must probe SMB host/directory ONLY ONCE across both LogPath/UnloadLogPath and both machines.
        await service.EnsureLoadedForMachinesAsync([machine1, machine2]);
        Assert.Equal(1, fakeCamera.TestHostReachableCalls);

        // No cross-call TTL cache: once GeneralCfg files appear before the next call, reload sees them immediately.
        Directory.CreateDirectory(generalCfgDir);
        File.WriteAllText(
            Path.Combine(generalCfgDir, "defectGradeSetting.json"),
            """
            {
              "PicAbnormal": { "code": "PIC_APPEARED" },
              "AlgAbnormal": { "code": "MFPTN" },
              "Defect": []
            }
            """,
            Encoding.UTF8);

        await service.EnsureLoadedForMachinesAsync([machine1, machine2]);
        Assert.Equal(2, fakeCamera.TestHostReachableCalls);
        Assert.Equal("PIC_APPEARED", service.GetPicAbnormalCode("M1"));
        Assert.Equal("PIC_APPEARED", service.GetPicAbnormalCode("M2"));
    }

    [Fact]
    public void AoiCoordinates_RoiTolerance_ClampsWithinMargin_AndRejectsOutOfRoiInBothParserAndBuilder()
    {
        var dictionary = new AoiDefectDictionaryService();
        var parser = new UnloadLogParserService(dictionary);

        // 1. ExtractDefectsFromTestDataObject:
        //    Point A: normX = -0.015 (-28.8 / 1920), normY = 1.015 (1096.2 / 1080) -> within [-0.02, 1.02], clamped to (0.0, 1.0).
        //    Point B: normX = -0.25 (-480 / 1920), normY = 0.5 -> outside [-0.02, 1.02], rejected.
        //    Point C: normX = 0.5, normY = 1.80 (1944 / 1080) -> outside [-0.02, 1.02], rejected.
        const string testDataLine =
            """[2026-12-03 08:00:00.000] Send UI information:{"panelName":"PANEL_ROI_TD","aoi":{"Result":false,"defectCode":"MDBRP","defectGrade":"A","workStation":"AOI1","TestData":{"Roi":"0,0,1920,1080","TotalDefectInfo":[{"X":-28.8,"Y":1096.2,"W":0,"H":0,"Type":2,"CameraName":"Cam1","PicName":"W255"},{"X":-480,"Y":540,"W":0,"H":0,"Type":2,"CameraName":"Cam1","PicName":"W255"},{"X":960,"Y":1944,"W":0,"H":0,"Type":2,"CameraName":"Cam1","PicName":"W255"}]}}}""";

        Assert.True(parser.TryParseSendUiInformationLine(testDataLine, machine: "EQP1", sourceFile: "UnLoad_1.log", out var tdRecord));
        Assert.NotNull(tdRecord);
        AoiDefectPoint tdPoint = Assert.Single(tdRecord!.AoiDefects);
        Assert.Equal(0.0f, tdPoint.NormX);
        Assert.Equal(1.0f, tdPoint.NormY);

        // 2. ParseMesDefectCoordinates fallback (1920x1080 reference):
        //    (-28.8; 1096.2) -> (-0.015, 1.015) clamped to (0.0, 1.0)
        //    (-480; 540) -> (-0.25, 0.5) rejected
        //    (960; 1944) -> (0.5, 1.80) rejected
        const string mesFallbackLine =
            """[2026-12-03 08:01:00.000] Send UI information:{"panelName":"PANEL_ROI_MES","aoi":{"Result":"NG","defectCode":"MDBRP","defectGrade":"A"},"MES-SetTestResult":{"TESTRESULT":"NG","DEFECTCOORDINATE":"[-28.8;1096.2|-480;540|960;1944]"}}""";

        Assert.True(parser.TryParseSendUiInformationLine(mesFallbackLine, machine: "EQP1", sourceFile: "UnLoad_1.log", out var mesRecord));
        Assert.NotNull(mesRecord);
        AoiDefectPoint mesPoint = Assert.Single(mesRecord!.AoiDefects);
        Assert.True(mesPoint.IsFromMesFallback);
        Assert.Equal(0.0f, mesPoint.NormX);
        Assert.Equal(1.0f, mesPoint.NormY);

        // 3. AoiSpatialHeatmapBuilder.Build:
        //    Rejects (-0.25, 1.80) and (-0.03, 0.0) and (NaN, 0.5), keeps and clamps (-0.015, 1.015) to (0.0, 1.0) -> cell (0, 17).
        var builder = new AoiSpatialHeatmapBuilder(dictionary);
        var rows = new[]
        {
            new DisplayRowViewModel
            {
                PanelName = "PANEL_BUILDER_MARGIN",
                Source = "EQP1",
                AoiWorkStation = "AOI1",
                IsNG = true,
                IsAoiNg = true,
                AoiResult = "NG",
                AoiDefectCode = "MDBRP",
                Timestamp = new DateTime(2026, 12, 3, 8, 2, 0),
                AoiDefects =
                [
                    new AoiDefectPoint { NormX = -0.015f, NormY = 1.015f, DefectCode = "MDBRP", CameraName = "Cam1", PicName = "W255" },
                    new AoiDefectPoint { NormX = -0.25f, NormY = 1.80f, DefectCode = "MDBRP", CameraName = "Cam1", PicName = "W255" },
                    new AoiDefectPoint { NormX = -0.03f, NormY = 0.0f, DefectCode = "MDBRP", CameraName = "Cam1", PicName = "W255" },
                    new AoiDefectPoint { NormX = float.NaN, NormY = 0.5f, DefectCode = "MDBRP", CameraName = "Cam1", PicName = "W255" }
                ]
            }
        };

        AoiSpatialHeatmapResult result = builder.Build(rows);
        Assert.Equal(1, result.TotalPlottedDefects);
        Assert.Equal(1, result.PlottedPanels);
        AoiHeatmapScatterPoint scatter = Assert.Single(result.ScatterPoints);
        Assert.Equal(0.0f, scatter.NormX);
        Assert.Equal(1.0f, scatter.NormY);

        Assert.Equal(0, result.Cells.Single(c => c.Col == 0 && c.Row == 0).DefectCount);
        Assert.Equal(0, result.Cells.Single(c => c.Col == 31 && c.Row == 17).DefectCount);
        Assert.Equal(1, result.Cells.Single(c => c.Col == 0 && c.Row == 17).DefectCount);
    }

    [Fact]
    public void AoiSpatialHeatmapBuilder_DeduplicatePhysicalPanels_DoesNotEraseAoiDefectsWithNewerNonUnloadOtpNg_AndSupportsCustomGrid()
    {
        var builder = new AoiSpatialHeatmapBuilder(new AoiDefectDictionaryService());

        var run1Aoi = new DisplayRowViewModel
        {
            PanelName = "P01",
            Source = "EQP1",
            AoiWorkStation = "AOI1",
            IsNG = true,
            IsAoiNg = true,
            AoiResult = "NG",
            AoiDefectCode = "MDBRP",
            Timestamp = new DateTime(2026, 12, 3, 8, 0, 0),
            AoiDefects =
            [
                new AoiDefectPoint { NormX = 0.01f, NormY = 0.01f, DefectCode = "MDBRP", CameraName = "Cam1", PicName = "W255" },
                new AoiDefectPoint { NormX = 0.04f, NormY = 0.04f, DefectCode = "MDBRP", CameraName = "Cam1", PicName = "W255" }
            ]
        };

        // Newer OTP-NG without UnLoad/AOI data must NOT erase Run 1's 2 AOI defects (in either input order).
        var run2OtpNgWithoutUnload = new DisplayRowViewModel
        {
            PanelName = "P01",
            Source = "EQP1",
            IsNG = true,
            AoiResult = "-",
            AoiDefectCode = "-",
            Timestamp = new DateTime(2026, 12, 3, 8, 5, 0),
            AoiDefects = []
        };
        Assert.True(run1Aoi.HasAoiOrUnloadData);
        Assert.False(run2OtpNgWithoutUnload.HasAoiOrUnloadData);

        AoiSpatialHeatmapResult forward = builder.Build([run1Aoi, run2OtpNgWithoutUnload]);
        Assert.Equal(1, forward.TotalInputPanels);
        Assert.Equal(1, forward.PlottedPanels);
        Assert.Equal(2, forward.TotalPlottedDefects);

        AoiSpatialHeatmapResult reversed = builder.Build([run2OtpNgWithoutUnload, run1Aoi]);
        Assert.Equal(1, reversed.TotalInputPanels);
        Assert.Equal(1, reversed.PlottedPanels);
        Assert.Equal(2, reversed.TotalPlottedDefects);

        // Newer AOI-OK (0 defects, HasAoiOrUnloadData == true) MUST cleanly replace Run 1.
        var run3AoiOk = new DisplayRowViewModel
        {
            PanelName = "P01",
            Source = "EQP1",
            IsNG = false,
            IsAoiNg = false,
            IsAoiOk = true,
            AoiResult = "OK",
            AoiDefectCode = "N/A",
            Timestamp = new DateTime(2026, 12, 3, 8, 10, 0),
            AoiDefects = []
        };
        Assert.True(run3AoiOk.HasAoiOrUnloadData);

        AoiSpatialHeatmapResult afterRun3 = builder.Build([run1Aoi, run2OtpNgWithoutUnload, run3AoiOk]);
        Assert.Equal(1, afterRun3.TotalInputPanels);
        Assert.Equal(0, afterRun3.PlottedPanels);
        Assert.Equal(0, afterRun3.TotalPlottedDefects);

        // Custom grid 16x9: points (0.01, 0.01) and (0.04, 0.04) fall in distinct cells on 32x18 (2 cells)
        // but collapse into the same cell (0,0) on 16x9 (1 cell).
        var defaultGridMatch = builder.FilterPanelsByRegionWithTotal(
            [run1Aoi],
            filter: null,
            region: new NormalizedRect(0.0, 0.0, 1.0, 1.0));
        AoiHeatmapPanelHit defaultHit = Assert.Single(defaultGridMatch.Hits);
        Assert.Equal(2, defaultHit.MatchedCellCount);

        var customGridRegionMatch = builder.FilterPanelsByRegionWithTotal(
            [run1Aoi],
            filter: null,
            region: new NormalizedRect(0.0, 0.0, 1.0, 1.0),
            columns: 16,
            rows: 9);
        AoiHeatmapPanelHit customRegionHit = Assert.Single(customGridRegionMatch.Hits);
        Assert.Equal(1, customRegionHit.MatchedCellCount);

        var customGridTopMatch = builder.GetTopPanelsInFilterWithTotal(
            [run1Aoi],
            filter: null,
            columns: 16,
            rows: 9);
        AoiHeatmapPanelHit customTopHit = Assert.Single(customGridTopMatch.Hits);
        Assert.Equal(1, customTopHit.MatchedCellCount);

        // Non-positive custom grid bounds return Empty safely without throwing.
        Assert.Equal(0, builder.FilterPanelsByRegionWithTotal([run1Aoi], null, new NormalizedRect(0, 0, 1, 1), columns: 0, rows: 9).TotalMatchedPanels);
        Assert.Equal(0, builder.GetTopPanelsInFilterWithTotal([run1Aoi], null, columns: 16, rows: -1).TotalMatchedPanels);
    }

    [Fact]
    public async Task MainViewModel_ShiftHeatmapSync_SkipsOkOnlyBatch_AndPausesDuringMesModal()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            string dir = CreateTempDir("OTP_P3_T12_MVM_");
            string otpPath = Path.Combine(dir, "OTP_1.log");
            string unloadPath = Path.Combine(dir, "UnLoad_1.log");
            string mesPath = Path.Combine(dir, "MES_1.log");
            File.WriteAllText(otpPath, string.Empty, Encoding.UTF8);
            File.WriteAllText(unloadPath, string.Empty, Encoding.UTF8);
            File.WriteAllText(mesPath, string.Empty, Encoding.UTF8);

            string configDir = Path.Combine(dir, "config");
            Directory.CreateDirectory(configDir);
            File.WriteAllText(
                Path.Combine(configDir, "settings.json"),
                JsonSerializer.Serialize(new
                {
                    machines = new[]
                    {
                        new
                        {
                            name = "EQP1",
                            enabled = true,
                            logPath = otpPath,
                            unloadLogPath = unloadPath,
                            mesLogPath = mesPath,
                            images = Array.Empty<object>()
                        }
                    }
                }),
                Encoding.UTF8);

            var dialogSpy = new HeatmapAndMesSpyDialogService();
            var mesSearchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var allowMesSearchFinish = new TaskCompletionSource<IReadOnlyList<MesPanelDetailRecord>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var fakeMesService = new BlockingMesDetailService(mesSearchStarted, allowMesSearchFinish);

            var vm = Track(new MainViewModel(
                appRootDir: dir,
                dialogService: dialogSpy,
                localizationService: new LocalizationService("en"),
                mesDetailService: fakeMesService,
                enableHistoryPersistence: false));
            vm.PersistUserStateOnClose = false;
            vm.UiDispatcherOverride = WpfStaTestHelper.Dispatcher;

            LogTailState otpState = vm.EnsureTailStateForMachine(vm.MachineRows[0])!;
            vm.ToggleRealtime();
            Assert.True(vm.IsRealtimeActive);
            try
            {
                DateTime ts0 = DateTime.Now.AddMinutes(-5);
                var initialNg = new UnitRecord
                {
                    Source = "EQP1",
                    PanelName = "PNL_INIT_NG",
                    Pmnt = "PM1",
                    Errors = ["XYLV"],
                    Timestamp = ts0,
                    UnloadInfo = new UnloadRecordInfo
                    {
                        Machine = "EQP1",
                        PanelName = "PNL_INIT_NG",
                        AoiResult = "NG",
                        AoiDefectCode = "MDBRP",
                        Timestamp = ts0,
                        AoiDefects = [new AoiDefectPoint { NormX = 0.25f, NormY = 0.25f, DefectCode = "MDBRP" }]
                    }
                };

                vm.CompleteRealtimePoll([new MachineTailReadResult(otpState, [initialNg], 0, false)]);
                await vm.ActiveFilterTask;

                vm.OpenShiftHeatmapCommand.Execute(null);
                ShiftHeatmapViewModel heatmapVm = Assert.IsType<ShiftHeatmapViewModel>(vm.ActiveShiftHeatmapViewModelForTest);
                await heatmapVm.ActiveRebuildTask;

                int heatmapRebuilds = 0;
                heatmapVm.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(ShiftHeatmapViewModel.HeatmapResult))
                    {
                        Interlocked.Increment(ref heatmapRebuilds);
                    }
                };

                long versionAfterOpen = vm.HeatmapRelevantMutationVersionForTest;

                // 1. OK-only batch with zero AOI NG/data must NOT increment mutation version, start timer, or rebuild heatmap.
                var okBatch = new[]
                {
                    new UnitRecord { Source = "EQP1", PanelName = "PNL_OK_1", Pmnt = "PM2", Timestamp = ts0.AddSeconds(10) },
                    new UnitRecord { Source = "EQP1", PanelName = "PNL_OK_2", Pmnt = "PM3", Timestamp = ts0.AddSeconds(11) }
                };
                vm.CompleteRealtimePoll([new MachineTailReadResult(otpState, okBatch, 0, false)]);
                await vm.ActiveFilterTask;

                Assert.Equal(versionAfterOpen, vm.HeatmapRelevantMutationVersionForTest);
                Assert.False(vm.IsHeatmapSyncTimerEnabledForTest);
                Assert.Equal(0, Volatile.Read(ref heatmapRebuilds));

                // 2. NG batch increments mutation version and starts throttled sync timer.
                var secondNg = new UnitRecord
                {
                    Source = "EQP1",
                    PanelName = "PNL_SECOND_NG",
                    Pmnt = "PM4",
                    Errors = ["XYLV"],
                    Timestamp = ts0.AddSeconds(20)
                };
                vm.CompleteRealtimePoll([new MachineTailReadResult(otpState, [secondNg], 0, false)]);
                await vm.ActiveFilterTask;

                Assert.True(vm.HeatmapRelevantMutationVersionForTest > versionAfterOpen);
                Assert.True(vm.IsHeatmapSyncTimerEnabledForTest);

                // 3. Open MES detail modal -> while _isOpeningMesDetail == 1, timer tick defers sync instead of rebuilding heatmap.
                var targetRow = new DisplayRowViewModel
                {
                    Source = "EQP1",
                    PanelName = "PNL_MES_WAIT",
                    PMNT = "PM5",
                    Timestamp = ts0.AddSeconds(25)
                };
                Task showMesTask = vm.ShowMesDetailsForItemAsync(targetRow);
                await mesSearchStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(vm.IsOpeningMesDetailForTest);

                vm.InvokeHeatmapSyncTimerTickForTest();
                Assert.True(vm.IsHeatmapSyncDeferredByModalForTest);
                Assert.Equal(0, Volatile.Read(ref heatmapRebuilds));

                // 4. Closing/finishing MES modal clears _isOpeningMesDetail and re-triggers throttled heatmap sync.
                allowMesSearchFinish.SetResult([]);
                await showMesTask.WaitAsync(TimeSpan.FromSeconds(5));

                Assert.False(vm.IsOpeningMesDetailForTest);
                Assert.False(vm.IsHeatmapSyncDeferredByModalForTest);
                Assert.True(vm.IsHeatmapSyncTimerEnabledForTest);

                vm.InvokeHeatmapSyncTimerTickForTest();
                await heatmapVm.ActiveRebuildTask;
                Assert.Equal(1, Volatile.Read(ref heatmapRebuilds));
                Assert.Equal(vm.HeatmapRelevantMutationVersionForTest, vm.LastSyncedHeatmapMutationVersionForTest);

                heatmapVm.Dispose();
            }
            finally
            {
                if (vm.IsRealtimeActive)
                {
                    vm.ToggleRealtime();
                }
            }
        });
    }

    [Fact]
    public async Task AoiSpatialMapCanvas_RelativeTooltip_RejectsMarginMarquee_GuardsWheelDuringPan_AndReversibleUnloaded()
    {
        await WpfStaTestHelper.RunAsync(() =>
        {
            using var host = CreateOffscreenHwndHost(800, 450);

            var regionCommands = new List<NormalizedRect>();
            var canvas = new AoiSpatialMapCanvas
            {
                Width = 800,
                Height = 450,
                InspectionMode = AoiInspectionMode.ShiftHeatmap,
                HeatmapResult = CreateTwoCellHeatmapResult(),
                RegionSelectCommand = new RelayCommand(p =>
                {
                    if (p is NormalizedRect r) regionCommands.Add(r);
                })
            };
            host.RootVisual = canvas;

            PumpDispatcherUntil(DispatcherPriority.Loaded);
            Assert.Equal(1, canvas.RenderCount);

            Rect panelRect = AoiSpatialMapCanvas.ComputePanelViewportRect(new Size(800, 450));
            Assert.False(panelRect.IsEmpty);
            Assert.True(panelRect.Left > 15.0);

            // 1. Relative tooltip: PlacementMode.Relative, PlacementTarget = canvas, tracks cursor across two adjacent cells, closes on leave.
            var cell00Bounds = canvas.HeatmapResult!.Cells.Single(c => c.Col == 0 && c.Row == 0).NormalizedBounds;
            var cell10Bounds = canvas.HeatmapResult.Cells.Single(c => c.Col == 1 && c.Row == 0).NormalizedBounds;
            Point cell00Dip = AoiSpatialMapCanvas.NormalizedToDip(
                (float)((cell00Bounds.Left + cell00Bounds.Right) * 0.5),
                (float)((cell00Bounds.Top + cell00Bounds.Bottom) * 0.5),
                panelRect);
            Point cell10Dip = AoiSpatialMapCanvas.NormalizedToDip(
                (float)((cell10Bounds.Left + cell10Bounds.Right) * 0.5),
                (float)((cell10Bounds.Top + cell10Bounds.Bottom) * 0.5),
                panelRect);

            canvas.ProcessMouseMoveAtForTest(cell00Dip);
            Assert.NotNull(canvas.SharedToolTip);
            Assert.True(canvas.SharedToolTip!.IsOpen);
            Assert.Equal(PlacementMode.Relative, canvas.SharedToolTip.Placement);
            Assert.Same(canvas, canvas.SharedToolTip.PlacementTarget);
            Assert.Null(canvas.ToolTip);
            double firstOffsetX = canvas.SharedToolTip.HorizontalOffset;

            canvas.ProcessMouseMoveAtForTest(cell10Dip);
            Assert.True(canvas.SharedToolTip.IsOpen);
            Assert.True(canvas.SharedToolTip.HorizontalOffset > firstOffsetX);

            // ApplyViewportTarget (ResetViewport / FocusOnDefect) must dismiss tooltip even when ZoomFactor stays at MinZoom.
            canvas.ResetViewport(animate: false);
            Assert.False(canvas.SharedToolTip.IsOpen);

            // 2. Margin marquee guard when VisualZoom == 2.0 (both canvas interaction and NormalizeMarqueeRect).
            canvas.ZoomFactor = 2.0;
            PumpDispatcherUntil(DispatcherPriority.Render);
            Assert.Equal(2.0, canvas.VisualZoomForTest, 3);
            Assert.False(canvas.SharedToolTip.IsOpen); // zoom closes tooltip

            Point marginStart = new(5.0, panelRect.Top + 40.0);
            Point insidePanelEnd = new(panelRect.Left + 120.0, panelRect.Top + 140.0);
            canvas.ProcessMouseLeftButtonDownAtForTest(marginStart, ctrlHeld: true);
            canvas.ProcessMouseMoveAtForTest(insidePanelEnd);
            canvas.ProcessMouseLeftButtonUpAtForTest(insidePanelEnd);
            Assert.Empty(regionCommands);

            Assert.False(AoiSpatialMapCanvas.NormalizeMarqueeRect(
                new Point(2.0, panelRect.Top + 10.0),
                new Point(panelRect.Left - 5.0, panelRect.Top + 80.0),
                panelRect,
                zoom: 2.0,
                pan: new Point(0, 0),
                out _));

            // 3. Wheel during pan drag must be ignored without changing ZoomFactor or PanOffset, and pan closes tooltip.
            canvas.PanOffset = new Point(0.0, 0.0);
            Point panStart = AoiSpatialMapCanvas.TransformPanelToScreen(cell10Dip, panelRect, 2.0, canvas.PanOffset);
            canvas.ProcessMouseMoveAtForTest(panStart);
            Assert.True(canvas.SharedToolTip.IsOpen);
            Point panMove = new(panStart.X - 30.0, panStart.Y - 15.0);
            canvas.ProcessMouseLeftButtonDownAtForTest(panStart, ctrlHeld: false);
            canvas.ProcessMouseMoveAtForTest(panMove);
            Assert.False(canvas.SharedToolTip.IsOpen);
            Point panDuringDrag = canvas.PanOffset;
            Assert.NotEqual(new Point(0.0, 0.0), panDuringDrag);
            double zoomDuringDrag = canvas.ZoomFactor;

            canvas.ProcessMouseWheelAtForTest(panMove, delta: 120);
            Assert.Equal(zoomDuringDrag, canvas.ZoomFactor);
            Assert.Equal(panDuringDrag, canvas.PanOffset);

            canvas.ProcessMouseLeftButtonUpAtForTest(panMove);

            // 4. Reversible Unloaded vs permanent Detach.
            canvas.ProcessMouseMoveAtForTest(cell00Dip); // re-open tooltip before Unloaded
            host.RootVisual = null; // triggers FrameworkElement.Unloaded
            PumpDispatcherUntil(DispatcherPriority.Background);

            Assert.False(canvas.IsDetachedForTest);
            Assert.False(canvas.SharedToolTip.IsOpen);

            // Re-attach -> renders normally again!
            int rendersBeforeReattach = canvas.RenderCount;
            host.RootVisual = canvas;
            PumpDispatcherUntil(DispatcherPriority.Loaded);
            canvas.ZoomFactor = 2.5;
            PumpDispatcherUntil(DispatcherPriority.Render);
            Assert.True(canvas.RenderCount > rendersBeforeReattach);

            // Permanent Detach -> sets _isDetached and blocks future renders.
            canvas.Detach();
            Assert.True(canvas.IsDetachedForTest);
            int rendersAfterDetach = canvas.RenderCount;
            canvas.ZoomFactor = 1.5;
            canvas.FlushPendingRenderForTest();
            Assert.Equal(rendersAfterDetach, canvas.RenderCount);
        });
    }

    [Fact]
    public async Task ResetZoomRequested_OnShiftHeatmapAndMesDetailViewModels_AnimatesZoomedCanvasAndWindowCodeBehindUnsubscribes()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            // 1. ShiftHeatmapViewModel + TwoWay-bound loaded AoiSpatialMapCanvas
            using var host = CreateOffscreenHwndHost(800, 450);
            using var heatmapVm = new ShiftHeatmapViewModel(
                [],
                new AoiDefectDictionaryService(),
                new LocalizationService("en"),
                uiDispatcher: WpfStaTestHelper.Dispatcher);
            var heatmapCanvas = new AoiSpatialMapCanvas
            {
                Width = 800,
                Height = 450,
                InspectionMode = AoiInspectionMode.ShiftHeatmap,
                HeatmapResult = CreateTwoCellHeatmapResult()
            };
            heatmapCanvas.SetBinding(
                AoiSpatialMapCanvas.ZoomFactorProperty,
                new Binding(nameof(ShiftHeatmapViewModel.ZoomFactor))
                {
                    Source = heatmapVm,
                    Mode = BindingMode.TwoWay
                });
            EventHandler onHeatmapReset = (_, _) => heatmapCanvas.ResetViewport(animate: true);
            heatmapVm.ResetZoomRequested += onHeatmapReset;

            host.RootVisual = heatmapCanvas;
            PumpDispatcherUntil(DispatcherPriority.Background);

            heatmapVm.ZoomFactor = 2.5;
            PumpDispatcherUntil(DispatcherPriority.Background);
            Assert.Equal(2.5, heatmapCanvas.VisualZoomForTest, 3);

            heatmapVm.ResetZoomCommand.Execute(null);
            Assert.Equal(ShiftHeatmapViewModel.MinZoom, heatmapVm.ZoomFactor);
            Assert.Equal(AoiSpatialMapCanvas.MinZoom, heatmapCanvas.ZoomFactor);
            Assert.True(heatmapCanvas.HasAnimatedProperties);
            Assert.True(
                heatmapCanvas.VisualZoomForTest > 1.05,
                $"Expected ResetZoomRequested to animate smoothly from 2.5 toward 1.0 instead of snapping synchronously (VisualZoom={heatmapCanvas.VisualZoomForTest}).");

            await WaitForVisualZoomAsync(heatmapCanvas, AoiSpatialMapCanvas.MinZoom);
            Assert.Equal(AoiSpatialMapCanvas.MinZoom, heatmapCanvas.VisualZoomForTest, 2);

            heatmapVm.ResetZoomRequested -= onHeatmapReset;
            heatmapCanvas.Detach();

            // 2. MesDetailViewModel + TwoWay-bound loaded AoiSpatialMapCanvas
            var row = new DisplayRowViewModel { PanelName = "P_RESET", Source = "EQP1" };
            using var mesVm = new MesDetailViewModel(
                row,
                [],
                mesLogPath: string.Empty,
                localizationService: new LocalizationService("en"));
            var mesCanvas = new AoiSpatialMapCanvas
            {
                Width = 800,
                Height = 450,
                InspectionMode = AoiInspectionMode.PanelMap
            };
            mesCanvas.SetBinding(
                AoiSpatialMapCanvas.ZoomFactorProperty,
                new Binding(nameof(MesDetailViewModel.ZoomFactor))
                {
                    Source = mesVm,
                    Mode = BindingMode.TwoWay
                });
            EventHandler onMesReset = (_, _) => mesCanvas.ResetViewport(animate: true);
            mesVm.ResetZoomRequested += onMesReset;

            host.RootVisual = mesCanvas;
            PumpDispatcherUntil(DispatcherPriority.Background);

            mesVm.ImageZoomFactor = 2.5;
            PumpDispatcherUntil(DispatcherPriority.Background);
            Assert.Equal(2.5, mesCanvas.VisualZoomForTest, 3);

            mesVm.ResetImageZoomCommand.Execute(null);
            Assert.Equal(MesDetailViewModel.MinImageZoom, mesVm.ImageZoomFactor);
            Assert.Equal(AoiSpatialMapCanvas.MinZoom, mesCanvas.ZoomFactor);
            Assert.True(mesCanvas.HasAnimatedProperties);
            Assert.True(
                mesCanvas.VisualZoomForTest > 1.05,
                $"Expected MesDetail ResetZoomRequested to animate smoothly from 2.5 toward 1.0 (VisualZoom={mesCanvas.VisualZoomForTest}).");

            await WaitForVisualZoomAsync(mesCanvas, AoiSpatialMapCanvas.MinZoom);
            Assert.Equal(AoiSpatialMapCanvas.MinZoom, mesCanvas.VisualZoomForTest, 2);

            mesVm.ResetZoomRequested -= onMesReset;
            mesCanvas.Detach();

            // 3. Verify ShiftHeatmapWindow & MesDetailWindow subscribe and unsubscribe ResetZoomRequested in Closed.
            string shiftWindowCs = File.ReadAllText(ResolveRepoFile("src", "OTPSoftware.App", "Views", "ShiftHeatmapWindow.xaml.cs"));
            Assert.Contains("viewModel.ResetZoomRequested +=", shiftWindowCs, StringComparison.Ordinal);
            Assert.Contains("_viewModel.ResetZoomRequested -=", shiftWindowCs, StringComparison.Ordinal);

            string mesWindowCs = File.ReadAllText(ResolveRepoFile("src", "OTPSoftware.App", "Views", "MesDetailWindow.xaml.cs"));
            Assert.Contains("viewModel.ResetZoomRequested +=", mesWindowCs, StringComparison.Ordinal);
            Assert.Contains("_viewModel.ResetZoomRequested -=", mesWindowCs, StringComparison.Ordinal);
        });
    }

    private static string ResolveRepoFile(params string[] relativeParts)
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string candidate = Path.Combine([dir.FullName, .. relativeParts]);
            if (File.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException($"Could not locate '{Path.Combine(relativeParts)}'.");
    }

    private static HwndSource CreateOffscreenHwndHost(int width, int height)
    {
        const int WsPopup = unchecked((int)0x80000000);
        var parameters = new HwndSourceParameters("AoiCanvasP3TestHost")
        {
            Width = width,
            Height = height,
            WindowStyle = WsPopup
        };
        return new HwndSource(parameters);
    }

    private static async Task WaitForVisualZoomAsync(AoiSpatialMapCanvas canvas, double targetZoom)
    {
        var sw = Stopwatch.StartNew();
        while (Math.Abs(canvas.VisualZoomForTest - targetZoom) >= 0.002 &&
               sw.Elapsed < TimeSpan.FromMilliseconds(2000))
        {
            await Task.Delay(25);
            PumpDispatcherUntil(DispatcherPriority.Background);
        }
    }

    private static void PumpDispatcherUntil(DispatcherPriority priority)
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(
            priority,
            new DispatcherOperationCallback(_ =>
            {
                frame.Continue = false;
                return null;
            }),
            null);
        Dispatcher.PushFrame(frame);
    }

    private static AoiSpatialHeatmapResult CreateTwoCellHeatmapResult()
    {
        const int cols = 32;
        const int rows = 18;
        var cells = new List<AoiHeatmapCell>(cols * rows);
        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                bool active = r == 0 && (c == 0 || c == 1);
                cells.Add(new AoiHeatmapCell
                {
                    Col = c,
                    Row = r,
                    NormalizedBounds = new NormalizedRect(
                        c / (double)cols,
                        r / (double)rows,
                        (c + 1) / (double)cols,
                        (r + 1) / (double)rows),
                    PanelCount = active ? 2 : 0,
                    DefectCount = active ? 3 : 0,
                    DominantMesBelong = "BrightDot",
                    TopDefectCode = "MDBRP"
                });
            }
        }

        return new AoiSpatialHeatmapResult
        {
            Columns = cols,
            Rows = rows,
            Cells = cells,
            MaxCellPanelCount = 2,
            TotalInputPanels = 2,
            PlottedPanels = 2,
            TotalPlottedDefects = 6
        };
    }

    private sealed class TrackingCameraImageService : ICameraImageService
    {
        private int _testHostReachableCalls;
        public int TestHostReachableCalls => Volatile.Read(ref _testHostReachableCalls);

        public Task<bool> TestHostReachableAsync(string? uncPath, int timeoutMs = 1200, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _testHostReachableCalls);
            return Task.FromResult(true);
        }

        public bool IsHostCircuitOpen(string? path) => false;
        public void MarkHostUnreachable(string? path) { }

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

    private sealed class HeatmapAndMesSpyDialogService : IDialogService
    {
        public string? ShowOpenFileDialog(string title, string filter, string? initialDirectory = null) => null;
        public string? ShowSaveFileDialog(string title, string filter, string defaultExt, string initialFileName, string? initialDirectory = null) => null;
        public void ShowMessage(string message, string title, DialogMessageSeverity severity = DialogMessageSeverity.Information) { }
        public void ShowMesDetailDialog(
            DisplayRowViewModel item,
            IReadOnlyList<MesPanelDetailRecord> details,
            string mesLogPath,
            BackgroundMonitorService? backgroundMonitor = null,
            IReadOnlyList<CameraImageConfig>? cameraConfigs = null) { }

        public void ShowShiftHeatmapWindow(ShiftHeatmapViewModel viewModel) { }
    }

    private sealed class BlockingMesDetailService(
        TaskCompletionSource searchStarted,
        TaskCompletionSource<IReadOnlyList<MesPanelDetailRecord>> allowFinish) : IMesDetailService
    {
        public MesParameterEvaluation EvaluateParameter(string? paramName, string? paramValue, bool groupIsNg = false) =>
            new(string.Empty, string.Empty, MesEvaluationStatus.Neutral);

        public IReadOnlyList<MesParameterRow> ConvertFromOtpDefectDetail(string? otpDefectCode, string? otpDefectValue) => [];

        public IReadOnlyList<MesPanelDetailRecord> FindMesPanelDetails(
            string mesLogPath,
            string panelName,
            int maxRotatedFiles = 5,
            long chunkBytes = 4 * 1024 * 1024,
            CancellationToken cancellationToken = default) => [];

        public IReadOnlyList<MesPanelDetailRecord> ExtractRecentPanelRecords(
            string mesLogPath,
            int maxBytes = 8 * 1024 * 1024) => [];

        public Task<IReadOnlyList<MesPanelDetailRecord>> FindMesPanelDetailsAsync(
            string mesLogPath,
            string panelName,
            string? machine = null,
            int maxRotatedFiles = 5,
            long chunkBytes = 4 * 1024 * 1024,
            CancellationToken cancellationToken = default)
        {
            searchStarted.TrySetResult();
            return allowFinish.Task;
        }
    }

    [Fact]
    public void AoiSpatialHeatmapBuilder_SingleDefectFilterPanels_AvoidsPerPanelDictionaryAndUnusedHitAllocations()
    {
        var dict = new AoiDefectDictionaryService();
        var builder = new AoiSpatialHeatmapBuilder(dict);
        var baseTs = new DateTime(2026, 12, 1, 10, 0, 0);

        var panels = new List<AoiHeatmapPanelSnapshot>(2000);
        for (int i = 0; i < 2000; i++)
        {
            var pt = new AoiDefectPoint
            {
                NormX = (i % 32 + 0.5f) / 32f,
                NormY = ((i / 32) % 18 + 0.5f) / 18f,
                DefectCode = "MDBRP",
                CameraName = "Cam1",
                PicName = "B0"
            };
            panels.Add(new AoiHeatmapPanelSnapshot(
                new DisplayRowViewModel { PanelName = $"P_{i:D4}", Source = "M1" },
                Source: "M1",
                PanelName: $"P_{i:D4}",
                Timestamp: baseTs.AddSeconds(i),
                AoiWorkStation: "AOI-1",
                AoiDefectCode: "MDBRP",
                AoiAbnormalKind: AoiAbnormalKind.None,
                HasAoiOrUnloadData: true,
                AoiDefects: [pt]));
        }

        // Warm up JIT once before measuring allocations.
        _ = builder.GetTopPanelsInFilterWithTotal(panels, new AoiHeatmapFilterSpec(), maxCount: 200);

        long beforeBytes = GC.GetAllocatedBytesForCurrentThread();
        var res = builder.GetTopPanelsInFilterWithTotal(panels, new AoiHeatmapFilterSpec(), maxCount: 200);
        long allocatedBytes = GC.GetAllocatedBytesForCurrentThread() - beforeBytes;

        Assert.Equal(200, res.Hits.Count);
        Assert.Equal(2000, res.TotalMatchedPanels);
        // Before fix: 4,000 Dictionaries + 2,000 AoiHeatmapPanelHit objects allocate > 1.3 MB.
        // After fix: inline single-key tracking + top-200 hit materialization allocate < 550 KB.
        Assert.True(allocatedBytes < 550_000, $"Expected < 550,000 allocated bytes, actual: {allocatedBytes:N0}");
    }
}
