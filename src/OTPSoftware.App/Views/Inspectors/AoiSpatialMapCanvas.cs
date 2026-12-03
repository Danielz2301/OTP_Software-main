namespace OTPSoftware.App.Views.Inspectors;

using System.Collections.Specialized;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using OTPSoftware.App.Interfaces;
using OTPSoftware.App.Services;
using OTPSoftware.App.ViewModels;
using OTPSoftware.Core.Models;

/// <summary>
/// Converts raw Shift Heatmap filter keys (<c>"All"</c> or <c>MESbelong</c> group names)
/// into localized display strings while keeping <c>ComboBox.SelectedItem</c> bound to raw keys.
/// </summary>
public sealed class AoiFilterDisplayConverter : IValueConverter
{
    public bool IsGroup { get; set; }

    public ILocalizationService? Localization { get; set; }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var loc = Localization ?? LocalizationService.Default;
        string raw = value as string ?? string.Empty;
        if (string.IsNullOrWhiteSpace(raw) || AoiHeatmapFilterSpec.IsUnfiltered(raw))
        {
            return loc.Get("MesDetail_FilterAll");
        }

        return IsGroup
            ? AoiSpatialPalette.LocalizeGroup(raw, loc)
            : raw;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

/// <summary>
/// Hardware-accelerated GPU <see cref="DrawingVisual"/> viewport rendering both the per-panel
/// 16:9 <see cref="AoiInspectionMode.PanelMap"/> and the 32x18 <see cref="AoiInspectionMode.ShiftHeatmap"/>
/// with mouse-wheel anchored zoom (100%–800%), drag-pan, marquee region selection, and >= 10x10 DIP hit-testing.
/// </summary>
public sealed class AoiSpatialMapCanvas : FrameworkElement
{
    private enum PointerDragMode
    {
        None = 0,
        PendingClick = 1,
        PendingPanOrClick = 2,
        Pan = 3,
        PendingMarqueeOrClick = 4,
        Marquee = 5
    }

    private sealed record GroupBrushSet(
        SolidColorBrush SolidBrush,
        SolidColorBrush FillBrush,
        SolidColorBrush ScatterBrush,
        Pen StrokePen,
        Pen DashedPen,
        Pen BoxPen);

    private readonly record struct ZoneWatermarkCacheKey(int Zone, double FontSize, double Dpi);
    private readonly record struct AxisTickCacheKey(int Value, double Dpi);
    private readonly record struct RankBadgeCacheKey(int Rank, bool IsSelected, double Dpi);
    private readonly record struct ScatterGroupBucket(SolidColorBrush ScatterBrush, AoiHeatmapScatterPoint[] Points);

    private sealed class BoundedFormattedTextCache<TKey>(int maxCapacity) where TKey : notnull
    {
        private readonly Dictionary<TKey, LinkedListNode<(TKey Key, FormattedText Value)>> _map = new(Math.Min(maxCapacity, 32));
        private readonly LinkedList<(TKey Key, FormattedText Value)> _lru = new();

        public bool TryGetValue(TKey key, out FormattedText value)
        {
            if (_map.TryGetValue(key, out var node))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
                value = node.Value.Value;
                return true;
            }

            value = null!;
            return false;
        }

        public void Set(TKey key, FormattedText value)
        {
            if (_map.TryGetValue(key, out var existing))
            {
                existing.Value = (key, value);
                _lru.Remove(existing);
                _lru.AddFirst(existing);
                return;
            }

            if (_map.Count >= maxCapacity && _lru.Last is { } oldest)
            {
                _map.Remove(oldest.Value.Key);
                _lru.RemoveLast();
            }

            var node = new LinkedListNode<(TKey, FormattedText)>((key, value));
            _lru.AddFirst(node);
            _map[key] = node;
        }

        public void Clear()
        {
            _map.Clear();
            _lru.Clear();
        }
    }

    public const int PanelZoneColumns = 3;
    public const int PanelZoneRows = 3;
    public const double MinZoom = 1.0;
    public const double MaxZoom = 8.0;
    private const double ZoomStepMultiplier = 1.25;
    private const double MinDragThresholdDip = 4.0;
    private const double DefaultFocusZoom = 2.5;
    private const double PadLeftDip = 38.0;
    private const double PadTopDip = 14.0;
    private const double PadRightDip = 16.0;
    private const double PadBottomDip = 24.0;
    private const int MaxFormattedTextCacheEntries = 256;
    private const double ScatterMarkerRadiusDip = 2.5;
    private const int ScatterGroupCount = 8;
    private const int OtherGroupIndex = 7;
    private const double ToolTipCursorOffsetX = 14.0;
    private const double ToolTipCursorOffsetY = 16.0;

    private static readonly int[] PanelXTicks = [0, 640, 1280, 1920];
    private static readonly int[] PanelYTicks = [0, 360, 720, 1080];
    private static readonly int[] HeatmapXTicks = [0, 480, 960, 1440, 1920];
    private static readonly int[] HeatmapYTicks = [0, 270, 540, 810, 1080];

