using System.IO;
using System.Windows.Input;
using OTPSoftware.App.Interfaces;
using OTPSoftware.App.Services;

namespace OTPSoftware.App.ViewModels;

/// <summary>
/// Bindable machine configuration row for icMachines in MainWindow.xaml.
/// Uses C# 14 <c>field</c> keyword in all property setters and notifies optional callbacks on changes.
/// </summary>
public sealed class MachineRowViewModel : ViewModelBase
{
    internal const string LogFileDialogFilter = "Log Files (*.log)|*.log|Text Files (*.txt)|*.txt|All Files (*.*)|*.*";

    private readonly Action<MachineRowViewModel>? _onChanged;
    private readonly Func<MachineRowViewModel, string, Task>? _onBrowseRequested;
    private readonly Func<bool>? _canEditConfig;
    private readonly IDialogService _dialogService;
    private readonly ILocalizationService _localization;

    public MachineRowViewModel(
        string name,
        bool enabled = true,
        string color = "#74B9FF",
        string bgColor = "#1B3B52",
        string logPath = "",
        string mesLogPath = "",
        Action<MachineRowViewModel>? onChanged = null,
        Func<MachineRowViewModel, string, Task>? onBrowseRequested = null,
        IDialogService? dialogService = null,
        ILocalizationService? localizationService = null,
        string unloadLogPath = "",
        Func<bool>? canEditConfig = null)
    {
        _localization = localizationService ?? LocalizationService.Default;
        Name = name;
        Enabled = enabled;
        Color = color;
        BgColor = bgColor;
        LogPath = logPath;
        MesLogPath = mesLogPath;
        UnloadLogPath = unloadLogPath;

        _onChanged = onChanged;
        _onBrowseRequested = onBrowseRequested;
        _canEditConfig = canEditConfig;
        _dialogService = dialogService ?? new WpfDialogService();
        RefreshLocalization();

        BrowseLogCommand = new AsyncRelayCommand(
            ExecuteBrowseLogAsync,
            CanExecuteBrowseLog,
            HandleBrowseLogError);
    }

    public void RefreshLocalization()
    {
        EnableToolTip = _localization.Format("Tip_EnableMachineFormat", Name);
        PathToolTip = _localization.Format("Tip_OtpPathFormat", Name);
        UnloadPathToolTip = _localization.Format("Tip_UnloadPathFormat", Name);
        MesPathToolTip = _localization.Format("Tip_MesPathFormat", Name);
    }

    public string Name
    {
        get => field;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged();
                if (_localization is not null)
                {
                    RefreshLocalization();
                }
            }
        }
    } = string.Empty;

    public bool Enabled
    {
        get => field;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged();
                _onChanged?.Invoke(this);
            }
        }
    } = true;

    public string Color
    {
        get => field;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged();
            }
        }
    } = "#74B9FF";

    public string BgColor
    {
        get => field;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged();
            }
        }
    } = "#1B3B52";

    public string LogPath
    {
        get => field;
        set
        {
            if (field != value)
            {
                field = value ?? string.Empty;
                OnPropertyChanged();
                _onChanged?.Invoke(this);
            }
        }
    } = string.Empty;

    public string MesLogPath
    {
        get => field;
        set
        {
            if (field != value)
            {
                field = value ?? string.Empty;
                OnPropertyChanged();
                _onChanged?.Invoke(this);
            }
        }
    } = string.Empty;

    public string UnloadLogPath
    {
        get => field;
        set
        {
            if (field != value)
            {
                field = value ?? string.Empty;
                OnPropertyChanged();
                _onChanged?.Invoke(this);
            }
        }
    } = string.Empty;

    public string EnableToolTip
    {
        get => field;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged();
            }
        }
    } = string.Empty;

    public string PathToolTip
    {
        get => field;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged();
            }
        }
    } = string.Empty;

    public string UnloadPathToolTip
    {
        get => field;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged();
            }
        }
    } = string.Empty;

    public string MesPathToolTip
    {
        get => field;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged();
            }
        }
    } = string.Empty;

    public ICommand BrowseLogCommand { get; }

    internal void NotifyCanEditChanged()
    {
        if (BrowseLogCommand is AsyncRelayCommand asyncCmd)
        {
            asyncCmd.RaiseCanExecuteChanged();
        }
    }

    private bool CanExecuteBrowseLog(object? parameter) =>
        (_canEditConfig?.Invoke() ?? true) &&
        (parameter is null ||
         (parameter is string kind &&
          (string.Equals(kind, "OTP", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(kind, "MES", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(kind, "UNLOAD", StringComparison.OrdinalIgnoreCase))));

    private void HandleBrowseLogError(Exception ex)
    {
        try
        {
            _dialogService.ShowMessage(ex.Message, Name, DialogMessageSeverity.Error);
        }
        catch
        {
        }
    }

    private Task ExecuteBrowseLogAsync(object? parameter)
    {
        if (_canEditConfig is not null && !_canEditConfig())
            return Task.CompletedTask;

        string kind = parameter as string ?? "OTP";
        if (_onBrowseRequested is not null)
        {
            return _onBrowseRequested(this, kind);
        }

        bool isMes = string.Equals(kind, "MES", StringComparison.OrdinalIgnoreCase);
        bool isUnload = string.Equals(kind, "UNLOAD", StringComparison.OrdinalIgnoreCase);
        string titleKey = isMes
            ? "Dlg_SelectMesTitleFormat"
            : isUnload
                ? "Dlg_SelectUnloadTitleFormat"
                : "Dlg_SelectOtpTitleFormat";
        string title = _localization.Format(titleKey, Name);
        string? selectedPath = _dialogService.ShowOpenFileDialog(
            title,
            LogFileDialogFilter);

        if (!string.IsNullOrWhiteSpace(selectedPath))
        {
            if (isMes)
            {
                MesLogPath = selectedPath;
            }
            else if (isUnload)
            {
                UnloadLogPath = selectedPath;
            }
            else
            {
                LogPath = selectedPath;
                Enabled = true;
                string? parentDir = Path.GetDirectoryName(selectedPath);
                if (!string.IsNullOrWhiteSpace(parentDir) && string.IsNullOrWhiteSpace(MesLogPath))
                {
                    MesLogPath = Path.Combine(parentDir, "MES_1.log");
                }
                if (string.IsNullOrWhiteSpace(UnloadLogPath))
                {
                    UnloadLogPath = OTPSoftware.Core.Services.SettingsService.ResolveUnloadLogPath(selectedPath);
                }
            }
        }

        return Task.CompletedTask;
    }
}
