using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using OTPSoftware.App.Interfaces;
using OTPSoftware.Core.Helpers;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;

namespace OTPSoftware.App.Services;

/// <summary>
/// Captures process memory, SQLite storage sizes, SMB read telemetry, host circuit breakers,
/// and recent error log entries off the UI thread, and validates local log folder launches.
/// </summary>
public static class SystemHealthSnapshotService
{
    public static SystemHealthSnapshot CaptureSnapshot(
        int ramUnitsCount,
        int ramEvictedCount,
        IReadOnlyList<MachineIoStreamDescriptor>? configuredStreams,
        BackgroundMonitorService backgroundMonitor,
        ICameraImageService cameraImageService,
        IHistoryStore? historyStore,
        HistoryPersistenceCoordinator? historyCoordinator,
        ErrorLoggerService errorLogger,
        TimeProvider timeProvider,
        int slowThresholdMs = 5000,
        int maxLogLines = 40)
    {
        ArgumentNullException.ThrowIfNull(backgroundMonitor);
        ArgumentNullException.ThrowIfNull(cameraImageService);
        ArgumentNullException.ThrowIfNull(errorLogger);
        ArgumentNullException.ThrowIfNull(timeProvider);

        double workingSetMb = Math.Round(Environment.WorkingSet / (1024.0 * 1024.0), 1);
        double managedHeapMb = Math.Round(GC.GetTotalMemory(forceFullCollection: false) / (1024.0 * 1024.0), 1);

        string dbPath = historyStore?.DatabasePath ?? string.Empty;
        long dbBytes = TryGetFileLengthSafe(dbPath);
        long walBytes = string.IsNullOrEmpty(dbPath) ? 0L : TryGetFileLengthSafe(dbPath + "-wal");
        long shmBytes = string.IsNullOrEmpty(dbPath) ? 0L : TryGetFileLengthSafe(dbPath + "-shm");

        bool isDirty = historyCoordinator is not null &&
            (historyCoordinator.IsStreamDirty("OTP") || historyCoordinator.IsStreamDirty("UnLoad"));

        return new SystemHealthSnapshot
        {
            CapturedAtLocal = timeProvider.GetLocalNow().DateTime,
            WorkingSetMb = workingSetMb,
            ManagedHeapMb = managedHeapMb,
            RamUnitsCount = ramUnitsCount,
            RamEvictedCount = ramEvictedCount,
            ActiveWatchersCount = backgroundMonitor.ActiveLogWatchersCount,
            DatabasePath = dbPath,
            DbSizeBytes = dbBytes,
            WalSizeBytes = walBytes,
            ShmSizeBytes = shmBytes,
            DatabaseGeneration = historyStore?.DatabaseGeneration ?? 0,
            DroppedBatchCount = historyCoordinator?.DroppedBatchCount ?? 0,
            DroppedRecordCount = historyCoordinator?.DroppedRecordCount ?? 0,
            IsHistoryDirty = isDirty,
            MachineStreams = backgroundMonitor.GetMachineIoHealthSnapshots(configuredStreams, slowThresholdMs),
            HostCircuits = cameraImageService.GetHostCircuitSnapshots(),
            RecentLogLines = errorLogger.ReadRecentLines(maxLogLines),
            ErrorLogPath = errorLogger.LogFilePath
        };
    }

    public static string FormatDiagnosticsReport(
        SystemHealthSnapshot snapshot,
        ILocalizationService localization)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        _ = localization;

