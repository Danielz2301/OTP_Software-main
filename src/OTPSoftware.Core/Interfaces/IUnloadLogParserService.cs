using OTPSoftware.Core.Models;

namespace OTPSoftware.Core.Interfaces;

/// <summary>
/// Parses GoArms <c>UnLoad_1.log</c> <c>Send UI information:{...}</c> lines into <see cref="UnloadRecordInfo"/> payloads.
/// </summary>
public interface IUnloadLogParserService
{
    bool TryParseSendUiInformationLine(
        string? line,
        string machine,
        string sourceFile,
        out UnloadRecordInfo? record);

    IReadOnlyList<UnloadRecordInfo> ParseUnloadLines(
        IReadOnlyList<string> lines,
        string machine = "",
        string sourceFile = "");
}
