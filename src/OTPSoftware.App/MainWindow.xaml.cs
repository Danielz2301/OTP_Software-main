using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using OTPSoftware.App.ViewModels;
using OTPSoftware.Core.Display;
using OTPSoftware.Core.Models;

namespace OTPSoftware.App;

/// <summary>
/// Code-behind for <see cref="MainWindow"/> wiring <see cref="MainViewModel"/> to WPF view-specific
/// interactions (window lifecycle and DataGrid cell/row/context-menu/auto-scroll interactions).
/// </summary>
public partial class MainWindow : Window
{
    private const int MaxSelectionRestoreCount = 256;

    private MainViewModel? _attachedViewModel;
    private INotifyCollectionChanged? _attachedDisplayList;
    private readonly List<UnitRecord> _pendingRestoreSelectedUnits = [];
    private UnitRecord? _pendingRestorePrimaryUnit;
    private bool _hasPendingSelectionRestore;
    private int _selectionResetGeneration;

    private bool _scrollPending;
    private DisplayRowViewModel? _rightClickItem;
    private string _rightClickColProp = string.Empty;
    private bool _hasRightClickColProp;
    private int _resultsMenuGeneration;

    public MainWindow()
    {
        InitializeComponent();
        RegisterViewEvents();
    }

    public MainWindow(MainViewModel viewModel) : this()
    {
        DataContext = viewModel;
    }

    public MainViewModel? ViewModel => DataContext as MainViewModel;

    private void RegisterViewEvents()
    {
        DataContextChanged += OnDataContextChanged;
        Loaded += OnWindowLoaded;
        Closing += OnWindowClosing;
        Closed += OnWindowClosed;
        PreviewKeyDown += OnWindowPreviewKeyDown;

        if (icMachines is not null)
        {
            icMachines.KeyDown += OnMachinesKeyDown;
        }

        if (dgResults is not null)
        {
            dgResults.PreviewMouseRightButtonDown += OnResultsPreviewMouseRightButtonDown;
            dgResults.ContextMenuOpening += OnResultsContextMenuOpening;
            dgResults.MouseDoubleClick += OnResultsMouseDoubleClick;
            dgResults.PreviewKeyDown += OnResultsPreviewKeyDown;
        }

        if (cmResults is not null)
        {
            cmResults.Closed += OnResultsContextMenuClosed;
        }
    }

    private void UnregisterViewEvents()
    {
        DetachViewModel();

        DataContextChanged -= OnDataContextChanged;
        Loaded -= OnWindowLoaded;
        Closing -= OnWindowClosing;
        Closed -= OnWindowClosed;
        PreviewKeyDown -= OnWindowPreviewKeyDown;

        if (icMachines is not null)
        {
            icMachines.KeyDown -= OnMachinesKeyDown;
        }

        if (dgResults is not null)
        {
            dgResults.PreviewMouseRightButtonDown -= OnResultsPreviewMouseRightButtonDown;
            dgResults.ContextMenuOpening -= OnResultsContextMenuOpening;
            dgResults.MouseDoubleClick -= OnResultsMouseDoubleClick;
            dgResults.PreviewKeyDown -= OnResultsPreviewKeyDown;
        }

        if (cmResults is not null)
        {
            cmResults.Closed -= OnResultsContextMenuClosed;
        }
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        DetachViewModel();

        if (e.NewValue is MainViewModel vm)
        {
            AttachViewModel(vm);
        }
    }

    private void AttachViewModel(MainViewModel vm)
    {
        _attachedViewModel = vm;

        vm.PropertyChanged += OnViewModelPropertyChanged;
        vm.AutoScrollRequested += OnViewModelAutoScrollRequested;
        vm.DisplayState.BeforeDisplayListReset += OnBeforeDisplayListReset;
        vm.State.DisplayListReplaced += OnDisplayListReplaced;
        vm.GridActions.SelectedRowsProvider = GetSelectedResultRows;
        vm.GridActions.SelectedRowsTotalCountProvider = GetSelectedResultRowsTotalCount;

        AttachDisplayList(vm.DisplayList);
        SyncBluColumnVisibility(vm);

        AssignContextMenuDataContext(vm);
    }

