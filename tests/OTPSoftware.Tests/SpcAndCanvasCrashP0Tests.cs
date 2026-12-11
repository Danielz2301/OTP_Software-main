using System.Windows;
using System.Windows.Controls;
using OTPSoftware.App.ViewModels;
using OTPSoftware.App.Views.Charts;
using OTPSoftware.App.Views.Inspectors;
using OTPSoftware.Core.Models;
using OTPSoftware.Core.Services;
using Xunit;

namespace OTPSoftware.Tests;

public sealed class SpcAndCanvasCrashP0Tests
{
    [Fact]
    public void ComputeSpcMetrics_AndHistogram_WithHugeFiniteValues_ProducesFinitePlotBoundsAndValidMetrics()
    {
        var service = new StatisticsService();
        double[] values = [1e200, -1e200, 1e200];

        SpcMetrics metricsWithWideSpec = service.ComputeSpcMetrics(values, lsl: -1e200, usl: 1e200);
        Assert.True(double.IsFinite(metricsWithWideSpec.Mean));
        Assert.True(double.IsFinite(metricsWithWideSpec.StdDev));
        Assert.True(metricsWithWideSpec.StdDev > 1e199);
        Assert.NotNull(metricsWithWideSpec.Cp);
        Assert.True(double.IsFinite(metricsWithWideSpec.Cp.Value));
        Assert.True(metricsWithWideSpec.Cp.Value > 0.1, $"Expected valid positive Cp, got {metricsWithWideSpec.Cp}");
        Assert.NotNull(metricsWithWideSpec.Cpk);
        Assert.True(double.IsFinite(metricsWithWideSpec.Cpk.Value));

        SpcMetrics cctMetrics = service.ComputeSpcMetrics(values, lsl: 5500.0, usl: 8000.0);
        Assert.True(double.IsFinite(cctMetrics.Mean));
        Assert.True(double.IsFinite(cctMetrics.StdDev));
        Assert.NotNull(cctMetrics.Cp);
        Assert.True(cctMetrics.Cp.Value > 0.0, $"Expected Cp > 0 instead of 0.0 from +Infinity StdDev, got {cctMetrics.Cp}");

        SpcHistogramData hist = service.GetSpcHistogramData(values, parameterName: "CCT", lsl: -1e200, usl: 1e200);
        AssertFiniteHistogram(hist);
        Assert.NotNull(hist.Metrics.Cp);
        Assert.NotEqual(0.0, hist.Metrics.Cp.Value);

        // Also guard near double.MaxValue where max - min and stdDev can overflow double.MaxValue
        double[] extremeValues = [double.MaxValue, -double.MaxValue, double.MaxValue];
        SpcHistogramData extremeHist = service.GetSpcHistogramData(extremeValues, parameterName: "White_Lv");
        AssertFiniteHistogram(extremeHist);

        // Single-bin request when binWidth exceeds double.MaxValue
        SpcHistogramData singleBinExtremeHist = service.GetSpcHistogramData(extremeValues, parameterName: "White_Lv", binCount: 1);
        AssertFiniteHistogram(singleBinExtremeHist);

        // Many samples at 1e308 where TotalCount * binWidth can overflow
        double[] manyExtremeValues = Enumerable.Range(0, 100).Select(i => i % 2 == 0 ? 1e308 : -1e308).ToArray();
        SpcHistogramData manyExtremeHist = service.GetSpcHistogramData(manyExtremeValues, parameterName: "White_Lv");
        AssertFiniteHistogram(manyExtremeHist);

        double[] constantMax = [double.MaxValue, double.MaxValue];
        SpcHistogramData constMaxHist = service.GetSpcHistogramData(constantMax, parameterName: "White_Lv");
        AssertFiniteHistogram(constMaxHist);
    }