    private static readonly Typeface UiRegularTypeface = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    private static readonly Typeface UiSemiBoldTypeface = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    private static readonly Typeface UiBoldTypeface = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
    private static readonly Typeface MonoBoldTypeface = new(new FontFamily("Consolas, Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);

    private static readonly DashStyle DashedPattern = CreateFrozenDashStyle([4.0, 3.0]);
    private static readonly DashStyle FineDashPattern = CreateFrozenDashStyle([3.0, 2.5]);

    private static readonly SolidColorBrush CanvasBgBrush = CreateFrozenBrush("#0B1220");
    private static readonly SolidColorBrush PanelBgBrush = CreateFrozenBrush("#111827");
    private static readonly SolidColorBrush PanelBorderBrush = CreateFrozenBrush("#334155");
    private static readonly SolidColorBrush GridLineBrush = CreateFrozenBrush("#1E293B");
    private static readonly SolidColorBrush PanelZoneGridBrush = CreateFrozenBrush("#263449");
    private static readonly SolidColorBrush PanelZoneWatermarkBrush = CreateFrozenBrush("#3394A3B8");
    private static readonly SolidColorBrush HeatmapCellGridBrush = CreateFrozenBrush("#162133");
    private static readonly SolidColorBrush AxisTextBrush = CreateFrozenBrush("#94A3B8");
    private static readonly SolidColorBrush AxisTickBrush = CreateFrozenBrush("#475569");
    private static readonly SolidColorBrush CyanBrush = CreateFrozenBrush("#22D3EE");
    private static readonly SolidColorBrush CyanHaloBrush = CreateFrozenBrush("#3822D3EE");
    private static readonly SolidColorBrush DarkHaloBrush = CreateFrozenBrush("#0B1220");
    private static readonly SolidColorBrush BadgeBgBrush = CreateFrozenBrush("#EB090D16");
    private static readonly SolidColorBrush BadgeBorderBrush = CreateFrozenBrush("#64748B");
    private static readonly SolidColorBrush BadgeTextBrush = CreateFrozenBrush("#F8FAFC");
    private static readonly SolidColorBrush TooltipBgBrush = CreateFrozenBrush("#F0111827");
    private static readonly SolidColorBrush RegionFillBrush = CreateFrozenBrush("#22F59E0B");
    private static readonly SolidColorBrush RegionBorderBrush = CreateFrozenBrush("#F59E0B");
    private static readonly SolidColorBrush MarqueeFillBrush = CreateFrozenBrush("#2E22D3EE");
    private static readonly SolidColorBrush HotspotBorderBrush = CreateFrozenBrush("#FBBF24");

    private static readonly Pen PanelBorderPen = CreateFrozenPen(PanelBorderBrush, 1.2);
    private static readonly Pen GridLinePen = CreateFrozenPen(GridLineBrush, 1.0);
    private static readonly Pen PanelZoneGridPen = CreateFrozenPen(PanelZoneGridBrush, 1.1);
    private static readonly Pen HeatmapCellGridPen = CreateFrozenPen(HeatmapCellGridBrush, 0.7);
    private static readonly Pen AxisTickPen = CreateFrozenPen(AxisTickBrush, 1.0);
    private static readonly Pen DarkHaloPen = CreateFrozenPen(DarkHaloBrush, 2.8);
    private static readonly Pen CyanPen = CreateFrozenPen(CyanBrush, 2.0);
    private static readonly Pen CyanPinPen = CreateFrozenPen(CyanBrush, 1.6);
    private static readonly Pen CyanGlowPen = CreateFrozenPen(CyanHaloBrush, 5.5);
    private static readonly Pen CyanCrosshairPen = CreateFrozenPen(CyanBrush, 1.0, DashedPattern);
    private static readonly Pen BadgeBorderPen = CreateFrozenPen(BadgeBorderBrush, 1.0);
    private static readonly Pen RegionBorderPen = CreateFrozenPen(RegionBorderBrush, 1.6, DashedPattern);
    private static readonly Pen MarqueeBorderPen = CreateFrozenPen(CyanBrush, 1.6, DashedPattern);
    private static readonly Pen HotspotBorderPen = CreateFrozenPen(HotspotBorderBrush, 1.5);

    private static readonly string[] CanonicalGroupOrder =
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

    private static readonly Dictionary<string, GroupBrushSet> GroupStyles = BuildGroupStyleLookup();
    private static readonly GroupBrushSet FallbackGroupStyle = GroupStyles["Other"];
    private static readonly Dictionary<string, int> GroupIndexLookup = BuildGroupIndexLookup();
    private static readonly SolidColorBrush[] GroupScatterBrushes = BuildGroupScatterBrushes();
    private static readonly double[] ScatterOctagonDx = BuildOctagonOffsets(isX: true);
    private static readonly double[] ScatterOctagonDy = BuildOctagonOffsets(isX: false);
    private static readonly SolidColorBrush[] ThermalRampBrushes = BuildThermalRampLut(64);

    public static readonly DependencyProperty InspectionModeProperty =
        DependencyProperty.Register(
            nameof(InspectionMode),
            typeof(AoiInspectionMode),
            typeof(AoiSpatialMapCanvas),
            new FrameworkPropertyMetadata(AoiInspectionMode.PanelMap, OnVisualPropertyChanged));

    public static readonly DependencyProperty DefectRowsProperty =
        DependencyProperty.Register(
            nameof(DefectRows),
            typeof(IEnumerable<AoiDefectRowViewModel>),
            typeof(AoiSpatialMapCanvas),
            new FrameworkPropertyMetadata(null, OnDefectRowsPropertyChanged));

    public static readonly DependencyProperty SelectedDefectRowProperty =
        DependencyProperty.Register(
            nameof(SelectedDefectRow),
            typeof(AoiDefectRowViewModel),
            typeof(AoiSpatialMapCanvas),
            new FrameworkPropertyMetadata(
                null,
                FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
                OnVisualPropertyChanged));

    public static readonly DependencyProperty HeatmapResultProperty =
        DependencyProperty.Register(
            nameof(HeatmapResult),
            typeof(AoiSpatialHeatmapResult),
            typeof(AoiSpatialMapCanvas),
            new FrameworkPropertyMetadata(null, OnHeatmapResultPropertyChanged));

    public static readonly DependencyProperty ShowScatterOverlayProperty =
        DependencyProperty.Register(
            nameof(ShowScatterOverlay),
            typeof(bool),
            typeof(AoiSpatialMapCanvas),
            new FrameworkPropertyMetadata(false, OnVisualPropertyChanged));

    public static readonly DependencyProperty ActiveSpatialRegionProperty =
        DependencyProperty.Register(
            nameof(ActiveSpatialRegion),
            typeof(NormalizedRect?),
            typeof(AoiSpatialMapCanvas),
            new FrameworkPropertyMetadata(null, OnVisualPropertyChanged));

    public static readonly DependencyProperty ZoomFactorProperty =
        DependencyProperty.Register(
            nameof(ZoomFactor),
            typeof(double),
            typeof(AoiSpatialMapCanvas),
            new FrameworkPropertyMetadata(
                MinZoom,
                FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
                OnZoomFactorPropertyChanged,
                CoerceZoomFactor));

    public static readonly DependencyProperty PanXProperty =
        DependencyProperty.Register(
            nameof(PanX),
            typeof(double),
            typeof(AoiSpatialMapCanvas),
            new FrameworkPropertyMetadata(0.0, OnPanPropertyChanged));

    public static readonly DependencyProperty PanYProperty =
        DependencyProperty.Register(
            nameof(PanY),
            typeof(double),
            typeof(AoiSpatialMapCanvas),
            new FrameworkPropertyMetadata(0.0, OnPanPropertyChanged));

    private static readonly DependencyProperty VisualZoomProperty =
        DependencyProperty.Register(
            nameof(VisualZoom),
            typeof(double),
            typeof(AoiSpatialMapCanvas),
            new FrameworkPropertyMetadata(MinZoom, OnVisualPropertyChanged));

    private static readonly DependencyProperty VisualPanXProperty =
        DependencyProperty.Register(
            nameof(VisualPanX),
            typeof(double),
            typeof(AoiSpatialMapCanvas),
            new FrameworkPropertyMetadata(0.0, OnVisualPropertyChanged));

    private static readonly DependencyProperty VisualPanYProperty =
        DependencyProperty.Register(
            nameof(VisualPanY),
            typeof(double),
            typeof(AoiSpatialMapCanvas),
            new FrameworkPropertyMetadata(0.0, OnVisualPropertyChanged));

    public static readonly DependencyProperty DefectClickCommandProperty =
        DependencyProperty.Register(
            nameof(DefectClickCommand),
            typeof(ICommand),
            typeof(AoiSpatialMapCanvas),
            new PropertyMetadata(null));

    public static readonly DependencyProperty HeatmapCellClickCommandProperty =
        DependencyProperty.Register(
            nameof(HeatmapCellClickCommand),
            typeof(ICommand),
            typeof(AoiSpatialMapCanvas),
            new PropertyMetadata(null));

    public static readonly DependencyProperty RegionSelectCommandProperty =
        DependencyProperty.Register(
            nameof(RegionSelectCommand),
            typeof(ICommand),
            typeof(AoiSpatialMapCanvas),
            new PropertyMetadata(null));

    private readonly DrawingVisual _visual = new();
    private readonly List<AoiDefectRowViewModel> _defectRowsCache = [];
    private readonly BoundedFormattedTextCache<ZoneWatermarkCacheKey> _zoneWatermarkCache = new(MaxFormattedTextCacheEntries);
    private readonly BoundedFormattedTextCache<AxisTickCacheKey> _axisTickCache = new(MaxFormattedTextCacheEntries);
    private readonly BoundedFormattedTextCache<RankBadgeCacheKey> _rankBadgeCache = new(MaxFormattedTextCacheEntries);
    private readonly List<ScatterGroupBucket> _scatterBuckets = new(ScatterGroupCount);
    private double _cachedFormattedTextDpi = 1.0;

    private INotifyCollectionChanged? _subscribedCollection;
    private Rect _cachedClipRect;
    private RectangleGeometry? _cachedClipGeom;

    private PointerDragMode _pointerMode;
    private Point _pointerDownDip;
    private Point _pointerDownPan;
    private Point _marqueeCurrentDip;
    private Point? _pendingZoomAnchor;
    private bool _suppressZoomChangedSync;
    private int _suppressViewportRenderCount;
    private bool _isRenderScheduled;
    private bool _isDetached;
    private DispatcherOperation? _pendingRenderOperation;
    private Size? _pendingRenderExplicitSize;
    private Size? _lastArrangeRenderedSize;

    private ToolTip? _sharedToolTip;
    private TextBlock? _ttHeader;
    private TextBlock? _ttBody;
    private AoiDefectRowViewModel? _lastHoverDefect;
    private (int Col, int Row)? _lastHoverCell;
    private ILocalizationService _localization = LocalizationService.Default;

    public AoiSpatialMapCanvas()
    {
        AddVisualChild(_visual);
        AddLogicalChild(_visual);
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        ClipToBounds = true;

        SizeChanged += (_, e) =>
        {
            if (_isDetached)
                return;

            bool panAdjusted = ClampAndSyncPanAfterResize();
            if (panAdjusted)
            {
                _lastArrangeRenderedSize = null;
                return;
            }

            if (_lastArrangeRenderedSize is { } arranged &&
                Math.Abs(arranged.Width - e.NewSize.Width) < 0.01 &&
                Math.Abs(arranged.Height - e.NewSize.Height) < 0.01)
            {
                _lastArrangeRenderedSize = null;
                return;
            }

            _lastArrangeRenderedSize = null;
            RequestVisualRender();
        };
        MouseWheel += OnCanvasMouseWheel;
        MouseLeftButtonDown += OnCanvasMouseLeftButtonDown;
        MouseMove += OnCanvasMouseMove;
        MouseLeftButtonUp += OnCanvasMouseLeftButtonUp;
        LostMouseCapture += OnCanvasLostMouseCapture;
        MouseLeave += OnCanvasMouseLeave;
        Unloaded += OnCanvasUnloaded;

        LanguageChangedEventManager.AddHandler(_localization, OnLanguageChanged);
    }

    public void SetLocalizationService(ILocalizationService? localizationService)
    {
        var next = localizationService ?? LocalizationService.Default;
        if (ReferenceEquals(_localization, next))
            return;

        LanguageChangedEventManager.RemoveHandler(_localization, OnLanguageChanged);
        if (_isDetached)
            return;

        _localization = next;
        LanguageChangedEventManager.AddHandler(_localization, OnLanguageChanged);
        InvalidateTooltip();
        RequestVisualRender();
    }

    public event EventHandler<AoiDefectRowViewModel?>? DefectClicked;

    public event EventHandler<AoiHeatmapCell?>? HeatmapCellClicked;

    public event EventHandler<NormalizedRect>? RegionSelected;

    internal bool IsHandlingCanvasClick { get; private set; }

    internal int RenderCount { get; private set; }

    internal int FormattedTextAllocationCount { get; private set; }

    internal int LastScatterDrawCallCount { get; private set; }

    internal int LastDrawnScatterPointCount { get; private set; }

    internal int CachedDefectRowCountForTest => _defectRowsCache.Count;

    internal int ScatterBucketCountForTest => _scatterBuckets.Count;

    internal bool HasSubscribedDefectCollectionForTest => _subscribedCollection is not null;

    internal ILocalizationService LocalizationServiceForTest => _localization;

    internal ToolTip? SharedToolTip => _sharedToolTip;

    internal bool IsDetachedForTest => _isDetached;

    internal double VisualZoomForTest => VisualZoom;

    internal void ProcessMouseMoveAtForTest(Point dip) => HandlePointerMove(dip);

    internal void ProcessMouseLeftButtonDownAtForTest(Point dip, bool ctrlHeld = false, int clickCount = 1) =>
        _ = HandlePointerLeftButtonDown(dip, ctrlHeld, clickCount);

    internal void ProcessMouseLeftButtonUpAtForTest(Point dip) =>
        _ = HandlePointerLeftButtonUp(dip);

    internal bool ProcessMouseWheelAtForTest(Point dip, int delta) =>
        HandleMouseWheel(dip, delta);

    internal void FlushPendingRenderForTest()
    {
        if (_isDetached)
        {
            _isRenderScheduled = false;
            _pendingRenderExplicitSize = null;
            _pendingRenderOperation?.Abort();
            _pendingRenderOperation = null;
            return;
        }

        if (!_isRenderScheduled)
            return;

        _pendingRenderOperation?.Abort();
        _pendingRenderOperation = null;
        _isRenderScheduled = false;
        Size? explicitSize = _pendingRenderExplicitSize;
        _pendingRenderExplicitSize = null;
        RenderVisualNow(explicitSize);
    }

    public AoiInspectionMode InspectionMode
    {
        get => (AoiInspectionMode)GetValue(InspectionModeProperty);
        set => SetValue(InspectionModeProperty, value);
    }

    public IEnumerable<AoiDefectRowViewModel>? DefectRows
    {
        get => (IEnumerable<AoiDefectRowViewModel>?)GetValue(DefectRowsProperty);
        set => SetValue(DefectRowsProperty, value);
    }

    public AoiDefectRowViewModel? SelectedDefectRow
    {
        get => (AoiDefectRowViewModel?)GetValue(SelectedDefectRowProperty);
        set => SetValue(SelectedDefectRowProperty, value);
    }

    public AoiSpatialHeatmapResult? HeatmapResult
    {
        get => (AoiSpatialHeatmapResult?)GetValue(HeatmapResultProperty);
        set => SetValue(HeatmapResultProperty, value);
    }

    public bool ShowScatterOverlay
    {
        get => (bool)GetValue(ShowScatterOverlayProperty);
        set => SetValue(ShowScatterOverlayProperty, value);
    }

    public NormalizedRect? ActiveSpatialRegion
    {
        get => (NormalizedRect?)GetValue(ActiveSpatialRegionProperty);
        set => SetValue(ActiveSpatialRegionProperty, value);
    }

    public double ZoomFactor
    {
        get => (double)GetValue(ZoomFactorProperty);
        set => SetValue(ZoomFactorProperty, value);
    }

    public double PanX
    {
        get => (double)GetValue(PanXProperty);
        set => SetValue(PanXProperty, value);
    }

    public double PanY
    {
        get => (double)GetValue(PanYProperty);
        set => SetValue(PanYProperty, value);
    }

    public Point PanOffset
    {
        get => new(PanX, PanY);
        set
        {
            if (!double.IsFinite(value.X) || !double.IsFinite(value.Y))
                return;

            if (Math.Abs(PanX - value.X) < 0.001 && Math.Abs(PanY - value.Y) < 0.001)
                return;

            _suppressZoomChangedSync = true;
            try
            {
                PanX = value.X;
                PanY = value.Y;
            }
            finally
            {
                _suppressZoomChangedSync = false;
            }

            SyncVisualViewport(ZoomFactor, value.X, value.Y, animate: false);
        }
    }

    private double VisualZoom
    {
        get => (double)GetValue(VisualZoomProperty);
        set => SetValue(VisualZoomProperty, value);
    }

    private double VisualPanX
    {
        get => (double)GetValue(VisualPanXProperty);
        set => SetValue(VisualPanXProperty, value);
    }

    private double VisualPanY
    {
        get => (double)GetValue(VisualPanYProperty);
        set => SetValue(VisualPanYProperty, value);
    }

    public ICommand? DefectClickCommand
    {
        get => (ICommand?)GetValue(DefectClickCommandProperty);
        set => SetValue(DefectClickCommandProperty, value);
    }

    public ICommand? HeatmapCellClickCommand
    {
        get => (ICommand?)GetValue(HeatmapCellClickCommandProperty);
        set => SetValue(HeatmapCellClickCommandProperty, value);
    }

    public ICommand? RegionSelectCommand
    {
        get => (ICommand?)GetValue(RegionSelectCommandProperty);
        set => SetValue(RegionSelectCommandProperty, value);
    }

    protected override int VisualChildrenCount => 1;

    protected override Visual GetVisualChild(int index) =>
        index == 0 ? _visual : throw new ArgumentOutOfRangeException(nameof(index));

    protected override Size MeasureOverride(Size availableSize) =>
        new(
            double.IsInfinity(availableSize.Width) ? 0.0 : availableSize.Width,
            double.IsInfinity(availableSize.Height) ? 0.0 : availableSize.Height);

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (!_isDetached)
        {
            _suppressViewportRenderCount++;
            try
            {
                ClampAndSyncPanAfterResize(finalSize);
            }
            finally
            {
                _suppressViewportRenderCount--;
            }

            RequestVisualRender(finalSize, forceImmediate: true);
            _lastArrangeRenderedSize = finalSize;
        }

        return finalSize;
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        ClearFormattedTextCaches();
        double nextDpi = newDpi.PixelsPerDip;
        _cachedFormattedTextDpi = double.IsFinite(nextDpi) && nextDpi > 0 ? nextDpi : 1.0;
        if (!_isDetached)
        {
            RequestVisualRender();
        }
    }

    /// <summary>
    /// Computes the 16:9 (<c>1920:1080</c>) letterboxed panel viewport rectangle inside control padding.
    /// </summary>
    public static Rect ComputePanelViewportRect(Size controlSize)
    {
        if (controlSize.IsEmpty ||
            double.IsNaN(controlSize.Width) ||
            double.IsNaN(controlSize.Height) ||
            controlSize.Width <= 4.0 ||
            controlSize.Height <= 4.0)
        {
            return Rect.Empty;
        }

        double padL = Math.Min(PadLeftDip, controlSize.Width * 0.14);
        double padR = Math.Min(PadRightDip, controlSize.Width * 0.08);
        double padT = Math.Min(PadTopDip, controlSize.Height * 0.08);
        double padB = Math.Min(PadBottomDip, controlSize.Height * 0.12);

        double availW = Math.Max(1.0, controlSize.Width - padL - padR);
        double availH = Math.Max(1.0, controlSize.Height - padT - padB);

        const double targetAspect = 16.0 / 9.0;
        double width;
        double height;

        if (availW / availH > targetAspect)
        {
            height = availH;
            width = height * targetAspect;
        }
        else
        {
            width = availW;
            height = width / targetAspect;
        }

        double left = padL + ((availW - width) * 0.5);
        double top = padT + ((availH - height) * 0.5);
        return new Rect(left, top, width, height);
    }

    /// <summary>
    /// Maps normalized panel coordinates <c>(0..1, 0..1)</c> into unzoomed panel DIP coordinates.
    /// </summary>
    public static Point NormalizedToDip(float nx, float ny, Rect panelRect)
    {
        if (panelRect.IsEmpty || panelRect.Width <= 0 || panelRect.Height <= 0)
            return new Point(0, 0);

        double cx = float.IsFinite(nx) ? Math.Clamp((double)nx, 0.0, 1.0) : 0.0;
        double cy = float.IsFinite(ny) ? Math.Clamp((double)ny, 0.0, 1.0) : 0.0;

        return new Point(
            panelRect.Left + (cx * panelRect.Width),
            panelRect.Top + (cy * panelRect.Height));
    }

    /// <summary>
    /// Maps unzoomed panel DIP coordinates into clamped normalized <c>(0..1, 0..1)</c> panel space.
    /// </summary>
    public static Point DipToNormalized(Point dip, Rect panelRect)
    {
        if (panelRect.IsEmpty || panelRect.Width <= 0 || panelRect.Height <= 0)
            return new Point(0, 0);

        double nx = Math.Clamp((dip.X - panelRect.Left) / panelRect.Width, 0.0, 1.0);
        double ny = Math.Clamp((dip.Y - panelRect.Top) / panelRect.Height, 0.0, 1.0);
        return new Point(nx, ny);
    }

    /// <summary>
    /// Transforms an unzoomed panel DIP coordinate to zoomed/panned screen DIP coordinates.
    /// </summary>
    public static Point TransformPanelToScreen(Point panelDip, Rect panelRect, double zoom, Point pan)
    {
        double z = ClampZoom(zoom);
        return new Point(
            panelRect.Left + ((panelDip.X - panelRect.Left) * z) + pan.X,
            panelRect.Top + ((panelDip.Y - panelRect.Top) * z) + pan.Y);
    }

    /// <summary>
    /// Transforms a zoomed/panned screen DIP coordinate back into unzoomed panel DIP coordinates.
    /// </summary>
    public static Point InverseScreenToPanel(Point screenDip, Rect panelRect, double zoom, Point pan)
    {
        double z = ClampZoom(zoom);
        return new Point(
            panelRect.Left + ((screenDip.X - panelRect.Left - pan.X) / z),
            panelRect.Top + ((screenDip.Y - panelRect.Top - pan.Y) / z));
    }

    /// <summary>
    /// Hit-tests <paramref name="rows"/> at <paramref name="dip"/> enforcing a minimum <paramref name="minHitRadiusDip"/>
    /// target radius (&gt;= 10x10 DIP target area), prioritizing exact box / closest center / lowest rank.
    /// </summary>
    public static AoiDefectRowViewModel? FindHitDefect(
        Point dip,
        Rect panelRect,
        IReadOnlyList<AoiDefectRowViewModel> rows,
        double zoom,
        double minHitRadiusDip = 10.0) =>
        FindHitDefect(dip, panelRect, rows, zoom, new Point(0, 0), minHitRadiusDip);

    public static AoiDefectRowViewModel? FindHitDefect(
        Point dip,
        Rect panelRect,
        IReadOnlyList<AoiDefectRowViewModel> rows,
        double zoom,
        Point pan,
        double minHitRadiusDip = 10.0)
    {
        if (rows is null || rows.Count == 0 || panelRect.IsEmpty || panelRect.Width <= 0 || panelRect.Height <= 0)
            return null;

        if (!panelRect.Contains(dip) || !double.IsFinite(pan.X) || !double.IsFinite(pan.Y))
            return null;

        double effectiveRadius = double.IsFinite(minHitRadiusDip) ? Math.Max(5.0, minHitRadiusDip) : 10.0;
        double maxDistSq = effectiveRadius * effectiveRadius;
        double coreRadius = Math.Max(effectiveRadius, 8.5);
        double coreRadiusSq = coreRadius * coreRadius;
        double z = ClampZoom(zoom);

        HitCandidate? bestCandidate = null;

        for (int i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row is null)
                continue;

            var pt = row.Point;
            Point centerScreen = TransformPanelToScreen(NormalizedToDip(pt.NormX, pt.NormY, panelRect), panelRect, z, pan);
            double dx = dip.X - centerScreen.X;
            double dy = dip.Y - centerScreen.Y;
            double centerDistSq = (dx * dx) + (dy * dy);

            double boxDistSq = centerDistSq;
            double effDistSq = centerDistSq;
            double boxArea = 0.0;
            bool hasBox = pt.NormWidth > 0f && pt.NormHeight > 0f && !pt.IsFromMesFallback;
            bool markerVisible = panelRect.Contains(centerScreen);

            if (hasBox)
            {
                Point tl = TransformPanelToScreen(NormalizedToDip(pt.NormLeft, pt.NormTop, panelRect), panelRect, z, pan);
                Point br = TransformPanelToScreen(
                    NormalizedToDip(pt.NormLeft + pt.NormWidth, pt.NormTop + pt.NormHeight, panelRect),
                    panelRect,
                    z,
                    pan);
                double rawW = Math.Abs(br.X - tl.X);
                double rawH = Math.Abs(br.Y - tl.Y);
                double left = rawW < 6.0 ? centerScreen.X - 3.0 : Math.Min(tl.X, br.X);
                double top = rawH < 6.0 ? centerScreen.Y - 3.0 : Math.Min(tl.Y, br.Y);
                double width = Math.Max(6.0, rawW);
                double height = Math.Max(6.0, rawH);
                boxArea = width * height;
                markerVisible = markerVisible || panelRect.IntersectsWith(new Rect(left, top, width, height));

                double bdx = Math.Max(Math.Max(left - dip.X, 0.0), dip.X - (left + width));
                double bdy = Math.Max(Math.Max(top - dip.Y, 0.0), dip.Y - (top + height));
                boxDistSq = (bdx * bdx) + (bdy * bdy);
                effDistSq = Math.Min(centerDistSq, boxDistSq);
            }

            if (!markerVisible ||
                !double.IsFinite(centerDistSq) ||
                !double.IsFinite(boxDistSq) ||
                !double.IsFinite(effDistSq) ||
                !double.IsFinite(boxArea) ||
                effDistSq > maxDistSq)
            {
                continue;
            }

            int hitTier = centerDistSq <= coreRadiusSq
                ? 0
                : (hasBox && boxDistSq <= 0.0 ? 1 : 2);

            var candidate = new HitCandidate(row, hitTier, boxArea, boxDistSq, centerDistSq, row.Rank, i);
            if (bestCandidate is null || candidate.IsBetterThan(bestCandidate.Value))
            {
                bestCandidate = candidate;
            }
        }

        return bestCandidate?.Row;
    }

