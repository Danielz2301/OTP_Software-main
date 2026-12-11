# PMNT Lot Containment (Approach B) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Enable filtering by multiple comma/semicolon/whitespace-separated `PMNT` jig IDs on the main search bar and one-click containment export (`Copy Panels` + unique-panel `Lot CSV`) of affected `PanelName`s.

**Architecture:** Extend `UnitFilterService` with a single shared `MatchesPmntPattern` / `ParsePmntTokens` matcher consumed identically by `IsUnitInScope` and `GuiDisplayState` (`PopulateScopeAndCounters`, `TryApplyIncremental`), add unique-panel containment grouping and formula-safe CSV export on `ExportService`, and expose `CopyFilteredPanelsCommand`, `ExportContainmentCsvCommand`, and `AddPmntToFilterCommand` in `MainViewModel` and `MainWindow.xaml`.

**Tech Stack:** .NET 10 (`net10.0` / `net10.0-windows`), WPF MVVM, xUnit (`OTPSoftware.Tests`), zero external NuGet packages.

**Spec:** [docs/superpowers/specs/2026-12-11-pmnt-lot-containment-design.md](file:///c:/Users/s7828/Documents/OTP_Software-main/docs/superpowers/specs/2026-12-11-pmnt-lot-containment-design.md)

## Global Constraints
- Zero new NuGet packages; pure BCL and existing `IExportService` / `FileIoRetryHelper` / `WriteClipboardAsync` helpers.
- Single shared PMNT matching rule across `UnitFilterService` and `GuiDisplayState` (both `BuildOffloadedSnapshot`, `RebuildCore`, and `TryApplyIncremental`).
- Exact key and placeholder parity across `Strings.en.xaml`, `Strings.vi.xaml`, and `Strings.zh.xaml`.
- CSV output MUST emit UTF-8 BOM, escape quotes, and neutralize spreadsheet formula injection (`ConvertToSafeCsvText`) using atomic `.tmp` + `FileIoRetryHelper.MoveFileWithRetry`.
- Strict TDD per task: write failing RED test, run and observe RED failure, implement minimal GREEN code, verify GREEN pass.

## Review Focus
- Separator-only input in `SearchPmnt` (`" , ; "`) must treat tokens as empty (`All pass`) identically in both `UnitFilterService` and `GuiDisplayState`, never matching literal commas or spaces.
- Duplicate `PMNT` tokens (`"PMNT1A, PMNT1A"`) and right-click `AddPmntToFilterCommand` appending an already-present PMNT must deduplicate case-insensitively without adding duplicate tokens.
- Same `PanelName` tested across multiple jigs or re-tested (`OK` then `NG`, or `NG` then `OK`) in `ShownUnits` must collapse to one containment row preserving first-seen panel order, earliest `FirstSeen`, latest `LastSeen`, distinct `Machines`/`Pmnts`, accurate `RunCount`, and `ResultSummary` (`"OK"`, `"NG"`, or `"NG -> OK"` / `"OK -> NG"` cleanly: `LatestNg ? (AnyNg && HasOk ? "OK -> NG" : "NG") : (AnyNg ? "NG -> OK" : "OK")`).
- `PanelName`, `BluName`, `Source`, `Pmnt`, `Errors`, or `AoiDefectCode` starting with formula triggers (`=`, `+`, `-`, `@`) or containing quotes/newlines must be neutralized in `Lot CSV` with UTF-8 BOM.
- Empty/whitespace `PanelName` records or zero `ShownUnits` must be skipped cleanly (`Status_LotNoPanels`) without opening `SaveFileDialog` or throwing.

---

### Task 1: Multi-PMNT Pattern Matching in Core Filtering & DisplayState

**Files:**
- Modify: `src/OTPSoftware.Core/Services/UnitFilterService.cs`
- Modify: `src/OTPSoftware.Core/Display/GuiDisplayState.cs`
- Create: `tests/OTPSoftware.Tests/PmntLotContainmentTests.cs`

**Interfaces:**
- Produces:
  - `UnitFilterService.ParsePmntTokens(string? pattern) -> string[]`
  - `UnitFilterService.MatchesPmntTokens(string? pmnt, ReadOnlySpan<string> tokens) -> bool`
  - `UnitFilterService.MatchesPmntPattern(string? pmnt, string? pattern) -> bool`

- [ ] **Step 1: Write the failing RED tests in `tests/OTPSoftware.Tests/PmntLotContainmentTests.cs`**
  - Add `MultiPmntPattern_MatchesOrSemanticsInUnitFilterAndGuiDisplayState`:
    - Assert `"PMNT101A, PMNT202B; 303A"` matches units with `"PMNT101A"`, `"PMNT202B"`, `"PMNT303A"`, excludes `"PMNT404B"`.
    - Assert separator-only `", ; "` passes all units.
    - Assert `GuiDisplayState.Update(...)`, `ComputeFilterSnapshot(...)`, and incremental `GuiDisplayState.Update(...)` append agree identically with `UnitFilterService.IsUnitInScope(...)`.

- [ ] **Step 2: Run filtered test to verify RED fail**
  - Run: `dotnet build OTPSoftware.sln --no-restore --disable-build-servers -m:1 --nologo`
  - Run: `dotnet test tests\OTPSoftware.Tests\OTPSoftware.Tests.csproj --no-build --disable-build-servers --filter "FullyQualifiedName~PmntLotContainmentTests" --verbosity minimal` (`BypassSandbox: true` if VSTest blocks in sandbox)
  - Expected: Compile error / FAIL until `UnitFilterService` / `GuiDisplayState` multi-PMNT helpers exist (write stub method throwing `NotImplementedException` if separating compile check, or fail directly on `MultiPmntPattern_MatchesOrSemanticsInUnitFilterAndGuiDisplayState` mismatch!). Actually: scaffold minimal `ParsePmntTokens`/`MatchesPmntTokens`/`MatchesPmntPattern` returning single-substring behavior or failing assertion first so test compiles and FAILS RED cleanly!

- [ ] **Step 3: Implement `UnitFilterService.ParsePmntTokens` / `MatchesPmntTokens` / `MatchesPmntPattern` and update `GuiDisplayState`**
  - Implement delimiter split (`[',', ';', ' ', '\t', '\r', '\n']`) + zero-alloc single-token fast path in `UnitFilterService.cs`.
  - Call `MatchesPmntPattern` in `UnitFilterService.IsUnitInScope`, `MatchesPmntTokens` inside `GuiDisplayState.PopulateScopeAndCounters` and `GuiDisplayState.TryApplyIncremental`.

- [ ] **Step 4: Build and run `PmntLotContainmentTests` to verify Task 1 GREEN**
  - Expected: `MultiPmntPattern_MatchesOrSemanticsInUnitFilterAndGuiDisplayState` PASS.

---

### Task 2: Unique Panel Containment Grouping & Formula-Safe CSV Export

**Files:**
- Create: `src/OTPSoftware.Core/Models/ContainmentPanelRecord.cs`
- Modify: `src/OTPSoftware.Core/Interfaces/IExportService.cs`
- Modify: `src/OTPSoftware.Core/Services/ExportService.cs`
- Modify: `tests/OTPSoftware.Tests/PmntLotContainmentTests.cs`

**Interfaces:**
- Consumes: `UnitRecord`, `IExportService.ConvertToSafeCsvText`, `FileIoRetryHelper.MoveFileWithRetry`
- Produces:
  - `ExportService.BuildContainmentPanels(IReadOnlyList<UnitRecord> units) -> IReadOnlyList<ContainmentPanelRecord>`
  - `ExportService.BuildContainmentPanelsClipboardText(IReadOnlyList<UnitRecord> units, out int uniquePanelCount) -> string`
  - `IExportService.ExportContainmentPanelsCsvAsync(IReadOnlyList<UnitRecord> units, string path, CancellationToken cancellationToken = default) -> Task` (default interface implementation calling core logic or implemented cleanly on `ExportService`)

- [ ] **Step 1: Write failing RED tests in `tests/OTPSoftware.Tests/PmntLotContainmentTests.cs`**
  - Add `ContainmentGrouping_DeduplicatesPanelsPreservingOrderAndOutcomeHistory`:
    - Panel A runs twice (`PMNT1A` NG then `PMNT2B` OK), Panel B runs once (`PMNT1A` OK), blank `PanelName` unit skipped.
    - Assert 2 unique panels (`PanelA`, `PanelB`), `PanelA.RunCount == 2`, `Pmnts == "PMNT1A, PMNT2B"`, `AnyNg == true`, `LatestNg == false`, `ResultSummary == "NG -> OK"`, and `BuildContainmentPanelsClipboardText` returns `"PanelA\r\nPanelB"` (or `Environment.NewLine`) with `uniquePanelCount == 2`.
  - Add `ExportContainmentPanelsCsvAsync_WritesUtf8BomAtomicCsvAndEscapesFormulas`:
    - Inject `=1+1`, `+TEST`, `-ERR`, `@CMD`, quotes `"A"` in unit fields.
    - Assert UTF-8 BOM (`0xEF, 0xBB, 0xBF`), escaped formulas (`'=1+1`, `'+TEST`, `'-ERR`, `'@CMD`), escaped quotes, zero `.tmp` residue.

- [ ] **Step 2: Scaffold stub methods (throwing `NotImplementedException`) -> build & verify RED fail**

- [ ] **Step 3: Implement `ContainmentPanelRecord`, `ExportService.BuildContainmentPanels`, `BuildContainmentPanelsClipboardText`, `ExportContainmentPanelsCsvAsync`**

- [ ] **Step 4: Build & run `PmntLotContainmentTests` to verify Task 2 GREEN**

---

### Task 3: ViewModel Commands, Right-Click Append, UI Buttons & EN/VI/ZH Strings

**Files:**
- Modify: `src/OTPSoftware.Core/Display/GridActions`? -> `src/OTPSoftware.App/ViewModels/GridActionsViewModel.cs`
- Modify: `src/OTPSoftware.App/ViewModels/MainViewModel.cs`
- Modify: `src/OTPSoftware.App/ViewModels/MainViewModel.Filtering.cs`
- Modify: `src/OTPSoftware.App/MainWindow.xaml`
- Modify: `src/OTPSoftware.App/Resources/Languages/Strings.en.xaml`
- Modify: `src/OTPSoftware.App/Resources/Languages/Strings.vi.xaml`
- Modify: `src/OTPSoftware.App/Resources/Languages/Strings.zh.xaml`
- Modify: `tests/OTPSoftware.Tests/PmntLotContainmentTests.cs`

**Interfaces:**
- Consumes: `ExportService.BuildContainmentPanelsClipboardText`, `IExportService.ExportContainmentPanelsCsvAsync`, `UnitFilterService.ParsePmntTokens`, `MainViewModel.WriteClipboardAsync`, `IDialogService.ShowSaveFileDialog`
- Produces:
  - `MainViewModel.AddPmntToFilterCommand` (`ICommand`)
  - `MainViewModel.CopyFilteredPanelsCommand` (`ICommand`, `internal Task<bool> CopyFilteredPanelsAsync()`)
  - `MainViewModel.ExportContainmentCsvCommand` (`ICommand`, `internal Task<bool> ExportContainmentCsvAsync(string? targetFilePath = null)`)
  - `GridActionsViewModel.AddPmntFilterHeader` (`string`)

- [ ] **Step 1: Write failing RED tests in `tests/OTPSoftware.Tests/PmntLotContainmentTests.cs`**
  - Add `MainViewModel_AddPmntToFilter_CopyPanels_AndExportContainmentCsv_WorkEndToEnd`:
    - Seed units (`PMNT1A`, `PMNT2B`, `PMNT3A`) on STA dispatcher.
    - Right-click `FilterCurrentPmntCommand` on `PMNT1A`, then `AddPmntToFilterCommand` on `PMNT2B` (and duplicate `PMNT2B`!) -> assert `SearchPmnt == "PMNT1A, PMNT2B"` and `DisplayState.ShownUnits` contains both jigs cleanly without duplicate tokens.
    - Verify `CopyFilteredPanelsAsync()` fails gracefully on empty scope (`false`), succeeds with unique panels on clipboard-stubbed or test check (wait: test clipboard or expose testable delegate? Wait: `MainViewModel` has `internal Func<string, Task<bool>>? ClipboardWriterOverride { get; set; }`? Check how existing tests test clipboard in `MainViewModel`!).
    - Verify `ExportContainmentCsvAsync()` handles `null` cancel dialog cleanly, and writes deduplicated BOM CSV to `dialog.NextSavePath`.

- [ ] **Step 2: Scaffold stub commands & localization strings -> verify RED fail**

- [ ] **Step 3: Implement ViewModel commands, `GridActionsViewModel.AddPmntFilterHeader`, `MainWindow.xaml` toolbar buttons (`btnCopyFilteredPanels`, `btnExportContainmentCsv`), `cmiAddPmntFilter`, `txtSearchPMNT` width, and EN/VI/ZH resource keys**

- [ ] **Step 4: Run full verification after final edit:**
  - `dotnet build OTPSoftware.sln --no-restore --disable-build-servers -m:1 --nologo` (0 warnings, 0 errors)
  - `dotnet test tests\OTPSoftware.Tests\OTPSoftware.Tests.csproj --no-build --disable-build-servers --verbosity minimal` (all tests pass, 0 failed, 0 skipped, including `LocalizationAndCommandsP3Tests`)
  - `dotnet run --project src/OTPSoftware.App/OTPSoftware.App.csproj --no-build -c Debug -- --validate-startup` -> `STARTUP_VALIDATION_SUCCESS`
