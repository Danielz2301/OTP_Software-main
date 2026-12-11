using System.Text.Json.Serialization;

namespace OTPSoftware.Core.Models;

/// <summary>
/// Camera SMB network share configuration for a single side (e.g. A1/A2 or B1/B2).
/// </summary>
public sealed record CameraImageConfig(
    [property: JsonPropertyName("root")] string Root,
    [property: JsonPropertyName("code")] string Code
);

/// <summary>
/// Configuration entry for a single test machine (e.g. MMAPI120, MMAPI110, or dynamic Nth machine).
/// </summary>
public sealed record MachineConfig
{
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("enabled")]
    public bool Enabled { get; init; } = true;

    [JsonPropertyName("color")]
    public string Color { get; init; } = "#74B9FF";

    [JsonPropertyName("bgColor")]
    public string BgColor { get; init; } = "#1B3B52";

    [JsonPropertyName("logPath")]
    public string LogPath { get; init; } = string.Empty;

    [JsonPropertyName("mesLogPath")]
    public string MesLogPath { get; init; } = string.Empty;

    [JsonPropertyName("unloadLogPath")]
    public string UnloadLogPath { get; init; } = string.Empty;

    [JsonPropertyName("images")]
    public IReadOnlyList<CameraImageConfig> Images { get; init; } = [];
}

/// <summary>
/// Resolved foreground and background hex colors for a machine badge.
/// </summary>
public readonly record struct MachineVisualStyle(string Foreground, string Background);

/// <summary>
/// Aggregated system configuration loaded from defaults and config/settings.json.
/// Exposes both ordered machine iteration and O(1) lookup by machine name.
/// </summary>
public sealed record OtpSettings
{
    public IReadOnlyList<MachineConfig> Machines { get; init; } = [];

    public IReadOnlyDictionary<string, MachineConfig> MachinesByName { get; init; } =
        new Dictionary<string, MachineConfig>(StringComparer.OrdinalIgnoreCase);

    [JsonPropertyName("mesSpecs")]
    public IReadOnlyDictionary<string, MesParameterSpec>? MesSpecs { get; init; }

    [JsonPropertyName("tuning")]
    public TuningOptions? Tuning { get; init; }

    public string? LoadError { get; init; }
}

/// <summary>
/// Configurable min/max specification bounds for evaluating a MES optical parameter.
/// Any omitted bound falls back to built-in optical specification defaults.
/// </summary>
public sealed record MesParameterSpec(
    [property: JsonPropertyName("min")] double? Min = null,
    [property: JsonPropertyName("max")] double? Max = null,
    [property: JsonPropertyName("spec")] string? SpecDisplay = null);

/// <summary>
/// Persisted per-machine state in config/user-state.json.
/// </summary>
public sealed record UserMachineState(
    string Name,
    string LogPath,
    string MesLogPath,
    bool Enabled,
    string UnloadLogPath = ""
);

/// <summary>
/// Persisted UI session state in config/user-state.json.
/// </summary>
public sealed record UserState
{
    public int SelectedTab { get; init; }
    public IReadOnlyList<UserMachineState> Machines { get; init; } = [];
    public bool AutoScroll { get; init; } = true;
    public bool SoundAlert { get; init; } = true;
    public string Language { get; init; } = "en";
}

/// <summary>
/// System-wide polling, timeout, and UI threshold tuning constants.
/// Mapped 1:1 from $script:Config.Tuning in OTPSoftware.psm1.
/// </summary>
public sealed record TuningOptions
{
    private const int DefaultRealtimePollMs = 2000;
    private const int DefaultFilterDebounceMs = 150;
    private const int DefaultImageSearchTimeoutSec = 30;
    private const int DefaultLogHostTimeoutMs = 1500;
    private const int DefaultImageHostTimeoutMs = 1200;
    private const int DefaultSlowServerWarnSec = 5;
    private const int DefaultMinPlausibleYear = 2000;
    private const int DefaultClipboardRetries = 5;
    private const int DefaultClipboardRetryDelayMs = 40;
    private const int DefaultConsecutiveNgThreshold = 3;
    private const int DefaultDayShiftStartHour = 8;
    private const int DefaultDayShiftStartMinute = 30;
    private const int DefaultNightShiftStartHour = 20;
    private const int DefaultNightShiftStartMinute = 30;
    private const int DefaultCameraHealthPollMs = 15000;
    private const int DefaultCameraHealthTimeoutMs = 600;
    private const int DefaultChartVisualThreshold = 150;
    private const int DefaultMaxRetainedUnits = 0;
    private const int DefaultSlidingWindowTrimBatch = 2000;
    private const int DefaultHistoryRetentionDays = 15;
    private const bool DefaultAutoReportEnabled = true;
    private const int DefaultShiftTargetMin = 2700;
    private const int DefaultShiftTargetMax = 3500;

