using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using OTPSoftware.App.Services;
using OTPSoftware.App.ViewModels;
using OTPSoftware.App.Views.Inspectors;
using OTPSoftware.Core.Models;
using Xunit;

namespace OTPSoftware.Tests;

public sealed class AoiCanvasRenderPerfP2Tests
{
    [Fact]
    public async Task SyncVisualViewport_NonAnimatedZoomOrPan_TriggersSingleRedrawInsteadOfFour()
    {
        await WpfStaTestHelper.RunAsync(() =>
        {
            // 1. Headless mode (PresentationSource.FromVisual(this) is null):
            //    ArrangeOverride + SizeChanged deduplicate to 1 render,
            //    and non-animated ZoomFactor / PanOffset updates each trigger exactly 1 render.
            var headlessCanvas = new AoiSpatialMapCanvas
            {
                Width = 800,
                Height = 450,
                DefectRows = CreateSampleDefectRows(5)
            };

            headlessCanvas.Measure(new Size(800, 450));
            headlessCanvas.Arrange(new Rect(0, 0, 800, 450));
            Assert.Equal(1, headlessCanvas.RenderCount);

            int afterArrange = headlessCanvas.RenderCount;
            headlessCanvas.ZoomFactor = 2.0;
            Assert.Equal(afterArrange + 1, headlessCanvas.RenderCount);

            int afterZoom = headlessCanvas.RenderCount;
            headlessCanvas.PanOffset = new Point(-60.0, -30.0);
            Assert.Equal(afterZoom + 1, headlessCanvas.RenderCount);

            // 2. Loaded / HwndSource mode (PresentationSource.FromVisual(this) is not null):
            //    Multiple DP updates in the same frame coalesce to a single DispatcherPriority.Render pass.
            using var host = CreateOffscreenHwndHost(800, 450);
            var loadedCanvas = new AoiSpatialMapCanvas
            {
                Width = 800,
                Height = 450,
                DefectRows = CreateSampleDefectRows(5)
            };
            host.RootVisual = loadedCanvas;

            PumpDispatcherUntil(DispatcherPriority.Loaded);
            int beforeBurst = loadedCanvas.RenderCount;
            Assert.Equal(1, beforeBurst);

            loadedCanvas.ShowScatterOverlay = true;
            loadedCanvas.ActiveSpatialRegion = new NormalizedRect(0.1, 0.1, 0.6, 0.6);
            loadedCanvas.ZoomFactor = 2.5;
            loadedCanvas.PanOffset = new Point(-45.0, -25.0);

            // Not rendered synchronously before DispatcherPriority.Render runs
            Assert.Equal(beforeBurst, loadedCanvas.RenderCount);

            PumpDispatcherUntil(DispatcherPriority.Render);
            Assert.Equal(beforeBurst + 1, loadedCanvas.RenderCount);

            // FlushPendingRenderForTest executes pending coalesced render once and prevents duplicate pass on pump
            loadedCanvas.ZoomFactor = 3.0;
            loadedCanvas.PanOffset = new Point(-80.0, -40.0);
            Assert.Equal(beforeBurst + 1, loadedCanvas.RenderCount);
            loadedCanvas.FlushPendingRenderForTest();
            Assert.Equal(beforeBurst + 2, loadedCanvas.RenderCount);
            PumpDispatcherUntil(DispatcherPriority.Render);
            Assert.Equal(beforeBurst + 2, loadedCanvas.RenderCount);

            loadedCanvas.Detach();
        });
    }

