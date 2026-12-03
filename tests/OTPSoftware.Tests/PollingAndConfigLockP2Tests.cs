using System.ComponentModel;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Data.Sqlite;
using OTPSoftware.App;
using OTPSoftware.App.Interfaces;
using OTPSoftware.App.Services;
using OTPSoftware.App.ViewModels;
using OTPSoftware.Core.Display;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;
using OTPSoftware.Core.Services;
using Xunit;

namespace OTPSoftware.Tests;

public sealed class PollingAndConfigLockP2Tests : IDisposable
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

        SqliteConnection.ClearAllPools();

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
        string dir = Path.Combine(Path.GetTempPath(), "OTP_P2_T3_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    private T Track<T>(T disposable) where T : IDisposable
    {
        _disposables.Add(disposable);
        return disposable;
    }

    private static string BuildOtpBlock(string panelName, int sequence)
    {
        DateTime ts = DateTime.Today.AddHours(-1).AddSeconds(sequence);
        string stamp = ts.ToString("yyyy-MM-dd HH:mm:ss");
        return
            $"[{stamp}.000] [GovionLogger.cpp:100] START***\r\n" +
            $"[{stamp}.100] [GovionLogger.cpp:101] PANELNAME:{panelName}\r\n" +
            $"[{stamp}.200] [GovionLogger.cpp:102] END***\r\n";
    }

    private static string BuildUnloadLine(string panelName, int sequence)
    {
        DateTime ts = DateTime.Today.AddHours(-1).AddSeconds(sequence);
        string stamp = ts.ToString("yyyy-MM-dd HH:mm:ss");
        return $"[{stamp}.500] Send UI information:{{\"panelName\":\"{panelName}\",\"otp\":{{\"totalTime\":100.5}},\"aoi\":{{\"result\":\"OK\"}}}}\r\n";
    }

    private static void WriteMachinesSettings(
        string rootDir,
        params (string Name, bool Enabled, string OtpPath, string UnloadPath, string MesPath)[] machines)
    {
        string configDir = Path.Combine(rootDir, "config");
        Directory.CreateDirectory(configDir);
        var payload = new
        {
            machines = machines.Select(m => new
            {
                name = m.Name,
                enabled = m.Enabled,
                logPath = m.OtpPath,
                unloadLogPath = m.UnloadPath,
                mesLogPath = m.MesPath,
                images = Array.Empty<object>()
            }).ToArray()
        };

        File.WriteAllText(
            Path.Combine(configDir, "settings.json"),
            JsonSerializer.Serialize(payload),
            Encoding.UTF8);
    }

    private MainViewModel CreateMainViewModel(
        string rootDir,
        IDialogService? dialogService = null,
        ISettingsService? settingsService = null,
        ICameraImageService? cameraImageService = null,
        IHistoryStore? historyStore = null,
        bool enableHistoryPersistence = false)
    {
        var vm = Track(new MainViewModel(
            appRootDir: rootDir,
            dialogService: dialogService ?? new ControllableDialogService(),
            localizationService: new LocalizationService("en"),
            settingsService: settingsService,
            cameraImageService: cameraImageService,
            historyStore: historyStore,
            enableHistoryPersistence: enableHistoryPersistence));
        vm.PersistUserStateOnClose = false;
        vm.UiDispatcherOverride = WpfStaTestHelper.Dispatcher;
        return vm;
    }

    [Fact]
    public async Task EnsureUnloadTailStateForMachine_WhenAllUnitsNonEmptyAndNotInitialized_StillSetsSkipFirstTrue()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            string dir = CreateTempDir();
            string m1Otp = Path.Combine(dir, "M1", "OTP_1.log");
            string m1Unload = Path.Combine(dir, "M1", "UnLoad_1.log");
            string m1Mes = Path.Combine(dir, "M1", "MES_1.log");
            string m2Otp = Path.Combine(dir, "M2", "OTP_1.log");
            string m2Unload = Path.Combine(dir, "M2", "UnLoad_1.log");
            string m2Mes = Path.Combine(dir, "M2", "MES_1.log");
            Directory.CreateDirectory(Path.GetDirectoryName(m1Otp)!);
            Directory.CreateDirectory(Path.GetDirectoryName(m2Otp)!);

            File.WriteAllText(m1Otp, BuildOtpBlock("PANEL_M1_BASE", 1), Encoding.UTF8);
            File.WriteAllText(m2Otp, BuildOtpBlock("PANEL_M2_HIST", 1), Encoding.UTF8);
            File.WriteAllText(m2Unload, BuildUnloadLine("PANEL_M2_HIST", 1), Encoding.UTF8);

            WriteMachinesSettings(
                dir,
                ("EQP1", true, m1Otp, m1Unload, m1Mes),
                ("EQP2", false, m2Otp, m2Unload, m2Mes));

            var vm = CreateMainViewModel(dir);
            await vm.LoadLogsAsync();

            Assert.NotEmpty(vm.DisplayState.AllUnits);

            vm.MachineRows[1].Enabled = true;
            LogTailState? state = vm.EnsureUnloadTailStateForMachine(vm.MachineRows[1]);

            Assert.NotNull(state);
            Assert.False(state!.Initialized);
            Assert.True(state.SkipFirst);
        });
    }

    [Fact]
    public async Task CanEditMachineConfig_IsFalseDuringBusyRealtimeOrActiveBrowse_AndUpdatesBrowseCanExecute()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            string dir = CreateTempDir();
            string otpPath = Path.Combine(dir, "OTP_1.log");
            string unloadPath = Path.Combine(dir, "UnLoad_1.log");
            string mesPath = Path.Combine(dir, "MES_1.log");
            File.WriteAllText(otpPath, BuildOtpBlock("PANEL_EDIT_1", 1), Encoding.UTF8);
            File.WriteAllText(mesPath, "[2026-11-30 10:00:00] header\r\n", Encoding.UTF8);

            WriteMachinesSettings(dir, ("EQP1", true, otpPath, unloadPath, mesPath));

            var dialogService = new ControllableDialogService { NextSelectedFile = otpPath };
            var cameraSpy = new ControllableCameraImageService();
            var vm = CreateMainViewModel(
                dir,
                dialogService: dialogService,
                cameraImageService: cameraSpy);

            MachineRowViewModel row = vm.MachineRows[0];
            var canEditNotifications = new List<bool>();
            int canExecuteChangedCount = 0;

            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(MainViewModel.CanEditMachineConfig))
                {
                    canEditNotifications.Add(vm.CanEditMachineConfig);
                }
            };
            row.BrowseLogCommand.CanExecuteChanged += (_, _) => canExecuteChangedCount++;

            Assert.True(vm.CanEditMachineConfig);
            Assert.True(row.BrowseLogCommand.CanExecute("OTP"));

            using (vm.EnterBusyScope())
            {
                Assert.False(vm.CanEditMachineConfig);
                Assert.False(row.BrowseLogCommand.CanExecute("OTP"));
                Assert.False(row.BrowseLogCommand.CanExecute("UNLOAD"));
                Assert.False(row.BrowseLogCommand.CanExecute("MES"));
            }

            Assert.True(vm.CanEditMachineConfig);
            Assert.True(row.BrowseLogCommand.CanExecute("OTP"));
            Assert.Contains(false, canEditNotifications);
            Assert.Contains(true, canEditNotifications);
            Assert.True(canExecuteChangedCount >= 2);

            vm.IsRealtimeActive = true;
            Assert.False(vm.CanEditMachineConfig);
            Assert.False(vm.IsNotRealtimeActive);
            Assert.False(row.BrowseLogCommand.CanExecute("OTP"));

            vm.IsRealtimeActive = false;
            Assert.True(vm.CanEditMachineConfig);
            Assert.True(vm.IsNotRealtimeActive);
            Assert.True(row.BrowseLogCommand.CanExecute("OTP"));

            var hostEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var hostRelease = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            cameraSpy.ArmNextTestHost(hostEntered, hostRelease);

            Task browseTask = ((AsyncRelayCommand)row.BrowseLogCommand).ExecuteAsync("OTP");
            await hostEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.False(vm.CanEditMachineConfig);
            Assert.False(row.BrowseLogCommand.CanExecute("OTP"));

            hostRelease.TrySetResult(false);
            await browseTask.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(vm.CanEditMachineConfig);
            Assert.True(row.BrowseLogCommand.CanExecute("OTP"));
        });
    }

    [Fact]
    public async Task HandleMachineBrowseRequestAsync_RejectsConcurrentBrowseAcrossRows_AndAbortsCommitIfRealtimeOrDisposedAfterAwait()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            string dir = CreateTempDir();
            string subA = Path.Combine(dir, "A");
            string subB = Path.Combine(dir, "B");
            Directory.CreateDirectory(subA);
            Directory.CreateDirectory(subB);

            string origOtp1 = Path.Combine(subA, "OTP_1.log");
            string origUnload1 = Path.Combine(subA, "UnLoad_1.log");
            string origMes1 = Path.Combine(subA, "MES_1.log");
            string origOtp2 = Path.Combine(subB, "OTP_1.log");
            string origUnload2 = Path.Combine(subB, "UnLoad_1.log");
            string origMes2 = Path.Combine(subB, "MES_1.log");
            string newOtp1 = Path.Combine(dir, "NewPick", "OTP_1.log");
            Directory.CreateDirectory(Path.GetDirectoryName(newOtp1)!);
            File.WriteAllText(newOtp1, BuildOtpBlock("PANEL_NEW", 1), Encoding.UTF8);

            WriteMachinesSettings(
                dir,
                ("EQP1", true, origOtp1, origUnload1, origMes1),
                ("EQP2", true, origOtp2, origUnload2, origMes2));

            var dialogService = new ControllableDialogService();
            var settingsSpy = new SpySettingsService();
            var cameraSpy = new ControllableCameraImageService();

            var vm = CreateMainViewModel(
                dir,
                dialogService: dialogService,
                settingsService: settingsSpy,
                cameraImageService: cameraSpy);
            settingsSpy.ResetSaveCount();

            MachineRowViewModel row1 = vm.MachineRows[0];
            MachineRowViewModel row2 = vm.MachineRows[1];

            // Phase 1: Block inside ShowOpenFileDialog (using DispatcherFrame + TaskCompletionSource)
            // and also block inside await TestHostReachableAsync, verifying concurrent browse on row2 is rejected
            // and enabling IsRealtimeActive mid-await aborts commit & SaveCurrentUserState.
            var dialogEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var dialogRelease = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            dialogService.ArmNextDialog(dialogEntered, dialogRelease);

            var hostEntered1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var hostRelease1 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            cameraSpy.ArmNextTestHost(hostEntered1, hostRelease1);

            Task browse1 = ((AsyncRelayCommand)row1.BrowseLogCommand).ExecuteAsync("OTP");
            await dialogEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.False(vm.CanEditMachineConfig);
            Assert.False(row2.BrowseLogCommand.CanExecute("OTP"));

            await ((AsyncRelayCommand)row2.BrowseLogCommand).ExecuteAsync("OTP");
            await vm.HandleMachineBrowseRequestAsync(row2, "OTP");
            Assert.Equal(1, dialogService.OpenDialogCalls);

            dialogRelease.TrySetResult(newOtp1);
            await hostEntered1.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.False(vm.CanEditMachineConfig);
            Assert.False(row2.BrowseLogCommand.CanExecute("OTP"));
            await vm.HandleMachineBrowseRequestAsync(row2, "OTP");
            Assert.Equal(1, dialogService.OpenDialogCalls);

            vm.IsRealtimeActive = true;
            hostRelease1.TrySetResult(true);
            await browse1.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(origOtp1, row1.LogPath);
            Assert.Equal(origUnload1, row1.UnloadLogPath);
            Assert.Equal(origMes1, row1.MesLogPath);
            Assert.Equal(0, settingsSpy.SaveUserStateCount);
            Assert.False(vm.IsBusy);

            // Phase 2: Dispose mid-await must also abort commit & SaveCurrentUserState cleanly.
            vm.IsRealtimeActive = false;
            settingsSpy.ResetSaveCount();
            dialogService.NextSelectedFile = newOtp1;

            var hostEntered2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var hostRelease2 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            cameraSpy.ArmNextTestHost(hostEntered2, hostRelease2);

            Task browse2 = ((AsyncRelayCommand)row1.BrowseLogCommand).ExecuteAsync("OTP");
            await hostEntered2.Task.WaitAsync(TimeSpan.FromSeconds(5));

            vm.Dispose();
            hostRelease2.TrySetResult(true);
            await browse2.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(origOtp1, row1.LogPath);
            Assert.Equal(origUnload1, row1.UnloadLogPath);
            Assert.Equal(origMes1, row1.MesLogPath);
            Assert.Equal(0, settingsSpy.SaveUserStateCount);
            Assert.False(vm.IsBusy);
        });
    }

    [Fact]
    public async Task HandleMachineBrowseRequestAsync_OtpSelection_ReleasesBusyScopeBeforeTriggeringLoadLogsAsync()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            string dir = CreateTempDir();
            string otpPath = Path.Combine(dir, "OTP_1.log");
            File.WriteAllText(otpPath, BuildOtpBlock("PANEL_BROWSED", 1), Encoding.UTF8);

            WriteMachinesSettings(dir, ("EQP1", false, string.Empty, string.Empty, string.Empty));

            var dialogService = new ControllableDialogService { NextSelectedFile = otpPath };
            var vm = CreateMainViewModel(dir, dialogService: dialogService);

            var isBusyTransitions = new List<bool>();
            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(MainViewModel.IsBusy))
                {
                    isBusyTransitions.Add(vm.IsBusy);
                }
            };

            MachineRowViewModel row = vm.MachineRows[0];
            await ((AsyncRelayCommand)row.BrowseLogCommand).ExecuteAsync("OTP");

            Assert.Equal(otpPath, row.LogPath);
            Assert.True(row.Enabled);
            Assert.Equal([true, false, true, false], isBusyTransitions);

            UnitRecord loadedUnit = Assert.Single(vm.DisplayState.AllUnits);
            Assert.Equal("PANEL_BROWSED", loadedUnit.PanelName);
            Assert.False(vm.IsBusy);
            Assert.True(vm.CanEditMachineConfig);
        });
    }

    [Fact]
    public async Task OnMachineRowPropertyChanged_WhileBusyOutsideBrowse_DoesNotMutateInFlightTrackingState()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            string dir1 = CreateTempDir();
            string otpPath1 = Path.Combine(dir1, "OTP_1.log");
            string unloadPath1 = Path.Combine(dir1, "UnLoad_1.log");
            string mesPath1 = Path.Combine(dir1, "MES_1.log");
            string untrustedUncOtp = @"\\untrusted-p2-host.invalid\share\OTP_1.log";
            string dbPath = Path.Combine(dir1, "data", "otp-history.db");
            Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);

            File.WriteAllText(otpPath1, BuildOtpBlock("PANEL_TRUSTED_1", 1), Encoding.UTF8);
            WriteMachinesSettings(dir1, ("EQP1", true, otpPath1, unloadPath1, mesPath1));

            var cameraSpy = new ControllableCameraImageService { DefaultHostReachableResult = false };
            var store = Track(new SqliteHistoryStore(dbPath));
            var vm = CreateMainViewModel(
                dir1,
                cameraImageService: cameraSpy,
                historyStore: store,
                enableHistoryPersistence: true);

            await vm.LoadLogsAsync();
            long initialOffset = new FileInfo(otpPath1).Length;
            LogTailState tailState1 = vm.EnsureTailStateForMachine(vm.MachineRows[0])!;
            cameraSpy.ResetCallCount();

            using (vm.EnterBusyScope())
            {
                // Stray mutation while busy outside HandleMachineBrowseRequestAsync commit.
                vm.MachineRows[0].LogPath = untrustedUncOtp;
            }

            // _trustedLogRoots must NOT have been updated to trust untrustedUncOtp.
            // Because it remains untrusted, PollMachinesTailAsync rejects it before probing the host.
            LogTailState untrustedState = new LogTailReaderService().CreateTailState(untrustedUncOtp, "EQP1");
            IReadOnlyList<MachineTailReadResult> untrustedPoll =
                await vm.BackgroundMonitor.PollMachinesTailAsync([untrustedState], timeoutSec: 5);
            MachineTailReadResult untrustedResult = Assert.Single(untrustedPoll);
            Assert.True(untrustedResult.Unreachable);
            Assert.Equal(0, cameraSpy.TestHostReachableCalls);

            // _checkpointEligibleStreams must NOT have been invalidated for otpPath1.
            File.AppendAllText(otpPath1, BuildOtpBlock("PANEL_TRUSTED_2", 2), Encoding.UTF8);
            long expectedNewOffset = new FileInfo(otpPath1).Length;
            IReadOnlyList<MachineTailReadResult> trustedPoll =
                await vm.BackgroundMonitor.PollMachinesTailAsync([tailState1], timeoutSec: 5);
            vm.CompleteRealtimePoll(trustedPoll);

            vm.Dispose();
            SqliteConnection.ClearAllPools();

            using var verifyStore = new SqliteHistoryStore(dbPath);
            IReadOnlyList<SyncCheckpoint> cps = await verifyStore.QuerySyncCheckpointsAsync(["EQP1"]);
            SyncCheckpoint otpCp = Assert.Single(cps, cp => cp.StreamKind == "otp");
            Assert.True(otpCp.ByteOffset > initialOffset);
            Assert.Equal(expectedNewOffset, otpCp.ByteOffset);
        });
    }

    [Fact]
    public async Task MachineRowViewModel_BackwardCompatibleConstructor_AndEnterKeyGate_RespectCanEditMachineConfig()
    {
        await WpfStaTestHelper.RunAsync(() =>
        {
            var legacyRow = new MachineRowViewModel("EQP_LEGACY");
            Assert.True(legacyRow.BrowseLogCommand.CanExecute("OTP"));

            string dir = CreateTempDir();
            string otpPath = Path.Combine(dir, "OTP_1.log");
            File.WriteAllText(otpPath, BuildOtpBlock("PANEL_KEY_TEST", 1), Encoding.UTF8);
            WriteMachinesSettings(dir, ("EQP1", true, otpPath, string.Empty, string.Empty));

            var vm = CreateMainViewModel(dir);
            var tb = new TextBox { Text = otpPath };

            vm.IsRealtimeActive = true;
            Assert.False(MainWindow.TryHandleMachinesEnterKey(vm, tb));
            Assert.Empty(vm.DisplayState.AllUnits);

            using (vm.EnterBusyScope())
            {
                vm.IsRealtimeActive = false;
                Assert.False(MainWindow.TryHandleMachinesEnterKey(vm, tb));
                Assert.Empty(vm.DisplayState.AllUnits);
            }
        });
    }

    [Fact]
    public async Task HandleMachineBrowseRequestAsync_PassesThreePartLogFilter()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            string dir = CreateTempDir();
            WriteMachinesSettings(dir, ("EQP1", false, string.Empty, string.Empty, string.Empty));

            var dialogService = new ControllableDialogService { NextSelectedFile = null };
            var vm = CreateMainViewModel(dir, dialogService: dialogService);
            MachineRowViewModel row = vm.MachineRows[0];

            await ((AsyncRelayCommand)row.BrowseLogCommand).ExecuteAsync("OTP");
            Assert.Equal("Log Files (*.log)|*.log|Text Files (*.txt)|*.txt|All Files (*.*)|*.*", dialogService.LastFilter);
        });
    }

    [Fact]
    public async Task HandleMachineBrowseRequestAsync_ResetsBrowsingStateIfSetIsBrowsingThrows()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            string dir = CreateTempDir();
            WriteMachinesSettings(dir, ("EQP1", false, string.Empty, string.Empty, string.Empty));

            var dialogService = new ControllableDialogService { NextSelectedFile = null };
            var vm = CreateMainViewModel(dir, dialogService: dialogService);
            MachineRowViewModel row = vm.MachineRows[0];

            bool threwOnce = false;
            vm.PropertyChanged += (_, e) =>
            {
                if (!threwOnce && e.PropertyName == nameof(MainViewModel.CanEditMachineConfig) && !vm.CanEditMachineConfig)
                {
                    threwOnce = true;
                    throw new InvalidOperationException("Simulated binding listener failure.");
                }
            };

            Exception? escaped = await Record.ExceptionAsync(() => ((AsyncRelayCommand)row.BrowseLogCommand).ExecuteAsync("OTP"));
            Assert.Null(escaped);
            Assert.True(threwOnce);
            Assert.True(vm.CanEditMachineConfig);
            Assert.False(vm.IsBusy);
            Assert.True(row.BrowseLogCommand.CanExecute("OTP"));
        });
    }

    private sealed class ControllableDialogService : IDialogService
    {
        private int _openDialogCalls;
        private TaskCompletionSource? _pendingEntered;
        private TaskCompletionSource<string?>? _pendingResult;

        public int OpenDialogCalls => Volatile.Read(ref _openDialogCalls);
        public string? LastFilter { get; private set; }
        public string? NextSelectedFile { get; set; }

        public void ArmNextDialog(TaskCompletionSource entered, TaskCompletionSource<string?> result)
        {
            _pendingEntered = entered;
            _pendingResult = result;
        }

        public string? ShowOpenFileDialog(string title, string filter, string? initialDirectory = null)
        {
            LastFilter = filter;
            Interlocked.Increment(ref _openDialogCalls);
            if (_pendingResult is { } resultTcs && _pendingEntered is { } enteredTcs)
            {
                _pendingEntered = null;
                _pendingResult = null;
                enteredTcs.TrySetResult();

                if (!resultTcs.Task.IsCompleted)
                {
                    var dispatcher = Dispatcher.CurrentDispatcher;
                    var frame = new DispatcherFrame();
                    _ = resultTcs.Task.ContinueWith(
                        _ => dispatcher.BeginInvoke(() => frame.Continue = false),
                        CancellationToken.None,
                        TaskContinuationOptions.None,
                        TaskScheduler.Default);
                    if (!resultTcs.Task.IsCompleted)
                    {
                        Dispatcher.PushFrame(frame);
                    }
                }

                return resultTcs.Task.GetAwaiter().GetResult();
            }

            return NextSelectedFile;
        }

        public string? ShowSaveFileDialog(string title, string filter, string defaultExt, string initialFileName, string? initialDirectory = null) => null;
        public void ShowMessage(string message, string title, DialogMessageSeverity severity = DialogMessageSeverity.Information) { }
        public void ShowMesDetailDialog(
            DisplayRowViewModel item,
            IReadOnlyList<MesPanelDetailRecord> details,
            string mesLogPath,
            BackgroundMonitorService? backgroundMonitor = null,
            IReadOnlyList<CameraImageConfig>? cameraConfigs = null) { }
    }

    private sealed class SpySettingsService : ISettingsService
    {
        private readonly SettingsService _inner = new();
        private int _saveUserStateCount;

        public int SaveUserStateCount => Volatile.Read(ref _saveUserStateCount);

        public void ResetSaveCount() => Interlocked.Exchange(ref _saveUserStateCount, 0);

        public OtpSettings GetDefaultSettings() => _inner.GetDefaultSettings();
        public OtpSettings LoadSettings(string rootDir) => _inner.LoadSettings(rootDir);
        public MachineVisualStyle GetMachineVisualStyle(string? sourceName, OtpSettings? settings = null) =>
            _inner.GetMachineVisualStyle(sourceName, settings);
        public UserState LoadUserState(string rootDir) => _inner.LoadUserState(rootDir);

        public void SaveUserState(string rootDir, UserState state)
        {
            Interlocked.Increment(ref _saveUserStateCount);
            _inner.SaveUserState(rootDir, state);
        }
    }

    private sealed class ControllableCameraImageService : ICameraImageService
    {
        private readonly CameraImageService _inner = new();
        private TaskCompletionSource? _pendingEntered;
        private TaskCompletionSource<bool>? _pendingResult;
        private int _testHostReachableCalls;

        public int TestHostReachableCalls => Volatile.Read(ref _testHostReachableCalls);
        public bool? DefaultHostReachableResult { get; set; }

        public void ResetCallCount() => Interlocked.Exchange(ref _testHostReachableCalls, 0);

        public void ArmNextTestHost(TaskCompletionSource entered, TaskCompletionSource<bool> result)
        {
            _pendingEntered = entered;
            _pendingResult = result;
        }

        public Task<bool> TestHostReachableAsync(
            string? uncPath,
            int timeoutMs = 1200,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _testHostReachableCalls);
            if (_pendingResult is { } resultTcs && _pendingEntered is { } enteredTcs)
            {
                _pendingEntered = null;
                _pendingResult = null;
                enteredTcs.TrySetResult();
                return resultTcs.Task;
            }

            if (DefaultHostReachableResult.HasValue)
            {
                return Task.FromResult(DefaultHostReachableResult.Value);
            }

            return _inner.TestHostReachableAsync(uncPath, timeoutMs, cancellationToken);
        }

        public Task<string?> FindPanelImageFolderAsync(
            string rootPath,
            string panelName,
            string sideCode,
            DateTime? timestamp,
            bool skipHostCheck = false,
            CancellationToken cancellationToken = default) =>
            _inner.FindPanelImageFolderAsync(rootPath, panelName, sideCode, timestamp, skipHostCheck, cancellationToken);

        public IReadOnlyList<CameraEndpointDescriptor> GetCameraEndpoints(OtpSettings settings) =>
            _inner.GetCameraEndpoints(settings);

        public Task<IReadOnlyList<CameraHealthStatus>> CheckCameraEndpointsHealthAsync(
            IReadOnlyList<CameraEndpointDescriptor> endpoints,
            int timeoutMs = 600,
            CancellationToken cancellationToken = default) =>
            _inner.CheckCameraEndpointsHealthAsync(endpoints, timeoutMs, cancellationToken);
    }
}
