using System.Globalization;
using OTPSoftware.Core.Display;

namespace OTPSoftware.Core.Models;

/// <summary>
/// System-level AOI abnormal condition codes reported by GoArms (<c>MFFFO</c> / <c>MFPTN</c>).
/// Abnormal panels do not carry plot-valid spatial coordinates and must never be plotted at (0, 0).
/// </summary>
public enum AoiAbnormalKind
{
    None = 0,
    PicAbnormal = 1,
    AlgAbnormal = 2
}

/// <summary>
/// Active spatial inspection mode inside <c>MesDetailWindow</c>.
/// </summary>
public enum AoiInspectionMode
{
    PanelMap = 0,
    ShiftHeatmap = 1
}

/// <summary>
/// Normalized [0, 1] rectangular region within the aligned panel ROI,
/// supporting containment queries and formatting in 1920x1080 virtual panel coordinates.
/// </summary>
public readonly record struct NormalizedRect
{
    public const int PanelReferenceWidth = 1920;
    public const int PanelReferenceHeight = 1080;

    public double Left
    {
        get => field;
        init => field = Clamp01(value);
    }

    public double Top
    {
        get => field;
        init => field = Clamp01(value);
    }

    public double Right
    {
        get => field;
        init => field = Clamp01(value);
    }

    public double Bottom
    {
        get => field;
        init => field = Clamp01(value);
    }

    public NormalizedRect(double left, double top, double right, double bottom)
    {
        double l = Clamp01(left);
        double t = Clamp01(top);
        double r = Clamp01(right);
        double b = Clamp01(bottom);

        if (r < l) (l, r) = (r, l);
        if (b < t) (t, b) = (b, t);

        Left = l;
        Top = t;
        Right = r;
        Bottom = b;
    }

    public double Width => Math.Max(0.0, Math.Max(Left, Right) - Math.Min(Left, Right));

    public double Height => Math.Max(0.0, Math.Max(Top, Bottom) - Math.Min(Top, Bottom));

    public bool Contains(double x, double y)
    {
        if (double.IsNaN(x) || double.IsNaN(y))
            return false;

        double minX = Math.Min(Left, Right);
        double maxX = Math.Max(Left, Right);
        double minY = Math.Min(Top, Bottom);
        double maxY = Math.Max(Top, Bottom);

        return x >= minX && x <= maxX && y >= minY && y <= maxY;
    }

    public string ToPanelCoordinateLabel()
    {
        int minX = Math.Clamp((int)Math.Round(Math.Min(Left, Right) * PanelReferenceWidth), 0, PanelReferenceWidth);
        int maxX = Math.Clamp((int)Math.Round(Math.Max(Left, Right) * PanelReferenceWidth), 0, PanelReferenceWidth);
        int minY = Math.Clamp((int)Math.Round(Math.Min(Top, Bottom) * PanelReferenceHeight), 0, PanelReferenceHeight);
        int maxY = Math.Clamp((int)Math.Round(Math.Max(Top, Bottom) * PanelReferenceHeight), 0, PanelReferenceHeight);

        return string.Create(CultureInfo.InvariantCulture, $"({minX}..{maxX}, {minY}..{maxY})");
    }

    private static double Clamp01(double value) =>
        double.IsNaN(value) ? 0.0 : Math.Clamp(value, 0.0, 1.0);
}

/// <summary>
/// Compact value-type spatial defect record parsed from GoArms <c>UnLoad_1.log</c>
/// (<c>aoi.TestData.TotalDefectInfo</c> or <c>&lt;DEFECTCOORDINATE&gt;</c> fallback).
/// </summary>
public readonly record struct AoiDefectPoint
{
    public AoiDefectPoint()
    {
    }

    public float NormX { get; init; }
    public float NormY { get; init; }
    public float NormLeft { get; init; }
    public float NormTop { get; init; }
    public float NormWidth { get; init; }
    public float NormHeight { get; init; }
    public ushort PanelX { get; init; }
    public ushort PanelY { get; init; }
    public short DefectTypeId { get; init; } = -1;
    public string DefectCode { get; init; } = string.Empty;
    public string DefectGrade { get; init; } = string.Empty;
    public string CameraName { get; init; } = string.Empty;
    public string PicName { get; init; } = string.Empty;
    public float SizeRealMm { get; init; }
    public float AreaRealMm2 { get; init; }
    public float Semu { get; init; }
    public float YMean { get; init; }
    public float YMax { get; init; }
    public bool IsFromMesFallback { get; init; }
}

