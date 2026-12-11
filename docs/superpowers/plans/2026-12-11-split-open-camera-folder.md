# Split Open Camera Folder by Machine Side (A1/A2 & B1/B2) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking. Note: do not create git commits unless the user explicitly asks.

**Goal:** Split the single **Open Camera Folder** action into two direct 1-click choices labeled dynamically from each machine's camera codes (`A1` / `A2` for `MMAPI110`, `B1` / `B2` for `MMAPI120`) in both the main results context menu and the MES Detail dialog footer.

**Architecture:** Extract one shared helper `MainViewModel.ResolveCameraSideLabel(IReadOnlyList<CameraImageConfig>? images, int sideIndex)` in `OTPSoftware.App.ViewModels` so `GridActionsViewModel`, `MainViewModel`, and `MesDetailViewModel` resolve `A1/A2`, `B1/B2`, or `"Cam 1"/"Cam 2"` fallback uniformly. Wire `CameraTargetSide.Left` (`images[0]`) and `CameraTargetSide.Right` (`images[1]`) to two direct menu items in `MainWindow.xaml` and two side buttons in `MesDetailWindow.xaml` via an additive backward-compatible overload on `IDialogService.ShowMesDetailDialog`.

**Tech Stack:** C# 14 / .NET 10 WPF (`net10.0-windows`), `OTPSoftware.Core`, `OTPSoftware.App`, xUnit (`OTPSoftware.Tests`), `Strings.{en,vi,zh}.xaml`.

