using System.Collections.Concurrent;
using System.IO;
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

public sealed class SplitCameraFolderTests : IDisposable
{
    private readonly List<string> _tempDirs = [];
    private readonly List<IDisposable> _disposables = [];

    public void Dispose()
    {
        for (int i = _disposables.Count - 1; i >= 0; i--)
        {
            try { _disposables[i].Dispose(); } catch { }
        }

        foreach (string dir in _tempDirs)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private string CreateTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "OTP_SplitCamTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    private T Track<T>(T disposable) where T : IDisposable
    {
        _disposables.Add(disposable);
        return disposable;
    }

    private static string ResolveRepoFile(params string[] segments)
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "OTPSoftware.sln")))
            {
                return Path.Combine([dir.FullName, .. segments]);
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate OTPSoftware.sln root.");
    }

    private static DisplayRowViewModel CreateRow(
        string source,
        string panelName,
        DateTime? timestamp = null,
        string cameraLogPath = "",
        string aoiWorkStation = "")
    {
        DateTime ts = timestamp ?? new DateTime(2026, 12, 3, 10, 0, 0);
        return GuiDisplayState.NewDisplayItem(1, new UnitRecord
        {
            Index = 1,
            Source = source,
            Pmnt = "PMNT-1",
            PanelName = panelName,
            Timestamp = ts,
            MesResult = "Successful",
            UnloadInfo = new UnloadRecordInfo
            {
                Machine = source,
                PanelName = panelName,
                Timestamp = ts,
                CameraLogPath = cameraLogPath,
                AoiWorkStation = aoiWorkStation,
                TestResult = "OK",
                AoiResult = "OK"
            }
        });
    }

    private sealed class CapturingDialogService : IDialogService
    {
        public IReadOnlyList<CameraImageConfig>? LastCameraConfigs { get; private set; }
        public Func<DisplayRowViewModel, CameraTargetSide, Action<string, DialogMessageSeverity>?, CancellationToken, Task>? LastSideImageCallback { get; private set; }

        public string? ShowOpenFileDialog(string title, string filter, string? initialDirectory = null) => null;
        public string? ShowSaveFileDialog(string title, string filter, string defaultExt, string initialFileName, string? initialDirectory = null) => null;
        public void ShowMessage(string message, string title, DialogMessageSeverity severity = DialogMessageSeverity.Information) { }
        public void ShowMesDetailDialog(
            DisplayRowViewModel item,
            IReadOnlyList<MesPanelDetailRecord> details,
            string mesLogPath,
            BackgroundMonitorService? backgroundMonitor = null,
            IReadOnlyList<CameraImageConfig>? cameraConfigs = null) =>
            LastCameraConfigs = cameraConfigs;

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
            Func<DisplayRowViewModel, Action<string, DialogMessageSeverity>?, CancellationToken, Task>? openImageFolderWithFeedbackAsync,
            Func<DisplayRowViewModel, CameraTargetSide, Action<string, DialogMessageSeverity>?, CancellationToken, Task>? openImageFolderSideWithFeedbackAsync)
        {
            LastCameraConfigs = cameraConfigs;
            LastSideImageCallback = openImageFolderSideWithFeedbackAsync;
        }
    }

    [Fact]
    public async Task GridActionsViewModel_UpdateContextMenuState_SplitsByMachineCameraCodes_AndHandlesEdgeCasesAndLocalization()
    {
        await WpfStaTestHelper.RunAsync(() =>
        {
            var loc = new LocalizationService("en");
            var grid = new GridActionsViewModel(loc);

            var settings = new Dictionary<string, MachineConfig>(StringComparer.OrdinalIgnoreCase)
            {
                ["MMAPI110"] = new()
                {
                    Name = "MMAPI110",
                    Images = [new CameraImageConfig(@"\\cam\a1", "A1"), new CameraImageConfig(@"\\cam\a2", "A2")]
                },
                ["MMAPI120"] = new()
                {
                    Name = "MMAPI120",
                    Images = [new CameraImageConfig(@"\\cam\b1", "B1"), new CameraImageConfig(@"\\cam\b2", "B2")]
                },
                ["SINGLE_CAM"] = new()
                {
                    Name = "SINGLE_CAM",
                    Images = [new CameraImageConfig(@"\\cam\s1", "S1")]
                },
                ["EMPTY_CODE"] = new()
                {
                    Name = "EMPTY_CODE",
                    Images = [new CameraImageConfig(@"\\cam\e1", ""), new CameraImageConfig(@"\\cam\e2", "   ")]
                }
            };

            // MMAPI110 -> A1 / A2
            grid.UpdateContextMenuState(CreateRow("MMAPI110", "PANEL_123"), nameof(DisplayRowViewModel.PanelName), 1, settings);
            Assert.Equal("Open Camera A1: PANEL_123", grid.OpenImagesLeftHeader);
            Assert.Equal("Open Camera A2: PANEL_123", grid.OpenImagesRightHeader);
            Assert.True(grid.IsOpenImagesLeftEnabled);
            Assert.True(grid.IsOpenImagesRightEnabled);
            Assert.True(grid.IsOpenImagesRightVisible);

            // MMAPI120 -> B1 / B2 + live language switch
            grid.UpdateContextMenuState(CreateRow("MMAPI120", "PANEL_123"), nameof(DisplayRowViewModel.PanelName), 1, settings);
            Assert.Equal("Open Camera B1: PANEL_123", grid.OpenImagesLeftHeader);
            Assert.Equal("Open Camera B2: PANEL_123", grid.OpenImagesRightHeader);

            Assert.True(loc.SetLanguage("vi"));
            grid.RefreshLocalization(settings);
            Assert.Equal("Mở thư mục ảnh B1: PANEL_123", grid.OpenImagesLeftHeader);
            Assert.Equal("Mở thư mục ảnh B2: PANEL_123", grid.OpenImagesRightHeader);

            Assert.True(loc.SetLanguage("zh"));
            grid.RefreshLocalization(settings);
            Assert.Equal("打开相机 B1 文件夹: PANEL_123", grid.OpenImagesLeftHeader);
            Assert.Equal("打开相机 B2 文件夹: PANEL_123", grid.OpenImagesRightHeader);

            Assert.True(loc.SetLanguage("en"));

            // Single camera -> right collapsed
            grid.UpdateContextMenuState(CreateRow("SINGLE_CAM", "PANEL_123"), nameof(DisplayRowViewModel.PanelName), 1, settings);
            Assert.Equal("Open Camera S1: PANEL_123", grid.OpenImagesLeftHeader);
            Assert.True(grid.IsOpenImagesLeftEnabled);
            Assert.False(grid.IsOpenImagesRightVisible);
            Assert.False(grid.IsOpenImagesRightEnabled);

            // Empty codes -> fallback Cam 1 / Cam 2
            grid.UpdateContextMenuState(CreateRow("EMPTY_CODE", "PANEL_123"), nameof(DisplayRowViewModel.PanelName), 1, settings);
            Assert.Equal("Open Camera Cam 1: PANEL_123", grid.OpenImagesLeftHeader);
            Assert.Equal("Open Camera Cam 2: PANEL_123", grid.OpenImagesRightHeader);
            Assert.True(grid.IsOpenImagesRightVisible);

            // Empty PanelName -> left disabled, right collapsed
            grid.UpdateContextMenuState(CreateRow("MMAPI110", string.Empty), nameof(DisplayRowViewModel.PanelName), 1, settings);
            Assert.False(grid.IsOpenImagesLeftEnabled);
            Assert.False(grid.IsOpenImagesRightVisible);
            Assert.False(grid.IsOpenImagesRightEnabled);

            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task MainViewModel_OpenImagesCommands_AndMainWindowContextMenu_RouteSidesAndShowSideInStatus()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            string dir = CreateTempDir();
            var ts = new DateTime(2026, 12, 3, 10, 0, 0);

            string m110A1Root = Path.Combine(dir, "MMAPI110_A1");
            string m110A2Root = Path.Combine(dir, "MMAPI110_A2");
            string m120B1Root = Path.Combine(dir, "MMAPI120_B1");
            string m120B2Root = Path.Combine(dir, "MMAPI120_B2");

            string m110A1Panel = Path.Combine(m110A1Root, "202612", "03", "OK_PNL_110_1203100000_A1");
            string m110A2Panel = Path.Combine(m110A2Root, "202612", "03", "OK_PNL_110_1203100000_A2");
            string m120B1Panel = Path.Combine(m120B1Root, "202612", "03", "OK_PNL_120_1203100000_B1");
            string m120B2Panel = Path.Combine(m120B2Root, "202612", "03", "OK_PNL_120_1203100000_B2");

            Directory.CreateDirectory(m110A1Panel);
            Directory.CreateDirectory(m110A2Panel);
            Directory.CreateDirectory(m120B1Panel);
            Directory.CreateDirectory(m120B2Panel);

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
                            name = "MMAPI120",
                            enabled = true,
                            logPath = Path.Combine(dir, "OTP_120.log"),
                            images = new[]
                            {
                                new { root = m120B1Root, code = "B1" },
                                new { root = m120B2Root, code = "B2" }
                            }
                        },
                        new
                        {
                            name = "MMAPI110",
                            enabled = true,
                            logPath = Path.Combine(dir, "OTP_110.log"),
                            images = new[]
                            {
                                new { root = m110A1Root, code = "A1" },
                                new { root = m110A2Root, code = "A2" }
                            }
                        }
                    }
                }),
                Encoding.UTF8);

            var loc = new LocalizationService("en");
            using var vm = Track(new MainViewModel(
                appRootDir: dir,
                dialogService: new CapturingDialogService(),
                localizationService: loc,
                enableHistoryPersistence: false));
            vm.PersistUserStateOnClose = false;
            vm.UiDispatcherOverride = WpfStaTestHelper.Dispatcher;

            var openedDirs = new ConcurrentQueue<string>();
            vm.LaunchExplorerFolderOverride = path => openedDirs.Enqueue(path);

            // MMAPI110 row has CameraLogPath pointing to A2 -> clicking Left must still open A1 cleanly
            DisplayRowViewModel m110Row = CreateRow("MMAPI110", "PNL_110", ts, cameraLogPath: m110A2Panel, aoiWorkStation: "A2_1");
            vm.GridActions.LastRightClickedItem = m110Row;

            await ((AsyncRelayCommand)vm.OpenImagesLeftCommand).ExecuteAsync();
            Assert.Equal(Path.GetFullPath(m110A1Panel), Assert.Single(openedDirs));
            Assert.Contains("MMAPI110 - A1", vm.StatusIndicatorText, StringComparison.Ordinal);

            while (openedDirs.TryDequeue(out _)) { }
            await ((AsyncRelayCommand)vm.OpenImagesRightCommand).ExecuteAsync();
            Assert.Equal(Path.GetFullPath(m110A2Panel), Assert.Single(openedDirs));
            Assert.Contains("MMAPI110 - A2", vm.StatusIndicatorText, StringComparison.Ordinal);

            // MMAPI120 row has CameraLogPath pointing to B1 -> clicking Right must still open B2 cleanly
            while (openedDirs.TryDequeue(out _)) { }
            DisplayRowViewModel m120Row = CreateRow("MMAPI120", "PNL_120", ts, cameraLogPath: m120B1Panel, aoiWorkStation: "B1_1");
            vm.GridActions.LastRightClickedItem = m120Row;

            await ((AsyncRelayCommand)vm.OpenImagesLeftCommand).ExecuteAsync();
            Assert.Equal(Path.GetFullPath(m120B1Panel), Assert.Single(openedDirs));
            Assert.Contains("MMAPI120 - B1", vm.StatusIndicatorText, StringComparison.Ordinal);

            while (openedDirs.TryDequeue(out _)) { }
            await ((AsyncRelayCommand)vm.OpenImagesRightCommand).ExecuteAsync();
            Assert.Equal(Path.GetFullPath(m120B2Panel), Assert.Single(openedDirs));
            Assert.Contains("MMAPI120 - B2", vm.StatusIndicatorText, StringComparison.Ordinal);
        });

        // Verify MainWindow.xaml splits cmiOpenImagesBoth into cmiOpenImagesLeft and cmiOpenImagesRight
        var doc = XDocument.Load(ResolveRepoFile("src", "OTPSoftware.App", "MainWindow.xaml"));
        XNamespace xNs = "http://schemas.microsoft.com/winfx/2006/xaml";
        List<XElement> menuItems = doc.Descendants().Where(e => e.Name.LocalName == "MenuItem").ToList();

        Assert.DoesNotContain(menuItems, e => e.Attribute(xNs + "Name")?.Value == "cmiOpenImagesBoth");

        XElement leftItem = Assert.Single(menuItems, e => e.Attribute(xNs + "Name")?.Value == "cmiOpenImagesLeft");
        XElement rightItem = Assert.Single(menuItems, e => e.Attribute(xNs + "Name")?.Value == "cmiOpenImagesRight");

        Assert.Contains("GridActions.OpenImagesLeftHeader", leftItem.Attribute("Header")?.Value, StringComparison.Ordinal);
        Assert.Contains("GridActions.IsOpenImagesLeftEnabled", leftItem.Attribute("IsEnabled")?.Value, StringComparison.Ordinal);
        Assert.Contains("OpenImagesLeftCommand", leftItem.Attribute("Command")?.Value, StringComparison.Ordinal);

        Assert.Contains("GridActions.OpenImagesRightHeader", rightItem.Attribute("Header")?.Value, StringComparison.Ordinal);
        Assert.Contains("GridActions.IsOpenImagesRightEnabled", rightItem.Attribute("IsEnabled")?.Value, StringComparison.Ordinal);
        Assert.Contains("OpenImagesRightCommand", rightItem.Attribute("Command")?.Value, StringComparison.Ordinal);
        Assert.Contains("GridActions.IsOpenImagesRightVisible", rightItem.Attribute("Visibility")?.Value, StringComparison.Ordinal);
        Assert.Contains("BoolToVis", rightItem.Attribute("Visibility")?.Value, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MesDetailViewModel_DualCameraConfigs_ExposesSideButtons_EnforcesSharedLock_AndUpdatesOnLanguageChange()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            var loc = new LocalizationService("en");
            var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
            int calls = 0;

            using var m110Vm = Track(new MesDetailViewModel(
                CreateRow("MMAPI110", "PANEL_DETAIL_A"),
                [new MesPanelDetailRecord { PanelName = "PANEL_DETAIL_A", LogTime = "2026-12-03 10:00:00", MesResult = "OK" }],
                mesLogPath: string.Empty,
                cameraConfigs: [new CameraImageConfig(@"\\cam\a1", "A1"), new CameraImageConfig(@"\\cam\a2", "A2")],
                localizationService: loc,
                defectDictionary: new AoiDefectDictionaryService(),
                openImageFolderSideWithFeedbackAsync: async (_, side, reportStatus, ct) =>
                {
                    Interlocked.Increment(ref calls);
                    reportStatus?.Invoke($"Searching {side}", DialogMessageSeverity.Information);
                    started.TrySetResult(ct);
                    await Task.Delay(TimeSpan.FromSeconds(30), ct);
                }));

            Assert.True(m110Vm.HasSplitImageButtons);
            Assert.False(m110Vm.ShowSingleImageFolderButton);
            Assert.Equal("Open A1", m110Vm.LeftImageFolderButtonText);
            Assert.Equal("Open A2", m110Vm.RightImageFolderButtonText);
            Assert.Contains("A1", m110Vm.LeftImageFolderTooltip, StringComparison.Ordinal);
            Assert.Contains("A2", m110Vm.RightImageFolderTooltip, StringComparison.Ordinal);
            Assert.True(m110Vm.OpenLeftImageFolderCommand.CanExecute(null));
            Assert.True(m110Vm.OpenRightImageFolderCommand.CanExecute(null));

            Assert.True(loc.SetLanguage("vi"));
            Assert.Equal("Mở ảnh A1", m110Vm.LeftImageFolderButtonText);
            Assert.Equal("Mở ảnh A2", m110Vm.RightImageFolderButtonText);
            Assert.Contains("A1", m110Vm.LeftImageFolderTooltip, StringComparison.Ordinal);

            Assert.True(loc.SetLanguage("zh"));
            Assert.Equal("打开 A1", m110Vm.LeftImageFolderButtonText);
            Assert.Equal("打开 A2", m110Vm.RightImageFolderButtonText);

            Assert.True(loc.SetLanguage("en"));

            using var m120Vm = Track(new MesDetailViewModel(
                CreateRow("MMAPI120", "PANEL_DETAIL_B"),
                [new MesPanelDetailRecord { PanelName = "PANEL_DETAIL_B", LogTime = "2026-12-03 10:00:00", MesResult = "OK" }],
                mesLogPath: string.Empty,
                cameraConfigs: [new CameraImageConfig(@"\\cam\b1", "B1"), new CameraImageConfig(@"\\cam\b2", "B2")],
                localizationService: loc,
                defectDictionary: new AoiDefectDictionaryService(),
                openImageFolderSideWithFeedbackAsync: (_, _, _, _) => Task.CompletedTask));

            Assert.Equal("Open B1", m120Vm.LeftImageFolderButtonText);
            Assert.Equal("Open B2", m120Vm.RightImageFolderButtonText);
            Assert.True(loc.SetLanguage("vi"));
            Assert.Equal("Mở ảnh B1", m120Vm.LeftImageFolderButtonText);
            Assert.Equal("Mở ảnh B2", m120Vm.RightImageFolderButtonText);

            // Cross-side re-entrancy guard & cancellation on Dispose
            var leftCmd = Assert.IsType<AsyncRelayCommand>(m110Vm.OpenLeftImageFolderCommand);
            var rightCmd = Assert.IsType<AsyncRelayCommand>(m110Vm.OpenRightImageFolderCommand);

            Task firstRun = leftCmd.ExecuteAsync();
            CancellationToken passedCt = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(m110Vm.IsOpeningImageFolder);
            Assert.False(leftCmd.CanExecute(null));
            Assert.False(rightCmd.CanExecute(null));

            await rightCmd.ExecuteAsync();
            Assert.Equal(1, calls);

            m110Vm.Dispose();
            Assert.True(passedCt.IsCancellationRequested);
            await firstRun.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.False(m110Vm.OpenImageFolderCommand.CanExecute(null));
            Assert.False(m110Vm.OpenLeftImageFolderCommand.CanExecute(null));
            Assert.False(m110Vm.OpenRightImageFolderCommand.CanExecute(null));
        });
    }

    [Fact]
    public async Task MesDetailViewModel_SingleOrMissingCameraConfig_FallsBackToSingleButton()
    {
        await WpfStaTestHelper.RunAsync(() =>
        {
            var loc = new LocalizationService("en");

            using var singleCamVm = Track(new MesDetailViewModel(
                CreateRow("SINGLE", "PNL_S1"),
                [new MesPanelDetailRecord { PanelName = "PNL_S1", LogTime = "2026-12-03 10:00:00", MesResult = "OK" }],
                mesLogPath: string.Empty,
                cameraConfigs: [new CameraImageConfig(@"\\cam\s1", "S1")],
                localizationService: loc,
                defectDictionary: new AoiDefectDictionaryService(),
                openImageFolderWithFeedbackAsync: (_, _, _) => Task.CompletedTask,
                openImageFolderSideWithFeedbackAsync: (_, _, _, _) => Task.CompletedTask));

            Assert.False(singleCamVm.HasSplitImageButtons);
            Assert.True(singleCamVm.ShowSingleImageFolderButton);
            Assert.True(singleCamVm.CanOpenImageFolder);

            using var legacyCallbackVm = Track(new MesDetailViewModel(
                CreateRow("MMAPI110", "PNL_LEGACY"),
                [new MesPanelDetailRecord { PanelName = "PNL_LEGACY", LogTime = "2026-12-03 10:00:00", MesResult = "OK" }],
                mesLogPath: string.Empty,
                cameraConfigs: [new CameraImageConfig(@"\\cam\a1", "A1"), new CameraImageConfig(@"\\cam\a2", "A2")],
                localizationService: loc,
                defectDictionary: new AoiDefectDictionaryService(),
                openImageFolderWithFeedbackAsync: (_, _, _) => Task.CompletedTask));

            Assert.False(legacyCallbackVm.HasSplitImageButtons);
            Assert.True(legacyCallbackVm.ShowSingleImageFolderButton);
            Assert.True(legacyCallbackVm.CanOpenImageFolder);

            using var emptyCodeVm = Track(new MesDetailViewModel(
                CreateRow("EMPTY", "PNL_EMPTY"),
                [new MesPanelDetailRecord { PanelName = "PNL_EMPTY", LogTime = "2026-12-03 10:00:00", MesResult = "OK" }],
                mesLogPath: string.Empty,
                cameraConfigs: [new CameraImageConfig(@"\\cam\1", ""), new CameraImageConfig(@"\\cam\2", "  ")],
                localizationService: loc,
                defectDictionary: new AoiDefectDictionaryService(),
                openImageFolderSideWithFeedbackAsync: (_, _, _, _) => Task.CompletedTask));

            Assert.True(emptyCodeVm.HasSplitImageButtons);
            Assert.Equal("Open Cam 1", emptyCodeVm.LeftImageFolderButtonText);
            Assert.Equal("Open Cam 2", emptyCodeVm.RightImageFolderButtonText);

            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task MainViewModel_ShowMesDetail_WiresSideImageCallbackAndMesDetailWindowXamlBindsSideButtons()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            string dir = CreateTempDir();
            var ts = new DateTime(2026, 12, 3, 10, 0, 0);
            string b1Root = Path.Combine(dir, "CamB1");
            string b2Root = Path.Combine(dir, "CamB2");
            string b1PanelDir = Path.Combine(b1Root, "202612", "03", "OK_PNL_WIRE_1203100000_B1");
            string b2PanelDir = Path.Combine(b2Root, "202612", "03", "OK_PNL_WIRE_1203100000_B2");
            Directory.CreateDirectory(b1PanelDir);
            Directory.CreateDirectory(b2PanelDir);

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
                            name = "MMAPI120",
                            enabled = true,
                            logPath = Path.Combine(dir, "OTP_120.log"),
                            images = new[]
                            {
                                new { root = b1Root, code = "B1" },
                                new { root = b2Root, code = "B2" }
                            }
                        }
                    }
                }),
                Encoding.UTF8);

            var spyDialog = new CapturingDialogService();
            using var vm = Track(new MainViewModel(
                appRootDir: dir,
                dialogService: spyDialog,
                localizationService: new LocalizationService("en"),
                enableHistoryPersistence: false));
            vm.PersistUserStateOnClose = false;
            vm.UiDispatcherOverride = WpfStaTestHelper.Dispatcher;

            var openedDirs = new ConcurrentQueue<string>();
            vm.LaunchExplorerFolderOverride = path => openedDirs.Enqueue(path);

            DisplayRowViewModel row = CreateRow("MMAPI120", "PNL_WIRE", ts, cameraLogPath: b1PanelDir, aoiWorkStation: "B1_1");
            await vm.ShowMesDetailsForItemAsync(row);

            Assert.NotNull(spyDialog.LastCameraConfigs);
            Assert.Equal(["B1", "B2"], spyDialog.LastCameraConfigs!.Select(c => c.Code).ToArray());
            Assert.NotNull(spyDialog.LastSideImageCallback);

            var statuses = new List<(string Message, DialogMessageSeverity Severity)>();
            await spyDialog.LastSideImageCallback!(row, CameraTargetSide.Right, (m, s) => statuses.Add((m, s)), CancellationToken.None);

            Assert.Equal(Path.GetFullPath(b2PanelDir), Assert.Single(openedDirs));
            Assert.Contains(statuses, s => s.Message.Contains("MMAPI120 - B2", StringComparison.Ordinal));
        });

        // Verify MesDetailWindow.xaml binds both split buttons and keeps fallback button
        var doc = XDocument.Load(ResolveRepoFile("src", "OTPSoftware.App", "Views", "MesDetailWindow.xaml"));
        List<XElement> buttons = doc.Descendants().Where(e => e.Name.LocalName == "Button").ToList();

        XElement leftBtn = Assert.Single(buttons, b => b.Attribute("Command")?.Value.Contains("OpenLeftImageFolderCommand", StringComparison.Ordinal) == true);
        XElement rightBtn = Assert.Single(buttons, b => b.Attribute("Command")?.Value.Contains("OpenRightImageFolderCommand", StringComparison.Ordinal) == true);
        XElement fallbackBtn = Assert.Single(buttons, b => b.Attribute("Command")?.Value.Contains("OpenImageFolderCommand", StringComparison.Ordinal) == true);

        Assert.Contains("HasSplitImageButtons", leftBtn.Attribute("Visibility")?.Value, StringComparison.Ordinal);
        Assert.Contains("LeftImageFolderButtonText", leftBtn.Attribute("Content")?.Value, StringComparison.Ordinal);
        Assert.Contains("HasSplitImageButtons", rightBtn.Attribute("Visibility")?.Value, StringComparison.Ordinal);
        Assert.Contains("RightImageFolderButtonText", rightBtn.Attribute("Content")?.Value, StringComparison.Ordinal);
        Assert.Contains("ShowSingleImageFolderButton", fallbackBtn.Attribute("Visibility")?.Value, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SettingsService_PreservesEmptyCameraCodesFromJson_AndMainViewModelOpensFallbackCam1AndCam2()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            string dir = CreateTempDir();
            var ts = new DateTime(2026, 12, 3, 10, 0, 0);

            string bothRoot1 = Path.Combine(dir, "Both_1");
            string bothRoot2 = Path.Combine(dir, "Both_2");
            string slot0Root = Path.Combine(dir, "Slot0");
            string slot1Root = Path.Combine(dir, "Slot1");

            string bothPanel1 = Path.Combine(bothRoot1, "202612", "03", "OK_PNL_EMPTY_1203100000");
            string bothPanel2 = Path.Combine(bothRoot2, "202612", "03", "OK_PNL_EMPTY_1203100000");
            string slot0Panel = Path.Combine(slot0Root, "202612", "03", "OK_PNL_S0_1203100000");
            string slot1Panel = Path.Combine(slot1Root, "202612", "03", "OK_PNL_S0_1203100000_A2");

            Directory.CreateDirectory(bothPanel1);
            Directory.CreateDirectory(bothPanel2);
            Directory.CreateDirectory(slot0Panel);
            Directory.CreateDirectory(slot1Panel);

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
                            name = "NO_CODE_BOTH",
                            enabled = true,
                            logPath = Path.Combine(dir, "OTP_1.log"),
                            images = new[]
                            {
                                new { root = bothRoot1, code = "" },
                                new { root = bothRoot2, code = "   " }
                            }
                        },
                        new
                        {
                            name = "NO_CODE_SLOT0",
                            enabled = true,
                            logPath = Path.Combine(dir, "OTP_2.log"),
                            images = new[]
                            {
                                new { root = slot0Root, code = "" },
                                new { root = slot1Root, code = "A2" }
                            }
                        }
                    }
                }),
                Encoding.UTF8);

            using var vm = Track(new MainViewModel(
                appRootDir: dir,
                dialogService: new CapturingDialogService(),
                localizationService: new LocalizationService("en"),
                enableHistoryPersistence: false));
            vm.PersistUserStateOnClose = false;
            vm.UiDispatcherOverride = WpfStaTestHelper.Dispatcher;

            var openedDirs = new ConcurrentQueue<string>();
            vm.LaunchExplorerFolderOverride = path => openedDirs.Enqueue(path);

            Assert.Equal(2, vm.Settings.MachinesByName["NO_CODE_BOTH"].Images.Count);
            Assert.Equal(2, vm.Settings.MachinesByName["NO_CODE_SLOT0"].Images.Count);

            DisplayRowViewModel bothRow = CreateRow("NO_CODE_BOTH", "PNL_EMPTY", ts);
            vm.GridActions.UpdateContextMenuState(bothRow, nameof(DisplayRowViewModel.PanelName), 1, vm.Settings.MachinesByName);
            Assert.Equal("Open Camera Cam 1: PNL_EMPTY", vm.GridActions.OpenImagesLeftHeader);
            Assert.Equal("Open Camera Cam 2: PNL_EMPTY", vm.GridActions.OpenImagesRightHeader);
            Assert.True(vm.GridActions.IsOpenImagesRightVisible);

            await ((AsyncRelayCommand)vm.OpenImagesLeftCommand).ExecuteAsync();
            Assert.Equal(Path.GetFullPath(bothPanel1), Assert.Single(openedDirs));

            while (openedDirs.TryDequeue(out _)) { }
            await ((AsyncRelayCommand)vm.OpenImagesRightCommand).ExecuteAsync();
            Assert.Equal(Path.GetFullPath(bothPanel2), Assert.Single(openedDirs));

            while (openedDirs.TryDequeue(out _)) { }
            DisplayRowViewModel slot0Row = CreateRow("NO_CODE_SLOT0", "PNL_S0", ts);
            vm.GridActions.UpdateContextMenuState(slot0Row, nameof(DisplayRowViewModel.PanelName), 1, vm.Settings.MachinesByName);
            Assert.Equal("Open Camera Cam 1: PNL_S0", vm.GridActions.OpenImagesLeftHeader);
            Assert.Equal("Open Camera A2: PNL_S0", vm.GridActions.OpenImagesRightHeader);

            await ((AsyncRelayCommand)vm.OpenImagesLeftCommand).ExecuteAsync();
            Assert.Equal(Path.GetFullPath(slot0Panel), Assert.Single(openedDirs));
        });
    }

    [Fact]
    public async Task OpenImagesLeftCommand_WithEmptyImagesAndCameraLogPath_FallsBackToBothAndOpensFolder()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            string dir = CreateTempDir();
            var ts = new DateTime(2026, 12, 3, 10, 0, 0);

            string logBase = Path.Combine(dir, "CamDirect");
            string panelFolder = Path.Combine(logBase, "202612", "03", "OK_PNL_CAMLOG_1203100000");
            Directory.CreateDirectory(panelFolder);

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
                            name = "CAMLOG_ONLY",
                            enabled = true,
                            logPath = Path.Combine(logBase, "OTP_1.log"),
                            unloadLogPath = Path.Combine(logBase, "UnLoad_1.log"),
                            images = Array.Empty<object>()
                        }
                    }
                }),
                Encoding.UTF8);

            using var vm = Track(new MainViewModel(
                appRootDir: dir,
                dialogService: new CapturingDialogService(),
                localizationService: new LocalizationService("en"),
                enableHistoryPersistence: false));
            vm.PersistUserStateOnClose = false;
            vm.UiDispatcherOverride = WpfStaTestHelper.Dispatcher;

            var openedDirs = new ConcurrentQueue<string>();
            vm.LaunchExplorerFolderOverride = path => openedDirs.Enqueue(path);

            DisplayRowViewModel row = CreateRow("CAMLOG_ONLY", "PNL_CAMLOG", ts, cameraLogPath: panelFolder);
            vm.GridActions.UpdateContextMenuState(row, nameof(DisplayRowViewModel.PanelName), 1, vm.Settings.MachinesByName);

            Assert.Equal("Open Camera Folder: PNL_CAMLOG", vm.GridActions.OpenImagesLeftHeader);
            Assert.True(vm.GridActions.IsOpenImagesLeftEnabled);
            Assert.False(vm.GridActions.IsOpenImagesRightVisible);

            await ((AsyncRelayCommand)vm.OpenImagesLeftCommand).ExecuteAsync();
            Assert.Equal(Path.GetFullPath(panelFolder), Assert.Single(openedDirs));
            Assert.Contains("PNL_CAMLOG", vm.StatusIndicatorText, StringComparison.Ordinal);
        });
    }
}