/// <summary>
/// Resolved CSOT GoArms defect taxonomy metadata for a classified <see cref="AoiDefectPoint"/>.
/// </summary>
public sealed record AoiDefectMetadata
{
    public static readonly IReadOnlyList<string> CanonicalMesBelongGroups =
    [
        "BrightDot",
        "BlackDot",
        "Line",
        "Mura",
        "Block",
        "LightLeak",
        "DengYing",
        "Other"
    ];

    public string Code { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string MesBelong { get; init; } = "Other";
    public int Belong { get; init; } = 4;
    public int TypeId { get; init; } = -1;
    public int PriorityRank { get; init; } = 16;
    public AoiAbnormalKind AbnormalKind { get; init; } = AoiAbnormalKind.None;
    public string Origin { get; init; } = string.Empty;
}

/// <summary>
/// Ranking order applied to matched panels before applying the top-panel display cap.
/// </summary>
public enum AoiHeatmapSortMode
{
    MostHits = 0,
    Latest = 1
}

/// <summary>
/// Multi-facet filter specification for <c>AoiSpatialHeatmapBuilder</c>.
/// </summary>
public sealed record AoiHeatmapFilterSpec
{
    public const string AllValue = "All";

    public string Machine { get; init; } = AllValue;
    public string WorkStation { get; init; } = AllValue;
    public string CameraName { get; init; } = AllValue;
    public string MesBelong { get; init; } = AllValue;
    public string DefectCode { get; init; } = AllValue;
    public string DefectName { get; init; } = AllValue;
    public string PicName { get; init; } = AllValue;
    public int HotspotPanelThreshold { get; init; } = 3;
    public AoiHeatmapSortMode SortMode { get; init; } = AoiHeatmapSortMode.MostHits;

