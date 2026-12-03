namespace OTPSoftware.Core.Models;

/// <summary>
/// Evaluation result for a single optical measurement parameter against factory specifications.
/// </summary>
public readonly record struct MesParameterEvaluation(
    string Spec,
    string StatusText,
    MesEvaluationStatus EvaluationStatus
);

/// <summary>
/// Decomposed measurement row from <OTPDEFECTCODE> and <OTPDEFECTVALUE>.
/// </summary>
public sealed record MesParameterRow(
    int Index,
    string DefectCodeGroup,
    string ParamName,
    string ParamValue,
    string Spec,
    string StatusText,
    MesEvaluationStatus EvaluationStatus
);

/// <summary>
/// Parsed MES transaction record for a specific panel from MES_1.log (or rotated backup logs).
/// </summary>
public sealed record MesPanelDetailRecord
{
    public string Machine { get; init; } = string.Empty;
    public required string PanelName { get; init; }
    public string LogTime { get; init; } = string.Empty;
    public string TestResult { get; init; } = string.Empty;
    public string MesResult { get; init; } = "Successful";
    public string RoiLocation { get; init; } = string.Empty;
    public string DefectCodes { get; init; } = string.Empty;
    public string OtpDefectCode { get; init; } = string.Empty;
    public string OtpDefectValue { get; init; } = string.Empty;
    public string SourceFile { get; init; } = string.Empty;
    public IReadOnlyList<MesParameterRow> Parameters { get; init; } = [];
    public string WorkStation { get; init; } = string.Empty;
    public string AoiResult { get; init; } = string.Empty;
    public string AoiDefectCode { get; init; } = string.Empty;
    public string AoiDefectGrade { get; init; } = string.Empty;
    public double? OtpTotalTimeMs { get; init; }
    public double? AoiTaktTime { get; init; }
    public IReadOnlyList<AoiDefectPoint> AoiDefects { get; init; } = [];
    public AoiAbnormalKind AoiAbnormalKind { get; init; } = AoiAbnormalKind.None;
    public bool HasUnloadAoiData { get; init; }
}

/// <summary>
/// Resolved camera endpoint metadata extracted from machine settings.
/// </summary>
public sealed record CameraEndpointDescriptor(
    string Code,
    string Machine,
    string Root,
    string Host,
    string ShortIp,
    string Label
);

/// <summary>
/// Live reachability status for a camera SMB share endpoint.
/// </summary>
public sealed record CameraHealthStatus
{
    public required string Code { get; init; }
    public required string Machine { get; init; }
    public required string Root { get; init; }
    public required string Host { get; init; }
    public required string Label { get; init; }
    public bool Online { get; init; }
    public string? LocalizedToolTip { get; init; }
    public string ToolTip => !string.IsNullOrEmpty(LocalizedToolTip)
        ? LocalizedToolTip
        : $"Camera {Code} ({Machine}): {(Online ? "Online" : "Offline")}\nPath: {Root}";
}