        var sb = new StringBuilder(2048);
        sb.AppendLine("=== OTP LOG MONITOR SYSTEM HEALTH DIAGNOSTICS ===");
        sb.Append("Captured: ").AppendLine(snapshot.CapturedAtLocal.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
        sb.AppendFormat(
            CultureInfo.InvariantCulture,
            "Memory: WorkingSet={0:F1} MB | ManagedHeap={1:F1} MB | RAMUnits={2:N0} | Evicted={3:N0} | Watchers={4}",
            snapshot.WorkingSetMb,
            snapshot.ManagedHeapMb,
            snapshot.RamUnitsCount,
            snapshot.RamEvictedCount,
            snapshot.ActiveWatchersCount).AppendLine();

        sb.AppendFormat(
            CultureInfo.InvariantCulture,
            "SQLite: Total={0:F2} MB (DB={1:N0} B, WAL={2:N0} B, SHM={3:N0} B) | Gen={4} | DroppedBatches={5} | DroppedRows={6} | Dirty={7}",
            snapshot.TotalStorageBytes / (1024.0 * 1024.0),
            snapshot.DbSizeBytes,
            snapshot.WalSizeBytes,
            snapshot.ShmSizeBytes,
            snapshot.DatabaseGeneration,
            snapshot.DroppedBatchCount,
            snapshot.DroppedRecordCount,
            snapshot.IsHistoryDirty).AppendLine();

        if (!string.IsNullOrWhiteSpace(snapshot.DatabasePath))
        {
            sb.Append("DB Path: ").AppendLine(snapshot.DatabasePath);
        }

        sb.AppendLine();
        sb.AppendLine("[Machine SMB Streams]");
        if (snapshot.MachineStreams.Count == 0)
        {
            sb.AppendLine("(none)");
        }
        else
        {
            foreach (MachineIoHealthSnapshot m in snapshot.MachineStreams)
            {
                sb.AppendFormat(
                    CultureInfo.InvariantCulture,
                    "- {0} [{1}] {2} | Last={3:F1}ms Avg={4:F1}ms Max={5:F1}ms | Polls={6} Timeouts={7} Unreach={8} | Err={9}",
                    m.Machine,
                    m.StreamKind,
                    m.Status,
                    m.LastLatencyMs,
                    m.AvgLatencyMs,
                    m.MaxLatencyMs,
                    m.PollCount,
                    m.TimeoutCount,
                    m.UnreachableCount,
                    string.IsNullOrEmpty(m.LastError) ? "-" : m.LastError).AppendLine();
            }
        }

        sb.AppendLine();
        sb.AppendLine("[Host Circuit Breakers]");
        if (snapshot.HostCircuits.Count == 0)
        {
            sb.AppendLine("(none)");
        }
        else
        {
            foreach (CameraHostCircuitSnapshot h in snapshot.HostCircuits)
            {
                sb.AppendFormat(
                    CultureInfo.InvariantCulture,
                    "- {0} | Open={1} | Cooldown={2:F1}s | LastProbeOK={3}",
                    h.HostName,
                    h.IsOpen,
                    h.RemainingCooldownSec,
                    h.LastSuccessfulProbeLocal?.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) ?? "-").AppendLine();
            }
        }

        sb.AppendLine();
        sb.AppendLine($"[Recent Error Log ({snapshot.RecentLogLines.Count})]");
        foreach (string line in snapshot.RecentLogLines)
        {
            sb.AppendLine(line);
        }

        return sb.ToString();
    }

    public static bool IsSafeLocalLogsDirectory(string? path, out string? fullDirectoryPath)
    {
        fullDirectoryPath = null;
        if (string.IsNullOrWhiteSpace(path) || SecurityPathValidator.HasUnsafePathChars(path))
            return false;

        string trimmed = path.Trim();
        if (SecurityPathValidator.IsUncLikePath(trimmed) ||
            SecurityPathValidator.IsDeviceNamespacePrefix(trimmed) ||
            SecurityPathValidator.ContainsRelativeTraversalSegment(trimmed) ||
            trimmed.IndexOf(':', 2) >= 0)
        {
            return false;
        }

        if (!Path.IsPathFullyQualified(trimmed))
            return false;

        try
        {
            fullDirectoryPath = Path.GetFullPath(trimmed);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool TryOpenLocalLogsFolder(string? path)
    {
        if (!IsSafeLocalLogsDirectory(path, out string? fullDir) || string.IsNullOrEmpty(fullDir))
            return false;

        try
        {
            if (!Directory.Exists(fullDir))
            {
                Directory.CreateDirectory(fullDir);
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = fullDir,
                UseShellExecute = true
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static long TryGetFileLengthSafe(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return 0L;

        try
        {
            var info = new FileInfo(path);
            return info.Exists ? info.Length : 0L;
        }
        catch
        {
            return 0L;
        }
    }
}