    private readonly record struct HitCandidate(
        AoiDefectRowViewModel Row,
        int HitTier,
        double BoxArea,
        double BoxDistSq,
        double CenterDistSq,
        int Rank,
        int RowIndex)
    {
        public bool IsBetterThan(in HitCandidate other)
        {
            int tierCmp = HitTier.CompareTo(other.HitTier);
            if (tierCmp != 0)
                return tierCmp < 0;

            if (HitTier == 0)
            {
                int centerCmp = CenterDistSq.CompareTo(other.CenterDistSq);
                if (centerCmp != 0)
                    return centerCmp < 0;

                int rankCmp = Rank.CompareTo(other.Rank);
                if (rankCmp != 0)
                    return rankCmp < 0;

                return RowIndex < other.RowIndex;
            }

            int areaCmp = BoxArea.CompareTo(other.BoxArea);
            if (areaCmp != 0)
                return areaCmp < 0;

            int boxDistCmp = BoxDistSq.CompareTo(other.BoxDistSq);
            if (boxDistCmp != 0)
                return boxDistCmp < 0;

            int tierCenterCmp = CenterDistSq.CompareTo(other.CenterDistSq);
            if (tierCenterCmp != 0)
                return tierCenterCmp < 0;

            int tierRankCmp = Rank.CompareTo(other.Rank);
            if (tierRankCmp != 0)
                return tierRankCmp < 0;

            return RowIndex < other.RowIndex;
        }
    }

    /// <summary>
    /// Resolves the <c>32x18</c> <see cref="AoiHeatmapCell"/> under <paramref name="dip"/> inside <paramref name="panelRect"/>.
    /// Returns the matching cell when populated or <c>null</c> when out of bounds.
    /// </summary>
    public static AoiHeatmapCell? FindHitHeatmapCell(
        Point dip,
        Rect panelRect,
        AoiSpatialHeatmapResult? result,
        out int col,
        out int row) =>
        FindHitHeatmapCell(dip, panelRect, result, MinZoom, new Point(0, 0), out col, out row);

    public static AoiHeatmapCell? FindHitHeatmapCell(
        Point dip,
        Rect panelRect,
        AoiSpatialHeatmapResult? result,
        double zoom,
        Point pan,
        out int col,
        out int row)
    {
        col = -1;
        row = -1;

        if (result is null ||
            result.Columns <= 0 ||
            result.Rows <= 0 ||
            result.Cells.Count == 0 ||
            panelRect.IsEmpty ||
            panelRect.Width <= 0 ||
            panelRect.Height <= 0)
        {
            return null;
        }

        if (!panelRect.Contains(dip))
        {
            return null;
        }

        Point unzoomed = InverseScreenToPanel(dip, panelRect, zoom, pan);
        if (unzoomed.X < panelRect.Left ||
            unzoomed.X > panelRect.Right ||
            unzoomed.Y < panelRect.Top ||
            unzoomed.Y > panelRect.Bottom)
        {
            return null;
        }

        Point norm = DipToNormalized(unzoomed, panelRect);
        col = Math.Clamp((int)Math.Floor(norm.X * result.Columns), 0, result.Columns - 1);
        row = Math.Clamp((int)Math.Floor(norm.Y * result.Rows), 0, result.Rows - 1);

        int idx = (row * result.Columns) + col;
        if ((uint)idx >= (uint)result.Cells.Count)
            return null;

        return result.Cells[idx];
    }

    /// <summary>
    /// Normalizes a marquee drag rectangle into <c>[0, 1]</c> panel coordinates,
    /// filtering degenerate tiny drags (&lt; 4 DIP).
    /// </summary>
    public static bool NormalizeMarqueeRect(
        Point startDip,
        Point endDip,
        Rect panelRect,
        out NormalizedRect region) =>
        NormalizeMarqueeRect(startDip, endDip, panelRect, MinZoom, new Point(0, 0), out region);

    public static bool NormalizeMarqueeRect(
        Point startDip,
        Point endDip,
        Rect panelRect,
        double zoom,
        Point pan,
        out NormalizedRect region)
    {
        region = default;
        if (panelRect.IsEmpty || panelRect.Width <= 0 || panelRect.Height <= 0)
            return false;

        if (!double.IsFinite(startDip.X) || !double.IsFinite(startDip.Y) ||
            !double.IsFinite(endDip.X) || !double.IsFinite(endDip.Y) ||
            !double.IsFinite(zoom) ||
            !double.IsFinite(pan.X) || !double.IsFinite(pan.Y))
        {
            return false;
        }

        Point clampedStart = new(
            Math.Clamp(startDip.X, panelRect.Left, panelRect.Right),
            Math.Clamp(startDip.Y, panelRect.Top, panelRect.Bottom));
        Point clampedEnd = new(
            Math.Clamp(endDip.X, panelRect.Left, panelRect.Right),
            Math.Clamp(endDip.Y, panelRect.Top, panelRect.Bottom));

        if (Math.Abs(clampedEnd.X - clampedStart.X) < MinDragThresholdDip ||
            Math.Abs(clampedEnd.Y - clampedStart.Y) < MinDragThresholdDip)
        {
            return false;
        }

        Point unzoomedStart = InverseScreenToPanel(clampedStart, panelRect, zoom, pan);
        Point unzoomedEnd = InverseScreenToPanel(clampedEnd, panelRect, zoom, pan);

        Point n1 = DipToNormalized(unzoomedStart, panelRect);
        Point n2 = DipToNormalized(unzoomedEnd, panelRect);

        region = new NormalizedRect(n1.X, n1.Y, n2.X, n2.Y);
        return region.Width >= 0.0005 && region.Height >= 0.0005;
    }