    [Fact]
    public async Task RepeatedPanFrames_ReuseCachedFormattedTextForZoneGridTicksAndRankBadges()
    {
        await WpfStaTestHelper.RunAsync(() =>
        {
            List<AoiDefectRowViewModel> rows = CreateSampleDefectRows(10);
            var canvas = new AoiSpatialMapCanvas
            {
                Width = 800,
                Height = 450,
                DefectRows = rows,
                SelectedDefectRow = rows[0]
            };

            // Warm frame at 1.0x (caches all axis ticks, zone grid, top-5 badges + selected badge)
            canvas.Measure(new Size(800, 450));
            canvas.Arrange(new Rect(0, 0, 800, 450));

            // Warm frame at 2.0x (caches zoomed zone watermark font size if different & ranks 6..10)
            canvas.ZoomFactor = 2.0;

            int allocAfterWarm = canvas.FormattedTextAllocationCount;
            Assert.True(allocAfterWarm > 0, "Expected initial warm render to allocate FormattedText entries.");

            int rendersBeforePan = canvas.RenderCount;
            for (int frame = 1; frame <= 10; frame++)
            {
                canvas.PanOffset = new Point(-frame * 25.0, -frame * 15.0);
            }

            Assert.Equal(rendersBeforePan + 10, canvas.RenderCount);
            Assert.Equal(allocAfterWarm, canvas.FormattedTextAllocationCount);

            // DPI change must cleanly invalidate cached FormattedText instances and re-allocate for new DPI
            VisualTreeHelper.SetRootDpi(canvas, new DpiScale(2.0, 2.0));
            canvas.PanOffset = new Point(-10.0, -10.0);

            int allocAfterDpiChange = canvas.FormattedTextAllocationCount;
            Assert.True(
                allocAfterDpiChange > allocAfterWarm,
                $"Expected DPI change to invalidate FormattedText caches and reallocate (before={allocAfterWarm}, after={allocAfterDpiChange}).");

            // Subsequent pans at the new DPI reuse the new-DPI cache with zero new allocations
            for (int frame = 1; frame <= 5; frame++)
            {
                canvas.PanOffset = new Point(-20.0 - (frame * 15.0), -20.0 - (frame * 10.0));
            }

            Assert.Equal(allocAfterDpiChange, canvas.FormattedTextAllocationCount);
        });
    }

    [Fact]
    public async Task RankBadgeCache_Enforces256EntryCeiling()
    {
        await WpfStaTestHelper.RunAsync(() =>
        {
            // 256 defects fit within the 256-entry _rankBadgeCache ceiling (0 misses on re-render)
            var canvas256 = new AoiSpatialMapCanvas
            {
                Width = 800,
                Height = 450,
                DefectRows = CreateSampleDefectRows(256),
                ZoomFactor = 2.0
            };
            canvas256.Measure(new Size(800, 450));
            canvas256.Arrange(new Rect(0, 0, 800, 450));
            int alloc256Warm = canvas256.FormattedTextAllocationCount;

            canvas256.PanOffset = new Point(-10.0, -10.0);
            Assert.Equal(alloc256Warm, canvas256.FormattedTextAllocationCount);

            // 260 defects exceed the 256-entry ceiling so re-rendering triggers eviction misses
            var canvas260 = new AoiSpatialMapCanvas
            {
                Width = 800,
                Height = 450,
                DefectRows = CreateSampleDefectRows(260),
                ZoomFactor = 2.0
            };
            canvas260.Measure(new Size(800, 450));
            canvas260.Arrange(new Rect(0, 0, 800, 450));
            int alloc260Warm = canvas260.FormattedTextAllocationCount;

            canvas260.PanOffset = new Point(-10.0, -10.0);
            Assert.True(
                canvas260.FormattedTextAllocationCount > alloc260Warm,
                "Expected >256 distinct rank badges to trigger bounded cache eviction rather than unbounded growth.");
        });
    }

