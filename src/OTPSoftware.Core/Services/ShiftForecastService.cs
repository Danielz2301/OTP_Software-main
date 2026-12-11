using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;

namespace OTPSoftware.Core.Services;

/// <summary>
/// Pure calculator for simple live end-of-shift production volume and NG% forecasts.
/// </summary>
public static class ShiftForecastService
{
    public const double WarmupMinutes = 15.0;
    public const double RecentWindowMinutes = 60.0;
    public const int RecentNgMinSamples = 20;
    public const double WarningNgRatePercent = 2.0;
    public const double CriticalNgRatePercent = 5.0;
    private const double MinHoursEpsilon = 1e-4;

    public static ShiftForecastResult Calculate(
        IReadOnlyList<UnitRecord>? units,
        DateTime localNow,
        TuningOptions? tuning = null,
        IExportService? exportService = null)
    {
        TuningOptions effectiveTuning = (tuning ?? new TuningOptions()).ClampToSafeBounds();
        IExportService shiftResolver = exportService ?? new ExportService();

        ShiftWindow shiftWin = shiftResolver.GetShiftWindow(
            localNow,
            effectiveTuning.DayShiftStartHour,
            effectiveTuning.DayShiftStartMinute,
            effectiveTuning.NightShiftStartHour,
            effectiveTuning.NightShiftStartMinute);

        DateTime shiftEndExclusive = shiftWin.EndTime.AddTicks(1);
        TimeSpan shiftDuration = shiftEndExclusive - shiftWin.StartTime;
        double totalShiftHours = Math.Max(0.0, shiftDuration.TotalHours);

        TimeSpan elapsed = localNow <= shiftWin.StartTime
            ? TimeSpan.Zero
            : (localNow >= shiftEndExclusive ? shiftDuration : localNow - shiftWin.StartTime);

        double elapsedHours = elapsed.TotalHours;
        double remainingHours = Math.Max(0.0, totalShiftHours - elapsedHours);
        double elapsedMinutes = elapsed.TotalMinutes;

        DateTime recentCutoff = localNow.AddMinutes(-RecentWindowMinutes);
        if (recentCutoff < shiftWin.StartTime)
        {
            recentCutoff = shiftWin.StartTime;
        }

        int actualTotal = 0;
        int actualNg = 0;
        int recentTotal = 0;
        int recentNg = 0;

        if (units is { Count: > 0 })
        {
            for (int i = 0; i < units.Count; i++)
            {
                UnitRecord? unit = units[i];
                if (unit?.Timestamp is not { } ts)
                    continue;

                if (ts < shiftWin.StartTime || ts > shiftWin.EndTime)
                    continue;

                actualTotal++;
                bool isNg = unit.IsNg;
                if (isNg)
                {
                    actualNg++;
                }

                if (ts >= recentCutoff)
                {
                    recentTotal++;
                    if (isNg)
                    {
                        recentNg++;
                    }
                }
            }
        }

        double currentRatePerHour = elapsedHours > MinHoursEpsilon ? actualTotal / elapsedHours : 0.0;
        double recentWindowHours = Math.Min(elapsedHours, RecentWindowMinutes / 60.0);
        double recentRatePerHour = recentWindowHours > MinHoursEpsilon ? recentTotal / recentWindowHours : 0.0;

        double currentNgRate = actualTotal > 0 ? Math.Round((actualNg * 100.0) / actualTotal, 2) : 0.0;
        double recentNgRate = recentTotal > 0 ? Math.Round((recentNg * 100.0) / recentTotal, 2) : 0.0;

        int targetMin = effectiveTuning.ShiftTargetMin;
        int targetMax = effectiveTuning.ShiftTargetMax;

        double requiredRateForMin = remainingHours > MinHoursEpsilon
            ? Math.Max(0.0, (targetMin - actualTotal) / remainingHours)
            : 0.0;
        double requiredRateForMax = remainingHours > MinHoursEpsilon
            ? Math.Max(0.0, (targetMax - actualTotal) / remainingHours)
            : 0.0;

        bool isWarmingUp = elapsedMinutes < WarmupMinutes && remainingHours > MinHoursEpsilon;
        int warmupRemainingMinutes = isWarmingUp
            ? Math.Max(1, (int)Math.Ceiling(WarmupMinutes - elapsedMinutes))
            : 0;

        if (isWarmingUp)
        {
            return new ShiftForecastResult
            {
                ShiftName = shiftWin.ShiftName,
                ShiftStart = shiftWin.StartTime,
                ShiftEnd = shiftWin.EndTime,
                TotalShiftHours = totalShiftHours,
                ElapsedHours = elapsedHours,
                RemainingHours = remainingHours,
                ActualTotal = actualTotal,
                ActualNg = actualNg,
                CurrentRatePerHour = currentRatePerHour,
                RecentRatePerHour = recentRatePerHour,
                CurrentNgRatePercent = currentNgRate,
                RecentNgRatePercent = recentNgRate,
                RecentSampleCount = recentTotal,
                IsWarmingUp = true,
                WarmupRemainingMinutes = warmupRemainingMinutes,
                ProjectedEndTotal = actualTotal,
                ProjectedNgRatePercent = currentNgRate,
                ShiftTargetMin = targetMin,
                ShiftTargetMax = targetMax,
                RequiredRateForMin = requiredRateForMin,
                RequiredRateForMax = requiredRateForMax,
                VolumeVerdict = ShiftForecastVolumeVerdict.Pending,
                NgVerdict = ShiftForecastNgVerdict.Pending
            };
        }

        int projectedEndTotal = remainingHours <= MinHoursEpsilon
            ? actualTotal
            : (int)Math.Clamp(
                Math.Round(currentRatePerHour * totalShiftHours, MidpointRounding.AwayFromZero),
                actualTotal,
                int.MaxValue);

        ShiftForecastVolumeVerdict volumeVerdict = projectedEndTotal >= targetMax
            ? ShiftForecastVolumeVerdict.MeetsOrExceedsMax
            : projectedEndTotal >= targetMin
                ? ShiftForecastVolumeVerdict.WithinTargetBand
                : ShiftForecastVolumeVerdict.BelowMin;

        double projectedNgRate;
        ShiftForecastNgVerdict ngVerdict;
        if (actualTotal == 0)
        {
            projectedNgRate = 0.0;
            ngVerdict = ShiftForecastNgVerdict.Pending;
        }
        else
        {
            int projectedRemaining = Math.Max(0, projectedEndTotal - actualTotal);
            double actualNgRatio = (double)actualNg / actualTotal;
            double futureNgRatio = recentTotal >= RecentNgMinSamples
                ? (double)recentNg / recentTotal
                : actualNgRatio;
            double rawProjectedNg = projectedEndTotal > 0
                ? ((actualNg + (projectedRemaining * futureNgRatio)) * 100.0) / projectedEndTotal
                : 0.0;
            projectedNgRate = Math.Round(Math.Clamp(rawProjectedNg, 0.0, 100.0), 2);
            ngVerdict = projectedNgRate >= CriticalNgRatePercent
                ? ShiftForecastNgVerdict.Critical
                : projectedNgRate >= WarningNgRatePercent
                    ? ShiftForecastNgVerdict.Warning
                    : ShiftForecastNgVerdict.Normal;
        }

        return new ShiftForecastResult
        {
            ShiftName = shiftWin.ShiftName,
            ShiftStart = shiftWin.StartTime,
            ShiftEnd = shiftWin.EndTime,
            TotalShiftHours = totalShiftHours,
            ElapsedHours = elapsedHours,
            RemainingHours = remainingHours,
            ActualTotal = actualTotal,
            ActualNg = actualNg,
            CurrentRatePerHour = currentRatePerHour,
            RecentRatePerHour = recentRatePerHour,
            CurrentNgRatePercent = currentNgRate,
            RecentNgRatePercent = recentNgRate,
            RecentSampleCount = recentTotal,
            IsWarmingUp = false,
            WarmupRemainingMinutes = 0,
            ProjectedEndTotal = projectedEndTotal,
            ProjectedNgRatePercent = projectedNgRate,
            ShiftTargetMin = targetMin,
            ShiftTargetMax = targetMax,
            RequiredRateForMin = requiredRateForMin,
            RequiredRateForMax = requiredRateForMax,
            VolumeVerdict = volumeVerdict,
            NgVerdict = ngVerdict
        };
    }
}
