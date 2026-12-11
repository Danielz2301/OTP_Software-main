using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows.Media;
using OTPSoftware.App.Converters;
using OTPSoftware.App.Interfaces;
using OTPSoftware.App.Services;
using OTPSoftware.App.ViewModels;
using OTPSoftware.Core.Display;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;
using OTPSoftware.Core.Services;
using Xunit;

namespace OTPSoftware.Tests;

public sealed class SettingsTuningAndBrushP3Tests : IDisposable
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
        string dir = Path.Combine(Path.GetTempPath(), "OTP_P3_T2_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    private T Track<T>(T disposable) where T : IDisposable
    {
        _disposables.Add(disposable);
        return disposable;
    }

    private static void WriteConfigFile(string rootDir, string fileName, string content)
    {
        string configDir = Path.Combine(rootDir, "config");
        Directory.CreateDirectory(configDir);
        File.WriteAllText(Path.Combine(configDir, fileName), content, Encoding.UTF8);
    }

    [Fact]
    public void SettingsService_RejectsInvalidHexColors_AndTrimsAllMachineAndUserStateStrings()
    {
        Assert.True(SettingsService.IsValidHexColor("#abc"));
        Assert.True(SettingsService.IsValidHexColor("#8ABC"));
        Assert.True(SettingsService.IsValidHexColor("#74B9FF"));
        Assert.True(SettingsService.IsValidHexColor("#FF1B3B52"));

        Assert.False(SettingsService.IsValidHexColor(null));
        Assert.False(SettingsService.IsValidHexColor(string.Empty));
        Assert.False(SettingsService.IsValidHexColor("   "));
        Assert.False(SettingsService.IsValidHexColor("74B9FF"));
        Assert.False(SettingsService.IsValidHexColor(" #74B9FF "));
        Assert.False(SettingsService.IsValidHexColor("#12"));
        Assert.False(SettingsService.IsValidHexColor("#12345"));
        Assert.False(SettingsService.IsValidHexColor("#1234567"));
        Assert.False(SettingsService.IsValidHexColor("#GGGGGG"));
        Assert.False(SettingsService.IsValidHexColor("Red"));

        string dir = CreateTempDir();
        WriteConfigFile(dir, "settings.json", """
        {
          "machines": [
            {
              "name": "MMAPI120",
              "enabled": true,
              "color": "74B9FF",
              "bgColor": " #1B3B52 ",
              "logPath": "  C:\\Logs\\OTP_1.log  ",
              "images": [
                { "root": "  C:\\Cam  ", "code": " A1 " }
              ]
            },
            {
              "name": "EQP_CUSTOM",
              "enabled": true,
              "color": " #38BDF8 ",
              "bgColor": "#NOTHEX",
              "logPath": "  D:\\Logs\\OTP_1.log  ",
              "mesLogPath": "  D:\\Logs\\Custom_MES.log  ",
              "unloadLogPath": "  D:\\Logs\\Custom_UnLoad.log  ",
              "images": [
                { "root": "  D:\\Cam  ", "code": " B1 " }
              ]
            }
          ]
        }
        """);

        var service = new SettingsService();
        OtpSettings settings = service.LoadSettings(dir);

        MachineConfig m120 = settings.MachinesByName["MMAPI120"];
        Assert.Equal("#74B9FF", m120.Color);
        Assert.Equal("#1B3B52", m120.BgColor);
        Assert.Equal(@"C:\Logs\OTP_1.log", m120.LogPath);
        Assert.Equal(@"C:\Logs\MES_1.log", m120.MesLogPath);
        Assert.Equal(@"C:\Logs\UnLoad_1.log", m120.UnloadLogPath);
        Assert.Single(m120.Images);
        Assert.Equal(@"C:\Cam", m120.Images[0].Root);
        Assert.Equal("A1", m120.Images[0].Code);

        MachineConfig custom = settings.MachinesByName["EQP_CUSTOM"];
        Assert.Equal("#38BDF8", custom.Color);
        Assert.True(SettingsService.IsValidHexColor(custom.BgColor));
        Assert.NotEqual("#NOTHEX", custom.BgColor);
        Assert.Equal(@"D:\Logs\OTP_1.log", custom.LogPath);
        Assert.Equal(@"D:\Logs\Custom_MES.log", custom.MesLogPath);
        Assert.Equal(@"D:\Logs\Custom_UnLoad.log", custom.UnloadLogPath);

        Assert.False(string.IsNullOrWhiteSpace(settings.LoadError));
        Assert.Contains("MMAPI120.color", settings.LoadError, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("EQP_CUSTOM.bgColor", settings.LoadError, StringComparison.OrdinalIgnoreCase);

        WriteConfigFile(dir, "user-state.json", """
        {
          "selectedTab": 1,
          "autoScroll": false,
          "soundAlert": true,
          "language": "  vi  ",
          "machines": [
            {
              "name": "  MMAPI120  ",
              "logPath": "  C:\\Logs\\OTP_1.log  ",
              "mesLogPath": "  C:\\Logs\\MES_1.log  ",
              "unloadLogPath": "  C:\\Logs\\UnLoad_1.log  ",
              "enabled": true
            }
          ]
        }
        """);

        UserState loadedState = service.LoadUserState(dir);
        Assert.Equal("vi", loadedState.Language);
        Assert.Single(loadedState.Machines);
        Assert.Equal("MMAPI120", loadedState.Machines[0].Name);
        Assert.Equal(@"C:\Logs\OTP_1.log", loadedState.Machines[0].LogPath);
        Assert.Equal(@"C:\Logs\MES_1.log", loadedState.Machines[0].MesLogPath);
        Assert.Equal(@"C:\Logs\UnLoad_1.log", loadedState.Machines[0].UnloadLogPath);

        WriteConfigFile(dir, "user-state.json", """
        {
          "language": "   ",
          "machines": []
        }
        """);
        UserState blankLangState = service.LoadUserState(dir);
        Assert.Equal("en", blankLangState.Language);
    }

    [Fact]
    public void SettingsService_MesSpecsCaseInsensitiveDuplicates_PreservesValidEntriesWithWarning()
    {
        string dir = CreateTempDir();
        WriteConfigFile(dir, "settings.json", """
        {
          "mesSpecs": {
            "White_Lv": { "min": 310 },
            "white_lv": { "min": 320 },
            "cct": { "min": 5600, "max": 7800 },
            "broken": "not-an-object"
          }
        }
        """);

        var service = new SettingsService();
        OtpSettings settings = service.LoadSettings(dir);

        Assert.NotNull(settings.MesSpecs);
        Assert.Equal(2, settings.MesSpecs!.Count);
        Assert.Equal(5600d, settings.MesSpecs["cct"].Min);
        Assert.Equal(7800d, settings.MesSpecs["cct"].Max);
        Assert.Equal(320d, settings.MesSpecs["White_Lv"].Min);
        Assert.Equal(320d, settings.MesSpecs["white_lv"].Min);
        Assert.False(string.IsNullOrWhiteSpace(settings.LoadError));
        Assert.Contains("white_lv", settings.LoadError, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("broken", settings.LoadError, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SettingsService_ParsesAndClampsTuningOptions_AndMainViewModelRespectsOverride()
    {
        // Verify ClampToSafeBounds clamps all 20 fields at both lower and upper boundaries.
        var belowMin = new TuningOptions
        {
            RealtimePollMs = -5,
            FilterDebounceMs = -1,
            ImageSearchTimeoutSec = 0,
            LogHostTimeoutMs = 10,
            ImageHostTimeoutMs = 50,
            SlowServerWarnSec = 0,
            MinPlausibleYear = 1900,
            ClipboardRetries = 0,
            ClipboardRetryDelayMs = 1,
            ConsecutiveNgThreshold = 0,
            DayShiftStartHour = -2,
            DayShiftStartMinute = -1,
            NightShiftStartHour = -3,
            NightShiftStartMinute = -10,
            CameraHealthPollMs = 100,
            CameraHealthTimeoutMs = 10,
            ChartVisualThreshold = 1,
            MaxRetainedUnits = -50,
            SlidingWindowTrimBatch = 10,
            HistoryRetentionDays = 0,
            ShiftTargetMin = 10,
            ShiftTargetMax = 5
        }.ClampToSafeBounds();

        Assert.Equal(250, belowMin.RealtimePollMs);
        Assert.Equal(0, belowMin.FilterDebounceMs);
        Assert.Equal(2, belowMin.ImageSearchTimeoutSec);
        Assert.Equal(200, belowMin.LogHostTimeoutMs);
        Assert.Equal(200, belowMin.ImageHostTimeoutMs);
        Assert.Equal(1, belowMin.SlowServerWarnSec);
        Assert.Equal(1990, belowMin.MinPlausibleYear);
        Assert.Equal(1, belowMin.ClipboardRetries);
        Assert.Equal(5, belowMin.ClipboardRetryDelayMs);
        Assert.Equal(1, belowMin.ConsecutiveNgThreshold);
        Assert.Equal(0, belowMin.DayShiftStartHour);
        Assert.Equal(0, belowMin.DayShiftStartMinute);
        Assert.Equal(0, belowMin.NightShiftStartHour);
        Assert.Equal(0, belowMin.NightShiftStartMinute);
        Assert.Equal(1_000, belowMin.CameraHealthPollMs);
        Assert.Equal(100, belowMin.CameraHealthTimeoutMs);
        Assert.Equal(10, belowMin.ChartVisualThreshold);
        Assert.Equal(0, belowMin.MaxRetainedUnits);
        Assert.Equal(100, belowMin.SlidingWindowTrimBatch);
        Assert.Equal(1, belowMin.HistoryRetentionDays);
        Assert.Equal(100, belowMin.ShiftTargetMin);
        Assert.Equal(100, belowMin.ShiftTargetMax);

        var invertedTargets = new TuningOptions
        {
            ShiftTargetMin = 4_000,
            ShiftTargetMax = 2_000
        }.ClampToSafeBounds();
        Assert.Equal(4_000, invertedTargets.ShiftTargetMin);
        Assert.Equal(4_000, invertedTargets.ShiftTargetMax);

        var aboveMax = new TuningOptions
        {
            RealtimePollMs = 999_999,
            FilterDebounceMs = 99_999,
            ImageSearchTimeoutSec = 999,
            LogHostTimeoutMs = 99_999,
            ImageHostTimeoutMs = 99_999,
            SlowServerWarnSec = 999,
            MinPlausibleYear = 2999,
            ClipboardRetries = 99,
            ClipboardRetryDelayMs = 9_999,
            ConsecutiveNgThreshold = 999,
            DayShiftStartHour = 99,
            DayShiftStartMinute = 99,
            NightShiftStartHour = 99,
            NightShiftStartMinute = 99,
            CameraHealthPollMs = 999_999,
            CameraHealthTimeoutMs = 99_999,
            ChartVisualThreshold = 99_999,
            MaxRetainedUnits = 9_999_999,
            SlidingWindowTrimBatch = 999_999,
            HistoryRetentionDays = 90,
            ShiftTargetMin = 9_999_999,
            ShiftTargetMax = 9_999_999
        }.ClampToSafeBounds();

        Assert.Equal(60_000, aboveMax.RealtimePollMs);
        Assert.Equal(5_000, aboveMax.FilterDebounceMs);
        Assert.Equal(120, aboveMax.ImageSearchTimeoutSec);
        Assert.Equal(15_000, aboveMax.LogHostTimeoutMs);
        Assert.Equal(15_000, aboveMax.ImageHostTimeoutMs);
        Assert.Equal(60, aboveMax.SlowServerWarnSec);
        Assert.Equal(2100, aboveMax.MinPlausibleYear);
        Assert.Equal(20, aboveMax.ClipboardRetries);
        Assert.Equal(500, aboveMax.ClipboardRetryDelayMs);
        Assert.Equal(100, aboveMax.ConsecutiveNgThreshold);
        Assert.Equal(23, aboveMax.DayShiftStartHour);
        Assert.Equal(59, aboveMax.DayShiftStartMinute);
        Assert.Equal(23, aboveMax.NightShiftStartHour);
        Assert.Equal(59, aboveMax.NightShiftStartMinute);
        Assert.Equal(300_000, aboveMax.CameraHealthPollMs);
        Assert.Equal(10_000, aboveMax.CameraHealthTimeoutMs);
        Assert.Equal(5_000, aboveMax.ChartVisualThreshold);
        Assert.Equal(2_000_000, aboveMax.MaxRetainedUnits);
        Assert.Equal(100_000, aboveMax.SlidingWindowTrimBatch);
        Assert.Equal(15, aboveMax.HistoryRetentionDays);
        Assert.Equal(1_000_000, aboveMax.ShiftTargetMin);
        Assert.Equal(1_000_000, aboveMax.ShiftTargetMax);

        // Verify SettingsService parses and clamps "tuning" across JSON branches and preserves defaults on malformed tuning.
        string dir = CreateTempDir();
        WriteConfigFile(dir, "settings.json", """
        {
          "tuning": {
            "realtimePollMs": 10,
            "dayShiftStartHour": 99,
            "historyRetentionDays": 90,
            "consecutiveNgThreshold": 5,
            "chartVisualThreshold": 325
          }
        }
        """);

        var service = new SettingsService();
        OtpSettings settings = service.LoadSettings(dir);
        Assert.NotNull(settings.Tuning);
        Assert.Null(settings.LoadError);
        Assert.Equal(250, settings.Tuning!.RealtimePollMs);
        Assert.Equal(23, settings.Tuning.DayShiftStartHour);
        Assert.Equal(15, settings.Tuning.HistoryRetentionDays);
        Assert.Equal(5, settings.Tuning.ConsecutiveNgThreshold);
        Assert.Equal(325, settings.Tuning.ChartVisualThreshold);
        Assert.Equal(150, settings.Tuning.FilterDebounceMs);
        Assert.Equal(30, settings.Tuning.ImageSearchTimeoutSec);
        Assert.Equal(1500, settings.Tuning.LogHostTimeoutMs);
        Assert.Equal(1200, settings.Tuning.ImageHostTimeoutMs);
        Assert.Equal(5, settings.Tuning.SlowServerWarnSec);
        Assert.Equal(2000, settings.Tuning.MinPlausibleYear);
        Assert.Equal(5, settings.Tuning.ClipboardRetries);
        Assert.Equal(40, settings.Tuning.ClipboardRetryDelayMs);
        Assert.Equal(30, settings.Tuning.DayShiftStartMinute);
        Assert.Equal(20, settings.Tuning.NightShiftStartHour);
        Assert.Equal(30, settings.Tuning.NightShiftStartMinute);
        Assert.Equal(15000, settings.Tuning.CameraHealthPollMs);
        Assert.Equal(600, settings.Tuning.CameraHealthTimeoutMs);
        Assert.Equal(0, settings.Tuning.MaxRetainedUnits);
        Assert.Equal(2000, settings.Tuning.SlidingWindowTrimBatch);
        Assert.Equal(2700, settings.Tuning.ShiftTargetMin);
        Assert.Equal(3500, settings.Tuning.ShiftTargetMax);

        // Verify legacy object machines branch also propagates Tuning.
        string legacyDir = CreateTempDir();
        WriteConfigFile(legacyDir, "settings.json", """
        {
          "tuning": { "realtimePollMs": 10, "consecutiveNgThreshold": 7, "shiftTargetMin": 2900, "shiftTargetMax": 3800 },
          "machines": {
            "EQP_OBJ": { "enabled": true, "logPath": "C:\\Logs\\OTP_1.log" }
          }
        }
        """);
        OtpSettings legacySettings = service.LoadSettings(legacyDir);
        Assert.NotNull(legacySettings.Tuning);
        Assert.Equal(250, legacySettings.Tuning!.RealtimePollMs);
        Assert.Equal(7, legacySettings.Tuning.ConsecutiveNgThreshold);
        Assert.Equal(2900, legacySettings.Tuning.ShiftTargetMin);
        Assert.Equal(3800, legacySettings.Tuning.ShiftTargetMax);

        // Verify invalid machines section branch also propagates Tuning.
        string invalidMachinesDir = CreateTempDir();
        WriteConfigFile(invalidMachinesDir, "settings.json", """
        {
          "tuning": { "consecutiveNgThreshold": 12 },
          "machines": 123
        }
        """);
        OtpSettings invalidMachinesSettings = service.LoadSettings(invalidMachinesDir);
        Assert.NotNull(invalidMachinesSettings.Tuning);
        Assert.Equal(12, invalidMachinesSettings.Tuning!.ConsecutiveNgThreshold);
        Assert.False(string.IsNullOrWhiteSpace(invalidMachinesSettings.LoadError));

        // Verify malformed tuning logs warning without breaking machines/mesSpecs.
        string malformedDir = CreateTempDir();
        WriteConfigFile(malformedDir, "settings.json", """
        {
          "tuning": "invalid-string",
          "mesSpecs": { "cct": { "min": 5000 } },
          "machines": [
            { "name": "EQP_OK", "enabled": true, "logPath": "C:\\Logs\\OTP_1.log" }
          ]
        }
        """);
        OtpSettings malformedSettings = service.LoadSettings(malformedDir);
        Assert.Null(malformedSettings.Tuning);
        Assert.NotNull(malformedSettings.MesSpecs);
        Assert.Equal(5000d, malformedSettings.MesSpecs!["cct"].Min);
        Assert.True(malformedSettings.MachinesByName.ContainsKey("EQP_OK"));
        Assert.False(string.IsNullOrWhiteSpace(malformedSettings.LoadError));
        Assert.Contains("tuning", malformedSettings.LoadError, StringComparison.OrdinalIgnoreCase);

        // Verify MainViewModel resolves settings.Tuning when tuning parameter is omitted, and honors explicit tuning override.
        await WpfStaTestHelper.RunAsync(() =>
        {
            var vmFromSettings = Track(new MainViewModel(
                appRootDir: dir,
                dialogService: new StubDialogService(),
                localizationService: new LocalizationService("en"),
                enableHistoryPersistence: false));
            vmFromSettings.PersistUserStateOnClose = false;
            vmFromSettings.UiDispatcherOverride = WpfStaTestHelper.Dispatcher;

            Assert.Equal(250, vmFromSettings.Tuning.RealtimePollMs);
            Assert.Equal(23, vmFromSettings.Tuning.DayShiftStartHour);
            Assert.Equal(15, vmFromSettings.Tuning.HistoryRetentionDays);
            Assert.Equal(5, vmFromSettings.Tuning.ConsecutiveNgThreshold);
            Assert.Equal(325, vmFromSettings.Chart.ChartVisualThreshold);

            var custom = new TuningOptions
            {
                RealtimePollMs = 4321,
                ConsecutiveNgThreshold = 9,
                ChartVisualThreshold = 222
            };

            var vmWithOverride = Track(new MainViewModel(
                appRootDir: dir,
                tuning: custom,
                dialogService: new StubDialogService(),
                localizationService: new LocalizationService("en"),
                enableHistoryPersistence: false));
            vmWithOverride.PersistUserStateOnClose = false;
            vmWithOverride.UiDispatcherOverride = WpfStaTestHelper.Dispatcher;

            Assert.Same(custom, vmWithOverride.Tuning);
            Assert.Equal(4321, vmWithOverride.Tuning.RealtimePollMs);
            Assert.Equal(9, vmWithOverride.Tuning.ConsecutiveNgThreshold);
            Assert.Equal(222, vmWithOverride.Chart.ChartVisualThreshold);
        });
    }

    [Fact]
    public void SettingsService_SaveUserState_PersistsAtomicallyWithoutTempLeak()
    {
        string dir = CreateTempDir();
        var service = new SettingsService();

        var initial = new UserState
        {
            SelectedTab = 1,
            AutoScroll = false,
            SoundAlert = true,
            Language = "zh",
            Machines =
            [
                new UserMachineState("MMAPI120", @"C:\Logs\120\OTP_1.log", @"C:\Logs\120\MES_1.log", true, @"C:\Logs\120\UnLoad_1.log")
            ]
        };
        service.SaveUserState(dir, initial);

        var updated = new UserState
        {
            SelectedTab = 2,
            AutoScroll = false,
            SoundAlert = false,
            Language = "vi",
            Machines =
            [
                new UserMachineState("MMAPI120", @"C:\Logs\120\OTP_1.log", @"C:\Logs\120\MES_1.log", true, @"C:\Logs\120\UnLoad_1.log"),
                new UserMachineState("MMAPI110", @"C:\Logs\110\OTP_1.log", @"C:\Logs\110\MES_1.log", false, @"C:\Logs\110\UnLoad_1.log")
            ]
        };
        service.SaveUserState(dir, updated);

        UserState loaded = service.LoadUserState(dir);
        Assert.Equal(updated.SelectedTab, loaded.SelectedTab);
        Assert.Equal(updated.AutoScroll, loaded.AutoScroll);
        Assert.Equal(updated.SoundAlert, loaded.SoundAlert);
        Assert.Equal(updated.Language, loaded.Language);
        Assert.Equal(2, loaded.Machines.Count);
        Assert.Equal(updated.Machines[0], loaded.Machines[0]);
        Assert.Equal(updated.Machines[1], loaded.Machines[1]);

        string configDir = Path.Combine(dir, "config");
        Assert.Empty(Directory.GetFiles(configDir, "*.tmp"));
        Assert.True(File.Exists(Path.Combine(configDir, "user-state.json")));
    }

    [Fact]
    public void SettingsService_AllowsCommentsAndTrailingCommasInTuningMesSpecsAndUserState()
    {
        string dir = CreateTempDir();
        WriteConfigFile(dir, "settings.json", """
        {
          // Leading comment
          "mesSpecs": {
            "White_Lv": {
              "min": 315,
              /* trailing comma inside mesSpecs entry */
              "max": 450,
            },
          },
          "tuning": {
            // Comment inside tuning
            "realtimePollMs": 1200,
            "historyRetentionDays": 7,
            "consecutiveNgThreshold": 5,
          },
          "machines": [
            {
              "name": "MMAPI120",
              "enabled": true,
              "logPath": "C:\\Logs\\OTP_1.log",
            },
          ],
        }
        """);

        WriteConfigFile(dir, "user-state.json", """
        {
          // Operator edited state file
          "selectedTab": 0,
          "autoScroll": false,
          "soundAlert": false,
          "language": "vi",
          "machines": [
            {
              "name": "MMAPI120",
              "logPath": "C:\\Logs\\OTP_1.log",
              "enabled": false,
            },
          ],
        }
        """);

        var service = new SettingsService();
        OtpSettings settings = service.LoadSettings(dir);

        Assert.Null(settings.LoadError);
        Assert.NotNull(settings.MesSpecs);
        Assert.Equal(315d, settings.MesSpecs!["White_Lv"].Min);
        Assert.Equal(450d, settings.MesSpecs["White_Lv"].Max);
        Assert.NotNull(settings.Tuning);
        Assert.Equal(1200, settings.Tuning!.RealtimePollMs);
        Assert.Equal(7, settings.Tuning.HistoryRetentionDays);
        Assert.Equal(5, settings.Tuning.ConsecutiveNgThreshold);

        UserState userState = service.LoadUserState(dir);
        Assert.Equal("vi", userState.Language);
        Assert.False(userState.AutoScroll);
        Assert.False(userState.SoundAlert);
        Assert.Single(userState.Machines);
        Assert.False(userState.Machines[0].Enabled);
    }

    [Fact]
    public void HexToFrozenBrushConverter_CachesInvalidLiterals_AndHonorsPerCallFallback()
    {
        // Public API verification with unique key + exact "NOT_A_COLOR" literal without mutating global cache.
        Brush firstPublic = HexToFrozenBrushConverter.ConvertHexToBrush("NOT_A_COLOR", Brushes.Red);
        Assert.Same(Brushes.Red, firstPublic);

        Brush secondPublic = HexToFrozenBrushConverter.ConvertHexToBrush("NOT_A_COLOR", Brushes.Blue);
        Assert.Same(Brushes.Blue, secondPublic);

        Brush defaultTransparent = HexToFrozenBrushConverter.ConvertHexToBrush("NOT_A_COLOR", fallback: null);
        Assert.Same(Brushes.Transparent, defaultTransparent);
        Assert.True(HexToFrozenBrushConverter.CacheEntryCountForTest >= 1);

        // Parallel-safe isolated cache verification for negative-cache hit, deduplication, valid frozen brush, and bounded capacity.
        var isolatedCache = new ConcurrentDictionary<string, Brush?>(StringComparer.OrdinalIgnoreCase);

        Brush isolatedFirst = HexToFrozenBrushConverter.ConvertHexToBrush("NOT_A_COLOR", Brushes.Red, isolatedCache);
        Assert.Same(Brushes.Red, isolatedFirst);
        Assert.Single(isolatedCache);
        Assert.True(isolatedCache.TryGetValue("NOT_A_COLOR", out Brush? cachedNull));
        Assert.Null(cachedNull);

        Brush isolatedSecond = HexToFrozenBrushConverter.ConvertHexToBrush("  not_a_color  ", Brushes.Blue, isolatedCache);
        Assert.Same(Brushes.Blue, isolatedSecond);
        Assert.Single(isolatedCache);

        Brush blankResult = HexToFrozenBrushConverter.ConvertHexToBrush("   ", Brushes.Green, isolatedCache);
        Assert.Same(Brushes.Green, blankResult);
        Assert.Single(isolatedCache);

        Brush validBrush = HexToFrozenBrushConverter.ConvertHexToBrush("#74B9FF", Brushes.Red, isolatedCache);
        var solid = Assert.IsType<SolidColorBrush>(validBrush);
        Assert.True(solid.IsFrozen);
        Assert.Equal(Color.FromRgb(0x74, 0xB9, 0xFF), solid.Color);
        Assert.Equal(2, isolatedCache.Count);

        var converter = new HexToFrozenBrushConverter();
        object convertedFallback = converter.Convert("NOT_A_COLOR", typeof(Brush), Brushes.Yellow, CultureInfo.InvariantCulture);
        Assert.Same(Brushes.Yellow, convertedFallback);

        // Feeding more invalid literals than MaxCachedBrushes (512) must bound cache size instead of growing indefinitely.
        for (int i = 0; i < 600; i++)
        {
            Brush result = HexToFrozenBrushConverter.ConvertHexToBrush($"NOT_A_COLOR_{i}", Brushes.Red, isolatedCache);
            Assert.Same(Brushes.Red, result);
        }

        Assert.InRange(isolatedCache.Count, 1, 512);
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
