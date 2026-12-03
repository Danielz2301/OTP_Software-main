using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using OTPSoftware.App.Interfaces;
using OTPSoftware.App.Services;
using OTPSoftware.App.ViewModels;
using OTPSoftware.Core.Display;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;
using OTPSoftware.Core.Services;
using Xunit;

namespace OTPSoftware.Tests;

public sealed class MesDetailUxAndCancelP3Tests : IDisposable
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

    private string CreateTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "OTP_P3_T9_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    private T Track<T>(T disposable) where T : IDisposable
    {
        _disposables.Add(disposable);
        return disposable;
    }

    private static AoiDefectPoint CreatePoint(
        float normX,
        float normY,
        string defectCode = "MDBRP",
        string defectGrade = "C",
        float sizeRealMm = 0.9f) =>
        new()
        {
            NormX = normX,
            NormY = normY,
            PanelX = (ushort)Math.Round(normX * NormalizedRect.PanelReferenceWidth),
            PanelY = (ushort)Math.Round(normY * NormalizedRect.PanelReferenceHeight),
            DefectCode = defectCode,
            DefectGrade = defectGrade,
            CameraName = "Cam1",
            PicName = "B0",
            SizeRealMm = sizeRealMm,
            AreaRealMm2 = sizeRealMm * sizeRealMm
        };

    private static DisplayRowViewModel CreateDisplayRow(
        string panelName,
        IReadOnlyList<string> otpErrors,
        string aoiResult,
        string aoiDefectCode,
        string aoiDefectGrade,
        IReadOnlyList<AoiDefectPoint> aoiDefects,
        string source = "MMAPI110",
        string? cameraLogPath = null)
    {
        var timestamp = new DateTime(2026, 12, 3, 10, 0, 0);
        var unload = new UnloadRecordInfo
        {
            Machine = source,
            PanelName = panelName,
            Timestamp = timestamp.AddSeconds(10),
            AoiResult = aoiResult,
            AoiDefectCode = aoiDefectCode,
            AoiDefectGrade = aoiDefectGrade,
            AoiWorkStation = "AOI1",
            AoiTaktTime = 2.6,
            OtpTotalTimeMs = 780,
            AoiDefects = aoiDefects,
            CameraLogPath = cameraLogPath ?? string.Empty
        };

        var unit = new UnitRecord
        {
            Index = 1,
            Source = source,
            Pmnt = "PMNT-1A",
            PassCount = 1,
            TotalRuns = 1,
            PanelName = panelName,
            BluName = "BLU-1",
            Errors = otpErrors,
            Timestamp = timestamp,
            MesResult = "Successful",
            UnloadInfo = unload
        };

        return GuiDisplayState.NewDisplayItem(1, unit);
    }

    private static MesPanelDetailRecord CreateMesRecord(
        string panelName,
        string logTime,
        string testResult,
        string valueText,
        string evalStatus,
        AoiDefectPoint? defectPoint = null,
        string source = "MMAPI110") =>
        new()
        {
            Machine = source,
            PanelName = panelName,
            LogTime = logTime,
            TestResult = testResult,
            MesResult = "Successful",
            OtpDefectCode = evalStatus == "NG" ? "[OTP-XYLV-NG]" : "[OTP-XYLV-OK]",
            Parameters =
            [
                new MesParameterRow(
                    1,
                    "XYLV",
                    "White_Lv",
                    valueText,
                    ">= 300.000",
                    evalStatus,
                    evalStatus == "NG" ? MesEvaluationStatus.Ng : MesEvaluationStatus.Ok)
            ],
            WorkStation = "AOI1",
            AoiResult = defectPoint.HasValue ? "NG" : "OK",
            AoiDefectCode = defectPoint?.DefectCode ?? string.Empty,
            AoiDefectGrade = defectPoint?.DefectGrade ?? string.Empty,
            AoiTaktTime = 2.4,
            OtpTotalTimeMs = 750,
            AoiDefects = defectPoint is { } pt ? [pt] : [],
            HasUnloadAoiData = true
        };

    private static Task WaitForMesLoadCompleteAsync(MesDetailViewModel vm)
    {
        if (!vm.IsMesLoading)
            return Task.CompletedTask;

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Handler(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(MesDetailViewModel.IsMesLoading) && !vm.IsMesLoading)
            {
                tcs.TrySetResult();
            }
        }

        vm.PropertyChanged += Handler;
        if (!vm.IsMesLoading)
        {
            vm.PropertyChanged -= Handler;
            tcs.TrySetResult();
        }

        return tcs.Task.ContinueWith(
            _ => vm.PropertyChanged -= Handler,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    [Fact]
    public async Task MesDetailViewModel_AsyncFallbackErrorAndUnreachableAndNoData_SurfacesLocalizedBanner_AndRetryRecovers()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            var loc = new LocalizationService("en");
            var defectPoint = CreatePoint(0.42f, 0.58f);
            DisplayRowViewModel item = CreateDisplayRow(
                panelName: "PANEL_T9_RETRY",
                otpErrors: [],
                aoiResult: "NG",
                aoiDefectCode: "MDBRP",
                aoiDefectGrade: "C",
                aoiDefects: [defectPoint]);

            MesPanelDetailRecord run0 = CreateMesRecord("PANEL_T9_RETRY", "2026-12-03 10:00:00", "NG", "280", "NG");
            MesPanelDetailRecord run1 = CreateMesRecord("PANEL_T9_RETRY", "2026-12-03 10:05:00", "OK", "345", "OK", defectPoint);

            int attempt = 0;
            var gate = new TaskCompletionSource<MesDetailLoadPayload?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var vm = Track(new MesDetailViewModel(
                item,
                [],
                mesLogPath: @"\\10.0.0.5\Logs\MES_1.log",
                localizationService: loc,
                defectDictionary: new AoiDefectDictionaryService(),
                mesFallbackLoaderAsync: async (row, ct) =>
                {
                    int current = Interlocked.Increment(ref attempt);
                    if (current == 1)
                    {
                        await Task.Yield();
                        return new MesDetailLoadPayload(
                            row,
                            [],
                            @"\\10.0.0.5\Logs\MES_1.log",
                            FoundFile: false,
                            Unreachable: true);
                    }

                    if (current == 2)
                    {
                        return new MesDetailLoadPayload(row, [run0, run1], @"C:\Logs\MES_1.log");
                    }

                    if (current == 3)
                    {
                        return await gate.Task.WaitAsync(ct);
                    }

                    throw new IOException("Simulated network read fault");
                }));

            // Pin spatial defect selection before fallback finishes.
            AoiDefectRowViewModel pinnedDefect = Assert.Single(vm.DefectRows);
            vm.SelectedDefectRow = pinnedDefect;

            await WaitForMesLoadCompleteAsync(vm).WaitAsync(TimeSpan.FromSeconds(5));

            // 1. Unreachable payload -> Error banner, localized dynamically on EN -> VI switch.
            Assert.False(vm.IsMesLoading);
            Assert.True(vm.HasMesLoadStatus);
            Assert.Equal(DialogMessageSeverity.Error, vm.MesLoadStatusSeverity);
            Assert.False(string.IsNullOrWhiteSpace(vm.MesLoadStatusMessage));
            string enBanner = vm.MesLoadStatusMessage;

            Assert.True(loc.SetLanguage("vi"));
            Assert.True(vm.HasMesLoadStatus);
            Assert.Equal(loc.Format("MesDetail_MesUnreachableFormat", @"\\10.0.0.5\Logs\MES_1.log"), vm.MesLoadStatusMessage);
            Assert.NotEqual(enBanner, vm.MesLoadStatusMessage);

            Assert.True(loc.SetLanguage("en"));

            // 2. Retry succeeds with 2 runs -> banner clears, parameters load, SelectedDefectRow preserved.
            var retryCmd = Assert.IsType<AsyncRelayCommand>(vm.RetryMesLoadCommand);
            Assert.True(retryCmd.CanExecute(null));
            await retryCmd.ExecuteAsync();

            Assert.False(vm.HasMesLoadStatus);
            Assert.True(string.IsNullOrEmpty(vm.MesLoadStatusMessage));
            Assert.True(vm.Parameters.Count > 0);
            Assert.True(vm.IsMultiRun);
            Assert.Equal(1, vm.SelectedRunIndex);
            Assert.NotNull(vm.SelectedDefectRow);
            Assert.Equal(defectPoint, vm.SelectedDefectRow!.Point);

            // 3. While in-flight, Retry button must disable, then recover on ErrorMessage / NotConfigured / NoData / Exception.
            Task inFlightRetry = retryCmd.ExecuteAsync();
            Assert.True(vm.IsMesLoading);
            Assert.False(retryCmd.CanExecute(null));
            gate.SetResult(new MesDetailLoadPayload(
                item,
                [],
                string.Empty,
                FoundFile: false,
                NotConfigured: true));
            await inFlightRetry.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.False(vm.IsMesLoading);
            Assert.True(vm.HasMesLoadStatus);
            Assert.Equal(DialogMessageSeverity.Warning, vm.MesLoadStatusSeverity);
            Assert.Equal(loc.Format("MesDetail_MesNotConfiguredFormat", item.Source), vm.MesLoadStatusMessage);
            Assert.True(retryCmd.CanExecute(null));

            // ErrorMessage: "SMB timeout"
            var errorVm = Track(new MesDetailViewModel(
                item,
                [],
                mesLogPath: @"C:\Logs\MES_1.log",
                localizationService: loc,
                defectDictionary: new AoiDefectDictionaryService(),
                mesFallbackLoaderAsync: (row, ct) => Task.FromResult<MesDetailLoadPayload?>(
                    new MesDetailLoadPayload(
                        row,
                        [],
                        @"C:\Logs\MES_1.log",
                        FoundFile: false,
                        ErrorMessage: "SMB timeout"))));
            await WaitForMesLoadCompleteAsync(errorVm).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(errorVm.HasMesLoadStatus);
            Assert.Equal(DialogMessageSeverity.Error, errorVm.MesLoadStatusSeverity);
            Assert.Contains("SMB timeout", errorVm.MesLoadStatusMessage, StringComparison.Ordinal);

            // FoundFile: true, Details: [] -> Warning + Retry allowed
            var noDataVm = Track(new MesDetailViewModel(
                item,
                [],
                mesLogPath: @"C:\Logs\MES_1.log",
                localizationService: loc,
                defectDictionary: new AoiDefectDictionaryService(),
                mesFallbackLoaderAsync: (row, ct) => Task.FromResult<MesDetailLoadPayload?>(
                    new MesDetailLoadPayload(
                        row,
                        [],
                        @"C:\Logs\MES_1.log",
                        FoundFile: true))));
            await WaitForMesLoadCompleteAsync(noDataVm).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(noDataVm.HasMesLoadStatus);
            Assert.Equal(DialogMessageSeverity.Warning, noDataVm.MesLoadStatusSeverity);
            Assert.Equal(loc.Format("MesDetail_MesNoDataFormat", item.PanelName), noDataVm.MesLoadStatusMessage);
            Assert.True(noDataVm.RetryMesLoadCommand.CanExecute(null));

            // Loader throws exception -> Error banner + Retry remains available
            var throwVm = Track(new MesDetailViewModel(
                item,
                [],
                mesLogPath: @"C:\Logs\MES_1.log",
                localizationService: loc,
                defectDictionary: new AoiDefectDictionaryService(),
                mesFallbackLoaderAsync: (_, _) => Task.FromException<MesDetailLoadPayload?>(
                    new IOException("Simulated network read fault"))));
            await WaitForMesLoadCompleteAsync(throwVm).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(throwVm.IsMesLoading);
            Assert.True(throwVm.HasMesLoadStatus);
            Assert.Equal(DialogMessageSeverity.Error, throwVm.MesLoadStatusSeverity);
            Assert.Contains("Simulated network read fault", throwVm.MesLoadStatusMessage, StringComparison.Ordinal);
            Assert.True(throwVm.RetryMesLoadCommand.CanExecute(null));
        });
    }

    [Fact]
    public async Task MesDetailViewModel_OpenImageFolder_ReportsStatusInWindow_BlocksReentry_AndCancelsOnDispose()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            DisplayRowViewModel item = CreateDisplayRow(
                panelName: "PANEL_T9_IMG",
                otpErrors: [],
                aoiResult: "OK",
                aoiDefectCode: string.Empty,
                aoiDefectGrade: string.Empty,
                aoiDefects: []);

            var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
            int calls = 0;

            var vm = Track(new MesDetailViewModel(
                item,
                [CreateMesRecord("PANEL_T9_IMG", "2026-12-03 10:00:00", "OK", "340", "OK")],
                mesLogPath: @"C:\Logs\MES_1.log",
                localizationService: new LocalizationService("en"),
                defectDictionary: new AoiDefectDictionaryService(),
                openImageFolderWithFeedbackAsync: async (row, reportStatus, ct) =>
                {
                    Interlocked.Increment(ref calls);
                    reportStatus?.Invoke("Searching...", DialogMessageSeverity.Information);
                    started.TrySetResult(ct);
                    await Task.Delay(TimeSpan.FromSeconds(30), ct);
                }));

            Assert.True(vm.CanOpenImageFolder);
            Assert.False(vm.IsOpeningImageFolder);
            Assert.False(vm.HasImageFolderStatus);

            var openCmd = Assert.IsType<AsyncRelayCommand>(vm.OpenImageFolderCommand);
            Task firstRun = openCmd.ExecuteAsync();
            CancellationToken passedCt = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(vm.IsOpeningImageFolder);
            Assert.False(vm.CanOpenImageFolder);
            Assert.False(openCmd.CanExecute(null));
            Assert.True(vm.HasImageFolderStatus);
            Assert.Equal("Searching...", vm.ImageFolderStatusMessage);
            Assert.Equal(DialogMessageSeverity.Information, vm.ImageFolderStatusSeverity);

            // Re-entry while in flight must be blocked.
            await openCmd.ExecuteAsync();
            Assert.Equal(1, calls);

            // Dispose cancels CancellationToken immediately and is idempotent.
            vm.Dispose();
            Assert.True(passedCt.IsCancellationRequested);
            await firstRun.WaitAsync(TimeSpan.FromSeconds(5));

            Exception? secondDisposeEx = Record.Exception(() => vm.Dispose());
            Assert.Null(secondDisposeEx);
        });
    }

    [Fact]
    public async Task MainViewModel_OpenPanelImagesForRowAsync_CancelledCallerToken_DoesNotLaunchExplorerOrOverwriteMainStatus()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            string dir = CreateTempDir();
            string camRoot = Path.Combine(dir, "CamRoot");
            string panelFolder = Path.Combine(camRoot, "PANEL_T9_CANCEL");
            Directory.CreateDirectory(panelFolder);

            string configDir = Path.Combine(dir, "config");
            Directory.CreateDirectory(configDir);
            var settingsPayload = new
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
                            new { root = camRoot, code = "L" }
                        }
                    }
                }
            };
            File.WriteAllText(
                Path.Combine(configDir, "settings.json"),
                JsonSerializer.Serialize(settingsPayload),
                Encoding.UTF8);

            var searchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var allowSearchFinish = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var stubCameraService = new BlockingCameraImageService(searchStarted, allowSearchFinish);

            var mainVm = Track(new MainViewModel(
                appRootDir: dir,
                cameraImageService: stubCameraService,
                dialogService: new StubDialogService(),
                localizationService: new LocalizationService("en"),
                enableHistoryPersistence: false));
            mainVm.PersistUserStateOnClose = false;
            mainVm.UiDispatcherOverride = WpfStaTestHelper.Dispatcher;

            var explorerLaunches = new ConcurrentQueue<string>();
            mainVm.LaunchExplorerFolderOverride = path => explorerLaunches.Enqueue(path);

            DisplayRowViewModel row = CreateDisplayRow(
                panelName: "PANEL_T9_CANCEL",
                otpErrors: [],
                aoiResult: "OK",
                aoiDefectCode: string.Empty,
                aoiDefectGrade: string.Empty,
                aoiDefects: [],
                source: "M1");

            using var cts = new CancellationTokenSource();
            var reportedStatuses = new List<(string Message, DialogMessageSeverity Severity)>();

            Task openTask = mainVm.OpenPanelImagesForRowAsync(
                row,
                CameraTargetSide.Both,
                (msg, sev) => reportedStatuses.Add((msg, sev)),
                cts.Token);

            await searchStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Set sentinel status on MainViewModel, then cancel caller token BEFORE search returns a real folder.
            mainVm.SetStatus("KEEP_MAIN_STATUS", "#38BDF8");
            cts.Cancel();
            allowSearchFinish.TrySetResult(panelFolder);

            await openTask.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Empty(explorerLaunches);
            Assert.Equal("KEEP_MAIN_STATUS", mainVm.StatusIndicatorText);
            Assert.Equal("#38BDF8", mainVm.StatusIndicatorColor);
            Assert.DoesNotContain(reportedStatuses, s => s.Severity == DialogMessageSeverity.Error);

            // Also verify pre-cancelled caller token exits immediately without touching MainViewModel status or Explorer.
            mainVm.SetStatus("PRE_CANCEL_STATUS", "#10B981");
            await mainVm.OpenPanelImagesForRowAsync(
                row,
                CameraTargetSide.Both,
                (_, _) => { },
                new CancellationToken(canceled: true));

            Assert.Empty(explorerLaunches);
            Assert.Equal("PRE_CANCEL_STATUS", mainVm.StatusIndicatorText);
            Assert.Equal("#10B981", mainVm.StatusIndicatorColor);

            // Also verify ShowMesDetailsForItemAsync fast path with HasAoiOrUnloadData and 0 cached details sets looking-up status (not "0 runs") and forwards openImageFolderWithFeedbackAsync.
            var spyDialog = new StubDialogService();
            var fastPathVm = Track(new MainViewModel(
                appRootDir: dir,
                dialogService: spyDialog,
                localizationService: new LocalizationService("en"),
                enableHistoryPersistence: false));
            fastPathVm.PersistUserStateOnClose = false;
            fastPathVm.UiDispatcherOverride = WpfStaTestHelper.Dispatcher;

            DisplayRowViewModel fastRow = CreateDisplayRow(
                panelName: "PANEL_FAST_PATH",
                otpErrors: [],
                aoiResult: "OK",
                aoiDefectCode: string.Empty,
                aoiDefectGrade: string.Empty,
                aoiDefects: [],
                source: "M1");

            await fastPathVm.ShowMesDetailsForItemAsync(fastRow);
            Assert.Equal(1, spyDialog.ShowMesDetail10ArgCalls);
            Assert.DoesNotContain("0 runs", fastPathVm.StatusIndicatorText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Looking up MES", fastPathVm.StatusIndicatorText, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task MesDetailViewModel_LanguageSwitch_PreservesSelectedRunIndex_AndDoesNotResetSpatialSelection()
    {
        await WpfStaTestHelper.RunAsync(() =>
        {
            var loc = new LocalizationService("en");
            var pointA = CreatePoint(0.25f, 0.30f, "MDBRP", "A");
            var pointB = CreatePoint(0.70f, 0.80f, "MDBRS", "B");

            DisplayRowViewModel item = CreateDisplayRow(
                panelName: "PANEL_T9_LANG",
                otpErrors: [],
                aoiResult: "NG",
                aoiDefectCode: "MDBRP",
                aoiDefectGrade: "A",
                aoiDefects: [pointA, pointB]);

            MesPanelDetailRecord run0 = CreateMesRecord("PANEL_T9_LANG", "2026-12-03 09:00:00", "NG", "275", "NG", pointA);
            MesPanelDetailRecord run1 = CreateMesRecord("PANEL_T9_LANG", "2026-12-03 09:05:00", "OK", "345", "OK", pointB);

            var vm = Track(new MesDetailViewModel(
                item,
                [run0, run1],
                mesLogPath: @"C:\Logs\MES_1.log",
                localizationService: loc,
                defectDictionary: new AoiDefectDictionaryService()));

            Assert.True(vm.IsMultiRun);
            Assert.Equal(2, vm.RunItems.Count);
            Assert.Equal(1, vm.SelectedRunIndex);

            AoiDefectRowViewModel pinnedRow = Assert.Single(vm.DefectRows);
            vm.SelectedDefectRow = pinnedRow;

            var observedDefectChanges = new List<AoiDefectRowViewModel?>();
            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(MesDetailViewModel.SelectedDefectRow))
                {
                    observedDefectChanges.Add(vm.SelectedDefectRow);
                }
            };

            Assert.True(loc.SetLanguage("vi"));

            Assert.Equal(2, vm.RunItems.Count);
            Assert.Equal(1, vm.SelectedRunIndex);
            Assert.Same(pinnedRow, vm.SelectedDefectRow);
            Assert.DoesNotContain(observedDefectChanges, d => d is null);
            Assert.StartsWith("Lần 1:", vm.RunItems[0], StringComparison.Ordinal);
            Assert.StartsWith("Lần 2:", vm.RunItems[1], StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task MesDetailViewModel_ClipboardLockFailure_SetsCopyErrorSeverity()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            var loc = new LocalizationService("en");
            DisplayRowViewModel item = CreateDisplayRow(
                panelName: "PANEL_T9_CLIP",
                otpErrors: [],
                aoiResult: "OK",
                aoiDefectCode: string.Empty,
                aoiDefectGrade: string.Empty,
                aoiDefects: []);

            bool nextCopySucceeds = false;
            bool throwOnCopy = false;

            var vm = Track(new MesDetailViewModel(
                item,
                [CreateMesRecord("PANEL_T9_CLIP", "2026-12-03 10:00:00", "OK", "350", "OK")],
                mesLogPath: @"C:\Logs\MES_1.log",
                localizationService: loc,
                defectDictionary: new AoiDefectDictionaryService(),
                clipboardWriterAsync: _ =>
                {
                    if (throwOnCopy)
                    {
                        throw new COMException("CLIPBRD_E_CANT_OPEN");
                    }

                    return Task.FromResult(nextCopySucceeds);
                }));

            var copyTableCmd = Assert.IsType<AsyncRelayCommand>(vm.CopyCommand);
            var copyPanelCmd = Assert.IsType<AsyncRelayCommand>(vm.CopyPanelCommand);

            // 1. Copy table fails (false) -> IsCopyStatusError == true, localized error shown.
            await copyTableCmd.ExecuteAsync();
            Assert.True(vm.HasCopyStatusMessage);
            Assert.True(vm.IsCopyStatusError);
            Assert.Equal(loc.Get("MesDetail_ClipboardLockedError"), vm.CopyStatusMessage);

            // 2. Copy table succeeds -> IsCopyStatusError resets to false.
            nextCopySucceeds = true;
            await copyTableCmd.ExecuteAsync();
            Assert.True(vm.HasCopyStatusMessage);
            Assert.False(vm.IsCopyStatusError);
            Assert.Equal(loc.Get("MesDetail_CopiedOneRow"), vm.CopyStatusMessage);

            // 3. Copy panel fails (false) -> IsCopyStatusError == true, localized error shown.
            nextCopySucceeds = false;
            await copyPanelCmd.ExecuteAsync();
            Assert.True(vm.HasCopyStatusMessage);
            Assert.True(vm.IsCopyStatusError);
            Assert.Equal(loc.Get("MesDetail_ClipboardLockedError"), vm.CopyStatusMessage);

            // 4. Copy throws COMException -> IsCopyStatusError == true, formatted error shown.
            throwOnCopy = true;
            await copyTableCmd.ExecuteAsync();
            Assert.True(vm.HasCopyStatusMessage);
            Assert.True(vm.IsCopyStatusError);
            Assert.Contains("CLIPBRD_E_CANT_OPEN", vm.CopyStatusMessage, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void MesDetailWindow_XamlAndCodeBehind_HasAlertBanner_FooterLeftStatus_AndUnsubscribesClosed()
    {
        string xamlPath = ResolveRepoFile("src", "OTPSoftware.App", "Views", "MesDetailWindow.xaml");
        string csPath = ResolveRepoFile("src", "OTPSoftware.App", "Views", "MesDetailWindow.xaml.cs");

        XDocument xamlDoc = XDocument.Load(xamlPath);
        XNamespace presNs = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

        // 1. Alert banner on Row 1 above Parameter DataGrid on Row 2, bound to HasMesLoadStatus & RetryMesLoadCommand.
        XElement bannerBorder = xamlDoc.Descendants(presNs + "Border")
            .First(b => b.Attribute("Visibility")?.Value.Contains("HasMesLoadStatus", StringComparison.Ordinal) == true);
        Assert.Equal("1", bannerBorder.Attribute("Grid.Row")?.Value);

        XElement? retryBtn = bannerBorder.Descendants(presNs + "Button")
            .FirstOrDefault(btn => btn.Attribute("Command")?.Value.Contains("RetryMesLoadCommand", StringComparison.Ordinal) == true);
        Assert.NotNull(retryBtn);

        XElement paramGrid = xamlDoc.Descendants(presNs + "DataGrid")
            .First(dg => dg.Attribute("ItemsSource")?.Value.Contains("Parameters", StringComparison.Ordinal) == true);
        Assert.Equal("2", paramGrid.Attribute("Grid.Row")?.Value);

        // 2. Footer Grid.Column="0" status pill bound to HasImageFolderStatus & ImageFolderStatusMessage.
        XElement imgStatusBorder = xamlDoc.Descendants(presNs + "Border")
            .First(b => b.Attribute("Visibility")?.Value.Contains("HasImageFolderStatus", StringComparison.Ordinal) == true);
        Assert.Equal("0", imgStatusBorder.Attribute("Grid.Column")?.Value);
        Assert.Contains(
            imgStatusBorder.Descendants(presNs + "TextBlock"),
            tb => tb.Attribute("Text")?.Value.Contains("ImageFolderStatusMessage", StringComparison.Ordinal) == true);
        Assert.Contains(
            imgStatusBorder.Descendants(presNs + "DataTrigger"),
            dt => dt.Attribute("Binding")?.Value.Contains("ImageFolderStatusSeverity", StringComparison.Ordinal) == true);

        // 3. CopyStatusMessage pill has DataTrigger on IsCopyStatusError using Fail* brushes.
        XElement copyStatusBorder = xamlDoc.Descendants(presNs + "Border")
            .First(b => b.Attribute("Visibility")?.Value.Contains("HasCopyStatusMessage", StringComparison.Ordinal) == true);
        XElement copyErrTrigger = copyStatusBorder.Descendants(presNs + "DataTrigger")
            .First(dt => dt.Attribute("Binding")?.Value.Contains("IsCopyStatusError", StringComparison.Ordinal) == true &&
                         string.Equals(dt.Attribute("Value")?.Value, "True", StringComparison.Ordinal));
        Assert.Contains(
            copyErrTrigger.Elements(presNs + "Setter"),
            s => s.Attribute("Property")?.Value == "Background" &&
                 s.Attribute("Value")?.Value.Contains("FailTintBrush", StringComparison.Ordinal) == true);

        // 4. Code-behind unsubscribes Closed -= OnWindowClosed in OnWindowClosed.
        string codeBehind = File.ReadAllText(csPath);
        Assert.Contains("Closed -= OnWindowClosed;", codeBehind, StringComparison.Ordinal);
    }

    private static string ResolveRepoFile(params string[] relativeParts)
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string candidate = Path.Combine([dir.FullName, .. relativeParts]);
            if (File.Exists(candidate))
            {
                return candidate;
            }
            dir = dir.Parent;
        }

        throw new FileNotFoundException($"Could not locate '{Path.Combine(relativeParts)}'.");
    }

    private sealed class BlockingCameraImageService(
        TaskCompletionSource searchStarted,
        TaskCompletionSource<string?> allowSearchFinish) : ICameraImageService
    {
        public Task<bool> TestHostReachableAsync(
            string? uncPath,
            int timeoutMs = 1200,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public Task<string?> FindPanelImageFolderAsync(
            string rootPath,
            string panelName,
            string sideCode,
            DateTime? timestamp,
            bool skipHostCheck = false,
            CancellationToken cancellationToken = default)
        {
            searchStarted.TrySetResult();
            return allowSearchFinish.Task;
        }

        public IReadOnlyList<CameraEndpointDescriptor> GetCameraEndpoints(OtpSettings settings) => [];

        public Task<IReadOnlyList<CameraHealthStatus>> CheckCameraEndpointsHealthAsync(
            IReadOnlyList<CameraEndpointDescriptor> endpoints,
            int timeoutMs = 600,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<CameraHealthStatus>>([]);
    }

    private sealed class StubDialogService : IDialogService
    {
        public int ShowMesDetail10ArgCalls { get; private set; }
        public string? ShowOpenFileDialog(string title, string filter, string? initialDirectory = null) => null;
        public string? ShowSaveFileDialog(string title, string filter, string defaultExt, string initialFileName, string? initialDirectory = null) => null;
        public void ShowMessage(string message, string title, DialogMessageSeverity severity = DialogMessageSeverity.Information) { }
        public void ShowMesDetailDialog(
            DisplayRowViewModel item,
            IReadOnlyList<MesPanelDetailRecord> details,
            string mesLogPath,
            BackgroundMonitorService? backgroundMonitor = null,
            IReadOnlyList<CameraImageConfig>? cameraConfigs = null) { }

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
            if (openImageFolderWithFeedbackAsync is not null)
            {
                ShowMesDetail10ArgCalls++;
            }
        }
    }
}
