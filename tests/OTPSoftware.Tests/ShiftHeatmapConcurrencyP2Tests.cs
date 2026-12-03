using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Threading;
using OTPSoftware.App.Services;
using OTPSoftware.App.ViewModels;
using OTPSoftware.Core.Display;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;
using OTPSoftware.Core.Services;
using Xunit;

namespace OTPSoftware.Tests;

public sealed class ShiftHeatmapConcurrencyP2Tests
{
    [Fact]
    public async Task ShiftHeatmapRebuild_ConcurrentPopulateUnloadFieldsOnUiThread_NeverCausesTornReadOrPass1Pass2Mismatch()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            const int totalPanels = 600;
            const int twoHitPanels = 150;

            var rows = new List<DisplayRowViewModel>(totalPanels);
            var mutableDefectLists = new List<List<AoiDefectPoint>>(totalPanels);
            DateTime baseTime = new(2026, 12, 1, 8, 0, 0);

            for (int i = 0; i < totalPanels; i++)
            {
                var defects = new List<AoiDefectPoint>
                {
                    new()
                    {
                        NormX = 0.26f,
                        NormY = 0.25f,
                        CameraName = "Cam1",
                        DefectCode = "BrightDot",
                        PicName = "W255"
                    }
                };
                if (i < twoHitPanels)
                {
                    defects.Add(new AoiDefectPoint
                    {
                        NormX = 0.26f,
                        NormY = 0.25f,
                        CameraName = "Cam1",
                        DefectCode = "BrightDot",
                        PicName = "W255"
                    });
                }

                mutableDefectLists.Add(defects);
                rows.Add(new DisplayRowViewModel
                {
                    PanelName = $"PANEL_CONC_{i:D3}",
                    Source = "M1",
                    AoiWorkStation = "WS1",
                    IsNG = true,
                    IsAoiNg = true,
                    AoiResult = "NG",
                    AoiDefectCode = "BrightDot",
                    AoiAbnormalKind = AoiAbnormalKind.None,
                    Timestamp = baseTime.AddSeconds(i),
                    AoiDefects = defects
                });
            }

            using var vm = new ShiftHeatmapViewModel(
                [],
                new AoiDefectDictionaryService(),
                new LocalizationService("en"),
                uiDispatcher: WpfStaTestHelper.Dispatcher);

            await vm.ActiveRebuildTask;

            using var pass1Completed = new ManualResetEventSlim(false);
            using var allowPass2 = new ManualResetEventSlim(false);
            int hookInvocations = 0;

            vm.BeforePass2InRebuildForTest = () =>
            {
                Interlocked.Increment(ref hookInvocations);
                pass1Completed.Set();
                Assert.True(allowPass2.Wait(TimeSpan.FromSeconds(5)));
            };

            vm.UpdateScopeItems(rows);

            await Task.Run(() => Assert.True(pass1Completed.Wait(TimeSpan.FromSeconds(5))));

            // Mutate all 600 DisplayRowViewModel instances on UI thread via PopulateUnloadFields
            // AND mutate original List<AoiDefectPoint> instances between Pass 1 and Pass 2.
            for (int cycle = 0; cycle < 3; cycle++)
            {
                for (int i = 0; i < totalPanels; i++)
                {
                    var mutatedKind = i % 2 == 0
                        ? AoiAbnormalKind.PicAbnormal
                        : AoiAbnormalKind.AlgAbnormal;

                    var mutatedUnit = new UnitRecord
                    {
                        Source = "M1",
                        PanelName = rows[i].PanelName,
                        Timestamp = rows[i].Timestamp,
                        UnloadInfo = new UnloadRecordInfo
                        {
                            Machine = "M1",
                            PanelName = rows[i].PanelName,
                            AoiResult = "NG",
                            AoiDefectCode = mutatedKind == AoiAbnormalKind.PicAbnormal ? "MFFFO" : "MFPTN",
                            AoiWorkStation = $"WS_MUTATED_{cycle}",
                            AoiAbnormalKind = mutatedKind,
                            AoiDefects = []
                        }
                    };

                    GuiDisplayState.PopulateUnloadFields(rows[i], mutatedUnit);

                    if (cycle == 0)
                    {
                        mutableDefectLists[i].Clear();
                        mutableDefectLists[i].Add(new AoiDefectPoint
                        {
                            NormX = 0.90f,
                            NormY = 0.90f,
                            CameraName = "CamMutated",
                            DefectCode = "BlackDot",
                            PicName = "B0"
                        });
                    }
                }
            }