    [Fact]
    public async Task ChartCanvasRenderer_RenderSpc_OnNarrow120x100CanvasAndNonFiniteData_DoesNotThrow()
    {
        await WpfStaTestHelper.RunAsync(() =>
        {
            var canvas = new Canvas
            {
                Width = 120.0,
                Height = 100.0
            };
            canvas.Measure(new Size(120.0, 100.0));
            canvas.Arrange(new Rect(0.0, 0.0, 120.0, 100.0));

            var renderer = new ChartCanvasRenderer();
            var service = new StatisticsService();
            SpcHistogramData validSpc = service.GetSpcHistogramData(
                [5800.0, 6200.0, 6500.0, 6800.0, 7100.0],
                parameterName: "CCT",
                lsl: 5500.0,
                usl: 8000.0);

            var longLabels = new ChartSpcLabels(
                YAxisTitle: "Count",
                XAxisTitle: "CCT",
                LslTagPrefix: "LowerSpecificationLimitVeryLongLabelPrefix",
                UslTagPrefix: "UpperSpecificationLimitVeryLongLabelPrefix",
                MeanTagPrefix: "ProcessMeanValueVeryLongLabelPrefix",
                CardTitle: "SPC Summary",
                CardMeanLabel: "Mean",
                CardStdDevLabel: "StdDev",
                CardSamplesLabel: "Samples",
                CardCpLabel: "Cp",
                CardCpkLabel: "Cpk");

            var validSnapshot = new ChartRenderSnapshot
            {
                Mode = ChartDisplayMode.SpcHistogram,
                ShowLines = true,
                ShowLabels = true,
                ZoomFactor = 1.0,
                IsEmpty = false,
                SpcData = validSpc,
                SpcLabels = longLabels
            };

            Exception? validEx = Record.Exception(() =>
                renderer.RenderSnapshot(canvas, validSnapshot, attachInteractiveHandlers: false));
            Assert.Null(validEx);
            Assert.True(canvas.Children.Count > 0);

            var syntheticNonFiniteSpc = new SpcHistogramData
            {
                ParameterName = "CCT",
                SpecDisplay = "5500 ~ 8000",
                Metrics = new SpcMetrics
                {
                    Mean = double.NaN,
                    StdDev = double.PositiveInfinity,
                    Min = double.NegativeInfinity,
                    Max = double.PositiveInfinity,
                    TotalCount = 3,
                    Lsl = 5500.0,
                    Usl = 8000.0,
                    Cp = double.NaN,
                    Cpk = double.PositiveInfinity
                },
                Bins =
                [
                    new HistogramBin
                    {
                        BinIndex = 0,
                        StartValue = double.NaN,
                        EndValue = double.PositiveInfinity,
                        CenterValue = double.NaN,
                        Count = 3,
                        Percentage = 100.0,
                        IsWithinSpec = true,
                        RangeLabel = "NaN ~ Inf"
                    }
                ],
                GaussianPoints =
                [
                    new GaussianCurvePoint(double.NaN, 0.1, double.PositiveInfinity),
                    new GaussianCurvePoint(double.PositiveInfinity, 0.2, double.NaN)
                ],
                MaxBinCount = 3,
                MaxGaussianScaledCount = double.PositiveInfinity,
                BinWidth = double.PositiveInfinity,
                PlotMinX = double.NaN,
                PlotMaxX = double.PositiveInfinity
            };

            var nonFiniteSnapshot = new ChartRenderSnapshot
            {
                Mode = ChartDisplayMode.SpcHistogram,
                ShowLines = true,
                ShowLabels = true,
                ZoomFactor = double.NaN,
                IsEmpty = false,
                SpcData = syntheticNonFiniteSpc,
                SpcLabels = longLabels
            };

            Exception? nonFiniteEx = Record.Exception(() =>
                renderer.RenderSnapshot(canvas, nonFiniteSnapshot, attachInteractiveHandlers: false));
            Assert.Null(nonFiniteEx);
            Assert.True(canvas.Children.Count > 0);

            var maxDoublePeakSnapshot = nonFiniteSnapshot with
            {
                SpcData = syntheticNonFiniteSpc with
                {
                    PlotMinX = 0.0,
                    PlotMaxX = 10.0,
                    MaxGaussianScaledCount = double.MaxValue
                }
            };
            Exception? maxPeakEx = Record.Exception(() =>
                renderer.RenderSnapshot(canvas, maxDoublePeakSnapshot, attachInteractiveHandlers: false));
            Assert.Null(maxPeakEx);
            Assert.True(canvas.Children.Count > 0);
        });
    }

    [Fact]
    public async Task AoiSpatialMapCanvas_NarrowViewport16To33Dip_WithRank128Defect_DoesNotThrow()
    {
        await WpfStaTestHelper.RunAsync(() =>
        {
            var row128 = new AoiDefectRowViewModel(
                rank: 128,
                point: new AoiDefectPoint
                {
                    NormX = 0.5f,
                    NormY = 0.5f,
                    DefectCode = "D128",
                    PanelX = 960,
                    PanelY = 540
                },
                metadata: new AoiDefectMetadata
                {
                    Code = "D128",
                    Name = "BrightDot",
                    MesBelong = "BrightDot"
                });

            var canvas = new AoiSpatialMapCanvas
            {
                DefectRows = [row128],
                SelectedDefectRow = row128
            };

            Size[] narrowSizes =
            [
                new(38.0, 38.0),
                new(40.0, 40.0),
                new(42.0, 42.0),
                new(50.0, 48.0),
                new(60.0, 50.0),
                new(65.0, 55.0),
                new(16.0, 16.0)
            ];

            bool exercisedWidth16To33 = false;
            foreach (Size size in narrowSizes)
            {
                Rect panelRect = AoiSpatialMapCanvas.ComputePanelViewportRect(size);
                if (!panelRect.IsEmpty &&
                    panelRect.Width >= 16.0 &&
                    panelRect.Width <= 33.0 &&
                    panelRect.Height >= 16.0)
                {
                    exercisedWidth16To33 = true;
                }

                Exception? layoutEx = Record.Exception(() =>
                {
                    canvas.Measure(size);
                    canvas.Arrange(new Rect(0.0, 0.0, size.Width, size.Height));
                });
                Assert.Null(layoutEx);
            }

            Assert.True(exercisedWidth16To33, "Expected at least one narrow viewport size to produce panelRect.Width in 16..33 DIP with panelRect.Height >= 16 DIP.");

            canvas.ZoomFactor = double.PositiveInfinity;
            Assert.Equal(1.0, canvas.ZoomFactor);

            canvas.ZoomFactor = double.NaN;
            Assert.Equal(1.0, canvas.ZoomFactor);
        });
    }

