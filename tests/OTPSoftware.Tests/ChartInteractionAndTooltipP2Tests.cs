using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using OTPSoftware.App.ViewModels;
using OTPSoftware.App.Views;
using OTPSoftware.App.Views.Charts;
using OTPSoftware.Core.Models;
using OTPSoftware.Core.Services;
using Xunit;

namespace OTPSoftware.Tests;

public sealed class ChartInteractionAndTooltipP2Tests
{
    private static (Grid ParentGrid, Canvas ChartCanvas, ScaleTransform Scale, TranslateTransform Translate) CreateChartHost(
        double width = 800.0,
        double height = 400.0,
        double zoom = 1.0)
    {
        var scale = new ScaleTransform(zoom, zoom);
        var translate = new TranslateTransform(0.0, 0.0);
        var group = new TransformGroup();
        group.Children.Add(scale);
        group.Children.Add(translate);

        var canvas = new Canvas
        {
            Width = width,
            Height = height,
            RenderTransformOrigin = new Point(0, 0),
            RenderTransform = group
        };

        var grid = new Grid
        {
            Width = width,
            Height = height,
            ClipToBounds = true
        };
        grid.Children.Add(canvas);

        grid.Measure(new Size(width, height));
        grid.Arrange(new Rect(0.0, 0.0, width, height));
        return (grid, canvas, scale, translate);
    }

    private static ChartRenderSnapshot BuildTimelineSnapshot(double zoomFactor = 1.0)
    {
        var t0 = new DateTime(2026, 5, 10, 8, 0, 0, DateTimeKind.Local);
        var t1 = t0.AddMinutes(30);

        var pt1 = new ErrorChartPoint
        {
            PointIndex = 0,
            UnitIndex = 0,
            Pmnt = "PMNT-A1",
            Group = "A",
            Timestamp = t0,
            TimeFormatted = t0.ToString("HH:mm:ss"),
            ShortTime = t0.ToString("HH:mm"),
            ErrorCount = 1,
            TotalPmntError = 2,
            IsPeakForPmnt = false,
            Errors = ["XYLV"],
            ErrorText = "XYLV"
        };

        var pt2 = new ErrorChartPoint
        {
            PointIndex = 1,
            UnitIndex = 1,
            Pmnt = "PMNT-A1",
            Group = "A",
            Timestamp = t1,
            TimeFormatted = t1.ToString("HH:mm:ss"),
            ShortTime = t1.ToString("HH:mm"),
            ErrorCount = 2,
            TotalPmntError = 2,
            IsPeakForPmnt = true,
            Errors = ["FLICKER"],
            ErrorText = "FLICKER"
        };

        var series = new ErrorChartSeries("PMNT-A1", "A", 2, [pt1, pt2]);
        var chartData = new ErrorChartData
        {
            Points = [pt1, pt2],
            Series = [series],
            TotalErrors = 2,
            UniquePmntCount = 1,
            MaxErrorCount = 2,
            MinTime = t0,
            MaxTime = t1,
            TopPmnt = "PMNT-A1",
            TopPmntCount = 2
        };

        return new ChartRenderSnapshot
        {
            Mode = ChartDisplayMode.CumulativeTimeline,
            ShowLines = true,
            ShowLabels = true,
            ZoomFactor = zoomFactor,
            IsEmpty = false,
            TimelineData = chartData,
            TimelineLabels = new ChartTimelineLabels("Cumulative Errors", "Time", "HH:mm")
        };
    }

    private static ChartRenderSnapshot BuildSpcSnapshot(double zoomFactor = 1.0)
    {
        var service = new StatisticsService();
        SpcHistogramData spc = service.GetSpcHistogramData(
            [5600.0, 5850.0, 6100.0, 6350.0, 6600.0, 6850.0, 7100.0, 7350.0, 7600.0, 7850.0],
            parameterName: "CCT",
            lsl: 5500.0,
            usl: 8000.0,
            binCount: 8);

        var labels = new ChartSpcLabels(
            YAxisTitle: "Count",
            XAxisTitle: "CCT",
            LslTagPrefix: "LSL",
            UslTagPrefix: "USL",
            MeanTagPrefix: "Mean",
            CardTitle: "SPC Summary",
            CardMeanLabel: "Mean",
            CardStdDevLabel: "StdDev",
            CardSamplesLabel: "Samples",
            CardCpLabel: "Cp",
            CardCpkLabel: "Cpk");

        return new ChartRenderSnapshot
        {
            Mode = ChartDisplayMode.SpcHistogram,
            ShowLines = true,
            ShowLabels = true,
            ZoomFactor = zoomFactor,
            IsEmpty = false,
            SpcData = spc,
            SpcLabels = labels
        };
    }