**Spec:** [2026-12-11-split-open-camera-folder-design.md](file:///c:/Users/s7828/Documents/OTP_Software-main/docs/superpowers/specs/2026-12-11-split-open-camera-folder-design.md)

## Global Constraints

- Offline build environment: always build with `dotnet build OTPSoftware.sln --no-restore --disable-build-servers -m:1 --nologo` (`0` warnings, `0` errors) and add zero new NuGet packages.
- Side labels MUST be driven dynamically from `MachineConfig.Images[0].Code` and `MachineConfig.Images[1].Code` (`A1`/`A2` for `MMAPI110`, `B1`/`B2` for `MMAPI120`, `"Cam 1"` / `"Cam 2"` when empty/whitespace); never hardcode machine-name-to-A/B mappings.
- `Strings.en.xaml`, `Strings.vi.xaml`, and `Strings.zh.xaml` MUST remain 100% key- and format-placeholder-synchronized (enforced by `KpiAndHourlyTrendP1Tests.LocalizationDictionaries_EnViZh_Stay100PercentKeySynced`).
- Preserve backward compatibility for `MainViewModel.OpenPanelImagesForRowAsync`, `MainViewModel.OpenPanelImagesAsync`, existing `IDialogService.ShowMesDetailDialog` signatures, and `MesDetailViewModel.OpenImageFolderCommand` / `CanOpenImageFolder`.
- All side-button triggers in `MesDetailViewModel` MUST share the single `_isOpeningImageFolderGuard` concurrency lock and cancel cleanly via `_windowCts` on `Dispose()`.

## Review Focus

1. **Single-camera machine or `CameraLogPath`-only row (no right camera):** When `settings[source].Images` has `< 2` cameras (`Count == 1` or `0`), right-clicking MUST collapse `cmiOpenImagesRight` (`IsOpenImagesRightVisible == false`) while keeping `cmiOpenImagesLeft` properly labeled/enabled, and `MesDetailWindow` MUST fall back to its single `OpenImageFolderCommand` button (`HasSplitImageButtons == false`) -> tested in Task 1 & Task 2.
2. **Whitespace/empty `CameraImageConfig.Code` in `config/settings.json`:** When `Images[0].Code` or `Images[1].Code` is empty or whitespace, headers/buttons MUST display `"Cam 1"` / `"Cam 2"` cleanly without broken colons/blanks -> tested in Task 1 & Task 2.
3. **Side isolation against wrong-side `CameraLogPath`:** Clicking `OpenLeftImageFolderCommand` (`A1`/`B1`) or `OpenRightImageFolderCommand` (`A2`/`B2`) on a panel whose `UnLoad_1.log` `CameraLogPath` belongs to the opposite side MUST still open the requested side's folder and report side-tagged status (`{source} - {code}`) -> tested in Task 1 & Task 2.
4. **Cross-side re-entrancy lock & disposal in `MesDetailViewModel`:** Starting `OpenLeftImageFolderCommand` MUST disable `OpenRightImageFolderCommand` too while in flight, block re-entry across both commands, cancel the active token on `Dispose()`, and refresh `CanExecuteChanged` on all three commands (`OpenImageFolderCommand`, `OpenLeftImageFolderCommand`, `OpenRightImageFolderCommand`) -> tested in Task 2.
5. **Live language switch (`EN` -> `VI` -> `ZH`) & PanelName updates:** Changing language via `LocalizationService.SetLanguage(...)` MUST immediately re-localize both context menu headers (`GridActionsViewModel.RefreshLocalization`) and MES Detail button/tooltip labels (`MesDetailViewModel.RefreshLocalization`) -> tested in Task 1 & Task 2.

---

## File Structure

- Modify: `src/OTPSoftware.App/Resources/Languages/Strings.en.xaml` — add `Menu_OpenImageFolderSideFormat`, `MesDetail_OpenSideImageFolderBtnFormat`, `MesDetail_OpenSideImageFolderTooltipFormat`.
- Modify: `src/OTPSoftware.App/Resources/Languages/Strings.vi.xaml` — synced Vietnamese translations for the 3 keys.
- Modify: `src/OTPSoftware.App/Resources/Languages/Strings.zh.xaml` — synced Chinese translations for the 3 keys.
- Modify: `src/OTPSoftware.App/ViewModels/MainViewModel.cs` — add `ResolveCameraSideLabel(...)`, `OpenImagesLeftCommand`, `OpenImagesRightCommand` (remove unused `OpenImagesBothCommand`), pass side-tagged source context in `OpenPanelImagesForRowAsync` when `targetSide` is `Left`/`Right`, and forward `openImageFolderSideWithFeedbackAsync` in `OpenMesDetailDialogForItem`.
- Modify: `src/OTPSoftware.App/ViewModels/GridActionsViewModel.cs` — replace `OpenImagesBothHeader` / `IsOpenImagesBothEnabled` with `OpenImagesLeftHeader`, `OpenImagesRightHeader`, `IsOpenImagesLeftEnabled`, `IsOpenImagesRightEnabled`, `IsOpenImagesRightVisible` and dynamic camera code formatting.
- Modify: `src/OTPSoftware.App/MainWindow.xaml` — replace `cmiOpenImagesBoth` with `cmiOpenImagesLeft` and `cmiOpenImagesRight`.
- Modify: `src/OTPSoftware.App/Interfaces/IDialogService.cs` — add default interface overload accepting `Func<DisplayRowViewModel, CameraTargetSide, Action<string, DialogMessageSeverity>?, CancellationToken, Task>?`.
- Modify: `src/OTPSoftware.App/Services/WpfDialogService.cs` — implement overload forwarding `openImageFolderSideWithFeedbackAsync` into `MesDetailViewModel`.
- Modify: `src/OTPSoftware.App/ViewModels/MesDetailViewModel.cs` — add split side command/label/visibility properties (`HasSplitImageButtons`, `ShowSingleImageFolderButton`, `LeftImageFolderButtonText`, `RightImageFolderButtonText`, `LeftImageFolderTooltip`, `RightImageFolderTooltip`, `OpenLeftImageFolderCommand`, `OpenRightImageFolderCommand`), unify execution in `OpenImageFolderCoreAsync(CameraTargetSide? requestedSide)`, and refresh labels on language change.
- Modify: `src/OTPSoftware.App/Views/MesDetailWindow.xaml` — add two side buttons (`OpenLeftImageFolderCommand`, `OpenRightImageFolderCommand`) shown when `HasSplitImageButtons == true` and toggle single fallback button via `ShowSingleImageFolderButton`.
- Modify: `tests/OTPSoftware.Tests/MesScanningAndCameraP3Tests.cs` & `tests/OTPSoftware.Tests/MesDetailUxAndCancelP3Tests.cs` (or a new focused test file `tests/OTPSoftware.Tests/SplitCameraFolderTests.cs` — keeping test helpers self-contained per `AGENTS.md`).

---

### Task 1: Localization Keys & Split Right-Click Context Menu (`MainWindow` + `GridActionsViewModel` + `MainViewModel`)

**Files:**
- Modify: `src/OTPSoftware.App/Resources/Languages/Strings.en.xaml:238-241,397-400`
- Modify: `src/OTPSoftware.App/Resources/Languages/Strings.vi.xaml:241-245,405-408`
- Modify: `src/OTPSoftware.App/Resources/Languages/Strings.zh.xaml:241-245,405-408`
- Modify: `src/OTPSoftware.App/ViewModels/GridActionsViewModel.cs:37-61,144-191,312-333`
- Modify: `src/OTPSoftware.App/ViewModels/MainViewModel.cs:318,641,1190-1298,1386-1402`
- Modify: `src/OTPSoftware.App/MainWindow.xaml:1807`
- Test: `tests/OTPSoftware.Tests/SplitCameraFolderTests.cs`

**Interfaces:**
- Consumes: `MachineConfig.Images` (`IReadOnlyList<CameraImageConfig>`), `CameraTargetSide` (`Left`/`Right`/`Both`), `ILocalizationService` (`Strings.{en,vi,zh}.xaml`).
- Produces:
  - `MainViewModel.ResolveCameraSideLabel(IReadOnlyList<CameraImageConfig>? images, int sideIndex)` -> `string` (`Images[sideIndex].Code.Trim()` if non-empty, else `"Cam 1"` / `"Cam 2"`)
  - `GridActionsViewModel.OpenImagesLeftHeader` (`string`), `OpenImagesRightHeader` (`string`), `IsOpenImagesLeftEnabled` (`bool`), `IsOpenImagesRightEnabled` (`bool`), `IsOpenImagesRightVisible` (`bool`)
  - `MainViewModel.OpenImagesLeftCommand` (`ICommand`), `MainViewModel.OpenImagesRightCommand` (`ICommand`)
  - Resource keys:
    - `Menu_OpenImageFolderSideFormat`: EN `"Open Camera {0}: {1}"`, VI `"Mở thư mục ảnh {0}: {1}"`, ZH `"打开相机 {0} 文件夹: {1}"`
    - `MesDetail_OpenSideImageFolderBtnFormat`: EN `"Open {0}"`, VI `"Mở ảnh {0}"`, ZH `"打开 {0}"`
    - `MesDetail_OpenSideImageFolderTooltipFormat`: EN `"Open camera {0} image folder for the current panel in Windows Explorer"`, VI `"Mở thư mục ảnh camera {0} của panel hiện tại trong Windows Explorer"`, ZH `"在 Windows 资源管理器中打开当前面板的相机 {0} 图像文件夹"`

- [ ] **Step 1: Write failing tests in `tests/OTPSoftware.Tests/SplitCameraFolderTests.cs`**

Cover:
1. `GridActionsViewModel_UpdateContextMenuState_SplitsByMachineCameraCodes_AndHandlesEdgeCasesAndLocalization`:
   - Build a settings dictionary with `MMAPI110` (`A1`, `A2`) and `MMAPI120` (`B1`, `B2`), `SINGLE_CAM` (`S1` only), and `EMPTY_CODE` (`""`, `"  "`).
   - Verify for `MMAPI110` row (`PanelName = "PANEL_123"`): `OpenImagesLeftHeader == "Open Camera A1: PANEL_123"`, `OpenImagesRightHeader == "Open Camera A2: PANEL_123"`, both enabled, `IsOpenImagesRightVisible == true`.
   - Verify for `MMAPI120` row (`PanelName = "PANEL_123"`): `OpenImagesLeftHeader == "Open Camera B1: PANEL_123"`, `OpenImagesRightHeader == "Open Camera B2: PANEL_123"`, both enabled, `IsOpenImagesRightVisible == true`.
   - Verify switch to `"vi"` + `RefreshLocalization(settings)`: `"Mở thư mục ảnh B1: PANEL_123"` / `"Mở thư mục ảnh B2: PANEL_123"`, and `"zh"` -> `"打开相机 B1 文件夹: PANEL_123"`.
   - Verify `SINGLE_CAM` row: `OpenImagesLeftHeader == "Open Camera S1: PANEL_123"`, `IsOpenImagesLeftEnabled == true`, `IsOpenImagesRightVisible == false`, `IsOpenImagesRightEnabled == false`.
   - Verify `EMPTY_CODE` row: `OpenImagesLeftHeader == "Open Camera Cam 1: PANEL_123"`, `OpenImagesRightHeader == "Open Camera Cam 2: PANEL_123"`.
   - Verify row with empty `PanelName`: `IsOpenImagesLeftEnabled == false`, `IsOpenImagesRightVisible == false`.
2. `MainViewModel_OpenImagesCommands_AndMainWindowContextMenu_RouteSidesAndShowSideInStatus`:
   - Configure `MMAPI110` (`A1`, `A2`) and `MMAPI120` (`B1`, `B2`) temp dirs on disk with per-side panel folders AND populate `CameraLogPath` pointing to the opposite side folder to prove side isolation.
   - Invoke `MainViewModel.OpenImagesLeftCommand` and `MainViewModel.OpenImagesRightCommand` with `GridActions.LastRightClickedItem` set to `MMAPI110` then `MMAPI120` rows; assert exact `A1`/`A2` and `B1`/`B2` folder paths launched and status bar includes side code (`MMAPI110 - A1`, `MMAPI120 - B2`).
   - Parse `MainWindow.xaml` XML to assert `cmiOpenImagesBoth` is absent and `cmiOpenImagesLeft` / `cmiOpenImagesRight` exist bound to `GridActions.OpenImagesLeftHeader`, `OpenImagesLeftCommand`, `GridActions.OpenImagesRightHeader`, `OpenImagesRightCommand`, `GridActions.IsOpenImagesRightVisible` (`BoolToVis`).

- [ ] **Step 2: Run targeted tests to confirm RED**

Run:
```powershell
dotnet build OTPSoftware.sln --no-restore --disable-build-servers -m:1 --nologo
```
Expected: Compile error because `OpenImagesLeftHeader` / `OpenImagesRightHeader` / `OpenImagesLeftCommand` / `ResolveCameraSideLabel` do not exist yet.

- [ ] **Step 3: Implement localization keys, `ResolveCameraSideLabel`, `GridActionsViewModel`, `MainViewModel` commands, and `MainWindow.xaml`**

1. Add the 3 synced keys (`Menu_OpenImageFolderSideFormat`, `MesDetail_OpenSideImageFolderBtnFormat`, `MesDetail_OpenSideImageFolderTooltipFormat`) across `Strings.en.xaml`, `Strings.vi.xaml`, and `Strings.zh.xaml`.
2. Add `internal static string ResolveCameraSideLabel(IReadOnlyList<CameraImageConfig>? images, int sideIndex)` in `MainViewModel.cs` returning trimmed `images[sideIndex].Code` when non-whitespace, else `sideIndex == 0 ? "Cam 1" : $"Cam {sideIndex + 1}"`.
3. Update `GridActionsViewModel.cs` (`ResetDefaultHeaders`, `OpenImagesLeftHeader`, `OpenImagesRightHeader`, `IsOpenImagesLeftEnabled`, `IsOpenImagesRightEnabled`, `IsOpenImagesRightVisible`, and `UpdateContextMenuState`):
   - Default headers: `OpenImagesLeftHeader = _localization.Get("Menu_OpenImageFolder")`, `OpenImagesRightHeader = string.Empty`, `IsOpenImagesRightVisible = false`.
   - When `panel` present and `imgs.Count >= 2`: format `Menu_OpenImageFolderSideFormat` as `(ResolveCameraSideLabel(imgs, 0), pShort)` and `(ResolveCameraSideLabel(imgs, 1), pShort)`, enable both, set `IsOpenImagesRightVisible = true`.
   - When `panel` present and `imgs.Count == 1`: format `Menu_OpenImageFolderSideFormat` as `(ResolveCameraSideLabel(imgs, 0), pShort)`, `IsOpenImagesLeftEnabled = true`, collapse right.
   - When `panel` present and `imgs.Count == 0`: format `Menu_OpenImageFolderFormat` with `pShort`, `IsOpenImagesLeftEnabled = !string.IsNullOrWhiteSpace(item?.CameraLogPath) || settings is null`, collapse right.
   - When `panel` empty/whitespace: set `OpenImagesLeftHeader = _localization.Get("Menu_OpenImagesNoPanel")`, `IsOpenImagesLeftEnabled = false`, `OpenImagesRightHeader = string.Empty`, `IsOpenImagesRightEnabled = false`, `IsOpenImagesRightVisible = false`.
4. Update `MainViewModel.cs`: replace `OpenImagesBothCommand` with `OpenImagesLeftCommand` and `OpenImagesRightCommand`; in `OpenPanelImagesForRowAsync`, derive `statusSource = targetSide is CameraTargetSide.Left or CameraTargetSide.Right && !string.IsNullOrWhiteSpace(source) ? $"{source} - {MainViewModel.ResolveCameraSideLabel(images, targetSide == CameraTargetSide.Left ? 0 : 1)}" : source` (unless `targets.Count == 0` where `Status_ImagesNotConfiguredFormat` keeps `{source}`).
5. Update `MainWindow.xaml` lines 1807 to render `cmiOpenImagesLeft` and `cmiOpenImagesRight`.

- [ ] **Step 4: Build and run `SplitCameraFolderTests` + `KpiAndHourlyTrendP1Tests` + `MesScanningAndCameraP3Tests`**

Run:
```powershell
dotnet build OTPSoftware.sln --no-restore --disable-build-servers -m:1 --nologo
dotnet test tests\OTPSoftware.Tests\OTPSoftware.Tests.csproj --no-build --disable-build-servers --filter "FullyQualifiedName~SplitCameraFolderTests|FullyQualifiedName~LocalizationDictionaries_EnViZh|FullyQualifiedName~MainViewModel_OpenPanelImages" --verbosity minimal
```
Expected: Build `0 warnings, 0 errors`; all matched tests PASS.

---

### Task 2: MES Detail Modal Split Side Buttons & Dialog Wiring (`IDialogService` + `WpfDialogService` + `MesDetailViewModel` + `MesDetailWindow`)

**Files:**
- Modify: `src/OTPSoftware.App/Interfaces/IDialogService.cs:82-104`
- Modify: `src/OTPSoftware.App/Services/WpfDialogService.cs:146-180`
- Modify: `src/OTPSoftware.App/ViewModels/MainViewModel.cs:2102-2121`
- Modify: `src/OTPSoftware.App/ViewModels/MesDetailViewModel.cs:35-165,630-696,1069-1148,1640-1677,1858-1879`
- Modify: `src/OTPSoftware.App/Views/MesDetailWindow.xaml:978-986`
- Test: `tests/OTPSoftware.Tests/SplitCameraFolderTests.cs`

**Interfaces:**
- Consumes: `MainViewModel.ResolveCameraSideLabel`, `MainViewModel.OpenPanelImagesForRowAsync(DisplayRowViewModel?, CameraTargetSide, Action<string, DialogMessageSeverity>?, CancellationToken)`, `MesDetail_OpenSideImageFolderBtnFormat`, `MesDetail_OpenSideImageFolderTooltipFormat`.
- Produces:
  - `IDialogService.ShowMesDetailDialog(..., Func<DisplayRowViewModel, CameraTargetSide, Action<string, DialogMessageSeverity>?, CancellationToken, Task>? openImageFolderSideWithFeedbackAsync)` (default interface implementation delegates cleanly to the 10-arg overload)
  - `MesDetailViewModel` optional ctor param `openImageFolderSideWithFeedbackAsync = null`
  - `MesDetailViewModel.HasSplitImageButtons` (`bool`), `ShowSingleImageFolderButton` (`bool`), `LeftImageFolderButtonText` (`string`), `RightImageFolderButtonText` (`string`), `LeftImageFolderTooltip` (`string`), `RightImageFolderTooltip` (`string`), `OpenLeftImageFolderCommand` (`ICommand`), `OpenRightImageFolderCommand` (`ICommand`)

- [ ] **Step 1: Add failing tests to `tests/OTPSoftware.Tests/SplitCameraFolderTests.cs`**

Cover:
1. `MesDetailViewModel_DualCameraConfigs_ExposesSideButtons_EnforcesSharedLock_AndUpdatesOnLanguageChange`:
   - Construct `MesDetailViewModel` with `MMAPI110` (`A1`, `A2`) `cameraConfigs` and `openImageFolderSideWithFeedbackAsync`.
   - Assert `HasSplitImageButtons == true`, `ShowSingleImageFolderButton == false`, `LeftImageFolderButtonText == "Open A1"`, `RightImageFolderButtonText == "Open A2"`, tooltips formatted with `A1`/`A2`.
   - Switch to `"vi"` -> `"Mở ảnh A1"`, `"Mở ảnh A2"`; switch to `"zh"` -> `"打开 A1"`, `"打开 A2"`.
   - Repeat for `MMAPI120` (`B1`, `B2`) -> `"Open B1"`, `"Open B2"` -> `"Mở ảnh B1"`, `"Mở ảnh B2"`.
   - Verify re-entrancy lock across sides: start `OpenLeftImageFolderCommand` using a blocking TCS; while in flight, assert `OpenRightImageFolderCommand.CanExecute(null) == false` and calling `ExecuteAsync()` on `OpenRightImageFolderCommand` does not increment call count (`calls == 1`). Dispose VM while in flight and assert token cancels and all 3 commands (`OpenImageFolderCommand`, `OpenLeftImageFolderCommand`, `OpenRightImageFolderCommand`) report `CanExecute == false`.
2. `MesDetailViewModel_SingleOrMissingCameraConfig_FallsBackToSingleButton`:
   - Construct with 1 camera config OR null `openImageFolderSideWithFeedbackAsync` (legacy callback only).
   - Assert `HasSplitImageButtons == false`, `ShowSingleImageFolderButton == true`, `CanOpenImageFolder == true`.
3. `MainViewModel_ShowMesDetail_WiresSideImageCallbackAndMesDetailWindowXamlBindsSideButtons`:
   - Open `ShowMesDetailsForItemAsync` via spy `IDialogService` capturing the new 11th parameter callback on `MMAPI120` row; invoke that callback with `CameraTargetSide.Right`, assert `B2` folder opens (and NOT `B1` even when `CameraLogPath` points to `B1`).
   - Verify `MesDetailWindow.xaml` contains both `OpenLeftImageFolderCommand` / `OpenRightImageFolderCommand` bound with `HasSplitImageButtons` and preserves fallback `OpenImageFolderCommand` bound with `ShowSingleImageFolderButton`.

- [ ] **Step 2: Build to verify RED**

Run:
```powershell
dotnet build OTPSoftware.sln --no-restore --disable-build-servers -m:1 --nologo
```
Expected: Compile error because `HasSplitImageButtons`, `OpenLeftImageFolderCommand`, etc. do not exist yet.

- [ ] **Step 3: Implement `IDialogService`, `WpfDialogService`, `MainViewModel`, `MesDetailViewModel`, and `MesDetailWindow.xaml`**

1. Add the 11-parameter `ShowMesDetailDialog` default interface overload on `IDialogService.cs` and implement it in `WpfDialogService.cs`.
2. Update `MainViewModel.OpenMesDetailDialogForItem` to pass `openImageFolderSideWithFeedbackAsync: (row, side, reportStatus, ct) => OpenPanelImagesForRowAsync(row, side, reportStatus, ct)`.
3. Update `MesDetailViewModel.cs`:
   - Store `_cameraConfigs` and `_openImageFolderSideWithFeedbackAsync`.
   - Add `HasSplitImageButtons` (`=> _cameraConfigs is { Count: >= 2 } && _openImageFolderSideWithFeedbackAsync is not null`), `ShowSingleImageFolderButton` (`=> !HasSplitImageButtons`, matching disabled-state parity with `CanOpenImageFolder` when callbacks are absent), `CanOpenSplitImageFolder` (`!_disposed && !IsOpeningImageFolder && HasSplitImageButtons && !string.IsNullOrWhiteSpace(PanelName) && !string.Equals(PanelName, "N/A", StringComparison.OrdinalIgnoreCase)`), `LeftImageFolderButtonText`, `RightImageFolderButtonText`, `LeftImageFolderTooltip`, `RightImageFolderTooltip`.
   - Extract shared helper `OpenImageFolderCoreAsync(CameraTargetSide? requestedSide)`:
     - When `requestedSide is { } side && _openImageFolderSideWithFeedbackAsync is not null`, invoke `_openImageFolderSideWithFeedbackAsync(_item, side, ReportImageStatus, windowToken)`.
     - Else run existing `_openImageFolderWithFeedbackAsync` / `_openImageFolderAsync`.
   - Raise `OnPropertyChanged` and `RaiseCanExecuteChanged()` on all 3 commands (`OpenImageFolderCommand`, `OpenLeftImageFolderCommand`, `OpenRightImageFolderCommand`) inside `PanelName` setter, `IsOpeningImageFolder` setter, `OpenImageFolderCoreAsync` finally, and `Dispose()`.
   - Update `RefreshLocalization()` to notify the 4 split button text/tooltip properties.
4. Update `MesDetailWindow.xaml` lines 978-986 to display the two side buttons (`Visibility="{Binding HasSplitImageButtons, Converter={StaticResource BoolToVis}}"`) and keep the single fallback button (`Visibility="{Binding ShowSingleImageFolderButton, Converter={StaticResource BoolToVis}}"`).

- [ ] **Step 4: Build, startup-validate, and run the full test suite**

Run:
```powershell
dotnet build OTPSoftware.sln --no-restore --disable-build-servers -m:1 --nologo
dotnet run --project src/OTPSoftware.App/OTPSoftware.App.csproj --no-build -c Debug -- --validate-startup
dotnet test tests\OTPSoftware.Tests\OTPSoftware.Tests.csproj --no-build --disable-build-servers --verbosity minimal
```
Expected: Build `0 warnings, 0 errors`; `--validate-startup` prints `STARTUP_VALIDATION_SUCCESS`; full suite passes with `0` failures and `0` skipped.

---

## Self-Review Checklist (Verified Against Spec)

- **Spec coverage:** Context menu split (Task 1), MES Detail split + single-camera fallback (Task 2), dynamic `Images[i].Code` labels with `"Cam 1"` / `"Cam 2"` fallback (Tasks 1–2), 3-language parity + live language switch (Tasks 1–2), backward compatibility (`MesDetailUxAndCancelP3Tests`, `MesScanningAndCameraP3Tests`, `KpiAndHourlyTrendP1Tests`) all covered.
- **Type & signature consistency:** `MainViewModel.ResolveCameraSideLabel`, `GridActionsViewModel.OpenImagesLeftHeader` / `OpenImagesRightHeader` / `IsOpenImagesLeftEnabled` / `IsOpenImagesRightEnabled` / `IsOpenImagesRightVisible`, `MesDetailViewModel.HasSplitImageButtons` / `ShowSingleImageFolderButton` / `OpenLeftImageFolderCommand` / `OpenRightImageFolderCommand` match across all references.
- **Review Focus:** All 5 failure modes have explicit assertions in `SplitCameraFolderTests.cs`.