    /// <summary>
    /// Maps normalized panel coordinates (<c>0..1</c>) onto a 3x3 grid numbered
    /// <c>1..9</c> from right-to-left and bottom-to-top (bottom row: 1, 2, 3; top row: 7, 8, 9).
    /// </summary>
    public static int GetPanelZoneNumber(float normX, float normY)
    {
        float nx = float.IsFinite(normX) ? Math.Clamp(normX, 0f, 1f) : 0f;
        float ny = float.IsFinite(normY) ? Math.Clamp(normY, 0f, 1f) : 0f;
        int col = Math.Clamp((int)Math.Floor((double)nx * PanelZoneColumns), 0, PanelZoneColumns - 1);
        int row = Math.Clamp((int)Math.Floor((double)ny * PanelZoneRows), 0, PanelZoneRows - 1);
        int rowFromBottom = (PanelZoneRows - 1) - row;
        int colFromRight = (PanelZoneColumns - 1) - col;
        return (rowFromBottom * PanelZoneColumns) + colFromRight + 1;
    }

    /// <summary>
    /// Dispatches a Shift Heatmap cell click for <paramref name="dip"/> only when the target cell has <c>PanelCount &gt; 0</c>.
    /// Empty cells are treated as a safe no-op.
    /// </summary>
    public bool TryDispatchHeatmapCellClick(Point dip, Rect panelRect)
    {
        var cell = FindHitHeatmapCell(dip, panelRect, HeatmapResult, VisualZoom, new Point(VisualPanX, VisualPanY), out _, out _);
        if (cell is null || cell.PanelCount <= 0)
            return false;

        if (HeatmapCellClickCommand is { } cmd && cmd.CanExecute(cell))
        {
            cmd.Execute(cell);
        }

        HeatmapCellClicked?.Invoke(this, cell);
        return true;
    }

    /// <summary>
    /// Smoothly focuses and zooms the viewport onto <paramref name="row"/> (or applies immediately when headless).
    /// </summary>
    public void FocusOnDefect(AoiDefectRowViewModel? row, bool animate = true)
    {
        if (row is null)
            return;

        Rect panelRect = ResolveEffectivePanelRect();
        double targetZoom = Math.Clamp(Math.Max(ZoomFactor, DefaultFocusZoom), MinZoom, MaxZoom);
        var (targetPanX, targetPanY) = ComputeCenteredPan(row.Point.NormX, row.Point.NormY, targetZoom, panelRect);

        ApplyViewportTarget(targetZoom, targetPanX, targetPanY, animate);
    }

    /// <summary>
    /// Resets zoom and pan back to 100% fit view.
    /// </summary>
    public void ResetViewport(bool animate = true)
    {
        ApplyViewportTarget(MinZoom, 0.0, 0.0, animate);
    }

    public void InvalidateTooltip()
    {
        _lastHoverDefect = null;
        _lastHoverCell = null;
        HideSharedToolTip();
    }

    private void OnCanvasUnloaded(object sender, RoutedEventArgs e)
    {
        _pointerMode = PointerDragMode.None;
        if (IsMouseCaptured)
        {
            ReleaseMouseCapture();
        }

        _isRenderScheduled = false;
        _pendingRenderExplicitSize = null;
        _lastArrangeRenderedSize = null;
        _pendingRenderOperation?.Abort();
        _pendingRenderOperation = null;

        double targetZoom = ClampZoom(ZoomFactor);
        var (targetPanX, targetPanY) = GetClampedPan(PanX, PanY, targetZoom, ResolveEffectivePanelRect());
        _suppressViewportRenderCount++;
        try
        {
            BeginAnimation(VisualZoomProperty, null);
            BeginAnimation(VisualPanXProperty, null);
            BeginAnimation(VisualPanYProperty, null);
            VisualZoom = targetZoom;
            VisualPanX = targetPanX;
            VisualPanY = targetPanY;
        }
        finally
        {
            _suppressViewportRenderCount--;
        }

        InvalidateTooltip();
    }

    public void Detach()
    {
        _isDetached = true;
        _pointerMode = PointerDragMode.None;
        if (IsMouseCaptured)
        {
            ReleaseMouseCapture();
        }

        Unloaded -= OnCanvasUnloaded;
        MouseWheel -= OnCanvasMouseWheel;
        MouseLeftButtonDown -= OnCanvasMouseLeftButtonDown;
        MouseMove -= OnCanvasMouseMove;
        MouseLeftButtonUp -= OnCanvasMouseLeftButtonUp;
        LostMouseCapture -= OnCanvasLostMouseCapture;
        MouseLeave -= OnCanvasMouseLeave;

        _isRenderScheduled = false;
        _pendingRenderExplicitSize = null;
        _lastArrangeRenderedSize = null;
        _pendingRenderOperation?.Abort();
        _pendingRenderOperation = null;

        BeginAnimation(VisualZoomProperty, null);
        BeginAnimation(VisualPanXProperty, null);
        BeginAnimation(VisualPanYProperty, null);
        LanguageChangedEventManager.RemoveHandler(_localization, OnLanguageChanged);
        if (_subscribedCollection is not null)
        {
            _subscribedCollection.CollectionChanged -= OnDefectCollectionChanged;
            _subscribedCollection = null;
        }

        ClearFormattedTextCaches();
        _defectRowsCache.Clear();
        _scatterBuckets.Clear();
        _cachedClipGeom = null;
        InvalidateTooltip();
    }

    private Rect ResolveEffectivePanelRect() => ResolvePanelRectForSize(RenderSize);

    private Rect ResolvePanelRectForSize(Size size)
    {
        if (size.Width <= 4.0 || size.Height <= 4.0)
        {
            size = new Size(
                ActualWidth > 4.0 ? ActualWidth : (double.IsNaN(Width) ? 640.0 : Width),
                ActualHeight > 4.0 ? ActualHeight : (double.IsNaN(Height) ? 360.0 : Height));
        }

        return ComputePanelViewportRect(size);
    }

    private void ApplyViewportTarget(double targetZoom, double targetPanX, double targetPanY, bool animate)
    {
        InvalidateTooltip();
        double clampedZoom = ClampZoom(targetZoom);
        Rect panelRect = ResolveEffectivePanelRect();
        var (clampedX, clampedY) = GetClampedPan(targetPanX, targetPanY, clampedZoom, panelRect);

        _suppressZoomChangedSync = true;
        try
        {
            ZoomFactor = clampedZoom;
            PanX = clampedX;
            PanY = clampedY;
        }
        finally
        {
            _suppressZoomChangedSync = false;
        }

        SyncVisualViewport(clampedZoom, clampedX, clampedY, animate);
    }

    private void SyncVisualViewport(double targetZoom, double targetPanX, double targetPanY, bool animate)
    {
        if (_isDetached)
            return;

        bool shouldAnimate = animate && IsLoaded && PresentationSource.FromVisual(this) is not null;
        if (!shouldAnimate)
        {
            _suppressViewportRenderCount++;
            try
            {
                BeginAnimation(VisualZoomProperty, null);
                BeginAnimation(VisualPanXProperty, null);
                BeginAnimation(VisualPanYProperty, null);
                VisualZoom = targetZoom;
                VisualPanX = targetPanX;
                VisualPanY = targetPanY;
            }
            finally
            {
                _suppressViewportRenderCount--;
            }

            UpdateCursorForState();
            RequestVisualRender();
            return;
        }

        var duration = new Duration(TimeSpan.FromMilliseconds(150));
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        var animZoom = CreateFrozenDoubleAnimation(VisualZoom, targetZoom, duration, ease);
        var animPanX = CreateFrozenDoubleAnimation(VisualPanX, targetPanX, duration, ease);
        var animPanY = CreateFrozenDoubleAnimation(VisualPanY, targetPanY, duration, ease);

        BeginAnimation(VisualZoomProperty, animZoom);
        BeginAnimation(VisualPanXProperty, animPanX);
        BeginAnimation(VisualPanYProperty, animPanY);
        UpdateCursorForState();
    }

    private static DoubleAnimation CreateFrozenDoubleAnimation(
        double from,
        double to,
        Duration duration,
        IEasingFunction ease)
    {
        var anim = new DoubleAnimation(from, to, duration) { EasingFunction = ease };
        anim.Freeze();
        return anim;
    }

    private static double SafeClamp(double value, double min, double max) =>
        !double.IsFinite(value) || max <= min ? min : Math.Clamp(value, min, max);

    private static double ClampZoom(double zoom) =>
        !double.IsFinite(zoom) ? MinZoom : Math.Clamp(zoom, MinZoom, MaxZoom);

    private static object CoerceZoomFactor(DependencyObject d, object baseValue) =>
        baseValue is double val ? ClampZoom(val) : MinZoom;

    private static (double X, double Y) GetClampedPan(double panX, double panY, double zoom, Rect panelRect)
    {
        if (zoom <= 1.001 || panelRect.IsEmpty || panelRect.Width <= 0 || panelRect.Height <= 0)
            return (0.0, 0.0);

        double minX = -(panelRect.Width * (zoom - 1.0));
        double minY = -(panelRect.Height * (zoom - 1.0));
        return (
            double.IsFinite(panX) ? Math.Clamp(panX, minX, 0.0) : 0.0,
            double.IsFinite(panY) ? Math.Clamp(panY, minY, 0.0) : 0.0);
    }

    private static (double X, double Y) ComputeCenteredPan(float normX, float normY, double zoom, Rect panelRect)
    {
        if (zoom <= 1.001 || panelRect.IsEmpty || panelRect.Width <= 0 || panelRect.Height <= 0)
            return (0.0, 0.0);

        double cx = float.IsFinite(normX) ? Math.Clamp((double)normX, 0.0, 1.0) : 0.5;
        double cy = float.IsFinite(normY) ? Math.Clamp((double)normY, 0.0, 1.0) : 0.5;
        double rawX = panelRect.Width * (0.5 - (cx * zoom));
        double rawY = panelRect.Height * (0.5 - (cy * zoom));
        return GetClampedPan(rawX, rawY, zoom, panelRect);
    }

    private bool ClampAndSyncPanAfterResize(Size? overrideSize = null)
    {
        Rect panelRect = overrideSize.HasValue ? ResolvePanelRectForSize(overrideSize.Value) : ResolveEffectivePanelRect();
        var (clampedX, clampedY) = GetClampedPan(PanX, PanY, ZoomFactor, panelRect);
        if (Math.Abs(PanX - clampedX) > 0.01 || Math.Abs(PanY - clampedY) > 0.01)
        {
            _suppressZoomChangedSync = true;
            try
            {
                PanX = clampedX;
                PanY = clampedY;
            }
            finally
            {
                _suppressZoomChangedSync = false;
            }
            SyncVisualViewport(ZoomFactor, clampedX, clampedY, animate: false);
            return true;
        }

        return false;
    }

