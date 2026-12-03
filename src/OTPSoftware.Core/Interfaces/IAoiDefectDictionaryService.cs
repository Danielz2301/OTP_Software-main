using OTPSoftware.Core.Models;

namespace OTPSoftware.Core.Interfaces;

/// <summary>
/// Classifies GoArms AOI defect codes and type IDs into CSOT <c>MESbelong</c> groups and priority tiers,
/// backed by an embedded fallback dictionary and async <c>GeneralCfg</c> refresh.
/// </summary>
public interface IAoiDefectDictionaryService
{
    string PicAbnormalCode { get; }

    string AlgAbnormalCode { get; }

    string GetPicAbnormalCode(string? machine) => PicAbnormalCode;

    string GetAlgAbnormalCode(string? machine) => AlgAbnormalCode;

    AoiAbnormalKind ResolveAbnormalKind(string? defectCode);

    AoiAbnormalKind ResolveAbnormalKind(string? machine, string? defectCode) =>
        ResolveAbnormalKind(defectCode);

    AoiDefectMetadata Classify(AoiDefectPoint point, string? fallbackCode = null);

    AoiDefectMetadata Classify(string? machine, AoiDefectPoint point, string? fallbackCode = null) =>
        Classify(point, fallbackCode);

    Task EnsureLoadedForMachinesAsync(
        IReadOnlyList<MachineConfig> machines,
        CancellationToken cancellationToken = default);

    void UpdateTrustedRoots(IEnumerable<string>? trustedRoots) { }
}
