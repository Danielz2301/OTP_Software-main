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
/// Interaction logic for MesDetailWindow.xaml, coordinating single-panel MES Parameter Details,
/// the AOI Spatial Defect Inspector viewport focus/zoom sync, and power-user keyboard shortcuts.
/// </summary>
public partial class MesDetailWindow : Window
{
    private readonly MesDetailViewModel _viewModel;
    private readonly ILocalizationService _localization;

    public MesDetailWindow(MesDetailViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);

        InitializeComponent();
        _viewModel = viewModel;
        _localization = viewModel.Localization;
        Language = XmlLanguage.GetLanguage(LocalizationService.GetIetfLanguageTag(_localization.CurrentLanguage));
        DataContext = viewModel;
        spatialMapCanvas?.SetLocalizationService(_localization);

        viewModel.RequestClose += OnRequestClose;
        viewModel.ResetZoomRequested += OnViewModelResetZoomRequested;
        viewModel.FocusDefectRequested += OnViewModelFocusDefectRequested;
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
        _viewModel.FocusDefectRequested -= OnViewModelFocusDefectRequested;
        spatialMapCanvas?.Detach();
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
    }

    private void OnViewModelResetZoomRequested(object? sender, EventArgs e)
    {
        spatialMapCanvas?.ResetViewport(animate: true);
    }

    private void OnViewModelFocusDefectRequested(object? sender, AoiDefectRowViewModel? row)
    {
        if (row is null)
            return;

        dgDefects?.ScrollIntoView(row);

        if (spatialMapCanvas is not null && !spatialMapCanvas.IsHandlingCanvasClick)
        {
            spatialMapCanvas.FocusOnDefect(row, animate: true);
        }
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (key == Key.Escape)
        {
            if (e.OriginalSource is DependencyObject source && FindAncestor<ComboBox>(source) is { IsDropDownOpen: true })
                return;

            if (!ReferenceEquals(Keyboard.FocusedElement, txtParameterSearch))
            {
                e.Handled = true;
                Close();
            }
            return;
        }

        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            switch (key)
            {
                case Key.F:
                    txtParameterSearch.Focus();
                    txtParameterSearch.SelectAll();
                    e.Handled = true;
                    break;
                case Key.D0:
                case Key.NumPad0:
                    if (_viewModel.ResetImageZoomCommand.CanExecute(null))
                    {
                        _viewModel.ResetImageZoomCommand.Execute(null);
                    }
                    e.Handled = true;
                    break;
            }
            return;
        }
    }

    private void OnParameterSearchPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape &&
            (!string.IsNullOrEmpty(_viewModel.ParameterSearchText) || _viewModel.ShowNgOnly))
        {
            _viewModel.ParameterSearchText = string.Empty;
            _viewModel.ShowNgOnly = false;
            e.Handled = true;
        }
    }

    private void OnDefectGridMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (FindAncestor<DataGridRow>(e.OriginalSource as DependencyObject) is null)
            return;

        if (dgDefects?.SelectedItem is AoiDefectRowViewModel row)
        {
            spatialMapCanvas?.FocusOnDefect(row, animate: true);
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
