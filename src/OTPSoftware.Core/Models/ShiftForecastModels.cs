namespace OTPSoftware.Core.Models;

/// <summary>
/// Target band classification for projected end-of-shift combined production output.
/// </summary>
public enum ShiftForecastVolumeVerdict
{
    Pending = 0,
    BelowMin = 1,
    WithinTargetBand = 2,
    MeetsOrExceedsMax = 3
}

/// <summary>
/// Projected end-of-shift defect rate classification matching plant KPI NG thresholds.
/// </summary>
public enum ShiftForecastNgVerdict
{
    Pending = 0,
    Normal = 1,
    Warning = 2,
    Critical = 3
}

/// <summary>
/// Real-time end-of-shift throughput and NG% projection for the active production shift.
/// </summary>
public sealed record ShiftForecastResult
{
    public string ShiftName { get; init; } = "DAY";
    public DateTime ShiftStart { get; init; }
    public DateTime ShiftEnd { get; init; }
    public double TotalShiftHours { get; init; } = 12.0;
    public double ElapsedHours { get; init; }
    public double RemainingHours { get; init; } = 12.0;
    public int ActualTotal { get; init; }
    public int ActualNg { get; init; }
    public double CurrentRatePerHour { get; init; }
    public double RecentRatePerHour { get; init; }
    public double CurrentNgRatePercent { get; init; }
    public double RecentNgRatePercent { get; init; }
    public int RecentSampleCount { get; init; }
    public bool IsWarmingUp { get; init; }
    public int WarmupRemainingMinutes { get; init; }
    public int ProjectedEndTotal { get; init; }
    public double ProjectedNgRatePercent { get; init; }
    public int ShiftTargetMin { get; init; } = 2700;
    public int ShiftTargetMax { get; init; } = 3500;
    public double RequiredRateForMin { get; init; }
    public double RequiredRateForMax { get; init; }
    public ShiftForecastVolumeVerdict VolumeVerdict { get; init; } = ShiftForecastVolumeVerdict.Pending;
    public ShiftForecastNgVerdict NgVerdict { get; init; } = ShiftForecastNgVerdict.Pending;

    public static ShiftForecastResult Empty(ShiftWindow window, int targetMin = 2700, int targetMax = 3500)
    {
        int safeMin = Math.Clamp(targetMin, 100, 1_000_000);
        int safeMax = Math.Clamp(targetMax, safeMin, 1_000_000);
        double totalHours = Math.Max(0.0, (window.EndTime.AddTicks(1) - window.StartTime).TotalHours);
        return new ShiftForecastResult
        {
            ShiftName = window.ShiftName,
            ShiftStart = window.StartTime,
            ShiftEnd = window.EndTime,
            TotalShiftHours = totalHours,
            ElapsedHours = 0.0,
            RemainingHours = totalHours,
            ShiftTargetMin = safeMin,
            ShiftTargetMax = safeMax,
            IsWarmingUp = true,
            WarmupRemainingMinutes = 15,
            VolumeVerdict = ShiftForecastVolumeVerdict.Pending,
            NgVerdict = ShiftForecastNgVerdict.Pending
        };
    }
}