    public static bool IsUnfiltered(string? value) =>
        string.IsNullOrWhiteSpace(value) ||
        string.Equals(value.Trim(), AllValue, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Single grid cell inside the <c>32x18</c> shift spatial defect heatmap.
/// </summary>
public sealed record AoiHeatmapCell
{
    public int Col { get; init; }
    public int Row { get; init; }
    public NormalizedRect NormalizedBounds { get; init; }
    public int DefectCount { get; init; }
    public int PanelCount { get; init; }
    public string DominantMesBelong { get; init; } = string.Empty;
    public string TopDefectCode { get; init; } = string.Empty;
    public bool IsHotspot { get; init; }
}

/// <summary>
/// Individual defect marker rendered in the optional shift heatmap scatter overlay.
/// </summary>
public readonly record struct AoiHeatmapScatterPoint
{
    public AoiHeatmapScatterPoint()
    {
    }

    public float NormX { get; init; }
    public float NormY { get; init; }
    public string MesBelong { get; init; } = string.Empty;
    public string DefectCode { get; init; } = string.Empty;
    public string PanelName { get; init; } = string.Empty;
}

/// <summary>
/// Immutable UI-thread snapshot of a panel row for safe two-pass off-thread shift heatmap aggregation.
/// </summary>
public readonly record struct AoiHeatmapPanelSnapshot(
    DisplayRowViewModel Row,
    string Source,
    string PanelName,
    DateTime? Timestamp,
    string AoiWorkStation,
    string AoiDefectCode,
    AoiAbnormalKind AoiAbnormalKind,
    bool HasAoiOrUnloadData,
    IReadOnlyList<AoiDefectPoint> AoiDefects)
{
    public static AoiHeatmapPanelSnapshot FromRow(DisplayRowViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);

        return new AoiHeatmapPanelSnapshot(
            Row: row,
            Source: row.Source ?? string.Empty,
            PanelName: row.PanelName ?? string.Empty,
            Timestamp: row.Timestamp,
            AoiWorkStation: row.AoiWorkStation ?? string.Empty,
            AoiDefectCode: row.AoiDefectCode ?? string.Empty,
            AoiAbnormalKind: row.AoiAbnormalKind,
            HasAoiOrUnloadData: row.HasAoiOrUnloadData,
            AoiDefects: SnapshotDefects(row.AoiDefects));
    }

    /// <summary>
    /// Creates a spatial-only snapshot for core heatmap summaries (without a UI <see cref="DisplayRowViewModel"/>).
    /// </summary>
    public static AoiHeatmapPanelSnapshot FromUnit(UnitRecord unit)
    {
        ArgumentNullException.ThrowIfNull(unit);

        return new AoiHeatmapPanelSnapshot(
            Row: null!,
            Source: unit.Source ?? string.Empty,
            PanelName: unit.PanelName ?? string.Empty,
            Timestamp: unit.Timestamp,
            AoiWorkStation: unit.AoiWorkStation ?? string.Empty,
            AoiDefectCode: unit.AoiDefectCode ?? string.Empty,
            AoiAbnormalKind: unit.AoiAbnormalKind,
            HasAoiOrUnloadData: unit.HasAoiOrUnloadData,
            AoiDefects: SnapshotDefects(unit.AoiDefects));
    }

    private static IReadOnlyList<AoiDefectPoint> SnapshotDefects(IReadOnlyList<AoiDefectPoint>? defects)
    {
        if (defects is null || defects.Count == 0)
            return [];

        if (defects is AoiDefectPoint[] array)
            return array;

        var copy = new AoiDefectPoint[defects.Count];
        for (int i = 0; i < copy.Length; i++)
        {
            copy[i] = defects[i];
        }
        return copy;
    }
}

/// <summary>
/// Matched panel summary produced by shift heatmap region drill-down or top-panel ranking.
/// </summary>
public sealed record AoiHeatmapPanelHit
{
    public required DisplayRowViewModel Row { get; init; }
    public int HitsInRegion { get; init; }
    public int MatchedCellCount { get; init; }
    public string TopDefectCode { get; init; } = string.Empty;
    public string TopMesBelong { get; init; } = string.Empty;
}

/// <summary>
/// Bounded matched panel hits along with the uncapped total number of matching panels in scope.
/// </summary>
public sealed record AoiHeatmapPanelMatchResult(IReadOnlyList<AoiHeatmapPanelHit> Hits, int TotalMatchedPanels)
{
    public static AoiHeatmapPanelMatchResult Empty { get; } = new([], 0);
}

/// <summary>
/// Aggregated shift spatial heatmap grid, scatter overlay points, abnormal counters, and dynamic filter lists.
/// </summary>
public sealed record AoiSpatialHeatmapResult
{
    public static AoiSpatialHeatmapResult Empty { get; } = new();

    public int Columns { get; init; } = 32;
    public int Rows { get; init; } = 18;
    public IReadOnlyList<AoiHeatmapCell> Cells { get; init; } = [];
    public IReadOnlyList<AoiHeatmapScatterPoint> ScatterPoints { get; init; } = [];
    public int TotalInputPanels { get; init; }
    public int PlottedPanels { get; init; }
    public int TotalPlottedDefects { get; init; }
    public int PicAbnormalCount { get; init; }
    public int AlgAbnormalCount { get; init; }
    public string? SinglePicAbnormalMachine { get; init; }
    public string? SingleAlgAbnormalMachine { get; init; }
    public int MaxCellPanelCount { get; init; }
    public int HotspotCellCount { get; init; }
    public IReadOnlyList<string> Machines { get; init; } = [];
    public IReadOnlyList<string> WorkStations { get; init; } = [];
    public IReadOnlyList<string> Cameras { get; init; } = [];
    public IReadOnlyList<string> MesBelongs { get; init; } = [];
    public IReadOnlyList<string> DefectCodes { get; init; } = [];
    public IReadOnlyList<string> DefectNames { get; init; } = [];
    public IReadOnlyList<string> PicNames { get; init; } = [];
}
