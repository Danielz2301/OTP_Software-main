namespace OTPSoftware.App.Views;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using OTPSoftware.App.Interfaces;
using OTPSoftware.App.Services;
using OTPSoftware.App.ViewModels;

/// <summary>
/// Interaction logic for ShiftHeatmapWindow.xaml, hosting the modeless AOI Shift Defect Heatmap,
/// 5-facet filtering, matched hotspot panel table, and drill-down into <see cref="MesDetailWindow"/>.
/// </summary>
public partial class ShiftHeatmapWindow : Window
{
    private readonly ShiftHeatmapViewModel _viewModel;
    private readonly ILocalizationService _localization;

    public ShiftHeatmapWindow(ShiftHeatmapViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);

        InitializeComponent();
        _viewModel = viewModel;
        _localization = viewModel.Localization;
        Language = XmlLanguage.GetLanguage(LocalizationService.GetIetfLanguageTag(_localization.CurrentLanguage));
        if (Resources["AoiFilterAllConverter"] is Inspectors.AoiFilterDisplayConverter filterConverter)
        {
            filterConverter.Localization = _localization;
        }
        DataContext = viewModel;
        heatmapCanvas?.SetLocalizationService(_localization);

        viewModel.RequestClose += OnRequestClose;
        viewModel.ResetZoomRequested += OnViewModelResetZoomRequested;
        LanguageChangedEventManager.AddHandler(_localization, OnLanguageChanged);
        PreviewKeyDown += OnWindowPreviewKeyDown;
        Closed += OnWindowClosed;
    }

    private void OnRequestClose() => Close();

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        Closed -= OnWindowClosed;
        PreviewKeyDown -= OnWindowPreviewKeyDown;
        LanguageChangedEventManager.RemoveHandler(_localization, OnLanguageChanged);
        _viewModel.RequestClose -= OnRequestClose;
        _viewModel.ResetZoomRequested -= OnViewModelResetZoomRequested;
        heatmapCanvas?.Detach();
        _viewModel.Dispose();
    }

    private void OnLanguageChanged(object? sender, LanguageChangedEventArgs e)
    {
        try
        {
            Language = XmlLanguage.GetLanguage(LocalizationService.GetIetfLanguageTag(e.LanguageCode));
        }
        catch
        {
            // Ignore non-standard language tag assignment errors
        }

        cmbFilterMachine?.Items.Refresh();
        cmbFilterWorkStation?.Items.Refresh();
        cmbFilterCamera?.Items.Refresh();
        cmbFilterDefectName?.Items.Refresh();
        cmbFilterPic?.Items.Refresh();
    }

    private void OnViewModelResetZoomRequested(object? sender, EventArgs e)
    {
        heatmapCanvas?.ResetViewport(animate: true);
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (key == Key.Escape)
        {
            if (e.OriginalSource is DependencyObject source && FindAncestor<ComboBox>(source) is { IsDropDownOpen: true })
                return;

            e.Handled = true;
            Close();
            return;
        }

        if (Keyboard.Modifiers == ModifierKeys.Control && key is Key.D0 or Key.NumPad0)
        {
            if (_viewModel.ResetZoomCommand.CanExecute(null))
            {
                _viewModel.ResetZoomCommand.Execute(null);
            }
            e.Handled = true;
        }
    }

    private void OnHotspotGridMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (FindAncestor<DataGridRow>(e.OriginalSource as DependencyObject) is null)
            return;

        if (dgHotspotPanels?.SelectedItem is AoiHotspotPanelRowViewModel row &&
            _viewModel.InspectHotspotPanelCommand.CanExecute(row))
        {
            _viewModel.InspectHotspotPanelCommand.Execute(row);
        }
    }

    private void OnHotspotGridPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter &&
            dgHotspotPanels?.SelectedItem is AoiHotspotPanelRowViewModel row &&
            _viewModel.InspectHotspotPanelCommand.CanExecute(row))
        {
            _viewModel.InspectHotspotPanelCommand.Execute(row);
            e.Handled = true;
        }
    }

    private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T match)
                return match;

            current = current is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return null;
    }
}