    private static ChartTooltipContent DummyPointTooltip(ErrorChartPoint pt) =>
        new(pt.Pmnt, $"Count: {pt.ErrorCount}", pt.TimeFormatted, pt.Group);

    [Fact]
    public async Task ZoomedDragPan_ThenRelease_DoesNotFirePmntClick_EvenWhenCanvasLocalPosIsUnchangedOrDraggedBackWithin4px()
    {
        await WpfStaTestHelper.RunAsync(() =>
        {
            var (_, canvas, _, translate) = CreateChartHost(800.0, 400.0, zoom: 4.0);
            var renderer = new ChartCanvasRenderer();
            var clicked = new List<string>();
            bool isPanning = false;
            double zoom = 4.0;

            renderer.RenderSnapshot(
                canvas,
                BuildTimelineSnapshot(zoom),
                tooltipBuilder: DummyPointTooltip,
                isPanningAccessor: () => isPanning,
                zoomFactorAccessor: () => zoom,
                onPmntClick: pmnt => clicked.Add(pmnt));

            Assert.NotEmpty(renderer.PlottedPoints);
            PlottedChartPoint target = renderer.PlottedPoints[0];
            var canvasPos = new Point(target.PlotX, target.PlotY);
            var startParentPos = new Point(120.0, 120.0);

            // 1. Stationary zoomed click (<= 4px in parent coordinates) fires on LeftUp ONLY
            Assert.True(renderer.HandlePointerLeftDown(canvas, startParentPos));
            Assert.Empty(clicked);

            renderer.HandlePointerMove(canvas, canvasPos, new Point(startParentPos.X + 2.0, startParentPos.Y + 2.0));
            Assert.True(renderer.HandlePointerLeftUp(canvas, canvasPos, new Point(startParentPos.X + 2.0, startParentPos.Y + 2.0)));
            Assert.Equal(["PMNT-A1"], clicked);

            // 2. Dragged pan where canvas-local position stays (PlotX, PlotY) due to TranslateTransform moving with mouse,
            //    and even dragged back within 2px of start before release -> MUST suppress click
            clicked.Clear();
            Assert.True(renderer.HandlePointerLeftDown(canvas, startParentPos));

            isPanning = true;
            translate.X = -40.0;
            renderer.HandlePointerMove(canvas, canvasPos, new Point(startParentPos.X + 40.0, startParentPos.Y));

            // Drag back to +2px from original parent start
            translate.X = -2.0;
            isPanning = false;
            renderer.HandlePointerMove(canvas, canvasPos, new Point(startParentPos.X + 2.0, startParentPos.Y));

            Assert.False(renderer.HandlePointerLeftUp(canvas, canvasPos, new Point(startParentPos.X + 2.0, startParentPos.Y)));
            Assert.Empty(clicked);

            // 3. Parent drag > 4px then dragged back within 2px even without isPanning accessor flipping -> still latched & suppressed
            Assert.True(renderer.HandlePointerLeftDown(canvas, startParentPos));
            renderer.HandlePointerMove(canvas, canvasPos, new Point(startParentPos.X + 12.0, startParentPos.Y));
            renderer.HandlePointerMove(canvas, canvasPos, new Point(startParentPos.X + 1.0, startParentPos.Y));
            Assert.False(renderer.HandlePointerLeftUp(canvas, canvasPos, new Point(startParentPos.X + 1.0, startParentPos.Y)));
            Assert.Empty(clicked);

            renderer.Detach();
        });
    }

