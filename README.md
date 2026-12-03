# OTP Software

High-throughput WPF desktop application (`.NET 10`, C# 14, MVVM) for multi-machine **OTP** and **AOI** production line monitoring. Combines real-time SMB/local log tailing (`OTP_1.log`, `UnLoad_1.log`, `MES_1.log`), 15-day rolling SQLite WAL persistence, three-stage filtering, SPC optical capability analytics (`Cp` / `Cpk`), and 2D spatial AOI defect heatmaps.

---

## Project Layout

```text
OTPSoftware.sln
├── Directory.Build.props                   # Shared C# 14, Nullable, ImplicitUsings & embedded PDB configuration
├── NuGet.Config                            # NuGet package source configuration
├── global.json                             # .NET 10 SDK floor (10.0.100, latestFeature roll-forward)
├── .gitignore                              # Excludes build outputs & local runtime state (data/, logs/, user-state.json)
├── config/
│   └── settings.json                       # Machine definitions, log/camera roots & optional MES spec overrides
└── src/
    ├── OTPSoftware.Core/                   # UI-agnostic domain, parsing, analytics, persistence & security (net10.0)
    │   ├── Caching/                        # Bounded thread-safe LruMemoryCache
    │   ├── Display/                        # GuiDisplayState, DisplayRowViewModel & VirtualizingDisplayRowList (2,048-row LRU)
    │   ├── Helpers/                        # SecurityPathValidator, FileIoRetryHelper, LogFileFamilyHelper
    │   ├── Interfaces/                     # Core service contracts (ILogTailReaderService, IStatisticsService, IHistoryStore, ...)
    │   ├── Models/                         # Domain records, filter/chart/SPC models, configuration & JSON source-gen contexts
    │   └── Services/                       # LogParserService, LogTailReaderService (+ Streaming / Utf8Filter),
    │                                       # UnloadLogParserService, UnloadEnrichmentStore, MesDetailService (+ LogScanning),
    │                                       # AoiDefectDictionaryService, AoiSpatialHeatmapBuilder, CameraImageService,
    │                                       # UnitFilterService, StatisticsService (+ Spc), SettingsService,
    │                                       # ExportService, SqliteHistoryStore
    └── OTPSoftware.App/                    # WPF MVVM desktop client (net10.0-windows, WinExe)
        ├── Converters/                     # HexToFrozenBrushConverter
        ├── Interfaces/                     # UI abstractions (IDialogService, ILocalizationService)
        ├── Properties/PublishProfiles/     # Self-contained single-file publish profile (win-x64.pubxml)
        ├── Resources/Languages/            # Runtime localization dictionaries (Strings.en.xaml, Strings.vi.xaml, Strings.zh.xaml)
        ├── Services/                       # BackgroundMonitorService (+ Realtime / Inspection / BackgroundMonitorModels),
        │                                   # HistoryPersistenceCoordinator, SpcMesCacheCoordinator,
        │                                   # LocalizationService, ErrorLoggerService, WpfDialogService
        ├── ViewModels/                     # MainViewModel (+ Filtering / Polling), DisplayStateViewModel, GridActionsViewModel,
        │                                   # MachineRowViewModel, ChartViewModel (+ ChartRenderModels),
        │                                   # MesDetailViewModel, ShiftHeatmapViewModel, AoiSpatialViewModels
        └── Views/                          # MainWindow, MesDetailWindow, ShiftHeatmapWindow, ErrorTrendChartWindow,
                                            # Charts/ChartCanvasRenderer, Inspectors/AoiSpatialMapCanvas
```

---

## Key Capabilities & Architecture

### 1. Multi-Machine Real-Time Log Ingestion & Enrichment
- **Hybrid File Monitoring (`BackgroundMonitorService`):** Combines `FileSystemWatcher` notifications with a `PeriodicTimer` fallback (`2,000 ms` default), `16 MB` per-tick tail catch-up bounds, SMB TCP/445 reachability pre-checks, and `TimeProvider`-driven cooldown circuit-breakers.
- **Zero-Allocation Streaming & Archive Pruning (`LogTailReaderService`):** Pre-filters raw UTF-8 byte streams (`"Send UI information:"` marker for `UnLoad_1.log` and `START`/`END` blocks for `OTP_1.log`) before UTF-16 decoding, discovers full 15-day rotated archive families (`*.1.log`..`*.N.log`) while bounding simultaneous pinned handles (`<= 32`), and prunes out-of-window archives via timestamp margins.
- **Bidirectional Multi-Run Enrichment (`UnloadEnrichmentStore` & `MainViewModel`):** Indexes all retained runs per `(Machine, PanelName)` (`_unitsByMachinePanel`, up to `20` runs per panel in `UnloadEnrichmentStore`) so single-run superseding AOI updates and multi-retest panels match accurately regardless of whether `OTP_1.log` or `UnLoad_1.log` flushes first.
- **Tiered MES Inspection & "0-SMB First" SPC (`MesDetailService` & `SpcMesCacheCoordinator`):** Resolves per-panel optical measurements from in-memory `UnLoad` records first, then local SQLite history, and finally chunked reverse `MES_1.log` scanning with transaction-scoped `SEND`/`RECV` pairing (`<= 30s` local header window). SPC histograms reuse embedded `UnLoad` optical values directly without touching SMB `MES_1.log` when `UnLoad_1.log` is healthy.

### 2. 15-Day Rolling SQLite WAL History & Incremental Checkpoints
- **Local WAL Store (`SqliteHistoryStore`):** Persists `units`, `unload_runs`, and `sync_checkpoints` (schema v2, `PRAGMA journal_mode = WAL`, `PRAGMA auto_vacuum = INCREMENTAL`) over a rolling 15-calendar-day window with automatic corruption quarantine and database rebuild recovery.
- **Single-Writer Persistence & Dirty-Latch Barrier (`HistoryPersistenceCoordinator`):** Coalesces writes through a bounded `Channel` (`up to 2,000` rows/batch), flushes cleanly on shutdown, and records FNV-1a 64-bit head/tail stream fingerprints (`SafeCheckpointOffset`) only when no persistence drop or generation reset occurred—enabling fast delta catch-up on subsequent **`Data`** loads.
- **Rolling Day-16 Retention:** Purges expired Day-1 rows from SQLite (`5,000`-row chunks) and prunes in-RAM collections (`GuiDisplayState`, `UnloadEnrichmentStore`, `_unitsByMachinePanel`) in lockstep at midnight rollover.

### 3. Three-Stage Filtering, KPI Synchronization & 200k–500k Scale
- **Scope & Advanced Stage-3 Filters (`UnitFilterService` & `GuiDisplayState`):**
  - *Stage 1–2 Scope:* Machine selector, `This Shift` / `Today` live presets, and `PMNT` / `Panel` substring filters.
  - *Stage 3 Display:* `All | NG | OK` status pills plus collapsible **More Filters** (`API Result`: `All / API NG / API OK / Escape (OTP OK + API NG) / Any NG`, `OTP Defect`: `All / XYLV / PowerOn / PowerOff / Flicker`, and `API Defect Code` search) with automatic contradiction resolution.
- **KPI & Fixture Safety Alarm Alignment (`StatisticsService`):** Synchronizes `Total Tested`, `OK`, `NG`, and the four OTP defect counters with the active Stage-3 display filter while keeping `TotalScope` (`ScopeUnits.Count`) as the `% NG` denominator and keeping physical PMNT consecutive-NG streaks (`AlarmPmnts`) evaluated across the full unfiltered `ScopeUnits` stream.
- **UI Virtualization & Off-Thread Snapshots:** Binds `MainWindow` DataGrid to `VirtualizingDisplayRowList` (`2,048`-row LRU cache, pixel recycling), offloads filtering (`AllUnits > 5,000`), statistics (`ScopeUnits > 2,000`), and spatial heatmap builds (`NGs > 500`) to `Task.Run` with generation cancellation, and freezes all `Brush`/`Pen`/`Geometry` primitives.

### 4. Workstation Views & Multilingual Localization
- **`MainWindow`:** Live monitoring dashboard, consecutive-NG alert banner with one-click latest-NG inspection, camera endpoint health status, CSV export, clipboard actions, and instant runtime switching across **English (`en`)**, **Vietnamese (`vi`)**, and **Chinese (`zh`)**.
- **`MesDetailWindow`:** Per-panel optical parameter table evaluated against built-in or custom `mesSpecs`, multi-run selector, interactive 2D AOI spatial defect map (`AoiSpatialMapCanvas` + `GeneralCfg` machine dictionaries), and camera image folder launcher (`B1`/`B2`, `A1`/`A2`, or `CameraLogPath`).
- **`ShiftHeatmapWindow`:** Modeless shift-wide AOI spatial density map (`750 ms` throttled live sync) and top hotspot panel table with drill-down into `MesDetailWindow`.
- **`ErrorTrendChartWindow`:** Custom `DrawingVisual` zoom/pan chart renderer (`ChartCanvasRenderer`) with four modes:
  1. **Cumulative Defect Timeline**
  2. **Defect Pareto (80/20)**
  3. **Hourly Throughput & NG Rate Trend** (shift boundaries `08:30–20:30` and `20:30–08:30`)
  4. **SPC Parameter Histogram & Gaussian Curve** (`White_Lv`, `Black_Lv`, `Green_Lv`, `Red_Lv`, `Blue_Lv`, `L0_Lv`, `Flk` with `Cp` / `Cpk`)

### 5. Security & Data Integrity
- **Trusted Path Boundary (`SecurityPathValidator`):** Enforces configured local/UNC roots and rejects relative traversal (`..`), Windows device namespaces (`\\.\`, `\\?\`), and untrusted external UNC hosts across log readers, `AoiDefectDictionaryService`, and `CameraImageService`.
- **XML & CSV Hardening:** Rejects XML DTD/entity declarations (`<!DOCTYPE`, `<!ENTITY`) in `MES_1.log` and `UnLoad_1.log` payloads, and neutralizes spreadsheet formula-injection prefixes (`=`, `+`, `-`, `@`, `\t`, `\r`) in `ExportService`.

---

## Prerequisites

- **OS:** Windows 10/11 (`win-x64`)
- **SDK:** [.NET 10 SDK](https://dotnet.microsoft.com/download) (`10.0.100` or newer)

---

## Build, Validate & Publish

```powershell
# Build the entire solution (0 warnings, 0 errors)
dotnet build OTPSoftware.sln --nologo

# Run headless WPF startup validation (renders MainWindow for 500ms without writing runtime state, prints STARTUP_VALIDATION_SUCCESS)
dotnet run --project src/OTPSoftware.App/OTPSoftware.App.csproj -c Release -- --validate-startup

# Publish self-contained single-file executable using the bundled win-x64 profile
dotnet publish src/OTPSoftware.App/OTPSoftware.App.csproj -p:PublishProfile=win-x64 -o ./publish
```

### Command-Line Options (`OTPSoftware.App.exe`)

| Option | Description |
| :--- | :--- |
| `--LogFile <path>` / `--InitialLogFile <path>` | Override initial `OTP_1.log` path for Machine 1 on startup |
| `--LogFile2 <path>` / `--InitialLogFile2 <path>` | Override initial `OTP_1.log` path for Machine 2 on startup |
| `--AppRootDir <dir>` / `--RootDir <dir>` | Explicitly set `<AppRootDir>` for `config/`, `data/`, and `logs/` |
| `--validate-startup` | Execute headless WPF/DI/XAML startup check and exit with code `0` (`STARTUP_VALIDATION_SUCCESS`) or `1` |

---

## Configuration & Runtime Files

- **`config/settings.json`** *(copied alongside published executable)*: Defines monitored `machines` (`name`, `enabled`, `color`, `bgColor`, `logPath`, `mesLogPath`, `unloadLogPath`, `images`) and optional `mesSpecs` parameter threshold overrides (`min`, `max`, `spec`). Deleting the file or omitting keys falls back to built-in `SettingsService` / `MesDetailService` defaults.
- **`config/user-state.json`** *(runtime state)*: Stores per-user session preferences (`Language`, `AutoScroll`, `SoundAlert`, machine path/enable overrides) on normal window close.
- **`data/otp-history.db`** *(runtime state)*: Rolling 15-day SQLite WAL database under `<AppRootDir>\data\otp-history.db` (automatically redirected to `%LOCALAPPDATA%\OTPSoftware\data\otp-history.db` if `<AppRootDir>` is on a UNC share or mapped network drive).
- **`logs/gui-error.log`** *(runtime state)*: Size-rotated diagnostic and exception log managed by `ErrorLoggerService`.
