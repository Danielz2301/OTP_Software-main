# Split Open Camera Folder by Machine Side (A1/A2 & B1/B2)

## 1. Intent & Why

Currently, **Open Camera Folder** uses a single `CameraTargetSide.Both` action in both the main results context menu and the MES Details dialog. When invoked, `MainViewModel.OpenPanelImagesForRowAsync` stops at the first non-fallback match (`if (!r.IsFallback) break;`) or follows `UnLoad_1.log`'s `CameraLogPath`. Operators inspecting panels on dual-camera machines (**MMAPI110**: `A1`/`A2`, **MMAPI120**: `B1`/`B2`) cannot directly choose which camera's image folder to open.

This change splits the single **Open Camera Folder** entry into two direct side actions labeled dynamically from the selected row's machine camera configuration (**A1 / A2** for `MMAPI110`, **B1 / B2** for `MMAPI120`).

## 2. Goals, Non-Goals & Anti-Goals

- **Goals**:
  1. Replace the single merged camera folder action with two direct 1-click actions corresponding to `CameraTargetSide.Left` (`images[0]`) and `CameraTargetSide.Right` (`images[1]`) in **both**:
     - The main results `DataGrid` right-click menu ([MainWindow.xaml](file:///c:/Users/s7828/Documents/OTP_Software-main/src/OTPSoftware.App/MainWindow.xaml#L1794-L1808) / [GridActionsViewModel.cs](file:///c:/Users/s7828/Documents/OTP_Software-main/src/OTPSoftware.App/ViewModels/GridActionsViewModel.cs)).
     - The MES Parameter Details & AOI Heatmap modal footer ([MesDetailWindow.xaml](file:///c:/Users/s7828/Documents/OTP_Software-main/src/OTPSoftware.App/Views/MesDetailWindow.xaml#L978-L985) / [MesDetailViewModel.cs](file:///c:/Users/s7828/Documents/OTP_Software-main/src/OTPSoftware.App/ViewModels/MesDetailViewModel.cs)).
  2. Read camera labels dynamically from the panel's machine `MachineConfig.Images[i].Code` (`A1`/`A2` for `MMAPI110`, `B1`/`B2` for `MMAPI120`, or any custom codes configured in `config/settings.json`), with safe fallbacks when fewer than 2 cameras or empty codes are configured.
  3. Maintain full `EN` / `VI` / `ZH` localization parity across all language resource dictionaries and live language switching.
  4. Preserve backward compatibility with existing public methods and test contracts (`OpenPanelImagesForRowAsync`, `IDialogService.ShowMesDetailDialog` default overloads, and single-button fallback in `MesDetailViewModel` when callers omit side configs/callbacks).
- **Non-Goals**:
  - Do not change SMB probing, 3-tier folder discovery, or `CanUseCameraLogShortcut` token boundary validation inside `CameraImageService` / `MainViewModel`.
  - Do not add support for opening a >2-camera list dynamically beyond `images[0]` (`Left`) and `images[1]` (`Right`).
  - Do not keep a third combined `Both` menu item/button alongside the split choices.
  - Do not build an embedded image viewer; continue launching Windows Explorer.
- **Anti-Goals**:
  - Do not hardcode machine names (`MMAPI110` -> `A1/A2`, `MMAPI120` -> `B1/B2`) for display labels; always source from `MachineConfig.Images[i].Code` so `config/settings.json` remains the single source of truth.
  - Do not allow clicking camera side 1 (`A1`/`B1`) to follow a `CameraLogPath` belonging to side 2 (`A2`/`B2`) — rely on `CameraTargetSide.Left` / `CameraTargetSide.Right` filtering already enforced in `MainViewModel.OpenPanelImagesForRowAsync`.
  - Do not introduce concurrent Explorer search races in `MesDetailViewModel` — both side buttons must share the existing single-flight `_isOpeningImageFolderGuard` re-entrancy guard.

## 3. Approaches Considered

### Approach A (Selected): Two Direct Level-1 Items/Buttons Driven by `Images[0..1].Code` at Both Entry Points
- **Main Results Context Menu (`GridActionsViewModel` + `MainWindow.xaml`)**:
  - Split `cmiOpenImagesBoth` into two top-level items: `cmiOpenImagesLeft` (`OpenImagesLeftCommand` -> `CameraTargetSide.Left`) and `cmiOpenImagesRight` (`OpenImagesRightCommand` -> `CameraTargetSide.Right`).
  - Right-click context resolution inspects `settings[item.Source].Images`:
    - When `Images.Count >= 2` and `!string.IsNullOrWhiteSpace(panel)`: both items are visible and enabled, e.g. `"Open Camera A1: P12345"` / `"Open Camera A2: P12345"` (or `B1`/`B2` for `MMAPI120`).
    - When `Images.Count == 1` and `!string.IsNullOrWhiteSpace(panel)`: show `cmiOpenImagesLeft` with that camera's code (or generic label if code empty) and collapse `cmiOpenImagesRight`.
    - When `!string.IsNullOrWhiteSpace(panel)` and `Images.Count == 0` (or `settings is null`): show single `cmiOpenImagesLeft` (enabled if `CameraLogPath` is present or `settings is null`, disabled otherwise) and collapse `cmiOpenImagesRight`.
    - When `panel` is empty: show disabled `cmiOpenImagesLeft` (`Menu_OpenImagesNoPanel`) and collapse `cmiOpenImagesRight`.
- **MES Detail Modal (`MesDetailViewModel` + `MesDetailWindow.xaml` + `IDialogService` / `WpfDialogService`)**:
  - Add an optional side-aware default interface overload on `IDialogService.ShowMesDetailDialog` accepting `Func<DisplayRowViewModel, CameraTargetSide, Action<string, DialogMessageSeverity>?, CancellationToken, Task>?` (wired by `MainViewModel.OpenMesDetailDialogForItem` -> `OpenPanelImagesForRowAsync(row, side, reportStatus, ct)` and forwarded by `WpfDialogService`).
  - `MesDetailViewModel` consumes its `cameraConfigs` constructor parameter (currently unused) plus the optional side callback (`openImageFolderSideWithFeedbackAsync`):
    - **Dual-camera mode** (`HasSplitImageButtons == true`): active when `cameraConfigs is { Count: >= 2 }` and `openImageFolderSideWithFeedbackAsync is not null`. Footer displays two dedicated side buttons bound to `OpenLeftImageFolderCommand` (`Open Image A1` / `Mở ảnh A1` or `B1`) and `OpenRightImageFolderCommand` (`Open Image A2` / `Mở ảnh A2` or `B2`), sharing the single `_isOpeningImageFolderGuard` concurrency lock so clicks cannot overlap.
    - **Single-button fallback** (`HasSplitImageButtons == false`): active when fewer than 2 cameras are configured or legacy callers/tests only supply `openImageFolderAsync` / `openImageFolderWithFeedbackAsync`, keeping the existing single `OpenImageFolderCommand` button and `CanOpenImageFolder` behavior 100% compatible.
- **Trade-offs**: Adds 1 extra context-menu row and 1 extra footer button, in exchange for immediate 1-click access to the exact camera (`A1`/`A2` or `B1`/`B2`) in both UI surfaces with minimal architectural change.

### Approach B (Rejected): Submenu (`Open Camera Folder ▶ A1 / A2 / Auto`) & SplitButton
- Keeps the top-level menu shorter, but requires an extra hover/click step every time an operator checks images, slowing down repetitive inspection.

### Approach C (Rejected): Split Only in Main Grid Context Menu
- Smaller diff on `MesDetailWindow`, but leaves operators unable to choose `A1` vs `A2` (`B1` vs `B2`) while inspecting defects inside the MES Detail modal.

## 4. Architecture & Scope Summary

- **Constraints**:
  - If `CameraImageConfig.Code` is empty/whitespace for `images[0]` or `images[1]`, fall back cleanly to `"Cam 1"` / `"Cam 2"`.
  - Switching UI language (`EN` <-> `VI` <-> `ZH`) must immediately refresh context menu headers (`GridActionsViewModel.RefreshLocalization`) and MES Detail button labels (`MesDetailViewModel.RefreshLocalization`).
  - `Strings.en.xaml`, `Strings.vi.xaml`, and `Strings.zh.xaml` must keep identical resource keys and placeholder counts.
  - Status bar feedback (`Status_SearchingImagesFormat` / `Status_OpenedImagesFormat`) continues to work cleanly; including the side code when opening a specific side can clarify which camera completed.
- **Files expected to change**:
  - `src/OTPSoftware.App/Interfaces/IDialogService.cs`
  - `src/OTPSoftware.App/Services/WpfDialogService.cs`
  - `src/OTPSoftware.App/ViewModels/GridActionsViewModel.cs`
  - `src/OTPSoftware.App/ViewModels/MainViewModel.cs`
  - `src/OTPSoftware.App/ViewModels/MesDetailViewModel.cs`
  - `src/OTPSoftware.App/MainWindow.xaml`
  - `src/OTPSoftware.App/Views/MesDetailWindow.xaml`
  - `src/OTPSoftware.App/Resources/Languages/Strings.{en,vi,zh}.xaml`
  - `tests/OTPSoftware.Tests/...` (unit tests for `GridActionsViewModel`, `MesDetailViewModel`, `MainWindow.xaml`, `MesDetailWindow.xaml`, and `MainViewModel` end-to-end opening)
