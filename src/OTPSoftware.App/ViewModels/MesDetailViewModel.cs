namespace OTPSoftware.App.ViewModels;

using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using OTPSoftware.App.Interfaces;
using OTPSoftware.App.Services;
using OTPSoftware.Core.Display;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;
using OTPSoftware.Core.Services;

/// <summary>
/// ViewModel for the dark-mode MES Parameter Details &amp; single-panel AOI Defect Map dialog window.
/// Coordinates per-panel defect table inspection, async MES fallback loading, and camera folder launch.
/// Uses C# 14 <c>field</c> contextual keyword in property setters.
/// </summary>
public sealed class MesDetailViewModel : ViewModelBase, IDisposable
{
    public const double MinImageZoom = 1.0;
    public const double MaxImageZoom = 8.0;

    private enum MesLoadBannerKind
    {
        None = 0,
        Error = 1,
        Unreachable = 2,
        NotConfigured = 3,
        NoData = 4
    }

    private readonly ILocalizationService _localization;
    private readonly IAoiDefectDictionaryService _defectDictionary;
    private readonly IReadOnlyList<CameraImageConfig>? _cameraConfigs;
    private readonly Func<DisplayRowViewModel, Task>? _openImageFolderAsync;
    private readonly Func<DisplayRowViewModel, Action<string, DialogMessageSeverity>?, CancellationToken, Task>? _openImageFolderWithFeedbackAsync;
    private readonly Func<DisplayRowViewModel, CameraTargetSide, Action<string, DialogMessageSeverity>?, CancellationToken, Task>? _openImageFolderSideWithFeedbackAsync;
    private readonly Func<DisplayRowViewModel, CancellationToken, Task<MesDetailLoadPayload?>>? _mesFallbackLoaderAsync;
    private readonly Func<string, Task<bool>>? _clipboardWriterAsync;

    private DisplayRowViewModel _item;
    private IReadOnlyList<MesPanelDetailRecord> _details;
    private long _loadGeneration;
    private List<MesParameterRow> _sortedParameters = [];
    private DispatcherTimer? _searchDebounceTimer;
    private readonly CancellationTokenSource _windowCts = new();
    private CancellationTokenSource? _mesFallbackCts;
    private int _isOpeningImageFolderGuard;
    private MesLoadBannerKind _mesBannerKind;
    private string _mesBannerDetail = string.Empty;
    private bool _hasClipboardLockedError;
    private string _rawMesResult = string.Empty;
    private string _rawAoiResult = string.Empty;
    private string _rawAoiDefectCode = string.Empty;
    private string _rawAoiDefectGrade = string.Empty;
    private string _rawDefectCodes = string.Empty;
    private bool _allowItemAoiFallback = true;
    private bool _defectCodesFromOtp;
    private bool _hasCopiedPanel;
    private bool _hasCopiedTable;
    private bool _suppressSelectedRunApply;
    private string _builtDefectCodeContext = string.Empty;
    private volatile bool _disposed;

    public MesDetailViewModel(
        DisplayRowViewModel item,
        IReadOnlyList<MesPanelDetailRecord> details,
        string mesLogPath,
        BackgroundMonitorService? backgroundMonitor = null,
        IReadOnlyList<CameraImageConfig>? cameraConfigs = null,
        ILocalizationService? localizationService = null,
        IAoiDefectDictionaryService? defectDictionary = null,
        Func<DisplayRowViewModel, Task>? openImageFolderAsync = null,
        Func<DisplayRowViewModel, CancellationToken, Task<MesDetailLoadPayload?>>? mesFallbackLoaderAsync = null,
        Func<DisplayRowViewModel, Action<string, DialogMessageSeverity>?, CancellationToken, Task>? openImageFolderWithFeedbackAsync = null,
        Func<string, Task<bool>>? clipboardWriterAsync = null,
        Func<DisplayRowViewModel, CameraTargetSide, Action<string, DialogMessageSeverity>?, CancellationToken, Task>? openImageFolderSideWithFeedbackAsync = null)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(details);

        _item = item;
        _details = details;
        _ = backgroundMonitor;
        _cameraConfigs = cameraConfigs;
        _localization = localizationService ?? LocalizationService.Default;
        _defectDictionary = defectDictionary ?? AoiDefectDictionaryService.Default;
        _openImageFolderAsync = openImageFolderAsync;
        _openImageFolderWithFeedbackAsync = openImageFolderWithFeedbackAsync;
        _openImageFolderSideWithFeedbackAsync = openImageFolderSideWithFeedbackAsync;
        _mesFallbackLoaderAsync = mesFallbackLoaderAsync;
        _clipboardWriterAsync = clipboardWriterAsync;

        CopyButtonText = _localization.Get("MesDetail_CopyTableBtn");
        CopyPanelButtonText = _localization.Get("MesDetail_CopyPanel");

        CopyCommand = new AsyncRelayCommand(
            CopyParameterTableAsync,
            onError: ex =>
            {
                IsCopyStatusError = true;
                _hasClipboardLockedError = false;
                CopyStatusMessage = _localization.Format("MesDetail_CopyErrorFormat", ex.Message);
            });
        CopyPanelCommand = new AsyncRelayCommand(
            CopyPanelAsync,
            onError: ex =>
            {
                IsCopyStatusError = true;
                _hasClipboardLockedError = false;
                CopyStatusMessage = _localization.Format("MesDetail_CopyErrorFormat", ex.Message);
            });
        CloseCommand = new RelayCommand(() => RequestClose?.Invoke());
        ClearParameterSearchCommand = new RelayCommand(() => ParameterSearchText = string.Empty);

        ZoomInImageCommand = new RelayCommand(() => ZoomImageBy(1.25));
        ZoomOutImageCommand = new RelayCommand(() => ZoomImageBy(1.0 / 1.25));
        ResetImageZoomCommand = new RelayCommand(ResetImageZoom);

        FocusDefectCommand = new RelayCommand(param => FocusDefect(param as AoiDefectRowViewModel));
        OpenImageFolderCommand = new AsyncRelayCommand(
            () => OpenImageFolderCoreAsync(requestedSide: null),
            () => CanOpenImageFolder,
            onError: ex => ErrorLoggerService.Default.LogException(ex, "MesDetailViewModel.OpenImageFolderCommand"));
        OpenLeftImageFolderCommand = new AsyncRelayCommand(
            () => OpenImageFolderCoreAsync(CameraTargetSide.Left),
            () => CanOpenSplitImageFolder,
            onError: ex => ErrorLoggerService.Default.LogException(ex, "MesDetailViewModel.OpenLeftImageFolderCommand"));
        OpenRightImageFolderCommand = new AsyncRelayCommand(
            () => OpenImageFolderCoreAsync(CameraTargetSide.Right),
            () => CanOpenSplitImageFolder,
            onError: ex => ErrorLoggerService.Default.LogException(ex, "MesDetailViewModel.OpenRightImageFolderCommand"));
        RetryMesLoadCommand = new AsyncRelayCommand(
            RetryMesLoadAsync,
            () => CanRetryMesLoad,
            onError: ex => ErrorLoggerService.Default.LogException(ex, "MesDetailViewModel.RetryMesLoadCommand"));

        ApplyLoadedItemState(item, details, mesLogPath, allowMesFallback: true);

