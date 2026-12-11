namespace OTPSoftware.App.ViewModels;

using System.Globalization;
using OTPSoftware.Core.Models;
using OTPSoftware.Core.Services;

/// <summary>
/// Partial class of <see cref="MainViewModel"/> managing live end-of-shift volume and NG% forecasts.
/// </summary>
public sealed partial class MainViewModel
{
    private const long ForecastIdleRefreshIntervalTicks = TimeSpan.TicksPerSecond * 30;

    private ShiftForecastResult? _lastShiftForecast;
    private long _lastForecastComputeUtcTicks;
    private int _lastForecastAllUnitsCount = -1;

    internal int ResolveClampedShiftTargetMax() => _tuning.ClampToSafeBounds().ShiftTargetMax;

    internal void InvalidateShiftForecastCache() => _lastForecastAllUnitsCount = -1;

    public string ForecastShiftSummaryText
    {
        get => field;
        private set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "Day • 0.0h / 12.0h";

    public string ForecastActualPaceText
    {
        get => field;
        private set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "0 pcs (0/hr)";

    public string ForecastOutputValueText
    {
        get => field;
        private set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "--";

    public string ForecastOutputBadgeText
    {
        get => field;
        private set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "Sampling (15m)";

    public string ForecastOutputColor
    {
        get => field;
        private set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "#94A3B8";

    public string ForecastOutputBgColor
    {
        get => field;
        private set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "#1A64748B";

    public string ForecastOutputBorderColor
    {
        get => field;
        private set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "#4D64748B";

    public string ForecastNgValueText
    {
        get => field;
        private set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "--";

    public string ForecastNgBadgeText
    {
        get => field;
        private set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "Pending";

    public string ForecastNgColor
    {
        get => field;
        private set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "#94A3B8";

    public string ForecastNgBgColor
    {
        get => field;
        private set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "#1A64748B";

    public string ForecastNgBorderColor
    {
        get => field;
        private set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = "#4D64748B";

    public string ForecastTooltipText
    {
        get => field;
        private set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    internal void RefreshShiftForecastIfDue()
    {
        if (_disposed)
            return;

        long nowUtcTicks = _timeProvider.GetUtcNow().UtcTicks;
        if (nowUtcTicks - Volatile.Read(ref _lastForecastComputeUtcTicks) >= ForecastIdleRefreshIntervalTicks)
        {
            RefreshShiftForecast();
        }
    }

    internal void RefreshShiftForecast()
    {
        if (_disposed)
            return;

        DateTime localNow = _timeProvider.GetLocalNow().DateTime;
        ShiftForecastResult forecast = ShiftForecastService.Calculate(
            DisplayState.AllUnits,
            localNow,
            _tuning,
            _exportService);

        _lastShiftForecast = forecast;
        _lastForecastAllUnitsCount = DisplayState.AllUnits.Count;
        Volatile.Write(ref _lastForecastComputeUtcTicks, _timeProvider.GetUtcNow().UtcTicks);
        ApplyLocalizedForecastText(forecast);
    }

    private void RefreshLocalizedForecastFromCache()
    {
        if (_lastShiftForecast is { } cached)
        {
            ApplyLocalizedForecastText(cached);
            return;
        }

        RefreshShiftForecast();
    }

    private void ApplyLocalizedForecastText(ShiftForecastResult forecast)
    {
        string shiftLabel = _localization.Get(
            string.Equals(forecast.ShiftName, "NIGHT", StringComparison.OrdinalIgnoreCase)
                ? "Forecast_ShiftNight"
                : "Forecast_ShiftDay");

        ForecastShiftSummaryText = _localization.Format(
            "Forecast_ShiftSummaryFormat",
            shiftLabel,
            forecast.ElapsedHours,
            forecast.TotalShiftHours);

        double roundedRate = Math.Round(forecast.CurrentRatePerHour, MidpointRounding.AwayFromZero);
        double roundedRecentRate = Math.Round(forecast.RecentRatePerHour, MidpointRounding.AwayFromZero);
        double roundedReqMin = Math.Round(forecast.RequiredRateForMin, MidpointRounding.AwayFromZero);
        double roundedReqMax = Math.Round(forecast.RequiredRateForMax, MidpointRounding.AwayFromZero);

        ForecastActualPaceText = _localization.Format(
            "Forecast_ActualPaceFormat",
            forecast.ActualTotal,
            roundedRate);

        if (forecast.VolumeVerdict == ShiftForecastVolumeVerdict.Pending)
        {
            ForecastOutputValueText = _localization.Get("Forecast_PendingValue");
            ForecastOutputBadgeText = _localization.Format("Forecast_VerdictWarmupFormat", forecast.WarmupRemainingMinutes);
            ForecastOutputColor = "#94A3B8";
            ForecastOutputBgColor = "#1A64748B";
            ForecastOutputBorderColor = "#4D64748B";
        }
        else
        {
            ForecastOutputValueText = _localization.Format("Forecast_ProjectedOutputFormat", forecast.ProjectedEndTotal);
            switch (forecast.VolumeVerdict)
            {
                case ShiftForecastVolumeVerdict.MeetsOrExceedsMax:
                    ForecastOutputBadgeText = _localization.Format("Forecast_VerdictMeetsMaxFormat", forecast.ShiftTargetMax);
                    ForecastOutputColor = "#34D399";
                    ForecastOutputBgColor = "#2610B981";
                    ForecastOutputBorderColor = "#6610B981";
                    break;
                case ShiftForecastVolumeVerdict.WithinTargetBand:
                    ForecastOutputBadgeText = _localization.Format("Forecast_VerdictWithinBandFormat", forecast.ShiftTargetMin, forecast.ShiftTargetMax);
                    ForecastOutputColor = "#38BDF8";
                    ForecastOutputBgColor = "#263B82F6";
                    ForecastOutputBorderColor = "#663B82F6";
                    break;
                default:
                    ForecastOutputBadgeText = _localization.Format("Forecast_VerdictBelowMinFormat", forecast.ShiftTargetMin);
                    ForecastOutputColor = "#F87171";
                    ForecastOutputBgColor = "#26EF4444";
                    ForecastOutputBorderColor = "#66EF4444";
                    break;
            }
        }

        if (forecast.NgVerdict == ShiftForecastNgVerdict.Pending)
        {
            ForecastNgValueText = _localization.Get("Forecast_PendingValue");
            ForecastNgBadgeText = forecast.IsWarmingUp
                ? _localization.Format("Forecast_VerdictWarmupFormat", forecast.WarmupRemainingMinutes)
                : _localization.Get("Forecast_NgPending");
            ForecastNgColor = "#94A3B8";
            ForecastNgBgColor = "#1A64748B";
            ForecastNgBorderColor = "#4D64748B";
        }
        else
        {
            ForecastNgValueText = _localization.Format("Forecast_ProjectedNgFormat", forecast.ProjectedNgRatePercent);
            switch (forecast.NgVerdict)
            {
                case ShiftForecastNgVerdict.Critical:
                    ForecastNgBadgeText = _localization.Get("Kpi_AlertCritical");
                    ForecastNgColor = "#F87171";
                    ForecastNgBgColor = "#26EF4444";
                    ForecastNgBorderColor = "#66EF4444";
                    break;
                case ShiftForecastNgVerdict.Warning:
                    ForecastNgBadgeText = _localization.Get("Kpi_AlertWarning");
                    ForecastNgColor = "#FBBF24";
                    ForecastNgBgColor = "#26F59E0B";
                    ForecastNgBorderColor = "#66F59E0B";
                    break;
                default:
                    ForecastNgBadgeText = _localization.Get("Kpi_AlertNormal");
                    ForecastNgColor = "#34D399";
                    ForecastNgBgColor = "#2610B981";
                    ForecastNgBorderColor = "#6610B981";
                    break;
            }
        }

        string windowText = string.Format(
            CultureInfo.InvariantCulture,
            "{0:HH:mm}–{1:HH:mm}",
            forecast.ShiftStart,
            forecast.ShiftEnd);

        ForecastTooltipText = _localization.Format(
            "Forecast_TooltipFormat",
            shiftLabel,
            windowText,
            forecast.ElapsedHours,
            forecast.RemainingHours,
            forecast.ActualTotal,
            roundedRate,
            roundedRecentRate,
            forecast.ShiftTargetMin,
            forecast.ShiftTargetMax,
            roundedReqMin,
            roundedReqMax,
            forecast.CurrentNgRatePercent,
            forecast.RecentNgRatePercent,
            forecast.RecentSampleCount);
    }
}
