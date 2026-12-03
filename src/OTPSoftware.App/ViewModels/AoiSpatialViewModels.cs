using System.Collections.ObjectModel;
using System.Globalization;
using OTPSoftware.App.Interfaces;
using OTPSoftware.App.Services;
using OTPSoftware.Core.Display;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;

namespace OTPSoftware.App.ViewModels;

/// <summary>
/// Canonical <c>MESbelong</c> color tokens and localized display-label helpers for the
/// AOI Spatial Defect Inspector and Shift Heatmap.
/// </summary>
public static class AoiSpatialPalette
{
    public const string BrightDotHex = "#FBBF24";
    public const string BlackDotHex = "#F87171";
    public const string LineHex = "#C084FC";
    public const string MuraHex = "#38BDF8";
    public const string BlockHex = "#FB923C";
    public const string LightLeakHex = "#34D399";
    public const string DengYingHex = "#F472B6";
    public const string OtherHex = "#94A3B8";

    public static string GetGroupColorHex(string? mesBelong)
    {
        if (string.IsNullOrWhiteSpace(mesBelong))
            return OtherHex;

        return mesBelong.Trim().ToUpperInvariant() switch
        {
            "BRIGHTDOT" => BrightDotHex,
            "BLACKDOT" => BlackDotHex,
            "LINE" => LineHex,
            "MURA" => MuraHex,
            "BLOCK" => BlockHex,
            "LIGHTLEAK" => LightLeakHex,
            "DENGYING" => DengYingHex,
            _ => OtherHex
        };
    }

    public static string GetGroupLocalizationKey(string? mesBelong)
    {
        if (string.IsNullOrWhiteSpace(mesBelong))
            return "MesDetail_Group_Other";

        return mesBelong.Trim().ToUpperInvariant() switch
        {
            "BRIGHTDOT" => "MesDetail_Group_BrightDot",
            "BLACKDOT" => "MesDetail_Group_BlackDot",
            "LINE" => "MesDetail_Group_Line",
            "MURA" => "MesDetail_Group_Mura",
            "BLOCK" => "MesDetail_Group_Block",
            "LIGHTLEAK" => "MesDetail_Group_LightLeak",
            "DENGYING" => "MesDetail_Group_DengYing",
            _ => "MesDetail_Group_Other"
        };
    }

    public static string LocalizeGroup(string? mesBelong, ILocalizationService? localization)
    {
        var loc = localization ?? LocalizationService.Default;
        return loc.Get(GetGroupLocalizationKey(mesBelong));
    }

    public static string FormatDefectCodeDisplay(string? code, string? name)
    {
        string c = code?.Trim() ?? string.Empty;
        string n = name?.Trim() ?? string.Empty;

        if (c.Length == 0 && n.Length == 0)
            return "-";
        if (c.Length == 0)
            return n;
        if (n.Length == 0 || string.Equals(c, n, StringComparison.OrdinalIgnoreCase))
            return c;

        return $"{c} ({n})";
    }

    public static string FormatDefectNameDisplay(string? code, string? name)
    {
        string c = code?.Trim() ?? string.Empty;
        string n = name?.Trim() ?? string.Empty;

        if (n.Length > 0)
            return n;
        if (c.Length > 0)
            return c;

        return "-";
    }

    /// <summary>
    /// Classifies and sorts a single panel's defects by
    /// <c>(PriorityRank asc, SizeRealMm desc, AreaRealMm2 desc, OriginalIndex asc)</c>.
    /// </summary>
    public static ObservableCollection<AoiDefectRowViewModel> BuildSortedDefectRows(
        DisplayRowViewModel? item,
        string? overrideDefectCode,
        IAoiDefectDictionaryService defectDictionary,
        ILocalizationService localization,
        out AoiAbnormalKind abnormalKind)
    {
        ArgumentNullException.ThrowIfNull(defectDictionary);
        ArgumentNullException.ThrowIfNull(localization);

        if (item is null)
        {
            abnormalKind = AoiAbnormalKind.None;
            return [];
        }

        string fallbackCode = !string.IsNullOrWhiteSpace(overrideDefectCode)
            ? overrideDefectCode
            : item.AoiDefectCode;

        return BuildSortedDefectRows(
            item.Source,
            item.AoiDefects,
            item.AoiAbnormalKind,
            fallbackCode,
            defectDictionary,
            localization,
            out abnormalKind);
    }

