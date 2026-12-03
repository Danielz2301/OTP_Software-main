namespace OTPSoftware.App.Views;

using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using OTPSoftware.App.Interfaces;
using OTPSoftware.App.Services;
using OTPSoftware.App.ViewModels;
using OTPSoftware.App.Views.Charts;

/// <summary>
/// Interaction logic for ErrorTrendChartWindow.xaml, hosting the modeless Error Trend Chart
/// (Timeline, Pareto, Hourly Trend, and SPC Histogram) synchronized live with <see cref="MainViewModel"/>.
/// </summary>
public partial class ErrorTrendChartWindow : Window
{
    private readonly MainViewModel _viewModel;
    private readonly ILocalizationService _localization;
    private readonly ChartCanvasRenderer _desktopChartRenderer = new();

    private bool _isChartDragPending;
    private bool _isChartPanning;
    private bool _suppressLostCapturePanCancel;
    private bool _chartRenderPending;
    private bool _closed;
    private Point _chartPanStartPt;
    private double _chartPanStartH;
    private double _chartPanStartV;
    private Point? _pendingZoomAnchor;

    public ErrorTrendChartWindow(MainViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);

        InitializeComponent();
        _localization = viewModel.Localization ?? LocalizationService.Default;
        Language = XmlLanguage.GetLanguage(LocalizationService.GetIetfLanguageTag(_localization.CurrentLanguage));
        _viewModel = viewModel;
        DataContext = viewModel;

        _viewModel.ChartRefreshRequested += OnViewModelChartRefreshRequested;
        _viewModel.Chart.PropertyChanged += OnChartViewModelPropertyChanged;
        _viewModel.Chart.FilterChanged += OnChartViewModelFilterChanged;
        _viewModel.Chart.ZoomChanged += OnChartViewModelZoomChanged;
        _viewModel.Chart.LocalizationRefreshed += OnChartViewModelLocalizationRefreshed;

        LanguageChangedEventManager.AddHandler(_localization, OnLanguageChanged);
        Loaded += OnWindowLoaded;
        Closed += OnWindowClosed;
        PreviewKeyDown += OnWindowPreviewKeyDown;

        if (bdrChartContainer is not null)
        {
            bdrChartContainer.SizeChanged += OnChartContainerSizeChanged;
            bdrChartContainer.PreviewMouseWheel += OnChartContainerPreviewMouseWheel;
        }

