using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;
using OTPSoftware.App.Interfaces;
using OTPSoftware.App.Services;
using OTPSoftware.Core.Display;
using OTPSoftware.Core.Models;
using OTPSoftware.Core.Services;

namespace OTPSoftware.App.ViewModels;

/// <summary>
/// ViewModel handling DataGrid context-menu state, resilient clipboard operations, row formatting,
/// and the dark-mode MES Parameter Details modal window.
/// Uses C# 14 <c>field</c> keyword in all property setters.
/// </summary>
public sealed class GridActionsViewModel : ViewModelBase
{
    public const int MaxSelectAllRows = 5_000;
    public const int MaxCopyRows = 5_000;

    private readonly ILocalizationService _localization;
    private Func<IReadOnlyList<DisplayRowViewModel>>? _selectedRowsProvider;
    private int _lastSelectedCount = 1;
    private IReadOnlyDictionary<string, MachineConfig>? _lastSettings;

    public GridActionsViewModel(ILocalizationService? localizationService = null)
    {
        _localization = localizationService ?? LocalizationService.Default;
        ResetDefaultHeaders();
    }

    private void ResetDefaultHeaders()
    {
        CopyCellHeader = _localization.Get("Menu_CopySelectedCell");
        CopyRowHeader = _localization.Get("Menu_CopyEntireRow");
        CopyRowWithHeaderHeader = _localization.Get("Menu_CopyRowWithHeaders");
        CopyPanelHeader = _localization.Get("Menu_CopyPanelName");
        CopyBluHeader = _localization.Get("Menu_CopyBluName");
        CopyPmntHeader = _localization.Get("Menu_CopyPmntCode");
        FilterPmntHeader = _localization.Get("Menu_FilterByThisPmnt");
        AddPmntFilterHeader = _localization.Get("Menu_AddPmntToFilter");
        FilterPanelHeader = _localization.Get("Menu_FilterByThisPanel");
        OpenImagesLeftHeader = _localization.Get("Menu_OpenImageFolder");
        OpenImagesRightHeader = string.Empty;
        IsOpenImagesRightEnabled = false;
        IsOpenImagesRightVisible = false;
    }

    public void RefreshLocalization(IReadOnlyDictionary<string, MachineConfig>? settings = null)
    {
        if (LastRightClickedItem is not null)
        {
            UpdateContextMenuState(LastRightClickedItem, LastRightClickedColProp, _lastSelectedCount, settings ?? _lastSettings);
        }
        else
        {
            ResetDefaultHeaders();
        }
    }

    /// <summary>
    /// Optional view callback returning currently selected rows dynamically on copy command execution,
    /// avoiding holding strong list references on <see cref="MenuItem.CommandParameterProperty"/>.
    /// </summary>
    public Func<IReadOnlyList<DisplayRowViewModel>>? SelectedRowsProvider
    {
        get => _selectedRowsProvider;
        set => _selectedRowsProvider = value;
    }

    /// <summary>
    /// Optional view callback returning the total selected row count without materializing a full list.
    /// </summary>
    public Func<int>? SelectedRowsTotalCountProvider { get; set; }

    public DisplayRowViewModel? LastRightClickedItem
    {
        get => field;
        set { if (!ReferenceEquals(field, value)) { field = value; OnPropertyChanged(); } }
    }

    public string LastRightClickedColProp
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    public string CopyCellHeader
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "Copy Selected Cell";

    public string CopyRowHeader
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "Copy Entire Row";

    public string CopyRowWithHeaderHeader
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "Copy Row (With Headers)";

    public string CopyPanelHeader
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "Copy Panel Name";

    public string CopyBluHeader
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "Copy Blu Name";

    public string CopyPmntHeader
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "Copy PMNT Code";

    public string FilterPmntHeader
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "Filter by this PMNT";

    public string AddPmntFilterHeader
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "Add PMNT to lot filter";

    public string FilterPanelHeader
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "Filter by this Panel";

    public string OpenImagesLeftHeader
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "Open Camera Image Folder";

    public string OpenImagesRightHeader
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    public bool IsCopyCellEnabled
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = true;

    public bool IsCopyPanelEnabled
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = true;