    /// <summary>
    /// Classifies and sorts a defect point collection for a specific machine/panel run by
    /// <c>(PriorityRank asc, SizeRealMm desc, AreaRealMm2 desc, OriginalIndex asc)</c>.
    /// </summary>
    public static ObservableCollection<AoiDefectRowViewModel> BuildSortedDefectRows(
        string? source,
        IReadOnlyList<AoiDefectPoint>? defects,
        AoiAbnormalKind itemAbnormalKind,
        string? fallbackDefectCode,
        IAoiDefectDictionaryService defectDictionary,
        ILocalizationService localization,
        out AoiAbnormalKind abnormalKind)
    {
        ArgumentNullException.ThrowIfNull(defectDictionary);
        ArgumentNullException.ThrowIfNull(localization);

        string fallbackCode = fallbackDefectCode?.Trim() ?? string.Empty;

        abnormalKind = itemAbnormalKind != AoiAbnormalKind.None
            ? itemAbnormalKind
            : defectDictionary.ResolveAbnormalKind(source, fallbackCode);

        if (abnormalKind != AoiAbnormalKind.None || defects is not { Count: > 0 })
            return [];

        var classified = new List<(AoiDefectPoint Point, AoiDefectMetadata Meta, int OriginalIndex)>(defects.Count);
        for (int i = 0; i < defects.Count; i++)
        {
            var pt = defects[i];
            var meta = defectDictionary.Classify(source, pt, fallbackCode);
            if (meta.AbnormalKind != AoiAbnormalKind.None)
                continue;

            classified.Add((pt, meta, i));
        }

        classified.Sort(static (a, b) =>
        {
            int prioCmp = a.Meta.PriorityRank.CompareTo(b.Meta.PriorityRank);
            if (prioCmp != 0)
                return prioCmp;

            float sizeA = float.IsFinite(a.Point.SizeRealMm) ? a.Point.SizeRealMm : 0f;
            float sizeB = float.IsFinite(b.Point.SizeRealMm) ? b.Point.SizeRealMm : 0f;
            int sizeCmp = sizeB.CompareTo(sizeA);
            if (sizeCmp != 0)
                return sizeCmp;

            float areaA = float.IsFinite(a.Point.AreaRealMm2) ? a.Point.AreaRealMm2 : 0f;
            float areaB = float.IsFinite(b.Point.AreaRealMm2) ? b.Point.AreaRealMm2 : 0f;
            int areaCmp = areaB.CompareTo(areaA);
            if (areaCmp != 0)
                return areaCmp;

            return a.OriginalIndex.CompareTo(b.OriginalIndex);
        });

        var rows = new ObservableCollection<AoiDefectRowViewModel>();
        for (int i = 0; i < classified.Count; i++)
        {
            rows.Add(new AoiDefectRowViewModel(i + 1, classified[i].Point, classified[i].Meta, localization));
        }

        return rows;
    }
}

/// <summary>
/// Presentation row for a classified <see cref="AoiDefectPoint"/> in the Panel Map bottom table,
/// synchronized two-way with the spatial canvas selection.
/// </summary>
public sealed class AoiDefectRowViewModel : ViewModelBase
{
    public AoiDefectRowViewModel(
        int rank,
        AoiDefectPoint point,
        AoiDefectMetadata metadata,
        ILocalizationService? localization = null)
    {
        ArgumentNullException.ThrowIfNull(metadata);

        Rank = rank;
        Point = point;
        Metadata = metadata;

        string resolvedCode = !string.IsNullOrWhiteSpace(metadata.Code)
            ? metadata.Code.Trim()
            : (point.DefectCode?.Trim() ?? string.Empty);

        DefectCodeDisplay = AoiSpatialPalette.FormatDefectCodeDisplay(resolvedCode, metadata.Name);
        DefectNameDisplay = AoiSpatialPalette.FormatDefectNameDisplay(resolvedCode, metadata.Name);
        GroupKey = !string.IsNullOrWhiteSpace(metadata.MesBelong) ? metadata.MesBelong.Trim() : "Other";
        GroupColorHex = AoiSpatialPalette.GetGroupColorHex(GroupKey);
        GroupDisplay = AoiSpatialPalette.LocalizeGroup(GroupKey, localization);

        CameraName = !string.IsNullOrWhiteSpace(point.CameraName) ? point.CameraName.Trim() : "-";
        PicName = !string.IsNullOrWhiteSpace(point.PicName) ? point.PicName.Trim() : "-";
        DefectGrade = !string.IsNullOrWhiteSpace(point.DefectGrade) ? point.DefectGrade.Trim() : "-";
        CoordText = FormatCoordText(point);
        SizeMmText = point.SizeRealMm > 0f && float.IsFinite(point.SizeRealMm)
            ? point.SizeRealMm.ToString("0.###", CultureInfo.InvariantCulture)
            : "-";
        SemuText = Math.Abs(point.Semu) > 1e-6f && float.IsFinite(point.Semu)
            ? point.Semu.ToString("0.##", CultureInfo.InvariantCulture)
            : "-";
    }