        if (cvErrorChart is not null)
        {
            cvErrorChart.SizeChanged += OnChartCanvasSizeChanged;
            cvErrorChart.MouseLeftButtonDown += OnChartCanvasMouseLeftButtonDown;
            cvErrorChart.MouseMove += OnChartCanvasMouseMove;
            cvErrorChart.MouseLeftButtonUp += OnChartCanvasMouseLeftButtonUp;
            cvErrorChart.LostMouseCapture += OnChartCanvasLostMouseCapture;
        }
    }

    private void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        if (_closed)
            return;

        if (_viewModel.Chart.ZoomFactor > 1.001)
        {
            ApplyChartZoomAnimation(_viewModel.Chart.ZoomFactor, mousePosInContainer: null);
        }

        ScheduleChartRender();
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        if (_closed)
            return;

        _closed = true;
        StopChartPanning();

        PreviewKeyDown -= OnWindowPreviewKeyDown;
        Loaded -= OnWindowLoaded;
        Closed -= OnWindowClosed;
        LanguageChangedEventManager.RemoveHandler(_localization, OnLanguageChanged);

        _viewModel.ChartRefreshRequested -= OnViewModelChartRefreshRequested;
        _viewModel.Chart.PropertyChanged -= OnChartViewModelPropertyChanged;
        _viewModel.Chart.FilterChanged -= OnChartViewModelFilterChanged;
        _viewModel.Chart.ZoomChanged -= OnChartViewModelZoomChanged;
        _viewModel.Chart.LocalizationRefreshed -= OnChartViewModelLocalizationRefreshed;

        if (bdrChartContainer is not null)
        {
            bdrChartContainer.SizeChanged -= OnChartContainerSizeChanged;
            bdrChartContainer.PreviewMouseWheel -= OnChartContainerPreviewMouseWheel;
        }

        if (cvErrorChart is not null)
        {
            cvErrorChart.SizeChanged -= OnChartCanvasSizeChanged;
            cvErrorChart.MouseLeftButtonDown -= OnChartCanvasMouseLeftButtonDown;
            cvErrorChart.MouseMove -= OnChartCanvasMouseMove;
            cvErrorChart.MouseLeftButtonUp -= OnChartCanvasMouseLeftButtonUp;
            cvErrorChart.LostMouseCapture -= OnChartCanvasLostMouseCapture;
        }

        _desktopChartRenderer.Detach();
        _viewModel.SetErrorTrendChartOpen(false);
    }

    private void OnCloseButtonClick(object sender, RoutedEventArgs e) => Close();

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        if (_closed)
            return;

        _desktopChartRenderer.InvalidateTooltip();
        ScheduleChartRender();
    }

    private void OnLanguageChanged(object? sender, LanguageChangedEventArgs e)
    {
        try
        {
            Language = XmlLanguage.GetLanguage(LocalizationService.GetIetfLanguageTag(e.LanguageCode));
        }
        catch
        {
            // Ignore non-standard language tag assignment errors
        }

        cmbChartGroup?.Items.Refresh();
        cmbChartDefect?.Items.Refresh();
        cmbChartSpcParam?.Items.Refresh();
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (key == Key.Escape)
        {
            if (_isChartPanning || _isChartDragPending)
            {
                StopChartPanning();
                e.Handled = true;
                return;
            }

            if (e.OriginalSource is DependencyObject source && FindAncestor<ComboBox>(source) is { IsDropDownOpen: true })
                return;

            e.Handled = true;
            Close();
            return;
        }

        if (Keyboard.Modifiers == ModifierKeys.Control && key is Key.D0 or Key.NumPad0)
        {
            if (_viewModel.Chart.ZoomResetCommand.CanExecute(null))
            {
                _viewModel.Chart.ZoomResetCommand.Execute(null);
            }
            e.Handled = true;
        }
    }

    private void OnChartContainerSizeChanged(object sender, SizeChangedEventArgs e)
    {
        _desktopChartRenderer.InvalidateTooltip();
        if (bdrChartContainer is { ActualWidth: > 1.0, ActualHeight: > 1.0 } &&
            chartTranslateTransform is not null)
        {
            double targetZoom = _viewModel.Chart.ZoomFactor;
            if (chartScaleTransform is not null &&
                Math.Abs(chartScaleTransform.ScaleX - targetZoom) > 0.01)
            {
                ApplyChartZoomAnimation(targetZoom, mousePosInContainer: null);
            }
            else
            {
                ReclampTranslateTransform(
                    chartTranslateTransform,
                    targetZoom,
                    bdrChartContainer.ActualWidth,
                    bdrChartContainer.ActualHeight);
            }
        }
        ScheduleChartRender();
    }

    private void OnChartCanvasSizeChanged(object sender, SizeChangedEventArgs e) => ScheduleChartRender();

    private void OnViewModelChartRefreshRequested(object? sender, EventArgs e) => ScheduleChartRender();

    private void OnChartViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ChartViewModel.ShowLines)
            or nameof(ChartViewModel.ShowLabels))
        {
            ScheduleChartRender();
        }
    }

    private void OnChartViewModelFilterChanged(object? sender, EventArgs e) => ScheduleChartRender();

    private void OnChartViewModelZoomChanged(object? sender, EventArgs e)
    {
        _desktopChartRenderer.InvalidateTooltip();
        var anchor = _pendingZoomAnchor;
        _pendingZoomAnchor = null;
        ApplyChartZoomAnimation(_viewModel.Chart.ZoomFactor, anchor);
    }

    private void OnChartViewModelLocalizationRefreshed(object? sender, EventArgs e)
    {
        _desktopChartRenderer.InvalidateTooltip();
        ScheduleChartRender();
    }

    private void ScheduleChartRender()
    {
        if (_closed || _chartRenderPending)
            return;

        _chartRenderPending = true;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            _chartRenderPending = false;
            RefreshChartNow();
        }));
    }

    public void RefreshChartNow()
    {
        if (_closed || cvErrorChart is null || !cvErrorChart.IsVisible)
            return;

        _desktopChartRenderer.Render(
            cvErrorChart,
            _viewModel.Chart,
            _viewModel.ScopeUnits,
            _viewModel.OnChartPmntClick,
            _viewModel.OnChartPmntRightClick);
    }

    internal static (double X, double Y) ClampChartPan(
        double panX,
        double panY,
        double zoom,
        double containerWidth,
        double containerHeight)
    {
        if (!double.IsFinite(zoom) ||
            zoom <= 1.001 ||
            !double.IsFinite(containerWidth) ||
            !double.IsFinite(containerHeight) ||
            containerWidth <= 0.0 ||
            containerHeight <= 0.0)
        {
            return (0.0, 0.0);
        }

        double safePanX = double.IsFinite(panX) ? panX : 0.0;
        double safePanY = double.IsFinite(panY) ? panY : 0.0;
        double minX = -(containerWidth * (zoom - 1.0));
        double minY = -(containerHeight * (zoom - 1.0));

        return (
            Math.Clamp(safePanX, minX, 0.0),
            Math.Clamp(safePanY, minY, 0.0)
        );
    }

    internal static void ReclampTranslateTransform(
        TranslateTransform translateTransform,
        double zoom,
        double containerWidth,
        double containerHeight)
    {
        ArgumentNullException.ThrowIfNull(translateTransform);

        if (!double.IsFinite(zoom) ||
            !double.IsFinite(containerWidth) ||
            !double.IsFinite(containerHeight) ||
            containerWidth <= 1.0 ||
            containerHeight <= 1.0)
        {
            return;
        }

        // Read animated/effective X/Y BEFORE clearing HoldEnd animation clocks so values don't snap back to local 0.
        double curX = translateTransform.X;
        double curY = translateTransform.Y;
        var (clampedX, clampedY) = ClampChartPan(curX, curY, zoom, containerWidth, containerHeight);

        if (translateTransform.HasAnimatedProperties ||
            !double.IsFinite(curX) ||
            !double.IsFinite(curY) ||
            Math.Abs(clampedX - curX) > 0.001 ||
            Math.Abs(clampedY - curY) > 0.001)
        {
            translateTransform.BeginAnimation(TranslateTransform.XProperty, null);
            translateTransform.BeginAnimation(TranslateTransform.YProperty, null);
            translateTransform.X = clampedX;
            translateTransform.Y = clampedY;
        }
    }

    private (double X, double Y) GetClampedChartPan(double panX, double panY, double zoom)
    {
        if (bdrChartContainer is null)
        {
            return (0.0, 0.0);
        }

        return ClampChartPan(
            panX,
            panY,
            zoom,
            Math.Max(1.0, bdrChartContainer.ActualWidth),
            Math.Max(1.0, bdrChartContainer.ActualHeight));
    }

    private void ApplyChartZoomAnimation(double targetZoom, Point? mousePosInContainer = null)
    {
        if (_closed || chartScaleTransform is null || chartTranslateTransform is null)
            return;

        double clamped = Math.Clamp(Math.Round(targetZoom, 2), 1.0, 8.0);
        double curScale = Math.Max(1.0, chartScaleTransform.ScaleX);
        double curPanX = chartTranslateTransform.X;
        double curPanY = chartTranslateTransform.Y;

        double cw = bdrChartContainer is { ActualWidth: > 0 } ? bdrChartContainer.ActualWidth : 800.0;
        double ch = bdrChartContainer is { ActualHeight: > 0 } ? bdrChartContainer.ActualHeight : 400.0;

        double anchorX = mousePosInContainer?.X ?? (cw / 2.0);
        double anchorY = mousePosInContainer?.Y ?? (ch / 2.0);

        double targetPanX = 0.0;
        double targetPanY = 0.0;
        if (clamped > 1.001)
        {
            double ratio = clamped / curScale;
            double rawPanX = anchorX - ((anchorX - curPanX) * ratio);
            double rawPanY = anchorY - ((anchorY - curPanY) * ratio);
            (targetPanX, targetPanY) = GetClampedChartPan(rawPanX, rawPanY, clamped);
        }

        if (cvErrorChart is not null)
        {
            cvErrorChart.Cursor = clamped > 1.01 ? Cursors.SizeAll : Cursors.Arrow;
        }

        var duration = new Duration(TimeSpan.FromMilliseconds(180));
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        var animScale = new DoubleAnimation(curScale, clamped, duration) { EasingFunction = ease };
        animScale.Freeze();
        var animPanX = new DoubleAnimation(curPanX, targetPanX, duration) { EasingFunction = ease };
        animPanX.Freeze();
        var animPanY = new DoubleAnimation(curPanY, targetPanY, duration) { EasingFunction = ease };
        animPanY.Freeze();

        chartScaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty, animScale);
        chartScaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty, animScale);
        chartTranslateTransform.BeginAnimation(TranslateTransform.XProperty, animPanX);
        chartTranslateTransform.BeginAnimation(TranslateTransform.YProperty, animPanY);
    }

    private void OnChartContainerPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (bdrChartContainer is null)
            return;

        e.Handled = true;
        double previousZoom = _viewModel.Chart.ZoomFactor;
        _pendingZoomAnchor = e.GetPosition(bdrChartContainer);
        _viewModel.Chart.StepZoom(e.Delta > 0 ? 1 : -1);
        if (_viewModel.Chart.ZoomFactor == previousZoom)
            _pendingZoomAnchor = null;
    }

    private void OnChartCanvasMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (cvErrorChart is null || bdrChartContainer is null || chartTranslateTransform is null)
            return;

        if (_viewModel.Chart.ZoomFactor > 1.001)
        {
            _isChartDragPending = true;
            _chartPanStartPt = e.GetPosition(bdrChartContainer);
            _chartPanStartH = chartTranslateTransform.X;
            _chartPanStartV = chartTranslateTransform.Y;
            if (!cvErrorChart.IsMouseCaptured)
            {
                cvErrorChart.CaptureMouse();
            }
        }
    }

    private void OnChartCanvasMouseMove(object sender, MouseEventArgs e)
    {
        if (bdrChartContainer is null || chartTranslateTransform is null || cvErrorChart is null)
            return;

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            StopChartPanning();
            return;
        }

        Point curPt = e.GetPosition(bdrChartContainer);
        double dx = curPt.X - _chartPanStartPt.X;
        double dy = curPt.Y - _chartPanStartPt.Y;

        if (_isChartDragPending)
        {
            if (Math.Abs(dx) <= 4.0 && Math.Abs(dy) <= 4.0)
                return;

            _isChartDragPending = false;
            _isChartPanning = true;
            _viewModel.Chart.IsPanning = true;
            _desktopChartRenderer.InvalidateTooltip();
            if (!cvErrorChart.IsMouseCaptured)
            {
                cvErrorChart.CaptureMouse();
            }
        }

        if (!_isChartPanning)
            return;

        var (clampedX, clampedY) = GetClampedChartPan(_chartPanStartH + dx, _chartPanStartV + dy, _viewModel.Chart.ZoomFactor);

        chartTranslateTransform.BeginAnimation(TranslateTransform.XProperty, null);
        chartTranslateTransform.BeginAnimation(TranslateTransform.YProperty, null);
        chartTranslateTransform.X = clampedX;
        chartTranslateTransform.Y = clampedY;
    }

    private void OnChartCanvasMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        bool wasPanning = _isChartPanning;
        StopChartPanning(cancelPendingClick: wasPanning);
        if (wasPanning)
        {
            e.Handled = true;
        }
    }

    private void OnChartCanvasLostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_suppressLostCapturePanCancel)
            return;

        StopChartPanning(cancelPendingClick: true);
    }

    private void StopChartPanning(bool cancelPendingClick = true)
    {
        bool hadActiveDragOrPan = _isChartDragPending || _isChartPanning;
        _isChartDragPending = false;

        if (_isChartPanning)
        {
            _isChartPanning = false;
            _viewModel.Chart.IsPanning = false;
        }

        if (cancelPendingClick && hadActiveDragOrPan)
        {
            _desktopChartRenderer.CancelPendingClick();
        }

        if (cvErrorChart is { IsMouseCaptured: true })
        {
            bool previousSuppress = _suppressLostCapturePanCancel;
            _suppressLostCapturePanCancel = !cancelPendingClick;
            try
            {
                cvErrorChart.ReleaseMouseCapture();
            }
            finally
            {
                _suppressLostCapturePanCancel = previousSuppress;
            }
        }
    }

    private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T match)
                return match;

            current = VisualTreeHelper.GetParent(current);
        }

        return null;
    }
}