    private static void OnDefectRowsPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not AoiSpatialMapCanvas canvas)
            return;

        if (canvas._subscribedCollection is not null)
        {
            canvas._subscribedCollection.CollectionChanged -= canvas.OnDefectCollectionChanged;
            canvas._subscribedCollection = null;
        }

        if (canvas._isDetached)
            return;

        if (e.NewValue is INotifyCollectionChanged notify)
        {
            notify.CollectionChanged += canvas.OnDefectCollectionChanged;
            canvas._subscribedCollection = notify;
        }

        canvas.RebuildDefectCache();
        canvas.InvalidateTooltip();
        canvas.RequestVisualRender();
    }

    private void OnDefectCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_isDetached)
            return;

        RebuildDefectCache();
        InvalidateTooltip();
        RequestVisualRender();
    }

    private void RebuildDefectCache()
    {
        _defectRowsCache.Clear();
        if (DefectRows is null)
            return;

        foreach (var row in DefectRows)
        {
            if (row is not null)
            {
                _defectRowsCache.Add(row);
            }
        }
    }

    private static void OnZoomFactorPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not AoiSpatialMapCanvas canvas || canvas._suppressZoomChangedSync)
            return;

        double oldZoom = ClampZoom(e.OldValue is double oz ? oz : MinZoom);
        double newZoom = ClampZoom(e.NewValue is double nz ? nz : MinZoom);
        Rect panelRect = canvas.ResolveEffectivePanelRect();

        double targetPanX = 0.0;
        double targetPanY = 0.0;

        if (newZoom > 1.001 && !panelRect.IsEmpty && panelRect.Width > 0 && panelRect.Height > 0)
        {
            Point anchor = canvas._pendingZoomAnchor ?? new Point(
                panelRect.Left + (panelRect.Width * 0.5),
                panelRect.Top + (panelRect.Height * 0.5));

            double relX = anchor.X - panelRect.Left;
            double relY = anchor.Y - panelRect.Top;
            double ratio = newZoom / Math.Max(MinZoom, oldZoom);

            double rawX = relX - ((relX - canvas.PanX) * ratio);
            double rawY = relY - ((relY - canvas.PanY) * ratio);
            (targetPanX, targetPanY) = GetClampedPan(rawX, rawY, newZoom, panelRect);
        }

        canvas._pendingZoomAnchor = null;
        canvas.InvalidateTooltip();

        canvas._suppressZoomChangedSync = true;
        try
        {
            canvas.PanX = targetPanX;
            canvas.PanY = targetPanY;
        }
        finally
        {
            canvas._suppressZoomChangedSync = false;
        }

        canvas.SyncVisualViewport(newZoom, targetPanX, targetPanY, animate: false);
    }

    private static void OnPanPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not AoiSpatialMapCanvas canvas || canvas._suppressZoomChangedSync)
            return;

        canvas.InvalidateTooltip();
        canvas.SyncVisualViewport(canvas.ZoomFactor, canvas.PanX, canvas.PanY, animate: false);
    }

    private static void OnHeatmapResultPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not AoiSpatialMapCanvas canvas || canvas._isDetached)
            return;

        canvas.RebuildScatterBuckets(e.NewValue as AoiSpatialHeatmapResult);
        canvas.InvalidateTooltip();
        canvas.RequestVisualRender();
    }

    private static void OnVisualPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not AoiSpatialMapCanvas canvas || canvas._isDetached)
            return;

        if (e.Property == InspectionModeProperty)
        {
            canvas.InvalidateTooltip();
            canvas.UpdateCursorForState();
        }
        canvas.RequestVisualRender();
    }

    private void OnLanguageChanged(object? sender, LanguageChangedEventArgs e)
    {
        if (_isDetached)
            return;

        InvalidateTooltip();
        RequestVisualRender();
    }

    private void OnCanvasMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_isDetached || e.Delta == 0)
            return;

        if (_pointerMode != PointerDragMode.None)
        {
            e.Handled = true;
            return;
        }

        if (HandleMouseWheel(e.GetPosition(this), e.Delta))
        {
            e.Handled = true;
        }
    }

    private bool HandleMouseWheel(Point dip, int delta)
    {
        if (_isDetached || delta == 0 || _pointerMode != PointerDragMode.None)
            return false;

        InvalidateTooltip();
        double multiplier = delta > 0 ? ZoomStepMultiplier : (1.0 / ZoomStepMultiplier);
        double nextZoom = ClampZoom(ZoomFactor * multiplier);
        if (Math.Abs(nextZoom - ZoomFactor) < 1e-6)
            return true;

        _pendingZoomAnchor = dip;
        ZoomFactor = nextZoom;
        return true;
    }

    private void OnCanvasMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_isDetached)
            return;

        bool ctrlHeld = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        if (HandlePointerLeftButtonDown(e.GetPosition(this), ctrlHeld, e.ClickCount))
        {
            CaptureMouse();
        }
        e.Handled = true;
    }

    private bool HandlePointerLeftButtonDown(Point downDip, bool ctrlHeld, int clickCount)
    {
        if (_isDetached)
            return false;

        if (clickCount == 2)
        {
            _pointerMode = PointerDragMode.None;
            if (IsMouseCaptured) ReleaseMouseCapture();
            InvalidateTooltip();
            ResetViewport(animate: true);
            return false;
        }

        Rect panelRect = ResolveEffectivePanelRect();
        if (panelRect.IsEmpty || !panelRect.Contains(downDip))
        {
            _pointerMode = PointerDragMode.None;
            return false;
        }

        bool canMarquee = InspectionMode == AoiInspectionMode.ShiftHeatmap && (ZoomFactor <= 1.02 || ctrlHeld);
        bool canPan = ZoomFactor > 1.02 && !ctrlHeld;

        _pointerDownDip = downDip;
        _marqueeCurrentDip = downDip;
        _pointerDownPan = new Point(PanX, PanY);
        _pointerMode = canMarquee
            ? PointerDragMode.PendingMarqueeOrClick
            : canPan
                ? PointerDragMode.PendingPanOrClick
                : PointerDragMode.PendingClick;

        return true;
    }

    private void OnCanvasMouseMove(object sender, MouseEventArgs e) =>
        HandlePointerMove(e.GetPosition(this));

    private void HandlePointerMove(Point cur)
    {
        if (_isDetached)
            return;

        if (_pointerMode == PointerDragMode.PendingMarqueeOrClick || _pointerMode == PointerDragMode.Marquee)
        {
            if (_pointerMode == PointerDragMode.PendingMarqueeOrClick &&
                (Math.Abs(cur.X - _pointerDownDip.X) >= MinDragThresholdDip ||
                 Math.Abs(cur.Y - _pointerDownDip.Y) >= MinDragThresholdDip))
            {
                _pointerMode = PointerDragMode.Marquee;
                InvalidateTooltip();
            }

            if (_pointerMode == PointerDragMode.Marquee)
            {
                _marqueeCurrentDip = cur;
                RequestVisualRender();
            }
            return;
        }

        if (_pointerMode == PointerDragMode.PendingPanOrClick || _pointerMode == PointerDragMode.Pan)
        {
            if (_pointerMode == PointerDragMode.PendingPanOrClick &&
                (Math.Abs(cur.X - _pointerDownDip.X) >= MinDragThresholdDip ||
                 Math.Abs(cur.Y - _pointerDownDip.Y) >= MinDragThresholdDip))
            {
                _pointerMode = PointerDragMode.Pan;
                InvalidateTooltip();
            }

            if (_pointerMode == PointerDragMode.Pan)
            {
                Rect panelRect = ResolveEffectivePanelRect();
                double rawX = _pointerDownPan.X + (cur.X - _pointerDownDip.X);
                double rawY = _pointerDownPan.Y + (cur.Y - _pointerDownDip.Y);
                var (clampedX, clampedY) = GetClampedPan(rawX, rawY, ZoomFactor, panelRect);
                PanOffset = new Point(clampedX, clampedY);
            }
            return;
        }

        UpdateHoverState(cur);
    }

    private void OnCanvasMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_isDetached)
            return;

        if (HandlePointerLeftButtonUp(e.GetPosition(this)))
        {
            e.Handled = true;
        }
    }

    private bool HandlePointerLeftButtonUp(Point upPt)
    {
        if (_isDetached)
            return false;

        var mode = _pointerMode;
        _pointerMode = PointerDragMode.None;
        if (IsMouseCaptured) ReleaseMouseCapture();

        if (mode == PointerDragMode.None)
            return false;

        Rect panelRect = ResolveEffectivePanelRect();

        if (mode == PointerDragMode.Marquee)
        {
            RequestVisualRender();
            if (NormalizeMarqueeRect(_pointerDownDip, upPt, panelRect, VisualZoom, new Point(VisualPanX, VisualPanY), out var region))
            {
                if (RegionSelectCommand is { } cmd && cmd.CanExecute(region))
                {
                    cmd.Execute(region);
                }
                RegionSelected?.Invoke(this, region);
            }
            return true;
        }

        if (mode is PointerDragMode.PendingClick or PointerDragMode.PendingMarqueeOrClick or PointerDragMode.PendingPanOrClick)
        {
            if (InspectionMode == AoiInspectionMode.PanelMap)
            {
                var hit = FindHitDefect(upPt, panelRect, _defectRowsCache, VisualZoom, new Point(VisualPanX, VisualPanY));
                DispatchDefectClick(hit);
            }
            else
            {
                TryDispatchHeatmapCellClick(upPt, panelRect);
            }
        }

        return true;
    }

    private void OnCanvasLostMouseCapture(object sender, MouseEventArgs e)
    {
        bool wasMarquee = _pointerMode == PointerDragMode.Marquee;
        _pointerMode = PointerDragMode.None;
        if (wasMarquee)
        {
            RequestVisualRender();
        }
    }

    private void OnCanvasMouseLeave(object sender, MouseEventArgs e)
    {
        InvalidateTooltip();
    }

    private void DispatchDefectClick(AoiDefectRowViewModel? hit)
    {
        IsHandlingCanvasClick = true;
        try
        {
            if (hit is null)
            {
                SelectedDefectRow = null;
                DefectClicked?.Invoke(this, null);
            }
            else
            {
                if (DefectClickCommand is { } cmd && cmd.CanExecute(hit))
                {
                    cmd.Execute(hit);
                }
                else
                {
                    SelectedDefectRow = hit;
                }

                DefectClicked?.Invoke(this, hit);
            }
        }
        finally
        {
            IsHandlingCanvasClick = false;
        }
    }

    private void UpdateHoverState(Point dip)
    {
        if (_isDetached)
        {
            InvalidateTooltip();
            return;
        }

        Rect panelRect = ResolveEffectivePanelRect();
        if (panelRect.IsEmpty)
        {
            InvalidateTooltip();
            return;
        }

        Point pan = new(VisualPanX, VisualPanY);

        if (InspectionMode == AoiInspectionMode.PanelMap)
        {
            var hit = FindHitDefect(dip, panelRect, _defectRowsCache, VisualZoom, pan);
            if (hit is null)
            {
                if (_lastHoverDefect is not null || _lastHoverCell is not null)
                {
                    _lastHoverDefect = null;
                    _lastHoverCell = null;
                    HideSharedToolTip();
                }
                UpdateCursorForState(isHoveringTarget: false);
                return;
            }

            UpdateCursorForState(isHoveringTarget: true);
            if (!ReferenceEquals(_lastHoverDefect, hit))
            {
                _lastHoverDefect = hit;
                _lastHoverCell = null;
                ShowDefectToolTip(hit, dip);
            }
            else
            {
                UpdateSharedToolTipPosition(dip);
            }
            return;
        }

        var cell = FindHitHeatmapCell(dip, panelRect, HeatmapResult, VisualZoom, pan, out int col, out int row);
        if (cell is null || cell.PanelCount <= 0)
        {
            if (_lastHoverCell is not null || _lastHoverDefect is not null)
            {
                _lastHoverCell = null;
                _lastHoverDefect = null;
                HideSharedToolTip();
            }
            UpdateCursorForState(isHoveringTarget: false);
            return;
        }

        UpdateCursorForState(isHoveringTarget: true);
        if (_lastHoverCell != (col, row))
        {
            _lastHoverCell = (col, row);
            _lastHoverDefect = null;
            ShowHeatmapCellToolTip(cell, dip);
        }
        else
        {
            UpdateSharedToolTipPosition(dip);
        }
    }

    private void UpdateCursorForState(bool isHoveringTarget = false)
    {
        if (isHoveringTarget)
        {
            Cursor = Cursors.Hand;
            return;
        }

        if (ZoomFactor > 1.02)
        {
            Cursor = Cursors.SizeAll;
            return;
        }

        Cursor = InspectionMode == AoiInspectionMode.ShiftHeatmap ? Cursors.Cross : Cursors.Arrow;
    }

    private void EnsureSharedToolTip()
    {
        if (_sharedToolTip is not null)
            return;

        _ttHeader = new TextBlock
        {
            FontWeight = FontWeights.Bold,
            FontSize = 12.5,
            Margin = new Thickness(0, 0, 0, 4)
        };
        _ttBody = new TextBlock
        {
            Foreground = BadgeTextBrush,
            FontSize = 11.5,
            LineHeight = 17
        };

        var panel = new StackPanel();
        panel.Children.Add(_ttHeader);
        panel.Children.Add(_ttBody);

        _sharedToolTip = new ToolTip
        {
            Background = TooltipBgBrush,
            BorderThickness = new Thickness(1.2),
            Padding = new Thickness(10, 7, 10, 7),
            StaysOpen = true,
            IsHitTestVisible = false,
            HasDropShadow = false,
            Content = panel
        };
    }

    private void ApplyToolTipPlacement(Point dip)
    {
        if (_sharedToolTip is null)
            return;

        double x = double.IsFinite(dip.X) ? dip.X : 0.0;
        double y = double.IsFinite(dip.Y) ? dip.Y : 0.0;
        _sharedToolTip.PlacementTarget = this;
        _sharedToolTip.Placement = PlacementMode.Relative;
        _sharedToolTip.HorizontalOffset = x + ToolTipCursorOffsetX;
        _sharedToolTip.VerticalOffset = y + ToolTipCursorOffsetY;
    }

    private void UpdateSharedToolTipPosition(Point dip)
    {
        if (_sharedToolTip is null)
            return;

        ApplyToolTipPlacement(dip);
        if (!_sharedToolTip.IsOpen)
        {
            _sharedToolTip.IsOpen = true;
        }
    }

    private void ShowDefectToolTip(AoiDefectRowViewModel row, Point dip)
    {
        EnsureSharedToolTip();
        var loc = _localization;
        var brush = ResolveGroupStyle(row.GroupKey).SolidBrush;

        _sharedToolTip!.BorderBrush = brush;
        _ttHeader!.Foreground = brush;
        _ttHeader.Text = $"#{row.Rank} • {row.DefectNameDisplay} ({row.GroupDisplay})";

        string fallbackLine = row.IsFallbackCoordinate
            ? $"\n[{loc.Get("MesDetail_Tooltip_FallbackTag")}]"
            : string.Empty;

        int zone = GetPanelZoneNumber(row.Point.NormX, row.Point.NormY);

        _ttBody!.Text = string.Create(
            CultureInfo.InvariantCulture,
            $"{loc.Get("MesDetail_Tooltip_Camera")}: {row.CameraName}  |  {loc.Get("MesDetail_Tooltip_Pattern")}: {row.PicName}\n" +
            $"{loc.Get("MesDetail_Tooltip_Size")}: {row.SizeMmText} mm  |  {loc.Get("MesDetail_Tooltip_Semu")}: {row.SemuText}\n" +
            $"{loc.Get("MesDetail_Tooltip_Coord")}: {row.CoordText}  |  {loc.Get("MesDetail_Tooltip_Zone")}: {zone}{fallbackLine}");

        ToolTip = null;
        ApplyToolTipPlacement(dip);
        _sharedToolTip.IsOpen = true;
    }

    private void ShowHeatmapCellToolTip(AoiHeatmapCell cell, Point dip)
    {
        EnsureSharedToolTip();
        var loc = _localization;
        var accent = cell.IsHotspot
            ? HotspotBorderBrush
            : ResolveGroupStyle(cell.DominantMesBelong).SolidBrush;

        _sharedToolTip!.BorderBrush = accent;
        _ttHeader!.Foreground = accent;
        _ttHeader.Text = loc.Format(
            "MesDetail_Tooltip_CellHeaderFormat",
            cell.Col,
            cell.Row,
            cell.NormalizedBounds.ToPanelCoordinateLabel());

        string groupDisplay = string.IsNullOrWhiteSpace(cell.DominantMesBelong)
            ? "-"
            : AoiSpatialPalette.LocalizeGroup(cell.DominantMesBelong, loc);
        string topCode = string.IsNullOrWhiteSpace(cell.TopDefectCode) ? "-" : cell.TopDefectCode;

        _ttBody!.Text = string.Create(
            CultureInfo.InvariantCulture,
            $"{loc.Get("MesDetail_Tooltip_Panels")}: {cell.PanelCount}  |  {loc.Get("MesDetail_Tooltip_Defects")}: {cell.DefectCount}\n" +
            $"{loc.Get("MesDetail_Tooltip_TopCode")}: {topCode}  |  {loc.Get("MesDetail_Tooltip_TopGroup")}: {groupDisplay}");

        ToolTip = null;
        ApplyToolTipPlacement(dip);
        _sharedToolTip.IsOpen = true;
    }

    private void HideSharedToolTip()
    {
        if (_sharedToolTip is not null)
        {
            _sharedToolTip.IsOpen = false;
            _sharedToolTip.PlacementTarget = null;
        }
        ToolTip = null;
    }

    private void RequestVisualRender(Size? explicitSize = null, bool forceImmediate = false)
    {
        if (_isDetached)
            return;

        if (_suppressViewportRenderCount > 0 && !forceImmediate)
            return;

        if (!forceImmediate)
        {
            _lastArrangeRenderedSize = null;
        }

        if (forceImmediate || PresentationSource.FromVisual(this) is null)
        {
            if (_isRenderScheduled)
            {
                _pendingRenderOperation?.Abort();
                _pendingRenderOperation = null;
                _isRenderScheduled = false;
                _pendingRenderExplicitSize = null;
            }

            RenderVisualNow(explicitSize);
            return;
        }

        if (explicitSize.HasValue)
        {
            _pendingRenderExplicitSize = explicitSize;
        }

        if (_isRenderScheduled)
            return;

        _isRenderScheduled = true;
        _pendingRenderOperation = Dispatcher.BeginInvoke(
            DispatcherPriority.Render,
            new Action(ExecuteScheduledRender));
    }

    private void ExecuteScheduledRender()
    {
        _pendingRenderOperation = null;
        _isRenderScheduled = false;
        Size? explicitSize = _pendingRenderExplicitSize;
        _pendingRenderExplicitSize = null;

        if (_isDetached)
            return;

        RenderVisualNow(explicitSize);
    }

    private void ClearFormattedTextCaches()
    {
        _zoneWatermarkCache.Clear();
        _axisTickCache.Clear();
        _rankBadgeCache.Clear();
    }

    private FormattedText CreateAndCacheFormattedText<TKey>(
        BoundedFormattedTextCache<TKey> cache,
        TKey key,
        string text,
        Typeface typeface,
        double fontSize,
        Brush brush,
        double dpi) where TKey : notnull
    {
        var ft = new FormattedText(
            text,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            typeface,
            fontSize,
            brush,
            dpi);
        FormattedTextAllocationCount++;
        cache.Set(key, ft);
        return ft;
    }

    private void RenderVisualNow(Size? explicitSize = null)
    {
        if (_isDetached)
            return;

        Size size = explicitSize ?? RenderSize;
        if (size.Width <= 0 || size.Height <= 0)
        {
            size = new Size(ActualWidth, ActualHeight);
        }

        using var dc = _visual.RenderOpen();
        if (size.Width <= 1.0 || size.Height <= 1.0)
        {
            LastScatterDrawCallCount = 0;
            LastDrawnScatterPointCount = 0;
            return;
        }

        RenderCount++;
        LastScatterDrawCallCount = 0;
        LastDrawnScatterPointCount = 0;

        dc.DrawRectangle(CanvasBgBrush, null, new Rect(0, 0, size.Width, size.Height));

        Rect panelRect = ComputePanelViewportRect(size);
        if (panelRect.IsEmpty || panelRect.Width < 16.0 || panelRect.Height < 16.0)
            return;

        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (!double.IsFinite(dpi) || dpi <= 0) dpi = 1.0;
        if (Math.Abs(_cachedFormattedTextDpi - dpi) > 1e-6)
        {
            ClearFormattedTextCaches();
            _cachedFormattedTextDpi = dpi;
        }

        dc.DrawRectangle(PanelBgBrush, PanelBorderPen, panelRect);

        double zoom = ClampZoom(VisualZoom);
        Point pan = new(
            double.IsFinite(VisualPanX) ? VisualPanX : 0.0,
            double.IsFinite(VisualPanY) ? VisualPanY : 0.0);

        if (_cachedClipGeom is null || _cachedClipRect != panelRect)
        {
            _cachedClipRect = panelRect;
            var geom = new RectangleGeometry(panelRect);
            geom.Freeze();
            _cachedClipGeom = geom;
        }

        bool isHeatmap = InspectionMode == AoiInspectionMode.ShiftHeatmap;

        dc.PushClip(_cachedClipGeom);
        try
        {
            if (isHeatmap)
            {
                DrawHeatmapMode(dc, panelRect, zoom, pan);
            }
            else
            {
                DrawPanelNineZoneGrid(dc, panelRect, zoom, pan, dpi);
                DrawActiveSpatialRegionOverlay(dc, panelRect, zoom, pan, useCyanAccent: false);
                DrawPanelMapDefects(dc, panelRect, zoom, pan, dpi);
            }

            if (_pointerMode == PointerDragMode.Marquee)
            {
                DrawMarqueeOverlay(dc, panelRect);
            }
        }
        finally
        {
            dc.Pop();
        }

        // Crisp outer frame stroke over clipped content + coordinate axis ticks around perimeter
        dc.DrawRectangle(null, PanelBorderPen, panelRect);
        DrawAxisCoordinateTicks(dc, panelRect, zoom, pan, dpi, isPanelMap: !isHeatmap);
    }

    private void DrawPanelNineZoneGrid(
        DrawingContext dc,
        Rect panelRect,
        double zoom,
        Point pan,
        double dpi)
    {
        for (int c = 1; c < PanelZoneColumns; c++)
        {
            float nx = c / (float)PanelZoneColumns;
            Point top = TransformPanelToScreen(NormalizedToDip(nx, 0f, panelRect), panelRect, zoom, pan);
            Point bot = TransformPanelToScreen(NormalizedToDip(nx, 1f, panelRect), panelRect, zoom, pan);
            dc.DrawLine(PanelZoneGridPen, top, bot);
        }

        for (int r = 1; r < PanelZoneRows; r++)
        {
            float ny = r / (float)PanelZoneRows;
            Point left = TransformPanelToScreen(NormalizedToDip(0f, ny, panelRect), panelRect, zoom, pan);
            Point right = TransformPanelToScreen(NormalizedToDip(1f, ny, panelRect), panelRect, zoom, pan);
            dc.DrawLine(PanelZoneGridPen, left, right);
        }

        double fontSize = Math.Clamp((panelRect.Height * zoom) / 9.5, 16.0, 42.0);
        for (int row = 0; row < PanelZoneRows; row++)
        {
            float centerNy = (row + 0.5f) / PanelZoneRows;
            for (int col = 0; col < PanelZoneColumns; col++)
            {
                float centerNx = (col + 0.5f) / PanelZoneColumns;
                int zone = ((PanelZoneRows - 1 - row) * PanelZoneColumns) + (PanelZoneColumns - 1 - col) + 1;
                Point cellCenter = TransformPanelToScreen(
                    NormalizedToDip(centerNx, centerNy, panelRect),
                    panelRect,
                    zoom,
                    pan);

                var key = new ZoneWatermarkCacheKey(zone, fontSize, dpi);
                if (!_zoneWatermarkCache.TryGetValue(key, out var ft))
                {
                    ft = CreateAndCacheFormattedText(
                        _zoneWatermarkCache,
                        key,
                        zone.ToString(CultureInfo.InvariantCulture),
                        UiBoldTypeface,
                        fontSize,
                        PanelZoneWatermarkBrush,
                        dpi);
                }

                dc.DrawText(ft, new Point(cellCenter.X - (ft.Width * 0.5), cellCenter.Y - (ft.Height * 0.5)));
            }
        }
    }

    private static void DrawGridLines(
        DrawingContext dc,
        Rect panelRect,
        double zoom,
        Point pan,
        double visMinX,
        double visMaxX,
        double visMinY,
        double visMaxY)
    {
        for (int i = 1; i < 8; i++)
        {
            float nx = i / 8.0f;
            if (nx < visMinX || nx > visMaxX)
                continue;

            Point top = TransformPanelToScreen(NormalizedToDip(nx, 0f, panelRect), panelRect, zoom, pan);
            Point bot = TransformPanelToScreen(NormalizedToDip(nx, 1f, panelRect), panelRect, zoom, pan);
            dc.DrawLine(GridLinePen, top, bot);
        }

        for (int j = 1; j < 4; j++)
        {
            float ny = j / 4.0f;
            if (ny < visMinY || ny > visMaxY)
                continue;

            Point left = TransformPanelToScreen(NormalizedToDip(0f, ny, panelRect), panelRect, zoom, pan);
            Point right = TransformPanelToScreen(NormalizedToDip(1f, ny, panelRect), panelRect, zoom, pan);
            dc.DrawLine(GridLinePen, left, right);
        }
    }

    private void DrawActiveSpatialRegionOverlay(
        DrawingContext dc,
        Rect panelRect,
        double zoom,
        Point pan,
        bool useCyanAccent)
    {
        if (ActiveSpatialRegion is not { } region)
            return;

        Point tl = TransformPanelToScreen(NormalizedToDip((float)region.Left, (float)region.Top, panelRect), panelRect, zoom, pan);
        Point br = TransformPanelToScreen(NormalizedToDip((float)region.Right, (float)region.Bottom, panelRect), panelRect, zoom, pan);
        var rect = new Rect(
            Math.Min(tl.X, br.X),
            Math.Min(tl.Y, br.Y),
            Math.Max(2.0, Math.Abs(br.X - tl.X)),
            Math.Max(2.0, Math.Abs(br.Y - tl.Y)));

        dc.DrawRectangle(
            useCyanAccent ? MarqueeFillBrush : RegionFillBrush,
            useCyanAccent ? MarqueeBorderPen : RegionBorderPen,
            rect);
    }

    private void DrawPanelMapDefects(
        DrawingContext dc,
        Rect panelRect,
        double zoom,
        Point pan,
        double dpi)
    {
        if (_defectRowsCache.Count == 0)
            return;

        var selected = SelectedDefectRow;
        bool selectedInCurrentRows = false;

        // Draw lowest priority first so #1 highest-priority killer defect stays crisp on top
        for (int i = _defectRowsCache.Count - 1; i >= 0; i--)
        {
            var row = _defectRowsCache[i];
            bool isSelected = ReferenceEquals(row, selected);
            if (isSelected)
            {
                selectedInCurrentRows = true;
            }
            else
            {
                DrawDefectMarker(dc, row, panelRect, zoom, pan, dpi, isSelected: false, showBadge: row.Rank <= 5 || zoom >= 2.0);
            }
        }

        if (selected is not null && selectedInCurrentRows)
        {
            DrawDefectMarker(dc, selected, panelRect, zoom, pan, dpi, isSelected: true, showBadge: true);
        }
    }

    private void DrawDefectMarker(
        DrawingContext dc,
        AoiDefectRowViewModel row,
        Rect panelRect,
        double zoom,
        Point pan,
        double dpi,
        bool isSelected,
        bool showBadge)
    {
        var pt = row.Point;
        var style = ResolveGroupStyle(row.GroupKey);
        Point center = TransformPanelToScreen(NormalizedToDip(pt.NormX, pt.NormY, panelRect), panelRect, zoom, pan);

        if (pt.NormWidth > 0f && pt.NormHeight > 0f && !pt.IsFromMesFallback)
        {
            Point tl = TransformPanelToScreen(NormalizedToDip(pt.NormLeft, pt.NormTop, panelRect), panelRect, zoom, pan);
            Point br = TransformPanelToScreen(
                NormalizedToDip(pt.NormLeft + pt.NormWidth, pt.NormTop + pt.NormHeight, panelRect),
                panelRect,
                zoom,
                pan);
            double w = Math.Max(6.0, Math.Abs(br.X - tl.X));
            double h = Math.Max(6.0, Math.Abs(br.Y - tl.Y));
            var boxRect = new Rect(
                Math.Abs(br.X - tl.X) < 6.0 ? center.X - 3.0 : Math.Min(tl.X, br.X),
                Math.Abs(br.Y - tl.Y) < 6.0 ? center.Y - 3.0 : Math.Min(tl.Y, br.Y),
                w,
                h);
            dc.DrawRectangle(style.FillBrush, style.BoxPen, boxRect);
        }

        if (isSelected)
        {
            dc.DrawLine(CyanCrosshairPen, new Point(panelRect.Left, center.Y), new Point(panelRect.Right, center.Y));
            dc.DrawLine(CyanCrosshairPen, new Point(center.X, panelRect.Top), new Point(center.X, panelRect.Bottom));
            dc.DrawEllipse(null, CyanGlowPen, center, 11.5, 11.5);
            dc.DrawEllipse(null, CyanPen, center, 9.0, 9.0);
        }
        else if (row.Rank == 1)
        {
            dc.DrawEllipse(null, CyanPinPen, center, 8.5, 8.5);
        }

        if (row.IsFallbackCoordinate)
        {
            DrawHollowDiamond(dc, center, 5.5, style.DashedPen);
        }
        else if (string.Equals(row.GroupKey, "Line", StringComparison.OrdinalIgnoreCase))
        {
            dc.DrawLine(DarkHaloPen, new Point(center.X - 6.0, center.Y + 6.0), new Point(center.X + 6.0, center.Y - 6.0));
            dc.DrawLine(style.StrokePen, new Point(center.X - 5.5, center.Y + 5.5), new Point(center.X + 5.5, center.Y - 5.5));
            dc.DrawEllipse(style.SolidBrush, DarkHaloPen, center, 3.0, 3.0);
            dc.DrawEllipse(style.SolidBrush, null, center, 2.5, 2.5);
        }
        else
        {
            dc.DrawEllipse(null, DarkHaloPen, center, 4.8, 4.8);
            dc.DrawEllipse(style.FillBrush, style.StrokePen, center, 4.5, 4.5);
            dc.DrawEllipse(style.SolidBrush, null, center, 2.0, 2.0);
        }

        if (showBadge || isSelected)
        {
            DrawRankBadge(dc, center, row.Rank, isSelected, panelRect, dpi);
        }
    }

    private static void DrawHollowDiamond(DrawingContext dc, Point center, double radius, Pen pen)
    {
        var geom = new StreamGeometry();
        using (var ctx = geom.Open())
        {
            ctx.BeginFigure(new Point(center.X, center.Y - radius), isFilled: false, isClosed: true);
            ctx.PolyLineTo(
                [
                    new Point(center.X + radius, center.Y),
                    new Point(center.X, center.Y + radius),
                    new Point(center.X - radius, center.Y)
                ],
                isStroked: true,
                isSmoothJoin: false);
        }
        geom.Freeze();
        dc.DrawGeometry(null, pen, geom);
    }

    private void DrawRankBadge(
        DrawingContext dc,
        Point center,
        int rank,
        bool isSelected,
        Rect panelRect,
        double dpi)
    {
        var key = new RankBadgeCacheKey(rank, isSelected, dpi);
        if (!_rankBadgeCache.TryGetValue(key, out var ft))
        {
            ft = CreateAndCacheFormattedText(
                _rankBadgeCache,
                key,
                $"#{rank}",
                MonoBoldTypeface,
                10.0,
                isSelected ? CyanBrush : BadgeTextBrush,
                dpi);
        }

        double bw = ft.Width + 7.0;
        double bh = ft.Height + 2.0;
        if (panelRect.Width < bw + 4.0 || panelRect.Height < bh + 4.0)
            return;

        double bx = SafeClamp(center.X + 7.0, panelRect.Left + 2.0, panelRect.Right - bw - 2.0);
        double by = SafeClamp(center.Y - bh - 4.0, panelRect.Top + 2.0, panelRect.Bottom - bh - 2.0);

        var pillRect = new Rect(bx, by, bw, bh);
        dc.DrawRoundedRectangle(BadgeBgBrush, isSelected ? CyanPinPen : BadgeBorderPen, pillRect, 3.0, 3.0);
        dc.DrawText(ft, new Point(bx + 3.5, by + 1.0));
    }

    private void DrawHeatmapMode(DrawingContext dc, Rect panelRect, double zoom, Point pan)
    {
        var hm = HeatmapResult;
        int cols = hm is { Columns: > 0 } ? hm.Columns : 32;
        int rows = hm is { Rows: > 0 } ? hm.Rows : 18;
        int maxPanels = Math.Max(1, hm?.MaxCellPanelCount ?? 1);

        double scaledW = panelRect.Width * zoom;
        double scaledH = panelRect.Height * zoom;
        const double visMarginDip = 3.0;
        double visMinX = (-pan.X - visMarginDip) / scaledW;
        double visMaxX = (panelRect.Width - pan.X + visMarginDip) / scaledW;
        double visMinY = (-pan.Y - visMarginDip) / scaledH;
        double visMaxY = (panelRect.Height - pan.Y + visMarginDip) / scaledH;

        if (hm is { Cells.Count: > 0 })
        {
            for (int i = 0; i < hm.Cells.Count; i++)
            {
                var cell = hm.Cells[i];
                if (cell.PanelCount <= 0)
                    continue;

                var b = cell.NormalizedBounds;
                double bLeft = Math.Min(b.Left, b.Right);
                double bRight = Math.Max(b.Left, b.Right);
                double bTop = Math.Min(b.Top, b.Bottom);
                double bBottom = Math.Max(b.Top, b.Bottom);
                if (bRight < visMinX || bLeft > visMaxX || bBottom < visMinY || bTop > visMaxY)
                    continue;

                Point tl = TransformPanelToScreen(NormalizedToDip((float)bLeft, (float)bTop, panelRect), panelRect, zoom, pan);
                Point br = TransformPanelToScreen(NormalizedToDip((float)bRight, (float)bBottom, panelRect), panelRect, zoom, pan);
                var cellRect = new Rect(
                    Math.Min(tl.X, br.X),
                    Math.Min(tl.Y, br.Y),
                    Math.Max(1.0, Math.Abs(br.X - tl.X)),
                    Math.Max(1.0, Math.Abs(br.Y - tl.Y)));

                double intensity = Math.Clamp((double)cell.PanelCount / maxPanels, 0.0, 1.0);
                int lutIdx = Math.Clamp((int)Math.Round(intensity * (ThermalRampBrushes.Length - 1)), 0, ThermalRampBrushes.Length - 1);
                dc.DrawRectangle(ThermalRampBrushes[lutIdx], null, cellRect);

                if (cell.IsHotspot)
                {
                    dc.DrawRectangle(null, HotspotBorderPen, cellRect);
                }
            }
        }

        // Subtle 32x18 thermal grid overlay + 8x4 reference lines (culled to visible normalized bounds)
        for (int c = 1; c < cols; c++)
        {
            float nx = c / (float)cols;
            if (nx < visMinX || nx > visMaxX)
                continue;

            Point top = TransformPanelToScreen(NormalizedToDip(nx, 0f, panelRect), panelRect, zoom, pan);
            Point bot = TransformPanelToScreen(NormalizedToDip(nx, 1f, panelRect), panelRect, zoom, pan);
            dc.DrawLine(HeatmapCellGridPen, top, bot);
        }

        for (int r = 1; r < rows; r++)
        {
            float ny = r / (float)rows;
            if (ny < visMinY || ny > visMaxY)
                continue;

            Point left = TransformPanelToScreen(NormalizedToDip(0f, ny, panelRect), panelRect, zoom, pan);
            Point right = TransformPanelToScreen(NormalizedToDip(1f, ny, panelRect), panelRect, zoom, pan);
            dc.DrawLine(HeatmapCellGridPen, left, right);
        }

        DrawGridLines(dc, panelRect, zoom, pan, visMinX, visMaxX, visMinY, visMaxY);

        if (ShowScatterOverlay && _scatterBuckets.Count > 0)
        {
            DrawBatchedScatterOverlay(dc, panelRect, zoom, pan, visMinX, visMaxX, visMinY, visMaxY);
        }

        DrawActiveSpatialRegionOverlay(dc, panelRect, zoom, pan, useCyanAccent: true);

        // Pin currently inspected panel's defects as bright cyan crosshairs on top of Shift Heatmap
        for (int i = 0; i < _defectRowsCache.Count; i++)
        {
            var pt = _defectRowsCache[i].Point;
            Point center = TransformPanelToScreen(NormalizedToDip(pt.NormX, pt.NormY, panelRect), panelRect, zoom, pan);
            dc.DrawEllipse(null, DarkHaloPen, center, 7.0, 7.0);
            dc.DrawLine(CyanPinPen, new Point(center.X - 8.5, center.Y), new Point(center.X + 8.5, center.Y));
            dc.DrawLine(CyanPinPen, new Point(center.X, center.Y - 8.5), new Point(center.X, center.Y + 8.5));
            dc.DrawEllipse(null, CyanPinPen, center, 4.5, 4.5);
        }
    }

    private void DrawBatchedScatterOverlay(
        DrawingContext dc,
        Rect panelRect,
        double zoom,
        Point pan,
        double visMinX,
        double visMaxX,
        double visMinY,
        double visMaxY)
    {
        int drawCalls = 0;
        int drawnPoints = 0;

        for (int g = 0; g < _scatterBuckets.Count; g++)
        {
            var bucket = _scatterBuckets[g];
            var points = bucket.Points;
            StreamGeometry? geom = null;
            StreamGeometryContext? ctx = null;

            try
            {
                for (int i = 0; i < points.Length; i++)
                {
                    var sp = points[i];
                    double nx = float.IsFinite(sp.NormX) ? Math.Clamp((double)sp.NormX, 0.0, 1.0) : 0.0;
                    double ny = float.IsFinite(sp.NormY) ? Math.Clamp((double)sp.NormY, 0.0, 1.0) : 0.0;

                    if (nx < visMinX || nx > visMaxX || ny < visMinY || ny > visMaxY)
                        continue;

                    if (ctx is null)
                    {
                        geom = new StreamGeometry { FillRule = FillRule.Nonzero };
                        ctx = geom.Open();
                    }

                    Point center = TransformPanelToScreen(
                        new Point(panelRect.Left + (nx * panelRect.Width), panelRect.Top + (ny * panelRect.Height)),
                        panelRect,
                        zoom,
                        pan);

                    ctx.BeginFigure(
                        new Point(center.X + ScatterOctagonDx[0], center.Y + ScatterOctagonDy[0]),
                        isFilled: true,
                        isClosed: true);
                    for (int v = 1; v < ScatterOctagonDx.Length; v++)
                    {
                        ctx.LineTo(
                            new Point(center.X + ScatterOctagonDx[v], center.Y + ScatterOctagonDy[v]),
                            isStroked: false,
                            isSmoothJoin: false);
                    }

                    drawnPoints++;
                }
            }
            finally
            {
                ((IDisposable?)ctx)?.Dispose();
            }

            if (geom is not null)
            {
                geom.Freeze();
                dc.DrawGeometry(bucket.ScatterBrush, null, geom);
                drawCalls++;
            }
        }

        LastScatterDrawCallCount = drawCalls;
        LastDrawnScatterPointCount = drawnPoints;
    }

    private void RebuildScatterBuckets(AoiSpatialHeatmapResult? heatmap)
    {
        _scatterBuckets.Clear();
        if (heatmap is null || heatmap.ScatterPoints.Count == 0)
            return;

        var grouped = new List<AoiHeatmapScatterPoint>?[ScatterGroupCount];
        var scatterPoints = heatmap.ScatterPoints;
        for (int i = 0; i < scatterPoints.Count; i++)
        {
            var sp = scatterPoints[i];
            int groupIdx = ResolveGroupIndex(sp.MesBelong);
            grouped[groupIdx] ??= [];
            grouped[groupIdx]!.Add(sp);
        }

        for (int g = 0; g < ScatterGroupCount; g++)
        {
            if (grouped[g] is { Count: > 0 } bucket)
            {
                _scatterBuckets.Add(new ScatterGroupBucket(GroupScatterBrushes[g], bucket.ToArray()));
            }
        }
    }

    private void DrawMarqueeOverlay(DrawingContext dc, Rect panelRect)
    {
        double left = Math.Clamp(Math.Min(_pointerDownDip.X, _marqueeCurrentDip.X), panelRect.Left, panelRect.Right);
        double right = Math.Clamp(Math.Max(_pointerDownDip.X, _marqueeCurrentDip.X), panelRect.Left, panelRect.Right);
        double top = Math.Clamp(Math.Min(_pointerDownDip.Y, _marqueeCurrentDip.Y), panelRect.Top, panelRect.Bottom);
        double bottom = Math.Clamp(Math.Max(_pointerDownDip.Y, _marqueeCurrentDip.Y), panelRect.Top, panelRect.Bottom);

        if (right - left < 1.0 || bottom - top < 1.0)
            return;

        dc.DrawRectangle(MarqueeFillBrush, MarqueeBorderPen, new Rect(left, top, right - left, bottom - top));
    }

    private void DrawAxisCoordinateTicks(
        DrawingContext dc,
        Rect panelRect,
        double zoom,
        Point pan,
        double dpi,
        bool isPanelMap)
    {
        int[] xTicks = isPanelMap ? PanelXTicks : HeatmapXTicks;
        int[] yTicks = isPanelMap ? PanelYTicks : HeatmapYTicks;

        for (int i = 0; i < xTicks.Length; i++)
        {
            float nx = xTicks[i] / (float)NormalizedRect.PanelReferenceWidth;
            Point screenPt = TransformPanelToScreen(NormalizedToDip(nx, 1f, panelRect), panelRect, zoom, pan);
            if (screenPt.X < panelRect.Left - 2.0 || screenPt.X > panelRect.Right + 2.0)
                continue;

            double x = SafeClamp(screenPt.X, panelRect.Left, panelRect.Right);
            dc.DrawLine(AxisTickPen, new Point(x, panelRect.Bottom), new Point(x, panelRect.Bottom + 4.0));

            FormattedText ft = GetAxisTickText(xTicks[i], dpi);
            double labelX = SafeClamp(x - (ft.Width * 0.5), panelRect.Left - 8.0, panelRect.Right - ft.Width + 8.0);
            dc.DrawText(ft, new Point(labelX, panelRect.Bottom + 5.0));
        }

        for (int j = 0; j < yTicks.Length; j++)
        {
            float ny = yTicks[j] / (float)NormalizedRect.PanelReferenceHeight;
            Point screenPt = TransformPanelToScreen(NormalizedToDip(0f, ny, panelRect), panelRect, zoom, pan);
            if (screenPt.Y < panelRect.Top - 2.0 || screenPt.Y > panelRect.Bottom + 2.0)
                continue;

            double y = SafeClamp(screenPt.Y, panelRect.Top, panelRect.Bottom);
            dc.DrawLine(AxisTickPen, new Point(panelRect.Left - 4.0, y), new Point(panelRect.Left, y));

            FormattedText ft = GetAxisTickText(yTicks[j], dpi);
            double labelY = SafeClamp(y - (ft.Height * 0.5), 1.0, panelRect.Bottom - ft.Height + 6.0);
            dc.DrawText(ft, new Point(Math.Max(2.0, panelRect.Left - ft.Width - 6.0), labelY));
        }
    }

    private FormattedText GetAxisTickText(int tickValue, double dpi)
    {
        var key = new AxisTickCacheKey(tickValue, dpi);
        if (_axisTickCache.TryGetValue(key, out var ft))
            return ft;

        return CreateAndCacheFormattedText(
            _axisTickCache,
            key,
            tickValue.ToString(CultureInfo.InvariantCulture),
            UiRegularTypeface,
            10.0,
            AxisTextBrush,
            dpi);
    }

    private static int ResolveGroupIndex(string? groupKey)
    {
        if (!string.IsNullOrWhiteSpace(groupKey) && GroupIndexLookup.TryGetValue(groupKey.Trim(), out int idx))
            return idx;

        return OtherGroupIndex;
    }

    private static Dictionary<string, int> BuildGroupIndexLookup()
    {
        var lookup = new Dictionary<string, int>(CanonicalGroupOrder.Length, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < CanonicalGroupOrder.Length; i++)
        {
            lookup[CanonicalGroupOrder[i]] = i;
        }
        return lookup;
    }

    private static SolidColorBrush[] BuildGroupScatterBrushes()
    {
        var brushes = new SolidColorBrush[CanonicalGroupOrder.Length];
        for (int i = 0; i < CanonicalGroupOrder.Length; i++)
        {
            brushes[i] = GroupStyles[CanonicalGroupOrder[i]].ScatterBrush;
        }
        return brushes;
    }

    private static double[] BuildOctagonOffsets(bool isX)
    {
        const int sides = 8;
        var offsets = new double[sides];
        for (int k = 0; k < sides; k++)
        {
            double angle = k * (Math.PI / 4.0);
            offsets[k] = ScatterMarkerRadiusDip * (isX ? Math.Cos(angle) : Math.Sin(angle));
        }
        return offsets;
    }

    private static GroupBrushSet ResolveGroupStyle(string? groupKey)
    {
        if (!string.IsNullOrWhiteSpace(groupKey) && GroupStyles.TryGetValue(groupKey.Trim(), out var style))
            return style;

        return FallbackGroupStyle;
    }

    private static Dictionary<string, GroupBrushSet> BuildGroupStyleLookup()
    {
        return new Dictionary<string, GroupBrushSet>(StringComparer.OrdinalIgnoreCase)
        {
            ["BrightDot"] = CreateGroupBrushSet(AoiSpatialPalette.BrightDotHex),
            ["BlackDot"] = CreateGroupBrushSet(AoiSpatialPalette.BlackDotHex),
            ["Line"] = CreateGroupBrushSet(AoiSpatialPalette.LineHex),
            ["Mura"] = CreateGroupBrushSet(AoiSpatialPalette.MuraHex),
            ["Block"] = CreateGroupBrushSet(AoiSpatialPalette.BlockHex),
            ["LightLeak"] = CreateGroupBrushSet(AoiSpatialPalette.LightLeakHex),
            ["DengYing"] = CreateGroupBrushSet(AoiSpatialPalette.DengYingHex),
            ["Other"] = CreateGroupBrushSet(AoiSpatialPalette.OtherHex)
        };
    }

    private static GroupBrushSet CreateGroupBrushSet(string hex)
    {
        var baseColor = (Color)ColorConverter.ConvertFromString(hex);
        var solid = new SolidColorBrush(baseColor);
        solid.Freeze();

        var fill = new SolidColorBrush(Color.FromArgb(55, baseColor.R, baseColor.G, baseColor.B));
        fill.Freeze();

        var scatter = new SolidColorBrush(Color.FromArgb(185, baseColor.R, baseColor.G, baseColor.B));
        scatter.Freeze();

        var strokePen = CreateFrozenPen(solid, 1.6);
        var dashedPen = CreateFrozenPen(solid, 1.6, FineDashPattern);
        var boxPen = CreateFrozenPen(solid, 1.4);

        return new GroupBrushSet(solid, fill, scatter, strokePen, dashedPen, boxPen);
    }

    private static SolidColorBrush[] BuildThermalRampLut(int steps)
    {
        Color c0 = (Color)ColorConverter.ConvertFromString("#1E3A5F");
        Color c1 = (Color)ColorConverter.ConvertFromString("#0EA5E9");
        Color c2 = (Color)ColorConverter.ConvertFromString("#F59E0B");
        Color c3 = (Color)ColorConverter.ConvertFromString("#EF4444");

        var lut = new SolidColorBrush[steps];
        for (int i = 0; i < steps; i++)
        {
            double t = steps == 1 ? 1.0 : (double)i / (steps - 1);
            Color c = t switch
            {
                < 0.33 => LerpColor(c0, c1, t / 0.33),
                < 0.67 => LerpColor(c1, c2, (t - 0.33) / 0.34),
                _ => LerpColor(c2, c3, (t - 0.67) / 0.33)
            };
            var brush = new SolidColorBrush(Color.FromArgb(215, c.R, c.G, c.B));
            brush.Freeze();
            lut[i] = brush;
        }
        return lut;
    }

    private static Color LerpColor(Color a, Color b, double t)
    {
        double clamped = Math.Clamp(t, 0.0, 1.0);
        byte r = (byte)Math.Round(a.R + ((b.R - a.R) * clamped));
        byte g = (byte)Math.Round(a.G + ((b.G - a.G) * clamped));
        byte bl = (byte)Math.Round(a.B + ((b.B - a.B) * clamped));
        return Color.FromRgb(r, g, bl);
    }

    private static SolidColorBrush CreateFrozenBrush(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }

    private static DashStyle CreateFrozenDashStyle(double[] dashes)
    {
        var ds = new DashStyle(dashes, 0.0);
        ds.Freeze();
        return ds;
    }

    private static Pen CreateFrozenPen(Brush brush, double thickness, DashStyle? dashStyle = null)
    {
        var pen = new Pen(brush, thickness)
        {
            LineJoin = PenLineJoin.Round,
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round
        };
        if (dashStyle is not null)
        {
            pen.DashStyle = dashStyle;
        }
        pen.Freeze();
        return pen;
    }
}