            allowPass2.Set();

            await vm.ActiveRebuildTask;
            await PumpDispatcherAsync();

            Assert.Equal(1, Volatile.Read(ref hookInvocations));
            Assert.Equal(totalPanels, vm.HeatmapResult.PlottedPanels);
            Assert.Equal(totalPanels + twoHitPanels, vm.HeatmapResult.TotalPlottedDefects);
            Assert.Equal(0, vm.HeatmapResult.PicAbnormalCount);
            Assert.Equal(0, vm.HeatmapResult.AlgAbnormalCount);
            Assert.Equal(new[] { "WS1" }, vm.HeatmapResult.WorkStations);

            Assert.Equal(totalPanels, vm.TotalMatchedHotspotPanels);
            Assert.Equal(AoiSpatialHeatmapBuilder.DefaultTopPanelsMaxCount, vm.MatchedHotspotPanels.Count);
            Assert.All(vm.MatchedHotspotPanels.Take(twoHitPanels), hit => Assert.Equal(2, hit.HitsInRegion));
            Assert.All(vm.MatchedHotspotPanels.Skip(twoHitPanels), hit => Assert.Equal(1, hit.HitsInRegion));
            Assert.All(vm.MatchedHotspotPanels, hit => Assert.Equal("BrightDot", hit.TopDefectCode));
        });
    }

    [Fact]
    public async Task FilterPanelsByCellAndRegion_CapsAt200Panels_AndSpatialFilterChipDisplaysTrueTotal()
    {
        var builder = new AoiSpatialHeatmapBuilder(new AoiDefectDictionaryService());
        DateTime baseTime = new(2026, 12, 1, 9, 0, 0);
        var panels350 = new List<DisplayRowViewModel>(350);

        for (int i = 0; i < 350; i++)
        {
            panels350.Add(CreateNgPanel(
                panelName: $"PANEL_CAP_{i:D3}",
                machine: "M1",
                workStation: "WS1",
                camera: "Cam1",
                defectCode: "BrightDot",
                picName: "W255",
                timestamp: baseTime.AddSeconds(i),
                normX: 0.26f,
                normY: 0.25f));
        }

        // Core builder APIs default to 200 cap while *WithTotal reports true total (350).
        var cellHits = builder.FilterPanelsByCell(panels350, null, targetCol: 8, targetRow: 4);
        Assert.Equal(200, cellHits.Count);

        var regionRect = new NormalizedRect(0.24, 0.22, 0.29, 0.28);
        var regionHits = builder.FilterPanelsByRegion(panels350, null, regionRect);
        Assert.Equal(200, regionHits.Count);

        AoiHeatmapPanelMatchResult cellMatch = builder.FilterPanelsByCellWithTotal(panels350, null, targetCol: 8, targetRow: 4);
        Assert.Equal(200, cellMatch.Hits.Count);
        Assert.Equal(350, cellMatch.TotalMatchedPanels);

        AoiHeatmapPanelMatchResult regionMatch = builder.FilterPanelsByRegionWithTotal(panels350, null, regionRect);
        Assert.Equal(200, regionMatch.Hits.Count);
        Assert.Equal(350, regionMatch.TotalMatchedPanels);

        await WpfStaTestHelper.RunAsync(async () =>
        {
            using var vm = new ShiftHeatmapViewModel(
                panels350,
                new AoiDefectDictionaryService(),
                new LocalizationService("en"),
                uiDispatcher: WpfStaTestHelper.Dispatcher);

            await vm.ActiveRebuildTask;

            Assert.Equal(200, vm.MatchedHotspotPanels.Count);
            Assert.Equal(350, vm.TotalMatchedHotspotPanels);

            var targetCell = vm.HeatmapResult.Cells.Single(c => c.Col == 8 && c.Row == 4);
            Assert.Equal(350, targetCell.PanelCount);

            vm.SelectHeatmapCellCommand.Execute(targetCell);
            await vm.ActiveRebuildTask;

            Assert.Equal(200, vm.MatchedHotspotPanels.Count);
            Assert.Equal(350, vm.TotalMatchedHotspotPanels);
            Assert.Contains("350", vm.SpatialFilterChipText);
            Assert.Contains("200", vm.SpatialFilterChipText);
            Assert.Contains("top 200", vm.SpatialFilterChipText);

            vm.SelectHeatmapRegionCommand.Execute(regionRect);
            await vm.ActiveRebuildTask;

            Assert.Equal(200, vm.MatchedHotspotPanels.Count);
            Assert.Equal(350, vm.TotalMatchedHotspotPanels);
            Assert.Contains("350", vm.SpatialFilterChipText);
            Assert.Contains("200", vm.SpatialFilterChipText);

            // When matched count <= 200 (45 panels), SpatialFilterChipText uses uncapped format without "(top ...)".
            vm.UpdateScopeItems(panels350.Take(45).ToArray());
            await vm.ActiveRebuildTask;

            var cell45 = vm.HeatmapResult.Cells.Single(c => c.Col == 8 && c.Row == 4);
            vm.SelectHeatmapCellCommand.Execute(cell45);
            await vm.ActiveRebuildTask;

            Assert.Equal(45, vm.MatchedHotspotPanels.Count);
            Assert.Equal(45, vm.TotalMatchedHotspotPanels);
            Assert.Contains("45 NG", vm.SpatialFilterChipText);
            Assert.DoesNotContain("top", vm.SpatialFilterChipText, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public async Task SelectHeatmapCellRegionAndClear_Over500Items_RunOffloadedOnActiveRebuildTask_AndAbnormalBadgeIsO1()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            var dictionary = new MachineSpecificAbnormalDictionary();
            DateTime baseTime = new(2026, 12, 1, 10, 0, 0);
            var scopeList = new List<DisplayRowViewModel>(553);

            for (int i = 0; i < 550; i++)
            {
                scopeList.Add(CreateNgPanel(
                    panelName: $"PANEL_OFFLOAD_{i:D3}",
                    machine: "M_NORMAL",
                    workStation: "WS1",
                    camera: "Cam1",
                    defectCode: "BrightDot",
                    picName: "W255",
                    timestamp: baseTime.AddSeconds(i),
                    normX: i < 250 ? 0.26f : 0.75f,
                    normY: i < 250 ? 0.25f : 0.75f));
            }

            scopeList.Add(CreateAbnormalPanel("PANEL_PIC_1", "M_PIC", AoiAbnormalKind.PicAbnormal, "PIC_M1", baseTime.AddMinutes(10)));
            scopeList.Add(CreateAbnormalPanel("PANEL_PIC_2", "M_PIC", AoiAbnormalKind.PicAbnormal, "PIC_M1", baseTime.AddMinutes(11)));
            scopeList.Add(CreateAbnormalPanel("PANEL_ALG_1", "M_ALG", AoiAbnormalKind.AlgAbnormal, "ALG_M2", baseTime.AddMinutes(12)));

            using var vm = new ShiftHeatmapViewModel(
                scopeList,
                dictionary,
                new LocalizationService("en"),
                uiDispatcher: WpfStaTestHelper.Dispatcher);

            await vm.ActiveRebuildTask;

            Assert.Equal("M_PIC", vm.HeatmapResult.SinglePicAbnormalMachine);
            Assert.Equal("M_ALG", vm.HeatmapResult.SingleAlgAbnormalMachine);
            Assert.Contains("PIC_M1: 2", vm.AbnormalBadgeText);
            Assert.Contains("ALG_M2: 1", vm.AbnormalBadgeText);

            // Mutate original backing list and abnormal rows without rebuilding: AbnormalBadgeText stays O(1) from HeatmapResult.
            var snapshotBackup = scopeList.ToArray();
            scopeList[^1].Source = "OTHER_MACHINE";
            scopeList[^1].AoiAbnormalKind = AoiAbnormalKind.None;
            scopeList.Clear();

            Assert.Contains("PIC_M1: 2", vm.AbnormalBadgeText);
            Assert.Contains("ALG_M2: 1", vm.AbnormalBadgeText);

            // Verify multi-machine PicAbnormal sets SinglePicAbnormalMachine = null and falls back to default abnormal code.
            var multiMachineAbnormal = new[]
            {
                CreateAbnormalPanel("PANEL_PIC_A", "M_PIC", AoiAbnormalKind.PicAbnormal, "PIC_M1", baseTime.AddMinutes(13)),
                CreateAbnormalPanel("PANEL_PIC_B", "M_OTHER", AoiAbnormalKind.PicAbnormal, "MFFFO", baseTime.AddMinutes(14))
            };
            vm.UpdateScopeItems(multiMachineAbnormal);
            await vm.ActiveRebuildTask;

            Assert.Null(vm.HeatmapResult.SinglePicAbnormalMachine);
            Assert.Contains("MFFFO: 2", vm.AbnormalBadgeText);

            // Also verify AoiHeatmapPanelSnapshot.FromRow defensively snapshots mutable List<AoiDefectPoint> into an array.
            var mutableList = new List<AoiDefectPoint> { new() { NormX = 0.25f, NormY = 0.25f, DefectCode = "BrightDot" } };
            var sourceRow = new DisplayRowViewModel { PanelName = "SNAP_TEST", Source = "M1", AoiDefects = mutableList };
            var rowSnapshot = AoiHeatmapPanelSnapshot.FromRow(sourceRow);
            mutableList.Clear();
            Assert.IsType<AoiDefectPoint[]>(rowSnapshot.AoiDefects);
            Assert.Single(rowSnapshot.AoiDefects);

            // Restore clean list > 500 items for offloaded drill-down checks.
            vm.UpdateScopeItems(snapshotBackup[..550]);
            await vm.ActiveRebuildTask;

            var targetCell = vm.HeatmapResult.Cells.Single(c => c.Col == 8 && c.Row == 4);
            Task previousTask = vm.ActiveRebuildTask;

            vm.SelectHeatmapCellCommand.Execute(targetCell);
            Task cellTask = vm.ActiveRebuildTask;
            Assert.NotSame(Task.CompletedTask, cellTask);
            Assert.NotSame(previousTask, cellTask);
            Assert.Null(vm.ActiveSpatialRegion);

            await cellTask;
            Assert.Equal(targetCell.NormalizedBounds, vm.ActiveSpatialRegion);
            Assert.True(vm.HasSpatialFilter);
            Assert.Equal(200, vm.MatchedHotspotPanels.Count);
            Assert.Equal(250, vm.TotalMatchedHotspotPanels);

            var region = new NormalizedRect(0.70, 0.70, 0.80, 0.80);
            vm.SelectHeatmapRegionCommand.Execute(region);
            Task regionTask = vm.ActiveRebuildTask;
            Assert.NotSame(Task.CompletedTask, regionTask);
            Assert.NotSame(cellTask, regionTask);
            Assert.Equal(targetCell.NormalizedBounds, vm.ActiveSpatialRegion);

            await regionTask;
            Assert.Equal(region, vm.ActiveSpatialRegion);
            Assert.Equal(200, vm.MatchedHotspotPanels.Count);
            Assert.Equal(300, vm.TotalMatchedHotspotPanels);

            vm.ClearSpatialFilterCommand.Execute(null);
            Task clearTask = vm.ActiveRebuildTask;
            Assert.NotSame(Task.CompletedTask, clearTask);
            Assert.NotSame(regionTask, clearTask);
            Assert.True(vm.HasSpatialFilter);

            await clearTask;
            Assert.False(vm.HasSpatialFilter);
            Assert.Null(vm.ActiveSpatialRegion);
            Assert.Equal(200, vm.MatchedHotspotPanels.Count);
            Assert.Equal(550, vm.TotalMatchedHotspotPanels);

            // Verify rapid cell selection followed immediately by a pending rebuild preserves the selected spatial region.
            vm.SelectHeatmapCellCommand.Execute(targetCell);
            vm.SortMode = AoiHeatmapSortMode.Latest;
            await vm.ActiveRebuildTask;

            Assert.Equal(targetCell.NormalizedBounds, vm.ActiveSpatialRegion);
            Assert.Equal(250, vm.TotalMatchedHotspotPanels);

            // Verify cell selection arriving while a full rebuild is in-flight keeps both rebuild and selected cell applied.
            vm.SortMode = AoiHeatmapSortMode.MostHits;
            vm.SelectHeatmapRegionCommand.Execute(region);
            await vm.ActiveRebuildTask;

            Assert.Equal(region, vm.ActiveSpatialRegion);
            Assert.Equal(AoiHeatmapSortMode.MostHits, vm.SortMode);
            Assert.Equal(300, vm.TotalMatchedHotspotPanels);
        });
    }

    [Fact]
    public async Task AsyncRebuild_WhenUserSelectsNewPanelMidFlight_PreservesNewSelectionInsteadOfStalePreviousRow()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            var (initialBatch, panelA, panelB) = CreateMidFlightSelectionBatch();

            using var vm = new ShiftHeatmapViewModel(
                initialBatch,
                new AoiDefectDictionaryService(),
                new LocalizationService("en"),
                uiDispatcher: WpfStaTestHelper.Dispatcher);

            await vm.ActiveRebuildTask;
            await PumpDispatcherAsync();

            var dataGrid = CreateBoundHotspotDataGrid(vm);
            await PumpDispatcherAsync();

            Assert.Same(panelA, vm.SelectedHotspotPanel?.Row);
            Assert.Same(vm.SelectedHotspotPanel, dataGrid.SelectedItem);

            // 1. Real WPF DataGrid TwoWay binding case: DataGrid pushes SelectedHotspotPanel = null when MatchedHotspotPanels replaces.
            await RunMidFlightSelectionSwitchAsync(vm, initialBatch, panelA, panelB, () =>
            {
                var rowB = vm.MatchedHotspotPanels.Single(r => ReferenceEquals(r.Row, panelB));
                dataGrid.SelectedItem = rowB;
                Assert.Same(panelB, vm.SelectedHotspotPanel?.Row);
            });
            await PumpDispatcherAsync();

            Assert.Same(panelB, vm.SelectedHotspotPanel?.Row);
            Assert.Same(vm.SelectedHotspotPanel, dataGrid.SelectedItem);

            // 2. Simulated TwoWay binding reset without DataGrid, and plain VM without reset listener.
            dataGrid.DataContext = null;
            BindingOperations.ClearAllBindings(dataGrid);

            await RunMidFlightSelectionSwitchAsync(vm, initialBatch, panelB, panelA, () =>
            {
                vm.SelectedHotspotPanel = vm.MatchedHotspotPanels.Single(r => ReferenceEquals(r.Row, panelA));
            });
            Assert.Same(panelA, vm.SelectedHotspotPanel?.Row);

            PropertyChangedEventHandler simulatedTwoWayReset = (_, e) =>
            {
                if (string.Equals(e.PropertyName, nameof(ShiftHeatmapViewModel.MatchedHotspotPanels), StringComparison.Ordinal))
                {
                    vm.SelectedHotspotPanel = null;
                }
            };
            vm.PropertyChanged += simulatedTwoWayReset;
            try
            {
                await RunMidFlightSelectionSwitchAsync(vm, initialBatch, panelA, panelB, () =>
                {
                    vm.SelectedHotspotPanel = vm.MatchedHotspotPanels.Single(r => ReferenceEquals(r.Row, panelB));
                });
                Assert.Same(panelB, vm.SelectedHotspotPanel?.Row);
            }
            finally
            {
                vm.PropertyChanged -= simulatedTwoWayReset;
            }
        });
    }

    private static async Task RunMidFlightSelectionSwitchAsync(
        ShiftHeatmapViewModel vm,
        IReadOnlyList<DisplayRowViewModel> scopeItems,
        DisplayRowViewModel expectedInitialSelection,
        DisplayRowViewModel newMidFlightSelection,
        Action selectNewPanelOnUi)
    {
        Assert.Same(expectedInitialSelection, vm.SelectedHotspotPanel?.Row);

        using var pass1Entered = new ManualResetEventSlim(false);
        using var allowPass2 = new ManualResetEventSlim(false);

        vm.BeforePass2InRebuildForTest = () =>
        {
            pass1Entered.Set();
            Assert.True(allowPass2.Wait(TimeSpan.FromSeconds(5)));
        };

        try
        {
            vm.UpdateScopeItems([.. scopeItems]);

            await Task.Run(() => Assert.True(pass1Entered.Wait(TimeSpan.FromSeconds(5))));

            selectNewPanelOnUi();
            Assert.Same(newMidFlightSelection, vm.SelectedHotspotPanel?.Row);

            allowPass2.Set();
            await vm.ActiveRebuildTask;
            await PumpDispatcherAsync();
        }
        finally
        {
            vm.BeforePass2InRebuildForTest = null;
        }
    }

    private static (List<DisplayRowViewModel> Batch, DisplayRowViewModel PanelA, DisplayRowViewModel PanelB) CreateMidFlightSelectionBatch()
    {
        DateTime baseTime = new(2026, 12, 1, 11, 0, 0);
        var panelA = CreateNgPanelWithHits("PANEL_A", hits: 4, baseTime.AddSeconds(1));
        var panelB = CreateNgPanelWithHits("PANEL_B", hits: 3, baseTime.AddSeconds(2));

        var batch = new List<DisplayRowViewModel>(550) { panelA, panelB };
        for (int i = 2; i < 550; i++)
        {
            batch.Add(CreateNgPanelWithHits($"PANEL_OTHER_{i:D3}", hits: 1, baseTime.AddSeconds(i + 10)));
        }

        return (batch, panelA, panelB);
    }

    private static DataGrid CreateBoundHotspotDataGrid(ShiftHeatmapViewModel vm)
    {
        var dataGrid = new DataGrid
        {
            SelectionMode = DataGridSelectionMode.Single,
            AutoGenerateColumns = false
        };
        dataGrid.SetBinding(ItemsControl.ItemsSourceProperty, new Binding(nameof(ShiftHeatmapViewModel.MatchedHotspotPanels)));
        dataGrid.SetBinding(Selector.SelectedItemProperty, new Binding(nameof(ShiftHeatmapViewModel.SelectedHotspotPanel))
        {
            Mode = BindingMode.TwoWay,
            UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged
        });

        var host = new ContentControl
        {
            DataContext = vm,
            Content = dataGrid,
            Width = 600,
            Height = 300
        };
        host.ApplyTemplate();
        host.Measure(new Size(600, 300));
        host.Arrange(new Rect(0, 0, 600, 300));
        host.UpdateLayout();
        dataGrid.ApplyTemplate();

        return dataGrid;
    }

    private static DisplayRowViewModel CreateNgPanelWithHits(string panelName, int hits, DateTime timestamp)
    {
        var defects = new AoiDefectPoint[hits];
        for (int i = 0; i < hits; i++)
        {
            defects[i] = new AoiDefectPoint
            {
                NormX = 0.26f,
                NormY = 0.25f,
                CameraName = "Cam1",
                DefectCode = "BrightDot",
                PicName = "W255"
            };
        }

        return new DisplayRowViewModel
        {
            PanelName = panelName,
            Source = "M1",
            AoiWorkStation = "WS1",
            IsNG = true,
            IsAoiNg = true,
            AoiResult = "NG",
            AoiDefectCode = "BrightDot",
            Timestamp = timestamp,
            AoiDefects = defects
        };
    }

    private static DisplayRowViewModel CreateNgPanel(
        string panelName,
        string machine,
        string workStation,
        string camera,
        string defectCode,
        string picName,
        DateTime timestamp,
        float normX,
        float normY)
    {
        return new DisplayRowViewModel
        {
            PanelName = panelName,
            Source = machine,
            AoiWorkStation = workStation,
            IsNG = true,
            IsAoiNg = true,
            AoiResult = "NG",
            AoiDefectCode = defectCode,
            Timestamp = timestamp,
            AoiDefects =
            [
                new AoiDefectPoint
                {
                    NormX = normX,
                    NormY = normY,
                    CameraName = camera,
                    DefectCode = defectCode,
                    PicName = picName
                }
            ]
        };
    }

    private static DisplayRowViewModel CreateAbnormalPanel(
        string panelName,
        string machine,
        AoiAbnormalKind kind,
        string defectCode,
        DateTime timestamp)
    {
        return new DisplayRowViewModel
        {
            PanelName = panelName,
            Source = machine,
            AoiWorkStation = "WS1",
            IsNG = true,
            IsAoiNg = true,
            AoiResult = "NG",
            AoiDefectCode = defectCode,
            AoiAbnormalKind = kind,
            Timestamp = timestamp,
            AoiDefects = []
        };
    }

    private static Task PumpDispatcherAsync() =>
        Dispatcher.CurrentDispatcher.InvokeAsync(static () => { }, DispatcherPriority.ContextIdle).Task;

    private sealed class MachineSpecificAbnormalDictionary : IAoiDefectDictionaryService
    {
        public string PicAbnormalCode => "MFFFO";

        public string AlgAbnormalCode => "MFPTN";

        public string GetPicAbnormalCode(string? machine) =>
            string.Equals(machine?.Trim(), "M_PIC", StringComparison.OrdinalIgnoreCase)
                ? "PIC_M1"
                : PicAbnormalCode;

        public string GetAlgAbnormalCode(string? machine) =>
            string.Equals(machine?.Trim(), "M_ALG", StringComparison.OrdinalIgnoreCase)
                ? "ALG_M2"
                : AlgAbnormalCode;

        public AoiAbnormalKind ResolveAbnormalKind(string? defectCode) =>
            ResolveAbnormalKind(machine: null, defectCode);

        public AoiAbnormalKind ResolveAbnormalKind(string? machine, string? defectCode)
        {
            if (string.Equals(defectCode?.Trim(), GetPicAbnormalCode(machine), StringComparison.OrdinalIgnoreCase))
                return AoiAbnormalKind.PicAbnormal;

            if (string.Equals(defectCode?.Trim(), GetAlgAbnormalCode(machine), StringComparison.OrdinalIgnoreCase))
                return AoiAbnormalKind.AlgAbnormal;

            return AoiAbnormalKind.None;
        }

        public AoiDefectMetadata Classify(AoiDefectPoint point, string? fallbackCode = null) =>
            Classify(machine: null, point, fallbackCode);

        public AoiDefectMetadata Classify(string? machine, AoiDefectPoint point, string? fallbackCode = null)
        {
            string code = !string.IsNullOrWhiteSpace(point.DefectCode)
                ? point.DefectCode.Trim()
                : (fallbackCode?.Trim() ?? string.Empty);

            var abnormal = ResolveAbnormalKind(machine, code);
            return new AoiDefectMetadata
            {
                Code = code,
                Name = code,
                MesBelong = "BrightDot",
                PriorityRank = 9,
                AbnormalKind = abnormal
            };
        }

        public Task EnsureLoadedForMachinesAsync(
            IReadOnlyList<MachineConfig> machines,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }
}
