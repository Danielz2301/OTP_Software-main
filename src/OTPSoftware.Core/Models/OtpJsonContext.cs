namespace OTPSoftware.Core.Models;

using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>
/// AOT/Trimming-safe JSON serialization context for configuration and user-state persistence.
/// Eliminates reflection overhead and supports System.Text.Json Source Generation.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    WriteIndented = true,
    AllowTrailingCommas = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(UserState))]
[JsonSerializable(typeof(UserMachineState))]
[JsonSerializable(typeof(MesParameterSpec))]
[JsonSerializable(typeof(Dictionary<string, MesParameterSpec>))]
[JsonSerializable(typeof(TuningOptions))]
[JsonSerializable(typeof(AoiDefectPoint[]))]
[JsonSerializable(typeof(List<AoiDefectPoint>))]
internal sealed partial class OtpJsonContext : JsonSerializerContext
{
}

/// <summary>
/// Compact (non-indented) source-generated JSON context for high-volume SQLite <c>aoi_defects_json</c> storage.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    WriteIndented = false,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(AoiDefectPoint[]))]
[JsonSerializable(typeof(List<AoiDefectPoint>))]
internal sealed partial class OtpCompactJsonContext : JsonSerializerContext
{
}

