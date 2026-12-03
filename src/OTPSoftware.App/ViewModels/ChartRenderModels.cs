using OTPSoftware.Core.Models;

namespace OTPSoftware.App.ViewModels;

/// <summary>
/// Associates an <see cref="ErrorChartPoint"/> with its rendered canvas coordinates for O(N) hit-testing.
/// </summary>
public sealed record PlottedChartPoint(ErrorChartPoint Point, double PlotX, double PlotY);

/// <summary>
/// Framework-agnostic localized tooltip text payload for a hovered defect node.
/// </summary>
public sealed record ChartTooltipContent(
    string Header,
    string Body,
    string Footer,
    string Group);

/// <summary>
/// Pre-localized axis and formatting labels for the Cumulative Timeline chart mode.
/// </summary>
public sealed record ChartTimelineLabels(
    string YAxisTitle,
    string XAxisTitle,
    string XTickTimeFormat);

/// <summary>
/// Pre-localized axis and cutoff labels for the Pareto 80/20 chart mode.
/// </summary>
public sealed record ChartParetoLabels(
    string CutoffTag,
    string YLeftTitle,
    string YRightTitle,
    string XAxisTitle);

/// <summary>
/// Pre-localized axis labels for the Hourly Throughput &amp; NG Rate chart mode.
/// </summary>
public sealed record ChartHourlyLabels(
    string YLeftTitle,
    string YRightTitle,
    string XAxisTitle);

/// <summary>
/// Pre-localized axis, specification limit, and KPI card labels for the SPC Histogram &amp; Gaussian Bell Curve mode.
/// </summary>
public sealed record ChartSpcLabels(
    string YAxisTitle,
    string XAxisTitle,
    string LslTagPrefix,
    string UslTagPrefix,
    string MeanTagPrefix,
    string CardTitle,
    string CardMeanLabel,
    string CardStdDevLabel,
    string CardSamplesLabel,
    string CardCpLabel,
    string CardCpkLabel,
    string OverallSigmaNote = "");

/// <summary>
/// Immutable ViewModel-prepared snapshot consumed by View-layer chart renderers and offscreen PNG exporters.
/// Contains zero WPF UI elements or dispatcher dependencies.
/// </summary>
public sealed record ChartRenderSnapshot
{
    public required ChartDisplayMode Mode { get; init; }
    public bool ShowLines { get; init; }
    public bool ShowLabels { get; init; }
    public double ZoomFactor { get; init; } = 1.0;
    public int VisualThreshold { get; init; } = 150;
    public bool IsEmpty { get; init; }

    public ErrorChartData? TimelineData { get; init; }
    public ChartTimelineLabels? TimelineLabels { get; init; }

    public ParetoChartData? ParetoData { get; init; }
    public ChartParetoLabels? ParetoLabels { get; init; }

    public HourlyTrendData? HourlyData { get; init; }
    public ChartHourlyLabels? HourlyLabels { get; init; }

    public SpcHistogramData? SpcData { get; init; }
    public ChartSpcLabels? SpcLabels { get; init; }
}

/// <summary>
/// Pure hex-color palette mapping for PMNT series so ViewModels stay independent of WPF Brushes.
/// </summary>
public static class ChartPalette
{
    public static readonly string[] GroupAHex =
        ["#38BDF8", "#3B82F6", "#10B981", "#22D3EE", "#60A5FA", "#818CF8"];

    public static readonly string[] GroupBHex =
        ["#EF4444", "#F59E0B", "#F87171", "#FB923C", "#F43F5E", "#FBBF24"];

    public static readonly string[] GroupOtherHex =
        ["#C084FC", "#A78BFA", "#E879F9", "#94A3B8"];

    public static string GetGroupAccentColor(string? group) =>
        string.Equals(group, "B", StringComparison.OrdinalIgnoreCase) ? GroupBHex[0]
        : string.Equals(group, "Other", StringComparison.OrdinalIgnoreCase) ? GroupOtherHex[0]
        : GroupAHex[0];

    public static string GetPmntSeriesHex(string? group, int seriesIndex = 0)
    {
        var palette = string.Equals(group, "B", StringComparison.OrdinalIgnoreCase) ? GroupBHex
            : string.Equals(group, "Other", StringComparison.OrdinalIgnoreCase) ? GroupOtherHex
            : GroupAHex;
        return palette[Math.Abs(seriesIndex) % palette.Length];
    }
}

