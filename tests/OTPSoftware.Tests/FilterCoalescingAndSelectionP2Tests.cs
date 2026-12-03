using System.Collections.Specialized;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using OTPSoftware.App;
using OTPSoftware.App.Interfaces;
using OTPSoftware.App.Services;
using OTPSoftware.App.ViewModels;
using OTPSoftware.Core.Display;
using OTPSoftware.Core.Models;
using Xunit;

namespace OTPSoftware.Tests;

public sealed class FilterCoalescingAndSelectionP2Tests : IDisposable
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
        string dir = Path.Combine(Path.GetTempPath(), "OTP_P2_T5_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    private T Track<T>(T disposable) where T : IDisposable
    {
        _disposables.Add(disposable);
        return disposable;
    }

    private MainViewModel CreateMainViewModel(string rootDir, TimeProvider? timeProvider = null)
    {
        var vm = Track(new MainViewModel(
            appRootDir: rootDir,
            dialogService: new StubDialogService(),
            localizationService: new LocalizationService("en"),
            enableHistoryPersistence: false,
            timeProvider: timeProvider));
        vm.PersistUserStateOnClose = false;
        vm.UiDispatcherOverride = WpfStaTestHelper.Dispatcher;
        return vm;
    }

    private static void WriteMachineSettings(string rootDir, string otpPath, string unloadPath, string mesPath)
    {
        string configDir = Path.Combine(rootDir, "config");
        Directory.CreateDirectory(configDir);
        var payload = new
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
        };
        File.WriteAllText(
            Path.Combine(configDir, "settings.json"),
            JsonSerializer.Serialize(payload),
            Encoding.UTF8);
    }

    private static string BuildOtpBlock(string panelName, DateTime ts)
    {
        string stamp = ts.ToString("yyyy-MM-dd HH:mm:ss");
        return
            $"[{stamp}.000] [GovionLogger.cpp:100] START***\r\n" +
            $"[{stamp}.100] [GovionLogger.cpp:101] PANELNAME:{panelName}\r\n" +
            $"[{stamp}.200] [GovionLogger.cpp:102] END***\r\n";
    }

    private static string BuildUnloadLine(string panelName, DateTime ts, string aoiResult, string defectCode = "")
    {
        string stamp = ts.ToString("yyyy-MM-dd HH:mm:ss.fff");
        return
            $"[{stamp}] Send UI information:{{\"panelName\":\"{panelName}\"," +
            $"\"otp\":{{\"totalTime\":105.0}}," +
            $"\"aoi\":{{\"result\":\"{aoiResult}\",\"defectCode\":\"{defectCode}\"}}}}\r\n";
    }

    private static UnitRecord CreateUnit(
        int index,
        string source = "EQP1",
        string pmnt = "PMNT-01",
        string panelName = "PANEL_001",
        DateTime? timestamp = null,
        IReadOnlyList<string>? errors = null,
        UnloadRecordInfo? unloadInfo = null) => new()
        {
            Index = index,
            Source = source,
            Pmnt = pmnt,
            PanelName = panelName,
            PassCount = errors is { Count: > 0 } ? 0 : 1,
            TotalRuns = 1,
            Errors = errors ?? [],
            Timestamp = timestamp ?? new DateTime(2026, 12, 1, 8, 0, 0).AddSeconds(index),
            UnloadInfo = unloadInfo
        };

    private static List<UnitRecord> CreateUnits(int count, bool includeMixedNg = true)
    {
        var list = new List<UnitRecord>(count);
        var baseTs = new DateTime(2026, 12, 1, 8, 0, 0);
        for (int i = 0; i < count; i++)
        {
            IReadOnlyList<string>? errors = includeMixedNg && i % 5 == 0 ? ["XYLV"] : null;
            list.Add(CreateUnit(
                index: i,
                source: "EQP1",
                pmnt: $"PMNT-{i % 10:D2}",
                panelName: $"PANEL_{i:D5}",
                timestamp: baseTs.AddSeconds(i),
                errors: errors));
        }

        return list;
    }

    [Fact]
    public async Task ProcessUnloadRealtimeBatch_WhenApiNgFilterActiveAndEnrichedUnitIsAoiOk_DoesNotInvalidateShownProjectionOrTriggerRebuild()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            string dir = CreateTempDir();
            string otpPath = Path.Combine(dir, "OTP_1.log");
            string unloadPath = Path.Combine(dir, "UnLoad_1.log");
            string mesPath = Path.Combine(dir, "MES_1.log");

            DateTime baseTs = new(2026, 12, 1, 8, 0, 0);
            const int totalUnits = 5_100;
            var otpSb = new StringBuilder(totalUnits * 110);
            for (int i = 0; i < totalUnits; i++)
            {
                otpSb.Append(BuildOtpBlock($"PANEL_{i:D5}", baseTs.AddSeconds(i)));
            }
            File.WriteAllText(otpPath, otpSb.ToString(), Encoding.UTF8);
            File.WriteAllText(unloadPath, BuildUnloadLine("PANEL_00000", baseTs, "NG", "D01"), Encoding.UTF8);
            WriteMachineSettings(dir, otpPath, unloadPath, mesPath);

            using var vm = CreateMainViewModel(dir);
            await vm.LoadLogsAsync();
            await vm.ActiveFilterTask;

            Assert.Equal(totalUnits, vm.DisplayState.AllUnits.Count);

            LogTailState unloadTailState = vm.EnsureUnloadTailStateForMachine(vm.MachineRows[0])!;
            // Prime tail state offset to current EOF so subsequent appends are incremental realtime reads.
            IReadOnlyList<MachineUnloadReadResult> primeResults =
                await vm.BackgroundMonitor.PollUnloadTailAsync([unloadTailState], timeoutSec: 5);
            if (primeResults.Count > 0)
            {
                vm.CompleteUnloadRealtimePoll(primeResults);
                await vm.ActiveFilterTask;
            }

            vm.SelectedApiFilter = ApiResultFilter.ApiNg;
            await vm.ActiveFilterTask;

            string? filterSigBefore = vm.DisplayState.FilterSig;
            Assert.NotNull(filterSigBefore);
            Assert.Single(vm.DisplayList);
            Assert.Equal("PANEL_00000", vm.DisplayList[0].PanelName);

            int resetCount = 0;
            vm.DisplayList.CollectionChanged += (_, e) =>
            {
                if (e.Action == NotifyCollectionChangedAction.Reset)
                {
                    resetCount++;
                }
            };

            // Enrich 5 previously un-enriched units with AOI OK -> none match ApiNg before or after.
            var okUnloadSb = new StringBuilder();
            for (int i = 5_095; i < 5_100; i++)
            {
                okUnloadSb.Append(BuildUnloadLine($"PANEL_{i:D5}", baseTs.AddSeconds(i), "OK"));
            }
            File.AppendAllText(unloadPath, okUnloadSb.ToString(), Encoding.UTF8);

            IReadOnlyList<MachineUnloadReadResult> okResults =
                await vm.BackgroundMonitor.PollUnloadTailAsync([unloadTailState], timeoutSec: 5);
            vm.CompleteUnloadRealtimePoll(okResults);
            await vm.ActiveFilterTask;

            for (int i = 5_095; i < 5_100; i++)
            {
                Assert.Equal("OK", vm.DisplayState.AllUnits[i].AoiResult);
            }
            Assert.Equal(filterSigBefore, vm.DisplayState.FilterSig);
            Assert.Equal(0, resetCount);
            Assert.Single(vm.DisplayList);

            // Now enrich 1 unit with AOI NG -> match state transitions (false -> true) so rebuild MUST trigger.
            File.AppendAllText(unloadPath, BuildUnloadLine("PANEL_05094", baseTs.AddSeconds(5_094), "NG", "D09"), Encoding.UTF8);
            IReadOnlyList<MachineUnloadReadResult> ngResults =
                await vm.BackgroundMonitor.PollUnloadTailAsync([unloadTailState], timeoutSec: 5);
            vm.CompleteUnloadRealtimePoll(ngResults);
            await vm.ActiveFilterTask;

            Assert.True(resetCount >= 1, $"Expected DisplayList Reset after AOI NG enrichment, got {resetCount}.");
            Assert.Equal(2, vm.DisplayList.Count);
            Assert.Contains(vm.DisplayState.ShownUnits, u => u.PanelName == "PANEL_05094");
        });
    }

    [Fact]
    public async Task ProcessUnloadRealtimeBatch_WhenEnrichedUnitIsOutOfActiveScope_DoesNotInvalidateShownProjection()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            string dir = CreateTempDir();
            string otp1 = Path.Combine(dir, "OTP_1.log");
            string unload1 = Path.Combine(dir, "UnLoad_1.log");
            string mes1 = Path.Combine(dir, "MES_1.log");
            string otp2 = Path.Combine(dir, "OTP_2.log");
            string unload2 = Path.Combine(dir, "UnLoad_2.log");
            string mes2 = Path.Combine(dir, "MES_2.log");

            DateTime baseTs = new(2026, 12, 1, 8, 0, 0);
            File.WriteAllText(otp1, BuildOtpBlock("P_EQP1", baseTs), Encoding.UTF8);
            File.WriteAllText(otp2, BuildOtpBlock("P_EQP2", baseTs.AddSeconds(1)), Encoding.UTF8);
            File.WriteAllText(unload1, string.Empty, Encoding.UTF8);
            File.WriteAllText(unload2, string.Empty, Encoding.UTF8);

            Directory.CreateDirectory(Path.Combine(dir, "config"));
            var payload = new
            {
                machines = new[]
                {
                    new { name = "EQP1", enabled = true, logPath = otp1, unloadLogPath = unload1, mesLogPath = mes1, images = Array.Empty<object>() },
                    new { name = "EQP2", enabled = true, logPath = otp2, unloadLogPath = unload2, mesLogPath = mes2, images = Array.Empty<object>() }
                }
            };
            File.WriteAllText(Path.Combine(dir, "config", "settings.json"), JsonSerializer.Serialize(payload), Encoding.UTF8);

            using var vm = CreateMainViewModel(dir);
            await vm.LoadLogsAsync();
            await vm.ActiveFilterTask;

            LogTailState eqp2UnloadState = vm.EnsureUnloadTailStateForMachine(vm.MachineRows[1])!;
            var prime = await vm.BackgroundMonitor.PollUnloadTailAsync([eqp2UnloadState], timeoutSec: 5);
            if (prime.Count > 0)
            {
                vm.CompleteUnloadRealtimePoll(prime);
                await vm.ActiveFilterTask;
            }

            // Filter to EQP1 only + ApiNg.
            vm.SelectedSourceIndex = 1;
            vm.SelectedApiFilter = ApiResultFilter.ApiNg;
            await vm.ActiveFilterTask;

            string? filterSigBefore = vm.DisplayState.FilterSig;
            Assert.NotNull(filterSigBefore);
            Assert.Empty(vm.DisplayList);

            int resetCount = 0;
            vm.DisplayList.CollectionChanged += (_, e) =>
            {
                if (e.Action == NotifyCollectionChangedAction.Reset)
                    resetCount++;
            };

            // Enrich EQP2 (out of active EQP1 scope) with AOI NG -> must NOT invalidate EQP1's projection.
            File.AppendAllText(unload2, BuildUnloadLine("P_EQP2", baseTs.AddSeconds(1), "NG", "D02"), Encoding.UTF8);
            var ngResults = await vm.BackgroundMonitor.PollUnloadTailAsync([eqp2UnloadState], timeoutSec: 5);
            vm.CompleteUnloadRealtimePoll(ngResults);
            await vm.ActiveFilterTask;

            Assert.Equal("NG", vm.DisplayState.AllUnits.Single(u => u.PanelName == "P_EQP2").AoiResult);
            Assert.Equal(filterSigBefore, vm.DisplayState.FilterSig);
            Assert.Equal(0, resetCount);
            Assert.Empty(vm.DisplayList);
        });
    }

    [Fact]
    public async Task ProcessUnloadRealtimeBatch_AcrossShiftBoundary_DoesNotSwallowPresetRollover()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            var fakeTime = new FakeTimeProvider(new DateTime(2026, 12, 2, 8, 25, 0));
            string dir = CreateTempDir();
            string otpPath = Path.Combine(dir, "OTP_1.log");
            string unloadPath = Path.Combine(dir, "UnLoad_1.log");
            string mesPath = Path.Combine(dir, "MES_1.log");

            DateTime nightTs = new(2026, 12, 2, 8, 20, 0);
            File.WriteAllText(
                otpPath,
                BuildOtpBlock("PANEL_NIGHT_OK", nightTs) + BuildOtpBlock("PANEL_NIGHT_NG", nightTs.AddSeconds(10)),
                Encoding.UTF8);
            File.WriteAllText(unloadPath, BuildUnloadLine("PANEL_NIGHT_NG", nightTs.AddSeconds(10), "NG", "D03"), Encoding.UTF8);
            WriteMachineSettings(dir, otpPath, unloadPath, mesPath);

            using var vm = CreateMainViewModel(dir, fakeTime);
            await vm.LoadLogsAsync();
            await vm.ActiveFilterTask;

            LogTailState otpTailState = vm.EnsureTailStateForMachine(vm.MachineRows[0])!;
            LogTailState unloadTailState = vm.EnsureUnloadTailStateForMachine(vm.MachineRows[0])!;

            // Prime both tail states to current EOF before crossing the shift boundary.
            var primeOtp = await vm.BackgroundMonitor.PollMachinesTailAsync([otpTailState], timeoutSec: 5);
            if (primeOtp.Count > 0)
            {
                vm.CompleteRealtimePoll(primeOtp);
                await vm.ActiveFilterTask;
            }
            var primeUnload = await vm.BackgroundMonitor.PollUnloadTailAsync([unloadTailState], timeoutSec: 5);
            if (primeUnload.Count > 0)
            {
                vm.CompleteUnloadRealtimePoll(primeUnload);
                await vm.ActiveFilterTask;
            }

            // Activate CurrentShift (night shift: 2026-12-01 20:30 -> < 2026-12-02 08:30) and ApiNg filter + realtime mode.
            vm.ApplyCurrentShiftFilter();
            vm.SelectedApiFilter = ApiResultFilter.ApiNg;
            vm.IsRealtimeActive = true;
            await vm.ActiveFilterTask;

            Assert.True(vm.IsShiftFilterActive);
            Assert.Equal(2, vm.DisplayState.ScopeUnits.Count);
            Assert.Single(vm.DisplayList);
            DateTime expectedOldShiftStart = new(2026, 12, 1, 20, 30, 0);
            DateTime expectedNewShiftStart = new(2026, 12, 2, 8, 30, 0);
            Assert.Equal(expectedOldShiftStart, vm.BuildFilterSpec(rollActivePreset: false).Spec.StartTime);

            // Advance past 08:30 shift boundary into the new day shift.
            fakeTime.Advance(TimeSpan.FromMinutes(6)); // 08:31:00

            // Enrich PANEL_NIGHT_OK with AOI OK (does not match ApiNg -> anyFilterMatchChanged == false).
            File.AppendAllText(unloadPath, BuildUnloadLine("PANEL_NIGHT_OK", nightTs, "OK"), Encoding.UTF8);
            var unloadResults = await vm.BackgroundMonitor.PollUnloadTailAsync([unloadTailState], timeoutSec: 5);
            vm.CompleteUnloadRealtimePoll(unloadResults);
            await vm.ActiveFilterTask;

            // UnLoad batch must have enriched the unit WITHOUT mutating _activeFilterStart/_activeFilterEnd.
            Assert.Equal("OK", vm.DisplayState.AllUnits.Single(u => u.PanelName == "PANEL_NIGHT_OK").AoiResult);
            Assert.Equal(expectedOldShiftStart, vm.BuildFilterSpec(rollActivePreset: false).Spec.StartTime);
            Assert.Equal(2, vm.DisplayState.ScopeUnits.Count);

            // Now an OTP poll arrives with 0 new blocks: ProcessRealtimeBatch MUST detect shift rollover and rebuild.
            var emptyOtpPoll = await vm.BackgroundMonitor.PollMachinesTailAsync([otpTailState], timeoutSec: 5);
            Assert.Single(emptyOtpPoll);
            Assert.Empty(emptyOtpPoll[0].Units);
            vm.CompleteRealtimePoll(emptyOtpPoll);
            await vm.ActiveFilterTask;

            Assert.Equal(expectedNewShiftStart, vm.BuildFilterSpec(rollActivePreset: false).Spec.StartTime);
            Assert.Empty(vm.DisplayState.ScopeUnits);
            Assert.Empty(vm.DisplayList);
        });
    }

    [Fact]
    public async Task ApplyFilter_SameSpecArrivingWhileOffloadedRebuildInFlight_CoalescesInsteadOfCancelling()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            using var vm = CreateMainViewModel(CreateTempDir());
            vm.DisplayState.AllUnits.AddRange(CreateUnits(5_500, includeMixedNg: true));
            vm.ApplyFilter();
            await vm.ActiveFilterTask;

            int computeCount = 0;
            int firstFinishedNormally = 0;
            var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            vm.BeforeOffloadedFilterComputeForTest = () =>
            {
                int call = Interlocked.Increment(ref computeCount);
                if (call == 1)
                {
                    firstStarted.TrySetResult();
                    if (!releaseFirst.Task.Wait(TimeSpan.FromSeconds(10)))
                    {
                        throw new TimeoutException("Timed out waiting to release rebuild #1.");
                    }
                    Interlocked.Exchange(ref firstFinishedNormally, 1);
                }
            };

            // Start offloaded rebuild #1 with specA (NgOnly).
            vm.SelectedStatusIndex = 1;
            Task inFlightTask = vm.ActiveFilterTask;
            await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // Fire 5 trailing ApplyFilter() bursts with the same specA while rebuild #1 is in flight,
            // including new NG units and a shown-projection invalidation so a coalesced trailing pass is required.
            for (int wave = 0; wave < 5; wave++)
            {
                int idx = vm.DisplayState.AllUnits.Count;
                vm.DisplayState.AllUnits.Add(CreateUnit(
                    index: idx,
                    panelName: $"TRAILING_NG_{wave}",
                    timestamp: new DateTime(2026, 12, 1, 10, 0, 0).AddSeconds(wave),
                    errors: ["XYLV"]));

                if (wave == 2)
                {
                    vm.DisplayState.InvalidateShownProjection();
                }

                vm.ApplyFilter();
                Assert.Same(inFlightTask, vm.ActiveFilterTask);
            }

            releaseFirst.TrySetResult();
            await vm.ActiveFilterTask.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(1, Volatile.Read(ref firstFinishedNormally));
            Assert.InRange(Volatile.Read(ref computeCount), 1, 2);
            for (int wave = 0; wave < 5; wave++)
            {
                Assert.Contains(vm.DisplayState.ShownUnits, u => u.PanelName == $"TRAILING_NG_{wave}");
            }
            Assert.All(vm.DisplayState.ShownUnits, u => Assert.True(u.IsNg));
        });
    }

    [Fact]
    public async Task ApplyFilter_SameSpecWithAppendedUnitsOnly_CatchesUpIncrementallyWithSingleCompute()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            using var vm = CreateMainViewModel(CreateTempDir());
            vm.DisplayState.AllUnits.AddRange(CreateUnits(5_500, includeMixedNg: true));
            vm.ApplyFilter();
            await vm.ActiveFilterTask;

            int computeCount = 0;
            var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            vm.BeforeOffloadedFilterComputeForTest = () =>
            {
                if (Interlocked.Increment(ref computeCount) == 1)
                {
                    firstStarted.TrySetResult();
                    releaseFirst.Task.Wait(TimeSpan.FromSeconds(10));
                }
            };

            vm.SelectedStatusIndex = 1; // NgOnly
            Task inFlight = vm.ActiveFilterTask;
            await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

            for (int wave = 0; wave < 5; wave++)
            {
                vm.DisplayState.AllUnits.Add(CreateUnit(
                    index: vm.DisplayState.AllUnits.Count,
                    panelName: $"INCR_NG_{wave}",
                    timestamp: new DateTime(2026, 12, 1, 10, 0, 0).AddSeconds(wave),
                    errors: ["XYLV"]));
                vm.ApplyFilter();
                Assert.Same(inFlight, vm.ActiveFilterTask);
            }

            releaseFirst.TrySetResult();
            await vm.ActiveFilterTask.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(1, Volatile.Read(ref computeCount));
            for (int wave = 0; wave < 5; wave++)
            {
                Assert.Contains(vm.DisplayState.ShownUnits, u => u.PanelName == $"INCR_NG_{wave}");
            }
        });
    }

    [Fact]
    public async Task ApplyFilter_DifferentSpecArrivingWhileOffloadedRebuildInFlight_CancelsStaleRebuildAndAppliesLatestSpec()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            using var vm = CreateMainViewModel(CreateTempDir());
            vm.DisplayState.AllUnits.AddRange(CreateUnits(5_500, includeMixedNg: true));
            vm.ApplyFilter();
            await vm.ActiveFilterTask;

            int resetCount = 0;
            vm.DisplayList.CollectionChanged += (_, e) =>
            {
                if (e.Action == NotifyCollectionChangedAction.Reset)
                {
                    resetCount++;
                }
            };

            int computeCount = 0;
            var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            vm.BeforeOffloadedFilterComputeForTest = () =>
            {
                int call = Interlocked.Increment(ref computeCount);
                if (call == 1)
                {
                    firstStarted.TrySetResult();
                    releaseFirst.Task.Wait(TimeSpan.FromSeconds(10));
                }
            };

            // Start offloaded rebuild #1 with specA (NgOnly).
            vm.SelectedStatusIndex = 1;
            await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // User switches to specB (OkOnly) while specA is in flight -> cancels specA and runs specB.
            vm.SelectedStatusIndex = 2;
            Task latestTask = vm.ActiveFilterTask;
            releaseFirst.TrySetResult();

            await latestTask.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(1, resetCount);
            Assert.Equal(4_400, vm.DisplayState.ShownUnits.Count);
            Assert.All(vm.DisplayState.ShownUnits, u => Assert.False(u.IsNg));
            Assert.Contains("|2|0|0|", vm.DisplayState.FilterSig);
        });
    }

    [Fact]
    public async Task DataGridSelectionRestore_AcrossDisplayListReset_PreservesSurvivingSelectedRowsAndClearsFilteredOutOnes()
    {
        await WpfStaTestHelper.RunAsync(() =>
        {
            var units = CreateUnits(2_500, includeMixedNg: false);
            var survive1 = CreateUnit(10, panelName: "SURVIVE_1", errors: null);
            var filteredOut = CreateUnit(20, panelName: "FILTERED_OUT", errors: ["XYLV"]);
            var survive2 = CreateUnit(30, panelName: "SURVIVE_2", errors: null);
            var deepSurvive = CreateUnit(2_000, panelName: "DEEP_SURVIVE", errors: null);
            units[10] = survive1;
            units[20] = filteredOut;
            units[30] = survive2;
            units[2_000] = deepSurvive;

            using var state = new GuiDisplayState();
            using var displayVm = new DisplayStateViewModel(state);
            state.AllUnits.AddRange(units);
            var initialSpec = new UnitFilterSpec { Status = UnitStatusFilter.All };
            state.Rebuild(initialSpec);

            // Verify DisplayStateViewModel forwards CreateReusableFilterCache cleanly.
            var reusable = displayVm.CreateReusableFilterCache(initialSpec);
            Assert.NotNull(reusable);
            Assert.Equal(2_500, reusable.SourceUnitCount);

            var dg = new DataGrid
            {
                ItemsSource = displayVm.DisplayList,
                SelectionMode = DataGridSelectionMode.Extended,
                AutoGenerateColumns = false,
                CanUserAddRows = false,
                CanUserDeleteRows = false,
                CanUserSortColumns = false,
                IsReadOnly = true,
                EnableRowVirtualization = true,
                Height = 320,
                Width = 480
            };

            var rowSurvive1 = displayVm.DisplayList[10];
            var rowFilteredOut = displayVm.DisplayList[20];
            var rowSurvive2 = displayVm.DisplayList[30];

            dg.SelectedItem = rowSurvive2;
            dg.SelectedItems.Add(rowSurvive1);
            dg.SelectedItems.Add(rowFilteredOut);
            Assert.Equal(3, dg.SelectedItems.Count);
            Assert.Same(rowSurvive2, dg.SelectedItem);

            var capturedUnits = new List<UnitRecord>();
            UnitRecord? primaryUnit = null;
            int beforeResetCount = 0;

            displayVm.BeforeDisplayListReset += (_, _) =>
            {
                beforeResetCount++;
                MainWindow.CaptureSelectedUnits(dg, vm: null, capturedUnits, out primaryUnit);
                dg.SelectedItems.Clear();
                dg.SelectedItem = null;
            };

            // Trigger Reset filtering out NG rows (rowFilteredOut is removed, rowSurvive1 & rowSurvive2 survive).
            state.Rebuild(new UnitFilterSpec { Status = UnitStatusFilter.OkOnly });

            Assert.Equal(1, beforeResetCount);
            Assert.Equal(3, capturedUnits.Count);
            Assert.True(
                displayVm.DisplayList.CachedRowCount <= 1,
                $"Expected Reset not to materialize rows when selection is cleared before Reset, got {displayVm.DisplayList.CachedRowCount}.");

            // First verify ResolveSurvivedRows directly materializes ONLY the 2 surviving rows (zero non-selected rows).
            int cachedBeforeResolve = displayVm.DisplayList.CachedRowCount;
            var directResolved = MainWindow.ResolveSurvivedRows(displayVm.DisplayList, capturedUnits, maxRestore: 256);
            Assert.Equal(2, directResolved.Count);
            Assert.Equal(cachedBeforeResolve + 2, displayVm.DisplayList.CachedRowCount);

            // Verify maxRestore cap is respected.
            var cappedResolved = MainWindow.ResolveSurvivedRows(displayVm.DisplayList, capturedUnits, maxRestore: 1);
            Assert.Single(cappedResolved);

            var survivedRows = MainWindow.RestoreSelectionAfterReset(
                dg,
                displayVm.DisplayList,
                capturedUnits,
                primaryUnit);

            Assert.Equal(2, survivedRows.Count);
            Assert.Equal(2, dg.SelectedItems.Count);

            var selectedUnits = dg.SelectedItems.Cast<DisplayRowViewModel>().Select(r => r.SourceUnit).ToList();
            Assert.Contains(selectedUnits, u => ReferenceEquals(u, survive1));
            Assert.Contains(selectedUnits, u => ReferenceEquals(u, survive2));
            Assert.DoesNotContain(selectedUnits, u => ReferenceEquals(u, filteredOut));

            var selectedPrimary = Assert.IsType<DisplayRowViewModel>(dg.SelectedItem);
            Assert.Same(survive2, selectedPrimary.SourceUnit);
            Assert.True(
                displayVm.DisplayList.CachedRowCount <= 32,
                $"Expected minimal materialization across 2,499-row DataGrid reset, got CachedRowCount={displayVm.DisplayList.CachedRowCount}.");

            // Also verify fallback when primary SelectedItem itself is filtered out: first surviving row becomes SelectedItem.
            var fallbackPrimaryRows = MainWindow.RestoreSelectionAfterReset(
                dg,
                displayVm.DisplayList,
                [filteredOut, survive1, survive2],
                previousPrimaryUnit: filteredOut);
            Assert.Equal(2, fallbackPrimaryRows.Count);
            Assert.Same(survive1, Assert.IsType<DisplayRowViewModel>(dg.SelectedItem).SourceUnit);
            Assert.Equal(2, dg.SelectedItems.Count);

            // Also verify deep single-row restore at index 1,999 materializes only that single row after Reset.
            state.Rebuild(new UnitFilterSpec { Status = UnitStatusFilter.OkOnly });
            int cachedAfterDeepReset = displayVm.DisplayList.CachedRowCount;
            var deepRestored = MainWindow.RestoreSelectionAfterReset(
                dg,
                displayVm.DisplayList,
                [deepSurvive],
                previousPrimaryUnit: deepSurvive);
            Assert.Single(deepRestored);
            Assert.Same(deepSurvive, Assert.IsType<DisplayRowViewModel>(dg.SelectedItem).SourceUnit);
            Assert.Equal(cachedAfterDeepReset + 1, displayVm.DisplayList.CachedRowCount);
        });
    }

    [Fact]
    public async Task ApplyFilter_SameSpecWhenInFlightFlagStillSetWithCompletedTask_RunsFreshRebuild()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            using var vm = CreateMainViewModel(CreateTempDir());
            vm.DisplayState.AllUnits.AddRange(CreateUnits(5_500, includeMixedNg: true));
            vm.ApplyFilter();
            await vm.ActiveFilterTask;

            int computeCount = 0;
            vm.BeforeOffloadedFilterComputeForTest = () =>
            {
                if (Interlocked.Increment(ref computeCount) == 1)
                {
                    throw new InvalidOperationException("Simulated offloaded filter compute error.");
                }
            };

            vm.SelectedStatusIndex = 1; // NgOnly -> launches offloaded rebuild #1
            Task firstTask = vm.ActiveFilterTask;

            // Wait on firstTask WITHOUT pumping Dispatcher so the DataBind ClearInFlightFilterStateIfGen
            // callback queued by RunOffloadedFilterRebuildAsync's finally block has NOT run yet.
            Assert.True(firstTask.Wait(TimeSpan.FromSeconds(5)));
            Assert.True(firstTask.IsCompleted);

            vm.DisplayState.AllUnits.Add(CreateUnit(
                index: vm.DisplayState.AllUnits.Count,
                panelName: "POST_DEAD_TASK_NG",
                timestamp: new DateTime(2026, 12, 1, 11, 0, 0),
                errors: ["XYLV"]));

            vm.ApplyFilter();
            Task secondTask = vm.ActiveFilterTask;

            Assert.NotSame(firstTask, secondTask);
            await secondTask.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(2, Volatile.Read(ref computeCount));
            Assert.Contains(vm.DisplayState.ShownUnits, u => u.PanelName == "POST_DEAD_TASK_NG");
        });
    }

    [Fact]
    public async Task ResolveIndicesOfUnits_And_ResolveSurvivedRows_PreserveOrderWithoutMaterializingUnmatchedRows()
    {
        await WpfStaTestHelper.RunAsync(() =>
        {
            var units = CreateUnits(2_500, includeMixedNg: false);
            var targetLast = CreateUnit(2_400, panelName: "TARGET_LAST");
            var targetMid = CreateUnit(1_200, panelName: "TARGET_MID");
            var targetFirst = CreateUnit(50, panelName: "TARGET_FIRST");
            var filteredOut = CreateUnit(999, panelName: "NOT_IN_LIST", errors: ["XYLV"]);
            units[2_400] = targetLast;
            units[1_200] = targetMid;
            units[50] = targetFirst;

            using var state = new GuiDisplayState();
            state.AllUnits.AddRange(units);
            state.Rebuild(new UnitFilterSpec { Status = UnitStatusFilter.All });

            VirtualizingDisplayRowList displayList = state.DisplayList;
            Assert.Equal(0, displayList.CachedRowCount);

            Assert.Empty(displayList.ResolveIndicesOfUnits([]));
            Assert.Equal([1_200], displayList.ResolveIndicesOfUnits([targetMid]));
            Assert.Empty(displayList.ResolveIndicesOfUnits([filteredOut]));

            UnitRecord[] targets = [targetLast, filteredOut, targetMid, targetFirst, targetMid];
            IReadOnlyList<int> indices = displayList.ResolveIndicesOfUnits(targets);
            Assert.Equal([2_400, 1_200, 50], indices);
            Assert.Equal(0, displayList.CachedRowCount);

            IReadOnlyList<DisplayRowViewModel> survived = MainWindow.ResolveSurvivedRows(displayList, targets);
            Assert.Equal(3, survived.Count);
            Assert.Same(targetLast, survived[0].SourceUnit);
            Assert.Same(targetMid, survived[1].SourceUnit);
            Assert.Same(targetFirst, survived[2].SourceUnit);
            Assert.Equal(survived.Count, displayList.CachedRowCount);

            // Reset to clear LRU cache and verify maxRestore only materializes capped rows.
            state.Rebuild(new UnitFilterSpec { Status = UnitStatusFilter.All });
            Assert.Equal(0, displayList.CachedRowCount);
            IReadOnlyList<DisplayRowViewModel> capped = MainWindow.ResolveSurvivedRows(displayList, targets, maxRestore: 2);
            Assert.Equal(2, capped.Count);
            Assert.Same(targetLast, capped[0].SourceUnit);
            Assert.Same(targetMid, capped[1].SourceUnit);
            Assert.Equal(2, displayList.CachedRowCount);
        });
    }

    private sealed class FakeTimeProvider(DateTime initialLocal) : TimeProvider
    {
        private DateTimeOffset _utcNow = new(DateTime.SpecifyKind(initialLocal, DateTimeKind.Utc), TimeSpan.Zero);

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }

    private sealed class StubDialogService : IDialogService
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
    }
}
