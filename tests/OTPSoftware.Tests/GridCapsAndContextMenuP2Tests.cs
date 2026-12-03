using System.IO;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using OTPSoftware.App;
using OTPSoftware.App.Interfaces;
using OTPSoftware.App.Services;
using OTPSoftware.App.ViewModels;
using OTPSoftware.Core.Display;
using OTPSoftware.Core.Models;
using Xunit;

namespace OTPSoftware.Tests;

public sealed class GridCapsAndContextMenuP2Tests : IDisposable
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
        string dir = Path.Combine(Path.GetTempPath(), "OTP_P2_T6_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    private T Track<T>(T disposable) where T : IDisposable
    {
        _disposables.Add(disposable);
        return disposable;
    }

    private MainViewModel CreateMainViewModel(string rootDir, string language = "en")
    {
        var vm = Track(new MainViewModel(
            appRootDir: rootDir,
            dialogService: new StubDialogService(),
            localizationService: new LocalizationService(language),
            enableHistoryPersistence: false));
        vm.PersistUserStateOnClose = false;
        vm.UiDispatcherOverride = WpfStaTestHelper.Dispatcher;
        return vm;
    }

    private static DisplayRowViewModel CreateRow(int index) =>
        new()
        {
            No = index,
            Source = "EQP1",
            TimeFormatted = "2026-12-02 10:00:00",
            PMNT = $"PMNT_{index:D5}",
            RunDisplay = "1/1",
            PanelName = $"PANEL_{index:D5}",
            BluName = $"BLU_{index:D5}",
            AoiWorkStation = "AOI1",
            StatusText = "OK",
            AoiStatusText = "PASS",
            TaktTimeText = "1.2s",
            SourceUnit = new UnitRecord
            {
                Index = index,
                Source = "EQP1",
                Pmnt = $"PMNT_{index:D5}",
                PanelName = $"PANEL_{index:D5}",
                PassCount = 1,
                TotalRuns = 1
            }
        };

    [Fact]
    public async Task SelectAllCap_AllowsUpTo5000Rows_AndBlocksAbove5000WithAmberStatusMessage()
    {
        Assert.Equal(5_000, GridActionsViewModel.MaxSelectAllRows);
        Assert.Equal(5_000, GridActionsViewModel.MaxCopyRows);

        Assert.False(MainWindow.ShouldBlockSelectAll(0));
        Assert.False(MainWindow.ShouldBlockSelectAll(5_000));
        Assert.True(MainWindow.ShouldBlockSelectAll(5_001));

        foreach (string lang in new[] { "en", "vi", "zh" })
        {
            var loc = new LocalizationService(lang);
            string template = loc.Get("Status_SelectAllCappedFormat");
            Assert.NotEqual("Status_SelectAllCappedFormat", template);
            Assert.Contains("{0:N0}", template, StringComparison.Ordinal);
            Assert.Contains("{1:N0}", template, StringComparison.Ordinal);

            string formatted = loc.Format("Status_SelectAllCappedFormat", 5_000, 5_001);
            Assert.Contains("5,000", formatted, StringComparison.Ordinal);
            Assert.Contains("5,001", formatted, StringComparison.Ordinal);
        }

        await WpfStaTestHelper.RunAsync(() =>
        {
            var rows = Enumerable.Range(1, 5_001).Select(CreateRow).ToList();
            var dg = new DataGrid
            {
                ItemsSource = rows.Take(5_000).ToList(),
                SelectionMode = DataGridSelectionMode.Extended,
                AutoGenerateColumns = false,
                CanUserAddRows = false,
                CanUserDeleteRows = false,
                IsReadOnly = true
            };
            dg.Columns.Add(new DataGridTextColumn());

            using var vmAllowed = CreateMainViewModel(CreateTempDir(), "en");
            vmAllowed.State.AllUnits.AddRange(rows.Take(5_000).Select(r => r.SourceUnit!));
            vmAllowed.State.Rebuild(new UnitFilterSpec { Status = UnitStatusFilter.All });

            bool handledAllowed = MainWindow.TryExecuteSelectAll(dg, vmAllowed);
            Assert.True(handledAllowed);
            Assert.Equal(5_000, dg.SelectedItems.Count);

            dg.SelectedItems.Clear();
            dg.ItemsSource = rows;

            foreach (string lang in new[] { "en", "vi", "zh" })
            {
                using var vmBlocked = CreateMainViewModel(CreateTempDir(), lang);
                vmBlocked.State.AllUnits.AddRange(rows.Select(r => r.SourceUnit!));
                vmBlocked.State.Rebuild(new UnitFilterSpec { Status = UnitStatusFilter.All });
                Assert.Equal(5_001, vmBlocked.DisplayList.Count);

                bool handledBlocked = MainWindow.TryExecuteSelectAll(dg, vmBlocked);
                Assert.True(handledBlocked);
                Assert.Empty(dg.SelectedItems);
                Assert.Equal("#F59E0B", vmBlocked.StatusIndicatorColor);

                string expectedMsg = new LocalizationService(lang).Format("Status_SelectAllCappedFormat", 5_000, 5_001);
                Assert.Equal(expectedMsg, vmBlocked.StatusIndicatorText);
            }
        });
    }

    [Fact]
    public async Task CopySelectedRowsAsync_Over5000Rows_TruncatesTo5000AndShowsAmberWarning()
    {
        var rows6200 = Enumerable.Range(1, 6_200).Select(CreateRow).ToList();
        var loc = new LocalizationService("en");

        string formatted = GridActionsViewModel.FormatSelectedRows(
            rows6200,
            includeHeader: false,
            loc,
            GridActionsViewModel.MaxCopyRows,
            out int copiedCount,
            out int totalCount);

        Assert.Equal(5_000, copiedCount);
        Assert.Equal(6_200, totalCount);
        Assert.Equal(5_000, formatted.Split('\n').Length);
        Assert.Contains("PANEL_05000", formatted, StringComparison.Ordinal);
        Assert.DoesNotContain("PANEL_05001", formatted, StringComparison.Ordinal);

        // Legacy 3-argument overload also enforces MaxCopyRows.
        string legacyFormatted = GridActionsViewModel.FormatSelectedRows(rows6200, includeHeader: false, loc);
        Assert.Equal(5_000, legacyFormatted.Split('\n').Length);

        await WpfStaTestHelper.RunAsync(async () =>
        {
            using var vm = CreateMainViewModel(CreateTempDir(), "en");
            string? clipboardText = null;
            vm.ClipboardWriterOverride = text =>
            {
                clipboardText = text;
                return Task.FromResult(true);
            };

            // Direct enumeration over 6,200 rows (SelectedRowsTotalCountProvider null fallback).
            await vm.CopySelectedRowsAsync(rows6200, includeHeader: false);

            Assert.NotNull(clipboardText);
            Assert.Equal(5_000, clipboardText!.Split('\n').Length);
            Assert.DoesNotContain("PANEL_05001", clipboardText, StringComparison.Ordinal);
            Assert.Equal("#F59E0B", vm.StatusIndicatorColor);
            Assert.Equal(loc.Format("Status_CopiedRowsCappedFormat", 5_000, 6_200), vm.StatusIndicatorText);

            // Boundary: exactly 5,000 rows should succeed with green status (not capped warning).
            clipboardText = null;
            await vm.CopySelectedRowsAsync(rows6200.Take(5_000), includeHeader: false);
            Assert.NotNull(clipboardText);
            Assert.Equal(5_000, clipboardText!.Split('\n').Length);
            Assert.Equal("#10B981", vm.StatusIndicatorColor);
            Assert.Equal(loc.Format("Status_CopiedRowsFormat", 5_000), vm.StatusIndicatorText);

            // DataGrid capped provider seam: GetSelectedResultRowsCapped caps list at 5,000 while totalCountProvider preserves 6,200.
            var dg = new DataGrid
            {
                ItemsSource = rows6200,
                SelectionMode = DataGridSelectionMode.Extended,
                AutoGenerateColumns = false,
                CanUserAddRows = false,
                CanUserDeleteRows = false,
                IsReadOnly = true
            };
            dg.Columns.Add(new DataGridTextColumn());
            dg.SelectAll();
            Assert.Equal(6_200, dg.SelectedItems.Count);

            var cappedList = MainWindow.GetSelectedResultRowsCapped(dg);
            Assert.Equal(5_000, cappedList.Count);

            vm.GridActions.SelectedRowsProvider = () => MainWindow.GetSelectedResultRowsCapped(dg);
            vm.GridActions.SelectedRowsTotalCountProvider = () => dg.SelectedItems.Count;

            clipboardText = null;
            await vm.CopySelectedRowsAsync(rows: null, includeHeader: true);

            Assert.NotNull(clipboardText);
            Assert.Equal(5_001, clipboardText!.Split('\n').Length); // 1 header + 5,000 rows
            Assert.Equal("#F59E0B", vm.StatusIndicatorColor);
            Assert.Equal(loc.Format("Status_CopiedRowsCappedFormat", 5_000, 6_200), vm.StatusIndicatorText);

            // CommandBinding copy path (Ctrl+Insert) and Ctrl+C shortcut path also enforce 5,000 cap & amber 6,200 status.
            clipboardText = null;
            Assert.True(MainWindow.TryExecuteCopy(dg, vm));
            Assert.NotNull(clipboardText);
            Assert.Equal(5_000, clipboardText!.Split('\n').Length);
            Assert.Equal("#F59E0B", vm.StatusIndicatorColor);
            Assert.Equal(loc.Format("Status_CopiedRowsCappedFormat", 5_000, 6_200), vm.StatusIndicatorText);

            clipboardText = null;
            Assert.True(MainWindow.TryHandleResultsShortcut(
                vm,
                Key.C,
                ModifierKeys.Control | ModifierKeys.Shift,
                rows6200[0],
                () => MainWindow.GetSelectedResultRowsCapped(dg)));
            Assert.NotNull(clipboardText);
            Assert.Equal(5_001, clipboardText!.Split('\n').Length);
            Assert.Equal("#F59E0B", vm.StatusIndicatorColor);
            Assert.Equal(loc.Format("Status_CopiedRowsCappedFormat", 5_000, 6_200), vm.StatusIndicatorText);

            // Ctrl+A should NOT be intercepted by TryHandleResultsShortcut (routes cleanly via ApplicationCommands.SelectAll CommandBinding).
            Assert.False(MainWindow.TryHandleResultsShortcut(
                vm,
                Key.A,
                ModifierKeys.Control,
                rows6200[0],
                () => MainWindow.GetSelectedResultRowsCapped(dg)));
        });
    }

    [Fact]
    public void ResolveContextMenuTarget_MultiSelectRightClickOnThirdRow_TargetsClickedRowNotSelectedItem()
    {
        var rowA = CreateRow(1);
        var rowC = CreateRow(3);

        var result = MainWindow.ResolveContextMenuTarget(
            isKeyboardInvocation: false,
            hitRowItem: rowC,
            hitColumnProp: nameof(DisplayRowViewModel.PMNT),
            currentOrSelectedItem: rowA,
            currentCellColProp: nameof(DisplayRowViewModel.PanelName));

        Assert.True(result.ShouldOpen);
        Assert.Same(rowC, result.TargetItem);
        Assert.Equal(nameof(DisplayRowViewModel.PMNT), result.ColumnProperty);
    }

    [Fact]
    public void ResolveContextMenuTarget_MouseClickOnHeaderOrWhitespace_SuppressesMenuEvenWhenSelectionExists()
    {
        var rowA = CreateRow(1);

        var result = MainWindow.ResolveContextMenuTarget(
            isKeyboardInvocation: false,
            hitRowItem: null,
            hitColumnProp: string.Empty,
            currentOrSelectedItem: rowA,
            currentCellColProp: nameof(DisplayRowViewModel.PanelName));

        Assert.False(result.ShouldOpen);
        Assert.Null(result.TargetItem);
        Assert.Equal(string.Empty, result.ColumnProperty);
    }

    [Fact]
    public void ResolveContextMenuTarget_KeyboardShiftF10_UsesCurrentOrSelectedItem()
    {
        var rowA = CreateRow(1);

        var result = MainWindow.ResolveContextMenuTarget(
            isKeyboardInvocation: true,
            hitRowItem: null,
            hitColumnProp: string.Empty,
            currentOrSelectedItem: rowA,
            currentCellColProp: nameof(DisplayRowViewModel.PanelName));

        Assert.True(result.ShouldOpen);
        Assert.Same(rowA, result.TargetItem);
        Assert.Equal(nameof(DisplayRowViewModel.PanelName), result.ColumnProperty);

        var noSelectionResult = MainWindow.ResolveContextMenuTarget(
            isKeyboardInvocation: true,
            hitRowItem: null,
            hitColumnProp: string.Empty,
            currentOrSelectedItem: null,
            currentCellColProp: nameof(DisplayRowViewModel.PanelName));

        Assert.False(noSelectionResult.ShouldOpen);
        Assert.Null(noSelectionResult.TargetItem);
    }

    [Fact]
    public async Task FindVisualAncestor_WithContentElementRun_TraversesLogicalParentWithoutThrowing()
    {
        await WpfStaTestHelper.RunAsync(() =>
        {
            var cell = new DataGridCell();
            var textBlock = new TextBlock();
            var run = new Run("PMNT-001");
            textBlock.Inlines.Add(run);
            cell.Content = textBlock;

            DataGridCell? found = MainWindow.FindVisualAncestor<DataGridCell>(run);
            Assert.Same(cell, found);
        });
    }

    [Fact]
    public async Task CopyCommandBinding_WhileCopyInFlight_ReturnsHandledTrueAndBlocksUncappedFallthrough()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            var rows = Enumerable.Range(1, 3).Select(CreateRow).ToList();
            using var vm = CreateMainViewModel(CreateTempDir(), "en");
            var clipboardGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int clipboardCalls = 0;
            vm.ClipboardWriterOverride = _ =>
            {
                clipboardCalls++;
                return clipboardGate.Task;
            };

            var dg = new DataGrid
            {
                ItemsSource = rows,
                SelectionMode = DataGridSelectionMode.Extended,
                AutoGenerateColumns = false,
                CanUserAddRows = false,
                CanUserDeleteRows = false,
                IsReadOnly = true
            };
            dg.Columns.Add(new DataGridTextColumn());
            dg.SelectAll();

            bool parentFallbackInvoked = false;
            var parentContainer = new Border { Child = dg };
            parentContainer.CommandBindings.Add(new CommandBinding(
                ApplicationCommands.Copy,
                (_, _) => parentFallbackInvoked = true,
                (_, e) =>
                {
                    parentFallbackInvoked = true;
                    e.CanExecute = true;
                }));

            int dgCanExecCount = 0;
            bool lastDgCanExecHandled = false;
            dg.CommandBindings.Add(new CommandBinding(
                ApplicationCommands.Copy,
                (_, e) =>
                {
                    _ = MainWindow.TryHandleResultsCopyCommand(dg, vm, out bool handled);
                    if (handled) e.Handled = true;
                },
                (_, e) =>
                {
                    dgCanExecCount++;
                    e.CanExecute = MainWindow.CanExecuteResultsCopy(dg, vm, out bool handled);
                    e.Handled = handled;
                    lastDgCanExecHandled = e.Handled;
                }));

            // Idle: CanExecute is true and handled, routed Copy executes cleanly once.
            Assert.True(MainWindow.CanExecuteResultsCopy(dg, vm, out bool idleCanExecHandled));
            Assert.True(idleCanExecHandled);
            Assert.True(ApplicationCommands.Copy.CanExecute(null, dg));
            Assert.True(lastDgCanExecHandled);
            Assert.False(parentFallbackInvoked);

            ApplicationCommands.Copy.Execute(null, dg);
            Assert.Equal(1, clipboardCalls);
            Assert.False(vm.CopyRowCommand.CanExecute(null));

            // While async clipboard retry is still in flight: CanExecute returns false AND Handled = true,
            // and TryHandleResultsCopyCommand also sets handled = true so DataGrid.OnExecutedCopy never runs.
            Assert.False(MainWindow.CanExecuteResultsCopy(dg, vm, out bool inFlightCanExecHandled));
            Assert.True(inFlightCanExecHandled);

            int beforeCount = dgCanExecCount;
            Assert.False(ApplicationCommands.Copy.CanExecute(null, dg));
            Assert.True(dgCanExecCount > beforeCount);
            Assert.True(lastDgCanExecHandled);
            Assert.False(parentFallbackInvoked);

            bool startedSecond = MainWindow.TryHandleResultsCopyCommand(dg, vm, out bool inFlightExecHandled);
            Assert.False(startedSecond);
            Assert.True(inFlightExecHandled);
            Assert.Equal(1, clipboardCalls);

            // Finish in-flight copy: pump ContextIdle so AsyncRelayCommand continuation clears IsExecuting.
            clipboardGate.SetResult(true);
            await WpfStaTestHelper.Dispatcher.InvokeAsync(
                () => { },
                System.Windows.Threading.DispatcherPriority.ContextIdle);
            Assert.True(MainWindow.CanExecuteResultsCopy(dg, vm, out _));
            Assert.True(ApplicationCommands.Copy.CanExecute(null, dg));
        });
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
