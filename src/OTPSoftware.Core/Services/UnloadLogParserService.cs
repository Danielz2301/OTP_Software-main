using System.Globalization;
using System.Text.Json;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;

namespace OTPSoftware.Core.Services;

/// <summary>
/// Resilient parser for GoArms <c>UnLoad_1.log</c> <c>Send UI information:{...}</c> JSON records.
/// Supports partial payloads, numeric strings vs JSON numbers, JSON-object or XML-string <c>MES-SetTestResult</c>,
/// and panel name fallback extraction from <c>logPath</c>.
/// </summary>
public sealed class UnloadLogParserService : IUnloadLogParserService
{
    private const string SendUiMarker = "Send UI information:";
    private const int MaxDefectsPerPanel = 128;
    private const int MaxLabelPoolEntries = 512;
    private const int MaxInternedLabelLength = 64;
    private const double ReferencePanelWidth = NormalizedRect.PanelReferenceWidth;
    private const double ReferencePanelHeight = NormalizedRect.PanelReferenceHeight;

    private readonly IAoiDefectDictionaryService _defectDictionary;
    private readonly Lock _labelPoolLock = new();
    private readonly Dictionary<string, string> _labelPool = new(MaxLabelPoolEntries, StringComparer.Ordinal);

    public UnloadLogParserService(IAoiDefectDictionaryService? defectDictionary = null)
    {
        _defectDictionary = defectDictionary ?? AoiDefectDictionaryService.Default;
    }

