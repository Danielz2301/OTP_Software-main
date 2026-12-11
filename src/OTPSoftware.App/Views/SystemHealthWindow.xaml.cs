namespace OTPSoftware.App.Views;

using System.Windows;
using System.Windows.Input;
using System.Windows.Markup;
using OTPSoftware.App.Interfaces;
using OTPSoftware.App.Services;
using OTPSoftware.App.ViewModels;

/// <summary>
/// Interaction logic for SystemHealthWindow.xaml, displaying live process memory, 15-day SQLite storage,
/// SMB read telemetry, host circuit breakers, and recent error log entries.
/// </summary>
public partial class SystemHealthWindow : Window
{
    private readonly SystemHealthViewModel _viewModel;
    private readonly ILocalizationService _localization;

    public SystemHealthWindow(SystemHealthViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);

        InitializeComponent();
        _viewModel = viewModel;
        _localization = viewModel.Localization;
        Language = XmlLanguage.GetLanguage(LocalizationService.GetIetfLanguageTag(_localization.CurrentLanguage));
        DataContext = viewModel;

        viewModel.RequestClose += OnRequestClose;
        LanguageChangedEventManager.AddHandler(_localization, OnLanguageChanged);
        Loaded += OnWindowLoaded;
        PreviewKeyDown += OnWindowPreviewKeyDown;
        Closed += OnWindowClosed;
    }

    private async void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnWindowLoaded;
        await _viewModel.RefreshAsync();
    }

    private void OnRequestClose() => Close();

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Escape)
        {
            e.Handled = true;
            Close();
        }
    }

    private void OnLanguageChanged(object? sender, LanguageChangedEventArgs e)
    {
        try
        {
            Language = XmlLanguage.GetLanguage(LocalizationService.GetIetfLanguageTag(e.LanguageCode));
        }
        catch
        {
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        Loaded -= OnWindowLoaded;
        Closed -= OnWindowClosed;
        PreviewKeyDown -= OnWindowPreviewKeyDown;
        LanguageChangedEventManager.RemoveHandler(_localization, OnLanguageChanged);
        _viewModel.RequestClose -= OnRequestClose;
        _viewModel.Dispose();
    }
}