    [Fact]
    public async Task EscapeOrCancelPendingClick_SuppressesClickOnSubsequentRelease_AndRightClickIgnoredWhilePanning()
    {
        await WpfStaTestHelper.RunAsync(() =>
        {
            var (_, canvas, _, _) = CreateChartHost(800.0, 400.0, zoom: 4.0);
            var renderer = new ChartCanvasRenderer();
            var leftClicked = new List<string>();
            var rightClicked = new List<string>();
            bool isPanning = false;

            renderer.RenderSnapshot(
                canvas,
                BuildTimelineSnapshot(4.0),
                tooltipBuilder: DummyPointTooltip,
                isPanningAccessor: () => isPanning,
                zoomFactorAccessor: () => 4.0,
                onPmntClick: pmnt => leftClicked.Add(pmnt),
                onPmntRightClick: pmnt => rightClicked.Add(pmnt));

            PlottedChartPoint target = renderer.PlottedPoints[0];
            var canvasPos = new Point(target.PlotX, target.PlotY);
            var parentPos = new Point(100.0, 100.0);

            Assert.True(renderer.HandlePointerLeftDown(canvas, parentPos));
            renderer.CancelPendingClick();
            Assert.False(renderer.HandlePointerLeftUp(canvas, canvasPos, parentPos));
            Assert.Empty(leftClicked);

            isPanning = true;
            Assert.False(renderer.HandlePointerRightDown(canvas, canvasPos));
            Assert.Empty(rightClicked);

            isPanning = false;
            Assert.True(renderer.HandlePointerRightDown(canvas, canvasPos));
            Assert.Equal(["PMNT-A1"], rightClicked);

            // Detach must clear pending left-press state and close tooltip cleanly
            Assert.True(renderer.HandlePointerLeftDown(canvas, parentPos));
            renderer.HandlePointerMove(canvas, canvasPos, parentPos);
            Assert.NotNull(renderer.SharedToolTip);
            Assert.True(renderer.SharedToolTip!.IsOpen);

            renderer.Detach();
            Assert.False(renderer.SharedToolTip.IsOpen);
            Assert.False(renderer.HandlePointerLeftUp(canvas, canvasPos, parentPos));
            Assert.Empty(leftClicked);
        });
    }

    [Fact]
    public async Task GetEffectiveHitRadius_ScalesInverselyWithZoom_Preventing80pxBallooningAt800Percent()
    {
        await WpfStaTestHelper.RunAsync(() =>
        {
            var (_, canvas, scale, _) = CreateChartHost(800.0, 400.0, zoom: 1.0);
            var renderer = new ChartCanvasRenderer();
            var clicked = new List<string>();
            double accessorZoom = 1.0;

            renderer.RenderSnapshot(
                canvas,
                BuildTimelineSnapshot(1.0),
                tooltipBuilder: DummyPointTooltip,
                isPanningAccessor: () => false,
                zoomFactorAccessor: () => accessorZoom,
                onPmntClick: pmnt => clicked.Add(pmnt));

            Assert.Equal(10.0, renderer.GetEffectiveHitRadius(canvas, 10.0), 4);

            scale.ScaleX = 4.0;
            scale.ScaleY = 4.0;
            Assert.Equal(2.5, renderer.GetEffectiveHitRadius(canvas, 10.0), 4);

            scale.ScaleX = 8.0;
            scale.ScaleY = 8.0;
            Assert.Equal(1.25, renderer.GetEffectiveHitRadius(canvas, 10.0), 4);

            // Backward compatibility: explicit FindNearestPoint(..., maxDistance: 10.0) stays unscaled
            PlottedChartPoint target = renderer.PlottedPoints[0];
            Assert.NotNull(renderer.FindNearestPoint(target.PlotX + 3.0, target.PlotY, 10.0));

            // At 8x zoom, 3.0 local DIPs == 24 screen DIPs: MUST NOT hit on LeftUp!
            var offTargetCanvasPos = new Point(target.PlotX + 3.0, target.PlotY);
            var parentPos = new Point(150.0, 150.0);
            Assert.True(renderer.HandlePointerLeftDown(canvas, parentPos));
            Assert.False(renderer.HandlePointerLeftUp(canvas, offTargetCanvasPos, parentPos));
            Assert.Empty(clicked);

            // At 8x zoom, 1.0 local DIP == 8 screen DIPs (<= 10 screen DIPs): MUST hit!
            var nearTargetCanvasPos = new Point(target.PlotX + 1.0, target.PlotY);
            Assert.True(renderer.HandlePointerLeftDown(canvas, parentPos));
            Assert.True(renderer.HandlePointerLeftUp(canvas, nearTargetCanvasPos, parentPos));
            Assert.Equal(["PMNT-A1"], clicked);

            // Fallback to _zoomFactorAccessor (clamped [1.0, 8.0]) when RenderTransform is unscaled
            canvas.RenderTransform = Transform.Identity;
            accessorZoom = 4.0;
            Assert.Equal(2.5, renderer.GetEffectiveHitRadius(canvas, 10.0), 4);
            accessorZoom = 16.0;
            Assert.Equal(1.25, renderer.GetEffectiveHitRadius(canvas, 10.0), 4);
            accessorZoom = double.NaN;
            Assert.Equal(10.0, renderer.GetEffectiveHitRadius(canvas, 10.0), 4);

            renderer.Detach();
        });
    }

