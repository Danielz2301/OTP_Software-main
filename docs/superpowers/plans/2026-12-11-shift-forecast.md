# Simple End-of-Shift Forecast (`Live Shift Forecast`) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans (or superpowers:subagent-driven-development) to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Add a real-time end-of-shift forecast strip under the 5 KPI cards in `MainWindow` estimating final shift panel volume (against the combined 2-machine target `2,700–3,500`) and projected NG%, while synchronizing shift target defaults (`3,500` per shift) across KPI Card 1 and reports.

**Architecture:** Synchronize configurable `ShiftTargetMin` (`2700`) / `ShiftTargetMax` (`3500`) bounds in `TuningOptions` across Core/KPI/Reports, add a pure calculation engine `ShiftForecastService` in `OTPSoftware.Core` reusing `IExportService.GetShiftWindow`, wire localized forecast state and a 30-second idle decay refresh into `MainViewModel.Forecast.cs`, and render a compact strip `bdrShiftForecast` inside `MainWindow.xaml` Row 1.

**Tech Stack:** .NET 10 (`net10.0` / `net10.0-windows`), WPF MVVM (`C# 14 field`), Dark Industrial palette (`App.xaml`), xUnit (`OTPSoftware.Tests`), zero new NuGet packages.

**Spec:** [docs/superpowers/specs/2026-12-11-shift-forecast-design.md](file:///c:/Users/s7828/Documents/OTP_Software-main/docs/superpowers/specs/2026-12-11-shift-forecast-design.md)

## Global Constraints
- Zero new NuGet packages; reuse existing `IExportService.GetShiftWindow`, `TimeProvider`, `HexToFrozenBrushConverter`, and `TabularTextStyle`.
- Target range `2,700–3,500` applies to the combined production of both active machines (`MMAPI120 + MMAPI110`); replace legacy `15,000` shift / `30,000` daily hardcoded defaults with `_tuning.ShiftTargetMax` / `_tuning.ShiftTargetMax * 2`.
- Forecast slices `DisplayState.AllUnits` strictly within the current running shift window `[ShiftWindow.StartTime, ShiftWindow.EndTime]`, completely isolated from Stage-2/Stage-3 UI filters (`Only Machine`, `PMNT`, `NG Only`, `Today`).
- Warmup guard (`elapsed < 15.0 min` and `remaining > 0`): set `IsWarmingUp = true` and `Pending` (`#94A3B8`) for both `VolumeVerdict` and `NgVerdict` without extrapolating tiny early samples.
- When `elapsed >= 15.0 min` and `ActualTotal == 0`: `ProjectedEndTotal = 0` (`BelowMin` `#F87171`), `NgVerdict = Pending` (`#94A3B8`, UI shows `--`).
- Exact key and format-placeholder parity across `Strings.en.xaml`, `Strings.vi.xaml`, and `Strings.zh.xaml`.
- Strict TDD per task: write failing RED test, run and observe failure, implement minimal GREEN code, verify GREEN pass.
- Offline build & test workflow: build with `dotnet build OTPSoftware.sln --no-restore --disable-build-servers -m:1 --nologo` and run tests with `dotnet test tests\OTPSoftware.Tests\OTPSoftware.Tests.csproj --no-build --disable-build-servers ...`.

## Review Focus
- Cross-midnight Night shift (`20:30–08:30`, e.g. evaluated at `02:30`) with 15-day multi-shift units in RAM must include `[prevDay 20:30 .. curDay 02:30]` and exclude prior Day/yesterday units without shifting dates.
- Applying UI filters (`SelectedSourceIndex` = single machine, `SelectedStatusIndex` = NG Only, `SearchPmnt`, `Today`) changes KPI Cards 1–5 (`ScopeUnits`) but leaves `MainViewModel` forecast properties unchanged and anchored to the live 2-machine shift; `DisplayState.Clear()` resets forecast to empty.
- Early-shift warmup (`< 15` minutes elapsed, even with e.g. 1/1 NG = `100%`) must stay `IsWarmingUp == true` with `VolumeVerdict.Pending` and `NgVerdict.Pending`.
- Post-warmup zero production (`>= 15` min elapsed, `0` panels) yields `ProjectedEndTotal == 0` (`BelowMin`) with `NgVerdict == Pending`; exact shift-end boundary (`remainingHours == 0`) yields `ProjectedEndTotal == ActualTotal` without division-by-zero.
- Idle realtime poll ticks (`hasNewUnits == false`) advancing `FakeTimeProvider` by `>= 30s` recalculate pace downward, and reversed JSON bounds (`shiftTargetMin = 4000, shiftTargetMax = 2000`) clamp safely (`ShiftTargetMax >= ShiftTargetMin`).

---

### Task 1: Configurable Shift Targets (`2,700–3,500`) & Core Target Synchronization

**Files:**
- Modify: `src/OTPSoftware.Core/Models/ConfigurationModels.cs:104-246`
- Modify: `src/OTPSoftware.Core/Models/ShiftReportModels.cs:64-72`
- Modify: `src/OTPSoftware.App/ViewModels/MainViewModel.Filtering.cs:1581-1595`
- Modify: `src/OTPSoftware.App/ViewModels/MainViewModel.Reports.cs:15-25,382-498`
- Modify: `tests/OTPSoftware.Tests/SettingsTuningAndBrushP3Tests.cs`
- Modify: `tests/OTPSoftware.Tests/KpiAndHourlyTrendP1Tests.cs:185-197`
- Modify: `tests/OTPSoftware.Tests/ShiftFilterAndMainUiP3Tests.cs:475-483`

**Interfaces:**
- Produces:
  - `TuningOptions.ShiftTargetMin` (`int`, default `2700`, clamped `[100, 1_000_000]`)
  - `TuningOptions.ShiftTargetMax` (`int`, default `3500`, clamped `[ShiftTargetMin, 1_000_000]`)
  - `ShiftReportRequest.ShiftTarget` default `3_500`
  - KPI Card 1 (`ShiftTargetText`) and `MainViewModel.Reports` driven by `_tuning.ShiftTargetMax` (`3,500` shift / `7,000` daily)

- [ ] **Step 1: Add RED assertions in `SettingsTuningAndBrushP3Tests.cs` and update `15,000` target expectations in `KpiAndHourlyTrendP1Tests.cs` / `ShiftFilterAndMainUiP3Tests.cs`**
  - In `SettingsTuningAndBrushP3Tests.cs`, assert default `new TuningOptions()` has `ShiftTargetMin == 2700` and `ShiftTargetMax == 3500`; `ClampToSafeBounds()` clamps `ShiftTargetMin` below `100` to `100`, above `1_000_000` to `1_000_000`, and raises `ShiftTargetMax` to `ShiftTargetMin` when `ShiftTargetMax < ShiftTargetMin`; `SettingsService.LoadSettings` preserves `2700`/`3500` when omitted from `settings.json` and parses custom values when supplied.
  - Update `KpiAndHourlyTrendP1Tests.cs:194` expected string from `"Target: 100 / 15,000 (0.7%)"` to `"Target: 100 / 3,500 (2.9%)"` and `ShiftFilterAndMainUiP3Tests.cs:480` from `"0 / 15,000"` to `"0 / 3,500"`.

- [ ] **Step 2: Build and run targeted tests to observe RED failure**
  - Run: `dotnet build OTPSoftware.sln --no-restore --disable-build-servers -m:1 --nologo`
  - Expected: Compile error on missing `TuningOptions.ShiftTargetMin`/`ShiftTargetMax` (or failing assertions).

- [ ] **Step 3: Implement `ShiftTargetMin`/`ShiftTargetMax` in `TuningOptions` and synchronize target usage in `ShiftReportRequest`, `MainViewModel.Filtering.cs`, and `MainViewModel.Reports.cs`**
  - Add constants `DefaultShiftTargetMin = 2700` and `DefaultShiftTargetMax = 3500` in `TuningOptions`, add parameters to `[JsonConstructor]`, properties with initializers, and clamping in `ClampToSafeBounds()`.
  - Update `ShiftReportRequest.ShiftTarget` default initializer to `3_500`.
  - Update `MainViewModel.Filtering.cs` `ApplyLocalizedKpiText` to compute target from `Math.Max(1, _tuning.ShiftTargetMax)` and `MainViewModel.Reports.cs` to compute shift target from `Math.Max(1, _tuning.ShiftTargetMax)` and daily target from `shiftTarget * 2`.

- [ ] **Step 4: Build and run targeted tests to verify Task 1 GREEN**
  - Run: `dotnet build OTPSoftware.sln --no-restore --disable-build-servers -m:1 --nologo`
  - Run: `dotnet test tests\OTPSoftware.Tests\OTPSoftware.Tests.csproj --no-build --disable-build-servers --filter "FullyQualifiedName~SettingsTuningAndBrushP3Tests|FullyQualifiedName~KpiAndHourlyTrendP1Tests|FullyQualifiedName~ShiftFilterAndMainUiP3Tests|FullyQualifiedName~ShiftReportServiceTests" --verbosity minimal`
  - Expected: Build succeeds with 0 errors/warnings; all filtered tests pass.

---

### Task 2: Core Forecast Models & Calculation Engine (`ShiftForecastService`)

**Files:**
- Create: `src/OTPSoftware.Core/Models/ShiftForecastModels.cs`
- Create: `src/OTPSoftware.Core/Services/ShiftForecastService.cs`
- Create: `tests/OTPSoftware.Tests/ShiftForecastTests.cs`

**Interfaces:**
- Consumes: `TuningOptions`, `IExportService.GetShiftWindow`, `UnitRecord`, `ShiftWindow`
- Produces:
  - `ShiftForecastVolumeVerdict` enum (`Pending`, `BelowMin`, `WithinTargetBand`, `MeetsOrExceedsMax`)
  - `ShiftForecastNgVerdict` enum (`Pending`, `Normal`, `Warning`, `Critical`)
  - `ShiftForecastResult` sealed record (with `Empty` factory method `Empty(ShiftWindow, int targetMin, int targetMax)`)
  - `ShiftForecastService.Calculate(IReadOnlyList<UnitRecord>? units, DateTime localNow, TuningOptions tuning, IExportService exportService) -> ShiftForecastResult`

- [ ] **Step 1: Scaffold minimal `ShiftForecastModels.cs` + `NotImplementedException` stub in `ShiftForecastService.cs` and write failing RED unit tests in `tests/OTPSoftware.Tests/ShiftForecastTests.cs`**
  - Test `Calculate_EarlyShiftWarmup_ReturnsPendingAndDoesNotExtrapolateWildly`: 10 min elapsed (`08:40`), 50 panels with 10 NG -> `IsWarmingUp == true`, `VolumeVerdict == Pending`, `NgVerdict == Pending`, `ActualTotal == 50`, `WarmupRemainingMinutes == 5`.
  - Test `Calculate_AfterWarmupZeroPanels_FlagsBelowMinWithPendingNg`: 60 min elapsed (`09:30`), 0 panels -> `IsWarmingUp == false`, `ProjectedEndTotal == 0`, `VolumeVerdict == BelowMin`, `NgVerdict == Pending`.
  - Test `Calculate_SteadyPace_ClassifiesBelowMinWithinBandAndMeetsMax`: verify `< 2700` -> `BelowMin`, `2700..3499` -> `WithinTargetBand`, `>= 3500` -> `MeetsOrExceedsMax`, plus `RequiredRateForMin` and `RequiredRateForMax`.
  - Test `Calculate_Recent60MinNgSpike_AdjustsProjectedNgEarly_WithSmallSampleFallback`: first 3h have `750` panels / `7` NG (`0.93%`), last 60m have `250` panels / `20` NG (`8.0%`) -> cumulative NG is `2.70%` (`Warning`), while `ProjectedNgRatePercent` projects `~6.7%` (`Critical >= 5.0%`); also assert when last 60m has only `19` panels (`< 20`), `ProjectedNgRatePercent` falls back cleanly to shift cumulative NG%.
  - Test `Calculate_CrossMidnightNightShiftAndMultiDayUnits_IsolatesActiveShiftOnly` & `Calculate_ShiftBoundaryEnd_UsesActualWithoutDivisionByZero`: verify Night shift at `2026-12-12 02:30` ignores Day/older units and handles exact `remainingHours == 0` and null unit/timestamp entries.

- [ ] **Step 2: Build and run `ShiftForecastTests` to confirm RED failure**
  - Run: `dotnet build OTPSoftware.sln --no-restore --disable-build-servers -m:1 --nologo`
  - Run: `dotnet test tests\OTPSoftware.Tests\OTPSoftware.Tests.csproj --no-build --disable-build-servers --filter "FullyQualifiedName~ShiftForecastTests" --verbosity minimal`
  - Expected: Tests fail with `NotImplementedException`.

- [ ] **Step 3: Implement `ShiftForecastService.Calculate` in `src/OTPSoftware.Core/Services/ShiftForecastService.cs`**
  - Compute shift window via `exportService.GetShiftWindow(localNow, ...)`; single-pass scan over `units` counting `actualTotal`, `actualNg`, `recentTotal`, `recentNg` within `[shiftWin.StartTime, shiftWin.EndTime]`; apply 15-min warmup rule, shift-average extrapolation, recent-60m (`>= 20` samples) weighted NG projection, and required remaining pace metrics.

- [ ] **Step 4: Build and run `ShiftForecastTests` to verify Task 2 GREEN**
  - Run: `dotnet build OTPSoftware.sln --no-restore --disable-build-servers -m:1 --nologo`
  - Run: `dotnet test tests\OTPSoftware.Tests\OTPSoftware.Tests.csproj --no-build --disable-build-servers --filter "FullyQualifiedName~ShiftForecastTests" --verbosity minimal`
  - Expected: All Task 2 unit tests pass.

---

### Task 3: `MainViewModel.Forecast` Wiring, 30s Idle Decay & Localization Parity

**Files:**
- Create: `src/OTPSoftware.App/ViewModels/MainViewModel.Forecast.cs`
- Modify: `src/OTPSoftware.App/ViewModels/MainViewModel.cs`
- Modify: `src/OTPSoftware.App/ViewModels/MainViewModel.Filtering.cs`
- Modify: `src/OTPSoftware.App/ViewModels/MainViewModel.Polling.cs`
- Modify: `src/OTPSoftware.App/Resources/Languages/Strings.en.xaml`
- Modify: `src/OTPSoftware.App/Resources/Languages/Strings.vi.xaml`
- Modify: `src/OTPSoftware.App/Resources/Languages/Strings.zh.xaml`
- Modify: `tests/OTPSoftware.Tests/ShiftForecastTests.cs`

**Interfaces:**
- Consumes: `ShiftForecastService`, `ShiftForecastResult`, `MainViewModel._timeProvider`, `_exportService`, `_tuning`, `_localization`, `DisplayState.AllUnits`
- Produces:
  - Bindable properties on `MainViewModel`: `ForecastShiftSummaryText`, `ForecastActualPaceText`, `ForecastOutputValueText`, `ForecastOutputBadgeText`, `ForecastOutputColor`, `ForecastOutputBgColor`, `ForecastOutputBorderColor`, `ForecastNgValueText`, `ForecastNgBadgeText`, `ForecastNgColor`, `ForecastNgBgColor`, `ForecastNgBorderColor`, `ForecastTooltipText`
  - Localized `Forecast_*` keys identically parameterized across EN/VI/ZH resource dictionaries
  - `RefreshShiftForecastIfDue()` invoked on idle realtime poll every `>= 30s` and immediate refresh on `ApplyComputedMetrics`, `OnDisplayStateCleared`, `InitializeMachinesAndUserState`, and `RefreshLocalizedPropertiesOnLanguageChange`

- [ ] **Step 1: Add stub `MainViewModel` forecast properties/methods or write failing RED tests in `ShiftForecastTests.cs` covering ViewModel behavior and EN/VI/ZH localization**
  - Test `MainViewModel_Forecast_RemainsAnchoredToLiveShiftUnderStageFilters_AndResetsOnClear`: seed multi-day multi-machine units (`MMAPI120` + `MMAPI110`), apply `SelectedStatusIndex = 1` (`NG Only`), `SelectedSourceIndex = 1` (`Only M1`), and `SearchPmnt` — assert KPI `TotalItemsText` changes with filter while `ForecastOutputValueText` stays anchored to combined live shift units; call `DisplayState.Clear()` and verify reset.
  - Test `MainViewModel_Forecast_LanguageSwitchReformatsWithoutRecompute_AndIdlePollRefreshesAfter30s`: switch `en` -> `vi` -> `zh` asserting localized badge text changes; advance `MutableLocalTimeProvider` by `30s` and call `CompleteRealtimePoll` with 0 new units, verifying `ForecastActualPaceText` / `ForecastOutputValueText` updates with elapsed time.

- [ ] **Step 2: Add matching `Forecast_*` keys in `Strings.{en,vi,zh}.xaml` and run RED test + `LocalizationAndCommandsP3Tests`**
  - Verify fail on missing/unimplemented forecast updates in `MainViewModel`, while verifying `LocalizationAndCommandsP3Tests` catches any placeholder mismatch cleanly.

- [ ] **Step 3: Implement `MainViewModel.Forecast.cs` and hook lifecycle in `MainViewModel.cs`, `MainViewModel.Filtering.cs`, and `MainViewModel.Polling.cs`**
  - Implement localized badge & tooltip formatting (`Forecast_*` strings), semantic colors (`#34D399` / `#38BDF8` / `#F87171` / `#FBBF24` / `#94A3B8` + subtle tinted bg/border), 30s `_timeProvider.GetUtcNow().UtcTicks` throttle gate in `ProcessRealtimeBatch`, and clean language reformatting from `_lastShiftForecast`.

- [ ] **Step 4: Build and run `ShiftForecastTests` + `LocalizationAndCommandsP3Tests` to verify Task 3 GREEN**
  - Run: `dotnet build OTPSoftware.sln --no-restore --disable-build-servers -m:1 --nologo`
  - Run: `dotnet test tests\OTPSoftware.Tests\OTPSoftware.Tests.csproj --no-build --disable-build-servers --filter "FullyQualifiedName~ShiftForecastTests|FullyQualifiedName~LocalizationAndCommandsP3Tests" --verbosity minimal`
  - Expected: All tests pass, including 100% EN/VI/ZH key & placeholder parity.

---

### Task 4: Compact Forecast Strip in `MainWindow.xaml` & Full Regression Verification

**Files:**
- Modify: `src/OTPSoftware.App/MainWindow.xaml:610-1058`
- Modify: `tests/OTPSoftware.Tests/ShiftForecastTests.cs`

**Interfaces:**
- Consumes: `MainViewModel.Forecast*` bindable properties, `HexToFrozenBrushConverter`, `TabularTextStyle`, `IconClockGeometry` / vector icon resources from `App.xaml`
- Produces: `bdrShiftForecast` compact live forecast banner directly beneath the 5 KPI cards inside `Grid.Row="1"` of `MainWindow.xaml`

- [ ] **Step 1: Add STA UI verification test in `ShiftForecastTests.cs` checking `MainWindow` hosts `bdrShiftForecast` with active bindings and non-empty text**
  - Instantiate `MainWindow` inside `WpfStaTestHelper.RunAsync` attached to a `MainViewModel` (`enableHistoryPersistence: false`), invoke `ApplyTemplate()`/`UpdateLayout()`, verify `FindName("bdrShiftForecast")` exists cleanly and displays updated text when shift units load.

- [ ] **Step 2: Run `ShiftForecastTests` to verify RED failure before editing `MainWindow.xaml`**

- [ ] **Step 3: Add `bdrShiftForecast` strip inside `<StackPanel Grid.Row="1" Margin="0,0,0,8">` in `src/OTPSoftware.App/MainWindow.xaml`**
  - Keep the existing 5 KPI `<Grid Margin="0,0,0,6">` layout and `Grid.Row="2..5"` definitions unchanged.
  - Render shift badge + elapsed progress, actual count & run rate, projected end-of-shift volume + target status pill (`2,700–3,500`), and projected NG% + status pill, with comprehensive `ToolTip="{Binding ForecastTooltipText}"`.

- [ ] **Step 4: Build full solution, run full test suite, and run `--validate-startup` smoke check**
  - Run: `dotnet build OTPSoftware.sln --no-restore --disable-build-servers -m:1 --nologo`
  - Run: `dotnet test tests\OTPSoftware.Tests\OTPSoftware.Tests.csproj --no-build --disable-build-servers --verbosity minimal`
  - Run: `dotnet run --project src/OTPSoftware.App/OTPSoftware.App.csproj --no-build -c Debug -- --validate-startup`
  - Expected: Build `0 warnings, 0 errors`; `100%` of tests pass (`0 failed, 0 skipped`); stdout contains `STARTUP_VALIDATION_SUCCESS` with exit code `0`.
