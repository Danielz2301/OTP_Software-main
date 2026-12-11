<div align="center">

# ⚡ OTP Software

**High-Throughput Multi-Machine OTP & AOI Production Line Monitor for Windows**

Real-time SMB/local log tailing, 15-day rolling SQLite WAL history, PMNT lot containment, live end-of-shift forecasting, optical SPC (`Cp`/`Cpk`), 2D AOI spatial defect heatmaps, and automated HTML/CSV shift reports.

[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4?style=flat-square&logo=dotnet&logoColor=white)](global.json)
[![C# 14](https://img.shields.io/badge/C%23-14-239120?style=flat-square)](Directory.Build.props)
[![Platform](https://img.shields.io/badge/Platform-WPF%20%C2%B7%20win--x64-0078D4?style=flat-square&logo=windows&logoColor=white)](src/OTPSoftware.App/OTPSoftware.App.csproj)
[![SQLite WAL](https://img.shields.io/badge/Storage-SQLite%20WAL%20(15d)-003B57?style=flat-square&logo=sqlite&logoColor=white)](src/OTPSoftware.Core/OTPSoftware.Core.csproj)
[![Tests](https://img.shields.io/badge/Tests-xUnit%202.9.3-512BD4?style=flat-square)](tests/OTPSoftware.Tests/OTPSoftware.Tests.csproj)
[![Languages](https://img.shields.io/badge/UI-EN%20%7C%20%E4%B8%AD%E6%96%87%20%7C%20VI-0EA5E9?style=flat-square)](src/OTPSoftware.App/Resources/Languages/Strings.en.xaml)

[Overview](#overview) •
[Architecture](#architecture) •
[Core Features](#core-features) •
[Workstation Windows](#workstation-windows) •
[Quick Start](#quick-start) •
[Configuration](#configuration) •
[Project Layout](#project-layout)

</div>

---

## Overview

**OTP Software** is a `.NET 10` / `C# 14` WPF MVVM desktop workstation engineered for continuous **24/7 OTP & AOI optical inspection lines** (defaulting to combined monitoring across `MMAPI120` and `MMAPI110`, with dynamic N-machine support). It pairs zero-allocation UTF-8 log tailing and local SQLite WAL persistence with virtualized DataGrid rendering (`200k–500k+` panel scale), rapid PMNT jig containment export, live shift pace forecasting, and system health diagnostics.

### Why Teams Use It

| Capability | What It Delivers |
| :--- | :--- |
| ⚡ **Low-Latency Multi-Line Tailing** | Combines `FileSystemWatcher` + `2,000 ms` `PeriodicTimer` fallback with TCP/445 SMB probes, host circuit breakers, and `16 MB` bounded tick catch-up across `OTP_1.log`, `UnLoad_1.log`, and `MES_1.log`. |
| 💾 **15-Day Rolling SQLite WAL** | Schema v2 SQLite store (`PRAGMA journal_mode = WAL`) with single-writer channel batching (`up to 2,000` rows/batch), FNV-1a delta checkpoints, Day-16 lockstep pruning, and auto corruption rebuild. |
| 🛡️ **PMNT Lot Containment** | Paste comma-, space-, semicolon-, or newline-delimited PMNT codes directly into the PMNT filter (or right-click **Add PMNT to filter**) and export a deduplicated 11-column quarantine CSV. |
| 📈 **Live Shift Forecast & SPC** | Projects combined end-of-shift output (`2,700–3,500` target band) and trailing 60-minute weighted NG% outlook alongside 4 interactive `DrawingVisual` analytics modes (`Cp`/`Cpk`, Pareto, Hourly, Timeline). |
| 📋 **Automated Shift & Daily Reports** | Auto-generates printable HTML5 (Print-to-PDF) and formula-safe CSV reports at Day/Night shift rollover (`08:30` / `20:30`) or on demand from the toolbar. |
| 🩺 **System Health Diagnostics** | Dedicated live monitor for RAM Working Set / Managed Heap, evicted count, SQLite DB + WAL + SHM footprint, per-stream SMB I/O latencies, circuit breaker cooldowns, and `gui-error.log` tail. |

---

## Architecture

```mermaid
flowchart LR
    subgraph Sources["Shop-Floor Log & Camera Shares (Local / SMB)"]
        OTP["OTP_1.log + *.N.log"]
        UNLOAD["UnLoad_1.log"]
        MES["MES_1.log"]
        CAM["Camera Shares (A1/A2 · B1/B2)"]
    end

    subgraph Core["OTPSoftware.Core (net10.0)"]
        TAIL["LogTailReaderService (UTF-8 Pre-Filter)"]
        ENRICH["UnloadEnrichmentStore (Up to 20 Runs/Panel)"]
        SQLITE[("SqliteHistoryStore (15-Day WAL v2)")]
        ANALYTICS["Filter · KPI · Forecast · SPC · Heatmap"]
        REPORTS["ShiftReportService · ExportService"]
    end

    subgraph UI["OTPSoftware.App (WPF MVVM · net10.0-windows)"]
        MAIN["MainWindow (Virtualized Grid + Forecast + Alerts)"]
        DETAIL["MesDetailWindow (Optical Specs + 2D AOI + Cam A1/A2·B1/B2)"]
        CHARTS["ErrorTrendChartWindow (4 DrawingVisual Modes)"]
        HEATMAP["ShiftHeatmapWindow (32x18 Hotspot Map)"]
        HEALTH["SystemHealthWindow (RAM · WAL · SMB I/O · Logs)"]
    end

    OTP --> TAIL
    UNLOAD --> TAIL
    TAIL --> ENRICH
    TAIL --> SQLITE
    SQLITE --> ANALYTICS
    ENRICH --> ANALYTICS
    MES -. "Fallback Chunked Scan" .-> DETAIL
    CAM --> MAIN
    CAM --> DETAIL
    ANALYTICS --> MAIN
    ANALYTICS --> CHARTS
    ANALYTICS --> HEATMAP
    ANALYTICS --> REPORTS
    TAIL -. "I/O & Breaker Metrics" .-> HEALTH
    SQLITE -. "DB/WAL Footprint" .-> HEALTH
```

---

## Core Features

### 1. Real-Time Log Ingestion & Bidirectional Enrichment
- **Hybrid File Monitoring (`BackgroundMonitorService`):** Merges OS `FileSystemWatcher` events with a `2,000 ms` `PeriodicTimer` fallback, `TimeProvider`-backed SMB host cooldown circuit breakers, and capped `16 MB` per-tick tail reads.
- **Zero-Allocation Streaming (`LogTailReaderService`):** Scans raw UTF-8 byte spans for `"Send UI information:"` (`UnLoad_1.log`) and `START`/`END` blocks (`OTP_1.log`) prior to UTF-16 decoding, discovers 15-day rotated archives (`*.1.log`..`*.N.log`), caps simultaneously pinned handles (`<= 32`), and prunes out-of-window archives.
- **Bidirectional Matching (`UnloadEnrichmentStore`):** Retains up to `20` optical/AOI runs per `(Machine, PanelName)` so superseding AOI updates and multi-retest panels reconcile regardless of whether `OTP_1.log` or `UnLoad_1.log` flushes first.
- **"0-SMB First" MES & SPC Lookup (`MesDetailService` & `SpcMesCacheCoordinator`):** Reads optical measurements from in-memory `UnLoad` records first, then local SQLite history, falling back to reverse chunked `MES_1.log` scanning with transaction-scoped `SEND`/`RECV` pairing (`<= 30s` header window).

### 2. 15-Day Rolling SQLite WAL Persistence
- **Local WAL Store (`SqliteHistoryStore`):** Stores `units`, `unload_runs`, and `sync_checkpoints` (schema v2, `WAL`, `auto_vacuum = INCREMENTAL`) with automatic database corruption quarantine and rebuild recovery.
- **Single-Writer Channel (`HistoryPersistenceCoordinator`):** Coalesces writes in batches of up to `2,000` rows, flushes cleanly on exit, and stores FNV-1a 64-bit head/tail fingerprints (`SafeCheckpointOffset`) only when no persistence drop or reset occurred—enabling fast incremental catch-up on **Data** reloads.
- **Network Drive Redirection & Midnight Rollover:** Automatically stores `otp-history.db` under `%LOCALAPPDATA%\OTPSoftware\data\` when `<AppRootDir>` is on a UNC share or mapped network drive, and prunes expired Day-1 rows cleanly across SQLite (`5,000`-row chunks) and RAM at midnight rollover.

### 3. Three-Stage Filtering, KPI Sync & PMNT Lot Containment
- **Stage 1–2 Scope:** Machine selector, `This Shift` / `Today` presets, `Panel` substring filter, and multi-token **PMNT** search (delimited by `,`, `;`, space, tab, or newline). Right-click any grid row for one-click **Filter by this PMNT** or **Add PMNT to filter**.
- **Quarantine CSV Export:** Exports a deduplicated panel containment list (`PanelName`, `BluName`, `Machines`, `Pmnts`, `RunCount`, `FirstSeen`, `LastSeen`, `LotResult`, `Errors`, `AoiResult`, `AoiDefectCode`) for suspected jig containment.
- **Stage 3 Display Filters:** `All | NG | OK` pills plus expandable **More Filters** (`API Result`: `All / API NG / API OK / Escape (OTP OK + API NG) / Any NG`; `OTP Defect`: `All / XYLV / POWERON / POWEROFF / FLICKER`; `API Defect Code`) with automatic conflict resolution.
- **Accurate KPI & Fixture Streaks (`StatisticsService`):** Keeps `% NG` anchored to unfiltered `TotalScope` (`ScopeUnits.Count`) and evaluates consecutive-NG PMNT jig streaks (`3` by default) on the full unfiltered `ScopeUnits` stream so alerts never hide behind active display filters.

### 4. Live Shift Forecast & Automated Reporting
- **Live Shift Forecast (`ShiftForecastService`):** Tracks active shift progress (`08:30–20:30` Day / `20:30–08:30` Night), applies a `15-minute` shift-start sampling warmup, projects combined end-of-shift throughput against the `2,700–3,500` target band, and blends recent `60-minute` defect trends into projected NG% (`Normal < 2.0%`, `Warning >= 2.0%`, `Critical >= 5.0%`).
- **Auto & Manual Shift/Daily Reports (`ShiftReportService`):** Saves `YYYYMMDD_DAY`, `YYYYMMDD_NIGHT`, and `YYYYMMDD_DAILY` summaries as standalone Print-to-PDF HTML5 reports and formula-safe CSV files under `reports/`, complete with KPI summary, machine breakdown, PMNT Pareto, hourly throughput, 32x18 AOI heatmap, optical SPC (`White_Lv`, `White_x`, `White_y`, `CCT`, `Contrast`, `NTSC`, `Flk`, `Black_Lv`, `Green_Lv`, `Red_Lv`, `Blue_Lv`, `L0_Lv`), and up to `200` NG sample rows.

---

## Workstation Windows

| Window | Purpose & Highlights | Source |
| :--- | :--- | :--- |
| **Main Console** | KPI strip, Live Shift Forecast bar, consecutive-NG alert banner with jump-to-latest-NG, virtualized DataGrid (`2,048`-row LRU cache), context-menu **Open Camera Folder** split by side (`A1`/`A2` on `MMAPI110`, `B1`/`B2` on `MMAPI120`), PMNT containment export, and instant `EN / 中文 / VI` UI switching. | [`MainWindow.xaml`](src/OTPSoftware.App/MainWindow.xaml) |
| **MES Optical Detail** | Per-panel optical table checked against built-in or custom `mesSpecs`, multi-run selector, interactive 2D AOI spatial defect map (`AoiSpatialMapCanvas`), and dual camera folder launch (`A1`/`A2`, `B1`/`B2`, or `CameraLogPath`). | [`MesDetailWindow.xaml`](src/OTPSoftware.App/Views/MesDetailWindow.xaml) |
| **Error Trend & SPC Charts** | Custom `DrawingVisual` zoom/pan chart canvas with 4 modes: **(1)** Cumulative Defect Timeline, **(2)** Defect Pareto (80/20), **(3)** Hourly Throughput & NG Rate, and **(4)** Optical SPC Histogram & Gaussian Curve with `Cp` / `Cpk`. | [`ErrorTrendChartWindow.xaml`](src/OTPSoftware.App/Views/ErrorTrendChartWindow.xaml) |
| **Shift AOI Heatmap** | Modeless shift-wide `32×18` AOI spatial defect density map (`750 ms` throttled sync) paired with a ranked hotspot panel table and drill-down into `MesDetailWindow`. | [`ShiftHeatmapWindow.xaml`](src/OTPSoftware.App/Views/ShiftHeatmapWindow.xaml) |
| **System Health** | Live telemetry cards and grids for Working Set / Managed Heap RAM, EVICT count, SQLite DB + WAL + SHM disk size, dropped batch metrics, per-machine SMB I/O latencies, camera host circuit breakers, and recent `gui-error.log` lines. | [`SystemHealthWindow.xaml`](src/OTPSoftware.App/Views/SystemHealthWindow.xaml) |

---

## Quick Start

### Prerequisites
- **OS:** Windows 10 / 11 (`win-x64`)
- **SDK:** [.NET 10 SDK](https://dotnet.microsoft.com/download) (`10.0.100` or newer, enforced by [`global.json`](global.json))

### Build, Test & Publish

```powershell
# 1. Build the solution
dotnet build OTPSoftware.sln --nologo

# 2. Run headless WPF / XAML / DI startup check (prints STARTUP_VALIDATION_SUCCESS, writes no state)
dotnet run --project src/OTPSoftware.App/OTPSoftware.App.csproj -c Release -- --validate-startup

# 3. Execute the xUnit test suite
dotnet test tests/OTPSoftware.Tests/OTPSoftware.Tests.csproj --verbosity minimal

# 4. Publish self-contained single-file executable (win-x64)
dotnet publish src/OTPSoftware.App/OTPSoftware.App.csproj -p:PublishProfile=win-x64 -o ./publish
```

### Command-Line Options (`OTPSoftware.App.exe`)

Switches accept `-`/`--`/`/` prefixes with space, `=`, or `:` value separators (or positional args `<log1> <log2> <appRoot>`):

| Switch | Alias | Purpose |
| :--- | :--- | :--- |
| `--InitialLogFile <path>` | `--LogFile <path>` | Override initial `OTP_1.log` path for Machine 1 on startup |
| `--InitialLogFile2 <path>` | `--LogFile2 <path>` | Override initial `OTP_1.log` path for Machine 2 on startup |
| `--AppRootDir <dir>` | `--RootDir <dir>` | Explicitly set `<AppRootDir>` for `config/`, `data/`, `reports/`, and `logs/` |
| `--validate-startup` | — | Run 500 ms headless WPF smoke check and exit with code `0` or `1` |

---

## Configuration

### [`config/settings.json`](config/settings.json)

Copied beside the application output directory (`PreserveNewest`). Omitting keys or removing the file safely falls back to built-in defaults in `SettingsService` and `MesDetailService`.

```json
{
  "machines": [
    {
      "name": "MMAPI120",
      "enabled": true,
      "color": "#74B9FF",
      "bgColor": "#1B3B52",
      "logPath": "\\\\192.168.100.120\\Log\\LogOTP\\OTP_1.log",
      "mesLogPath": "\\\\192.168.100.120\\Log\\MES_LOG\\MES_1.log",
      "unloadLogPath": "\\\\192.168.100.120\\Log\\MES_LOG\\UnLoad_1.log",
      "images": [
        { "root": "\\\\192.168.100.120\\Image_Log", "code": "B1" },
        { "root": "\\\\192.168.100.120\\Image_Log", "code": "B2" }
      ]
    },
    {
      "name": "MMAPI110",
      "enabled": true,
      "color": "#55EFC4",
      "bgColor": "#163F3B",
      "logPath": "\\\\192.168.100.110\\Log\\LogOTP\\OTP_1.log",
      "mesLogPath": "\\\\192.168.100.110\\Log\\MES_LOG\\MES_1.log",
      "unloadLogPath": "\\\\192.168.100.110\\Log\\MES_LOG\\UnLoad_1.log",
      "images": [
        { "root": "\\\\192.168.100.110\\Image_Log", "code": "A1" },
        { "root": "\\\\192.168.100.110\\Image_Log", "code": "A2" }
      ]
    }
  ],
  "mesSpecs": {
    "White_Lv": { "min": 420.0, "max": 600.0, "spec": "420 ~ 600" }
  },
  "tuning": {
    "realtimePollMs": 2000,
    "consecutiveNgThreshold": 3,
    "historyRetentionDays": 15,
    "autoReportEnabled": true,
    "shiftTargetMin": 2700,
    "shiftTargetMax": 3500
  }
}
```

<details>
<summary><strong>Configurable <code>tuning</code> Defaults & Clamped Operational Bounds</strong></summary>

| Key | Default | Allowed Range | Purpose |
| :--- | :--- | :--- | :--- |
| `realtimePollMs` | `2000` | `250..60000` | Fallback polling interval (ms) |
| `filterDebounceMs` | `150` | `0..5000` | UI search debounce delay (ms) |
| `logHostTimeoutMs` / `imageHostTimeoutMs` | `1500` / `1200` | `200..15000` | SMB TCP/445 probe timeouts (ms) |
| `consecutiveNgThreshold` | `3` | `1..100` | Consecutive NG streak to raise PMNT jig alarm |
| `dayShiftStartHour` / `dayShiftStartMinute` | `8` / `30` | `0..23` / `0..59` | Day shift start (`08:30` default) |
| `nightShiftStartHour` / `nightShiftStartMinute` | `20` / `30` | `0..23` / `0..59` | Night shift start (`20:30` default) |
| `historyRetentionDays` | `15` | `1..15` | Rolling SQLite + archive calendar window |
| `maxRetainedUnits` | `0` | `0..2000000` | Optional in-RAM eviction cap (`0` = 15-day window only) |
| `autoReportEnabled` / `autoReportDirectory` | `true` / `null` | bool / safe path | Auto shift/daily report toggle & custom output folder |
| `shiftTargetMin` / `shiftTargetMax` | `2700` / `3500` | `100..1000000` | Combined line shift volume target band |

</details>

### Runtime Files & Folders

| Path | Role | Lifecycle |
| :--- | :--- | :--- |
| `config/settings.json` | Machine paths, camera codes (`A1`/`A2`, `B1`/`B2`), `mesSpecs`, and `tuning` | Versioned default template |
| `config/user-state.json` | Last selected language (`en`/`zh`/`vi`), `AutoScroll`, `SoundAlert`, machine toggles | Saved on normal exit (gitignored) |
| `data/otp-history.db` | 15-day SQLite WAL store (redirects to `%LOCALAPPDATA%\OTPSoftware\data\` on UNC shares) | Auto-managed runtime DB |
| `reports/` | Generated HTML5 & CSV shift/daily reports (`YYYYMMDD_DAY`, `_NIGHT`, `_DAILY`) | Auto-created on rollover/export |
| `logs/gui-error.log` | Size-rotated unhandled error & background monitor diagnostics | Managed by `ErrorLoggerService` |

---

## Project Layout

<details>
<summary><strong>Explore Solution & Source Organization</strong></summary>

```text
OTPSoftware.sln
├── Directory.Build.props                   # Shared C# 14, Nullable, ImplicitUsings & embedded PDB settings
├── global.json                             # .NET 10 SDK floor (10.0.100, latestFeature roll-forward)
├── NuGet.Config                            # NuGet package source configuration
├── config/settings.json                    # Machine endpoints, A1/A2 · B1/B2 camera shares & tuning defaults
└── src/
    ├── OTPSoftware.Core/                   # UI-agnostic domain, parsing, analytics, persistence & security (net10.0)
    │   ├── Caching/                        # Bounded thread-safe LruMemoryCache
    │   ├── Display/                        # GuiDisplayState, DisplayRowViewModel & VirtualizingDisplayRowList (2,048-row LRU)
    │   ├── Helpers/                        # SecurityPathValidator, FileIoRetryHelper, LogFileFamilyHelper
    │   ├── Interfaces/                     # Service contracts (ILogTailReaderService, IHistoryStore, IShiftReportService, ...)
    │   ├── Models/                         # Domain records, AOI/SPC models, ContainmentPanelRecord, ShiftForecastModels, ...
    │   └── Services/                       # LogParserService, LogTailReaderService (+ Streaming / Utf8Filter),
    │                                       # UnloadLogParserService, UnloadEnrichmentStore, MesDetailService (+ LogScanning),
    │                                       # AoiDefectDictionaryService, AoiSpatialHeatmapBuilder, CameraImageService,
    │                                       # UnitFilterService, StatisticsService (+ Spc), ShiftForecastService,
    │                                       # ShiftReportService, ExportService, SettingsService, SqliteHistoryStore
    └── OTPSoftware.App/                    # WPF MVVM desktop client (net10.0-windows, WinExe)
        ├── Converters/                     # HexToFrozenBrushConverter
        ├── Interfaces/                     # IDialogService, ILocalizationService
        ├── Properties/PublishProfiles/     # Self-contained single-file publish profile (win-x64.pubxml)
        ├── Resources/Languages/            # Runtime XAML dictionaries (Strings.en.xaml, Strings.vi.xaml, Strings.zh.xaml)
        ├── Services/                       # BackgroundMonitorService (+ Realtime / Inspection), HistoryPersistenceCoordinator,
        │                                   # SpcMesCacheCoordinator, SystemHealthSnapshotService, LocalizationService, ...
        ├── ViewModels/                     # MainViewModel (+ Filtering / Forecast / Polling / Reports), DisplayStateViewModel,
        │                                   # GridActionsViewModel, ChartViewModel, MesDetailViewModel, ShiftHeatmapViewModel,
        │                                   # SystemHealthViewModel, MachineRowViewModel
        └── Views/                          # MainWindow, MesDetailWindow, ShiftHeatmapWindow, ErrorTrendChartWindow,
                                            # SystemHealthWindow, ChartCanvasRenderer, AoiSpatialMapCanvas
```

</details>

---

## Security & Data Integrity

- **Path Traversal & Untrusted UNC Guard (`SecurityPathValidator`):** Validates all log, AOI dictionary, report, and camera share operations against configured roots while blocking relative traversal (`..`), Windows device namespaces (`\\.\`, `\\?\`), reserved device names, and untrusted UNC hosts.
- **XML & Spreadsheet Hardening:** Rejects XML DTD/entity declarations (`<!DOCTYPE`, `<!ENTITY`) when parsing `MES_1.log` / `UnLoad_1.log`, and neutralizes OWASP CSV formula injection prefixes (`=`, `+`, `-`, `@`, `|`, `\t`, `\r`, `\n`, including multiline triggers) in `ExportService` and `ShiftReportService`.
- **Resilient Atomic Persistence & UI Fault Guard:** Writes reports and CSV exports atomically via sibling temp files with sharing retries (`FileIoRetryHelper`), protects UI stability with storm-throttled exception handling, and fails fast on fatal runtime exceptions.