    [Fact]
    public async Task DrawHeatmapMode_8000ScatterPoints_BatchesIntoAtMost8StreamGeometriesAndCullsOffscreenWhenZoomed()
    {
        await WpfStaTestHelper.RunAsync(() =>
        {
            AoiSpatialHeatmapResult heatmap = Create8000ScatterHeatmapResult();

            var canvas = new AoiSpatialMapCanvas
            {
                Width = 800,
                Height = 450,
                InspectionMode = AoiInspectionMode.ShiftHeatmap,
                HeatmapResult = heatmap,
                ShowScatterOverlay = true
            };

            canvas.Measure(new Size(800, 450));
            canvas.Arrange(new Rect(0, 0, 800, 450));

            Assert.InRange(canvas.LastScatterDrawCallCount, 1, 8);
            Assert.Equal(8_000, canvas.LastDrawnScatterPointCount);

            // Zoom to 4.0x and pan to center -> viewport covers ~1/16th of normalized panel space (~500 points)
            canvas.ZoomFactor = 4.0;

            Assert.InRange(canvas.LastScatterDrawCallCount, 1, 8);
            Assert.True(
                canvas.LastDrawnScatterPointCount > 0 && canvas.LastDrawnScatterPointCount < 2_000,
                $"Expected viewport culling at 4.0x zoom to draw < 2,000 points, actual={canvas.LastDrawnScatterPointCount}.");

            // Turning scatter overlay off resets scatter draw metrics cleanly
            canvas.ShowScatterOverlay = false;
            Assert.Equal(0, canvas.LastScatterDrawCallCount);
            Assert.Equal(0, canvas.LastDrawnScatterPointCount);
        });
    }

    [Fact]
    public async Task Detach_CancelsPendingScheduledRenderWithoutThrowing()
    {
        await WpfStaTestHelper.RunAsync(() =>
        {
            using var host = CreateOffscreenHwndHost(800, 450);
            var canvas = new AoiSpatialMapCanvas
            {
                Width = 800,
                Height = 450,
                DefectRows = CreateSampleDefectRows(5)
            };
            host.RootVisual = canvas;

            PumpDispatcherUntil(DispatcherPriority.Loaded);

            int renderCountBeforeDetach = canvas.RenderCount;
            Assert.Equal(1, renderCountBeforeDetach);

            // Schedule a coalesced render on the Dispatcher queue, then Detach() before pumping
            canvas.ShowScatterOverlay = true;
            canvas.ZoomFactor = 2.0;
            Assert.Equal(renderCountBeforeDetach, canvas.RenderCount);

            Exception? detachEx = Record.Exception(() => canvas.Detach());
            Assert.Null(detachEx);

            Exception? pumpAndMutateEx = Record.Exception(() =>
            {
                PumpDispatcherUntil(DispatcherPriority.Background);
                canvas.FlushPendingRenderForTest();
                canvas.PanOffset = new Point(-30.0, -20.0);
                canvas.HeatmapResult = AoiSpatialHeatmapResult.Empty;
            });

            Assert.Null(pumpAndMutateEx);
            Assert.Equal(renderCountBeforeDetach, canvas.RenderCount);
            Assert.Equal(0, canvas.CachedDefectRowCountForTest);
            Assert.Equal(0, canvas.ScatterBucketCountForTest);
            Assert.False(canvas.HasSubscribedDefectCollectionForTest);

            // Post-Detach() non-empty DP updates & SetLocalizationService must not re-subscribe or repopulate caches.
            var postDetachRows = new ObservableCollection<AoiDefectRowViewModel>(CreateSampleDefectRows(4));
            var postDetachLocalization = new LocalizationService("vi");
            var initialLocalization = canvas.LocalizationServiceForTest;

            canvas.DefectRows = postDetachRows;
            postDetachRows.Add(CreateSampleDefectRows(1)[0]);
            canvas.HeatmapResult = Create8000ScatterHeatmapResult();
            canvas.InspectionMode = AoiInspectionMode.ShiftHeatmap;
            canvas.SetLocalizationService(postDetachLocalization);
            postDetachLocalization.SetLanguage("en");
            PumpDispatcherUntil(DispatcherPriority.Background);

            Assert.Equal(0, canvas.CachedDefectRowCountForTest);
            Assert.Equal(0, canvas.ScatterBucketCountForTest);
            Assert.False(canvas.HasSubscribedDefectCollectionForTest);
            Assert.Same(initialLocalization, canvas.LocalizationServiceForTest);
            Assert.Equal(renderCountBeforeDetach, canvas.RenderCount);
        });
    }