    [Fact]
    public async Task SpcTooltip_UsesRelativePlacementOnUnscaledParent_UpdatesOffsetAcrossContiguousBins_AndHidesOnRerenderOrPan()
    {
        await WpfStaTestHelper.RunAsync(() =>
        {
            var (parentGrid, canvas, _, _) = CreateChartHost(900.0, 500.0, zoom: 1.0);
            var renderer = new ChartCanvasRenderer();
            bool isPanning = false;
            int spcTooltipBuildCount = 0;

            ChartRenderSnapshot spcSnapshot = BuildSpcSnapshot(1.0);
            renderer.RenderSnapshot(
                canvas,
                spcSnapshot,
                isPanningAccessor: () => isPanning,
                zoomFactorAccessor: () => 1.0,
                spcTooltipBuilder: (bin, param) =>
                {
                    spcTooltipBuildCount++;
                    return new ChartTooltipContent($"{param} #{bin.BinIndex + 1}", $"Count={bin.Count}", bin.RangeLabel, "A");
                });

            Assert.True(renderer.PlottedHistogramBins.Count >= 5);

            var bin0 = renderer.PlottedHistogramBins[0];
            var bin4 = renderer.PlottedHistogramBins[4];

            // Enter bin 0
            var bin0Pos = new Point(bin0.Bounds.X + (bin0.Bounds.Width * 0.3), bin0.Bounds.Y + (bin0.Bounds.Height * 0.5));
            renderer.HandlePointerMove(canvas, bin0Pos, bin0Pos);

            Assert.NotNull(renderer.SharedToolTip);
            Assert.True(renderer.SharedToolTip!.IsOpen);
            Assert.Equal(PlacementMode.Relative, renderer.SharedToolTip.Placement);
            Assert.Same(parentGrid, renderer.SharedToolTip.PlacementTarget);
            Assert.Null(canvas.ToolTip);
            Assert.Equal(1, spcTooltipBuildCount);
            double offsetStep1 = renderer.SharedToolTip.HorizontalOffset;

            // Move inside SAME bin 0 -> offset moves, tooltip text NOT rebuilt
            var bin0Pos2 = new Point(bin0.Bounds.X + (bin0.Bounds.Width * 0.7), bin0.Bounds.Y + (bin0.Bounds.Height * 0.5));
            renderer.HandlePointerMove(canvas, bin0Pos2, bin0Pos2);
            double offsetStep2 = renderer.SharedToolTip.HorizontalOffset;
            Assert.True(offsetStep2 > offsetStep1);
            Assert.Equal(1, spcTooltipBuildCount);

            // Move across intermediate bins to bin 4 -> offset updates each step & text rebuilds per bin change
            var bin2 = renderer.PlottedHistogramBins[2];
            var bin2Pos = new Point(bin2.Bounds.X + (bin2.Bounds.Width * 0.5), bin2.Bounds.Y + (bin2.Bounds.Height * 0.5));
            renderer.HandlePointerMove(canvas, bin2Pos, bin2Pos);
            double offsetStep3 = renderer.SharedToolTip.HorizontalOffset;
            Assert.True(offsetStep3 > offsetStep2);
            Assert.Equal(2, spcTooltipBuildCount);

            var bin4Pos = new Point(bin4.Bounds.X + (bin4.Bounds.Width * 0.5), bin4.Bounds.Y + (bin4.Bounds.Height * 0.5));
            renderer.HandlePointerMove(canvas, bin4Pos, bin4Pos);
            double offsetStep4 = renderer.SharedToolTip.HorizontalOffset;
            Assert.True(offsetStep4 > offsetStep3);
            Assert.Equal(3, spcTooltipBuildCount);

            // Start panning -> tooltip MUST close
            isPanning = true;
            renderer.HandlePointerMove(canvas, bin4Pos, bin4Pos);
            Assert.False(renderer.SharedToolTip.IsOpen);

            // Re-hover, then call RenderSnapshot with NON-EMPTY snapshot -> tooltip MUST close
            isPanning = false;
            renderer.HandlePointerMove(canvas, bin2Pos, bin2Pos);
            Assert.True(renderer.SharedToolTip.IsOpen);

            renderer.RenderSnapshot(
                canvas,
                spcSnapshot,
                isPanningAccessor: () => isPanning,
                zoomFactorAccessor: () => 1.0);
            Assert.False(renderer.SharedToolTip.IsOpen);

            // Re-hover, then move off hit region onto empty margin -> tooltip MUST close
            renderer.HandlePointerMove(canvas, bin2Pos, bin2Pos);
            Assert.True(renderer.SharedToolTip.IsOpen);
            renderer.HandlePointerMove(canvas, new Point(5.0, 5.0), new Point(5.0, 5.0));
            Assert.False(renderer.SharedToolTip.IsOpen);

            // Re-hover, then InvalidateTooltip / HandlePointerLeave -> tooltip MUST close
            renderer.HandlePointerMove(canvas, bin2Pos, bin2Pos);
            Assert.True(renderer.SharedToolTip.IsOpen);
            renderer.InvalidateTooltip();
            Assert.False(renderer.SharedToolTip.IsOpen);

            renderer.HandlePointerMove(canvas, bin2Pos, bin2Pos);
            Assert.True(renderer.SharedToolTip.IsOpen);
            renderer.HandlePointerLeave(canvas);
            Assert.False(renderer.SharedToolTip.IsOpen);

            // Verify Pareto & Hourly zoomed cursor consistency (SizeAll when ZoomFactor > 1.01, Arrow when 1.0)
            var paretoData = new ParetoChartData
            {
                Items = [new ParetoChartItem { Label = "PMNT-A1", Group = "A", Count = 5, Percentage = 100.0, CumulativePercentage = 100.0 }],
                TotalDefects = 5,
                MaxCount = 5,
                TopLabel = "PMNT-A1",
                VitalFewCount = 1
            };
            var paretoLabels = new ChartParetoLabels("80%", "Count", "Cum %", "Fixture");
            renderer.RenderSnapshot(canvas, new ChartRenderSnapshot
            {
                Mode = ChartDisplayMode.DefectPareto,
                ZoomFactor = 2.0,
                IsEmpty = false,
                ParetoData = paretoData,
                ParetoLabels = paretoLabels
            });
            Assert.Equal(Cursors.SizeAll, canvas.Cursor);

            var hourlyData = new HourlyTrendData
            {
                Buckets = [new HourlyThroughputBucket { HourStart = DateTime.Today, HourLabel = "08:00", TotalCount = 10, OkCount = 9, NgCount = 1, NgRatePercent = 10.0, FpyPercent = 90.0 }],
                TotalUnits = 10,
                TotalOk = 9,
                TotalNg = 1,
                MaxHourlyTotal = 10,
                MaxNgRatePercent = 10.0,
                ShiftLabel = "Day"
            };
            var hourlyLabels = new ChartHourlyLabels("Units", "NG %", "Hour");
            renderer.RenderSnapshot(canvas, new ChartRenderSnapshot
            {
                Mode = ChartDisplayMode.HourlyTrend,
                ZoomFactor = 2.0,
                IsEmpty = false,
                HourlyData = hourlyData,
                HourlyLabels = hourlyLabels
            });
            Assert.Equal(Cursors.SizeAll, canvas.Cursor);

            renderer.RenderSnapshot(canvas, new ChartRenderSnapshot
            {
                Mode = ChartDisplayMode.HourlyTrend,
                ZoomFactor = 1.0,
                IsEmpty = false,
                HourlyData = hourlyData,
                HourlyLabels = hourlyLabels
            });
            Assert.Equal(Cursors.Arrow, canvas.Cursor);

            renderer.Detach();
        });
    }