        LanguageChangedEventManager.AddHandler(_localization, OnLanguageChanged);
    }

    public event Action? RequestClose;

    public event EventHandler? ImageZoomChanged;

    public event EventHandler? ResetZoomRequested;

    public event EventHandler<AoiDefectRowViewModel?>? FocusDefectRequested;

    public ILocalizationService Localization => _localization;

    internal IAoiDefectDictionaryService DefectDictionary => _defectDictionary;

    internal bool HasOpenImageFolderCallback => _openImageFolderAsync is not null || _openImageFolderWithFeedbackAsync is not null || _openImageFolderSideWithFeedbackAsync is not null;

    internal bool HasMesFallbackLoader => _mesFallbackLoaderAsync is not null;

    public string PanelName
    {
        get => field;
        private set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged();
                NotifyImageFolderCommandsCanExecuteChanged();
            }
        }
    } = string.Empty;

    public string Source
    {
        get => field;
        private set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    public string Pmnt
    {
        get => field;
        private set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    public string MesLogPath
    {
        get => field;
        private set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged();
            }
        }
    } = string.Empty;

    public string TimeFormatted
    {
        get => field;
        private set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    public string BluName
    {
        get => field;
        private set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "-";

    public string RoiLocation
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "-";

    public string DefectCodes
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "-";

    public bool IsMultiRun
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    }

    public ObservableCollection<string> RunItems
    {
        get => field;
        set { if (!ReferenceEquals(field, value)) { field = value; OnPropertyChanged(); } }
    } = [];

    public int SelectedRunIndex
    {
        get => field;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged();
                if (!_suppressSelectedRunApply && value >= 0 && value < _details.Count)
                {
                    ApplyEntry(_details[value]);
                }
            }
        }
    } = -1;

    public string LogTime
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    public string TestResultText
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    public string TestResultForeground
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "#10B981";

    public string OtpStatusText
    {
        get => field;
        private set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "OK";

    public string OtpStatusForeground
    {
        get => field;
        private set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "#10B981";

    public string AoiStatusText
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    public string AoiStatusForeground
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "#94A3B8";

    public string AoiWorkStation
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "-";

    public string TaktTimeDisplay
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "-";

    public ObservableCollection<MesParameterRow> Parameters
    {
        get => field;
        set { if (!ReferenceEquals(field, value)) { field = value; OnPropertyChanged(); } }
    } = [];

    public string ParameterSearchText
    {
        get => field;
        set
        {
            string normalized = value ?? string.Empty;
            if (!string.Equals(field, normalized, StringComparison.Ordinal))
            {
                field = normalized;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasParameterSearchText));
                if (normalized.Length == 0 || Application.Current?.Dispatcher is null)
                {
                    ApplyParameterFilter();
                }
                else
                {
                    ScheduleParameterFilter();
                }
            }
        }
    } = string.Empty;

    public bool ShowNgOnly
    {
        get => field;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged();
                ApplyParameterFilter();
            }
        }
    }

    public int TotalParameterCount
    {
        get => field;
        private set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ParameterCountSummary));
            }
        }
    }

    public int NgParameterCount
    {
        get => field;
        private set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasNgParameters));
                OnPropertyChanged(nameof(NgFilterLabel));
            }
        }
    }

    public int FilteredParameterCount
    {
        get => field;
        private set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ParameterCountSummary));
            }
        }
    }

    public string CopyStatusMessage
    {
        get => field;
        private set
        {
            if (!string.Equals(field, value, StringComparison.Ordinal))
            {
                field = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasCopyStatusMessage));
            }
        }
    } = string.Empty;

    public bool HasNgParameters => NgParameterCount > 0;

    public bool HasParameterSearchText => !string.IsNullOrEmpty(ParameterSearchText);

    public bool HasCopyStatusMessage => !string.IsNullOrEmpty(CopyStatusMessage);

    public bool IsCopyStatusError
    {
        get => field;
        private set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged();
            }
        }
    }

    public string NgFilterLabel => _localization.Format("MesDetail_NgOnlyFormat", NgParameterCount);

    public string ParameterCountSummary =>
        FilteredParameterCount == TotalParameterCount
            ? _localization.Format("MesDetail_ParamCountFormat", TotalParameterCount)
            : _localization.Format("MesDetail_ParamFilteredCountFormat", FilteredParameterCount, TotalParameterCount);

    public string CopyButtonText
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    public string CopyPanelButtonText
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    // --- Panel Map Spatial Zoom ---

    public double ZoomFactor
    {
        get => ImageZoomFactor;
        set => ImageZoomFactor = value;
    }

    public double ImageZoomFactor
    {
        get => field;
        set
        {
            double clamped = Math.Clamp(value, MinImageZoom, MaxImageZoom);
            if (Math.Abs(field - clamped) > 0.0001)
            {
                field = clamped;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ZoomFactor));
                OnPropertyChanged(nameof(ImageZoomText));
                ImageZoomChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    } = MinImageZoom;

    public string ImageZoomText => $"{(int)Math.Round(ImageZoomFactor * 100)}%";

    public void ZoomImageBy(double multiplier)
    {
        ImageZoomFactor = Math.Clamp(ImageZoomFactor * multiplier, MinImageZoom, MaxImageZoom);
    }

    public void ResetImageZoom()
    {
        ResetZoomRequested?.Invoke(this, EventArgs.Empty);
        bool changed = Math.Abs(ImageZoomFactor - MinImageZoom) > 0.0001;
        ImageZoomFactor = MinImageZoom;
        if (!changed)
        {
            ImageZoomChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    // --- Panel Map State ---

    public ObservableCollection<AoiDefectRowViewModel> DefectRows
    {
        get => field;
        private set { if (!ReferenceEquals(field, value)) { field = value; OnPropertyChanged(); } }
    } = [];

    public AoiDefectRowViewModel? SelectedDefectRow
    {
        get => field;
        set
        {
            if (!ReferenceEquals(field, value))
            {
                field = value;
                OnPropertyChanged();
                FocusDefectRequested?.Invoke(this, value);
            }
        }
    }

    public AoiAbnormalKind ActiveAbnormalKind
    {
        get => field;
        private set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasPanelDefectPoints));
                OnPropertyChanged(nameof(HasSpatialEmptyOverlay));
                OnPropertyChanged(nameof(SpatialEmptyStateMessage));
            }
        }
    } = AoiAbnormalKind.None;

    public bool HasPanelDefectPoints => ActiveAbnormalKind == AoiAbnormalKind.None && DefectRows.Count > 0;

    public bool HasSpatialEmptyOverlay => !HasPanelDefectPoints;

    public string SpatialEmptyStateMessage
    {
        get
        {
            if (ActiveAbnormalKind == AoiAbnormalKind.PicAbnormal)
            {
                return _localization.Format("MesDetail_EmptyPicAbnormalFormat", _defectDictionary.GetPicAbnormalCode(Source));
            }

            if (ActiveAbnormalKind == AoiAbnormalKind.AlgAbnormal)
            {
                return _localization.Format("MesDetail_EmptyAlgAbnormalFormat", _defectDictionary.GetAlgAbnormalCode(Source));
            }

            if (DefectRows.Count > 0)
            {
                return string.Empty;
            }

            bool isAoiOk = !_allowItemAoiFallback
                ? IsRawOkResult(_rawAoiResult)
                : (_item.IsAoiOk || IsRawOkResult(_rawAoiResult));
            if (isAoiOk)
            {
                return _localization.Get("MesDetail_EmptyAoiOk");
            }

            return _localization.Get("MesDetail_EmptyNoSpatialData");
        }
    }

    public bool HasAbnormalBadges => ActiveAbnormalKind != AoiAbnormalKind.None;

    public string AbnormalBadgeText
    {
        get
        {
            if (ActiveAbnormalKind == AoiAbnormalKind.PicAbnormal)
            {
                return _localization.Format(
                    "MesDetail_AbnormalPanelBadgeFormat",
                    _defectDictionary.GetPicAbnormalCode(Source),
                    _localization.Get("MesDetail_PicAbnormalLabel"));
            }

            if (ActiveAbnormalKind == AoiAbnormalKind.AlgAbnormal)
            {
                return _localization.Format(
                    "MesDetail_AbnormalPanelBadgeFormat",
                    _defectDictionary.GetAlgAbnormalCode(Source),
                    _localization.Get("MesDetail_AlgAbnormalLabel"));
            }

            return string.Empty;
        }
    }

    // --- Async MES Fallback & Footer ---

    public bool IsMesLoading
    {
        get => field;
        private set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(CanRetryMesLoad));
                (RetryMesLoadCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
            }
        }
    }

    public bool CanRetryMesLoad => !_disposed && !IsMesLoading && _mesFallbackLoaderAsync is not null;

    public string MesLoadStatusMessage
    {
        get => field;
        private set
        {
            if (!string.Equals(field, value, StringComparison.Ordinal))
            {
                field = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasMesLoadStatus));
            }
        }
    } = string.Empty;

    public bool HasMesLoadStatus => !string.IsNullOrEmpty(MesLoadStatusMessage);

    public DialogMessageSeverity MesLoadStatusSeverity
    {
        get => field;
        private set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged();
            }
        }
    } = DialogMessageSeverity.Information;

    public bool IsOpeningImageFolder
    {
        get => field;
        private set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged();
                NotifyImageFolderCommandsCanExecuteChanged();
            }
        }
    }

    public string ImageFolderStatusMessage
    {
        get => field;
        private set
        {
            if (!string.Equals(field, value, StringComparison.Ordinal))
            {
                field = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasImageFolderStatus));
            }
        }
    } = string.Empty;

    public bool HasImageFolderStatus => !string.IsNullOrEmpty(ImageFolderStatusMessage);

    public DialogMessageSeverity ImageFolderStatusSeverity
    {
        get => field;
        private set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged();
            }
        }
    } = DialogMessageSeverity.Information;

    public bool HasSplitImageButtons =>
        _cameraConfigs is { Count: >= 2 } &&
        _openImageFolderSideWithFeedbackAsync is not null;

    public bool ShowSingleImageFolderButton => !HasSplitImageButtons;

    public string LeftImageFolderButtonText =>
        _localization.Format("MesDetail_OpenSideImageFolderBtnFormat", MainViewModel.ResolveCameraSideLabel(_cameraConfigs, 0));

    public string RightImageFolderButtonText =>
        _localization.Format("MesDetail_OpenSideImageFolderBtnFormat", MainViewModel.ResolveCameraSideLabel(_cameraConfigs, 1));

    public string LeftImageFolderTooltip =>
        _localization.Format("MesDetail_OpenSideImageFolderTooltipFormat", MainViewModel.ResolveCameraSideLabel(_cameraConfigs, 0));

    public string RightImageFolderTooltip =>
        _localization.Format("MesDetail_OpenSideImageFolderTooltipFormat", MainViewModel.ResolveCameraSideLabel(_cameraConfigs, 1));

    public bool CanOpenImageFolder =>
        !_disposed &&
        !IsOpeningImageFolder &&
        (_openImageFolderWithFeedbackAsync is not null || _openImageFolderAsync is not null) &&
        !string.IsNullOrWhiteSpace(PanelName) &&
        !string.Equals(PanelName, "N/A", StringComparison.OrdinalIgnoreCase);

    public bool CanOpenSplitImageFolder =>
        !_disposed &&
        !IsOpeningImageFolder &&
        HasSplitImageButtons &&
        !string.IsNullOrWhiteSpace(PanelName) &&
        !string.Equals(PanelName, "N/A", StringComparison.OrdinalIgnoreCase);

    public ICommand CopyCommand { get; }

    public ICommand CopyPanelCommand { get; }

    public ICommand CloseCommand { get; }

    public ICommand ClearParameterSearchCommand { get; }

    public ICommand ZoomInImageCommand { get; }

    public ICommand ZoomOutImageCommand { get; }

    public ICommand ResetImageZoomCommand { get; }

    public ICommand FocusDefectCommand { get; }

    public ICommand OpenImageFolderCommand { get; }

    public ICommand OpenLeftImageFolderCommand { get; }

    public ICommand OpenRightImageFolderCommand { get; }

    public ICommand RetryMesLoadCommand { get; }

    private void ApplyLoadedItemState(
        DisplayRowViewModel item,
        IReadOnlyList<MesPanelDetailRecord> details,
        string mesLogPath,
        bool allowMesFallback)
    {
        _item = item;
        _details = details;

        MesLogPath = mesLogPath ?? string.Empty;
        PanelName = item.PanelName ?? string.Empty;
        Source = item.Source ?? string.Empty;
        Pmnt = item.PMNT ?? string.Empty;
        TimeFormatted = item.TimeFormatted ?? string.Empty;
        BluName = !string.IsNullOrWhiteSpace(item.BluName) ? item.BluName : "-";
        RoiLocation = "-";

        _hasCopiedPanel = false;
        CopyPanelButtonText = _localization.Get("MesDetail_CopyPanel");
        _hasCopiedTable = false;
        CopyButtonText = _localization.Get("MesDetail_CopyTableBtn");
        IsCopyStatusError = false;
        _hasClipboardLockedError = false;
        CopyStatusMessage = string.Empty;
        SetMesLoadBanner(MesLoadBannerKind.None);

        ApplyDetailsCore(details);

        if (allowMesFallback &&
            details.Count == 0 &&
            _mesFallbackLoaderAsync is not null &&
            !string.IsNullOrWhiteSpace(PanelName))
        {
            _ = LoadFallbackMesDetailsAsync(item, Volatile.Read(ref _loadGeneration));
        }
    }

    private MesPanelDetailRecord? GetActiveEntry() =>
        SelectedRunIndex >= 0 && SelectedRunIndex < _details.Count
            ? _details[SelectedRunIndex]
            : (_details.Count == 1 ? _details[0] : null);

    private void ApplyDetailsCore(IReadOnlyList<MesPanelDetailRecord> details, bool resetSpatialSelection = true)
    {
        SelectedRunIndex = -1;
        IsMultiRun = details.Count > 1;

        if (details.Count > 1)
        {
            BuildRunItems();
            _suppressSelectedRunApply = true;
            try
            {
                SelectedRunIndex = details.Count - 1;
            }
            finally
            {
                _suppressSelectedRunApply = false;
            }

            ApplyEntry(details[^1], resetSpatialSelection);
        }
        else if (details.Count == 1)
        {
            RunItems = [];
            ApplyEntry(details[0], resetSpatialSelection);
        }
        else
        {
            RunItems = [];
            LogTime = _item.TimeFormatted ?? string.Empty;
            _rawMesResult = _item.MesResult ?? string.Empty;
            TestResultText = LocalizeMesResultText(_rawMesResult);
            TestResultForeground = IsMesFailText(_rawMesResult) ? "#EF4444" : "#10B981";
            ApplyAoiMetadata(entry: null);
            _sortedParameters = [];
            TotalParameterCount = 0;
            NgParameterCount = 0;
            ApplyParameterFilter();
            UpdateOtpStatusPresentation(entry: null);
            UpdateDefectCodesPresentation(entry: null);
            RefreshPanelSpatialState(resetSpatialSelection, entry: null);
        }
    }

    private void ApplyMesFallbackPayload(MesDetailLoadPayload payload)
    {
        _details = payload.Details;
        if (!string.IsNullOrWhiteSpace(payload.MesLogPath))
        {
            MesLogPath = payload.MesLogPath;
        }

        ApplyDetailsCore(payload.Details, resetSpatialSelection: false);
    }

    private async Task RetryMesLoadAsync()
    {
        if (_disposed || _mesFallbackLoaderAsync is null || IsMesLoading)
            return;

        SetMesLoadBanner(MesLoadBannerKind.None);
        long nextGen = Interlocked.Increment(ref _loadGeneration);
        await LoadFallbackMesDetailsAsync(_item, nextGen);
    }

    private void SetMesLoadBanner(MesLoadBannerKind kind, string? detail = null)
    {
        _mesBannerKind = kind;
        _mesBannerDetail = detail?.Trim() ?? string.Empty;
        MesLoadStatusSeverity = kind switch
        {
            MesLoadBannerKind.Error or MesLoadBannerKind.Unreachable => DialogMessageSeverity.Error,
            MesLoadBannerKind.NotConfigured or MesLoadBannerKind.NoData => DialogMessageSeverity.Warning,
            _ => DialogMessageSeverity.Information
        };
        MesLoadStatusMessage = FormatMesLoadBannerMessage();
    }

    private string FormatMesLoadBannerMessage() => _mesBannerKind switch
    {
        MesLoadBannerKind.Error => _localization.Format(
            "MesDetail_MesLoadErrorFormat",
            string.IsNullOrWhiteSpace(_mesBannerDetail) ? "-" : _mesBannerDetail),
        MesLoadBannerKind.Unreachable => _localization.Format(
            "MesDetail_MesUnreachableFormat",
            string.IsNullOrWhiteSpace(_mesBannerDetail) ? (!string.IsNullOrWhiteSpace(Source) ? Source : "-") : _mesBannerDetail),
        MesLoadBannerKind.NotConfigured => _localization.Format(
            "MesDetail_MesNotConfiguredFormat",
            string.IsNullOrWhiteSpace(_mesBannerDetail) ? (!string.IsNullOrWhiteSpace(Source) ? Source : "-") : _mesBannerDetail),
        MesLoadBannerKind.NoData => _localization.Format(
            "MesDetail_MesNoDataFormat",
            string.IsNullOrWhiteSpace(_mesBannerDetail) ? (!string.IsNullOrWhiteSpace(PanelName) ? PanelName : "-") : _mesBannerDetail),
        _ => string.Empty
    };

    private void ApplyEmptyOrFailedMesFallbackBanner(MesDetailLoadPayload? payload)
    {
        if (payload is null)
        {
            SetMesLoadBanner(MesLoadBannerKind.NoData, PanelName);
            return;
        }

        if (!string.IsNullOrWhiteSpace(payload.MesLogPath))
        {
            MesLogPath = payload.MesLogPath;
        }

        if (payload.NotConfigured)
        {
            SetMesLoadBanner(MesLoadBannerKind.NotConfigured, Source);
            return;
        }

        if (!string.IsNullOrWhiteSpace(payload.ErrorMessage))
        {
            SetMesLoadBanner(MesLoadBannerKind.Error, payload.ErrorMessage);
            return;
        }

        if (payload.Unreachable || !payload.FoundFile)
        {
            string normalizedPath = string.Join(
                ", ",
                (payload.MesLogPath ?? string.Empty)
                    .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            SetMesLoadBanner(
                MesLoadBannerKind.Unreachable,
                !string.IsNullOrWhiteSpace(normalizedPath) ? normalizedPath : Source);
            return;
        }

        SetMesLoadBanner(MesLoadBannerKind.NoData, PanelName);
    }

    private async Task LoadFallbackMesDetailsAsync(DisplayRowViewModel targetItem, long expectedGen)
    {
        if (_disposed || _mesFallbackLoaderAsync is null)
            return;

        CancellationToken windowToken;
        try
        {
            windowToken = _windowCts.Token;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        if (_disposed || windowToken.IsCancellationRequested)
            return;

        var cts = CancellationTokenSource.CreateLinkedTokenSource(windowToken);
        CancelCtsOnly(Interlocked.Exchange(ref _mesFallbackCts, cts));

        if (_disposed || Volatile.Read(ref _loadGeneration) != expectedGen || windowToken.IsCancellationRequested)
        {
            Interlocked.CompareExchange(ref _mesFallbackCts, null, cts);
            cts.Dispose();
            return;
        }

        IsMesLoading = true;
        var ct = cts.Token;

        try
        {
            MesDetailLoadPayload? payload = await _mesFallbackLoaderAsync(targetItem, ct);
            if (_disposed ||
                ct.IsCancellationRequested ||
                Volatile.Read(ref _loadGeneration) != expectedGen ||
                !ReferenceEquals(_item, targetItem))
            {
                return;
            }

            await BackgroundMonitorService.InvokeOnUiThreadAsync(() =>
            {
                if (_disposed ||
                    ct.IsCancellationRequested ||
                    Volatile.Read(ref _loadGeneration) != expectedGen ||
                    !ReferenceEquals(_item, targetItem))
                {
                    return;
                }

                if (payload is not null && payload.Details.Count > 0)
                {
                    SetMesLoadBanner(MesLoadBannerKind.None);
                    ApplyMesFallbackPayload(payload);
                }
                else
                {
                    ApplyEmptyOrFailedMesFallbackBanner(payload);
                }
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            ErrorLoggerService.Default.LogException(ex, "MesDetailViewModel.LoadFallbackMesDetailsAsync");
            if (!_disposed &&
                !ct.IsCancellationRequested &&
                Volatile.Read(ref _loadGeneration) == expectedGen &&
                ReferenceEquals(_item, targetItem))
            {
                await BackgroundMonitorService.InvokeOnUiThreadAsync(() =>
                {
                    if (!_disposed &&
                        !ct.IsCancellationRequested &&
                        Volatile.Read(ref _loadGeneration) == expectedGen &&
                        ReferenceEquals(_item, targetItem))
                    {
                        SetMesLoadBanner(MesLoadBannerKind.Error, ex.Message);
                    }
                });
            }
        }
        finally
        {
            if (!_disposed && Volatile.Read(ref _loadGeneration) == expectedGen)
            {
                await BackgroundMonitorService.InvokeOnUiThreadAsync(() =>
                {
                    if (!_disposed && Volatile.Read(ref _loadGeneration) == expectedGen)
                    {
                        IsMesLoading = false;
                    }
                });
            }

            Interlocked.CompareExchange(ref _mesFallbackCts, null, cts);
            cts.Dispose();
        }
    }

    private void RefreshPanelSpatialState(bool resetSelection, MesPanelDetailRecord? entry = null)
    {
        bool useItemSpatial = AllowItemAoiFallback(entry);
        string codeToCheck = useItemSpatial
            ? (!string.IsNullOrWhiteSpace(_rawAoiDefectCode) ? _rawAoiDefectCode : _item.AoiDefectCode)
            : _rawAoiDefectCode;
        _builtDefectCodeContext = codeToCheck ?? string.Empty;

        var previousSelected = resetSelection ? null : SelectedDefectRow;
        if (resetSelection)
        {
            SelectedDefectRow = null;
        }

        ObservableCollection<AoiDefectRowViewModel> rebuilt;
        AoiAbnormalKind abnormal;
        if (useItemSpatial)
        {
            rebuilt = AoiSpatialPalette.BuildSortedDefectRows(
                _item,
                _builtDefectCodeContext,
                _defectDictionary,
                _localization,
                out abnormal);
        }
        else
        {
            string? machineSource = !string.IsNullOrWhiteSpace(Source) ? Source : entry!.Machine;
            rebuilt = AoiSpatialPalette.BuildSortedDefectRows(
                machineSource,
                entry!.AoiDefects,
                entry.AoiAbnormalKind,
                _builtDefectCodeContext,
                _defectDictionary,
                _localization,
                out abnormal);
        }

        DefectRows = rebuilt;
        ActiveAbnormalKind = abnormal;

        if (!resetSelection && previousSelected is not null)
        {
            AoiDefectRowViewModel? matching = null;
            foreach (var candidate in rebuilt)
            {
                if (candidate.Point.Equals(previousSelected.Point) ||
                    (candidate.Rank == previousSelected.Rank &&
                     string.Equals(candidate.DefectCodeDisplay, previousSelected.DefectCodeDisplay, StringComparison.Ordinal)))
                {
                    matching = candidate;
                    break;
                }
            }
            SelectedDefectRow = matching;
        }

        OnPropertyChanged(nameof(HasPanelDefectPoints));
        OnPropertyChanged(nameof(HasSpatialEmptyOverlay));
        OnPropertyChanged(nameof(SpatialEmptyStateMessage));
        NotifyAbnormalBadgeState();
    }

    private void FocusDefect(AoiDefectRowViewModel? row)
    {
        if (row is null)
            return;

        if (!ReferenceEquals(SelectedDefectRow, row))
        {
            SelectedDefectRow = row;
        }
        else
        {
            FocusDefectRequested?.Invoke(this, row);
        }
    }

    private static void DispatchToUiOrInline(Action action)
    {
        Dispatcher? dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            action();
            return;
        }

        if (!dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
        {
            _ = dispatcher.BeginInvoke(action);
        }
    }

    private void NotifyImageFolderCommandsCanExecuteChanged()
    {
        OnPropertyChanged(nameof(CanOpenImageFolder));
        OnPropertyChanged(nameof(CanOpenSplitImageFolder));
        (OpenImageFolderCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (OpenLeftImageFolderCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (OpenRightImageFolderCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
    }

    private async Task OpenImageFolderCoreAsync(CameraTargetSide? requestedSide)
    {
        bool hasTargetCallback = requestedSide.HasValue
            ? _openImageFolderSideWithFeedbackAsync is not null
            : (_openImageFolderWithFeedbackAsync is not null || _openImageFolderAsync is not null);
        if (_disposed ||
            !hasTargetCallback ||
            string.IsNullOrWhiteSpace(PanelName) ||
            string.Equals(PanelName, "N/A", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _isOpeningImageFolderGuard, 1, 0) != 0)
            return;

        CancellationToken windowToken;
        try
        {
            windowToken = _windowCts.Token;
        }
        catch (ObjectDisposedException)
        {
            Volatile.Write(ref _isOpeningImageFolderGuard, 0);
            return;
        }

        if (_disposed || windowToken.IsCancellationRequested)
        {
            Volatile.Write(ref _isOpeningImageFolderGuard, 0);
            return;
        }

        IsOpeningImageFolder = true;
        try
        {
            void ReportImageStatus(string message, DialogMessageSeverity severity)
            {
                DispatchToUiOrInline(() =>
                {
                    if (_disposed || windowToken.IsCancellationRequested)
                        return;

                    ImageFolderStatusSeverity = severity;
                    ImageFolderStatusMessage = message ?? string.Empty;
                });
            }

            if (requestedSide is { } side && _openImageFolderSideWithFeedbackAsync is not null)
            {
                await _openImageFolderSideWithFeedbackAsync(_item, side, ReportImageStatus, windowToken);
            }
            else if (_openImageFolderWithFeedbackAsync is not null)
            {
                await _openImageFolderWithFeedbackAsync(_item, ReportImageStatus, windowToken);
            }
            else if (_openImageFolderAsync is not null)
            {
                await _openImageFolderAsync(_item);
            }
        }
        catch (OperationCanceledException) when (_disposed || windowToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ErrorLoggerService.Default.LogException(ex, "MesDetailViewModel.OpenImageFolderCoreAsync");
            DispatchToUiOrInline(() =>
            {
                if (!_disposed && !windowToken.IsCancellationRequested)
                {
                    ImageFolderStatusSeverity = DialogMessageSeverity.Error;
                    ImageFolderStatusMessage = _localization.Format("Status_ImageSearchErrorFormat", ex.Message);
                }
            });
        }
        finally
        {
            Volatile.Write(ref _isOpeningImageFolderGuard, 0);
            DispatchToUiOrInline(() =>
            {
                IsOpeningImageFolder = false;
                NotifyImageFolderCommandsCanExecuteChanged();
            });
        }
    }

    private void NotifyAbnormalBadgeState()
    {
        OnPropertyChanged(nameof(HasAbnormalBadges));
        OnPropertyChanged(nameof(AbnormalBadgeText));
    }

    private void ApplyEntry(MesPanelDetailRecord? entry, bool resetSpatialSelection = true)
    {
        if (entry is null) return;
        LogTime = !string.IsNullOrEmpty(entry.LogTime) ? entry.LogTime : (_item.TimeFormatted ?? string.Empty);
        RoiLocation = !string.IsNullOrWhiteSpace(entry.RoiLocation) ? entry.RoiLocation : "-";

        string entryMes = entry.MesResult ?? string.Empty;
        string itemMes = _item.MesResult ?? string.Empty;
        bool useItemMesFallback = !IsMultiRun && !entry.HasUnloadAoiData;
        _rawMesResult = entryMes.Contains("Fail", StringComparison.OrdinalIgnoreCase) ? entryMes
            : !string.IsNullOrWhiteSpace(entryMes) ? entryMes
            : (useItemMesFallback && !string.IsNullOrWhiteSpace(itemMes) ? itemMes : "Successful");

        TestResultText = LocalizeMesResultText(_rawMesResult);
        TestResultForeground = IsMesFailText(_rawMesResult) ? "#EF4444" : "#10B981";

        ApplyAoiMetadata(entry);

        _sortedParameters = entry.Parameters
            .OrderByDescending(IsNgParameter)
            .ThenBy(static p => p.Index)
            .ToList();

        TotalParameterCount = _sortedParameters.Count;
        NgParameterCount = _sortedParameters.Count(IsNgParameter);
        ApplyParameterFilter();

        UpdateOtpStatusPresentation(entry);
        UpdateDefectCodesPresentation(entry);
        RefreshPanelSpatialState(resetSpatialSelection, entry);
    }

    private void UpdateOtpStatusPresentation(MesPanelDetailRecord? entry)
    {
        string otpError = ExtractOtpErrorText(entry);
        bool isOtpNg = entry is null
            ? (_item.IsNG || otpError.Length > 0)
            : (otpError.Length > 0 ||
               entry.Parameters.Any(IsNgParameter) ||
               IsExplicitNgToken(entry.TestResult) ||
               (!IsMultiRun && !HasEntryOtpPayload(entry) && _item.IsNG));

        if (isOtpNg)
        {
            OtpStatusText = otpError.Length > 0 ? $"NG ({otpError})" : "NG";
            OtpStatusForeground = "#EF4444";
        }
        else
        {
            OtpStatusText = "OK";
            OtpStatusForeground = "#10B981";
        }
    }

    private string ExtractOtpErrorText(MesPanelDetailRecord? entry)
    {
        if (entry is null || (!IsMultiRun && !HasEntryOtpPayload(entry)))
        {
            string fromItemErrors = FormatRawTokensDeduplicated(_item.Errors);
            if (fromItemErrors.Length > 0)
                return fromItemErrors;
        }

        if (entry is not null && !string.IsNullOrWhiteSpace(entry.OtpDefectCode))
        {
            string[] segments = entry.OtpDefectCode.Split(
                ['|', ',', ';', '[', ']'],
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            var ngGroups = new List<string>();
            var seenGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string seg in segments)
            {
                if (!seg.EndsWith("-NG", StringComparison.OrdinalIgnoreCase) || seg.Length <= 3)
                    continue;

                string token = seg[..^3].Trim();
                if (token.StartsWith("OTP-", StringComparison.OrdinalIgnoreCase) && token.Length > 4)
                {
                    token = token[4..].Trim();
                }

                if (token.Length > 0 && seenGroups.Add(token))
                {
                    ngGroups.Add(token);
                }
            }

            if (ngGroups.Count > 0)
                return string.Join(", ", ngGroups);
        }

        if (entry is { Parameters.Count: > 0 })
        {
            var allNgNames = new List<string>();
            var seenParams = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var p in entry.Parameters)
            {
                if (!IsNgParameter(p))
                    continue;

                string name = p.ParamName?.Trim() ?? string.Empty;
                if (name.Length == 0 ||
                    string.Equals(name, "-", StringComparison.Ordinal) ||
                    string.Equals(name, "(Empty)", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, "(No parameters)", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, "OTPDEFECTVALUE", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (seenParams.Add(name))
                {
                    allNgNames.Add(name);
                }
            }

            if (allNgNames.Count > 0)
            {
                var concreteNames = allNgNames
                    .Where(static n =>
                        !string.Equals(n, "result", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(n, "opticsresult", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(n, "afresult", StringComparison.OrdinalIgnoreCase))
                    .ToList();

                return string.Join(", ", concreteNames.Count > 0 ? concreteNames : allNgNames);
            }
        }

        return string.Empty;
    }

    private void UpdateDefectCodesPresentation(MesPanelDetailRecord? entry)
    {
        // Prioritize OTP error names whenever the panel failed OTP, even if AOI also failed.
        string otpError = ExtractOtpErrorText(entry);
        if (otpError.Length > 0)
        {
            _defectCodesFromOtp = true;
            _rawDefectCodes = otpError;
            DefectCodes = otpError;
            return;
        }

        _defectCodesFromOtp = false;

        if (TryApplyDefectCodesSource(entry?.DefectCodes))
            return;

        if (IsRawNgAoi() && TryApplyDefectCodesSource(_rawAoiDefectCode))
            return;

        bool allowItemAoiFallback = AllowItemAoiFallback(entry);
        if (allowItemAoiFallback && (_item.IsAoiNg || IsRawNgAoi()) && TryApplyDefectCodesSource(_item.AoiDefectCode))
            return;

        _rawDefectCodes = string.Empty;
        DefectCodes = "-";
    }

    private static bool HasEntryOtpPayload(MesPanelDetailRecord entry) =>
        !string.IsNullOrWhiteSpace(entry.OtpDefectCode) ||
        entry.Parameters.Count > 0 ||
        !string.IsNullOrWhiteSpace(entry.TestResult);

    private static bool IsExplicitNgToken(string? rawResult)
    {
        if (string.IsNullOrWhiteSpace(rawResult))
            return false;

        string trimmed = rawResult.Trim();
        return string.Equals(trimmed, "NG", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, "FAIL", StringComparison.OrdinalIgnoreCase);
    }

    private static string FormatRawTokensDeduplicated(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        string[] tokens = raw.Split(
            ['|', ',', ';', '[', ']'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (tokens.Length == 0)
            return string.Empty;

        var unique = new List<string>(tokens.Length);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string token in tokens)
        {
            if (token.Length == 0 ||
                string.Equals(token, "-", StringComparison.Ordinal) ||
                string.Equals(token, "NONE", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(token, "N/A", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(token, "NULL", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (seen.Add(token))
            {
                unique.Add(token);
            }
        }

        return unique.Count > 0 ? string.Join(", ", unique) : string.Empty;
    }

    private bool TryApplyDefectCodesSource(string? rawSource)
    {
        if (string.IsNullOrWhiteSpace(rawSource))
            return false;

        string formatted = FormatDefectNames(rawSource);
        if (string.Equals(formatted, "-", StringComparison.Ordinal))
            return false;

        _rawDefectCodes = rawSource;
        DefectCodes = formatted;
        return true;
    }

    private string FormatDefectNames(string? rawDefectCodes) =>
        FormatDefectNames(rawDefectCodes, _defectDictionary, _localization, Source);

    internal static string FormatDefectNames(
        string? rawDefectCodes,
        IAoiDefectDictionaryService defectDictionary,
        ILocalizationService localization,
        string? machine = null)
    {
        ArgumentNullException.ThrowIfNull(defectDictionary);
        ArgumentNullException.ThrowIfNull(localization);

        if (string.IsNullOrWhiteSpace(rawDefectCodes))
            return "-";

        string[] tokens = rawDefectCodes.Split(
            ['|', ',', ';', '[', ']'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (tokens.Length == 0)
            return "-";

        var uniqueNames = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string token in tokens)
        {
            if (token.Length == 0 ||
                string.Equals(token, "-", StringComparison.Ordinal) ||
                string.Equals(token, "NONE", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(token, "N/A", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(token, "NULL", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var meta = defectDictionary.Classify(machine, new AoiDefectPoint { DefectCode = token });
            string displayName = meta.AbnormalKind switch
            {
                AoiAbnormalKind.PicAbnormal => ResolveLocalizedOrFallback(
                    localization, "MesDetail_PicAbnormalLabel", !string.IsNullOrWhiteSpace(meta.Name) ? meta.Name.Trim() : "PicAbnormal"),
                AoiAbnormalKind.AlgAbnormal => ResolveLocalizedOrFallback(
                    localization, "MesDetail_AlgAbnormalLabel", !string.IsNullOrWhiteSpace(meta.Name) ? meta.Name.Trim() : "AlgAbnormal"),
                _ => !string.IsNullOrWhiteSpace(meta.Name) ? meta.Name.Trim() : token
            };

            if (!string.IsNullOrWhiteSpace(displayName) && seen.Add(displayName))
            {
                uniqueNames.Add(displayName);
            }
        }

        return uniqueNames.Count > 0 ? string.Join(", ", uniqueNames) : "-";
    }

    private static string ResolveLocalizedOrFallback(
        ILocalizationService localization,
        string key,
        string fallback)
    {
        string value = localization.Get(key);
        return !string.IsNullOrWhiteSpace(value) && !string.Equals(value, key, StringComparison.Ordinal)
            ? value.Trim()
            : fallback;
    }

    private bool AllowItemAoiFallback(MesPanelDetailRecord? entry) =>
        entry is null ||
        (!entry.HasUnloadAoiData && (!IsMultiRun || SelectedRunIndex == _details.Count - 1));

    private void ApplyAoiMetadata(MesPanelDetailRecord? entry)
    {
        bool useItemAoiFallback = AllowItemAoiFallback(entry);
        _allowItemAoiFallback = useItemAoiFallback;

        string workStation = !string.IsNullOrWhiteSpace(entry?.WorkStation)
            ? entry.WorkStation.Trim()
            : (useItemAoiFallback && !string.IsNullOrWhiteSpace(_item.AoiWorkStation) ? _item.AoiWorkStation.Trim() : "-");
        AoiWorkStation = workStation;

        double? aoiTt = useItemAoiFallback ? (entry?.AoiTaktTime ?? _item.AoiTaktTime) : entry?.AoiTaktTime;
        double? otpMs = useItemAoiFallback ? (entry?.OtpTotalTimeMs ?? _item.OtpTotalTimeMs) : entry?.OtpTotalTimeMs;
        if (aoiTt is { } tt && double.IsFinite(tt) && otpMs is { } ms && double.IsFinite(ms))
        {
            TaktTimeDisplay = $"{tt.ToString("0.##", CultureInfo.InvariantCulture)}s (OTP {ms.ToString("0", CultureInfo.InvariantCulture)} ms)";
        }
        else if (aoiTt is { } ttOnly && double.IsFinite(ttOnly))
        {
            TaktTimeDisplay = $"{ttOnly.ToString("0.##", CultureInfo.InvariantCulture)}s";
        }
        else if (otpMs is { } msOnly && double.IsFinite(msOnly))
        {
            TaktTimeDisplay = $"{msOnly.ToString("0", CultureInfo.InvariantCulture)} ms";
        }
        else if (useItemAoiFallback && !string.IsNullOrWhiteSpace(_item.TaktTimeText))
        {
            TaktTimeDisplay = _item.TaktTimeText.Trim();
        }
        else
        {
            TaktTimeDisplay = "-";
        }

        _rawAoiResult = !string.IsNullOrWhiteSpace(entry?.AoiResult)
            ? entry.AoiResult.Trim()
            : (useItemAoiFallback ? (_item.AoiResult?.Trim() ?? string.Empty) : string.Empty);
        _rawAoiDefectCode = !string.IsNullOrWhiteSpace(entry?.AoiDefectCode)
            ? entry.AoiDefectCode.Trim()
            : (useItemAoiFallback ? (_item.AoiDefectCode?.Trim() ?? string.Empty) : string.Empty);
        _rawAoiDefectGrade = !string.IsNullOrWhiteSpace(entry?.AoiDefectGrade)
            ? entry.AoiDefectGrade.Trim()
            : (useItemAoiFallback ? (_item.AoiDefectGrade?.Trim() ?? string.Empty) : string.Empty);

        UpdateAoiStatusPresentation();
    }

    private void UpdateAoiStatusPresentation()
    {
        if (string.IsNullOrEmpty(_rawAoiResult) && string.IsNullOrEmpty(_rawAoiDefectCode))
        {
            if (_allowItemAoiFallback &&
                !string.IsNullOrWhiteSpace(_item.AoiStatusText) &&
                !string.Equals(_item.AoiStatusText.Trim(), "-", StringComparison.Ordinal))
            {
                string rawItemStatus = _item.AoiStatusText.Trim();
                if (_item.IsAoiNg)
                {
                    int colonIdx = rawItemStatus.IndexOf(':');
                    if (colonIdx > 0 && colonIdx + 1 < rawItemStatus.Length)
                    {
                        string prefix = rawItemStatus[..colonIdx].Trim();
                        string suffix = rawItemStatus[(colonIdx + 1)..].Trim();
                        string translated = FormatDefectNames(suffix);
                        rawItemStatus = !string.Equals(translated, "-", StringComparison.Ordinal)
                            ? $"{prefix} ({translated})"
                            : suffix.Length > 0 ? $"{prefix} ({suffix})" : prefix;
                    }
                }

                AoiStatusText = rawItemStatus;
                AoiStatusForeground = _item.IsAoiNg ? "#EF4444" : (_item.IsAoiOk ? "#10B981" : "#94A3B8");
            }
            else
            {
                AoiStatusText = _localization.Get("MesDetail_AoiPending");
                AoiStatusForeground = "#94A3B8";
            }
            return;
        }

        bool isOk = IsRawOkResult(_rawAoiResult);
        bool isNg = IsRawNgAoi();

        string baseLabel = string.IsNullOrEmpty(_rawAoiResult) ? "NG" : _rawAoiResult;
        if (!string.IsNullOrEmpty(_rawAoiDefectCode))
        {
            string defectDisplay = FormatDefectNames(_rawAoiDefectCode);
            if (string.Equals(defectDisplay, "-", StringComparison.Ordinal))
            {
                defectDisplay = _rawAoiDefectCode;
            }

            string detail = !string.IsNullOrEmpty(_rawAoiDefectGrade)
                ? $"{defectDisplay} / {_rawAoiDefectGrade}"
                : defectDisplay;
            AoiStatusText = $"{baseLabel} ({detail})";
        }
        else
        {
            AoiStatusText = baseLabel;
        }

        AoiStatusForeground = isNg ? "#EF4444" : (isOk ? "#10B981" : "#94A3B8");
    }

    private bool IsRawNgAoi() =>
        (!string.IsNullOrEmpty(_rawAoiResult) &&
         !IsRawOkResult(_rawAoiResult) &&
         !_rawAoiResult.Equals("-", StringComparison.Ordinal) &&
         !_rawAoiResult.Equals("N/A", StringComparison.OrdinalIgnoreCase)) ||
        !string.IsNullOrEmpty(_rawAoiDefectCode);

    private static bool IsRawOkResult(string? rawResult) =>
        !string.IsNullOrWhiteSpace(rawResult) &&
        (rawResult.Trim().Equals("OK", StringComparison.OrdinalIgnoreCase) ||
         rawResult.Trim().Equals("PASS", StringComparison.OrdinalIgnoreCase));

    private static bool IsMesFailText(string? rawResult) =>
        !string.IsNullOrWhiteSpace(rawResult) &&
        (rawResult.Contains("Fail", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(rawResult.Trim(), "NG", StringComparison.OrdinalIgnoreCase));

    private string LocalizeMesResultText(string? rawResult)
    {
        string trimmed = rawResult?.Trim() ?? string.Empty;
        if (trimmed.Length == 0 || string.Equals(trimmed, "Successful", StringComparison.OrdinalIgnoreCase))
        {
            return _localization.Get("MesDetail_Successful");
        }
        return trimmed;
    }

    private void BuildRunItems()
    {
        int prevIndex = SelectedRunIndex;
        if (RunItems.Count == _details.Count)
        {
            _suppressSelectedRunApply = true;
            try
            {
                for (int i = 0; i < _details.Count; i++)
                {
                    var d = _details[i];
                    string text = _localization.Format("MesDetail_RunItemFormat", i + 1, d.LogTime, LocalizeMesResultText(d.MesResult));
                    if (!string.Equals(RunItems[i], text, StringComparison.Ordinal))
                    {
                        RunItems[i] = text;
                    }
                }

                if (prevIndex >= 0 && prevIndex < RunItems.Count)
                {
                    SelectedRunIndex = prevIndex;
                    OnPropertyChanged(nameof(SelectedRunIndex));
                }
            }
            finally
            {
                _suppressSelectedRunApply = false;
            }
            return;
        }

        var runs = new ObservableCollection<string>();
        for (int i = 0; i < _details.Count; i++)
        {
            var d = _details[i];
            runs.Add(_localization.Format("MesDetail_RunItemFormat", i + 1, d.LogTime, LocalizeMesResultText(d.MesResult)));
        }

        _suppressSelectedRunApply = true;
        try
        {
            RunItems = runs;
            if (prevIndex >= 0 && prevIndex < runs.Count)
            {
                SelectedRunIndex = prevIndex;
                OnPropertyChanged(nameof(SelectedRunIndex));
            }
        }
        finally
        {
            _suppressSelectedRunApply = false;
        }
    }

    private void OnLanguageChanged(object? sender, LanguageChangedEventArgs e) => RefreshLocalization();

    public void RefreshLocalization()
    {
        if (IsMultiRun)
        {
            BuildRunItems();
        }
        if (_mesBannerKind != MesLoadBannerKind.None)
        {
            MesLoadStatusMessage = FormatMesLoadBannerMessage();
        }
        if (_hasClipboardLockedError)
        {
            CopyStatusMessage = _localization.Get("MesDetail_ClipboardLockedError");
        }
        TestResultText = LocalizeMesResultText(_rawMesResult);
        if (!_defectCodesFromOtp)
        {
            DefectCodes = FormatDefectNames(_rawDefectCodes);
        }
        UpdateAoiStatusPresentation();
        CopyButtonText = _hasCopiedTable
            ? _localization.Get("MesDetail_CopiedBtn")
            : _localization.Get("MesDetail_CopyTableBtn");
        CopyPanelButtonText = _hasCopiedPanel
            ? _localization.Get("MesDetail_CopiedBtn")
            : _localization.Get("MesDetail_CopyPanel");

        foreach (var defectRow in DefectRows)
        {
            defectRow.RefreshLocalization(_localization);
        }

        OnPropertyChanged(nameof(NgFilterLabel));
        OnPropertyChanged(nameof(ParameterCountSummary));
        OnPropertyChanged(nameof(SpatialEmptyStateMessage));
        OnPropertyChanged(nameof(LeftImageFolderButtonText));
        OnPropertyChanged(nameof(RightImageFolderButtonText));
        OnPropertyChanged(nameof(LeftImageFolderTooltip));
        OnPropertyChanged(nameof(RightImageFolderTooltip));
        NotifyAbnormalBadgeState();
    }

    private static bool IsNgParameter(MesParameterRow row) =>
        string.Equals(row.StatusText, "NG", StringComparison.OrdinalIgnoreCase);

    private void ScheduleParameterFilter()
    {
        if (_disposed) return;

        if (_searchDebounceTimer is null)
        {
            _searchDebounceTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(120)
            };
            _searchDebounceTimer.Tick += OnSearchDebounceTimerTick;
        }

        _searchDebounceTimer.Stop();
        _searchDebounceTimer.Start();
    }

    private void OnSearchDebounceTimerTick(object? sender, EventArgs e)
    {
        _searchDebounceTimer?.Stop();
        ApplyParameterFilter();
    }

    private void ApplyParameterFilter()
    {
        _searchDebounceTimer?.Stop();
        if (_disposed) return;

        string query = ParameterSearchText?.Trim() ?? string.Empty;
        bool hasQuery = query.Length > 0;

        IEnumerable<MesParameterRow> filtered = _sortedParameters;
        if (ShowNgOnly)
        {
            filtered = filtered.Where(IsNgParameter);
        }

        if (hasQuery)
        {
            filtered = filtered.Where(p =>
                (p.DefectCodeGroup?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                (p.ParamName?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                (p.ParamValue?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                (p.Spec?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                (p.StatusText?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false));
        }

        var list = filtered as IList<MesParameterRow> ?? filtered.ToList();
        Parameters = new ObservableCollection<MesParameterRow>(list);
        FilteredParameterCount = list.Count;
        _hasCopiedTable = false;
        CopyButtonText = _localization.Get("MesDetail_CopyTableBtn");
        IsCopyStatusError = false;
        _hasClipboardLockedError = false;
        CopyStatusMessage = string.Empty;
    }

    private Task<bool> WriteClipboardTextAsync(string text) =>
        _clipboardWriterAsync is not null
            ? _clipboardWriterAsync(text)
            : GridActionsViewModel.SetSafeClipboardAsync(text);

    private async Task CopyPanelAsync()
    {
        if (string.IsNullOrWhiteSpace(PanelName)) return;
        try
        {
            if (await WriteClipboardTextAsync(PanelName))
            {
                if (IsCopyStatusError)
                {
                    CopyStatusMessage = string.Empty;
                }
                IsCopyStatusError = false;
                _hasClipboardLockedError = false;
                _hasCopiedPanel = true;
                CopyPanelButtonText = _localization.Get("MesDetail_CopiedBtn");
            }
            else
            {
                IsCopyStatusError = true;
                _hasClipboardLockedError = true;
                CopyStatusMessage = _localization.Get("MesDetail_ClipboardLockedError");
            }
        }
        catch (Exception ex)
        {
            IsCopyStatusError = true;
            _hasClipboardLockedError = false;
            CopyStatusMessage = _localization.Format("MesDetail_CopyErrorFormat", ex.Message);
        }
    }

    private async Task CopyParameterTableAsync()
    {
        var activeEntry = GetActiveEntry();
        string logTime = activeEntry is not null ? activeEntry.LogTime : LogTime;
        var visibleRows = Parameters.ToList();

        var sb = new StringBuilder();
        sb.AppendLine(_localization.Format("MesDetail_CopyHeaderFormat", PanelName, Pmnt, Source, logTime));
        sb.Append("#\t")
          .Append(_localization.Get("MesDetail_Col_TestCode")).Append('\t')
          .Append(_localization.Get("MesDetail_Col_ParamName")).Append('\t')
          .Append(_localization.Get("MesDetail_Col_MeasuredValue")).Append('\t')
          .Append(_localization.Get("MesDetail_Col_StandardSpec")).Append('\t')
          .Append(_localization.Get("MesDetail_Col_Evaluation")).AppendLine();
        foreach (var p in visibleRows)
        {
            sb.Append(p.Index).Append('\t')
              .Append(p.DefectCodeGroup).Append('\t')
              .Append(p.ParamName).Append('\t')
              .Append(p.ParamValue).Append('\t')
              .Append(p.Spec).Append('\t')
              .Append(p.StatusText).AppendLine();
        }

        string tableText = sb.ToString().TrimEnd('\r', '\n');
        try
        {
            if (await WriteClipboardTextAsync(tableText))
            {
                IsCopyStatusError = false;
                _hasClipboardLockedError = false;
                _hasCopiedTable = true;
                CopyButtonText = _localization.Get("MesDetail_CopiedBtn");
                CopyStatusMessage = visibleRows.Count == 1
                    ? _localization.Get("MesDetail_CopiedOneRow")
                    : _localization.Format("MesDetail_CopiedRowsFormat", visibleRows.Count);
            }
            else
            {
                IsCopyStatusError = true;
                _hasClipboardLockedError = true;
                CopyStatusMessage = _localization.Get("MesDetail_ClipboardLockedError");
            }
        }
        catch (Exception ex)
        {
            IsCopyStatusError = true;
            _hasClipboardLockedError = false;
            CopyStatusMessage = _localization.Format("MesDetail_CopyErrorFormat", ex.Message);
        }
    }

    private static void CancelCtsOnly(CancellationTokenSource? cts)
    {
        if (cts is null) return;
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static void CancelAndDisposeCtsSafe(CancellationTokenSource? cts)
    {
        if (cts is null) return;
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            cts.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        LanguageChangedEventManager.RemoveHandler(_localization, OnLanguageChanged);

        if (_searchDebounceTimer is not null)
        {
            _searchDebounceTimer.Stop();
            _searchDebounceTimer.Tick -= OnSearchDebounceTimerTick;
            _searchDebounceTimer = null;
        }

        Interlocked.Increment(ref _loadGeneration);
        CancelAndDisposeCtsSafe(_windowCts);
        CancelCtsOnly(Interlocked.Exchange(ref _mesFallbackCts, null));
        NotifyImageFolderCommandsCanExecuteChanged();
        OnPropertyChanged(nameof(CanRetryMesLoad));
        (RetryMesLoadCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
    }
}
