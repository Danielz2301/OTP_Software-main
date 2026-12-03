using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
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

public sealed class ShiftFilterAndMainUiP3Tests : IDisposable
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
        string dir = Path.Combine(Path.GetTempPath(), "OTP_P3_T7_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    private T Track<T>(T disposable) where T : IDisposable
    {
        _disposables.Add(disposable);
        return disposable;
    }

    private MainViewModel CreateMainViewModel(
        string rootDir,
        TimeProvider? timeProvider = null,
        IStatisticsService? statisticsService = null,
        IDialogService? dialogService = null,
        ILocalizationService? localizationService = null,
        ILogTailReaderService? logTailReaderService = null,
        TuningOptions? tuning = null)
    {
        var vm = Track(new MainViewModel(
            appRootDir: rootDir,
            dialogService: dialogService ?? new StubDialogService(),
            localizationService: localizationService ?? new LocalizationService("en"),
            statisticsService: statisticsService,
            logTailReaderService: logTailReaderService,
            tuning: tuning,
            enableHistoryPersistence: false,
            timeProvider: timeProvider));
        vm.PersistUserStateOnClose = false;
        vm.UiDispatcherOverride = WpfStaTestHelper.Dispatcher;
        return vm;
    }

    private static void WriteMachineSettings(string rootDir, string otpPath, string unloadPath = "", string mesPath = "")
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

    private static UnitRecord CreateUnit(
        int index,
        string source = "EQP1",
        string pmnt = "P1",
        string panelName = "PNL_001",
        DateTime? timestamp = null,
        IReadOnlyList<string>? errors = null,
        UnloadRecordInfo? unloadInfo = null) => new()
        {
            Index = index,
            Source = source,
            Pmnt = pmnt,
            PassCount = 1,
            TotalRuns = 1,
            PanelName = panelName,
            BluName = "BLU_1",
            Errors = errors ?? [],
            Timestamp = timestamp,
            MesResult = "OK",
            UnloadInfo = unloadInfo
        };

    [Fact]
    public async Task MainViewModel_GetActiveFilterWindow_IsSideEffectFree_AndToggleRealtimeRollsShiftForward()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            var fakeTime = new FakeTimeProvider(new DateTime(2026, 12, 2, 20, 25, 0));
            string dir = CreateTempDir();
            string otpPath = Path.Combine(dir, "OTP_1.log");
            File.WriteAllText(otpPath, string.Empty, Encoding.UTF8);
            WriteMachineSettings(dir, otpPath);

            using var vm = CreateMainViewModel(dir, timeProvider: fakeTime);
            vm.ApplyCurrentShiftFilter();
            await vm.ActiveFilterTask;

            DateTime expectedDayShiftStart = new(2026, 12, 2, 8, 30, 0);
            DateTime expectedDayShiftEnd = new DateTime(2026, 12, 2, 20, 30, 0).AddTicks(-1);
            DateTime expectedNightShiftStart = new(2026, 12, 2, 20, 30, 0);
            DateTime expectedNightShiftEnd = new DateTime(2026, 12, 3, 8, 30, 0).AddTicks(-1);

            Assert.True(vm.IsShiftFilterActive);
            Assert.Equal(expectedDayShiftStart, vm.GetActiveFilterStartTime());
            Assert.Equal(expectedDayShiftEnd, vm.GetActiveFilterEndTime());

            // Part A: With realtime active, advancing past 20:30 and calling GetActiveFilterStart/EndTime
            // MUST remain read-only so ProcessRealtimeBatch still detects rollover.
            vm.IsRealtimeActive = true;
            fakeTime.Advance(TimeSpan.FromMinutes(10)); // 20:35:00

            Assert.Equal(expectedDayShiftStart, vm.GetActiveFilterStartTime());
            Assert.Equal(expectedDayShiftEnd, vm.GetActiveFilterEndTime());

            // Part B: With realtime stopped on an expired CurrentShift preset, ToggleRealtime() rolls
            // the active shift preset forward instead of clearing it to TimePresetFilter.None.
            vm.IsRealtimeActive = false;
            vm.ToggleRealtime();
            await vm.ActiveFilterTask;

            Assert.True(vm.IsRealtimeActive);
            Assert.True(vm.IsShiftFilterActive);
            Assert.Equal(expectedNightShiftStart, vm.GetActiveFilterStartTime());
            Assert.Equal(expectedNightShiftEnd, vm.GetActiveFilterEndTime());

            // Part C: Manual time range (TimePresetFilter.None) past now is still cleared when starting realtime.
            vm.ToggleRealtime(); // stop realtime
            vm.SetTimeFilterRange(
                new DateTime(2026, 12, 1, 8, 30, 0),
                new DateTime(2026, 12, 1, 20, 0, 0));
            await vm.ActiveFilterTask;

            Assert.False(vm.IsShiftFilterActive);
            Assert.False(vm.IsTodayFilterActive);

            vm.ToggleRealtime();
            await vm.ActiveFilterTask;

            Assert.True(vm.IsRealtimeActive);
            Assert.False(vm.IsShiftFilterActive);
            Assert.Null(vm.GetActiveFilterStartTime());
            Assert.Null(vm.GetActiveFilterEndTime());
        });
    }

    [Fact]
    public async Task MainViewModel_ApiOkAndSearchApiDefectCode_ResolvesContradiction()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            using var vm = CreateMainViewModel(CreateTempDir());

            vm.SearchApiDefectCode = "D01";
            Assert.Equal("D01", vm.SearchApiDefectCode);

            // Selecting ApiOk clears SearchApiDefectCode without re-entrant loop.
            vm.SelectedApiFilter = ApiResultFilter.ApiOk;
            await vm.ActiveFilterTask;

            Assert.Equal(ApiResultFilter.ApiOk, vm.SelectedApiFilter);
            Assert.Equal(string.Empty, vm.SearchApiDefectCode);
            Assert.Equal(1, vm.ActiveAdvancedFilterCount);

            // Typing a non-empty defect code while ApiOk is active resets SelectedApiFilter to All.
            vm.SearchApiDefectCode = "D02";
            await vm.ActiveFilterTask;

            Assert.Equal("D02", vm.SearchApiDefectCode);
            Assert.Equal(ApiResultFilter.All, vm.SelectedApiFilter);
            Assert.Equal(1, vm.ActiveAdvancedFilterCount);
        });
    }

    [Fact]
    public void GuiDisplayState_FilterSig_EscapesPipeAndNormalizesDateTimeKind_WhilePreservingNumericSegments()
    {
        var specPanelPipe = new UnitFilterSpec
        {
            PanelPattern = "A|B",
            PmntPattern = "C",
            Status = UnitStatusFilter.OkOnly,
            ApiFilter = ApiResultFilter.All,
            DefectType = DefectFilterType.All
        };
        var specPmntPipe = new UnitFilterSpec
        {
            PanelPattern = "A",
            PmntPattern = "B|C",
            Status = UnitStatusFilter.OkOnly,
            ApiFilter = ApiResultFilter.All,
            DefectType = DefectFilterType.All
        };
        var specBackslash = new UnitFilterSpec
        {
            PanelPattern = "A\\",
            PmntPattern = "B",
            Status = UnitStatusFilter.OkOnly,
            ApiFilter = ApiResultFilter.All,
            DefectType = DefectFilterType.All
        };
        var specPipeTrailingEmpty = new UnitFilterSpec
        {
            PanelPattern = "A|B",
            PmntPattern = string.Empty,
            Status = UnitStatusFilter.OkOnly,
            ApiFilter = ApiResultFilter.All,
            DefectType = DefectFilterType.All
        };

        using var state1 = new GuiDisplayState();
        using var state2 = new GuiDisplayState();
        using var state3 = new GuiDisplayState();
        using var state4 = new GuiDisplayState();

        state1.Rebuild(specPanelPipe);
        state2.Rebuild(specPmntPipe);
        state3.Rebuild(specBackslash);
        state4.Rebuild(specPipeTrailingEmpty);

        Assert.NotEqual(state1.ScopeSig, state2.ScopeSig);
        Assert.NotEqual(state1.FilterSig, state2.FilterSig);
        Assert.NotEqual(state3.ScopeSig, state4.ScopeSig);
        Assert.NotEqual(state3.FilterSig, state4.FilterSig);
        Assert.NotEqual(specPanelPipe.Signature, specPmntPipe.Signature);
        Assert.NotEqual(specBackslash.Signature, specPipeTrailingEmpty.Signature);
        Assert.Contains("|2|0|0|", state1.FilterSig);

        DateTime unspecStart = new(2026, 12, 2, 8, 30, 0, DateTimeKind.Unspecified);
        DateTime localStart = new(unspecStart.Ticks, DateTimeKind.Local);
        DateTime unspecEnd = new(2026, 12, 2, 20, 30, 0, DateTimeKind.Unspecified);
        DateTime localEnd = new(unspecEnd.Ticks, DateTimeKind.Local);

        var specUnspec = new UnitFilterSpec
        {
            StartTime = unspecStart,
            EndTime = unspecEnd,
            Status = UnitStatusFilter.OkOnly
        };
        var specLocal = new UnitFilterSpec
        {
            StartTime = localStart,
            EndTime = localEnd,
            Status = UnitStatusFilter.OkOnly
        };

        using var stateUnspec = new GuiDisplayState();
        using var stateLocal = new GuiDisplayState();
        stateUnspec.Rebuild(specUnspec);
        stateLocal.Rebuild(specLocal);

        Assert.Equal(specUnspec, specLocal);
        Assert.Equal(specUnspec.GetHashCode(), specLocal.GetHashCode());
        Assert.Equal(specUnspec.Signature, specLocal.Signature);
        Assert.Equal(stateUnspec.BaseScopeSig, stateLocal.BaseScopeSig);
        Assert.Equal(stateUnspec.ScopeSig, stateLocal.ScopeSig);
        Assert.Equal(stateUnspec.FilterSig, stateLocal.FilterSig);
    }

    [Fact]
    public void AoiPresenceAndNgHelpers_AgreeOnPlaceholderDashAndNA()
    {
        var dashWithDefectCode = new UnloadRecordInfo
        {
            Machine = "EQP1",
            PanelName = "PNL_DEF",
            AoiResult = "-",
            AoiDefectCode = "D01"
        };
        var unitWithCode = CreateUnit(0, panelName: "PNL_DEF", unloadInfo: dashWithDefectCode);
        using var state = new GuiDisplayState();
        DisplayRowViewModel materializedWithCode = state.GetOrCreateDisplayRow(unitWithCode);
        var directRowWithCode = new DisplayRowViewModel
        {
            AoiResult = "-",
            AoiDefectCode = "D01"
        };

        Assert.True(GuiDisplayState.UnloadHasAoiNg(dashWithDefectCode));
        Assert.True(GuiDisplayState.UnitHasAoiNg(unitWithCode));
        Assert.True(unitWithCode.HasAoiOrUnloadData);
        Assert.True(materializedWithCode.HasAoiOrUnloadData);
        Assert.True(directRowWithCode.HasAoiOrUnloadData);

        var dashWithNA = new UnloadRecordInfo
        {
            Machine = "EQP1",
            PanelName = "PNL_NA",
            AoiResult = "-",
            AoiDefectCode = "N/A"
        };
        var unitWithNA = CreateUnit(1, panelName: "PNL_NA", unloadInfo: dashWithNA);
        DisplayRowViewModel materializedWithNA = state.GetOrCreateDisplayRow(unitWithNA);
        var directRowWithNA = new DisplayRowViewModel
        {
            AoiResult = "-",
            AoiDefectCode = "N/A"
        };

        Assert.False(GuiDisplayState.UnloadHasAoiNg(dashWithNA));
        Assert.False(GuiDisplayState.UnitHasAoiNg(unitWithNA));
        Assert.False(unitWithNA.HasAoiOrUnloadData);
        Assert.False(materializedWithNA.HasAoiOrUnloadData);
        Assert.False(directRowWithNA.HasAoiOrUnloadData);

        var okWithNA = new UnloadRecordInfo
        {
            Machine = "EQP1",
            PanelName = "PNL_OK",
            AoiResult = "OK",
            AoiDefectCode = "N/A"
        };
        var unitOk = CreateUnit(2, panelName: "PNL_OK", unloadInfo: okWithNA);
        DisplayRowViewModel materializedOk = state.GetOrCreateDisplayRow(unitOk);

        Assert.False(GuiDisplayState.UnloadHasAoiNg(okWithNA));
        Assert.True(unitOk.HasAoiOrUnloadData);
        Assert.True(materializedOk.HasAoiOrUnloadData);
    }

    [Fact]
    public void VirtualizingDisplayRowList_RefreshTotalRunsForKeys_UpdatesAllMatchingLruAndWeakRowsInOnePass()
    {
        const int count = 2_500;
        var units = new List<UnitRecord>(count);
        var passCounts = new List<int>(count);
        var consecNgs = new List<int>(count);
        var scopeTotals = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < count; i++)
        {
            string pmnt = i switch
            {
                0 or 2_499 => "P_A",
                1 => "P_B",
                _ => $"P_{i}"
            };
            var u = CreateUnit(i, pmnt: pmnt, panelName: $"PNL_{i:D4}");
            units.Add(u);
            passCounts.Add(1);
            consecNgs.Add(0);
            scopeTotals[GuiDisplayState.Key(u)] = 1;
        }

        var list = new VirtualizingDisplayRowList();
        list.Reset(units, passCounts, consecNgs, scopeTotals, settings: null);

        DisplayRowViewModel weakRowA = list[0];
        DisplayRowViewModel weakRowB = list[1];
        for (int i = 2; i < count - 1; i++)
        {
            _ = list[i];
        }
        DisplayRowViewModel lruRowA = list[count - 1];

        Assert.Equal(VirtualizingDisplayRowList.DefaultRowCacheCapacity, list.CachedRowCount);
        Assert.True(list.WeakRowCount >= 2);

        string keyA = GuiDisplayState.Key(units[0]);
        string keyB = GuiDisplayState.Key(units[1]);
        scopeTotals[keyA] = 42;
        scopeTotals[keyB] = 77;
        var dirtyKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { keyA, keyB };

        list.RefreshTotalRunsForKeys(dirtyKeys, scopeTotals);

        Assert.Equal(42, weakRowA.TotalRuns);
        Assert.Equal("01/42", weakRowA.RunDisplay);
        Assert.Equal(77, weakRowB.TotalRuns);
        Assert.Equal("01/77", weakRowB.RunDisplay);
        Assert.Equal(42, lruRowA.TotalRuns);
        Assert.Equal("01/42", lruRowA.RunDisplay);

        // Empty dirtyKeys is a safe no-op.
        list.RefreshTotalRunsForKeys(new HashSet<string>(), scopeTotals);

        GC.KeepAlive(weakRowA);
        GC.KeepAlive(weakRowB);
        GC.KeepAlive(lruRowA);
    }

    [Fact]
    public async Task MainViewModel_LanguageChange_RefreshesKpiTextFromCachedStats_AndSkips500kRescan()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            var statsSpy = new CountingStatisticsService(new StatisticsService());
            using var vm = CreateMainViewModel(CreateTempDir(), statisticsService: statsSpy);

            var baseTs = new DateTime(2026, 12, 2, 10, 0, 0);
            for (int i = 0; i < 10; i++)
            {
                vm.DisplayState.AllUnits.Add(CreateUnit(
                    i,
                    pmnt: $"P_{i}",
                    panelName: $"PNL_{i}",
                    timestamp: baseTs.AddSeconds(i),
                    errors: i == 0 ? ["XYLV"] : []));
            }

            vm.ApplyFilter();
            await vm.ActiveFilterTask;

            int callsAfterApply = statsSpy.GetUnitStatisticsCalls;
            Assert.True(callsAfterApply >= 1);
            string enTarget = vm.ShiftTargetText;
            string enAlert = vm.KpiAlertLevel;

            vm.SetLanguageCommand.Execute("vi");
            string viTarget = vm.ShiftTargetText;
            string viAlert = vm.KpiAlertLevel;
            Assert.NotEqual(enTarget, viTarget);
            Assert.NotEqual(enAlert, viAlert);
            Assert.Equal(callsAfterApply, statsSpy.GetUnitStatisticsCalls);

            vm.SetLanguageCommand.Execute("zh");
            string zhTarget = vm.ShiftTargetText;
            string zhAlert = vm.KpiAlertLevel;
            Assert.NotEqual(viTarget, zhTarget);
            Assert.NotEqual(enTarget, zhTarget);
            Assert.NotEqual(viAlert, zhAlert);
            Assert.Equal(callsAfterApply, statsSpy.GetUnitStatisticsCalls);

            // Preflight Ruling #3: clearing DisplayState must reset cached stats so language switch does not format stale counts.
            vm.DisplayState.Clear();
            vm.SetLanguageCommand.Execute("en");
            Assert.Contains("0 / 15,000", vm.ShiftTargetText, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task MainViewModel_Polling_FiltersExpiredRealtimeUnits_PrunesConsecutiveNgOnOk_AndMachineRowUses3PartFilter()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            DateTime initialLocal = new(2026, 12, 2, 10, 0, 0);
            var fakeTime = new FakeTimeProvider(initialLocal);
            string dir = CreateTempDir();
            string otpPath = Path.Combine(dir, "OTP_1.log");
            string unloadPath = Path.Combine(dir, "UnLoad_1.log");
            File.WriteAllText(otpPath, string.Empty, Encoding.UTF8);
            File.WriteAllText(unloadPath, string.Empty, Encoding.UTF8);
            WriteMachineSettings(dir, otpPath, unloadPath);

            var dialogSpy = new CapturingDialogService();
            using var vm = CreateMainViewModel(dir, timeProvider: fakeTime, dialogService: dialogSpy);

            LogTailState otpState = vm.EnsureTailStateForMachine(vm.MachineRows[0])!;
            LogTailState unloadState = vm.EnsureUnloadTailStateForMachine(vm.MachineRows[0])!;

            // 1. Expired OTP & UnLoad records (> 15 days old) are dropped BEFORE entering RAM.
            var expiredUnit = CreateUnit(0, pmnt: "P_EXP", panelName: "PNL_EXP", timestamp: initialLocal.AddDays(-20));
            var freshNg = CreateUnit(1, pmnt: "P_STREAK", panelName: "PNL_NG", timestamp: initialLocal.AddMinutes(-2), errors: ["XYLV"]);

            vm.CompleteRealtimePoll([new MachineTailReadResult(otpState, [expiredUnit, freshNg], 0, false)]);
            await vm.ActiveFilterTask;

            Assert.DoesNotContain(vm.DisplayState.AllUnits, u => u.PanelName == "PNL_EXP");
            Assert.Single(vm.DisplayState.AllUnits, u => u.PanelName == "PNL_NG");
            Assert.Equal(1, vm.UnfilteredConsecutiveNgCount);

            var expiredUnload = new UnloadRecordInfo
            {
                Machine = "EQP1",
                PanelName = "PNL_UNLOAD_EXP",
                Timestamp = initialLocal.AddDays(-20),
                AoiResult = "NG",
                AoiDefectCode = "D01"
            };
            vm.CompleteUnloadRealtimePoll([new MachineUnloadReadResult(unloadState, [expiredUnload], false)]);
            await vm.ActiveFilterTask;
            Assert.False(vm.UnloadEnrichmentStore.TryGet("EQP1", "PNL_UNLOAD_EXP", out _));

            // 2. Sending OK for the same PMNT removes the key from _unfilteredConsecutiveNg rather than storing 0.
            var freshOk = CreateUnit(2, pmnt: "P_STREAK", panelName: "PNL_OK", timestamp: initialLocal.AddMinutes(-1));
            vm.CompleteRealtimePoll([new MachineTailReadResult(otpState, [freshOk], 0, false)]);
            await vm.ActiveFilterTask;

            Assert.Equal(0, vm.UnfilteredConsecutiveNgCount);
            Assert.False(vm.TryGetUnfilteredConsecutiveNg("EQP1", "P_STREAK", out _));

            // 3. Advancing past midnight across 15 days prunes retained units, unload cache, and NG streaks.
            var secondNg = CreateUnit(3, pmnt: "P_OLD_NG", panelName: "PNL_OLD_NG", timestamp: initialLocal, errors: ["XYLV"]);
            var freshUnload = new UnloadRecordInfo
            {
                Machine = "EQP1",
                PanelName = "PNL_OLD_NG",
                Timestamp = initialLocal,
                AoiResult = "NG",
                AoiDefectCode = "D05"
            };
            vm.CompleteUnloadRealtimePoll([new MachineUnloadReadResult(unloadState, [freshUnload], false)]);
            vm.CompleteRealtimePoll([new MachineTailReadResult(otpState, [secondNg], 0, false)]);
            await vm.ActiveFilterTask;
            Assert.Equal(1, vm.UnfilteredConsecutiveNgCount);
            Assert.True(vm.UnloadEnrichmentStore.TryGet("EQP1", "PNL_OLD_NG", out _));

            fakeTime.Advance(TimeSpan.FromDays(16));
            vm.CompleteRealtimePoll([new MachineTailReadResult(otpState, [], 0, false)]);
            await vm.ActiveFilterTask;

            Assert.Empty(vm.DisplayState.AllUnits);
            Assert.Equal(0, vm.UnfilteredConsecutiveNgCount);
            Assert.False(vm.UnloadEnrichmentStore.TryGet("EQP1", "PNL_OLD_NG", out _));

            // 4. MachineRowViewModel BrowseLogCommand uses 3-part filter matching MainViewModel.
            var machineRow = new MachineRowViewModel(
                name: "EQP1",
                dialogService: dialogSpy,
                localizationService: new LocalizationService("en"));
            machineRow.BrowseLogCommand.Execute("OTP");
            Assert.Equal("Log Files (*.log)|*.log|Text Files (*.txt)|*.txt|All Files (*.*)|*.*", dialogSpy.LastFilter);
        });
    }

    [Fact]
    public async Task MainWindow_ComboRefreshPreservesSelection_AndDoubleClickReportsUiErrors()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            string dir = CreateTempDir();
            using var vm = CreateMainViewModel(dir);
            vm.SelectedApiFilter = ApiResultFilter.ApiOk;
            vm.SelectedDefectType = DefectFilterType.PowerOn;
            await vm.ActiveFilterTask;

            var cmbApi = new ComboBox();
            cmbApi.Items.Add(new ComboBoxItem { Content = "All" });
            cmbApi.Items.Add(new ComboBoxItem { Content = "API NG" });
            cmbApi.Items.Add(new ComboBoxItem { Content = "API OK" });
            cmbApi.DataContext = vm;
            cmbApi.SetBinding(ComboBox.SelectedIndexProperty, new Binding(nameof(MainViewModel.SelectedApiFilterIndex))
            {
                Mode = BindingMode.TwoWay
            });

            var cmbDefect = new ComboBox();
            cmbDefect.Items.Add(new ComboBoxItem { Content = "All" });
            cmbDefect.Items.Add(new ComboBoxItem { Content = "XYLV" });
            cmbDefect.Items.Add(new ComboBoxItem { Content = "POWERON" });
            cmbDefect.DataContext = vm;
            cmbDefect.SetBinding(ComboBox.SelectedIndexProperty, new Binding(nameof(MainViewModel.SelectedDefectTypeIndex))
            {
                Mode = BindingMode.TwoWay
            });

            Assert.Equal(2, cmbApi.SelectedIndex);
            Assert.Equal(2, cmbDefect.SelectedIndex);

            MainWindow.RefreshLocalizedFilterCombos(cmbApi, cmbDefect);

            Assert.Equal(2, cmbApi.SelectedIndex);
            Assert.Equal(2, cmbDefect.SelectedIndex);
            Assert.Equal(ApiResultFilter.ApiOk, vm.SelectedApiFilter);
            Assert.Equal(DefectFilterType.PowerOn, vm.SelectedDefectType);

            // Double-click helper catches async exceptions and forwards to ReportUnexpectedUiError.
            vm.ClipboardWriterOverride = _ => Task.FromException<bool>(new InvalidOperationException("clipboard locked"));
            var row = new DisplayRowViewModel { PanelName = "PNL_ERR" };
            var col = new DataGridTextColumn { Header = "Panel", Binding = new Binding(nameof(DisplayRowViewModel.PanelName)) };

            await MainWindow.HandleResultsMouseDoubleClickCoreAsync(vm, row, col);

            string logPath = Path.Combine(dir, "logs", "gui-error.log");
            Assert.True(File.Exists(logPath));
            string logText = File.ReadAllText(logPath);
            Assert.Contains("CopyDoubleClickedCell", logText, StringComparison.Ordinal);
            Assert.Contains("clipboard locked", logText, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task MainWindow_LanguageChangeRefreshCombos_PreservesTwoWaySelectionWithoutFilterRebuildOrRescan()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            string dir = CreateTempDir();
            var host = new StackPanel();
            var localization = new LocalizationService("en")
            {
                TargetResourcesOverride = host.Resources
            };
            Assert.True(localization.SetLanguage("en"));

            var statsSpy = new CountingStatisticsService(new StatisticsService());
            using var vm = CreateMainViewModel(
                dir,
                statisticsService: statsSpy,
                localizationService: localization);

            var baseTs = new DateTime(2026, 12, 2, 10, 0, 0);
            for (int i = 0; i < 12; i++)
            {
                bool isEscape = i % 3 == 0;
                bool isXylv = i % 3 == 1;
                vm.DisplayState.AllUnits.Add(CreateUnit(
                    i,
                    pmnt: $"P_{i}",
                    panelName: $"PNL_{i}",
                    timestamp: baseTs.AddSeconds(i),
                    errors: isXylv ? ["XYLV"] : [],
                    unloadInfo: isEscape
                        ? new UnloadRecordInfo
                        {
                            Machine = "EQP1",
                            PanelName = $"PNL_{i}",
                            AoiResult = "NG",
                            AoiDefectCode = "D01"
                        }
                        : null));
            }

            host.DataContext = vm;

            static ComboBoxItem CreateDynamicComboItem(string resourceKey)
            {
                var item = new ComboBoxItem();
                item.SetResourceReference(ContentControl.ContentProperty, resourceKey);
                return item;
            }

            var cmbApi = new ComboBox();
            cmbApi.Items.Add(CreateDynamicComboItem("Filter_ApiAll"));
            cmbApi.Items.Add(CreateDynamicComboItem("Filter_ApiNg"));
            cmbApi.Items.Add(CreateDynamicComboItem("Filter_ApiOk"));
            cmbApi.Items.Add(CreateDynamicComboItem("Filter_ApiEscape"));
            cmbApi.Items.Add(CreateDynamicComboItem("Filter_ApiAnyNg"));
            cmbApi.SetBinding(ComboBox.SelectedIndexProperty, new Binding(nameof(MainViewModel.SelectedApiFilterIndex))
            {
                Mode = BindingMode.TwoWay
            });

            var cmbDefect = new ComboBox();
            cmbDefect.Items.Add(CreateDynamicComboItem("Filter_OtpDefectAll"));
            cmbDefect.Items.Add(new ComboBoxItem { Content = "XYLV" });
            cmbDefect.Items.Add(new ComboBoxItem { Content = "POWERON" });
            cmbDefect.Items.Add(new ComboBoxItem { Content = "POWEROFF" });
            cmbDefect.Items.Add(new ComboBoxItem { Content = "FLICKER" });
            cmbDefect.SetBinding(ComboBox.SelectedIndexProperty, new Binding(nameof(MainViewModel.SelectedDefectTypeIndex))
            {
                Mode = BindingMode.TwoWay
            });

            host.Children.Add(cmbApi);
            host.Children.Add(cmbDefect);
            var win = new Window
            {
                Width = 400,
                Height = 200,
                ShowActivated = false,
                WindowStyle = WindowStyle.None,
                ShowInTaskbar = false,
                Left = -20000,
                Top = -20000,
                Content = host
            };
            win.Show();
            try
            {
                host.UpdateLayout();

                // Phase 1: EscapeOtpOkApiNg (index 3, DynamicResource Filter_ApiEscape) + DefectType All (index 0, DynamicResource Filter_OtpDefectAll).
                vm.SelectedApiFilter = ApiResultFilter.EscapeOtpOkApiNg;
                await vm.ActiveFilterTask;
                host.UpdateLayout();

                Assert.Equal(3, cmbApi.SelectedIndex);
                Assert.Equal(0, cmbDefect.SelectedIndex);
                Assert.Equal("OTP OK + API NG", ((ComboBoxItem)cmbApi.Items[3]).Content as string);
                Assert.Equal("OTP OK + API NG", cmbApi.SelectionBoxItem as string);
                Assert.Equal("All Errors", cmbDefect.SelectionBoxItem as string);

                int displayListNotifications = 0;
                vm.PropertyChanged += (_, args) =>
                {
                    if (args.PropertyName == nameof(MainViewModel.DisplayList))
                    {
                        displayListNotifications++;
                    }
                };

                int callsBeforeVi = statsSpy.GetUnitStatisticsCalls;
                string? sigBeforeVi = vm.DisplayState.State.FilterSig;
                long invalidationsBeforeVi = vm.DisplayState.ProjectionInvalidationCount;

                vm.SetLanguageCommand.Execute("vi");
                MainWindow.RefreshLocalizedFilterCombos(cmbApi, cmbDefect);
                await vm.ActiveFilterTask;
                host.UpdateLayout();

                Assert.Equal(3, cmbApi.SelectedIndex);
                Assert.Equal(0, cmbDefect.SelectedIndex);
                Assert.Equal(ApiResultFilter.EscapeOtpOkApiNg, vm.SelectedApiFilter);
                Assert.Equal(DefectFilterType.All, vm.SelectedDefectType);
                Assert.Equal("OTP OK + API NG (Lọt lỗi)", ((ComboBoxItem)cmbApi.Items[3]).Content as string);
                Assert.Equal("OTP OK + API NG (Lọt lỗi)", cmbApi.SelectionBoxItem as string);
                Assert.Equal("Tất cả lỗi", ((ComboBoxItem)cmbDefect.Items[0]).Content as string);
                Assert.Equal("Tất cả lỗi", cmbDefect.SelectionBoxItem as string);
                Assert.Equal(callsBeforeVi, statsSpy.GetUnitStatisticsCalls);
                Assert.Equal(sigBeforeVi, vm.DisplayState.State.FilterSig);
                Assert.Equal(invalidationsBeforeVi, vm.DisplayState.ProjectionInvalidationCount);
                Assert.Equal(0, displayListNotifications);

                // Phase 2: Simultaneous non-All selections on both combos (ApiNg + Xylv).
                vm.SelectedApiFilter = ApiResultFilter.ApiNg;
                vm.SelectedDefectType = DefectFilterType.Xylv;
                await vm.ActiveFilterTask;
                host.UpdateLayout();

                displayListNotifications = 0;
                int callsBeforeZh = statsSpy.GetUnitStatisticsCalls;
                string? sigBeforeZh = vm.DisplayState.State.FilterSig;
                long invalidationsBeforeZh = vm.DisplayState.ProjectionInvalidationCount;

                vm.SetLanguageCommand.Execute("zh");
                MainWindow.RefreshLocalizedFilterCombos(cmbApi, cmbDefect, vm);
                await vm.ActiveFilterTask;
                host.UpdateLayout();

                Assert.Equal(1, cmbApi.SelectedIndex);
                Assert.Equal(1, cmbDefect.SelectedIndex);
                Assert.Equal(ApiResultFilter.ApiNg, vm.SelectedApiFilter);
                Assert.Equal(DefectFilterType.Xylv, vm.SelectedDefectType);
                Assert.Equal("OTP OK + API NG (漏检)", ((ComboBoxItem)cmbApi.Items[3]).Content as string);
                Assert.Equal("全部缺陷", ((ComboBoxItem)cmbDefect.Items[0]).Content as string);
                Assert.Equal("API NG", cmbApi.SelectionBoxItem as string);
                Assert.Equal("XYLV", cmbDefect.SelectionBoxItem as string);
                Assert.Equal(callsBeforeZh, statsSpy.GetUnitStatisticsCalls);
                Assert.Equal(sigBeforeZh, vm.DisplayState.State.FilterSig);
                Assert.Equal(invalidationsBeforeZh, vm.DisplayState.ProjectionInvalidationCount);
                Assert.Equal(0, displayListNotifications);
            }
            finally
            {
                win.Close();
            }
        });
    }

    [Fact]
    public async Task MainWindow_RefreshLocalizedFilterCombos_WhenCollectionResetDropsSelection_SuppressesFilterRebuildAndRestoresSelection()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            string dir = CreateTempDir();
            var statsSpy = new CountingStatisticsService(new StatisticsService());
            using var vm = CreateMainViewModel(dir, statisticsService: statsSpy);

            var baseTs = new DateTime(2026, 12, 2, 10, 0, 0);
            for (int i = 0; i < 10; i++)
            {
                vm.DisplayState.AllUnits.Add(CreateUnit(
                    i,
                    pmnt: $"P_{i}",
                    panelName: $"PNL_{i}",
                    timestamp: baseTs.AddSeconds(i),
                    errors: i % 2 == 0 ? ["XYLV"] : [],
                    unloadInfo: new UnloadRecordInfo
                    {
                        Machine = "EQP1",
                        PanelName = $"PNL_{i}",
                        AoiResult = "NG",
                        AoiDefectCode = "D01"
                    }));
            }

            vm.SelectedApiFilter = ApiResultFilter.ApiNg;
            vm.SelectedDefectType = DefectFilterType.Xylv;
            await vm.ActiveFilterTask;

            var cmbApi = new ComboBox { DataContext = vm };
            var cmbDefect = new ComboBox { DataContext = vm };
            for (int i = 0; i < 5; i++)
            {
                cmbApi.Items.Add(new ComboBoxItem { Content = $"Api_{i}" });
                cmbDefect.Items.Add(new ComboBoxItem { Content = $"Def_{i}" });
            }

            cmbApi.SetBinding(ComboBox.SelectedIndexProperty, new Binding(nameof(MainViewModel.SelectedApiFilterIndex))
            {
                Mode = BindingMode.TwoWay
            });
            cmbDefect.SetBinding(ComboBox.SelectedIndexProperty, new Binding(nameof(MainViewModel.SelectedDefectTypeIndex))
            {
                Mode = BindingMode.TwoWay
            });

            Assert.Equal(1, cmbApi.SelectedIndex);
            Assert.Equal(1, cmbDefect.SelectedIndex);

            // Simulate a Reset path that clears SelectedIndex = -1 during Items.Refresh() before restoration.
            ((System.Collections.Specialized.INotifyCollectionChanged)cmbApi.Items).CollectionChanged += (_, args) =>
            {
                if (args.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
                {
                    cmbApi.SelectedIndex = -1;
                }
            };
            ((System.Collections.Specialized.INotifyCollectionChanged)cmbDefect.Items).CollectionChanged += (_, args) =>
            {
                if (args.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
                {
                    cmbDefect.SelectedIndex = -1;
                }
            };

            int displayListNotifications = 0;
            vm.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(MainViewModel.DisplayList))
                {
                    displayListNotifications++;
                }
            };

            int callsBefore = statsSpy.GetUnitStatisticsCalls;
            string? sigBefore = vm.DisplayState.State.FilterSig;
            long invalidationsBefore = vm.DisplayState.ProjectionInvalidationCount;

            MainWindow.RefreshLocalizedFilterCombos(cmbApi, cmbDefect);
            await vm.ActiveFilterTask;

            Assert.Equal(1, cmbApi.SelectedIndex);
            Assert.Equal(1, cmbDefect.SelectedIndex);
            Assert.Equal(ApiResultFilter.ApiNg, vm.SelectedApiFilter);
            Assert.Equal(DefectFilterType.Xylv, vm.SelectedDefectType);
            Assert.Equal(callsBefore, statsSpy.GetUnitStatisticsCalls);
            Assert.Equal(sigBefore, vm.DisplayState.State.FilterSig);
            Assert.Equal(invalidationsBefore, vm.DisplayState.ProjectionInvalidationCount);
            Assert.Equal(0, displayListNotifications);
        });
    }

    [Fact]
    public async Task MainWindow_HandleResultsMouseDoubleClickCoreAsync_WhenHeaderToStringThrows_ReportsUiError()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            string dir = CreateTempDir();
            using var vm = CreateMainViewModel(dir);
            var row = new DisplayRowViewModel { PanelName = "PNL_HDR_ERR" };
            var col = new DataGridTextColumn
            {
                Header = new ThrowingHeaderObject(),
                Binding = new Binding(nameof(DisplayRowViewModel.PanelName))
            };

            await MainWindow.HandleResultsMouseDoubleClickCoreAsync(vm, row, col);

            string logPath = Path.Combine(dir, "logs", "gui-error.log");
            Assert.True(File.Exists(logPath));
            string logText = File.ReadAllText(logPath);
            Assert.Contains("CopyDoubleClickedCell", logText, StringComparison.Ordinal);
            Assert.Contains("Simulated header ToString failure", logText, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task LoadLogsAsync_WhenSetupThrowsBeforeReadPhase_ResetsIsLoadingLogsAndBusy()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            string dir = CreateTempDir();
            string otpPath = Path.Combine(dir, "OTP_1.log");
            File.WriteAllText(otpPath, string.Empty, Encoding.UTF8);
            WriteMachineSettings(dir, otpPath);

            var throwingTail = new ThrowOnceOnCreateTailService(new LogTailReaderService());
            using var vm = CreateMainViewModel(dir, logTailReaderService: throwingTail);

            await vm.LoadLogsAsync();

            Assert.False(vm.IsBusy);

            // If _isLoadingLogs leaked true, CompleteRealtimePoll would silently discard incoming units.
            LogTailState tailState = vm.EnsureTailStateForMachine(vm.MachineRows[0])!;
            var fresh = CreateUnit(0, pmnt: "P1", panelName: "PNL_AFTER_FAIL", timestamp: DateTime.Now);
            vm.CompleteRealtimePoll([new MachineTailReadResult(tailState, [fresh], 0, false)]);
            await vm.ActiveFilterTask;

            Assert.Single(vm.DisplayState.AllUnits, u => u.PanelName == "PNL_AFTER_FAIL");
        });
    }

    [Fact]
    public async Task CopyDoubleClickedCellAsync_WhenDisposedDuringWrite_SkipsStatusMutation()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            using var vm = CreateMainViewModel(CreateTempDir());
            vm.SetStatus("Initial", "#38BDF8");
            var writeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseWrite = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            vm.ClipboardWriterOverride = async _ =>
            {
                writeStarted.TrySetResult();
                return await releaseWrite.Task.ConfigureAwait(false);
            };

            var row = new DisplayRowViewModel { PanelName = "PNL_COPY" };
            Task copyTask = vm.CopyDoubleClickedCellAsync(row, nameof(DisplayRowViewModel.PanelName), "Panel");
            await writeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            vm.Dispose();
            releaseWrite.TrySetResult(true);
            await copyTask.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal("Initial", vm.StatusIndicatorText);
        });
    }

    [Fact]
    public async Task MainViewModel_StoppedAcrossMidnight_AndSlidingWindowTrim_PruneConsecutiveNgAndUnloadStore()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            DateTime initialLocal = new(2026, 12, 2, 10, 0, 0);
            var fakeTime = new FakeTimeProvider(initialLocal);
            string dir = CreateTempDir();
            string otpPath = Path.Combine(dir, "OTP_1.log");
            string unloadPath = Path.Combine(dir, "UnLoad_1.log");
            File.WriteAllText(otpPath, string.Empty, Encoding.UTF8);
            File.WriteAllText(unloadPath, string.Empty, Encoding.UTF8);
            WriteMachineSettings(dir, otpPath, unloadPath);

            var tuning = new TuningOptions
            {
                MaxRetainedUnits = 3,
                SlidingWindowTrimBatch = 1
            };
            using var vm = CreateMainViewModel(dir, timeProvider: fakeTime, tuning: tuning);

            LogTailState otpState = vm.EnsureTailStateForMachine(vm.MachineRows[0])!;
            LogTailState unloadState = vm.EnsureUnloadTailStateForMachine(vm.MachineRows[0])!;

            // Seed 4 units + 4 unload records so InvokeSlidingWindowTrim trims oldest 2 units.
            var units = new List<UnitRecord>();
            var unloads = new List<UnloadRecordInfo>();
            for (int i = 0; i < 4; i++)
            {
                DateTime ts = initialLocal.AddMinutes(i * 10);
                units.Add(CreateUnit(
                    i,
                    pmnt: $"P_{i}",
                    panelName: $"PNL_{i}",
                    timestamp: ts,
                    errors: ["XYLV"]));
                unloads.Add(new UnloadRecordInfo
                {
                    Machine = "EQP1",
                    PanelName = $"PNL_{i}",
                    Timestamp = ts,
                    AoiResult = "NG",
                    AoiDefectCode = "D01"
                });
            }

            vm.CompleteUnloadRealtimePoll([new MachineUnloadReadResult(unloadState, unloads, false)]);
            vm.CompleteRealtimePoll([new MachineTailReadResult(otpState, units, 0, false)]);
            await vm.ActiveFilterTask;

            // Trimmed oldest 2 units (PNL_0, PNL_1) -> their NG streaks and UnLoad entries must also be trimmed!
            Assert.Equal(2, vm.DisplayState.AllUnits.Count);
            Assert.Equal(2, vm.UnfilteredConsecutiveNgCount);
            Assert.False(vm.TryGetUnfilteredConsecutiveNg("EQP1", "P_0", out _));
            Assert.False(vm.TryGetUnfilteredConsecutiveNg("EQP1", "P_1", out _));
            Assert.True(vm.TryGetUnfilteredConsecutiveNg("EQP1", "P_2", out _));
            Assert.False(vm.UnloadEnrichmentStore.TryGet("EQP1", "PNL_0", out _));
            Assert.True(vm.UnloadEnrichmentStore.TryGet("EQP1", "PNL_2", out _));

            // Now cross midnight by 16 days with realtime stopped (via ToggleRealtime / ApplyFilter).
            fakeTime.Advance(TimeSpan.FromDays(16));
            vm.ApplyFilter();
            await vm.ActiveFilterTask;

            Assert.Empty(vm.DisplayState.AllUnits);
            Assert.Equal(0, vm.UnfilteredConsecutiveNgCount);
            Assert.False(vm.UnloadEnrichmentStore.TryGet("EQP1", "PNL_2", out _));
        });
    }

    private sealed class FakeTimeProvider(DateTime initialLocal) : TimeProvider
    {
        private DateTimeOffset _utcNow = new(DateTime.SpecifyKind(initialLocal, DateTimeKind.Utc), TimeSpan.Zero);

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }

    private sealed class CountingStatisticsService(IStatisticsService inner) : IStatisticsService
    {
        public int GetUnitStatisticsCalls { get; private set; }

        public UnitStatisticsResult GetUnitStatistics(
            IReadOnlyList<UnitRecord> units,
            UnitStatusFilter filterStatus = UnitStatusFilter.All,
            int consecutiveNgThreshold = 3)
        {
            GetUnitStatisticsCalls++;
            return inner.GetUnitStatistics(units, filterStatus, consecutiveNgThreshold);
        }

        public UnitStatisticsResult GetUnitStatistics(
            IReadOnlyList<UnitRecord> units,
            UnitStatusFilter filterStatus,
            int consecutiveNgThreshold,
            UnitFilterSpec? displayFilter)
        {
            GetUnitStatisticsCalls++;
            return inner.GetUnitStatistics(units, filterStatus, consecutiveNgThreshold, displayFilter);
        }

        public UnitStatisticsResult GetUnitStatistics(
            IReadOnlyList<UnitRecord> units,
            UnitStatusFilter filterStatus,
            int consecutiveNgThreshold,
            UnitFilterSpec? displayFilter,
            IReadOnlyList<UnitRecord>? streakSourceUnits)
        {
            GetUnitStatisticsCalls++;
            return inner.GetUnitStatistics(units, filterStatus, consecutiveNgThreshold, displayFilter, streakSourceUnits);
        }

        public ErrorChartData GetErrorChartData(
            IReadOnlyList<UnitRecord> units,
            PmntGroupFilter groupFilter = PmntGroupFilter.All,
            DefectFilterType defectFilter = DefectFilterType.All) =>
            inner.GetErrorChartData(units, groupFilter, defectFilter);

        public ParetoChartData GetParetoChartData(
            IReadOnlyList<UnitRecord> units,
            PmntGroupFilter groupFilter = PmntGroupFilter.All,
            DefectFilterType defectFilter = DefectFilterType.All,
            int topN = 10) =>
            inner.GetParetoChartData(units, groupFilter, defectFilter, topN);

        public HourlyTrendData GetHourlyTrendData(
            IReadOnlyList<UnitRecord> units,
            int dayShiftStartHour = 8,
            int nightShiftStartHour = 20) =>
            inner.GetHourlyTrendData(units, dayShiftStartHour, nightShiftStartHour);

        public HourlyTrendData GetHourlyTrendData(
            IReadOnlyList<UnitRecord> units,
            int dayShiftStartHour,
            int dayShiftStartMinute,
            int nightShiftStartHour,
            int nightShiftStartMinute) =>
            inner.GetHourlyTrendData(units, dayShiftStartHour, dayShiftStartMinute, nightShiftStartHour, nightShiftStartMinute);

        public HourlyTrendData GetHourlyTrendData(
            IReadOnlyList<UnitRecord> units,
            int dayShiftStartHour,
            int dayShiftStartMinute,
            int nightShiftStartHour,
            int nightShiftStartMinute,
            PmntGroupFilter groupFilter) =>
            inner.GetHourlyTrendData(units, dayShiftStartHour, dayShiftStartMinute, nightShiftStartHour, nightShiftStartMinute, groupFilter);

        public SpcMetrics ComputeSpcMetrics(
            ReadOnlySpan<double> values,
            double? lsl = null,
            double? usl = null,
            bool useSampleStdDev = true) =>
            inner.ComputeSpcMetrics(values, lsl, usl, useSampleStdDev);

        public double[] ExtractMesParameterValues(
            IReadOnlyList<MesPanelDetailRecord> mesRecords,
            string parameterName) =>
            inner.ExtractMesParameterValues(mesRecords, parameterName);

        public double[] ExtractMesParameterValues(
            IReadOnlyList<string> otpDefectValues,
            string parameterName) =>
            inner.ExtractMesParameterValues(otpDefectValues, parameterName);

        public SpcHistogramData GetSpcHistogramData(
            ReadOnlySpan<double> values,
            string parameterName = "White_Lv",
            double? lsl = null,
            double? usl = null,
            int binCount = 0) =>
            inner.GetSpcHistogramData(values, parameterName, lsl, usl, binCount);

        public SpcHistogramData GetSpcHistogramData(
            IReadOnlyList<double> values,
            string parameterName = "White_Lv",
            double? lsl = null,
            double? usl = null,
            int binCount = 0) =>
            inner.GetSpcHistogramData(values, parameterName, lsl, usl, binCount);

        public SpcHistogramData GetSpcHistogramData(
            IReadOnlyList<MesPanelDetailRecord> mesRecords,
            string parameterName = "White_Lv",
            double? lsl = null,
            double? usl = null,
            int binCount = 0) =>
            inner.GetSpcHistogramData(mesRecords, parameterName, lsl, usl, binCount);

        public SpcHistogramData GetSpcHistogramData(
            IReadOnlyList<UnitRecord> units,
            string parameterName = "White_Lv",
            IReadOnlyList<MesPanelDetailRecord>? mesRecords = null,
            double? lsl = null,
            double? usl = null,
            int binCount = 0) =>
            inner.GetSpcHistogramData(units, parameterName, mesRecords, lsl, usl, binCount);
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

    private sealed class CapturingDialogService : IDialogService
    {
        public string? LastFilter { get; private set; }

        public string? ShowOpenFileDialog(string title, string filter, string? initialDirectory = null)
        {
            LastFilter = filter;
            return null;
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

    private sealed class ThrowOnceOnCreateTailService(ILogTailReaderService inner) : ILogTailReaderService
    {
        private int _calls;

        public LogTailState CreateTailState(string path, string source = "")
        {
            if (Interlocked.Increment(ref _calls) == 1)
                throw new InvalidOperationException("Simulated tail state initialization failure");

            return inner.CreateTailState(path, source);
        }

        public void ReadLogTailLines(LogTailState state, List<string> lines, bool skipExisting = false, long maxBytes = 0, bool enableRolloverDrain = true) =>
            inner.ReadLogTailLines(state, lines, skipExisting, maxBytes, enableRolloverDrain);

        public void ConvertLogLinesToUnits(LogTailState state, IReadOnlyList<string> lines, List<UnitRecord> units) =>
            inner.ConvertLogLinesToUnits(state, lines, units);

        public int ReadLogTailUnits(LogTailState state, List<UnitRecord> units, bool skipExisting = false, long maxBytes = 0, CancellationToken cancellationToken = default) =>
            inner.ReadLogTailUnits(state, units, skipExisting, maxBytes, cancellationToken);

        public void ReadLogUnitsFromFile(LogTailState state, List<UnitRecord> units, long chunkBytes = 16 * 1024 * 1024, DateTime? startTime = null, DateTime? endTime = null, Action? onProgress = null, CancellationToken cancellationToken = default) =>
            inner.ReadLogUnitsFromFile(state, units, chunkBytes, startTime, endTime, onProgress, cancellationToken);
    }

    private sealed class ThrowingHeaderObject
    {
        public override string ToString() => throw new InvalidOperationException("Simulated header ToString failure");
    }
}