    public int Rank { get; }

    public AoiDefectPoint Point { get; }

    public AoiDefectMetadata Metadata { get; }

    public string DefectCodeDisplay { get; }

    public string DefectNameDisplay { get; }

    public string GroupKey { get; }

    public string GroupDisplay
    {
        get => field;
        private set
        {
            if (!string.Equals(field, value, StringComparison.Ordinal))
            {
                field = value;
                OnPropertyChanged();
            }
        }
    } = string.Empty;

    public string GroupColorHex { get; }

    public string CameraName { get; }

    public string PicName { get; }

    public string CoordText { get; }

    public string SizeMmText { get; }

    public string SemuText { get; }

    public string DefectGrade { get; }

    public bool IsFallbackCoordinate => Point.IsFromMesFallback;

    public void RefreshLocalization(ILocalizationService localization)
    {
        GroupDisplay = AoiSpatialPalette.LocalizeGroup(GroupKey, localization);
    }

    private static string FormatCoordText(AoiDefectPoint point)
    {
        int x = point.PanelX;
        int y = point.PanelY;

        if (x == 0 && y == 0 && (point.NormX > 0f || point.NormY > 0f))
        {
            if (float.IsFinite(point.NormX))
                x = Math.Clamp((int)Math.Round(Math.Clamp(point.NormX, 0f, 1f) * NormalizedRect.PanelReferenceWidth), 0, NormalizedRect.PanelReferenceWidth);
            if (float.IsFinite(point.NormY))
                y = Math.Clamp((int)Math.Round(Math.Clamp(point.NormY, 0f, 1f) * NormalizedRect.PanelReferenceHeight), 0, NormalizedRect.PanelReferenceHeight);
        }

        return string.Create(CultureInfo.InvariantCulture, $"({x}, {y})");
    }
}

/// <summary>
/// Presentation row for a panel matched in the Shift Heatmap region filter or top-panel list.
/// </summary>
public sealed class AoiHotspotPanelRowViewModel : ViewModelBase
{
    public AoiHotspotPanelRowViewModel(int rank, AoiHeatmapPanelHit hit)
    {
        ArgumentNullException.ThrowIfNull(hit);

        Rank = rank;
        Row = hit.Row;
        Source = !string.IsNullOrWhiteSpace(hit.Row.Source) ? hit.Row.Source.Trim() : "-";
        bool hasBg = !string.IsNullOrWhiteSpace(hit.Row.SourceBg);
        bool hasFg = !string.IsNullOrWhiteSpace(hit.Row.SourceFg);
        if (hasBg && hasFg)
        {
            SourceBg = hit.Row.SourceBg;
            SourceFg = hit.Row.SourceFg;
        }
        else
        {
            var fallbackStyle = GuiDisplayState.GetMachineVisualStyle(Source == "-" ? null : Source);
            SourceBg = hasBg ? hit.Row.SourceBg : fallbackStyle.Background;
            SourceFg = hasFg ? hit.Row.SourceFg : fallbackStyle.Foreground;
        }
        PanelName = hit.Row.PanelName ?? string.Empty;
        Pmnt = !string.IsNullOrWhiteSpace(hit.Row.PMNT) ? hit.Row.PMNT : "-";
        WorkStation = !string.IsNullOrWhiteSpace(hit.Row.AoiWorkStation) ? hit.Row.AoiWorkStation.Trim() : "-";
        TimeFormatted = hit.Row.TimeFormatted ?? string.Empty;
        HitsInRegion = hit.HitsInRegion;
        MatchedCellCount = hit.MatchedCellCount;
        TopDefectCode = !string.IsNullOrWhiteSpace(hit.TopDefectCode)
            ? hit.TopDefectCode.Trim()
            : (!string.IsNullOrWhiteSpace(hit.Row.AoiDefectCode) ? hit.Row.AoiDefectCode.Trim() : "-");
        TopMesBelong = !string.IsNullOrWhiteSpace(hit.TopMesBelong) ? hit.TopMesBelong.Trim() : "Other";
        TopGroupColorHex = AoiSpatialPalette.GetGroupColorHex(TopMesBelong);
    }

    public int Rank { get; }

    public DisplayRowViewModel Row { get; }

    public string Source { get; }

    public string SourceBg { get; }

    public string SourceFg { get; }

    public string PanelName { get; }

    public string Pmnt { get; }

    public string WorkStation { get; }

    public string TimeFormatted { get; }

    public int HitsInRegion { get; }

    public int MatchedCellCount { get; }

    public string TopDefectCode { get; }

    public string TopMesBelong { get; }

    public string TopGroupColorHex { get; }
}
