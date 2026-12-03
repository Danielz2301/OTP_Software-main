using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Threading;
using OTPSoftware.App.Services;
using OTPSoftware.App.ViewModels;
using OTPSoftware.Core.Display;
using OTPSoftware.Core.Models;
using OTPSoftware.Core.Services;
using Xunit;

namespace OTPSoftware.Tests;

public sealed class ShiftHeatmapFilterSyncP0Tests
{
    [Fact]
    public async Task UpdateScopeNgItems_WithTwoWayBoundWpfComboBoxes_PreservesAllFiveActiveFilters()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            var initialItem = CreateNgPanel(
                panelName: "PANEL_001",
                machine: "MMAPI110",
                workStation: "WS1",
                camera: "Cam1",
                defectCode: "BrightDot",
                picName: "W255",
                timestamp: new DateTime(2026, 11, 30, 8, 0, 0));

            using var vm = new ShiftHeatmapViewModel(
                [initialItem],
                new AoiDefectDictionaryService(),
                new LocalizationService("en"),
                uiDispatcher: WpfStaTestHelper.Dispatcher);

            await vm.ActiveRebuildTask;
            await PumpDispatcherAsync();

            var host = CreateBoundFilterComboBoxes(vm);
            await PumpDispatcherAsync();

            host.Machine.SelectedItem = "MMAPI110";
            host.WorkStation.SelectedItem = "WS1";
            host.Camera.SelectedItem = "Cam1";
            host.DefectName.SelectedItem = "BrightDot";
            host.PicName.SelectedItem = "W255";

            await vm.ActiveRebuildTask;
            await PumpDispatcherAsync();

            Assert.Equal("MMAPI110", vm.SelectedMachine);
            Assert.Equal("WS1", vm.SelectedWorkStation);
            Assert.Equal("Cam1", vm.SelectedCamera);
            Assert.Equal("BrightDot", vm.SelectedDefectName);
            Assert.Equal("W255", vm.SelectedPicName);

            var addedItem = CreateNgPanel(
                panelName: "PANEL_002",
                machine: "MMAPI120",
                workStation: "WS2",
                camera: "Cam2",
                defectCode: "BlackDot",
                picName: "B0",
                timestamp: new DateTime(2026, 11, 30, 8, 1, 0));

            vm.UpdateScopeItems([initialItem, addedItem]);

            await vm.ActiveRebuildTask;
            await PumpDispatcherAsync();

            Assert.Equal("MMAPI110", vm.SelectedMachine);
            Assert.Equal("WS1", vm.SelectedWorkStation);
            Assert.Equal("Cam1", vm.SelectedCamera);
            Assert.Equal("BrightDot", vm.SelectedDefectName);
            Assert.Equal("W255", vm.SelectedPicName);

            Assert.Equal("MMAPI110", host.Machine.SelectedItem as string);
            Assert.Equal("WS1", host.WorkStation.SelectedItem as string);
            Assert.Equal("Cam1", host.Camera.SelectedItem as string);
            Assert.Equal("BrightDot", host.DefectName.SelectedItem as string);
            Assert.Equal("W255", host.PicName.SelectedItem as string);

