using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Threading;
using OTPSoftware.Core.Helpers;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;
using OTPSoftware.Core.Services;

namespace OTPSoftware.App.Services;

/// <summary>
/// Result of reading or tail-polling a single machine's OTP_1.log in the background.
/// </summary>
public sealed record MachineTailReadResult(
    LogTailState State,
    IReadOnlyList<UnitRecord> Units,
    int DroppedNew,
    bool Unreachable,
    string? ErrorMessage = null,
    bool TimedOut = false,
    TailCheckpointSnapshot? Snapshot = null
);

/// <summary>
/// Result of reading or tail-polling a single machine's UnLoad_1.log in the background.
/// </summary>
public sealed record MachineUnloadReadResult(
    LogTailState State,
    IReadOnlyList<UnloadRecordInfo> Records,
    bool Unreachable,
    string? ErrorMessage = null,
    bool TimedOut = false,
    TailCheckpointSnapshot? Snapshot = null
);

/// <summary>
/// Target specification for searching optical camera inspection folders.
/// </summary>
public sealed record PanelImageSearchTarget(
    string Path,
    string Side,
    string Code
);

/// <summary>
/// Result of searching a single camera share for a panel's inspection image directory.
/// </summary>
public sealed record PanelImageSearchResult(
    string Side,
    string Root,
    bool Offline,
    string? DirectoryPath,
    bool IsFallback,
    string? Error = null
);

/// <summary>
/// Result of searching MES_1.log candidate files for a panel's detailed optical parameters.
/// </summary>
public sealed record MesDetailSearchResult(
    string MesPath,
    bool FoundFile,
    bool Unreachable,
    IReadOnlyList<MesPanelDetailRecord> Details,
    string? Error = null
);

internal readonly record struct SpcMesExtractResult(
    IReadOnlyList<MesPanelDetailRecord> Records,
    bool Completed
);