    [Fact]
    public async Task ReclampTranslateTransform_AfterHoldEndZoomAnimationAndWindowShrink_ClampsOffscreenPan()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            var tt = new TranslateTransform(0.0, 0.0);
            var tcsX = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var tcsY = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var animX = new DoubleAnimation(0.0, -3600.0, new Duration(TimeSpan.FromMilliseconds(30)));
            animX.Completed += (_, _) => tcsX.TrySetResult();
            var animY = new DoubleAnimation(0.0, -1800.0, new Duration(TimeSpan.FromMilliseconds(30)));
            animY.Completed += (_, _) => tcsY.TrySetResult();

            tt.BeginAnimation(TranslateTransform.XProperty, animX);
            tt.BeginAnimation(TranslateTransform.YProperty, animY);

            await Task.WhenAll(tcsX.Task, tcsY.Task).WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(-3600.0, tt.X, 2);
            Assert.Equal(-1800.0, tt.Y, 2);
            Assert.True(tt.HasAnimatedProperties);

            // Degenerate / minimized container sizes must skip re-clamping
            ErrorTrendChartWindow.ReclampTranslateTransform(tt, 4.0, 1.0, 400.0);
            Assert.Equal(-3600.0, tt.X, 2);
            ErrorTrendChartWindow.ReclampTranslateTransform(tt, 4.0, 800.0, 0.0);
            Assert.Equal(-1800.0, tt.Y, 2);
            ErrorTrendChartWindow.ReclampTranslateTransform(tt, double.NaN, 800.0, 400.0);
            Assert.Equal(-3600.0, tt.X, 2);

