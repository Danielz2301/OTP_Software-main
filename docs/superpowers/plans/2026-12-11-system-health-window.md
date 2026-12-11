# System Health Window Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans (or superpowers:subagent-driven-development) to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Build a modeless `SystemHealthWindow` displaying live RAM/GC/unit counts, 15-day SQLite `.db`/WAL/SHM storage & persistence queue drops, per-machine SMB read latency/timeouts/unreachable counts, camera/SMB host circuit breaker states, and the recent `gui-error.log` tail with zero overhead when closed.

**Architecture:** Expose lightweight read-only telemetry hooks from existing services (`CameraImageService`, `BackgroundMonitorService`, `SqliteHistoryStore`/`IHistoryStore`, `ErrorLoggerService`), assemble snapshots on a worker thread via `SystemHealthSnapshotService`, and present them in a `2s` auto-refreshing `SystemHealthViewModel` + `SystemHealthWindow` managed by `WpfDialogService.TrackedWindowSlot`.

**Tech Stack:** .NET 10 (`net10.0` / `net10.0-windows`), WPF MVVM (`C# 14 field`), Dark Industrial palette (`App.xaml`), xUnit (`OTPSoftware.Tests`), zero new NuGet packages.

**Spec:** [docs/superpowers/specs/2026-12-11-system-health-window-design.md](file:///c:/Users/s7828/Documents/OTP_Software-main/docs/superpowers/specs/2026-12-11-system-health-window-design.md)

## Global Constraints
- Zero new NuGet packages; use pure BCL and existing project helpers (`SecurityPathValidator`, `GridActionsViewModel.SetSafeClipboardAsync`, `TrackedWindowSlot`).
- Zero background polling, file size probing, or timer ticks when `SystemHealthWindow` is closed.
- Track SMB latency (`LastLatencyMs`, `AvgLatencyMs`, `MaxLatencyMs`, `PollCount`, `Slow`) strictly from actual incremental realtime reads (`!isFullLoad && !isIncrementalCatchUp`), excluding 15-day history loads and ~0 ms circuit-breaker or in-flight skips; treat absent optional `UnLoad_1.log` (`missingUnloadedFile == true`) as `Idle`.
- Reconcile `MachineStreams` with active `MainViewModel.MachineRows`, showing `Idle` before polling starts, hiding disabled machines, and resetting telemetry when a stream path changes; Card 3 displays Healthy streams / Total streams.
- Exact key and format-placeholder parity across `Strings.en.xaml`, `Strings.vi.xaml`, and `Strings.zh.xaml`.
- Strict TDD per task: write failing RED test, run and observe RED fail, implement minimal GREEN code, verify GREEN pass.

## Review Focus
- Tail-reading `gui-error.log` when the file does not exist yet, is larger than 32 KB (slicing mid-UTF8 multi-byte character on byte boundary or first partial line), or is concurrently written/rotated must never throw or corrupt text.
- Database file-size probing when `DatabasePath` is null (`enableHistoryPersistence: false`), missing on disk, redirected to `%LOCALAPPDATA%`, or has active `-wal`/`-shm` sidecars must return `0` safely without throwing.
- Circuit-breaker transition and clock advancement: when `_timeProvider` advances past `blockedUntilTick`, `GetHostCircuitSnapshots()` must report `IsOpen == false` and `RemainingCooldownSec == 0`, whereas `blockedUntilTick > now` must report `IsOpen == true` and exact remaining seconds.
- Opening `SystemHealthWindow` while closed starts its `2s` `DispatcherTimer`; closing the window or disposing `MainViewModel` must dispose `SystemHealthViewModel`, stop the timer, and allow reopening a fresh slot cleanly.
- Opening the logs folder via `OpenLogsFolderCommand` must reject UNC/device/traversal paths via `SecurityPathValidator` so a misconfigured `AppRootDir` cannot trigger outbound SMB auth.

---

### Task 1: Core Telemetry Models, Camera Circuit Snapshot & SQLite Path Property

**Files:**
- Create: `src/OTPSoftware.Core/Models/SystemHealthModels.cs`
- Modify: `src/OTPSoftware.Core/Interfaces/ICameraImageService.cs`
- Modify: `src/OTPSoftware.Core/Services/CameraImageService.cs`
- Modify: `src/OTPSoftware.Core/Interfaces/IHistoryStore.cs`
- Modify: `src/OTPSoftware.Core/Services/SqliteHistoryStore.cs`
- Create: `tests/OTPSoftware.Tests/SystemHealthTests.cs`

**Interfaces:**
- Produces:
  - `MachineIoHealthStatus` enum (`Idle`, `Healthy`, `Slow`, `Timeout`, `Unreachable`, `Error`)
  - `MachineIoStreamDescriptor(string Machine, string StreamKind, string Path)`
  - `MachineIoHealthSnapshot` record
  - `CameraHostCircuitSnapshot(string HostName, bool IsOpen, double RemainingCooldownSec, DateTime? LastSuccessfulProbeLocal)`
  - `SystemHealthSnapshot` record
  - `ICameraImageService.GetHostCircuitSnapshots() -> IReadOnlyList<CameraHostCircuitSnapshot>`
  - `IHistoryStore.DatabasePath -> string?`

- [ ] **Step 1: Scaffold Core health model contracts/stubs and write failing RED test in `tests/OTPSoftware.Tests/SystemHealthTests.cs`**
  - Assert `CameraImageService.GetHostCircuitSnapshots()` reports `IsOpen == true` with positive `RemainingCooldownSec` after `MarkHostUnreachable`, transitions to `IsOpen == false` / `RemainingCooldownSec == 0` when fake `TimeProvider` advances past cooldown, and updates `LastSuccessfulProbeLocal` after a successful probe.
  - Assert `IHistoryStore.DatabasePath` returns full `.db` path on `SqliteHistoryStore`.

- [ ] **Step 2: Build and run `SystemHealthTests` to confirm RED failure (`NotImplementedException`)**
  - Run: `dotnet build OTPSoftware.sln --no-restore --disable-build-servers -m:1 --nologo`
  - Run: `dotnet test tests\OTPSoftware.Tests\OTPSoftware.Tests.csproj --no-build --disable-build-servers --filter "FullyQualifiedName~SystemHealthTests" --verbosity minimal`

- [ ] **Step 3: Implement `CameraImageService.GetHostCircuitSnapshots` and `SqliteHistoryStore.DatabasePath`**
  - Merge host keys across `_unreachableHostUntilTick` and `_lastSuccessfulProbeTick`, convert ticks via `_timeProvider.LocalTimeZone`, sort `IsOpen` descending then `HostName` ascending.

- [ ] **Step 4: Build and run `SystemHealthTests` to verify Task 1 GREEN**

---

### Task 2: SMB I/O Latency & Failure Telemetry + Error Log Tail Reader

**Files:**
- Modify: `src/OTPSoftware.App/Services/BackgroundMonitorService.cs`
- Modify: `src/OTPSoftware.App/Services/ErrorLoggerService.cs`
- Modify: `tests/OTPSoftware.Tests/SystemHealthTests.cs`

**Interfaces:**
- Consumes: `MachineIoHealthStatus`, `MachineIoStreamDescriptor`, `MachineIoHealthSnapshot`, `TimeProvider`
- Produces:
  - `BackgroundMonitorService.GetMachineIoHealthSnapshots(IReadOnlyList<MachineIoStreamDescriptor>? configuredStreams = null, int slowThresholdMs = 5000) -> IReadOnlyList<MachineIoHealthSnapshot>`
  - `ErrorLoggerService.ReadRecentLines(int maxLines = 40) -> IReadOnlyList<string>`

- [ ] **Step 1: Scaffold stub methods on `BackgroundMonitorService` and `ErrorLoggerService` and write failing RED test in `SystemHealthTests.cs`**
  - Verify incremental realtime read updates `PollCount`, `LastLatencyMs`, `AvgLatencyMs`, `MaxLatencyMs`, `Healthy` vs `Slow`, while a full historical load (`LoadMachinesLogsAsync`) does NOT pollute `MaxLatencyMs` / `AvgLatencyMs` / `PollCount`.
  - Verify circuit-breaker open (`IsHostCircuitOpen`) sets `Status == Unreachable` WITHOUT overwriting `LastLatencyMs` or incrementing `UnreachableCount` every poll; verify `missingUnloadedFile == true` stays `Idle`.
  - Verify seeding with `configuredStreams` produces `Idle` rows (`PollCount == 0`) before polling, omits removed/disabled machines, and resets stats when a machine's `Path` changes.
  - Verify `ErrorLoggerService.ReadRecentLines(40)` handles missing file (`[]`), returns newest lines trimmed to tail when > 32 KB (without throwing on partial leading UTF-8 bytes), and works safely with `FileShare.ReadWrite`.

- [ ] **Step 2: Build and run `SystemHealthTests` to confirm RED failure**

- [ ] **Step 3: Implement telemetry accumulators in `BackgroundMonitorService.cs` and tail reader in `ErrorLoggerService.cs`**
  - Record `_timeProvider.GetTimestamp()` / `_timeProvider.GetElapsedTime(startTs).TotalMilliseconds` inside `ExecuteSingleMachineReadAsync` and `ExecuteSingleUnloadReadAsync` after actual I/O; mark fast-fails separately without touching latency stats or counters.
  - In `ErrorLoggerService.ReadRecentLines`, read trailing `<= 32_768` bytes, advance past incomplete leading UTF-8 continuation bytes (`(b & 0xC0) == 0x80`) when seeking > 0, discard partial first line when truncated from middle of file, return up to `maxLines` lines.

- [ ] **Step 4: Build and run `SystemHealthTests` to verify Task 2 GREEN**

---

### Task 3: Snapshot Service, `SystemHealthViewModel` & Auto-Refresh Lifecycle

**Files:**
- Create: `src/OTPSoftware.App/Services/SystemHealthSnapshotService.cs`
- Create: `src/OTPSoftware.App/ViewModels/SystemHealthViewModel.cs`
- Modify: `tests/OTPSoftware.Tests/SystemHealthTests.cs`

**Interfaces:**
- Consumes: `BackgroundMonitorService.GetMachineIoHealthSnapshots`, `ICameraImageService.GetHostCircuitSnapshots`, `IHistoryStore.DatabasePath`, `IHistoryStore.DatabaseGeneration`, `HistoryPersistenceCoordinator.DroppedBatchCount`/`DroppedRecordCount`/`IsStreamDirty("OTP" / "UnLoad")`, `ErrorLoggerService.ReadRecentLines`
- Produces:
  - `SystemHealthSnapshotService.CaptureSnapshot(...)` (plus `TryOpenLocalLogsFolder(string? logsDir)` validated with `SecurityPathValidator` and `FormatDiagnosticsReport(SystemHealthSnapshot snapshot, ILocalizationService localization)`)
  - `SystemHealthViewModel` (`IDisposable`, `RefreshCommand`, `CopyDiagnosticsCommand`, `OpenLogsFolderCommand`, `CloseCommand`, `RequestClose`, `MachineStreams`, `HostCircuits`, `RecentLogLines`, KPI card strings)

- [ ] **Step 1: Add failing RED test `SystemHealthViewModel_CapturesDbAndMemoryMetrics_FormatsDiagnostics_AndStopsTimerOnDispose` in `SystemHealthTests.cs`**
  - Verify DB size + `-wal` + `-shm` calculation (including missing DB returning `0` safely).
  - Verify `SystemHealthViewModel.RefreshAsync()` populates all 4 KPI summaries, grids, and log lines.
  - Verify `CopyDiagnosticsCommand` formats non-empty multi-section text cleanly via `ClipboardWriterOverride`.
  - Verify `OpenLogsFolderCommand` rejects UNC `logsDir` without launching explorer.
  - Verify `Dispose()` stops the `2s` refresh timer and sets `IsDisposed == true`.

- [ ] **Step 2: Implement `SystemHealthSnapshotService` & `SystemHealthViewModel` stubs -> confirm RED**

- [ ] **Step 3: Implement `SystemHealthSnapshotService` & `SystemHealthViewModel` (with `DispatcherTimer`, `LanguageChangedEventManager`, non-overlapping refresh guard `Interlocked.CompareExchange`)**

- [ ] **Step 4: Build and run `SystemHealthTests` to verify Task 3 GREEN**

---

### Task 4: `SystemHealthWindow`, Footer Trigger, DI Wiring & Localization Parity

**Files:**
- Create: `src/OTPSoftware.App/Views/SystemHealthWindow.xaml`
- Create: `src/OTPSoftware.App/Views/SystemHealthWindow.xaml.cs`
- Modify: `src/OTPSoftware.App/App.xaml`
- Modify: `src/OTPSoftware.App/Interfaces/IDialogService.cs`
- Modify: `src/OTPSoftware.App/Services/WpfDialogService.cs`
- Modify: `src/OTPSoftware.App/ViewModels/MainViewModel.cs`
- Modify: `src/OTPSoftware.App/MainWindow.xaml`
- Modify: `src/OTPSoftware.App/Resources/Languages/Strings.en.xaml`
- Modify: `src/OTPSoftware.App/Resources/Languages/Strings.vi.xaml`
- Modify: `src/OTPSoftware.App/Resources/Languages/Strings.zh.xaml`
- Modify: `tests/OTPSoftware.Tests/SystemHealthTests.cs`

**Interfaces:**
- Consumes: `SystemHealthViewModel`, `SystemHealthSnapshotService`, `TrackedWindowSlot<SystemHealthWindow>`
- Produces:
  - `MainViewModel.OpenSystemHealthCommand` (`ICommand`)
  - `IDialogService.ShowSystemHealthWindow(SystemHealthViewModel viewModel)`

- [ ] **Step 1: Add failing RED test `MainViewModel_OpenSystemHealthCommand_ReusesActiveSlotAndDisposesOnShutdown` in `SystemHealthTests.cs`**

- [ ] **Step 2: Implement UI (`SystemHealthWindow.xaml/.cs`, `IconHealthGeometry` in `App.xaml`, `btnSystemHealth` in `MainWindow.xaml`, `IDialogService`/`WpfDialogService`, `MainViewModel.OpenSystemHealthCommand` & cleanup on `Dispose`, and EN/VI/ZH resource strings)**

- [ ] **Step 3: Full verification after final edit:**
  - Run: `dotnet build OTPSoftware.sln --no-restore --disable-build-servers -m:1 --nologo` -> Expected: 0 warnings, 0 errors.
  - Run: `dotnet test tests\OTPSoftware.Tests\OTPSoftware.Tests.csproj --no-build --disable-build-servers --verbosity minimal` (`BypassSandbox: true` if VSTest blocks loopback in sandbox) -> Expected: all tests pass (0 failed, 0 skipped, including `LocalizationAndCommandsP3Tests` & `SystemHealthTests`).
  - Run: `dotnet run --project src/OTPSoftware.App/OTPSoftware.App.csproj --no-build -c Debug -- --validate-startup` -> Expected: `STARTUP_VALIDATION_SUCCESS`.