    private void DetachViewModel()
    {
        DetachDisplayList();
        ClearPendingSelectionRestore();
        ClearPendingRightClickTarget();

        if (_attachedViewModel is not null)
        {
            _attachedViewModel.GridActions.SelectedRowsProvider = null;
            _attachedViewModel.GridActions.SelectedRowsTotalCountProvider = null;
            _attachedViewModel.GridActions.LastRightClickedItem = null;
            _attachedViewModel.GridActions.LastRightClickedColProp = string.Empty;
            _attachedViewModel.DisplayState.BeforeDisplayListReset -= OnBeforeDisplayListReset;
            _attachedViewModel.State.DisplayListReplaced -= OnDisplayListReplaced;
            _attachedViewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _attachedViewModel.AutoScrollRequested -= OnViewModelAutoScrollRequested;
            _attachedViewModel = null;
        }

        AssignContextMenuDataContext(null);
    }

    private void AssignContextMenuDataContext(MainViewModel? vm)
    {
        if (cmResults is not null) cmResults.DataContext = vm;
    }

    private void AttachDisplayList(INotifyCollectionChanged? list)
    {
        if (ReferenceEquals(_attachedDisplayList, list)) return;
        DetachDisplayList();
        _attachedDisplayList = list;
        if (_attachedDisplayList is not null)
        {
            _attachedDisplayList.CollectionChanged += OnDisplayListCollectionChanged;
        }
    }

    private void DetachDisplayList()
    {
        if (_attachedDisplayList is not null)
        {
            _attachedDisplayList.CollectionChanged -= OnDisplayListCollectionChanged;
            _attachedDisplayList = null;
        }
    }

    // --- Window Lifecycle & Shortcuts ---