            // Shrink from 1200x600 -> 800x400 at 4x zoom => minX = -2400, minY = -1200
            ErrorTrendChartWindow.ReclampTranslateTransform(tt, 4.0, 800.0, 400.0);
            Assert.Equal(-2400.0, tt.X, 2);
            Assert.Equal(-1200.0, tt.Y, 2);

            // HoldEnd value that IS still within bounds must NOT revert to pre-animation local 0.0
            var ttInBounds = new TranslateTransform(0.0, 0.0);
            var tcs2X = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var tcs2Y = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var anim2X = new DoubleAnimation(0.0, -500.0, new Duration(TimeSpan.FromMilliseconds(30)));
            anim2X.Completed += (_, _) => tcs2X.TrySetResult();
            var anim2Y = new DoubleAnimation(0.0, -300.0, new Duration(TimeSpan.FromMilliseconds(30)));
            anim2Y.Completed += (_, _) => tcs2Y.TrySetResult();

            ttInBounds.BeginAnimation(TranslateTransform.XProperty, anim2X);
            ttInBounds.BeginAnimation(TranslateTransform.YProperty, anim2Y);
            await Task.WhenAll(tcs2X.Task, tcs2Y.Task).WaitAsync(TimeSpan.FromSeconds(5));

            ErrorTrendChartWindow.ReclampTranslateTransform(ttInBounds, 4.0, 800.0, 400.0);
            Assert.Equal(-500.0, ttInBounds.X, 2);
            Assert.Equal(-300.0, ttInBounds.Y, 2);

            Assert.Equal((0.0, 0.0), ErrorTrendChartWindow.ClampChartPan(-100.0, -100.0, 1.0, 800.0, 400.0));
        });
    }

    [Fact]
    public async Task OnCanvasMouseMove_WhenLeftButtonReleasedAt1xZoom_ClearsStalePendingLeftPress()
    {
        await WpfStaTestHelper.RunAsync(() =>
        {
            var (_, canvas, _, _) = CreateChartHost(800.0, 400.0, zoom: 1.0);
            var renderer = new ChartCanvasRenderer();
            var clicked = new List<string>();

            renderer.RenderSnapshot(
                canvas,
                BuildTimelineSnapshot(1.0),
                tooltipBuilder: DummyPointTooltip,
                isPanningAccessor: () => false,
                zoomFactorAccessor: () => 1.0,
                onPmntClick: pmnt => clicked.Add(pmnt));

            PlottedChartPoint target = renderer.PlottedPoints[0];
            var canvasPos = new Point(target.PlotX, target.PlotY);
            var parentPos = new Point(0.0, 0.0);

            Assert.True(renderer.HandlePointerLeftDown(canvas, parentPos));

            // Simulate user releasing mouse outside the canvas and moving back onto canvas near the press point at 1x zoom.
            // Mouse.PrimaryDevice.LeftButton is Released in STA test, so OnCanvasMouseMove sees LeftButton != Pressed
            // at parentPos (0,0), which would NOT trip the 4px drag threshold on its own.
            canvas.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount)
            {
                RoutedEvent = UIElement.MouseMoveEvent
            });

            Assert.False(renderer.HandlePointerLeftUp(canvas, canvasPos, parentPos));
            Assert.Empty(clicked);

            renderer.Detach();
        });
    }
}