    public TuningOptions()
    {
    }

    [JsonConstructor]
    internal TuningOptions(
        int realtimePollMs = DefaultRealtimePollMs,
        int filterDebounceMs = DefaultFilterDebounceMs,
        int imageSearchTimeoutSec = DefaultImageSearchTimeoutSec,
        int logHostTimeoutMs = DefaultLogHostTimeoutMs,
        int imageHostTimeoutMs = DefaultImageHostTimeoutMs,
        int slowServerWarnSec = DefaultSlowServerWarnSec,
        int minPlausibleYear = DefaultMinPlausibleYear,
        int clipboardRetries = DefaultClipboardRetries,
        int clipboardRetryDelayMs = DefaultClipboardRetryDelayMs,
        int consecutiveNgThreshold = DefaultConsecutiveNgThreshold,
        int dayShiftStartHour = DefaultDayShiftStartHour,
        int dayShiftStartMinute = DefaultDayShiftStartMinute,
        int nightShiftStartHour = DefaultNightShiftStartHour,
        int nightShiftStartMinute = DefaultNightShiftStartMinute,
        int cameraHealthPollMs = DefaultCameraHealthPollMs,
        int cameraHealthTimeoutMs = DefaultCameraHealthTimeoutMs,
        int chartVisualThreshold = DefaultChartVisualThreshold,
        int maxRetainedUnits = DefaultMaxRetainedUnits,
        int slidingWindowTrimBatch = DefaultSlidingWindowTrimBatch,
        int historyRetentionDays = DefaultHistoryRetentionDays,
        bool autoReportEnabled = DefaultAutoReportEnabled,
        string? autoReportDirectory = null,
        int shiftTargetMin = DefaultShiftTargetMin,
        int shiftTargetMax = DefaultShiftTargetMax)
    {
        RealtimePollMs = realtimePollMs;
        FilterDebounceMs = filterDebounceMs;
        ImageSearchTimeoutSec = imageSearchTimeoutSec;
        LogHostTimeoutMs = logHostTimeoutMs;
        ImageHostTimeoutMs = imageHostTimeoutMs;
        SlowServerWarnSec = slowServerWarnSec;
        MinPlausibleYear = minPlausibleYear;
        ClipboardRetries = clipboardRetries;
        ClipboardRetryDelayMs = clipboardRetryDelayMs;
        ConsecutiveNgThreshold = consecutiveNgThreshold;
        DayShiftStartHour = dayShiftStartHour;
        DayShiftStartMinute = dayShiftStartMinute;
        NightShiftStartHour = nightShiftStartHour;
        NightShiftStartMinute = nightShiftStartMinute;
        CameraHealthPollMs = cameraHealthPollMs;
        CameraHealthTimeoutMs = cameraHealthTimeoutMs;
        ChartVisualThreshold = chartVisualThreshold;
        MaxRetainedUnits = maxRetainedUnits;
        SlidingWindowTrimBatch = slidingWindowTrimBatch;
        HistoryRetentionDays = historyRetentionDays;
        AutoReportEnabled = autoReportEnabled;
        AutoReportDirectory = NormalizeAutoReportDirectory(autoReportDirectory);
        ShiftTargetMin = shiftTargetMin;
        ShiftTargetMax = shiftTargetMax;
    }