    public bool IsCopyBluEnabled
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = true;

    public bool IsCopyPmntEnabled
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = true;

    public bool IsFilterPmntEnabled
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = true;

    public bool IsFilterPanelEnabled
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = true;

    public bool IsOpenImagesLeftEnabled
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = true;

    public bool IsOpenImagesRightEnabled
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    }

    public bool IsOpenImagesRightVisible
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    }

    /// <summary>
    /// Writes <paramref name="text"/> to the Windows clipboard asynchronously with retry/backoff when locked by another process.
    /// </summary>
    public static async Task<bool> SetSafeClipboardAsync(string? text, int retries = 5, int delayMs = 40)
    {
        if (string.IsNullOrEmpty(text)) return false;
        int attempts = Math.Max(1, retries);
        for (int i = 0; i < attempts; i++)
        {
            try
            {
                Clipboard.SetText(text);
                return true;
            }
            catch
            {
                if (delayMs > 0 && i + 1 < attempts)
                {
                    await Task.Delay(delayMs).ConfigureAwait(true);
                }
            }
        }
        return false;
    }

    /// <summary>
    /// Extracts the bound property name from a WPF <see cref="DataGridColumn"/>.
    /// </summary>
    public static string GetColumnProperty(DataGridColumn? column)
    {
        if (column is null) return string.Empty;
        BindingBase? binding = column switch
        {
            DataGridBoundColumn bound => bound.Binding,
            DataGridTemplateColumn template => template.ClipboardContentBinding,
            _ => null
        };
        return binding is Binding { Path.Path: { Length: > 0 } path } ? path : string.Empty;
    }

    /// <summary>
    /// Resolves the string representation of a <see cref="DisplayRowViewModel"/> property by name.
    /// </summary>
    public static string GetCellValueByProperty(DisplayRowViewModel? item, string? propName)
    {
        if (item is null || string.IsNullOrEmpty(propName)) return string.Empty;
        return propName switch
        {
            nameof(DisplayRowViewModel.No) => item.No.ToString(CultureInfo.InvariantCulture),
            nameof(DisplayRowViewModel.PassCount) => item.PassCount.ToString(CultureInfo.InvariantCulture),
            nameof(DisplayRowViewModel.TotalRuns) => item.TotalRuns.ToString(CultureInfo.InvariantCulture),
            nameof(DisplayRowViewModel.RunDisplay) => item.RunDisplay ?? string.Empty,
            nameof(DisplayRowViewModel.Source) => item.Source ?? string.Empty,
            nameof(DisplayRowViewModel.Timestamp) => item.Timestamp?.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) ?? string.Empty,
            nameof(DisplayRowViewModel.TimeFormatted) => item.TimeFormatted ?? string.Empty,
            nameof(DisplayRowViewModel.PMNT) => item.PMNT ?? string.Empty,
            nameof(DisplayRowViewModel.PanelName) => item.PanelName ?? string.Empty,
            nameof(DisplayRowViewModel.BluName) => item.BluName ?? string.Empty,
            nameof(DisplayRowViewModel.MesResult) => item.MesResult ?? string.Empty,
            nameof(DisplayRowViewModel.IsNG) => item.IsNG.ToString(),
            nameof(DisplayRowViewModel.Errors) => item.Errors ?? string.Empty,
            nameof(DisplayRowViewModel.StatusText) => item.StatusText ?? string.Empty,
            nameof(DisplayRowViewModel.AoiWorkStation) => item.AoiWorkStation ?? string.Empty,
            nameof(DisplayRowViewModel.AoiStatusText) => item.AoiStatusText ?? string.Empty,
            nameof(DisplayRowViewModel.AoiResult) => item.AoiResult ?? string.Empty,
            nameof(DisplayRowViewModel.TaktTimeText) => item.TaktTimeText ?? string.Empty,
            nameof(DisplayRowViewModel.CameraLogPath) => item.CameraLogPath ?? string.Empty,
            _ => string.Empty
        };
    }

    /// <summary>
    /// Updates context menu headers and enabled flags based on the right-clicked row and column.
    /// </summary>
    public void UpdateContextMenuState(
        DisplayRowViewModel? item,
        string? colProp,
        int selectedCount = 1,
        IReadOnlyDictionary<string, MachineConfig>? settings = null)
    {
        LastRightClickedItem = item;
        LastRightClickedColProp = colProp ?? string.Empty;
        _lastSelectedCount = Math.Max(1, selectedCount);
        _lastSettings = settings;

        string cellVal = GetCellValueByProperty(item, colProp);
        string cellPreview = cellVal.Length > 24 ? cellVal[..24] + "..." : cellVal;

        CopyCellHeader = !string.IsNullOrEmpty(cellPreview)
            ? _localization.Format("Menu_CopyCellFormat", cellPreview)
            : _localization.Get("Menu_CopySelectedCell");
        IsCopyCellEnabled = !string.IsNullOrEmpty(cellVal);

        string panel = item?.PanelName ?? string.Empty;
        CopyPanelHeader = _localization.Format("Menu_CopyPanelFormat", panel);
        IsCopyPanelEnabled = !string.IsNullOrWhiteSpace(panel);

        string blu = item?.BluName ?? string.Empty;
        string bluPrev = blu.Length > 20 ? blu[..20] + "..." : blu;
        CopyBluHeader = _localization.Format("Menu_CopyBluFormat", bluPrev);
        IsCopyBluEnabled = !string.IsNullOrWhiteSpace(blu);

        string pmnt = item?.PMNT ?? string.Empty;
        CopyPmntHeader = _localization.Format("Menu_CopyPmntFormat", pmnt);
        IsCopyPmntEnabled = !string.IsNullOrWhiteSpace(pmnt);

        FilterPmntHeader = _localization.Format("Menu_FilterPmntFormat", pmnt);
        AddPmntFilterHeader = _localization.Format("Menu_AddPmntToFilterFormat", pmnt);
        IsFilterPmntEnabled = !string.IsNullOrWhiteSpace(pmnt);

        FilterPanelHeader = _localization.Format("Menu_FilterPanelFormat", panel);
        IsFilterPanelEnabled = !string.IsNullOrWhiteSpace(panel);

        CopyRowHeader = selectedCount > 1
            ? _localization.Format("Menu_CopySelectedRowsFormat", selectedCount)
            : _localization.Get("Menu_CopyEntireRow");
        CopyRowWithHeaderHeader = selectedCount > 1
            ? _localization.Format("Menu_CopyRowsWithHeadersFormat", selectedCount)
            : _localization.Get("Menu_CopyRowWithHeaders");

        if (string.IsNullOrWhiteSpace(panel))
        {
            OpenImagesLeftHeader = _localization.Get("Menu_OpenImagesNoPanel");
            IsOpenImagesLeftEnabled = false;
            OpenImagesRightHeader = string.Empty;
            IsOpenImagesRightEnabled = false;
            IsOpenImagesRightVisible = false;
        }
        else
        {
            string pShort = panel.Length > 15 ? panel[..15] + "..." : panel;
            string src = item?.Source ?? string.Empty;
            IReadOnlyList<CameraImageConfig> imgs = [];
            if (settings is not null && !string.IsNullOrWhiteSpace(src) && settings.TryGetValue(src, out var mCfg))
            {
                imgs = mCfg.Images;
            }

            if (imgs.Count >= 2)
            {
                OpenImagesLeftHeader = _localization.Format("Menu_OpenImageFolderSideFormat", MainViewModel.ResolveCameraSideLabel(imgs, 0), pShort);
                IsOpenImagesLeftEnabled = true;
                OpenImagesRightHeader = _localization.Format("Menu_OpenImageFolderSideFormat", MainViewModel.ResolveCameraSideLabel(imgs, 1), pShort);
                IsOpenImagesRightEnabled = true;
                IsOpenImagesRightVisible = true;
            }
            else if (imgs.Count == 1)
            {
                OpenImagesLeftHeader = _localization.Format("Menu_OpenImageFolderSideFormat", MainViewModel.ResolveCameraSideLabel(imgs, 0), pShort);
                IsOpenImagesLeftEnabled = true;
                OpenImagesRightHeader = string.Empty;
                IsOpenImagesRightEnabled = false;
                IsOpenImagesRightVisible = false;
            }
            else
            {
                OpenImagesLeftHeader = _localization.Format("Menu_OpenImageFolderFormat", pShort);
                IsOpenImagesLeftEnabled =
                    !string.IsNullOrWhiteSpace(item?.CameraLogPath) ||
                    settings is null;
                OpenImagesRightHeader = string.Empty;
                IsOpenImagesRightEnabled = false;
                IsOpenImagesRightVisible = false;
            }
        }
    }

    internal static string SanitizeTsvCell(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        if (value.AsSpan().IndexOfAny('\r', '\n', '\t') < 0)
            return value;

        return value
            .Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Replace('\t', ' ');
    }

    /// <summary>
    /// Formats up to <see cref="MaxCopyRows"/> <see cref="DisplayRowViewModel"/> items as tab-separated values for clipboard copy.
    /// </summary>
    public static string FormatSelectedRows(
        IEnumerable<DisplayRowViewModel> rows,
        bool includeHeader,
        ILocalizationService? localization = null) =>
        FormatSelectedRows(rows, includeHeader, localization, MaxCopyRows, out _, out _);

    /// <summary>
    /// Formats at most <paramref name="maxRows"/> <see cref="DisplayRowViewModel"/> items as tab-separated values
    /// while reporting both formatted and total row counts.
    /// </summary>
    public static string FormatSelectedRows(
        IEnumerable<DisplayRowViewModel> rows,
        bool includeHeader,
        ILocalizationService? localization,
        int maxRows,
        out int copiedCount,
        out int totalCount)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentOutOfRangeException.ThrowIfNegative(maxRows);

        var orderedRows = rows
            .Where(static r => r is not null)
            .OrderBy(static r => r.No)
            .ToList();

        totalCount = orderedRows.Count;
        copiedCount = Math.Min(maxRows, totalCount);

        var sb = new StringBuilder();
        if (includeHeader)
        {
            var loc = localization ?? LocalizationService.Default;
            sb.Append('#').Append('\t')
              .Append(SanitizeTsvCell(loc.Get("Col_Source"))).Append('\t')
              .Append(SanitizeTsvCell(loc.Get("Col_Timestamp"))).Append('\t')
              .Append(SanitizeTsvCell(loc.Get("Col_PmntCode"))).Append('\t')
              .Append(SanitizeTsvCell(loc.Get("Col_Run"))).Append('\t')
              .Append(SanitizeTsvCell(loc.Get("Col_PanelName"))).Append('\t')
              .Append(SanitizeTsvCell(loc.Get("Col_BluName"))).Append('\t')
              .Append(SanitizeTsvCell(loc.Get("Col_WorkStation"))).Append('\t')
              .Append(SanitizeTsvCell(loc.Get("Col_Status"))).Append('\t')
              .Append(SanitizeTsvCell(loc.Get("Col_AoiResult"))).Append('\t')
              .Append(SanitizeTsvCell(loc.Get("Col_TaktTime"))).AppendLine();
        }

        for (int i = 0; i < copiedCount; i++)
        {
            var it = orderedRows[i];
            sb.Append(it.No.ToString(CultureInfo.InvariantCulture)).Append('\t')
              .Append(SanitizeTsvCell(it.Source)).Append('\t')
              .Append(SanitizeTsvCell(it.TimeFormatted)).Append('\t')
              .Append(SanitizeTsvCell(it.PMNT)).Append('\t')
              .Append(SanitizeTsvCell(it.RunDisplay)).Append('\t')
              .Append(SanitizeTsvCell(it.PanelName)).Append('\t')
              .Append(SanitizeTsvCell(it.BluName)).Append('\t')
              .Append(SanitizeTsvCell(it.AoiWorkStation)).Append('\t')
              .Append(SanitizeTsvCell(it.StatusText)).Append('\t')
              .Append(SanitizeTsvCell(it.AoiStatusText)).Append('\t')
              .Append(SanitizeTsvCell(it.TaktTimeText)).AppendLine();
        }

        return sb.ToString().TrimEnd('\r', '\n');
    }
}