    private static HwndSource CreateOffscreenHwndHost(int width, int height)
    {
        const int WsPopup = unchecked((int)0x80000000);
        var parameters = new HwndSourceParameters("AoiCanvasPerfTestHost")
        {
            Width = width,
            Height = height,
            WindowStyle = WsPopup
        };
        return new HwndSource(parameters);
    }

    private static void PumpDispatcherUntil(DispatcherPriority priority)
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(
            priority,
            new DispatcherOperationCallback(_ =>
            {
                frame.Continue = false;
                return null;
            }),
            null);
        Dispatcher.PushFrame(frame);
    }

    private static List<AoiDefectRowViewModel> CreateSampleDefectRows(int count)
    {
        string[] groups = ["BrightDot", "BlackDot", "Line", "Mura", "Block", "LightLeak", "DengYing", "Other"];
        var rows = new List<AoiDefectRowViewModel>(count);
        for (int i = 0; i < count; i++)
        {
            float nx = 0.05f + ((i % 20) * 0.045f);
            float ny = 0.05f + (((i / 20) % 20) * 0.045f);
            string group = groups[i % groups.Length];

            rows.Add(new AoiDefectRowViewModel(
                rank: i + 1,
                point: new AoiDefectPoint
                {
                    NormX = Math.Clamp(nx, 0.02f, 0.98f),
                    NormY = Math.Clamp(ny, 0.02f, 0.98f),
                    DefectCode = $"D{i + 1}",
                    PanelX = (ushort)(nx * 1920),
                    PanelY = (ushort)(ny * 1080)
                },
                metadata: new AoiDefectMetadata
                {
                    Code = $"D{i + 1}",
                    Name = group,
                    MesBelong = group
                }));
        }

        return rows;
    }

    private static AoiSpatialHeatmapResult Create8000ScatterHeatmapResult()
    {
        const int cols = 32;
        const int rows = 18;
        var cells = new List<AoiHeatmapCell>(cols * rows);
        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                cells.Add(new AoiHeatmapCell
                {
                    Col = c,
                    Row = r,
                    NormalizedBounds = new NormalizedRect(
                        c / (double)cols,
                        r / (double)rows,
                        (c + 1) / (double)cols,
                        (r + 1) / (double)rows),
                    PanelCount = (r + c) % 5,
                    DefectCount = ((r + c) % 5) * 2,
                    DominantMesBelong = "BrightDot",
                    TopDefectCode = "MDBRP",
                    IsHotspot = (r == 9 && c == 16)
                });
            }
        }

        string[] groups = ["BrightDot", "BlackDot", "Line", "Mura", "Block", "LightLeak", "DengYing", "Other"];
        var scatter = new List<AoiHeatmapScatterPoint>(8_000);
        int idx = 0;
        for (int y = 0; y < 80; y++)
        {
            float ny = 0.01f + (y / 80.0f) * 0.98f;
            for (int x = 0; x < 100; x++)
            {
                float nx = 0.01f + (x / 100.0f) * 0.98f;
                scatter.Add(new AoiHeatmapScatterPoint
                {
                    NormX = nx,
                    NormY = ny,
                    MesBelong = groups[idx % groups.Length],
                    DefectCode = "D1",
                    PanelName = $"P{idx}"
                });
                idx++;
            }
        }

        return new AoiSpatialHeatmapResult
        {
            Columns = cols,
            Rows = rows,
            Cells = cells,
            ScatterPoints = scatter,
            MaxCellPanelCount = 4
        };
    }
}