    public int RealtimePollMs { get; init; } = DefaultRealtimePollMs;
    public int FilterDebounceMs { get; init; } = DefaultFilterDebounceMs;
    public int ImageSearchTimeoutSec { get; init; } = DefaultImageSearchTimeoutSec;
    public int LogHostTimeoutMs { get; init; } = DefaultLogHostTimeoutMs;
    public int ImageHostTimeoutMs { get; init; } = DefaultImageHostTimeoutMs;
    public int SlowServerWarnSec { get; init; } = DefaultSlowServerWarnSec;
    public int MinPlausibleYear { get; init; } = DefaultMinPlausibleYear;
    public int ClipboardRetries { get; init; } = DefaultClipboardRetries;
    public int ClipboardRetryDelayMs { get; init; } = DefaultClipboardRetryDelayMs;
    public int ConsecutiveNgThreshold { get; init; } = DefaultConsecutiveNgThreshold;
    public int DayShiftStartHour { get; init; } = DefaultDayShiftStartHour;
    public int DayShiftStartMinute { get; init; } = DefaultDayShiftStartMinute;
    public int NightShiftStartHour { get; init; } = DefaultNightShiftStartHour;
    public int NightShiftStartMinute { get; init; } = DefaultNightShiftStartMinute;
    public int CameraHealthPollMs { get; init; } = DefaultCameraHealthPollMs;
    public int CameraHealthTimeoutMs { get; init; } = DefaultCameraHealthTimeoutMs;
    public int ChartVisualThreshold { get; init; } = DefaultChartVisualThreshold;
    public int MaxRetainedUnits { get; init; } = DefaultMaxRetainedUnits;
    public int SlidingWindowTrimBatch { get; init; } = DefaultSlidingWindowTrimBatch;
    public int HistoryRetentionDays { get; init; } = DefaultHistoryRetentionDays;
    public bool AutoReportEnabled { get; init; } = DefaultAutoReportEnabled;
    public string? AutoReportDirectory { get; init; }
    public int ShiftTargetMin { get; init; } = DefaultShiftTargetMin;
    public int ShiftTargetMax { get; init; } = DefaultShiftTargetMax;

    /// <summary>
    /// Resolves <see cref="HistoryRetentionDays"/> clamped to the supported 1..15 calendar-day window.
    /// </summary>
    public int ResolveClampedRetentionDays() => Math.Clamp(HistoryRetentionDays, 1, 15);

    /// <summary>
    /// Returns a copy with all tuning parameters clamped to safe operational bounds.
    /// </summary>
    public TuningOptions ClampToSafeBounds()
    {
        int clampedMinTarget = Math.Clamp(ShiftTargetMin, 100, 1_000_000);
        int clampedMaxTarget = Math.Clamp(ShiftTargetMax, clampedMinTarget, 1_000_000);

        return this with
        {
            RealtimePollMs = Math.Clamp(RealtimePollMs, 250, 60_000),
            FilterDebounceMs = Math.Clamp(FilterDebounceMs, 0, 5_000),
            ImageSearchTimeoutSec = Math.Clamp(ImageSearchTimeoutSec, 2, 120),
            LogHostTimeoutMs = Math.Clamp(LogHostTimeoutMs, 200, 15_000),
            ImageHostTimeoutMs = Math.Clamp(ImageHostTimeoutMs, 200, 15_000),
            SlowServerWarnSec = Math.Clamp(SlowServerWarnSec, 1, 60),
            MinPlausibleYear = Math.Clamp(MinPlausibleYear, 1990, 2100),
            ClipboardRetries = Math.Clamp(ClipboardRetries, 1, 20),
            ClipboardRetryDelayMs = Math.Clamp(ClipboardRetryDelayMs, 5, 500),
            ConsecutiveNgThreshold = Math.Clamp(ConsecutiveNgThreshold, 1, 100),
            DayShiftStartHour = Math.Clamp(DayShiftStartHour, 0, 23),
            DayShiftStartMinute = Math.Clamp(DayShiftStartMinute, 0, 59),
            NightShiftStartHour = Math.Clamp(NightShiftStartHour, 0, 23),
            NightShiftStartMinute = Math.Clamp(NightShiftStartMinute, 0, 59),
            CameraHealthPollMs = Math.Clamp(CameraHealthPollMs, 1_000, 300_000),
            CameraHealthTimeoutMs = Math.Clamp(CameraHealthTimeoutMs, 100, 10_000),
            ChartVisualThreshold = Math.Clamp(ChartVisualThreshold, 10, 5_000),
            MaxRetainedUnits = Math.Clamp(MaxRetainedUnits, 0, 2_000_000),
            SlidingWindowTrimBatch = Math.Clamp(SlidingWindowTrimBatch, 100, 100_000),
            HistoryRetentionDays = Math.Clamp(HistoryRetentionDays, 1, 15),
            AutoReportEnabled = AutoReportEnabled,
            AutoReportDirectory = NormalizeAutoReportDirectory(AutoReportDirectory),
            ShiftTargetMin = clampedMinTarget,
            ShiftTargetMax = clampedMaxTarget
        };
    }

    private static string? NormalizeAutoReportDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        string trimmed = path.Trim();
        return Helpers.SecurityPathValidator.HasUnsafePathChars(trimmed) ? null : trimmed;
    }
}

