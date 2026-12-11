namespace OTPSoftware.Core.Services;

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using OTPSoftware.Core.Display;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;

/// <summary>
/// Evaluates two-stage unit filtering (Scope evaluation &amp; Status presentation).
/// Supports dynamic N-machine ordinal mapping while preserving legacy 1/2 -> MMAPI120/MMAPI110 defaults.
/// </summary>
public sealed class UnitFilterService(IReadOnlyList<MachineConfig>? machines = null) : IUnitFilterService
{
    private readonly IReadOnlyList<MachineConfig>? _machines = machines;

    public static string ResolveExpectedSource(string? sourceName, IReadOnlyList<MachineConfig>? machines = null) =>
        ResolveExpectedSourceCore(sourceName, machines, machinesByName: null);

    internal static string ResolveExpectedSourceCore(
        string? sourceName,
        IReadOnlyList<MachineConfig>? machines,
        IReadOnlyDictionary<string, MachineConfig>? machinesByName)
    {
        if (string.IsNullOrEmpty(sourceName) ||
            string.Equals(sourceName, "0", StringComparison.Ordinal) ||
            sourceName.Equals("ALL", StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        ReadOnlySpan<char> trimmedStart = sourceName.AsSpan().TrimStart();
        if (!trimmedStart.IsEmpty &&
            (char.IsAsciiDigit(trimmedStart[0]) || trimmedStart[0] == '+') &&
            int.TryParse(sourceName, NumberStyles.Integer, CultureInfo.InvariantCulture, out int ordinal) &&
            ordinal >= 1)
        {
            if (machines is not null && ordinal <= machines.Count && !string.IsNullOrWhiteSpace(machines[ordinal - 1].Name))
            {
                return machines[ordinal - 1].Name;
            }

            if (machines is null && machinesByName is not null)
            {
                int idx = 0;
                foreach (var machine in machinesByName.Values)
                {
                    if (++idx == ordinal)
                    {
                        if (!string.IsNullOrWhiteSpace(machine.Name))
                            return machine.Name;
                        break;
                    }
                }
            }

            return ordinal switch
            {
                1 => "MMAPI120",
                2 => "MMAPI110",
                _ => sourceName
            };
        }

        return sourceName;
    }
    private static readonly char[] PmntSeparatorChars = [',', ';', ' ', '\t', '\r', '\n'];
    private static readonly SearchValues<char> PmntDelimiterSearchValues = SearchValues.Create(",; \t\r\n");

    /// <summary>
    /// Splits a multi-PMNT filter input (comma, semicolon, whitespace, or newline delimited)
    /// into distinct non-empty search tokens preserving first-seen order.
    /// </summary>
    public static string[] ParsePmntTokens(string? pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
            return [];

        if (pattern.AsSpan().IndexOfAny(PmntDelimiterSearchValues) < 0)
            return [pattern];

        string[] rawTokens = pattern.Split(
            PmntSeparatorChars,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (rawTokens.Length <= 1)
            return rawTokens;

        var unique = new List<string>(rawTokens.Length);
        var seen = new HashSet<string>(rawTokens.Length, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < rawTokens.Length; i++)
        {
            if (seen.Add(rawTokens[i]))
            {
                unique.Add(rawTokens[i]);
            }
        }

        return unique.Count == rawTokens.Length ? rawTokens : [.. unique];
    }

    /// <summary>
    /// Evaluates OR-semantics case-insensitive substring matching against pre-parsed PMNT tokens.
    /// </summary>
    public static bool MatchesPmntTokens(string? pmnt, ReadOnlySpan<string> tokens)
    {
        if (tokens.IsEmpty)
            return true;

        if (string.IsNullOrEmpty(pmnt))
            return false;

        for (int i = 0; i < tokens.Length; i++)
        {
            if (pmnt.Contains(tokens[i], StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Evaluates single or multi-PMNT lot filter criteria (<c>PMNT1A, PMNT2B</c>) with OR semantics.
    /// </summary>
    public static bool MatchesPmntPattern(string? pmnt, string? pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
            return true;

        if (pattern.AsSpan().IndexOfAny(PmntDelimiterSearchValues) < 0)
            return !string.IsNullOrEmpty(pmnt) && pmnt.Contains(pattern, StringComparison.OrdinalIgnoreCase);

        string[] tokens = ParsePmntTokens(pattern);
        return MatchesPmntTokens(pmnt, tokens);
    }

    public bool TextContains(string? text, string? pattern)
    {
        if (string.IsNullOrEmpty(pattern))
        {
            return true;
        }

        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        return text.Contains(pattern, StringComparison.OrdinalIgnoreCase);
    }

    public bool IsWithinTimeRange(UnitRecord unit, DateTime? start, DateTime? endTime)
    {
        ArgumentNullException.ThrowIfNull(unit);

        if (start == null && endTime == null)
        {
            return true;
        }

        if (unit.Timestamp == null)
        {
            return true;
        }

        DateTime ts = unit.Timestamp.Value;
        if (start.HasValue && ts < start.Value)
        {
            return false;
        }

        if (endTime.HasValue && ts > endTime.Value)
        {
            return false;
        }

        return true;
    }

    internal IReadOnlyList<MachineConfig>? Machines => _machines;

    public bool IsUnitInScope(UnitRecord unit, UnitFilterSpec spec)
    {
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(spec);

        string expected = ResolveExpectedSource(spec.SourceName, _machines);
        return IsUnitInScope(unit, spec, expected);
    }

    public bool IsUnitInScope(UnitRecord unit, UnitFilterSpec spec, string resolvedExpectedSource)
    {
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(spec);

        if (resolvedExpectedSource.Length > 0 && !string.Equals(unit.Source, resolvedExpectedSource, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!MatchesPmntPattern(unit.Pmnt, spec.PmntPattern))
        {
            return false;
        }

        if (!TextContains(unit.PanelName, spec.PanelPattern))
        {
            return false;
        }

        if (!IsWithinTimeRange(unit, spec.StartTime, spec.EndTime))
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Evaluates the Stage-3 display projection predicates (<see cref="UnitFilterSpec.Status"/>,
    /// <see cref="UnitFilterSpec.ApiFilter"/>, <see cref="UnitFilterSpec.DefectType"/>, and
    /// <see cref="UnitFilterSpec.ApiDefectCodePattern"/>) for a single unit.
    /// Single source of truth shared across <see cref="IsUnitDisplayed"/> and <see cref="GuiDisplayState"/>.
    /// </summary>
    internal static bool MatchesDisplayFilter(UnitRecord unit, UnitFilterSpec spec)
    {
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(spec);

        bool isNg = unit.IsNg;
        if (spec.Status == UnitStatusFilter.NgOnly && !isNg)
        {
            return false;
        }

        if (spec.Status == UnitStatusFilter.OkOnly && isNg)
        {
            return false;
        }

        switch (spec.ApiFilter)
        {
            case ApiResultFilter.ApiNg:
                if (!GuiDisplayState.UnitHasAoiNg(unit))
                {
                    return false;
                }
                break;
            case ApiResultFilter.ApiOk:
                if (!GuiDisplayState.UnitHasAoiOk(unit))
                {
                    return false;
                }
                break;
            case ApiResultFilter.EscapeOtpOkApiNg:
                if (isNg || !GuiDisplayState.UnitHasAoiNg(unit))
                {
                    return false;
                }
                break;
            case ApiResultFilter.AnyNg:
                if (!isNg && !GuiDisplayState.UnitHasAoiNg(unit))
                {
                    return false;
                }
                break;
        }

        if (spec.DefectType != DefectFilterType.All)
        {
            string? targetDefect = spec.DefectType switch
            {
                DefectFilterType.Xylv => "XYLV",
                DefectFilterType.PowerOn => "POWERON",
                DefectFilterType.PowerOff => "POWEROFF",
                DefectFilterType.Flicker => "FLICKER",
                _ => null
            };

            if (targetDefect is not null)
            {
                bool matchedDefect = false;
                var errors = unit.Errors;
                if (errors is not null)
                {
                    for (int i = 0; i < errors.Count; i++)
                    {
                        if (string.Equals(errors[i], targetDefect, StringComparison.OrdinalIgnoreCase))
                        {
                            matchedDefect = true;
                            break;
                        }
                    }
                }

                if (!matchedDefect)
                {
                    return false;
                }
            }
        }

        string? codePattern = spec.ApiDefectCodePattern;
        if (!string.IsNullOrEmpty(codePattern))
        {
            if (unit.UnloadInfo is not { } unload || !MatchesApiDefectCode(unload, codePattern))
            {
                return false;
            }
        }

        return true;
    }

    private static bool MatchesApiDefectCode(UnloadRecordInfo unload, string pattern)
    {
        if (!string.IsNullOrEmpty(unload.AoiDefectCode) &&
            unload.AoiDefectCode.Contains(pattern, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrEmpty(unload.DefectCodes) &&
            unload.DefectCodes.Contains(pattern, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (unload.AoiDefects is { Count: > 0 } defects)
        {
            for (int i = 0; i < defects.Count; i++)
            {
                string defectCode = defects[i].DefectCode;
                if (!string.IsNullOrEmpty(defectCode) &&
                    defectCode.Contains(pattern, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return unload.AoiAbnormalKind switch
        {
            AoiAbnormalKind.PicAbnormal =>
                "MFFFO".Contains(pattern, StringComparison.OrdinalIgnoreCase) ||
                "PicAbnormal".Contains(pattern, StringComparison.OrdinalIgnoreCase),
            AoiAbnormalKind.AlgAbnormal =>
                "MFPTN".Contains(pattern, StringComparison.OrdinalIgnoreCase) ||
                "AlgAbnormal".Contains(pattern, StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }

    public bool IsUnitDisplayed(UnitRecord unit, UnitFilterSpec spec) =>
        MatchesDisplayFilter(unit, spec);
}