            Assert.Contains("MMAPI120", vm.FilterMachines);
            Assert.Contains("WS2", vm.FilterWorkStations);
            Assert.Contains("Cam2", vm.FilterCameras);
            Assert.Contains("BlackDot", vm.FilterDefectNames);
            Assert.Contains("B0", vm.FilterPicNames);
        });
    }

    [Fact]
    public async Task SyncFilterOptions_WhenPreviouslySelectedOptionDisappearsFromData_StillPreservesSelectedOption()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            var cam1Item = CreateNgPanel(
                panelName: "PANEL_CAM1",
                machine: "MMAPI110",
                workStation: "WS1",
                camera: "Cam1",
                defectCode: "BrightDot",
                picName: "W255",
                timestamp: new DateTime(2026, 11, 30, 8, 0, 0));

            using var vm = new ShiftHeatmapViewModel(
                [cam1Item],
                new AoiDefectDictionaryService(),
                new LocalizationService("en"),
                uiDispatcher: WpfStaTestHelper.Dispatcher);

            await vm.ActiveRebuildTask;
            await PumpDispatcherAsync();

            var host = CreateBoundFilterComboBoxes(vm);
            await PumpDispatcherAsync();

            host.Camera.SelectedItem = "Cam1";
            await vm.ActiveRebuildTask;
            await PumpDispatcherAsync();

            Assert.Equal("Cam1", vm.SelectedCamera);
            Assert.Equal("Cam1", host.Camera.SelectedItem as string);

            var cam2OnlyItem = CreateNgPanel(
                panelName: "PANEL_CAM2",
                machine: "MMAPI110",
                workStation: "WS1",
                camera: "Cam2",
                defectCode: "BrightDot",
                picName: "W255",
                timestamp: new DateTime(2026, 11, 30, 8, 2, 0));

            vm.UpdateScopeItems([cam2OnlyItem]);

            await vm.ActiveRebuildTask;
            await PumpDispatcherAsync();

            Assert.Equal("Cam1", vm.SelectedCamera);
            Assert.Equal("Cam1", host.Camera.SelectedItem as string);
            Assert.Equal(new[] { AoiHeatmapFilterSpec.AllValue, "Cam2", "Cam1" }, vm.FilterCameras);
        });
    }

    [Fact]
    public async Task SyncFilterOptions_WhenSelectedOptionReappearsAndReorders_StillPreservesSelectedOption()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            var cam1Item = CreateNgPanel(
                panelName: "PANEL_CAM1",
                machine: "MMAPI110",
                workStation: "WS1",
                camera: "Cam1",
                defectCode: "BrightDot",
                picName: "W255",
                timestamp: new DateTime(2026, 11, 30, 8, 0, 0));

            using var vm = new ShiftHeatmapViewModel(
                [cam1Item],
                new AoiDefectDictionaryService(),
                new LocalizationService("en"),
                uiDispatcher: WpfStaTestHelper.Dispatcher);

            await vm.ActiveRebuildTask;
            await PumpDispatcherAsync();

            var host = CreateBoundFilterComboBoxes(vm);
            await PumpDispatcherAsync();

            host.Camera.SelectedItem = "Cam1";
            await vm.ActiveRebuildTask;
            await PumpDispatcherAsync();

            var cam2Item = CreateNgPanel(
                panelName: "PANEL_CAM2",
                machine: "MMAPI110",
                workStation: "WS1",
                camera: "Cam2",
                defectCode: "BrightDot",
                picName: "W255",
                timestamp: new DateTime(2026, 11, 30, 8, 1, 0));

            // First update removes Cam1 from data: FilterCameras becomes ["All", "Cam2", "Cam1"]
            vm.UpdateScopeItems([cam2Item]);
            await vm.ActiveRebuildTask;
            await PumpDispatcherAsync();

            Assert.Equal("Cam1", vm.SelectedCamera);
            Assert.Equal("Cam1", host.Camera.SelectedItem as string);

            // Next update brings Cam1 back alongside Cam2: desired order is ["All", "Cam1", "Cam2"], moving selected item "Cam1"
            vm.UpdateScopeItems([cam1Item, cam2Item]);
            await vm.ActiveRebuildTask;
            await PumpDispatcherAsync();

            Assert.Equal("Cam1", vm.SelectedCamera);
            Assert.Equal("Cam1", host.Camera.SelectedItem as string);
            Assert.Equal(new[] { AoiHeatmapFilterSpec.AllValue, "Cam1", "Cam2" }, vm.FilterCameras);
        });
    }

    [Fact]
    public async Task UpdateScopeItems_WithOffloadedOver500ItemsRebuild_PreservesAllFiveActiveFilters()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            var initialItem = CreateNgPanel(
                panelName: "PANEL_000",
                machine: "MMAPI110",
                workStation: "WS1",
                camera: "Cam1",
                defectCode: "BrightDot",
                picName: "W255",
                timestamp: new DateTime(2026, 11, 30, 8, 0, 0));

            using var vm = new ShiftHeatmapViewModel(
                [initialItem],
                new AoiDefectDictionaryService(),
                new LocalizationService("en"),
                uiDispatcher: WpfStaTestHelper.Dispatcher);

            await vm.ActiveRebuildTask;
            await PumpDispatcherAsync();

            var host = CreateBoundFilterComboBoxes(vm);
            await PumpDispatcherAsync();

            host.Machine.SelectedItem = "MMAPI110";
            host.WorkStation.SelectedItem = "WS1";
            host.Camera.SelectedItem = "Cam1";
            host.DefectName.SelectedItem = "BrightDot";
            host.PicName.SelectedItem = "W255";

            await vm.ActiveRebuildTask;
            await PumpDispatcherAsync();

            var largeBatch = new List<DisplayRowViewModel>(505) { initialItem };
            DateTime baseTime = new(2026, 11, 30, 8, 1, 0);
            for (int i = 1; i <= 504; i++)
            {
                largeBatch.Add(CreateNgPanel(
                    panelName: $"PANEL_{i:D3}",
                    machine: i % 2 == 0 ? "MMAPI110" : "MMAPI120",
                    workStation: i % 2 == 0 ? "WS1" : "WS2",
                    camera: i % 2 == 0 ? "Cam1" : "Cam2",
                    defectCode: i % 2 == 0 ? "BrightDot" : "BlackDot",
                    picName: i % 2 == 0 ? "W255" : "B0",
                    timestamp: baseTime.AddSeconds(i)));
            }

            vm.UpdateScopeItems(largeBatch);

            await vm.ActiveRebuildTask;
            await PumpDispatcherAsync();

            Assert.Equal("MMAPI110", vm.SelectedMachine);
            Assert.Equal("WS1", vm.SelectedWorkStation);
            Assert.Equal("Cam1", vm.SelectedCamera);
            Assert.Equal("BrightDot", vm.SelectedDefectName);
            Assert.Equal("W255", vm.SelectedPicName);

            Assert.Equal("MMAPI110", host.Machine.SelectedItem as string);
            Assert.Equal("WS1", host.WorkStation.SelectedItem as string);
            Assert.Equal("Cam1", host.Camera.SelectedItem as string);
            Assert.Equal("BrightDot", host.DefectName.SelectedItem as string);
            Assert.Equal("W255", host.PicName.SelectedItem as string);
        });
    }

    private sealed record BoundFilterHost(
        ContentControl Container,
        ComboBox Machine,
        ComboBox WorkStation,
        ComboBox Camera,
        ComboBox DefectName,
        ComboBox PicName);

    private static BoundFilterHost CreateBoundFilterComboBoxes(ShiftHeatmapViewModel vm)
    {
        var machine = CreateBoundComboBox(nameof(ShiftHeatmapViewModel.FilterMachines), nameof(ShiftHeatmapViewModel.SelectedMachine));
        var workStation = CreateBoundComboBox(nameof(ShiftHeatmapViewModel.FilterWorkStations), nameof(ShiftHeatmapViewModel.SelectedWorkStation));
        var camera = CreateBoundComboBox(nameof(ShiftHeatmapViewModel.FilterCameras), nameof(ShiftHeatmapViewModel.SelectedCamera));
        var defectName = CreateBoundComboBox(nameof(ShiftHeatmapViewModel.FilterDefectNames), nameof(ShiftHeatmapViewModel.SelectedDefectName));
        var picName = CreateBoundComboBox(nameof(ShiftHeatmapViewModel.FilterPicNames), nameof(ShiftHeatmapViewModel.SelectedPicName));

        var panel = new StackPanel();
        panel.Children.Add(machine);
        panel.Children.Add(workStation);
        panel.Children.Add(camera);
        panel.Children.Add(defectName);
        panel.Children.Add(picName);

        var container = new ContentControl
        {
            DataContext = vm,
            Content = panel,
            Width = 800,
            Height = 200
        };

        container.ApplyTemplate();
        container.Measure(new Size(800, 200));
        container.Arrange(new Rect(0, 0, 800, 200));
        container.UpdateLayout();

        machine.ApplyTemplate();
        workStation.ApplyTemplate();
        camera.ApplyTemplate();
        defectName.ApplyTemplate();
        picName.ApplyTemplate();

        return new BoundFilterHost(container, machine, workStation, camera, defectName, picName);
    }

    private static ComboBox CreateBoundComboBox(string itemsSourcePath, string selectedItemPath)
    {
        var comboBox = new ComboBox();
        comboBox.SetBinding(ItemsControl.ItemsSourceProperty, new Binding(itemsSourcePath));
        comboBox.SetBinding(Selector.SelectedItemProperty, new Binding(selectedItemPath)
        {
            Mode = BindingMode.TwoWay,
            UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged
        });
        return comboBox;
    }

    private static DisplayRowViewModel CreateNgPanel(
        string panelName,
        string machine,
        string workStation,
        string camera,
        string defectCode,
        string picName,
        DateTime timestamp)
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
                    NormX = 0.25f,
                    NormY = 0.25f,
                    CameraName = camera,
                    DefectCode = defectCode,
                    PicName = picName
                }
            ]
        };
    }

    private static Task PumpDispatcherAsync() =>
        Dispatcher.CurrentDispatcher.InvokeAsync(static () => { }, DispatcherPriority.ContextIdle).Task;
}