    public bool TryParseSendUiInformationLine(
        string? line,
        string machine,
        string sourceFile,
        out UnloadRecordInfo? record)
    {
        record = null;
        if (string.IsNullOrWhiteSpace(line))
            return false;

        int markerIdx = line.IndexOf(SendUiMarker, StringComparison.OrdinalIgnoreCase);
        if (markerIdx < 0)
            return false;

        int afterMarker = markerIdx + SendUiMarker.Length;
        int jsonStart = line.IndexOf('{', afterMarker);
        if (jsonStart < 0)
            return false;

        DateTime? timestamp = TryExtractLeadingBracketTimestamp(line.AsSpan(0, markerIdx));
        string jsonPayload = line[jsonStart..].Trim();

        try
        {
            using var doc = JsonDocument.Parse(jsonPayload);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;

            string cameraLogPath = GetStringProperty(root, "logPath");
            // Never read root "idCode": in GoArms UnLoad logs root idCode is the pallet ID (e.g. PMNT1040B).
            string panelName = GetFirstStringProperty(root, ["panelName", "panel", "sn"]);

            double? otpTotalTimeMs = null;
            if (TryGetObjectProperty(root, "otp", out var otpObj))
            {
                otpTotalTimeMs = GetDoubleProperty(otpObj, "totalTime");
                if (string.IsNullOrWhiteSpace(panelName))
                    panelName = GetFirstStringProperty(otpObj, ["panelName", "panel", "sn"]);
                if (string.IsNullOrWhiteSpace(panelName) && TryGetArrayProperty(otpObj, "testData", out var otpTestData))
                {
                    foreach (var entry in otpTestData.EnumerateArray())
                    {
                        if (entry.ValueKind != JsonValueKind.Object) continue;
                        panelName = GetFirstStringProperty(entry, ["panelName", "panel", "sn"]);
                        if (!string.IsNullOrWhiteSpace(panelName))
                            break;
                    }
                }
            }

            string aoiResult = string.Empty;
            string aoiDefectCode = string.Empty;
            string aoiDefectGrade = string.Empty;
            string aoiWorkStation = string.Empty;
            double? aoiTaktTime = null;
            bool hasAoiObj = TryGetObjectProperty(root, "aoi", out var aoiObj);
            if (hasAoiObj)
            {
                aoiResult = ExtractAoiResult(aoiObj);
                aoiDefectCode = GetStringProperty(aoiObj, "defectCode");
                aoiDefectGrade = GetStringProperty(aoiObj, "defectGrade");
                aoiWorkStation = GetStringProperty(aoiObj, "workStation");
                aoiTaktTime = GetDoubleProperty(aoiObj, "TT");

                if (string.IsNullOrWhiteSpace(cameraLogPath))
                    cameraLogPath = GetStringProperty(aoiObj, "logPath");
                if (string.IsNullOrWhiteSpace(panelName))
                    panelName = GetFirstStringProperty(aoiObj, ["panelName", "panel", "sn", "idCode"]);
            }

            string mesPanelName = string.Empty;
            string testResult = string.Empty;
            string roiLocation = string.Empty;
            string defectCodes = string.Empty;
            string defectCoordinate = string.Empty;
            string otpDefectCode = string.Empty;
            string otpDefectValue = string.Empty;
            string mesResult = string.Empty;
            string mesTransactionTime = string.Empty;

            if (TryGetObjectProperty(root, "billing", out var billingObj) &&
                TryGetArrayProperty(billingObj, "testData", out var billingTestData))
            {
                foreach (var item in billingTestData.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    if (!string.Equals(GetStringProperty(item, "name"), "MES-SetTestResult", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (TryGetPropertyIgnoreCase(item, "sendMsg", out var sendMsgProp))
                    {
                        ExtractMesPayload(
                            sendMsgProp,
                            ref mesPanelName,
                            ref testResult,
                            ref roiLocation,
                            ref defectCodes,
                            ref defectCoordinate,
                            ref otpDefectCode,
                            ref otpDefectValue,
                            ref mesResult,
                            ref mesTransactionTime);
                    }

                    if (TryGetPropertyIgnoreCase(item, "recvMsg", out var recvMsgProp))
                    {
                        ExtractMesPayload(
                            recvMsgProp,
                            ref mesPanelName,
                            ref testResult,
                            ref roiLocation,
                            ref defectCodes,
                            ref defectCoordinate,
                            ref otpDefectCode,
                            ref otpDefectValue,
                            ref mesResult,
                            ref mesTransactionTime);
                    }

                    break;
                }
            }

            if (TryGetPropertyIgnoreCase(root, "MES-SetTestResult", out var mesProp) ||
                TryGetPropertyIgnoreCase(root, "mesSetTestResult", out mesProp))
            {
                ExtractMesSetTestResult(
                    mesProp,
                    ref mesPanelName,
                    ref testResult,
                    ref roiLocation,
                    ref defectCodes,
                    ref defectCoordinate,
                    ref otpDefectCode,
                    ref otpDefectValue,
                    ref mesResult,
                    ref mesTransactionTime);
            }

            if (string.IsNullOrWhiteSpace(panelName))
                panelName = mesPanelName;

            if (string.IsNullOrWhiteSpace(panelName))
                panelName = ExtractPanelNameFromLogPath(cameraLogPath);

            if (string.IsNullOrWhiteSpace(panelName))
                return false;

            string trimmedMachine = machine?.Trim() ?? string.Empty;
            AoiAbnormalKind abnormalKind = _defectDictionary.ResolveAbnormalKind(trimmedMachine, aoiDefectCode);
            IReadOnlyList<AoiDefectPoint> aoiDefects = [];
            if (abnormalKind == AoiAbnormalKind.None && !IsOkResult(aoiResult))
            {
                if (hasAoiObj && TryGetPropertyIgnoreCase(aoiObj, "TestData", out var testDataProp))
                {
                    aoiDefects = ExtractDefectsFromTestData(testDataProp, trimmedMachine, aoiDefectCode, aoiDefectGrade);
                }

                if (aoiDefects.Count == 0 && !IsOkResult(testResult) && !string.IsNullOrWhiteSpace(defectCoordinate))
                {
                    aoiDefects = ParseMesDefectCoordinates(defectCoordinate, aoiDefectCode, aoiDefectGrade);
                }
            }

            record = new UnloadRecordInfo
            {
                Machine = trimmedMachine,
                PanelName = panelName.Trim(),
                CameraLogPath = cameraLogPath,
                OtpTotalTimeMs = otpTotalTimeMs,
                AoiResult = aoiResult,
                AoiDefectCode = aoiDefectCode,
                AoiDefectGrade = aoiDefectGrade,
                AoiWorkStation = aoiWorkStation,
                AoiTaktTime = aoiTaktTime,
                OtpDefectCode = otpDefectCode,
                OtpDefectValue = otpDefectValue,
                TestResult = testResult,
                RoiLocation = roiLocation,
                DefectCodes = defectCodes,
                MesResult = mesResult,
                MesTransactionTime = mesTransactionTime,
                Timestamp = timestamp,
                SourceFile = sourceFile ?? string.Empty,
                AoiDefects = aoiDefects,
                AoiAbnormalKind = abnormalKind
            };

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public IReadOnlyList<UnloadRecordInfo> ParseUnloadLines(
        IReadOnlyList<string> lines,
        string machine = "",
        string sourceFile = "")
    {
        if (lines is null || lines.Count == 0)
            return [];

        var results = new List<UnloadRecordInfo>();
        for (int i = 0; i < lines.Count; i++)
        {
            if (TryParseSendUiInformationLine(lines[i], machine, sourceFile, out var rec) && rec is not null)
            {
                results.Add(rec);
            }
        }

        return results;
    }

    private static DateTime? TryExtractLeadingBracketTimestamp(ReadOnlySpan<char> prefix)
    {
        int openIdx = prefix.IndexOf('[');
        while (openIdx >= 0)
        {
            int closeIdx = prefix[(openIdx + 1)..].IndexOf(']');
            if (closeIdx < 0)
                return null;

            ReadOnlySpan<char> inner = prefix.Slice(openIdx + 1, closeIdx);
            if (LogParserService.ParseLogDateTime(inner) is { } parsed)
                return parsed;

            int nextStart = openIdx + 1 + closeIdx + 1;
            if (nextStart >= prefix.Length)
                break;

            int relNext = prefix[nextStart..].IndexOf('[');
            openIdx = relNext >= 0 ? nextStart + relNext : -1;
        }

        return null;
    }

    private static string ExtractAoiResult(JsonElement aoiObj)
    {
        if (TryGetPropertyExactCase(aoiObj, "Result", out var exactVal))
        {
            string mapped = MapAoiResultValue(exactVal);
            if (!string.IsNullOrEmpty(mapped))
                return mapped;
        }

        if (TryGetPropertyIgnoreCase(aoiObj, "result", out var fallbackVal))
        {
            return MapAoiResultValue(fallbackVal);
        }

        return string.Empty;
    }

    private static string MapAoiResultValue(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.True => "OK",
            JsonValueKind.False => "NG",
            JsonValueKind.String => element.GetString()?.Trim() ?? string.Empty,
            JsonValueKind.Number => element.GetRawText(),
            _ => string.Empty
        };
    }

    private static void ExtractMesPayload(
        JsonElement payloadProp,
        ref string panelName,
        ref string testResult,
        ref string roiLocation,
        ref string defectCodes,
        ref string defectCoordinate,
        ref string otpDefectCode,
        ref string otpDefectValue,
        ref string mesResult,
        ref string mesTransactionTime)
    {
        if (payloadProp.ValueKind == JsonValueKind.Object)
        {
            if (TryGetPropertyIgnoreCase(payloadProp, "sendMsg", out var innerSend))
            {
                ExtractMesSetTestResult(
                    innerSend,
                    ref panelName,
                    ref testResult,
                    ref roiLocation,
                    ref defectCodes,
                    ref defectCoordinate,
                    ref otpDefectCode,
                    ref otpDefectValue,
                    ref mesResult,
                    ref mesTransactionTime);
            }

            if (TryGetPropertyIgnoreCase(payloadProp, "xmlData", out var innerXml))
            {
                ExtractMesSetTestResult(
                    innerXml,
                    ref panelName,
                    ref testResult,
                    ref roiLocation,
                    ref defectCodes,
                    ref defectCoordinate,
                    ref otpDefectCode,
                    ref otpDefectValue,
                    ref mesResult,
                    ref mesTransactionTime);
            }

            ExtractMesSetTestResult(
                payloadProp,
                ref panelName,
                ref testResult,
                ref roiLocation,
                ref defectCodes,
                ref defectCoordinate,
                ref otpDefectCode,
                ref otpDefectValue,
                ref mesResult,
                ref mesTransactionTime);
            return;
        }

        if (payloadProp.ValueKind != JsonValueKind.String)
            return;

        string? raw = payloadProp.GetString()?.Trim();
        if (string.IsNullOrWhiteSpace(raw))
            return;

        if (raw.StartsWith('{'))
        {
            try
            {
                using var innerDoc = JsonDocument.Parse(raw);
                if (innerDoc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    ExtractMesPayload(
                        innerDoc.RootElement,
                        ref panelName,
                        ref testResult,
                        ref roiLocation,
                        ref defectCodes,
                        ref defectCoordinate,
                        ref otpDefectCode,
                        ref otpDefectValue,
                        ref mesResult,
                        ref mesTransactionTime);
                    return;
                }
            }
            catch (JsonException)
            {
                // Not valid JSON (e.g. recvMsg '{xmlData="..."}'); fall through to XML tag extraction.
            }
        }

        ExtractMesFieldsFromXml(
            raw,
            ref panelName,
            ref testResult,
            ref roiLocation,
            ref defectCodes,
            ref defectCoordinate,
            ref otpDefectCode,
            ref otpDefectValue,
            ref mesResult,
            ref mesTransactionTime);
    }

    private static void ExtractMesSetTestResult(
        JsonElement mesProp,
        ref string panelName,
        ref string testResult,
        ref string roiLocation,
        ref string defectCodes,
        ref string defectCoordinate,
        ref string otpDefectCode,
        ref string otpDefectValue,
        ref string mesResult,
        ref string mesTransactionTime)
    {
        if (mesProp.ValueKind == JsonValueKind.Object)
        {
            var target = ResolveMesBodyObject(mesProp);
            if (string.IsNullOrWhiteSpace(panelName))
                panelName = GetFirstStringProperty(target, ["panelName", "panel", "sn"]);
            if (string.IsNullOrWhiteSpace(testResult))
                testResult = GetStringProperty(target, "TESTRESULT");
            if (string.IsNullOrWhiteSpace(roiLocation))
                roiLocation = GetStringProperty(target, "ROILOCATION");
            if (string.IsNullOrWhiteSpace(defectCodes))
                defectCodes = GetStringProperty(target, "DEFECTCODES");
            if (string.IsNullOrWhiteSpace(defectCoordinate))
                defectCoordinate = GetStringProperty(target, "DEFECTCOORDINATE");
            if (string.IsNullOrWhiteSpace(otpDefectCode))
                otpDefectCode = GetStringProperty(target, "OTPDEFECTCODE");
            if (string.IsNullOrWhiteSpace(otpDefectValue))
                otpDefectValue = GetStringProperty(target, "OTPDEFECTVALUE");
            if (string.IsNullOrWhiteSpace(mesTransactionTime))
                mesTransactionTime = GetStringProperty(target, "TRANSACTIONSTARTTIME");

            if (string.IsNullOrWhiteSpace(mesResult))
            {
                JsonElement returnObj = default;
                bool hasReturn = TryGetObjectProperty(mesProp, "RETURN", out returnObj) ||
                                 (TryGetObjectProperty(mesProp, "MESSAGE", out var msgObj) &&
                                  TryGetObjectProperty(msgObj, "RETURN", out returnObj));
                JsonElement codeSource = hasReturn ? returnObj : target;
                string retCode = GetStringProperty(codeSource, "RETURNCODE");
                if (!string.IsNullOrWhiteSpace(retCode))
                {
                    if (retCode != "0")
                    {
                        string retMsg = GetStringProperty(codeSource, "RETURNMESSAGE");
                        mesResult = !string.IsNullOrWhiteSpace(retMsg)
                            ? $"Fail ({retMsg})"
                            : $"Fail (Code: {retCode})";
                    }
                    else
                    {
                        mesResult = "Successful";
                    }
                }
            }
            return;
        }

        if (mesProp.ValueKind == JsonValueKind.String)
        {
            ExtractMesFieldsFromXml(
                mesProp.GetString(),
                ref panelName,
                ref testResult,
                ref roiLocation,
                ref defectCodes,
                ref defectCoordinate,
                ref otpDefectCode,
                ref otpDefectValue,
                ref mesResult,
                ref mesTransactionTime);
        }
    }

    private static void ExtractMesFieldsFromXml(
        string? xml,
        ref string panelName,
        ref string testResult,
        ref string roiLocation,
        ref string defectCodes,
        ref string defectCoordinate,
        ref string otpDefectCode,
        ref string otpDefectValue,
        ref string mesResult,
        ref string mesTransactionTime)
    {
        if (string.IsNullOrWhiteSpace(xml))
            return;

        if (xml.Contains("<!DOCTYPE", StringComparison.OrdinalIgnoreCase) ||
            xml.Contains("<!ENTITY", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        ReadOnlySpan<char> xmlSpan = xml.AsSpan();
        if (string.IsNullOrWhiteSpace(panelName))
            panelName = TryExtractXmlTagValue(xmlSpan, "PANELNAME");
        if (string.IsNullOrWhiteSpace(testResult))
            testResult = TryExtractXmlTagValue(xmlSpan, "TESTRESULT");
        if (string.IsNullOrWhiteSpace(roiLocation))
            roiLocation = TryExtractXmlTagValue(xmlSpan, "ROILOCATION");
        if (string.IsNullOrWhiteSpace(defectCodes))
            defectCodes = TryExtractXmlTagValue(xmlSpan, "DEFECTCODES");
        if (string.IsNullOrWhiteSpace(defectCoordinate))
            defectCoordinate = TryExtractXmlTagValue(xmlSpan, "DEFECTCOORDINATE");
        if (string.IsNullOrWhiteSpace(otpDefectCode))
            otpDefectCode = TryExtractXmlTagValue(xmlSpan, "OTPDEFECTCODE");
        if (string.IsNullOrWhiteSpace(otpDefectValue))
            otpDefectValue = TryExtractXmlTagValue(xmlSpan, "OTPDEFECTVALUE");
        if (string.IsNullOrWhiteSpace(mesTransactionTime))
            mesTransactionTime = TryExtractXmlTagValue(xmlSpan, "TRANSACTIONSTARTTIME");

        if (string.IsNullOrWhiteSpace(mesResult))
        {
            string retCode = TryExtractXmlTagValue(xmlSpan, "RETURNCODE");
            if (!string.IsNullOrEmpty(retCode) && retCode != "0")
            {
                string retMsg = TryExtractXmlTagValue(xmlSpan, "RETURNMESSAGE");
                mesResult = !string.IsNullOrEmpty(retMsg)
                    ? $"Fail ({retMsg})"
                    : $"Fail (Code: {retCode})";
            }
            else if (!string.IsNullOrEmpty(retCode))
            {
                mesResult = "Successful";
            }
        }
    }

    private static JsonElement ResolveMesBodyObject(JsonElement mesObj)
    {
        if (TryGetObjectProperty(mesObj, "BODY", out var bodyObj))
            return bodyObj;

        if (TryGetObjectProperty(mesObj, "MESSAGE", out var msgObj) &&
            TryGetObjectProperty(msgObj, "BODY", out var nestedBody))
            return nestedBody;

        return mesObj;
    }

    /// <summary>
    /// Extracts and trims the inner value of the first matching <c>&lt;tagName&gt;...&lt;/tagName&gt;</c>
    /// element using zero-allocation span scanning (case-insensitive). Returns <see cref="string.Empty"/>
    /// when missing, self-closing, empty, or unclosed.
    /// </summary>
    private static string TryExtractXmlTagValue(ReadOnlySpan<char> xml, ReadOnlySpan<char> tagName)
    {
        if (xml.IsEmpty || tagName.IsEmpty)
            return string.Empty;

        int searchPos = 0;
        while (searchPos < xml.Length)
        {
            int ltIdx = xml[searchPos..].IndexOf('<');
            if (ltIdx < 0)
                return string.Empty;

            int tagStart = searchPos + ltIdx + 1;
            if (tagStart + tagName.Length >= xml.Length)
                return string.Empty;

            if (!xml.Slice(tagStart, tagName.Length).Equals(tagName, StringComparison.OrdinalIgnoreCase))
            {
                searchPos = tagStart;
                continue;
            }

            int afterTag = tagStart + tagName.Length;
            char nextCh = xml[afterTag];
            int contentStart;
            if (nextCh == '>')
            {
                contentStart = afterTag + 1;
            }
            else if (char.IsWhiteSpace(nextCh))
            {
                int gtRel = xml[afterTag..].IndexOf('>');
                if (gtRel < 0)
                    return string.Empty;

                int gtIdx = afterTag + gtRel;
                if (gtIdx > afterTag && xml[gtIdx - 1] == '/')
                {
                    searchPos = gtIdx + 1;
                    continue;
                }

                contentStart = gtIdx + 1;
            }
            else
            {
                searchPos = tagStart;
                continue;
            }

            int closeSearch = contentStart;
            while (closeSearch < xml.Length)
            {
                int closeRel = xml[closeSearch..].IndexOf("</", StringComparison.Ordinal);
                if (closeRel < 0)
                    return string.Empty;

                int closeNameStart = closeSearch + closeRel + 2;
                if (closeNameStart + tagName.Length >= xml.Length)
                    return string.Empty;

                if (xml.Slice(closeNameStart, tagName.Length).Equals(tagName, StringComparison.OrdinalIgnoreCase))
                {
                    int afterCloseName = closeNameStart + tagName.Length;
                    while (afterCloseName < xml.Length && char.IsWhiteSpace(xml[afterCloseName]))
                    {
                        afterCloseName++;
                    }

                    if (afterCloseName < xml.Length && xml[afterCloseName] == '>')
                    {
                        int closeTagStart = closeSearch + closeRel;
                        ReadOnlySpan<char> value = xml[contentStart..closeTagStart].Trim();
                        return value.IsEmpty ? string.Empty : value.ToString();
                    }
                }

                closeSearch = closeNameStart;
            }

            return string.Empty;
        }

        return string.Empty;
    }

    private static string ExtractPanelNameFromLogPath(string? logPath)
    {
        if (string.IsNullOrWhiteSpace(logPath))
            return string.Empty;

        ReadOnlySpan<char> trimmed = logPath.AsSpan().Trim().TrimEnd(['\\', '/']);
        if (trimmed.IsEmpty)
            return string.Empty;

        int sepIdx = trimmed.LastIndexOfAny('\\', '/');
        ReadOnlySpan<char> leaf = sepIdx >= 0 ? trimmed[(sepIdx + 1)..] : trimmed;
        leaf = leaf.Trim();
        if (leaf.IsEmpty)
            return string.Empty;

        int firstUnderscore = leaf.IndexOf('_');
        if (firstUnderscore < 0)
            return leaf.ToString();

        ReadOnlySpan<char> firstSeg = leaf[..firstUnderscore];
        if (firstSeg.Equals("OK", StringComparison.OrdinalIgnoreCase) ||
            firstSeg.Equals("NG", StringComparison.OrdinalIgnoreCase))
        {
            ReadOnlySpan<char> afterFirst = leaf[(firstUnderscore + 1)..];
            int secondUnderscore = afterFirst.IndexOf('_');
            ReadOnlySpan<char> panelSeg = secondUnderscore >= 0 ? afterFirst[..secondUnderscore] : afterFirst;
            return panelSeg.Trim().ToString();
        }

        return firstSeg.Trim().ToString();
    }

    private static bool TryGetPropertyExactCase(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out value))
            return true;

        value = default;
        return false;
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.ValueKind == JsonValueKind.Object)
        {
            if (obj.TryGetProperty(name, out value))
                return true;

            foreach (var prop in obj.EnumerateObject())
            {
                if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    private static bool TryGetObjectProperty(JsonElement obj, string name, out JsonElement value)
    {
        if (TryGetPropertyIgnoreCase(obj, name, out var candidate) && candidate.ValueKind == JsonValueKind.Object)
        {
            value = candidate;
            return true;
        }

        value = default;
        return false;
    }

    private static bool TryGetArrayProperty(JsonElement obj, string name, out JsonElement value)
    {
        if (TryGetPropertyIgnoreCase(obj, name, out var candidate) && candidate.ValueKind == JsonValueKind.Array)
        {
            value = candidate;
            return true;
        }

        value = default;
        return false;
    }

    private static string GetStringProperty(JsonElement obj, string name)
    {
        return TryGetPropertyIgnoreCase(obj, name, out var val) ? GetFlexibleString(val) : string.Empty;
    }

    private static string GetFirstStringProperty(JsonElement obj, ReadOnlySpan<string> names)
    {
        for (int i = 0; i < names.Length; i++)
        {
            if (TryGetPropertyIgnoreCase(obj, names[i], out var val))
            {
                string s = GetFlexibleString(val);
                if (!string.IsNullOrWhiteSpace(s))
                    return s;
            }
        }

        return string.Empty;
    }

    private static string GetFlexibleString(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.String => element.GetString()?.Trim() ?? string.Empty,
            JsonValueKind.Number => element.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => string.Empty
        };
    }

    private static double? GetDoubleProperty(JsonElement obj, string name)
    {
        if (!TryGetPropertyIgnoreCase(obj, name, out var val))
            return null;

        if (val.ValueKind == JsonValueKind.Number)
            return val.TryGetDouble(out double d) && double.IsFinite(d) ? d : null;

        if (val.ValueKind == JsonValueKind.String)
        {
            string? text = val.GetString()?.Trim();
            if (!string.IsNullOrWhiteSpace(text) &&
                double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) &&
                double.IsFinite(d))
            {
                return d;
            }
        }

        return null;
    }

    private IReadOnlyList<AoiDefectPoint> ExtractDefectsFromTestData(
        JsonElement testDataProp,
        string? machine,
        string aoiDefectCode,
        string aoiDefectGrade)
    {
        if (testDataProp.ValueKind == JsonValueKind.Object)
        {
            return ExtractDefectsFromTestDataObject(testDataProp, machine, aoiDefectCode, aoiDefectGrade);
        }

        if (testDataProp.ValueKind != JsonValueKind.String)
            return [];

        string? raw = testDataProp.GetString()?.Trim();
        if (string.IsNullOrWhiteSpace(raw) || !raw.StartsWith('{'))
            return [];

        try
        {
            using var testDataDoc = JsonDocument.Parse(raw);
            if (testDataDoc.RootElement.ValueKind != JsonValueKind.Object)
                return [];

            return ExtractDefectsFromTestDataObject(testDataDoc.RootElement, machine, aoiDefectCode, aoiDefectGrade);
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private IReadOnlyList<AoiDefectPoint> ExtractDefectsFromTestDataObject(
        JsonElement testDataObj,
        string? machine,
        string aoiDefectCode,
        string aoiDefectGrade)
    {
        if (!TryGetPropertyIgnoreCase(testDataObj, "Roi", out var roiProp) ||
            !TryParseRoi(GetFlexibleString(roiProp), out double roiX, out double roiY, out double roiW, out double roiH))
        {
            return [];
        }

        if (!TryGetArrayProperty(testDataObj, "TotalDefectInfo", out var totalDefectInfo))
            return [];

        var candidates = new List<PrioritizedDefectPoint>();
        int order = 0;

        foreach (var item in totalDefectInfo.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;

            double? rawX = GetDoubleProperty(item, "X");
            double? rawY = GetDoubleProperty(item, "Y");
            double? rawW = GetDoubleProperty(item, "W");
            double? rawH = GetDoubleProperty(item, "H");
            double? rawCenterX = GetDoubleProperty(item, "CenterX");
            double? rawCenterY = GetDoubleProperty(item, "CenterY");

            bool hasX = rawCenterX.HasValue || rawX.HasValue;
            bool hasY = rawCenterY.HasValue || rawY.HasValue;
            if (!hasX || !hasY)
                continue;

            double w = rawW is > 0 ? rawW.Value : 0.0;
            double h = rawH is > 0 ? rawH.Value : 0.0;
            double x = rawX ?? (rawCenterX ?? roiX) - (w / 2.0);
            double y = rawY ?? (rawCenterY ?? roiY) - (h / 2.0);
            double centerX = rawCenterX is > 0 ? rawCenterX.Value : x + (w / 2.0);
            double centerY = rawCenterY is > 0 ? rawCenterY.Value : y + (h / 2.0);

            double rawNormX = (centerX - roiX) / roiW;
            double rawNormY = (centerY - roiY) / roiH;
            if (!AoiSpatialHeatmapBuilder.TryNormalizeRoiCoordinate(rawNormX, rawNormY, out double normX, out double normY))
                continue;

            double normLeft = Math.Clamp((x - roiX) / roiW, 0.0, 1.0);
            double normTop = Math.Clamp((y - roiY) / roiH, 0.0, 1.0);
            double normWidth = Math.Clamp(w / roiW, 0.0, 1.0 - normLeft);
            double normHeight = Math.Clamp(h / roiH, 0.0, 1.0 - normTop);

            ushort panelX = (ushort)Math.Clamp(Math.Round(normX * ReferencePanelWidth), 0.0, ReferencePanelWidth);
            ushort panelY = (ushort)Math.Clamp(Math.Round(normY * ReferencePanelHeight), 0.0, ReferencePanelHeight);

            short defectTypeId = GetShortProperty(item, "Type", defaultValue: -1);
            string cameraName = InternLabel(GetStringProperty(item, "CameraName"));
            string picName = InternLabel(GetStringProperty(item, "PicName"));

            string defectCodeRaw = string.Empty;
            string defectGradeRaw = string.Empty;
            float sizeRealMm = 0f;
            float areaRealMm2 = 0f;
            float semu = 0f;
            float yMean = 0f;
            float yMax = 0f;

            if (TryGetObjectProperty(item, "AttachInfo", out var attachInfo))
            {
                defectCodeRaw = GetStringProperty(attachInfo, "defectCode");
                defectGradeRaw = GetStringProperty(attachInfo, "defectGrade");
                sizeRealMm = GetFloatProperty(attachInfo, "szReal");
                areaRealMm2 = GetFloatProperty(attachInfo, "areaReal");
                semu = GetFloatProperty(attachInfo, "SEMU");
                yMean = GetFloatProperty(attachInfo, "YMean");
                yMax = GetFloatProperty(attachInfo, "YMax");
            }

            if (string.IsNullOrWhiteSpace(defectCodeRaw))
                defectCodeRaw = GetStringProperty(item, "defectCode");
            if (string.IsNullOrWhiteSpace(defectCodeRaw) && defectTypeId < 0)
                defectCodeRaw = aoiDefectCode;

            if (string.IsNullOrWhiteSpace(defectGradeRaw))
                defectGradeRaw = GetStringProperty(item, "defectGrade");
            if (string.IsNullOrWhiteSpace(defectGradeRaw))
                defectGradeRaw = aoiDefectGrade;

            var point = new AoiDefectPoint
            {
                NormX = (float)normX,
                NormY = (float)normY,
                NormLeft = (float)normLeft,
                NormTop = (float)normTop,
                NormWidth = (float)normWidth,
                NormHeight = (float)normHeight,
                PanelX = panelX,
                PanelY = panelY,
                DefectTypeId = defectTypeId,
                DefectCode = InternLabel(defectCodeRaw),
                DefectGrade = InternLabel(defectGradeRaw),
                CameraName = cameraName,
                PicName = picName,
                SizeRealMm = sizeRealMm,
                AreaRealMm2 = areaRealMm2,
                Semu = semu,
                YMean = yMean,
                YMax = yMax,
                IsFromMesFallback = false
            };

            var meta = _defectDictionary.Classify(machine, point, aoiDefectCode);
            if (meta.AbnormalKind != AoiAbnormalKind.None)
                continue;

            candidates.Add(new PrioritizedDefectPoint(point, meta.PriorityRank, order++));
        }

        if (candidates.Count == 0)
            return [];

        candidates.Sort(static (a, b) =>
        {
            int rankCmp = a.PriorityRank.CompareTo(b.PriorityRank);
            if (rankCmp != 0)
                return rankCmp;

            int sizeCmp = b.Point.SizeRealMm.CompareTo(a.Point.SizeRealMm);
            if (sizeCmp != 0)
                return sizeCmp;

            return a.Order.CompareTo(b.Order);
        });

        int count = Math.Min(candidates.Count, MaxDefectsPerPanel);
        var result = new AoiDefectPoint[count];
        for (int i = 0; i < count; i++)
        {
            result[i] = candidates[i].Point;
        }

        return result;
    }

    private IReadOnlyList<AoiDefectPoint> ParseMesDefectCoordinates(
        string rawCoordinates,
        string aoiDefectCode,
        string aoiDefectGrade)
    {
        string trimmed = rawCoordinates.Trim();
        if (trimmed.StartsWith('['))
            trimmed = trimmed[1..];
        if (trimmed.EndsWith(']'))
            trimmed = trimmed[..^1];
        trimmed = trimmed.Trim();

        if (string.IsNullOrEmpty(trimmed))
            return [];

        string internedCode = InternLabel(aoiDefectCode);
        string internedGrade = InternLabel(aoiDefectGrade);

        string[] pairs = trimmed.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (pairs.Length == 0)
            return [];

        var points = new List<AoiDefectPoint>(Math.Min(pairs.Length, MaxDefectsPerPanel));
        for (int i = 0; i < pairs.Length && points.Count < MaxDefectsPerPanel; i++)
        {
            string[] xy = pairs[i].Split(';', StringSplitOptions.TrimEntries);
            if (xy.Length != 2)
                continue;

            if (!double.TryParse(xy[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double rawX) ||
                !double.TryParse(xy[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double rawY) ||
                !double.IsFinite(rawX) ||
                !double.IsFinite(rawY))
            {
                continue;
            }

            double rawNormX = rawX / ReferencePanelWidth;
            double rawNormY = rawY / ReferencePanelHeight;
            if (!AoiSpatialHeatmapBuilder.TryNormalizeRoiCoordinate(rawNormX, rawNormY, out double normX, out double normY))
                continue;

            ushort panelX = (ushort)Math.Clamp(Math.Round(normX * ReferencePanelWidth), 0.0, ReferencePanelWidth);
            ushort panelY = (ushort)Math.Clamp(Math.Round(normY * ReferencePanelHeight), 0.0, ReferencePanelHeight);

            points.Add(new AoiDefectPoint
            {
                NormX = (float)normX,
                NormY = (float)normY,
                NormLeft = (float)normX,
                NormTop = (float)normY,
                NormWidth = 0f,
                NormHeight = 0f,
                PanelX = panelX,
                PanelY = panelY,
                DefectTypeId = -1,
                DefectCode = internedCode,
                DefectGrade = internedGrade,
                CameraName = string.Empty,
                PicName = string.Empty,
                IsFromMesFallback = true
            });
        }

        return points.Count == 0 ? [] : points.ToArray();
    }

    private string InternLabel(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        string trimmed = value.Trim();
        if (trimmed.Length == 0)
            return string.Empty;

        if (trimmed.Length > MaxInternedLabelLength)
            return trimmed;

        lock (_labelPoolLock)
        {
            if (_labelPool.TryGetValue(trimmed, out string? interned))
                return interned;

            if (_labelPool.Count < MaxLabelPoolEntries)
            {
                _labelPool[trimmed] = trimmed;
            }

            return trimmed;
        }
    }

    private static bool IsOkResult(string? result)
    {
        if (string.IsNullOrWhiteSpace(result))
            return false;

        string trimmed = result.Trim();
        return trimmed.Equals("OK", StringComparison.OrdinalIgnoreCase) ||
               trimmed.Equals("PASS", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryParseRoi(
        string? roiText,
        out double roiX,
        out double roiY,
        out double roiW,
        out double roiH)
    {
        roiX = 0;
        roiY = 0;
        roiW = 0;
        roiH = 0;

        if (string.IsNullOrWhiteSpace(roiText))
            return false;

        string[] parts = roiText.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length != 4)
            return false;

        if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out roiX) ||
            !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out roiY) ||
            !double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out roiW) ||
            !double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out roiH))
        {
            return false;
        }

        return double.IsFinite(roiX) &&
               double.IsFinite(roiY) &&
               double.IsFinite(roiW) &&
               double.IsFinite(roiH) &&
               roiW > 0.0 &&
               roiH > 0.0;
    }

    private static short GetShortProperty(JsonElement obj, string name, short defaultValue)
    {
        if (!TryGetPropertyIgnoreCase(obj, name, out var val))
            return defaultValue;

        if (val.ValueKind == JsonValueKind.Number && val.TryGetInt16(out short s))
            return s;

        if (val.ValueKind == JsonValueKind.String)
        {
            string? text = val.GetString()?.Trim();
            if (!string.IsNullOrWhiteSpace(text) &&
                short.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out short parsed))
            {
                return parsed;
            }
        }

        return defaultValue;
    }

    private static float GetFloatProperty(JsonElement obj, string name)
    {
        if (!TryGetPropertyIgnoreCase(obj, name, out var val))
            return 0f;

        if (val.ValueKind == JsonValueKind.Number && val.TryGetSingle(out float f) && float.IsFinite(f))
            return f;

        if (val.ValueKind == JsonValueKind.String)
        {
            string? text = val.GetString()?.Trim();
            if (!string.IsNullOrWhiteSpace(text) &&
                float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed) &&
                float.IsFinite(parsed))
            {
                return parsed;
            }
        }

        return 0f;
    }

    private readonly record struct PrioritizedDefectPoint(AoiDefectPoint Point, int PriorityRank, int Order);
}