    private static void AssertFiniteHistogram(SpcHistogramData hist)
    {
        Assert.True(double.IsFinite(hist.Metrics.Mean));
        Assert.True(double.IsFinite(hist.Metrics.StdDev));
        Assert.True(double.IsFinite(hist.Metrics.Min));
        Assert.True(double.IsFinite(hist.Metrics.Max));
        if (hist.Metrics.Cp.HasValue)
        {
            Assert.True(double.IsFinite(hist.Metrics.Cp.Value));
        }
        if (hist.Metrics.Cpk.HasValue)
        {
            Assert.True(double.IsFinite(hist.Metrics.Cpk.Value));
        }

        Assert.True(double.IsFinite(hist.PlotMinX));
        Assert.True(double.IsFinite(hist.PlotMaxX));
        Assert.True(hist.PlotMaxX > hist.PlotMinX);
        Assert.True(double.IsFinite(hist.MaxGaussianScaledCount));
        Assert.True(double.IsFinite(hist.BinWidth));

        foreach (HistogramBin bin in hist.Bins)
        {
            Assert.True(double.IsFinite(bin.StartValue));
            Assert.True(double.IsFinite(bin.EndValue));
            Assert.True(double.IsFinite(bin.CenterValue));
        }

        foreach (GaussianCurvePoint pt in hist.GaussianPoints)
        {
            Assert.True(double.IsFinite(pt.X));
            Assert.True(double.IsFinite(pt.Density));
            Assert.True(double.IsFinite(pt.ScaledCount));
        }
    }

    [Fact]
    public void GetSpcHistogramData_OutlierDoesNotExplodeGaussianPeak_DegenerateSkipsCurve_AndDenseBellOnWideSpec()
    {
        var service = new StatisticsService();

        // 1. 20,000 normal White_Lv samples + 1 outlier -> binWidth >> sigma must NOT blow Gaussian peak past N
        var outlierSamples = new List<double>(20_001);
        for (int i = 0; i < 20_000; i++)
        {
            outlierSamples.Add(345.0 + (i % 11));
        }
        outlierSamples.Add(50000.0);

        SpcHistogramData outlierHist = service.GetSpcHistogramData(outlierSamples, parameterName: "White_Lv");
        Assert.True(
            outlierHist.MaxGaussianScaledCount <= outlierHist.Metrics.TotalCount,
            $"Gaussian peak {outlierHist.MaxGaussianScaledCount} must never exceed N ({outlierHist.Metrics.TotalCount}).");
        Assert.All(outlierHist.GaussianPoints, pt => Assert.True(pt.ScaledCount <= outlierHist.Metrics.TotalCount));

        // 2. Degenerate floating-point noise span [1.0, 1.0 + 2e-11] -> skip Gaussian curve cleanly
        SpcHistogramData degenerateHist = service.GetSpcHistogramData([1.0, 1.0 + 2e-11], parameterName: "White_Lv");
        Assert.Empty(degenerateHist.GaussianPoints);
        Assert.Equal(0.0, degenerateHist.MaxGaussianScaledCount);

        // 3. Narrow Flk distribution (1.5 +- 0.2) with wide spec (USL = 30.0) -> bell region +/-3 sigma must be densely sampled
        var flkSamples = new List<double>(500);
        for (int i = 0; i < 500; i++)
        {
            flkSamples.Add(1.5 + (((i % 21) - 10) * 0.02));
        }

        SpcHistogramData flkHist = service.GetSpcHistogramData(flkSamples, parameterName: "Flk", lsl: 0.0, usl: 30.0);
        double loBell = flkHist.Metrics.Mean - (3.0 * flkHist.Metrics.StdDev);
        double hiBell = flkHist.Metrics.Mean + (3.0 * flkHist.Metrics.StdDev);
        int pointsInBell = flkHist.GaussianPoints.Count(pt => pt.X >= loBell && pt.X <= hiBell);
        Assert.True(pointsInBell >= 20, $"Expected >= 20 Gaussian samples within +/-3 sigma for wide-spec Flk, got {pointsInBell}.");
    }
}