    private async void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } vm) return;

        try
        {
            await vm.OnLoadedAsync();
        }
        catch (Exception ex)
        {
            vm.ReportUnexpectedUiError(ex, "MainWindow.OnWindowLoaded");
        }
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        ViewModel?.OnWindowClosing();
        DetachViewModel();
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        UnregisterViewEvents();
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (TryHandleWindowShortcut(
                ViewModel,
                key,
                Keyboard.Modifiers,
                Keyboard.FocusedElement,
                () =>
                {
                    txtSearchPanel.Focus();
                    txtSearchPanel.SelectAll();
                }))
        {
            e.Handled = true;
        }
    }

    internal static bool TryHandleWindowShortcut(
        MainViewModel? vm,
        Key key,
        ModifierKeys modifiers,
        object? focusedElement,
        Action? focusSearchPanel = null)
    {
        if (vm is null)
        {
            return false;
        }

        if (key == Key.F5 && modifiers == ModifierKeys.None)
        {
            if (vm.IsBusy || !vm.LoadLogCommand.CanExecute(null))
            {
                return false;
            }

            if (focusedElement is TextBox focusedTextBox)
            {
                focusedTextBox.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
            }

            vm.LoadLogCommand.Execute(null);
            return true;
        }

        if (key == Key.F && modifiers == ModifierKeys.Control)
        {
            focusSearchPanel?.Invoke();
            return true;
        }

        if (key == Key.Space &&
            modifiers == ModifierKeys.None &&
            vm.IsAlertVisible &&
            focusedElement is not System.Windows.Controls.Primitives.TextBoxBase and not System.Windows.Controls.Primitives.ButtonBase and not ComboBox)
        {
            if (vm.DismissAlertCommand.CanExecute(null))
            {
                vm.DismissAlertCommand.Execute(null);
                return true;
            }
        }

        return false;
    }

    internal static bool TryHandleMachinesEnterKey(MainViewModel? vm, TextBox? textBox)
    {
        if (vm is null || !vm.CanEditMachineConfig)
            return false;

        textBox?.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        if (vm.LoadLogCommand.CanExecute(null))
        {
            vm.LoadLogCommand.Execute(null);
            return true;
        }

        return false;
    }

    private void OnMachinesKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && e.OriginalSource is TextBox tb)
        {
            if (ViewModel is { } vm && !vm.CanEditMachineConfig)
            {
                e.Handled = true;
                return;
            }

            if (TryHandleMachinesEnterKey(ViewModel, tb))
            {
                e.Handled = true;
            }
        }
    }

    // --- ViewModel Notifications ---

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (ViewModel is not { } vm) return;

        switch (e.PropertyName)
        {
            case nameof(MainViewModel.DisplayList):
                AttachDisplayList(vm.DisplayList);
                ScrollToLatestIfEnabled();
                break;

            case nameof(MainViewModel.CurrentLanguage):
                RefreshDataGridColumnHeaders(this);
                RefreshLocalizedFilterCombos(cmbApiFilter, cmbDefectTypeFilter, vm);
                break;

            case nameof(MainViewModel.IsBluColumnVisible):
                SyncBluColumnVisibility(vm);
                break;
        }
    }

    private void SyncBluColumnVisibility(MainViewModel vm)
    {
        if (colBluName is not null)
        {
            colBluName.Visibility = vm.IsBluColumnVisible ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private static void RefreshDataGridColumnHeaders(DependencyObject? root)
    {
        if (root is null) return;

        if (root is DataGrid dg)
        {
            foreach (var col in dg.Columns)
            {
                col.InvalidateProperty(DataGridColumn.HeaderProperty);
            }
            return;
        }

        foreach (var child in LogicalTreeHelper.GetChildren(root))
        {
            if (child is DependencyObject depChild)
            {
                RefreshDataGridColumnHeaders(depChild);
            }
        }
    }

    internal static void RefreshLocalizedFilterCombos(
        ComboBox? apiFilterCombo,
        ComboBox? defectTypeFilterCombo,
        MainViewModel? viewModel = null)
    {
        void RefreshAll()
        {
            RefreshComboBoxPreservingSelection(apiFilterCombo);
            RefreshComboBoxPreservingSelection(defectTypeFilterCombo);
        }

        MainViewModel? vm = viewModel
            ?? apiFilterCombo?.DataContext as MainViewModel
            ?? defectTypeFilterCombo?.DataContext as MainViewModel;

        if (vm is not null)
        {
            vm.RunWithSuppressedFilterEvents(RefreshAll);
            return;
        }

        RefreshAll();
    }

    private static void RefreshComboBoxPreservingSelection(ComboBox? comboBox)
    {
        if (comboBox is null) return;

        int selectedIndex = comboBox.SelectedIndex;
        comboBox.Items.Refresh();
        if (comboBox.SelectedIndex != selectedIndex &&
            selectedIndex >= 0 &&
            selectedIndex < comboBox.Items.Count)
        {
            comboBox.SelectedIndex = selectedIndex;
        }
    }

    private void OnViewModelAutoScrollRequested(object? sender, DisplayRowViewModel row)
    {
        ScrollToLatestIfEnabled();
    }

    private void OnBeforeDisplayListReset(object? sender, EventArgs e)
    {
        if (_hasPendingSelectionRestore &&
            dgResults is { SelectedItems.Count: 0 } &&
            _attachedViewModel?.SelectedResultItem is null)
        {
            _selectionResetGeneration++;
            return;
        }

        CaptureSelectedUnits(
            dgResults,
            _attachedViewModel,
            _pendingRestoreSelectedUnits,
            out _pendingRestorePrimaryUnit);
        _hasPendingSelectionRestore = _pendingRestoreSelectedUnits.Count > 0;
        _selectionResetGeneration++;

        // Clear WPF DataGrid selection prior to CollectionChanged(Reset) so WPF Selector/DataGrid
        // does not linearly scan hundreds of thousands of rows searching for stale row references.
        if (dgResults is not null && (dgResults.SelectedItems.Count > 0 || dgResults.SelectedItem is not null))
        {
            dgResults.SelectedItems.Clear();
            dgResults.SelectedItem = null;
        }
    }

    private void OnDisplayListReplaced(object? sender, EventArgs e)
    {
        RestorePendingSelection();
    }

    private void OnDisplayListCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset && _hasPendingSelectionRestore)
        {
            int resetGen = _selectionResetGeneration;
            _ = Dispatcher.BeginInvoke(DispatcherPriority.DataBind, new Action(() =>
            {
                if (_hasPendingSelectionRestore && resetGen == _selectionResetGeneration)
                {
                    RestorePendingSelection();
                }
            }));
        }

        if (e.Action is NotifyCollectionChangedAction.Add or NotifyCollectionChangedAction.Reset)
        {
            ScrollToLatestIfEnabled();
        }
    }

    private void RestorePendingSelection()
    {
        if (!_hasPendingSelectionRestore)
            return;

        _hasPendingSelectionRestore = false;
        try
        {
            if (dgResults is not null && _attachedViewModel is { } vm)
            {
                RestoreSelectionAfterReset(
                    dgResults,
                    vm.DisplayList,
                    _pendingRestoreSelectedUnits,
                    _pendingRestorePrimaryUnit);
            }
        }
        finally
        {
            _pendingRestoreSelectedUnits.Clear();
            _pendingRestorePrimaryUnit = null;
        }
    }

    private void ClearPendingSelectionRestore()
    {
        _hasPendingSelectionRestore = false;
        _selectionResetGeneration++;
        _pendingRestoreSelectedUnits.Clear();
        _pendingRestorePrimaryUnit = null;
    }

    internal static void CaptureSelectedUnits(
        DataGrid? dataGrid,
        MainViewModel? vm,
        List<UnitRecord> destination,
        out UnitRecord? primaryUnit,
        int maxCapture = MaxSelectionRestoreCount)
    {
        ArgumentNullException.ThrowIfNull(destination);
        destination.Clear();
        primaryUnit = (dataGrid?.SelectedItem as DisplayRowViewModel ?? vm?.SelectedResultItem)?.SourceUnit;

        if (maxCapture <= 0)
            return;

        var seen = new HashSet<UnitRecord>(ReferenceEqualityComparer.Instance);
        if (primaryUnit is not null && seen.Add(primaryUnit))
        {
            destination.Add(primaryUnit);
        }

        if (dataGrid is null)
            return;

        foreach (object? item in dataGrid.SelectedItems)
        {
            if (destination.Count >= maxCapture)
                break;

            if (item is DisplayRowViewModel { SourceUnit: { } unit } && seen.Add(unit))
            {
                destination.Add(unit);
            }
        }
    }

    internal static IReadOnlyList<DisplayRowViewModel> ResolveSurvivedRows(
        VirtualizingDisplayRowList displayList,
        IReadOnlyList<UnitRecord> previousSelectedUnits,
        int maxRestore = MaxSelectionRestoreCount)
    {
        ArgumentNullException.ThrowIfNull(displayList);
        ArgumentNullException.ThrowIfNull(previousSelectedUnits);

        if (maxRestore <= 0 || previousSelectedUnits.Count == 0 || displayList.Count == 0)
        {
            return [];
        }

        IReadOnlyList<int> matchedIndices = displayList.ResolveIndicesOfUnits(previousSelectedUnits);
        if (matchedIndices.Count == 0)
        {
            return [];
        }

        int limit = Math.Min(maxRestore, matchedIndices.Count);
        var seenIndices = new HashSet<int>(limit);
        var survived = new List<DisplayRowViewModel>(limit);

        for (int i = 0; i < matchedIndices.Count && survived.Count < maxRestore; i++)
        {
            int index = matchedIndices[i];
            if (index >= 0 && seenIndices.Add(index))
            {
                survived.Add(displayList[index]);
            }
        }

        return survived;
    }

    internal static IReadOnlyList<DisplayRowViewModel> RestoreSelectionAfterReset(
        DataGrid dataGrid,
        VirtualizingDisplayRowList displayList,
        IReadOnlyList<UnitRecord> previousSelectedUnits,
        UnitRecord? previousPrimaryUnit = null,
        int maxRestore = MaxSelectionRestoreCount)
    {
        ArgumentNullException.ThrowIfNull(dataGrid);
        ArgumentNullException.ThrowIfNull(displayList);
        ArgumentNullException.ThrowIfNull(previousSelectedUnits);

        IReadOnlyList<DisplayRowViewModel> survived = ResolveSurvivedRows(displayList, previousSelectedUnits, maxRestore);
        dataGrid.SelectedItems.Clear();

        if (survived.Count == 0)
        {
            dataGrid.SelectedItem = null;
            return survived;
        }

        DisplayRowViewModel? primaryRow = null;
        if (previousPrimaryUnit is not null)
        {
            for (int i = 0; i < survived.Count; i++)
            {
                if (ReferenceEquals(survived[i].SourceUnit, previousPrimaryUnit))
                {
                    primaryRow = survived[i];
                    break;
                }
            }
        }

        primaryRow ??= survived[0];
        dataGrid.SelectedItem = primaryRow;

        if (dataGrid.SelectionMode != DataGridSelectionMode.Single)
        {
            for (int i = 0; i < survived.Count; i++)
            {
                DisplayRowViewModel row = survived[i];
                if (!ReferenceEquals(row, primaryRow))
                {
                    dataGrid.SelectedItems.Add(row);
                }
            }
        }

        return survived;
    }

    private void ScrollToLatestIfEnabled()
    {
        if (dgResults is null || ViewModel is not { AutoScroll: true } || _scrollPending) return;
        _scrollPending = true;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            _scrollPending = false;
            if (dgResults is null || ViewModel is not { AutoScroll: true } vm) return;
            if (vm.DisplayList.Count > 0)
            {
                try
                {
                    dgResults.ScrollIntoView(vm.DisplayList[^1]);
                }
                catch
                {
                    // Ignore virtualization layout race during rapid updates
                }
            }
        }));
    }

    // --- DataGrid Interactions (Right-Click, Double-Click, SelectAll, Copy) ---

    internal readonly record struct ContextMenuTargetResolution(
        bool ShouldOpen,
        DisplayRowViewModel? TargetItem,
        string ColumnProperty);

    internal static bool ShouldBlockSelectAll(
        int rowCount,
        int maxSelectAllRows = GridActionsViewModel.MaxSelectAllRows) =>
        rowCount > maxSelectAllRows;

    internal static bool TryExecuteSelectAll(DataGrid? dataGrid, MainViewModel? vm)
    {
        if (dataGrid is null || dataGrid.SelectionMode == DataGridSelectionMode.Single)
        {
            return false;
        }

        int rowCount = vm?.DisplayList.Count ?? dataGrid.Items.Count;
        if (ShouldBlockSelectAll(rowCount))
        {
            vm?.SetStatusLoc(
                "Status_SelectAllCappedFormat",
                "#F59E0B",
                GridActionsViewModel.MaxSelectAllRows,
                rowCount);
            return true;
        }

        dataGrid.SelectAll();
        return true;
    }

    internal static bool CanExecuteResultsCopy(DataGrid? dataGrid, MainViewModel? vm, out bool handled)
    {
        handled = true;
        return vm is not null &&
               dataGrid is not null &&
               (dataGrid.SelectedItems.Count > 0 ||
                dataGrid.SelectedItem is DisplayRowViewModel ||
                vm.SelectedResultItem is not null) &&
               vm.CopyRowCommand.CanExecute(null);
    }

    internal static bool TryHandleResultsCopyCommand(DataGrid? dataGrid, MainViewModel? vm, out bool handled)
    {
        if (vm is null || dataGrid is null)
        {
            handled = false;
            return false;
        }

        // Always mark ApplicationCommands.Copy handled when dgResults & ViewModel are present so
        // WPF never falls back to DataGrid's uncapped built-in OnExecutedCopy while an async copy
        // retry is already in flight and CopyRowCommand.CanExecute returns false.
        handled = true;
        return TryExecuteCopy(dataGrid, vm);
    }

    internal static bool TryExecuteCopy(DataGrid? dataGrid, MainViewModel? vm)
    {
        if (vm is null || dataGrid is null)
        {
            return false;
        }

        var selectedRows = GetSelectedResultRowsCapped(dataGrid);
        if (vm.CopyRowCommand.CanExecute(selectedRows))
        {
            vm.CopyRowCommand.Execute(selectedRows);
            return true;
        }

        return false;
    }

    internal static List<DisplayRowViewModel> GetSelectedResultRowsCapped(
        DataGrid? dataGrid,
        int maxRows = GridActionsViewModel.MaxCopyRows)
    {
        if (dataGrid is null || maxRows <= 0)
        {
            return [];
        }

        int capacity = Math.Min(dataGrid.SelectedItems.Count, maxRows);
        var result = new List<DisplayRowViewModel>(capacity);
        foreach (object? item in dataGrid.SelectedItems)
        {
            if (item is DisplayRowViewModel row)
            {
                result.Add(row);
                if (result.Count >= maxRows)
                {
                    break;
                }
            }
        }

        return result;
    }

    internal static ContextMenuTargetResolution ResolveContextMenuTarget(
        bool isKeyboardInvocation,
        DisplayRowViewModel? hitRowItem,
        string hitColumnProp,
        DisplayRowViewModel? currentOrSelectedItem,
        string currentCellColProp)
    {
        if (isKeyboardInvocation)
        {
            return currentOrSelectedItem is null
                ? new ContextMenuTargetResolution(false, null, string.Empty)
                : new ContextMenuTargetResolution(true, currentOrSelectedItem, currentCellColProp ?? string.Empty);
        }

        return hitRowItem is null
            ? new ContextMenuTargetResolution(false, null, string.Empty)
            : new ContextMenuTargetResolution(true, hitRowItem, hitColumnProp ?? string.Empty);
    }

    private List<DisplayRowViewModel> GetSelectedResultRows() =>
        GetSelectedResultRowsCapped(dgResults);

    private int GetSelectedResultRowsTotalCount() =>
        dgResults?.SelectedItems.Count ?? 0;

    private void ClearPendingRightClickTarget()
    {
        _rightClickItem = null;
        _rightClickColProp = string.Empty;
        _hasRightClickColProp = false;
    }

    private void OnResultsSelectAllCanExecute(object sender, CanExecuteRoutedEventArgs e)
    {
        e.CanExecute = dgResults is { SelectionMode: not DataGridSelectionMode.Single, Items.Count: > 0 };
        e.Handled = true;
    }

    private void OnResultsSelectAllExecuted(object sender, ExecutedRoutedEventArgs e)
    {
        if (dgResults is null)
        {
            return;
        }

        _ = TryExecuteSelectAll(dgResults, ViewModel);
        e.Handled = true;
    }

    private void OnResultsCopyCanExecute(object sender, CanExecuteRoutedEventArgs e)
    {
        e.CanExecute = CanExecuteResultsCopy(dgResults, ViewModel, out bool handled);
        e.Handled = handled;
    }

    private void OnResultsCopyExecuted(object sender, ExecutedRoutedEventArgs e)
    {
        _ = TryHandleResultsCopyCommand(dgResults, ViewModel, out bool handled);
        if (handled)
        {
            e.Handled = true;
        }
    }

    private void OnResultsPreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        ClearPendingRightClickTarget();

        if (ViewModel is null || dgResults is null) return;

        var source = e.OriginalSource as DependencyObject;
        if (source is null) return;

        if (FindVisualAncestor<DataGridColumnHeader>(source) is not null ||
            FindVisualAncestor<ScrollBar>(source) is not null)
        {
            return;
        }

        var cell = FindVisualAncestor<DataGridCell>(source);
        var row = cell is not null
            ? DataGridRow.GetRowContainingElement(cell) ?? FindVisualAncestor<DataGridRow>(cell)
            : FindVisualAncestor<DataGridRow>(source);
        if (row?.Item is not DisplayRowViewModel item) return;

        if (!row.IsSelected && !dgResults.SelectedItems.Contains(item))
        {
            dgResults.SelectedItem = item;
        }

        _rightClickItem = item;
        _rightClickColProp = cell is not null
            ? GridActionsViewModel.GetColumnProperty(cell.Column)
            : string.Empty;
        _hasRightClickColProp = true;
    }

    private void OnResultsContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        DisplayRowViewModel? hitItem = _rightClickItem;
        string hitColProp = _hasRightClickColProp ? _rightClickColProp : string.Empty;
        ClearPendingRightClickTarget();

        if (ViewModel is not { } vm || dgResults is null)
        {
            e.Handled = true;
            return;
        }

        bool isKeyboardInvocation = e.CursorLeft < 0 && e.CursorTop < 0;
        var currentOrSelectedItem = dgResults.CurrentItem as DisplayRowViewModel ?? dgResults.SelectedItem as DisplayRowViewModel;
        string currentCellColProp = GridActionsViewModel.GetColumnProperty(dgResults.CurrentCell.Column);

        var resolution = ResolveContextMenuTarget(
            isKeyboardInvocation,
            hitItem,
            hitColProp,
            currentOrSelectedItem,
            currentCellColProp);

        if (!resolution.ShouldOpen || resolution.TargetItem is null)
        {
            e.Handled = true;
            return;
        }

        _resultsMenuGeneration++;
        int selectedCount = Math.Max(1, dgResults.SelectedItems.Count);
        vm.GridActions.UpdateContextMenuState(
            resolution.TargetItem,
            resolution.ColumnProperty,
            selectedCount,
            vm.Settings.MachinesByName);
    }

    private void OnResultsContextMenuClosed(object sender, RoutedEventArgs e)
    {
        int gen = _resultsMenuGeneration;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() =>
        {
            if (gen == _resultsMenuGeneration && ViewModel is { } vm)
            {
                vm.GridActions.LastRightClickedItem = null;
                vm.GridActions.LastRightClickedColProp = string.Empty;
            }
        }));
    }

    private async void OnResultsMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ViewModel is not { } vm) return;

        var cell = FindVisualAncestor<DataGridCell>(e.OriginalSource as DependencyObject);
        if (cell?.DataContext is not DisplayRowViewModel item) return;

        await HandleResultsMouseDoubleClickCoreAsync(vm, item, cell.Column);
    }

    internal static async Task HandleResultsMouseDoubleClickCoreAsync(
        MainViewModel vm,
        DisplayRowViewModel item,
        DataGridColumn? column)
    {
        try
        {
            string colHeader = column?.Header switch
            {
                TextBlock tb => tb.Text,
                string s => s,
                null => string.Empty,
                var other => other.ToString() ?? string.Empty
            };
            string colProp = GridActionsViewModel.GetColumnProperty(column);
            await vm.CopyDoubleClickedCellAsync(item, colProp, colHeader);
        }
        catch (Exception ex)
        {
            vm.ReportUnexpectedUiError(ex, "CopyDoubleClickedCell");
        }
    }

    private void OnResultsPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (dgResults is null) return;

        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (TryHandleResultsShortcut(
                ViewModel,
                key,
                Keyboard.Modifiers,
                dgResults.SelectedItem as DisplayRowViewModel,
                GetSelectedResultRows))
        {
            e.Handled = true;
        }
    }

    internal static bool TryHandleResultsShortcut(
        MainViewModel? vm,
        Key key,
        ModifierKeys modifiers,
        DisplayRowViewModel? selectedRow,
        Func<IReadOnlyList<DisplayRowViewModel>>? getSelectedRows)
    {
        if (vm is null)
        {
            return false;
        }

        if (key == Key.Enter &&
            modifiers == ModifierKeys.None &&
            selectedRow is not null)
        {
            if (vm.ShowMesDetailCommand.CanExecute(selectedRow))
            {
                vm.ShowMesDetailCommand.Execute(selectedRow);
                return true;
            }

            return false;
        }

        if (key == Key.C && modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
        {
            var selectedRows = getSelectedRows?.Invoke() ?? [];
            if (vm.CopyRowWithHeaderCommand.CanExecute(selectedRows))
            {
                vm.CopyRowWithHeaderCommand.Execute(selectedRows);
            }
            return true;
        }

        if (key == Key.C && modifiers == ModifierKeys.Control)
        {
            var selectedRows = getSelectedRows?.Invoke() ?? [];
            if (vm.CopyRowCommand.CanExecute(selectedRows))
            {
                vm.CopyRowCommand.Execute(selectedRows);
            }
            return true;
        }

        return false;
    }

    internal static T? FindVisualAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T match) return match;

            current = current is Visual or Visual3D
                ? VisualTreeHelper.GetParent(current) ?? LogicalTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }
        return null;
    }
}
