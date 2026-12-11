namespace OTPSoftware.Core.Models;

/// <summary>
/// Operational I/O health classification for a configured machine log stream.
/// </summary>
public enum MachineIoHealthStatus
{
    Idle = 0,
    Healthy = 1,
    Slow = 2,
    Timeout = 3,
    Unreachable = 4,
    Error = 5
}

/// <summary>
/// Configured active log stream descriptor passed from ViewModel configuration to telemetry reconciliation.
/// </summary>
public sealed record MachineIoStreamDescriptor(
    string Machine,
    string StreamKind,
    string Path);

/// <summary>
/// Per-machine, per-stream (<c>OTP</c> / <c>UnLoad</c>) realtime I/O latency and reliability snapshot.
/// </summary>
public sealed record MachineIoHealthSnapshot
{
    public required string Machine { get; init; }
    public required string StreamKind { get; init; }
    public string Path { get; init; } = string.Empty;
    public bool IsUnc { get; init; }
    public MachineIoHealthStatus Status { get; init; } = MachineIoHealthStatus.Idle;
    public double LastLatencyMs { get; init; }
    public double MaxLatencyMs { get; init; }
    public double AvgLatencyMs { get; init; }
    public long PollCount { get; init; }
    public long TimeoutCount { get; init; }
    public long UnreachableCount { get; init; }
    public long ErrorCount { get; init; }
    public DateTime? LastSuccessLocal { get; init; }
    public DateTime? LastFailureLocal { get; init; }
    public string LastError { get; init; } = string.Empty;
}

/// <summary>
/// Per-host SMB/UNC circuit breaker state captured from <see cref="Interfaces.ICameraImageService"/>.
/// </summary>
public sealed record CameraHostCircuitSnapshot(
    string HostName,
    bool IsOpen,
    double RemainingCooldownSec,
    DateTime? LastSuccessfulProbeLocal);

/// <summary>
/// Point-in-time process memory, 15-day SQLite storage, queue, SMB I/O, circuit breaker, and diagnostic log snapshot.
/// </summary>
public sealed record SystemHealthSnapshot
{
    public DateTime CapturedAtLocal { get; init; }
    public double WorkingSetMb { get; init; }
    public double ManagedHeapMb { get; init; }
    public int RamUnitsCount { get; init; }
    public int RamEvictedCount { get; init; }
    public int ActiveWatchersCount { get; init; }
    public string DatabasePath { get; init; } = string.Empty;
    public long DbSizeBytes { get; init; }
    public long WalSizeBytes { get; init; }
    public long ShmSizeBytes { get; init; }
    public long TotalStorageBytes => DbSizeBytes + WalSizeBytes + ShmSizeBytes;
    public long DatabaseGeneration { get; init; }
    public long DroppedBatchCount { get; init; }
    public long DroppedRecordCount { get; init; }
    public bool IsHistoryDirty { get; init; }
    public IReadOnlyList<MachineIoHealthSnapshot> MachineStreams { get; init; } = [];
    public IReadOnlyList<CameraHostCircuitSnapshot> HostCircuits { get; init; } = [];
    public IReadOnlyList<string> RecentLogLines { get; init; } = [];
    public string ErrorLogPath { get; init; } = string.Empty;
}
