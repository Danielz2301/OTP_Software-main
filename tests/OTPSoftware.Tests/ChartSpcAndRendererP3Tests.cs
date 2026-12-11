using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using OTPSoftware.App.Interfaces;
using OTPSoftware.App.Services;
using OTPSoftware.App.ViewModels;
using OTPSoftware.App.Views;
using OTPSoftware.App.Views.Charts;
using OTPSoftware.Core.Display;
using OTPSoftware.Core.Models;
using OTPSoftware.Core.Services;
using Xunit;

namespace OTPSoftware.Tests;

public sealed class ChartSpcAndRendererP3Tests : IDisposable
{
    private readonly List<string> _tempDirs = [];
    private readonly List<IDisposable> _disposables = [];

    public void Dispose()
    {
        for (int i = _disposables.Count - 1; i >= 0; i--)
        {
            try
            {
                _disposables[i].Dispose();
            }
            catch
            {
            }
        }

        foreach (string dir in _tempDirs)
        {
            try
            {
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, recursive: true);
                }
            }
            catch
            {
            }
        }
    }

    private string CreateTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "OTP_P3_T11_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    private T Track<T>(T disposable) where T : IDisposable
    {
        _disposables.Add(disposable);
        return disposable;
    }

    private static (Grid ParentGrid, Canvas ChartCanvas) CreateChartHost(double width = 900.0, double height = 500.0)
    {
        var canvas = new Canvas
        {
            Width = width,
            Height = height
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
        return (grid, canvas);
    }

    private static UnitRecord CreateUnit(
        int index,
        string source,
        string pmnt,
        string panelName,
        DateTime timestamp,
        IReadOnlyList<string>? errors = null) => new()
        {
            Index = index,
            Source = source,
            Pmnt = pmnt,
            PanelName = panelName,
            PassCount = errors is { Count: > 0 } ? 0 : 1,
            TotalRuns = 1,
            Errors = errors ?? [],
            Timestamp = timestamp
        };

    [Fact]
    public void ChartViewModel_SpcDropdown_IncludesSpecParameters_AndMatchesCanonicalNames_WithIsoNote()
    {
        string[] expectedParams =
        [
            "White_Lv", "White_x", "White_y", "CCT", "Contrast", "NTSC",
            "Flk", "Black_Lv", "Green_Lv", "Red_Lv", "Blue_Lv", "L0_Lv"
        ];
        Assert.Equal(expectedParams, ChartViewModel.DefaultSpcParameters);

        var vm = new ChartViewModel(new StatisticsService(), new LocalizationService("en"));
        Assert.Equal(expectedParams, vm.SpcParameters);

        vm.SelectedSpcParameter = "whitex";
        Assert.Equal("White_x", vm.SelectedSpcParameter);

        vm.SelectedSpcParameter = "White_x";
        Assert.Equal("White_x", vm.SelectedSpcParameter);

        vm.SelectedSpcParameter = "cct";
        Assert.Equal("CCT", vm.SelectedSpcParameter);

        vm.SelectedSpcParameter = "redx";
        Assert.Equal("redx", vm.SelectedSpcParameter);

        vm.SelectedSpcParameter = "Red_y";
        Assert.Equal("redy", vm.SelectedSpcParameter);

        Assert.Equal("0.6789", ChartViewModel.FormatSpcMetricValue("redx", 0.67891));
        Assert.Equal("0.3123", ChartViewModel.FormatSpcMetricValue("Blue_y", 0.31234));

        var notesByLang = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string lang in new[] { "en", "vi", "zh" })
        {
            var loc = new LocalizationService(lang);
            var locVm = new ChartViewModel(new StatisticsService(), loc)
            {
                SelectedSpcParameter = "CCT"
            };
            var snap = locVm.BuildSpcHistogramSnapshot([6000.0, 6500.0, 7000.0]);
            Assert.NotNull(snap.SpcLabels);
            Assert.Equal("Cp", snap.SpcLabels!.CardCpLabel);
            Assert.Equal("Cpk", snap.SpcLabels.CardCpkLabel);
            Assert.False(string.IsNullOrWhiteSpace(snap.SpcLabels.OverallSigmaNote));
            Assert.NotEqual("Chart_SpcOverallSigmaNote", snap.SpcLabels.OverallSigmaNote);
            Assert.Contains("ISO 22514-2", snap.SpcLabels.OverallSigmaNote, StringComparison.Ordinal);
            notesByLang[lang] = snap.SpcLabels.OverallSigmaNote;
        }

        Assert.Equal(3, notesByLang.Values.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void StatisticsService_Spc_SupportsContrastNtscMax_GuardsInvertedBounds_AndChromaticityF4()
    {
        var specs = new Dictionary<string, MesParameterSpec>(StringComparer.OrdinalIgnoreCase)
        {
            ["contrast"] = new MesParameterSpec(Min: 1050.0, Max: 2000.0, SpecDisplay: null),
            ["ntsc"] = new MesParameterSpec(Min: 42.0, Max: 85.0, SpecDisplay: null),
            ["cct"] = new MesParameterSpec(Min: 9000.0, Max: 5000.0, SpecDisplay: null),
            ["CustomInverted"] = new MesParameterSpec(Min: 500.0, Max: 100.0, SpecDisplay: null)
        };
        var sut = new StatisticsService(specs);

        // Contrast supports custom Max
        SpcHistogramData contrastHist = sut.GetSpcHistogramData([1200.0, 1500.0, 1800.0, 2100.0], parameterName: "Contrast");
        Assert.Equal(1050.0, contrastHist.Metrics.Lsl);
        Assert.Equal(2000.0, contrastHist.Metrics.Usl);
        Assert.NotNull(contrastHist.Metrics.Cp);
        Assert.True(double.IsFinite(contrastHist.Metrics.Cp!.Value) && contrastHist.Metrics.Cp.Value > 0.0);
        Assert.Equal(1, contrastHist.Metrics.OutOfSpecCount);

        // NTSC supports custom Max on both percent and ratio scales
        SpcHistogramData ntscPctHist = sut.GetSpcHistogramData([45.0, 65.0, 90.0], parameterName: "NTSC");
        Assert.Equal(42.0, ntscPctHist.Metrics.Lsl);
        Assert.Equal(85.0, ntscPctHist.Metrics.Usl);
        Assert.NotNull(ntscPctHist.Metrics.Cp);
        Assert.True(double.IsFinite(ntscPctHist.Metrics.Cp!.Value) && ntscPctHist.Metrics.Cp.Value > 0.0);
        Assert.Equal(1, ntscPctHist.Metrics.OutOfSpecCount);

        SpcHistogramData ntscRatioHist = sut.GetSpcHistogramData([0.45, 0.65, 0.90], parameterName: "NTSC");
        Assert.NotNull(ntscRatioHist.Metrics.Lsl);
        Assert.NotNull(ntscRatioHist.Metrics.Usl);
        Assert.Equal(0.42, ntscRatioHist.Metrics.Lsl!.Value, precision: 6);
        Assert.Equal(0.85, ntscRatioHist.Metrics.Usl!.Value, precision: 6);
        Assert.NotNull(ntscRatioHist.Metrics.Cp);
        Assert.True(double.IsFinite(ntscRatioHist.Metrics.Cp!.Value) && ntscRatioHist.Metrics.Cp.Value > 0.0);
        Assert.Equal(1, ntscRatioHist.Metrics.OutOfSpecCount);

        // Inverted custom spec falls back / guards so Lsl > Usl and Cp < 0 never occur
        SpcHistogramData invertedCct = sut.GetSpcHistogramData([6000.0, 6500.0, 7000.0], parameterName: "CCT");
        Assert.Equal(5500.0, invertedCct.Metrics.Lsl);
        Assert.Equal(8000.0, invertedCct.Metrics.Usl);
        Assert.True(invertedCct.Metrics.Lsl <= invertedCct.Metrics.Usl);
        Assert.NotNull(invertedCct.Metrics.Cp);
        Assert.True(invertedCct.Metrics.Cp!.Value > 0.0);

        // Inverted custom spec must still be rejected even when combined with a single-sided explicit caller bound
        SpcHistogramData invertedCctWithCallerLsl = sut.GetSpcHistogramData(
            [6000.0, 6500.0, 7000.0],
            parameterName: "CCT",
            lsl: 4000.0,
            usl: null);
        Assert.Equal(4000.0, invertedCctWithCallerLsl.Metrics.Lsl);
        Assert.NotEqual(5000.0, invertedCctWithCallerLsl.Metrics.Usl);
        Assert.Equal(8000.0, invertedCctWithCallerLsl.Metrics.Usl);

        SpcHistogramData invertedCctWithCallerUsl = sut.GetSpcHistogramData(
            [6000.0, 6500.0, 7000.0],
            parameterName: "CCT",
            lsl: null,
            usl: 10000.0);
        Assert.Equal(5500.0, invertedCctWithCallerUsl.Metrics.Lsl);
        Assert.Equal(10000.0, invertedCctWithCallerUsl.Metrics.Usl);

        SpcHistogramData invertedCustom = sut.GetSpcHistogramData([200.0, 300.0, 400.0], parameterName: "CustomInverted");
        Assert.False(invertedCustom.Metrics.Lsl.HasValue && invertedCustom.Metrics.Usl.HasValue &&
                     invertedCustom.Metrics.Lsl.Value > invertedCustom.Metrics.Usl.Value);
        Assert.Null(invertedCustom.Metrics.Cp);

        SpcMetrics directInverted = sut.ComputeSpcMetrics([6000.0, 6500.0, 7000.0], lsl: 9000.0, usl: 5000.0);
        Assert.False(directInverted.Lsl.HasValue && directInverted.Usl.HasValue &&
                     directInverted.Lsl.Value > directInverted.Usl.Value);
        Assert.Null(directInverted.Cp);

        // Partial override must still preserve upper-only CCT without resurrecting LSL 5500
        var partialCctSut = new StatisticsService(new Dictionary<string, MesParameterSpec>
        {
            ["cct"] = new MesParameterSpec(Min: null, Max: 7500.0, SpecDisplay: null)
        });
        SpcHistogramData partialCct = partialCctSut.GetSpcHistogramData([6000.0, 6500.0], parameterName: "CCT");
        Assert.Null(partialCct.Metrics.Lsl);
        Assert.Equal(7500.0, partialCct.Metrics.Usl);

        // IsChromaticityParameter covers all 8 channels (both underscore & canonical forms)
        string[] chromaChannels =
        [
            "White_x", "White_y", "white_x", "white_y", "whitex", "whitey",
            "Red_x", "Red_y", "red_x", "red_y", "redx", "redy",
            "Green_x", "Green_y", "green_x", "green_y", "greenx", "greeny",
            "Blue_x", "Blue_y", "blue_x", "blue_y", "bluex", "bluey"
        ];
        foreach (string ch in chromaChannels)
        {
            Assert.True(StatisticsService.IsChromaticityParameter(ch), $"Expected IsChromaticityParameter('{ch}') == true.");
        }

        string[] nonChromaChannels = ["White_Lv", "CCT", "Contrast", "NTSC", "Flk", "Black_Lv", "", null!];
        foreach (string ch in nonChromaChannels)
        {
            Assert.False(StatisticsService.IsChromaticityParameter(ch), $"Expected IsChromaticityParameter('{ch}') == false.");
        }

        // Verify redx histogram bin range labels use F4 formatting even when span >= 0.1
        SpcHistogramData redXHist = sut.GetSpcHistogramData([0.55, 0.67, 0.72], parameterName: "redx", binCount: 4);
        Assert.Matches(@"^\d+\.\d{4} ~ \d+\.\d{4}$", redXHist.Bins[0].RangeLabel);
    }

    [Fact]
    public async Task ChartCanvasRenderer_NiceYAxis_ReusedVisualHost_OtherPalette_AndMonotoneGaussian()
    {
        Assert.Equal(5, ChartCanvasRenderer.ComputeNiceFiveStepAxisMax(1, 5));
        Assert.Equal(5, ChartCanvasRenderer.ComputeNiceFiveStepAxisMax(4, 5));
        Assert.Equal(15, ChartCanvasRenderer.ComputeNiceFiveStepAxisMax(12, 10));
        Assert.Equal(10, ChartCanvasRenderer.ComputeNiceFiveStepAxisMax(10, 10));
        Assert.Equal(5, ChartCanvasRenderer.ComputeNiceFiveStepAxisMax(0, 5));

        foreach (var (raw, floor) in new[] { (1, 5), (4, 5), (12, 10), (23, 5), (47, 10) })
        {
            int axisMax = ChartCanvasRenderer.ComputeNiceFiveStepAxisMax(raw, floor);
            Assert.Equal(0, axisMax % 5);
            Assert.True(axisMax >= Math.Max(raw, floor));
            int step = axisMax / 5;
            int[] ticks = Enumerable.Range(0, 6).Select(i => i * step).ToArray();
            Assert.Equal(6, ticks.Distinct().Count());
        }

        Assert.Equal("#C084FC", ChartPalette.GetGroupAccentColor("Other"));

        await WpfStaTestHelper.RunAsync(() =>
        {
            var (_, canvas) = CreateChartHost(900.0, 500.0);
            var renderer = new ChartCanvasRenderer();

            var paretoSnap = new ChartRenderSnapshot
            {
                Mode = ChartDisplayMode.DefectPareto,
                ZoomFactor = 1.0,
                IsEmpty = false,
                ParetoData = new ParetoChartData
                {
                    Items =
                    [
                        new ParetoChartItem { Label = "PMNT-OTHER", Group = "Other", Count = 1, Percentage = 100.0, CumulativePercentage = 100.0 }
                    ],
                    TotalDefects = 1,
                    MaxCount = 1,
                    TopLabel = "PMNT-OTHER",
                    VitalFewCount = 1,
                    TotalDistinctPmnts = 1
                },
                ParetoLabels = new ChartParetoLabels("80%", "Count", "Cum %", "Fixture")
            };

            renderer.RenderSnapshot(canvas, paretoSnap);
            var host1 = Assert.IsType<ChartVisualHost>(Assert.Single(canvas.Children));
            Assert.Empty(LogicalTreeHelper.GetChildren(host1).Cast<object>());

            var hourlySnap = new ChartRenderSnapshot
            {
                Mode = ChartDisplayMode.HourlyTrend,
                ZoomFactor = 1.0,
                IsEmpty = false,
                HourlyData = new HourlyTrendData
                {
                    Buckets =
                    [
                        new HourlyThroughputBucket { HourStart = DateTime.Today, HourLabel = "08:30", TotalCount = 12, OkCount = 10, NgCount = 2, NgRatePercent = 16.67, FpyPercent = 83.33 }
                    ],
                    TotalUnits = 12,
                    TotalOk = 10,
                    TotalNg = 2,
                    MaxHourlyTotal = 12,
                    MaxNgRatePercent = 16.67,
                    ShiftLabel = "DAY SHIFT"
                },
                HourlyLabels = new ChartHourlyLabels("Throughput", "NG %", "Hour")
            };

            renderer.RenderSnapshot(canvas, hourlySnap);
            var host2 = Assert.IsType<ChartVisualHost>(Assert.Single(canvas.Children));
            Assert.Same(host1, host2);

            // ResolveSeriesBrush for "Other" returns distinct brush and does NOT increment idxB
            int idxA = 0, idxB = 0, idxOther = 0;
            Brush otherBrush = ChartCanvasRenderer.ResolveSeriesBrush("Other", ref idxA, ref idxB, ref idxOther);
            Brush brushA0 = ChartCanvasRenderer.GetPmntSeriesBrush("A", 0);
            Brush brushB0 = ChartCanvasRenderer.GetPmntSeriesBrush("B", 0);
            Assert.NotSame(brushA0, otherBrush);
            Assert.NotSame(brushB0, otherBrush);
            Assert.Equal("#FFC084FC", ((SolidColorBrush)otherBrush).Color.ToString(CultureInfo.InvariantCulture));
            Assert.Equal(0, idxA);
            Assert.Equal(0, idxB);
            Assert.Equal(1, idxOther);

            Brush firstB = ChartCanvasRenderer.ResolveSeriesBrush("B", ref idxA, ref idxB, ref idxOther);
            Assert.Same(brushB0, firstB);
            Assert.Equal(1, idxB);

            // BuildSmoothGaussianGeometry: Mean inserted at dx = 0.02 next to dx = 10.0 produces ZERO X overshoot
            var service = new StatisticsService();
            double mean = 6500.0;
            double sigma = 150.0;
            double scale = 5000.0;
            Point MakeScreenPt(double xVal, double screenX)
            {
                double pdf = StatisticsService.EvaluateGaussianPdf(xVal, mean, sigma);
                return new Point(screenX, 400.0 - (pdf * scale * 200.0));
            }

            Point[] gaussianScreenPts =
            [
                MakeScreenPt(6200.0, 90.0),
                MakeScreenPt(6400.0, 100.0),
                MakeScreenPt(6499.6, 110.0),
                MakeScreenPt(6500.0, 110.02),
                MakeScreenPt(6600.0, 120.02),
                MakeScreenPt(6800.0, 130.02)
            ];

            PathGeometry geom = ChartCanvasRenderer.BuildSmoothGaussianGeometry(gaussianScreenPts);
            PathFigure fig = Assert.Single(geom.Figures);
            Point prevEnd = fig.StartPoint;
            int bezierCount = 0;
            foreach (PathSegment seg in fig.Segments)
            {
                if (seg is BezierSegment bs)
                {
                    bezierCount++;
                    double minX = Math.Min(prevEnd.X, bs.Point3.X);
                    double maxX = Math.Max(prevEnd.X, bs.Point3.X);
                    Assert.InRange(bs.Point1.X, minX, maxX);
                    Assert.InRange(bs.Point2.X, minX, maxX);
                    prevEnd = bs.Point3;
                }
                else if (seg is LineSegment ls)
                {
                    prevEnd = ls.Point;
                }
            }
            Assert.Equal(gaussianScreenPts.Length - 1, bezierCount);

            // SPC card hover shows OverallSigmaNote via PlacementMode.Relative without breaking bin tooltips
            var chartVm = new ChartViewModel(service, new LocalizationService("en"))
            {
                SelectedSpcParameter = "CCT"
            };
            ChartRenderSnapshot spcSnap = chartVm.BuildSpcHistogramSnapshot(
                [5600.0, 5900.0, 6200.0, 6500.0, 6800.0, 7100.0, 7400.0, 7700.0]);
            renderer.RenderSnapshot(canvas, spcSnap, spcTooltipBuilder: chartVm.BuildSpcTooltipContent);
            Assert.NotNull(renderer.SpcCardBounds);

            Rect cardBounds = renderer.SpcCardBounds!.Value;
            var insideCard = new Point(cardBounds.X + (cardBounds.Width * 0.5), cardBounds.Y + (cardBounds.Height * 0.5));
            renderer.HandlePointerMove(canvas, insideCard, insideCard);
            Assert.NotNull(renderer.SharedToolTip);
            Assert.True(renderer.SharedToolTip!.IsOpen);
            Assert.Equal(PlacementMode.Relative, renderer.SharedToolTip.Placement);
            var tipPanel = Assert.IsType<StackPanel>(renderer.SharedToolTip.Content);
            var bodyBlock = Assert.IsType<TextBlock>(tipPanel.Children[1]);
            Assert.Equal(spcSnap.SpcLabels!.OverallSigmaNote, bodyBlock.Text);

            var outsideCardBin = renderer.PlottedHistogramBins.First(b =>
                !cardBounds.Contains(new Point(b.Bounds.X + (b.Bounds.Width * 0.5), b.Bounds.Y + (b.Bounds.Height * 0.7))));
            var binPt = new Point(outsideCardBin.Bounds.X + (outsideCardBin.Bounds.Width * 0.5), outsideCardBin.Bounds.Y + (outsideCardBin.Bounds.Height * 0.7));
            renderer.HandlePointerMove(canvas, binPt, binPt);
            Assert.True(renderer.SharedToolTip.IsOpen);
            Assert.Contains(outsideCardBin.Bin.RangeLabel, bodyBlock.Text);

            renderer.Detach();
            Assert.Empty(canvas.Children);

            // ErrorTrendChartWindow overrides OnDpiChanged
            MethodInfo? onDpiChanged = typeof(ErrorTrendChartWindow).GetMethod(
                "OnDpiChanged",
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(onDpiChanged);
            Assert.Equal(typeof(ErrorTrendChartWindow), onDpiChanged!.DeclaringType);
        });
    }

    [Fact]
    public async Task ParetoSummary_ReportsTotalDistinctPmntsWhenTruncated_AndClearFilterResetsChartFilters()
    {
        var service = new StatisticsService();
        DateTime baseTs = new(2026, 12, 1, 9, 0, 0);
        var ngUnits = Enumerable.Range(1, 15)
            .Select(i => CreateUnit(i, "M1", $"PMNT-{i:D2}A", $"P{i:D2}", baseTs.AddMinutes(i), ["XYLV"]))
            .ToArray();

        ParetoChartData pareto = service.GetParetoChartData(ngUnits, topN: 10);
        Assert.Equal(15, pareto.TotalDistinctPmnts);
        Assert.Equal(10, pareto.Items.Count);
        Assert.Equal(12, pareto.VitalFewCount);

        var chartVm = new ChartViewModel(service, new LocalizationService("en"));
        chartVm.BuildParetoSnapshot(pareto);
        Assert.Contains("10 / 15", chartVm.SummaryText, StringComparison.Ordinal);

        await WpfStaTestHelper.RunAsync(async () =>
        {
            string dir = CreateTempDir();
            var vm = Track(new MainViewModel(
                appRootDir: dir,
                dialogService: new StubDialogService(),
                localizationService: new LocalizationService("en"),
                enableHistoryPersistence: false));
            vm.PersistUserStateOnClose = false;
            vm.UiDispatcherOverride = WpfStaTestHelper.Dispatcher;
            vm.DisplayState.AllUnits.AddRange(ngUnits);

            vm.SetErrorTrendChartOpen(true);
            vm.Chart.GroupFilter = PmntGroupFilter.A;
            vm.Chart.DefectFilter = DefectFilterType.Xylv;

            int refreshCount = 0;
            vm.ChartRefreshRequested += (_, _) => refreshCount++;

            vm.ClearFilter();
            await vm.ActiveFilterTask;

            Assert.Equal(PmntGroupFilter.All, vm.Chart.GroupFilter);
            Assert.Equal(DefectFilterType.All, vm.Chart.DefectFilter);
            Assert.Equal(1, refreshCount);

            // When both main grid filter and chart filters are active, ClearFilter refreshes chart only once.
            vm.SearchPmnt = "PMNT-01A";
            await vm.ActiveFilterTask;
            vm.Chart.GroupFilter = PmntGroupFilter.B;
            vm.Chart.DefectFilter = DefectFilterType.Flicker;
            refreshCount = 0;

            vm.ClearFilter();
            await vm.ActiveFilterTask;

            Assert.Equal(string.Empty, vm.SearchPmnt);
            Assert.Equal(PmntGroupFilter.All, vm.Chart.GroupFilter);
            Assert.Equal(DefectFilterType.All, vm.Chart.DefectFilter);
            Assert.Equal(1, refreshCount);
        });
    }

    [Fact]
    public async Task SpcMesCacheCoordinator_ClosingChartWindow_ReleasesCachedRecords()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            string dir = CreateTempDir();
            string otpPath = Path.Combine(dir, "OTP_1.log");
            string unloadPath = Path.Combine(dir, "UnLoad_1.log");
            string mesPath = Path.Combine(dir, "MES_1.log");

            DateTime ts = DateTime.Today.AddHours(9);
            string stamp = ts.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            File.WriteAllText(
                otpPath,
                $"[{stamp}.000] [GovionLogger.cpp:100] START***\r\n" +
                $"[{stamp}.100] [GovionLogger.cpp:101] PANELNAME:P_CACHE_1\r\n" +
                $"[{stamp}.200] [GovionLogger.cpp:102] END***\r\n",
                Encoding.UTF8);

            File.WriteAllText(
                mesPath,
                $"[{stamp}] send[LUATHREAD] <MESSAGE><HEADER></HEADER><BODY><PANELNAME>P_CACHE_1</PANELNAME><OTPDEFECTCODE>[White_Lv]</OTPDEFECTCODE><OTPDEFECTVALUE>[White_Lv=335]</OTPDEFECTVALUE><TESTRESULT>OK</TESTRESULT></BODY></MESSAGE>\n",
                Encoding.UTF8);

            Directory.CreateDirectory(Path.Combine(dir, "config"));
            var settingsPayload = new
            {
                machines = new[]
                {
                    new
                    {
                        name = "EQP1",
                        enabled = true,
                        logPath = otpPath,
                        unloadLogPath = unloadPath,
                        mesLogPath = mesPath,
                        images = Array.Empty<object>()
                    }
                }
            };
            File.WriteAllText(
                Path.Combine(dir, "config", "settings.json"),
                JsonSerializer.Serialize(settingsPayload),
                Encoding.UTF8);

            var vm = Track(new MainViewModel(
                appRootDir: dir,
                dialogService: new StubDialogService(),
                localizationService: new LocalizationService("en"),
                enableHistoryPersistence: false));
            vm.PersistUserStateOnClose = false;
            vm.UiDispatcherOverride = WpfStaTestHelper.Dispatcher;

            await vm.LoadLogsAsync();
            await vm.ActiveFilterTask;

            vm.Chart.DisplayMode = ChartDisplayMode.SpcHistogram;
            vm.SetErrorTrendChartOpen(true);
            await vm.WaitForActiveSpcMesLoadAsync().WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(vm.HasCachedSpcMesRecords);
            ChartRenderSnapshot loadedSnap = vm.Chart.BuildRenderSnapshot(vm.DisplayState.ScopeUnits);
            Assert.False(loadedSnap.IsEmpty);
            Assert.Equal(1, loadedSnap.SpcData!.Metrics.TotalCount);

            vm.SetErrorTrendChartOpen(false);
            Assert.False(vm.HasCachedSpcMesRecords);
            Assert.True(vm.IsSpcMesCacheStale());

            // Reopening reloads seamlessly
            vm.SetErrorTrendChartOpen(true);
            await vm.WaitForActiveSpcMesLoadAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(vm.HasCachedSpcMesRecords);
            vm.SetErrorTrendChartOpen(false);
            Assert.False(vm.HasCachedSpcMesRecords);
        });
    }

    [Fact]
    public async Task ChartCanvasRenderer_HourlyTrend15DaysAndToday_NeverOverlapsBarsOrXAxisLabels()
    {
        await WpfStaTestHelper.RunAsync(() =>
        {
            var (_, canvas) = CreateChartHost(900.0, 500.0);
            var renderer = new ChartCanvasRenderer();
            DateTime start = new(2026, 11, 20, 0, 0, 0);

            var buckets15Days = Enumerable.Range(0, 360)
                .Select(i => new HourlyThroughputBucket
                {
                    HourStart = start.AddHours(i),
                    HourLabel = start.AddHours(i).ToString("MM-dd HH:mm", CultureInfo.InvariantCulture),
                    TotalCount = 100,
                    OkCount = 95,
                    NgCount = 5,
                    NgRatePercent = 5.0,
                    FpyPercent = 95.0
                })
                .ToArray();

            var snap15 = new ChartRenderSnapshot
            {
                Mode = ChartDisplayMode.HourlyTrend,
                ZoomFactor = 1.0,
                IsEmpty = false,
                HourlyData = new HourlyTrendData
                {
                    Buckets = buckets15Days,
                    TotalUnits = 36_000,
                    TotalOk = 34_200,
                    TotalNg = 1_800,
                    MaxHourlyTotal = 100,
                    MaxNgRatePercent = 5.0,
                    ShiftLabel = "ALL"
                },
                HourlyLabels = new ChartHourlyLabels("Throughput", "NG %", "Hour")
            };

            renderer.RenderSnapshot(canvas, snap15, attachInteractiveHandlers: false);
            var host = Assert.IsType<ChartVisualHost>(Assert.Single(canvas.Children));
            var dv = (DrawingVisual)VisualTreeHelper.GetChild(host, 0);
            var okBars = new List<Rect>();
            var xLabels = new List<Rect>();
            CollectHourlyBarsAndLabels(VisualTreeHelper.GetDrawing(dv), plotBottomY: 500.0 - 54.0, okBars, xLabels);

            Assert.Equal(360, okBars.Count);
            double slotW = (900.0 - 60.0 - 60.0) / 360.0;
            for (int i = 0; i < okBars.Count; i++)
            {
                Assert.True(okBars[i].Width < slotW, $"Bar width {okBars[i].Width:F2} must be < slotW {slotW:F2}.");
                if (i > 0)
                {
                    Assert.True(okBars[i - 1].Right <= okBars[i].Left + 0.05, $"Adjacent 15-day bars {i - 1} and {i} overlap.");
                }
            }

            AssertXAxisLabelsDoNotOverlap(xLabels);
            var plotAreaGlyphs = new List<Rect>();
            CollectPlotAreaGlyphs(VisualTreeHelper.GetDrawing(dv), padTop: 38.0, plotBottomY: 500.0 - 54.0, plotLeft: 60.0, plotRight: 900.0 - 60.0, plotAreaGlyphs);
            Assert.Empty(plotAreaGlyphs);

            // Also verify 25-bucket Today preset skips overlapping X-axis labels cleanly
            var bucketsToday = buckets15Days.Take(25).ToArray();
            renderer.RenderSnapshot(
                canvas,
                snap15 with { HourlyData = snap15.HourlyData! with { Buckets = bucketsToday } },
                attachInteractiveHandlers: false);
            var xLabelsToday = new List<Rect>();
            CollectHourlyBarsAndLabels(VisualTreeHelper.GetDrawing(dv), plotBottomY: 500.0 - 54.0, [], xLabelsToday);
            AssertXAxisLabelsDoNotOverlap(xLabelsToday);
        });
    }

    private static void AssertXAxisLabelsDoNotOverlap(List<Rect> xLabels)
    {
        // Sort bottom-row tick labels (exclude centered axis title below X ticks) by X.
        var tickRow = xLabels
            .Where(r => r.Y < 500.0 - 30.0)
            .OrderBy(r => r.Left)
            .ToList();
        Assert.NotEmpty(tickRow);
        for (int i = 1; i < tickRow.Count; i++)
        {
            Assert.True(
                tickRow[i - 1].Right <= tickRow[i].Left + 0.5,
                $"X-axis tick labels {i - 1} ({tickRow[i - 1]}) and {i} ({tickRow[i]}) overlap.");
        }
    }

    private static void CollectHourlyBarsAndLabels(
        Drawing? drawing,
        double plotBottomY,
        List<Rect> okBars,
        List<Rect> xLabels)
    {
        if (drawing is DrawingGroup dg)
        {
            // Keep multi-run FormattedText output (one DrawingGroup of GlyphRunDrawings per DrawText call) as one label box.
            if (dg.Children.Count > 0 &&
                dg.Children.All(static c => c is GlyphRunDrawing) &&
                dg.Bounds.Y >= plotBottomY)
            {
                xLabels.Add(dg.Bounds);
                return;
            }

            foreach (Drawing child in dg.Children)
            {
                CollectHourlyBarsAndLabels(child, plotBottomY, okBars, xLabels);
            }
        }
        else if (drawing is GeometryDrawing gd &&
                 gd.Brush is SolidColorBrush sb &&
                 sb.Color == Color.FromRgb(0x10, 0xB9, 0x81) &&
                 gd.Geometry is not null)
        {
            okBars.Add(gd.Geometry.Bounds);
        }
        else if (drawing is GlyphRunDrawing grd &&
                 grd.Bounds.Y >= plotBottomY)
        {
            xLabels.Add(grd.Bounds);
        }
    }

    private static void CollectPlotAreaGlyphs(
        Drawing? drawing,
        double padTop,
        double plotBottomY,
        double plotLeft,
        double plotRight,
        List<Rect> result)
    {
        if (drawing is DrawingGroup dg)
        {
            foreach (Drawing child in dg.Children)
            {
                CollectPlotAreaGlyphs(child, padTop, plotBottomY, plotLeft, plotRight, result);
            }
        }
        else if (drawing is GlyphRunDrawing grd &&
                 grd.Bounds.Top >= padTop - 20.0 &&
                 grd.Bounds.Bottom <= plotBottomY &&
                 grd.Bounds.Left >= plotLeft &&
                 grd.Bounds.Right <= plotRight)
        {
            result.Add(grd.Bounds);
        }
    }

    private sealed class StubDialogService : IDialogService
    {
        public string? ShowOpenFileDialog(string title, string filter, string? initialDirectory = null) => null;
        public string? ShowSaveFileDialog(string title, string filter, string defaultExt, string initialFileName, string? initialDirectory = null) => null;
        public void ShowMessage(string message, string title, DialogMessageSeverity severity = DialogMessageSeverity.Information) { }
        public void ShowMesDetailDialog(
            DisplayRowViewModel item,
            IReadOnlyList<MesPanelDetailRecord> details,
            string mesLogPath,
            BackgroundMonitorService? backgroundMonitor = null,
            IReadOnlyList<CameraImageConfig>? cameraConfigs = null) { }
    }
}
