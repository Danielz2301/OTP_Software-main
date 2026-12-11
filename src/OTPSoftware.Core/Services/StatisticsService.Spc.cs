namespace OTPSoftware.Core.Services;

using System;
using System.Buffers;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;

public sealed partial class StatisticsService
{
    private const double SqrtTwoPi = 2.506628274631000502415765284811;

    /// <summary>
    /// Evaluates the probability density function of the Gaussian normal distribution
    /// f(x) = (1 / (sigma * sqrt(2 * pi))) * exp(-0.5 * ((x - mu) / sigma)^2).
    /// </summary>
    public static double EvaluateGaussianPdf(double x, double mean, double stdDev)
    {
        if (stdDev <= 1e-12 || !double.IsFinite(x) || !double.IsFinite(mean) || !double.IsFinite(stdDev))
        {
            return 0.0;
        }

        double diff = x - mean;
        double z = double.IsFinite(diff)
            ? diff / stdDev
            : ((x * 0.5) - (mean * 0.5)) / (stdDev * 0.5);
        double denom = stdDev * SqrtTwoPi;
        double result = double.IsFinite(denom) ? Math.Exp(-0.5 * z * z) / denom : 0.0;
        return double.IsFinite(result) ? result : 0.0;
    }

    /// <summary>
    /// Resolves canonical optical parameter name and any alternate MES log alias without heap allocation for known keys.
    /// </summary>
    internal static string TryCanonicalizeOpticalKey(ReadOnlySpan<char> rawName) =>
        TryCanonicalizeOpticalKey(rawName, out _);

    internal static string TryCanonicalizeOpticalKey(ReadOnlySpan<char> rawName, out string alias)
    {
        ReadOnlySpan<char> trimmed = rawName.Trim();
        if (trimmed.IsEmpty)
        {
            alias = string.Empty;
            return string.Empty;
        }

        if (EqualsIgnoringSeparators(trimmed, "whitelv") ||
            EqualsIgnoringSeparators(trimmed, "lv"))
        {
            alias = "whitelv";
            return "White_Lv";
        }

        if (EqualsIgnoringSeparators(trimmed, "blacklv"))
        {
            alias = "blacklv";
            return "Black_Lv";
        }

        if (EqualsIgnoringSeparators(trimmed, "greenlv"))
        {
            alias = "greenlv";
            return "Green_Lv";
        }

        if (EqualsIgnoringSeparators(trimmed, "redlv"))
        {
            alias = "redlv";
            return "Red_Lv";
        }

        if (EqualsIgnoringSeparators(trimmed, "bluelv"))
        {
            alias = "bluelv";
            return "Blue_Lv";
        }

        if (EqualsIgnoringSeparators(trimmed, "l0lv"))
        {
            alias = "l0lv";
            return "L0_Lv";
        }

        if (EqualsIgnoringSeparators(trimmed, "measuredarea"))
        {
            alias = string.Empty;
            return "measured_area";
        }

        if (EqualsIgnoringSeparators(trimmed, "contrast") ||
            EqualsIgnoringSeparators(trimmed, "cr"))
        {
            alias = string.Empty;
            return "contrast";
        }

        if (EqualsIgnoringSeparators(trimmed, "ntsc"))
        {
            alias = string.Empty;
            return "ntsc";
        }

        if (EqualsIgnoringSeparators(trimmed, "cct") ||
            EqualsIgnoringSeparators(trimmed, "colortemp") ||
            EqualsIgnoringSeparators(trimmed, "tc"))
        {
            alias = "colortemp";
            return "cct";
        }

        if (EqualsIgnoringSeparators(trimmed, "flk") ||
            EqualsIgnoringSeparators(trimmed, "flicker"))
        {
            alias = "flicker";
            return "Flk";
        }

        if (EqualsIgnoringSeparators(trimmed, "whitex"))
        {
            alias = "white_x";
            return "whitex";
        }

        if (EqualsIgnoringSeparators(trimmed, "whitey"))
        {
            alias = "white_y";
            return "whitey";
        }

        if (EqualsIgnoringSeparators(trimmed, "redx"))
        {
            alias = "red_x";
            return "redx";
        }

        if (EqualsIgnoringSeparators(trimmed, "redy"))
        {
            alias = "red_y";
            return "redy";
        }

        if (EqualsIgnoringSeparators(trimmed, "greenx"))
        {
            alias = "green_x";
            return "greenx";
        }

        if (EqualsIgnoringSeparators(trimmed, "greeny"))
        {
            alias = "green_y";
            return "greeny";
        }

        if (EqualsIgnoringSeparators(trimmed, "bluex"))
        {
            alias = "blue_x";
            return "bluex";
        }

        if (EqualsIgnoringSeparators(trimmed, "bluey"))
        {
            alias = "blue_y";
            return "bluey";
        }

        if (EqualsIgnoringSeparators(trimmed, "opticsresult"))
        {
            alias = string.Empty;
            return "opticsresult";
        }

        if (EqualsIgnoringSeparators(trimmed, "afresult"))
        {
            alias = string.Empty;
            return "afresult";
        }

        if (EqualsIgnoringSeparators(trimmed, "result"))
        {
            alias = string.Empty;
            return "result";
        }

        if (EqualsIgnoringSeparators(trimmed, "testresult"))
        {
            alias = string.Empty;
            return "testresult";
        }

        alias = string.Empty;
        return string.Empty;
    }

    /// <summary>
    /// Resolves canonical optical parameter name and any alternate MES log alias.
    /// </summary>
    public static string CanonicalizeSpcParameterName(string? parameterName, out string alias)
    {
        ReadOnlySpan<char> trimmed = parameterName is null ? default : parameterName.AsSpan().Trim();
        if (trimmed.IsEmpty)
        {
            alias = "whitelv";
            return "White_Lv";
        }

        string canonical = TryCanonicalizeOpticalKey(trimmed, out alias);
        return canonical.Length > 0 ? canonical : trimmed.ToString();
    }

    /// <summary>
    /// Returns true when <paramref name="parameterName"/> represents any CIE 1931 chromaticity coordinate channel
    /// (White/Red/Green/Blue x or y in underscore or canonical form).
    /// </summary>
    public static bool IsChromaticityParameter(string? parameterName)
    {
        if (string.IsNullOrWhiteSpace(parameterName))
        {
            return false;
        }

        string canonical = TryCanonicalizeOpticalKey(parameterName.AsSpan().Trim());
        return canonical is "whitex" or "whitey"
            or "redx" or "redy"
            or "greenx" or "greeny"
            or "bluex" or "bluey";
    }

    /// <summary>
    /// Resolves default optical specification limits (LSL, USL), merging single-sided caller overrides with built-in defaults.
    /// </summary>
    public static void ResolveDefaultSpcSpecLimits(
        string canonicalParam,
        ReadOnlySpan<double> values,
        double? explicitLsl,
        double? explicitUsl,
        out double? resolvedLsl,
        out double? resolvedUsl,
        out string specDisplay)
    {
        GetBuiltInSpcSpecLimits(canonicalParam, values, out double? defaultLsl, out double? defaultUsl, out string defaultDisplay);

        double? cleanLsl = (explicitLsl.HasValue && double.IsFinite(explicitLsl.Value)) ? explicitLsl.Value : null;
        double? cleanUsl = (explicitUsl.HasValue && double.IsFinite(explicitUsl.Value)) ? explicitUsl.Value : null;

        if (cleanLsl.HasValue || cleanUsl.HasValue)
        {
            if (cleanLsl.HasValue && cleanUsl.HasValue && cleanLsl.Value > cleanUsl.Value)
            {
                resolvedLsl = defaultLsl;
                resolvedUsl = defaultUsl;
                specDisplay = defaultDisplay;
                return;
            }

            resolvedLsl = cleanLsl ?? defaultLsl;
            resolvedUsl = cleanUsl ?? defaultUsl;
            if (resolvedLsl.HasValue && resolvedUsl.HasValue && resolvedLsl.Value > resolvedUsl.Value)
            {
                if (cleanLsl.HasValue && !cleanUsl.HasValue)
                {
                    resolvedUsl = null;
                }
                else if (cleanUsl.HasValue && !cleanLsl.HasValue)
                {
                    resolvedLsl = null;
                }
            }

            specDisplay = FormatSpcSpecDisplay(resolvedLsl, resolvedUsl);
            return;
        }

        resolvedLsl = defaultLsl;
        resolvedUsl = defaultUsl;
        specDisplay = defaultDisplay;
    }

    private static bool IsPercentScaleValues(ReadOnlySpan<double> values)
    {
        int finiteCount = 0;
        int aboveCount = 0;
        for (int i = 0; i < values.Length; i++)
        {
            double v = values[i];
            if (!double.IsFinite(v))
            {
                continue;
            }

            finiteCount++;
            if (v > 1.5)
            {
                aboveCount++;
            }
        }

        return finiteCount > 0 && (long)aboveCount * 2 > finiteCount;
    }

    private static void GetBuiltInSpcSpecLimits(
        string canonicalParam,
        ReadOnlySpan<double> values,
        out double? resolvedLsl,
        out double? resolvedUsl,
        out string specDisplay)
    {
        if (string.Equals(canonicalParam, "White_Lv", StringComparison.OrdinalIgnoreCase))
        {
            resolvedLsl = 300.0;
            resolvedUsl = null;
            specDisplay = ">= 300.000";
            return;
        }

        if (string.Equals(canonicalParam, "contrast", StringComparison.OrdinalIgnoreCase))
        {
            resolvedLsl = 1050.0;
            resolvedUsl = null;
            specDisplay = ">= 1050";
            return;
        }

        if (string.Equals(canonicalParam, "ntsc", StringComparison.OrdinalIgnoreCase))
        {
            bool isPercentScale = IsPercentScaleValues(values);
            resolvedLsl = isPercentScale ? 42.0 : 0.42;
            resolvedUsl = null;
            specDisplay = isPercentScale ? ">= 42%" : ">= 0.42";
            return;
        }

        if (string.Equals(canonicalParam, "cct", StringComparison.OrdinalIgnoreCase))
        {
            resolvedLsl = 5500.0;
            resolvedUsl = 8000.0;
            specDisplay = "5500 ~ 8000";
            return;
        }

        if (string.Equals(canonicalParam, "Flk", StringComparison.OrdinalIgnoreCase))
        {
            resolvedLsl = null;
            resolvedUsl = 30.0;
            specDisplay = "<= 30.0";
            return;
        }

        if (string.Equals(canonicalParam, "whitex", StringComparison.OrdinalIgnoreCase))
        {
            resolvedLsl = 0.288;
            resolvedUsl = 0.338;
            specDisplay = "0.288 ~ 0.338";
            return;
        }

        if (string.Equals(canonicalParam, "whitey", StringComparison.OrdinalIgnoreCase))
        {
            resolvedLsl = 0.304;
            resolvedUsl = 0.354;
            specDisplay = "0.304 ~ 0.354";
            return;
        }

        if (string.Equals(canonicalParam, "redx", StringComparison.OrdinalIgnoreCase))
        {
            resolvedLsl = 0.645;
            resolvedUsl = 0.695;
            specDisplay = "0.645 ~ 0.695";
            return;
        }

        if (string.Equals(canonicalParam, "redy", StringComparison.OrdinalIgnoreCase))
        {
            resolvedLsl = 0.292;
            resolvedUsl = 0.342;
            specDisplay = "0.292 ~ 0.342";
            return;
        }

        if (string.Equals(canonicalParam, "greenx", StringComparison.OrdinalIgnoreCase))
        {
            resolvedLsl = 0.272;
            resolvedUsl = 0.322;
            specDisplay = "0.272 ~ 0.322";
            return;
        }

        if (string.Equals(canonicalParam, "greeny", StringComparison.OrdinalIgnoreCase))
        {
            resolvedLsl = 0.585;
            resolvedUsl = 0.635;
            specDisplay = "0.585 ~ 0.635";
            return;
        }

        if (string.Equals(canonicalParam, "bluex", StringComparison.OrdinalIgnoreCase))
        {
            resolvedLsl = 0.116;
            resolvedUsl = 0.166;
            specDisplay = "0.116 ~ 0.166";
            return;
        }

        if (string.Equals(canonicalParam, "bluey", StringComparison.OrdinalIgnoreCase))
        {
            resolvedLsl = 0.035;
            resolvedUsl = 0.085;
            specDisplay = "0.035 ~ 0.085";
            return;
        }

        resolvedLsl = null;
        resolvedUsl = null;
        specDisplay = "-";
    }

    private static string FormatSpcSpecDisplay(double? lsl, double? usl)
    {
        if (lsl.HasValue && usl.HasValue)
        {
            return $"{lsl.Value.ToString("G6", CultureInfo.InvariantCulture)} ~ {usl.Value.ToString("G6", CultureInfo.InvariantCulture)}";
        }

        if (lsl.HasValue)
        {
            return $">= {lsl.Value.ToString("G6", CultureInfo.InvariantCulture)}";
        }

        if (usl.HasValue)
        {
            return $"<= {usl.Value.ToString("G6", CultureInfo.InvariantCulture)}";
        }

        return "-";
    }

    /// <summary>
    /// Single-pass, zero-allocation Welford online statistical calculation of Mean (mu), StdDev (sigma),
    /// Min, Max, TotalCount, and process capability indices Cp / Cpk over a <see cref="ReadOnlySpan{Double}"/>.
    /// Does not use LINQ or heap allocations.
    /// </summary>
    public SpcMetrics ComputeSpcMetrics(
        ReadOnlySpan<double> values,
        double? lsl = null,
        double? usl = null,
        bool useSampleStdDev = true)
    {
        double? cleanLsl = (lsl.HasValue && double.IsFinite(lsl.Value)) ? lsl.Value : null;
        double? cleanUsl = (usl.HasValue && double.IsFinite(usl.Value)) ? usl.Value : null;
        if (cleanLsl.HasValue && cleanUsl.HasValue && cleanLsl.Value > cleanUsl.Value)
        {
            cleanLsl = null;
            cleanUsl = null;
        }

        int count = 0;
        double mean = 0.0;
        double m2 = 0.0;
        double min = double.MaxValue;
        double max = double.MinValue;
        int inSpec = 0;
        int outOfSpec = 0;

        for (int i = 0; i < values.Length; i++)
        {
            double x = values[i];
            if (!double.IsFinite(x))
            {
                continue;
            }

            count++;
            double delta = x - mean;
            mean += delta / count;
            double delta2 = x - mean;
            m2 += delta * delta2;

            if (x < min) min = x;
            if (x > max) max = x;

            bool withinSpec = (!cleanLsl.HasValue || x >= cleanLsl.Value) &&
                              (!cleanUsl.HasValue || x <= cleanUsl.Value);
            if (withinSpec)
            {
                inSpec++;
            }
            else
            {
                outOfSpec++;
            }
        }

        if (count == 0)
        {
            return new SpcMetrics
            {
                Lsl = cleanLsl,
                Usl = cleanUsl
            };
        }

        double stdDev = 0.0;
        if (!double.IsFinite(mean) || !double.IsFinite(m2))
        {
            double maxAbs = Math.Max(Math.Abs(min), Math.Abs(max));
            if (maxAbs > 0.0 && double.IsFinite(maxAbs))
            {
                int scaledCount = 0;
                double scaledMean = 0.0;
                double scaledM2 = 0.0;

                for (int i = 0; i < values.Length; i++)
                {
                    double x = values[i];
                    if (!double.IsFinite(x))
                    {
                        continue;
                    }

                    scaledCount++;
                    double sx = x / maxAbs;
                    double sDelta = sx - scaledMean;
                    scaledMean += sDelta / scaledCount;
                    double sDelta2 = sx - scaledMean;
                    scaledM2 += sDelta * sDelta2;
                }

                double recomputedMean = Math.Clamp(scaledMean, -1.0, 1.0) * maxAbs;
                mean = double.IsFinite(recomputedMean) ? Math.Clamp(recomputedMean, min, max) : 0.0;

                if (count > 1)
                {
                    int denom = useSampleStdDev ? (count - 1) : count;
                    double scaledVar = scaledM2 / denom;
                    if (scaledVar > 0.0 && double.IsFinite(scaledVar))
                    {
                        double recomputedStdDev = Math.Sqrt(scaledVar) * maxAbs;
                        stdDev = double.IsFinite(recomputedStdDev) ? recomputedStdDev : double.MaxValue;
                    }
                }
            }
            else
            {
                mean = 0.0;
                stdDev = 0.0;
            }
        }
        else if (count > 1)
        {
            int denom = useSampleStdDev ? (count - 1) : count;
            double variance = m2 / denom;
            if (variance > 0.0 && double.IsFinite(variance))
            {
                stdDev = Math.Sqrt(variance);
            }
        }

        double? cp = null;
        double? cpk = null;

        if (stdDev > 1e-12 && double.IsFinite(stdDev))
        {
            double threeSigma = 3.0 * stdDev;
            double sixSigma = 6.0 * stdDev;
            if (double.IsFinite(threeSigma))
            {
                if (cleanLsl.HasValue && cleanUsl.HasValue)
                {
                    if (cleanUsl.Value > cleanLsl.Value)
                    {
                        if (double.IsFinite(sixSigma))
                        {
                            double rawCp = (cleanUsl.Value - cleanLsl.Value) / sixSigma;
                            if (double.IsFinite(rawCp))
                            {
                                cp = rawCp;
                            }
                        }

                        double rawCpu = (cleanUsl.Value - mean) / threeSigma;
                        double rawCpl = (mean - cleanLsl.Value) / threeSigma;
                        if (double.IsFinite(rawCpu) && double.IsFinite(rawCpl))
                        {
                            double rawCpk = Math.Min(rawCpu, rawCpl);
                            if (double.IsFinite(rawCpk))
                            {
                                cpk = rawCpk;
                            }
                        }
                    }
                }
                else if (cleanLsl.HasValue)
                {
                    double rawCpk = (mean - cleanLsl.Value) / threeSigma;
                    if (double.IsFinite(rawCpk))
                    {
                        cpk = rawCpk;
                    }
                }
                else if (cleanUsl.HasValue)
                {
                    double rawCpk = (cleanUsl.Value - mean) / threeSigma;
                    if (double.IsFinite(rawCpk))
                    {
                        cpk = rawCpk;
                    }
                }
            }
        }

        return new SpcMetrics
        {
            Mean = mean,
            StdDev = stdDev,
            Min = min,
            Max = max,
            TotalCount = count,
            Lsl = cleanLsl,
            Usl = cleanUsl,
            Cp = cp,
            Cpk = cpk,
            InSpecCount = inSpec,
            OutOfSpecCount = outOfSpec
        };
    }

    /// <summary>
    /// Matches parameter names with case-insensitivity, aliases, and hyphen/underscore normalization.
    /// Zero-allocation parameter name matcher (case-insensitive, ignoring '_' and '-' separators and stackalloc-free).
    /// </summary>
    public static bool IsParamNameMatch(
        ReadOnlySpan<char> key,
        ReadOnlySpan<char> canonicalParam,
        ReadOnlySpan<char> aliasParam)
    {
        if (key.Equals(canonicalParam, StringComparison.OrdinalIgnoreCase) ||
            (!aliasParam.IsEmpty && key.Equals(aliasParam, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (EqualsIgnoringSeparators(key, canonicalParam))
        {
            return true;
        }

        if (!aliasParam.IsEmpty && EqualsIgnoringSeparators(key, aliasParam))
        {
            return true;
        }

        if (EqualsIgnoringSeparators(canonicalParam, "whitelv") &&
            EqualsIgnoringSeparators(key, "lv"))
        {
            return true;
        }

        if (EqualsIgnoringSeparators(canonicalParam, "contrast") &&
            EqualsIgnoringSeparators(key, "cr"))
        {
            return true;
        }

        if (EqualsIgnoringSeparators(canonicalParam, "cct") &&
            (EqualsIgnoringSeparators(key, "tc") ||
             EqualsIgnoringSeparators(key, "colortemp")))
        {
            return true;
        }

        return false;
    }

    private static bool EqualsIgnoringSeparators(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
    {
        if (a.IsEmpty || b.IsEmpty)
        {
            return false;
        }

        int ia = 0;
        int ib = 0;
        while (true)
        {
            while (ia < a.Length && (a[ia] == '_' || a[ia] == '-')) ia++;
            while (ib < b.Length && (b[ib] == '_' || b[ib] == '-')) ib++;

            bool aDone = ia >= a.Length;
            bool bDone = ib >= b.Length;
            if (aDone || bDone)
            {
                return aDone && bDone;
            }

            if (!a.Slice(ia, 1).Equals(b.Slice(ib, 1), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            ia++;
            ib++;
        }
    }

    private static readonly FrozenSet<string> AllowedOpticalUnitSuffixes = FrozenSet.Create(
        StringComparer.OrdinalIgnoreCase,
        "nit", "nits", "cd/m2", "cd/m^2", "cd/m\u00B2", "cd/\u33A1",
        "k", ":1", "db", "ev", "lx", "lux", "lm", "lm/w",
        "hz", "khz", "mhz", "ms", "us", "ns", "s",
        "v", "mv", "a", "ma", "ua", "mm", "um", "nm", "deg", "\u00B0");

    private static bool IsAllowedOpticalUnitSuffix(ReadOnlySpan<char> suffix) =>
        !suffix.IsEmpty &&
        AllowedOpticalUnitSuffixes.GetAlternateLookup<ReadOnlySpan<char>>().Contains(suffix);

    /// <summary>
    /// Parses numeric parameter values with optional trailing optical unit suffixes (e.g. 320.5nit, 6500K, 1280:1, 2.4dB, cd/m2, cd/m², 45°).
    /// Rejects non-optical suffixes such as dates, timestamps, ranges, hex literals, status tokens, and mixed unit+percent strings.
    /// Zero heap allocations using Span scanner.
    /// </summary>
    public static bool TryParseOpticalNumericValue(
        ReadOnlySpan<char> rawSpan,
        bool requirePositive,
        out double value)
    {
        value = 0.0;
        ReadOnlySpan<char> valSpan = rawSpan.Trim("[] \t\r\n");
        if (valSpan.IsEmpty)
        {
            return false;
        }

        bool hadPercent = valSpan.EndsWith('%');
        if (hadPercent)
        {
            valSpan = valSpan[..^1].Trim();
            if (valSpan.IsEmpty)
            {
                return false;
            }
        }

        if (double.TryParse(valSpan, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) &&
            double.IsFinite(parsed) &&
            (!requirePositive || parsed > 0.0))
        {
            value = parsed;
            return true;
        }

        if (hadPercent)
        {
            return false;
        }

        // Fallback: strip trailing optical engineering units without misconsuming unit prefixes (e.g. eV, ea, +/-)
        int numLen = 0;
        while (numLen < valSpan.Length)
        {
            char c = valSpan[numLen];
            if (char.IsAsciiDigit(c) || c == '.')
            {
                numLen++;
            }
            else if (c is '+' or '-')
            {
                bool allowSign = numLen == 0 ||
                    (valSpan[numLen - 1] is 'e' or 'E' &&
                     numLen + 1 < valSpan.Length &&
                     char.IsAsciiDigit(valSpan[numLen + 1]));
                if (!allowSign)
                    break;

                numLen++;
            }
            else if (c is 'e' or 'E')
            {
                bool hasMantissaDigit = numLen > 0 &&
                    (char.IsAsciiDigit(valSpan[numLen - 1]) ||
                     (numLen >= 2 && valSpan[numLen - 1] == '.' && char.IsAsciiDigit(valSpan[numLen - 2])));
                bool hasValidExponent = hasMantissaDigit &&
                    numLen + 1 < valSpan.Length &&
                    (char.IsAsciiDigit(valSpan[numLen + 1]) ||
                     (valSpan[numLen + 1] is '+' or '-' && numLen + 2 < valSpan.Length && char.IsAsciiDigit(valSpan[numLen + 2])));
                if (!hasValidExponent)
                    break;

                numLen++;
            }
            else
            {
                break;
            }
        }

        if (numLen > 0 && numLen < valSpan.Length)
        {
            ReadOnlySpan<char> suffix = valSpan[numLen..].Trim();
            if (!IsAllowedOpticalUnitSuffix(suffix))
            {
                return false;
            }

            ReadOnlySpan<char> candidate = valSpan[..numLen].Trim();
            if (double.TryParse(candidate, NumberStyles.Float, CultureInfo.InvariantCulture, out double unitStripped) &&
                double.IsFinite(unitStripped) &&
                (!requirePositive || unitStripped > 0.0))
            {
                value = unitStripped;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Zero-allocation span scanner extracting a numeric parameter value from an MES OTPDEFECTVALUE string.
    /// Supports both '=' and ':' key-value separators and optical engineering units.
    /// </summary>
    public static bool TryExtractParameterFromDefectValue(
        ReadOnlySpan<char> rawText,
        ReadOnlySpan<char> canonicalParam,
        ReadOnlySpan<char> aliasParam,
        bool requirePositive,
        out double value)
    {
        value = 0.0;
        ReadOnlySpan<char> span = rawText.Trim();
        if (span.IsEmpty)
        {
            return false;
        }

        int openTag = span.IndexOf("<OTPDEFECTVALUE>", StringComparison.OrdinalIgnoreCase);
        if (openTag >= 0)
        {
            span = span[(openTag + "<OTPDEFECTVALUE>".Length)..];
            int closeTag = span.IndexOf("</OTPDEFECTVALUE>", StringComparison.OrdinalIgnoreCase);
            if (closeTag >= 0)
            {
                span = span[..closeTag];
            }
            span = span.Trim();
        }

        span = span.Trim("[]").Trim();
        if (span.IsEmpty)
        {
            return false;
        }

        while (!span.IsEmpty)
        {
            int sepIdx = span.IndexOfAny(DefectParamSeparators);
            ReadOnlySpan<char> token;
            if (sepIdx < 0)
            {
                token = span;
                span = default;
            }
            else
            {
                token = span[..sepIdx];
                span = span[(sepIdx + 1)..];
            }

            token = TrimDefectTokenSpan(token);
            if (token.IsEmpty)
            {
                continue;
            }

            int eqIdx = token.IndexOfAny(DefectKeyValueDelimiters);
            if (eqIdx <= 0)
            {
                continue;
            }

            ReadOnlySpan<char> key = TrimDefectTokenSpan(token[..eqIdx]);
            if (!IsParamNameMatch(key, canonicalParam, aliasParam))
            {
                continue;
            }

            ReadOnlySpan<char> valSpan = token[(eqIdx + 1)..].Trim();
            if (TryParseOpticalNumericValue(valSpan, requirePositive, out value))
            {
                return true;
            }
        }

        return false;
    }

    private static ReadOnlySpan<char> TrimDefectTokenSpan(ReadOnlySpan<char> span)
    {
        int start = span.IndexOfAnyExcept(DefectTokenTrimChars);
        if (start < 0)
        {
            return ReadOnlySpan<char>.Empty;
        }

        int end = span.LastIndexOfAnyExcept(DefectTokenTrimChars);
        return span[start..(end + 1)];
    }

    public double[] ExtractMesParameterValues(
        IReadOnlyList<MesPanelDetailRecord> mesRecords,
        string parameterName)
    {
        if (mesRecords is null || mesRecords.Count == 0)
        {
            return [];
        }

        string canonical = CanonicalizeSpcParameterName(parameterName, out string alias);
        ReadOnlySpan<char> canonicalSpan = canonical.AsSpan();
        ReadOnlySpan<char> aliasSpan = alias.AsSpan();
        bool requirePositive = string.Equals(canonical, "contrast", StringComparison.OrdinalIgnoreCase) ||
                               string.Equals(canonical, "ntsc", StringComparison.OrdinalIgnoreCase);

        double[] buffer = ArrayPool<double>.Shared.Rent(mesRecords.Count);
        int count = 0;
        try
        {
            for (int i = 0; i < mesRecords.Count; i++)
            {
                var record = mesRecords[i];
                if (record is null)
                {
                    continue;
                }

                if (TryExtractParameterFromMesRecord(record, canonicalSpan, aliasSpan, requirePositive, out double extracted))
                {
                    buffer[count++] = extracted;
                }
            }

            if (count == 0)
            {
                return [];
            }

            var result = new double[count];
            buffer.AsSpan(0, count).CopyTo(result);
            return result;
        }
        finally
        {
            ArrayPool<double>.Shared.Return(buffer);
        }
    }

    private static bool TryExtractParameterFromMesRecord(
        MesPanelDetailRecord record,
        ReadOnlySpan<char> canonicalSpan,
        ReadOnlySpan<char> aliasSpan,
        bool requirePositive,
        out double value)
    {
        if (!string.IsNullOrEmpty(record.OtpDefectValue) &&
            TryExtractParameterFromDefectValue(record.OtpDefectValue.AsSpan(), canonicalSpan, aliasSpan, requirePositive, out value))
        {
            return true;
        }

        var parameters = record.Parameters;
        if (parameters is { Count: > 0 })
        {
            for (int p = 0; p < parameters.Count; p++)
            {
                var row = parameters[p];
                if (row is null || string.IsNullOrEmpty(row.ParamName) || string.IsNullOrEmpty(row.ParamValue))
                {
                    continue;
                }

                ReadOnlySpan<char> pName = row.ParamName.AsSpan().Trim();
                if (!IsParamNameMatch(pName, canonicalSpan, aliasSpan))
                {
                    continue;
                }

                ReadOnlySpan<char> pVal = row.ParamValue.AsSpan();
                if (TryParseOpticalNumericValue(pVal, requirePositive, out value))
                {
                    return true;
                }
            }
        }

        value = 0.0;
        return false;
    }

    public double[] ExtractMesParameterValues(
        IReadOnlyList<string> otpDefectValues,
        string parameterName)
    {
        if (otpDefectValues is null || otpDefectValues.Count == 0)
        {
            return [];
        }

        string canonical = CanonicalizeSpcParameterName(parameterName, out string alias);
        ReadOnlySpan<char> canonicalSpan = canonical.AsSpan();
        ReadOnlySpan<char> aliasSpan = alias.AsSpan();
        bool requirePositive = string.Equals(canonical, "contrast", StringComparison.OrdinalIgnoreCase) ||
                               string.Equals(canonical, "ntsc", StringComparison.OrdinalIgnoreCase);

        double[] buffer = ArrayPool<double>.Shared.Rent(otpDefectValues.Count);
        int count = 0;
        try
        {
            for (int i = 0; i < otpDefectValues.Count; i++)
            {
                string? raw = otpDefectValues[i];
                if (!string.IsNullOrEmpty(raw) &&
                    TryExtractParameterFromDefectValue(raw.AsSpan(), canonicalSpan, aliasSpan, requirePositive, out double val))
                {
                    buffer[count++] = val;
                }
            }

            if (count == 0)
            {
                return [];
            }

            var result = new double[count];
            buffer.AsSpan(0, count).CopyTo(result);
            return result;
        }
        finally
        {
            ArrayPool<double>.Shared.Return(buffer);
        }
    }

    public SpcHistogramData GetSpcHistogramData(
        IReadOnlyList<double> values,
        string parameterName = "White_Lv",
        double? lsl = null,
        double? usl = null,
        int binCount = 0)
    {
        if (values is null || values.Count == 0)
        {
            return GetSpcHistogramData(ReadOnlySpan<double>.Empty, parameterName, lsl, usl, binCount);
        }

        if (values is double[] arr)
        {
            return GetSpcHistogramData(arr.AsSpan(), parameterName, lsl, usl, binCount);
        }

        if (values is List<double> list)
        {
            return GetSpcHistogramData(CollectionsMarshal.AsSpan(list), parameterName, lsl, usl, binCount);
        }

        double[] rented = ArrayPool<double>.Shared.Rent(values.Count);
        try
        {
            for (int i = 0; i < values.Count; i++)
            {
                rented[i] = values[i];
            }
            return GetSpcHistogramData(rented.AsSpan(0, values.Count), parameterName, lsl, usl, binCount);
        }
        finally
        {
            ArrayPool<double>.Shared.Return(rented);
        }
    }

    public SpcHistogramData GetSpcHistogramData(
        IReadOnlyList<MesPanelDetailRecord> mesRecords,
        string parameterName = "White_Lv",
        double? lsl = null,
        double? usl = null,
        int binCount = 0)
    {
        double[] values = ExtractMesParameterValues(mesRecords, parameterName);
        return GetSpcHistogramData(values.AsSpan(), parameterName, lsl, usl, binCount);
    }

    public SpcHistogramData GetSpcHistogramData(
        IReadOnlyList<UnitRecord> units,
        string parameterName = "White_Lv",
        IReadOnlyList<MesPanelDetailRecord>? mesRecords = null,
        double? lsl = null,
        double? usl = null,
        int binCount = 0)
    {
        if (units is null || units.Count == 0)
        {
            return mesRecords is { Count: > 0 }
                ? GetSpcHistogramData(mesRecords, parameterName, lsl, usl, binCount)
                : GetSpcHistogramData(ReadOnlySpan<double>.Empty, parameterName, lsl, usl, binCount);
        }

        string canonical = CanonicalizeSpcParameterName(parameterName, out string alias);
        ReadOnlySpan<char> canonicalSpan = canonical.AsSpan();
        ReadOnlySpan<char> aliasSpan = alias.AsSpan();
        bool requirePositive = string.Equals(canonical, "contrast", StringComparison.OrdinalIgnoreCase) ||
                               string.Equals(canonical, "ntsc", StringComparison.OrdinalIgnoreCase);

        bool mesLookupBuilt = false;
        Dictionary<(string Machine, string PanelName), List<TimedMesSample>>? byMachineAndPanel = null;
        Dictionary<string, List<TimedMesSample>>? byPanelFallback = null;
        Dictionary<string, List<TimedMesSample>>? byAnyMachinePanelFallback = null;
        bool[]? consumedMes = null;

        double[] buffer = ArrayPool<double>.Shared.Rent(units.Count);
        int count = 0;
        try
        {
            for (int i = 0; i < units.Count; i++)
            {
                var u = units[i];
                if (u is null)
                {
                    continue;
                }

                string? unloadOtp = u.UnloadInfo?.OtpDefectValue;
                if (!string.IsNullOrWhiteSpace(unloadOtp) &&
                    TryExtractParameterFromDefectValue(unloadOtp.AsSpan(), canonicalSpan, aliasSpan, requirePositive, out double unloadVal))
                {
                    buffer[count++] = unloadVal;
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(u.MesResult) &&
                    TryExtractParameterFromDefectValue(u.MesResult.AsSpan(), canonicalSpan, aliasSpan, requirePositive, out double mesResultVal))
                {
                    buffer[count++] = mesResultVal;
                    continue;
                }

                if (mesRecords is not { Count: > 0 } || string.IsNullOrWhiteSpace(u.PanelName))
                {
                    continue;
                }

                if (!mesLookupBuilt)
                {
                    (byMachineAndPanel, byPanelFallback, byAnyMachinePanelFallback) = BuildMesParameterLookup(
                        mesRecords, canonicalSpan, aliasSpan, requirePositive);
                    consumedMes = ArrayPool<bool>.Shared.Rent(mesRecords.Count);
                    consumedMes.AsSpan(0, mesRecords.Count).Clear();
                    mesLookupBuilt = true;
                }

                Span<bool> consumedSpan = consumedMes.AsSpan(0, mesRecords.Count);
                string panel = u.PanelName.Trim();
                string source = string.IsNullOrWhiteSpace(u.Source) ? string.Empty : u.Source.Trim();

                if (source.Length > 0 &&
                    byMachineAndPanel is not null &&
                    byMachineAndPanel.TryGetValue((source, panel), out var machineBucket))
                {
                    if (TryTakeMatchingSample(machineBucket, u.Timestamp, consumedSpan, out double machineMesVal))
                    {
                        buffer[count++] = machineMesVal;
                    }
                }
                else if (byPanelFallback is not null &&
                         byPanelFallback.TryGetValue(panel, out var fallbackBucket))
                {
                    if (TryTakeMatchingSample(fallbackBucket, u.Timestamp, consumedSpan, out double fallbackMesVal))
                    {
                        buffer[count++] = fallbackMesVal;
                    }
                }
                else if (source.Length == 0 &&
                         byAnyMachinePanelFallback is not null &&
                         byAnyMachinePanelFallback.TryGetValue(panel, out var emptySourceBucket))
                {
                    if (TryTakeMatchingSample(emptySourceBucket, u.Timestamp, consumedSpan, out double emptySourceFallbackVal))
                    {
                        buffer[count++] = emptySourceFallbackVal;
                    }
                }
            }

            return GetSpcHistogramData(buffer.AsSpan(0, count), parameterName, lsl, usl, binCount);
        }
        finally
        {
            ArrayPool<double>.Shared.Return(buffer);
            if (consumedMes is not null)
            {
                ArrayPool<bool>.Shared.Return(consumedMes);
            }
        }
    }

    private readonly record struct TimedMesSample(double Value, long TimestampTicks, int OrderIndex);

    private static (Dictionary<(string Machine, string PanelName), List<TimedMesSample>>? ByMachineAndPanel,
                    Dictionary<string, List<TimedMesSample>>? ByPanelFallback,
                    Dictionary<string, List<TimedMesSample>>? ByAnyMachinePanelFallback) BuildMesParameterLookup(
        IReadOnlyList<MesPanelDetailRecord> mesRecords,
        ReadOnlySpan<char> canonicalSpan,
        ReadOnlySpan<char> aliasSpan,
        bool requirePositive)
    {
        Dictionary<(string Machine, string PanelName), List<TimedMesSample>>? byMachineAndPanel = null;
        Dictionary<string, List<TimedMesSample>>? byPanelFallback = null;
        Dictionary<string, List<TimedMesSample>>? byAnyMachinePanelFallback = null;

        for (int i = 0; i < mesRecords.Count; i++)
        {
            var r = mesRecords[i];
            if (r is null || string.IsNullOrWhiteSpace(r.PanelName))
            {
                continue;
            }

            if (!TryExtractParameterFromMesRecord(r, canonicalSpan, aliasSpan, requirePositive, out double val))
            {
                continue;
            }

            long timestampTicks = !string.IsNullOrWhiteSpace(r.LogTime) &&
                DateTime.TryParse(r.LogTime, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime parsedDt)
                ? parsedDt.Ticks
                : 0L;

            var sample = new TimedMesSample(val, timestampTicks, i);
            string panel = r.PanelName.Trim();
            string machine = string.IsNullOrWhiteSpace(r.Machine) ? string.Empty : r.Machine.Trim();

            if (machine.Length > 0)
            {
                byMachineAndPanel ??= new Dictionary<(string Machine, string PanelName), List<TimedMesSample>>(
                    MachinePanelKeyComparer.Instance);
                if (!byMachineAndPanel.TryGetValue((machine, panel), out var machineList))
                {
                    machineList = [];
                    byMachineAndPanel[(machine, panel)] = machineList;
                }
                machineList.Add(sample);
            }
            else
            {
                byPanelFallback ??= new Dictionary<string, List<TimedMesSample>>(StringComparer.OrdinalIgnoreCase);
                if (!byPanelFallback.TryGetValue(panel, out var panelList))
                {
                    panelList = [];
                    byPanelFallback[panel] = panelList;
                }
                panelList.Add(sample);
            }

            byAnyMachinePanelFallback ??= new Dictionary<string, List<TimedMesSample>>(StringComparer.OrdinalIgnoreCase);
            if (!byAnyMachinePanelFallback.TryGetValue(panel, out var anyList))
            {
                anyList = [];
                byAnyMachinePanelFallback[panel] = anyList;
            }
            anyList.Add(sample);
        }

        return (byMachineAndPanel, byPanelFallback, byAnyMachinePanelFallback);
    }

    private static bool TryTakeMatchingSample(
        List<TimedMesSample> bucket,
        DateTime? unitTimestamp,
        Span<bool> consumed,
        out double value)
    {
        int firstUnusedIdx = -1;
        int bestTimedIdx = -1;
        long bestDiff = long.MaxValue;
        bool hasUnitTs = unitTimestamp.HasValue;
        long unitTicks = hasUnitTs ? unitTimestamp!.Value.Ticks : 0L;

        for (int i = 0; i < bucket.Count; i++)
        {
            TimedMesSample candidate = bucket[i];
            if (consumed[candidate.OrderIndex])
            {
                continue;
            }

            if (firstUnusedIdx < 0)
            {
                firstUnusedIdx = i;
            }

            if (hasUnitTs && candidate.TimestampTicks != 0L)
            {
                long diff = unitTicks >= candidate.TimestampTicks
                    ? unitTicks - candidate.TimestampTicks
                    : candidate.TimestampTicks - unitTicks;
                if (diff < bestDiff)
                {
                    bestDiff = diff;
                    bestTimedIdx = i;
                }
            }
        }

        int chosenIdx = bestTimedIdx >= 0 ? bestTimedIdx : firstUnusedIdx;
        if (chosenIdx < 0)
        {
            value = 0.0;
            return false;
        }

        TimedMesSample chosen = bucket[chosenIdx];
        consumed[chosen.OrderIndex] = true;
        value = chosen.Value;
        return true;
    }

    private sealed class MachinePanelKeyComparer : IEqualityComparer<(string Machine, string PanelName)>
    {
        public static readonly MachinePanelKeyComparer Instance = new();

        public bool Equals((string Machine, string PanelName) x, (string Machine, string PanelName) y) =>
            string.Equals(x.Machine, y.Machine, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(x.PanelName, y.PanelName, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Machine, string PanelName) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Machine),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.PanelName));
    }

    public SpcHistogramData GetSpcHistogramData(
        ReadOnlySpan<double> values,
        string parameterName = "White_Lv",
        double? lsl = null,
        double? usl = null,
        int binCount = 0)
    {
        string canonical = CanonicalizeSpcParameterName(parameterName, out _);
        bool hasCallerBounds = (lsl.HasValue && double.IsFinite(lsl.Value)) || (usl.HasValue && double.IsFinite(usl.Value));
        double? effectiveLsl = (lsl.HasValue && double.IsFinite(lsl.Value)) ? lsl.Value : null;
        double? effectiveUsl = (usl.HasValue && double.IsFinite(usl.Value)) ? usl.Value : null;
        bool usedCustomSpecBounds = false;
        string? customSpecDisplay = null;

        if (_customSpecs is not null && _customSpecs.TryGetValue(canonical, out var customSpec))
        {
            double? customMinClean = customSpec.Min is { } cm && double.IsFinite(cm) ? cm : null;
            double? customMaxClean = customSpec.Max is { } cx && double.IsFinite(cx) ? cx : null;

            bool isNtsc = string.Equals(canonical, "ntsc", StringComparison.OrdinalIgnoreCase);
            bool isNtscPctScale = isNtsc && IsPercentScaleValues(values);

            static double NormalizeCustomBound(bool ntsc, bool pctScale, double raw) =>
                ntsc && raw > 0.0
                    ? (pctScale ? (raw > 1.0 ? raw : raw * 100.0) : (raw > 1.0 ? raw / 100.0 : raw))
                    : raw;

            double? normalizedCustomMin = customMinClean is { } customMin
                ? NormalizeCustomBound(isNtsc, isNtscPctScale, customMin)
                : null;
            double? normalizedCustomMax = customMaxClean is { } customMax
                ? NormalizeCustomBound(isNtsc, isNtscPctScale, customMax)
                : null;

            bool isSelfInvertedCustomSpec =
                normalizedCustomMin.HasValue &&
                normalizedCustomMax.HasValue &&
                normalizedCustomMin.Value > normalizedCustomMax.Value;

            if (!isSelfInvertedCustomSpec)
            {
                double? candidateLsl = effectiveLsl ?? normalizedCustomMin;
                double? candidateUsl = effectiveUsl ?? normalizedCustomMax;

                bool isPairedInverted =
                    candidateLsl.HasValue &&
                    candidateUsl.HasValue &&
                    candidateLsl.Value > candidateUsl.Value;

                if (!isPairedInverted)
                {
                    effectiveLsl = candidateLsl;
                    effectiveUsl = candidateUsl;

                    if (!hasCallerBounds && (normalizedCustomMin.HasValue || normalizedCustomMax.HasValue))
                    {
                        usedCustomSpecBounds = true;
                    }

                    if (!hasCallerBounds && !string.IsNullOrWhiteSpace(customSpec.SpecDisplay))
                    {
                        customSpecDisplay = customSpec.SpecDisplay;
                    }
                }
            }
        }

        double? resolvedLsl;
        double? resolvedUsl;
        string specDisplay;
        if (usedCustomSpecBounds)
        {
            resolvedLsl = effectiveLsl;
            resolvedUsl = effectiveUsl;
            specDisplay = customSpecDisplay ?? FormatSpcSpecDisplay(resolvedLsl, resolvedUsl);
        }
        else
        {
            ResolveDefaultSpcSpecLimits(canonical, values, effectiveLsl, effectiveUsl, out resolvedLsl, out resolvedUsl, out specDisplay);
            if (customSpecDisplay is not null)
            {
                specDisplay = customSpecDisplay;
            }
        }

        SpcMetrics metrics = ComputeSpcMetrics(values, resolvedLsl, resolvedUsl, useSampleStdDev: true);
        if (metrics.TotalCount == 0)
        {
            return new SpcHistogramData
            {
                ParameterName = canonical,
                SpecDisplay = specDisplay,
                Metrics = metrics
            };
        }

        // Auto-select between 20 and 30 frequency bins when binCount <= 0
        int targetBins = binCount > 0
            ? Math.Clamp(binCount, 1, 200)
            : Math.Clamp((int)Math.Ceiling(Math.Sqrt(metrics.TotalCount)), 20, 30);

        double min = metrics.Min;
        double max = metrics.Max;
        double dataSpan = max - min;
        double magnitudeScale = Math.Max(1.0, Math.Max(Math.Abs(min), Math.Abs(max)));

        double histMin;
        double histMax;
        bool degenerateSpan = double.IsFinite(dataSpan) &&
            dataSpan <= Math.Max(1e-10, targetBins * 1e-11) * magnitudeScale;
        if (degenerateSpan)
        {
            ApplyOverflowSafeDegenerateBounds(min, max, resolvedLsl, resolvedUsl, out histMin, out histMax);
        }
        else
        {
            histMin = min;
            histMax = max;
        }

        double histSpan = histMax - histMin;
        bool useScaledSpan = false;
        double halfBinWidth = 0.0;
        double binWidth;
        if (double.IsFinite(histSpan))
        {
            binWidth = histSpan / targetBins;
            if (binWidth <= Math.Max(1e-12, magnitudeScale * 1e-11) || !double.IsFinite(binWidth))
            {
                degenerateSpan = true;
                ApplyOverflowSafeDegenerateBounds(min, max, resolvedLsl, resolvedUsl, out histMin, out histMax);
                histSpan = histMax - histMin;
                binWidth = double.IsFinite(histSpan) ? histSpan / targetBins : double.MaxValue;
                if (!double.IsFinite(binWidth) || binWidth <= 1e-12)
                {
                    binWidth = 1.0;
                }
            }
        }
        else
        {
            double halfSpan = (histMax * 0.5) - (histMin * 0.5);
            halfBinWidth = halfSpan / targetBins;
            binWidth = halfBinWidth * 2.0;
            if (double.IsFinite(binWidth) && double.IsFinite(halfBinWidth) && halfBinWidth > 0.0)
            {
                useScaledSpan = true;
            }
            else
            {
                // Single-bin fallback when binWidth exceeds double.MaxValue (e.g. targetBins == 1 across full double range)
                targetBins = 1;
                degenerateSpan = true;
                binWidth = double.IsFinite(halfSpan) && halfSpan > 0.0 ? halfSpan : double.MaxValue;
            }
        }

        int[]? rentedCounts = targetBins > 128 ? ArrayPool<int>.Shared.Rent(targetBins) : null;
        int[]? rentedOutCounts = targetBins > 128 ? ArrayPool<int>.Shared.Rent(targetBins) : null;
        Span<int> binCounts = rentedCounts is not null ? rentedCounts.AsSpan(0, targetBins) : stackalloc int[targetBins];
        Span<int> binOutCounts = rentedOutCounts is not null ? rentedOutCounts.AsSpan(0, targetBins) : stackalloc int[targetBins];
        binCounts.Clear();
        binOutCounts.Clear();

        try
        {
            if (degenerateSpan)
            {
                int midBin = targetBins / 2;
                binCounts[midBin] = metrics.TotalCount;
                binOutCounts[midBin] = metrics.OutOfSpecCount;
            }
            else
            {
                double offsetScale = useScaledSpan ? 0.5 : 1.0;
                double scaledHistMin = histMin * offsetScale;
                double invStep = useScaledSpan ? (1.0 / halfBinWidth) : (1.0 / binWidth);
                for (int i = 0; i < values.Length; i++)
                {
                    double x = values[i];
                    if (!double.IsFinite(x))
                    {
                        continue;
                    }

                    int idx = (int)(((x * offsetScale) - scaledHistMin) * invStep);
                    if (idx < 0)
                    {
                        idx = 0;
                    }
                    else if (idx >= targetBins)
                    {
                        idx = targetBins - 1;
                    }

                    binCounts[idx]++;
                    bool inSpec = (!resolvedLsl.HasValue || x >= resolvedLsl.Value) &&
                                  (!resolvedUsl.HasValue || x <= resolvedUsl.Value);
                    if (!inSpec)
                    {
                        binOutCounts[idx]++;
                    }
                }
            }

            string numFormat = DetermineValueFormat(canonical, double.IsFinite(histSpan) ? histSpan : double.MaxValue);
            var bins = new List<HistogramBin>(targetBins);
            int maxBinCount = 0;
            double invTotalPct = 100.0 / metrics.TotalCount;

            for (int b = 0; b < targetBins; b++)
            {
                double startVal;
                double endVal;
                double centerVal;
                if (useScaledSpan)
                {
                    double halfHistMin = histMin * 0.5;
                    double halfStart = halfHistMin + (b * halfBinWidth);
                    double halfEnd = (b == targetBins - 1) ? (histMax * 0.5) : (halfHistMin + ((b + 1) * halfBinWidth));
                    double rawStart = b == 0 ? histMin : 2.0 * halfStart;
                    double rawEnd = b == targetBins - 1 ? histMax : 2.0 * halfEnd;
                    startVal = double.IsFinite(rawStart) ? Math.Clamp(rawStart, histMin, histMax) : histMin;
                    endVal = double.IsFinite(rawEnd) ? Math.Clamp(rawEnd, histMin, histMax) : histMax;
                    double rawCenter = halfStart + halfEnd;
                    centerVal = double.IsFinite(rawCenter) ? rawCenter : 0.0;
                }
                else
                {
                    double rawStart = histMin + (b * binWidth);
                    double rawEnd = (b == targetBins - 1) ? histMax : (histMin + ((b + 1) * binWidth));
                    startVal = double.IsFinite(rawStart) ? Math.Clamp(rawStart, histMin, histMax) : histMin;
                    endVal = double.IsFinite(rawEnd) ? Math.Clamp(rawEnd, histMin, histMax) : histMax;
                    double sumEnds = startVal + endVal;
                    centerVal = double.IsFinite(sumEnds) ? sumEnds * 0.5 : (startVal * 0.5) + (endVal * 0.5);
                }

                int cnt = binCounts[b];
                if (cnt > maxBinCount)
                {
                    maxBinCount = cnt;
                }

                bool binWithinSpec = cnt > 0
                    ? (binOutCounts[b] == 0)
                    : ((!resolvedLsl.HasValue || startVal >= resolvedLsl.Value) &&
                       (!resolvedUsl.HasValue || endVal <= resolvedUsl.Value));

                string rangeLabel = $"{startVal.ToString(numFormat, CultureInfo.InvariantCulture)} ~ {endVal.ToString(numFormat, CultureInfo.InvariantCulture)}";

                bins.Add(new HistogramBin
                {
                    BinIndex = b,
                    StartValue = startVal,
                    EndValue = endVal,
                    CenterValue = centerVal,
                    Count = cnt,
                    Percentage = Math.Round(cnt * invTotalPct, 2),
                    IsWithinSpec = binWithinSpec,
                    RangeLabel = rangeLabel
                });
            }

            // Compute X plot range covering histogram bins, Gaussian +/- 3.2 sigma, and LSL/USL limits
            double rawPlotMin = histMin;
            double rawPlotMax = histMax;
            if (metrics.StdDev > 1e-12 && double.IsFinite(metrics.StdDev))
            {
                double threePointTwoSigma = 3.2 * metrics.StdDev;
                if (double.IsFinite(threePointTwoSigma))
                {
                    double candMin = metrics.Mean - threePointTwoSigma;
                    double candMax = metrics.Mean + threePointTwoSigma;
                    rawPlotMin = Math.Min(rawPlotMin, double.IsFinite(candMin) ? candMin : -double.MaxValue);
                    rawPlotMax = Math.Max(rawPlotMax, double.IsFinite(candMax) ? candMax : double.MaxValue);
                }
                else
                {
                    rawPlotMin = -double.MaxValue;
                    rawPlotMax = double.MaxValue;
                }
            }

            if (resolvedLsl.HasValue && double.IsFinite(resolvedLsl.Value))
            {
                rawPlotMin = Math.Min(rawPlotMin, resolvedLsl.Value);
                rawPlotMax = Math.Max(rawPlotMax, resolvedLsl.Value);
            }

            if (resolvedUsl.HasValue && double.IsFinite(resolvedUsl.Value))
            {
                rawPlotMin = Math.Min(rawPlotMin, resolvedUsl.Value);
                rawPlotMax = Math.Max(rawPlotMax, resolvedUsl.Value);
            }

            double rawDiff = rawPlotMax - rawPlotMin;
            double plotMinX;
            double plotMaxX;
            if (double.IsFinite(rawDiff))
            {
                double rawSpan = Math.Max(1e-6, rawDiff);
                double pad = rawSpan * 0.04;
                double candMinX = rawPlotMin - pad;
                double candMaxX = rawPlotMax + pad;
                plotMinX = double.IsFinite(candMinX) ? candMinX : -double.MaxValue;
                plotMaxX = double.IsFinite(candMaxX) ? candMaxX : double.MaxValue;
            }
            else
            {
                double halfRawSpan = (rawPlotMax * 0.5) - (rawPlotMin * 0.5);
                double pad = double.IsFinite(halfRawSpan) ? halfRawSpan * 0.08 : 0.0;
                double candMinX = rawPlotMin - pad;
                double candMaxX = rawPlotMax + pad;
                plotMinX = double.IsFinite(candMinX) ? candMinX : -double.MaxValue;
                plotMaxX = double.IsFinite(candMaxX) ? candMaxX : double.MaxValue;
            }

            if (!double.IsFinite(plotMinX) || !double.IsFinite(plotMaxX) || plotMaxX <= plotMinX)
            {
                plotMinX = -1.0;
                plotMaxX = 1.0;
            }

            // Compute expected Gaussian bin counts via CDF integration (always bounded within [0, N]) and adaptive bell sampling.
            var gaussianPoints = new List<GaussianCurvePoint>();
            double maxGaussScaled = 0.0;

            if (!degenerateSpan && metrics.StdDev > 1e-12 && double.IsFinite(metrics.StdDev))
            {
                double curveHalfBin = useScaledSpan
                    ? halfBinWidth
                    : (double.IsFinite(binWidth) ? binWidth * 0.5 : 0.0);

                if (curveHalfBin > 0.0 && double.IsFinite(curveHalfBin))
                {
                    var sampleXs = BuildAdaptiveGaussianSampleXs(plotMinX, plotMaxX, metrics.Mean, metrics.StdDev);
                    for (int s = 0; s < sampleXs.Count; s++)
                    {
                        double x = sampleXs[s];
                        if (!double.IsFinite(x))
                        {
                            continue;
                        }

                        double pdf = EvaluateGaussianPdf(x, metrics.Mean, metrics.StdDev);
                        double scaled = EvaluateExpectedGaussianBinCount(
                            x,
                            curveHalfBin,
                            metrics.Mean,
                            metrics.StdDev,
                            metrics.TotalCount);
                        if (double.IsFinite(pdf) && double.IsFinite(scaled))
                        {
                            if (scaled > maxGaussScaled)
                            {
                                maxGaussScaled = scaled;
                            }

                            gaussianPoints.Add(new GaussianCurvePoint(x, pdf, scaled));
                        }
                    }
                }
            }

            if (!double.IsFinite(maxGaussScaled))
            {
                maxGaussScaled = 0.0;
            }

            return new SpcHistogramData
            {
                ParameterName = canonical,
                SpecDisplay = specDisplay,
                Metrics = metrics,
                Bins = bins,
                GaussianPoints = gaussianPoints,
                MaxBinCount = maxBinCount,
                MaxGaussianScaledCount = maxGaussScaled,
                BinWidth = binWidth,
                PlotMinX = plotMinX,
                PlotMaxX = plotMaxX
            };
        }
        finally
        {
            if (rentedCounts is not null) ArrayPool<int>.Shared.Return(rentedCounts);
            if (rentedOutCounts is not null) ArrayPool<int>.Shared.Return(rentedOutCounts);
        }
    }

    private static void ApplyOverflowSafeDegenerateBounds(
        double min,
        double max,
        double? lsl,
        double? usl,
        out double histMin,
        out double histMax)
    {
        double specSpan = (lsl.HasValue && usl.HasValue &&
                           double.IsFinite(lsl.Value) && double.IsFinite(usl.Value) &&
                           usl.Value > lsl.Value)
            ? (usl.Value - lsl.Value)
            : double.NaN;
        double halfPad = double.IsFinite(specSpan)
            ? Math.Max(specSpan * 0.15, 1e-4)
            : Math.Max(Math.Abs(min) * 0.05, 1e-4);
        if (!double.IsFinite(halfPad))
        {
            halfPad = 0.5;
        }

        double candMin = min - halfPad;
        double candMax = max + halfPad;
        if (double.IsFinite(candMin) &&
            double.IsFinite(candMax) &&
            (candMax - candMin) <= Math.Max(1e-12, Math.Abs(min) * 1e-12))
        {
            double magPad = Math.Abs(min) * 0.05;
            if (double.IsFinite(magPad) && magPad > halfPad)
            {
                candMin = min - magPad;
                candMax = max + magPad;
            }
        }

        histMin = double.IsFinite(candMin) ? candMin : -double.MaxValue;
        histMax = double.IsFinite(candMax) ? candMax : double.MaxValue;
        if (histMax <= histMin)
        {
            histMin = -1.0;
            histMax = 1.0;
        }
    }

    private static string DetermineValueFormat(string canonicalParam, double span)
    {
        if (IsChromaticityParameter(canonicalParam))
        {
            return "F4";
        }

        if (span < 0.1) return "F4";
        if (span < 2.0) return "F3";
        if (span < 50.0) return "F2";
        if (span < 500.0) return "F1";
        return "F0";
    }

    private static List<double> BuildAdaptiveGaussianSampleXs(
        double plotMinX,
        double plotMaxX,
        double mean,
        double stdDev)
    {
        var xs = new List<double>(84);
        double fourHalfSigma = 4.5 * stdDev;
        double focusMin = plotMinX;
        double focusMax = plotMaxX;

        if (double.IsFinite(fourHalfSigma))
        {
            double candMin = mean - fourHalfSigma;
            double candMax = mean + fourHalfSigma;
            if (double.IsFinite(candMin))
            {
                focusMin = Math.Max(plotMinX, candMin);
            }
            if (double.IsFinite(candMax))
            {
                focusMax = Math.Min(plotMaxX, candMax);
            }
        }

        if (!(focusMax > focusMin))
        {
            focusMin = plotMinX;
            focusMax = plotMaxX;
        }

        bool insertedMean = !(mean >= plotMinX && mean <= plotMaxX);

        if (focusMin > plotMinX)
        {
            AppendRangeSampleXs(xs, plotMinX, focusMin, steps: 4, includeEnd: false, mean, ref insertedMean);
        }

        AppendRangeSampleXs(xs, focusMin, focusMax, steps: 72, includeEnd: true, mean, ref insertedMean);

        if (focusMax < plotMaxX)
        {
            AppendRangeSampleXs(xs, focusMax, plotMaxX, steps: 4, includeEnd: true, mean, ref insertedMean);
        }

        return xs;
    }

    private static void AppendRangeSampleXs(
        List<double> xs,
        double rangeMin,
        double rangeMax,
        int steps,
        bool includeEnd,
        double mean,
        ref bool insertedMean)
    {
        double span = rangeMax - rangeMin;
        bool useHalfStepping = !double.IsFinite(span);
        double step = useHalfStepping
            ? (((rangeMax * 0.5) - (rangeMin * 0.5)) / steps)
            : (span / steps);
        if (!double.IsFinite(step) || step <= 0.0)
        {
            return;
        }

        int lastIdx = includeEnd ? steps : steps - 1;
        double halfMin = rangeMin * 0.5;
        double halfMean = mean * 0.5;

        for (int i = 0; i <= lastIdx; i++)
        {
            double x = useHalfStepping
                ? Math.Clamp(2.0 * (halfMin + (i * step)), rangeMin, rangeMax)
                : (i == steps ? rangeMax : rangeMin + (i * step));

            if (!double.IsFinite(x))
            {
                continue;
            }

            if (!insertedMean && x > mean)
            {
                if (xs.Count == 0 || mean > xs[^1])
                {
                    xs.Add(mean);
                }
                insertedMean = true;
            }

            bool nearMean = useHalfStepping
                ? Math.Abs((x * 0.5) - halfMean) <= step * 0.01
                : Math.Abs(x - mean) <= step * 0.01;
            if (nearMean)
            {
                insertedMean = true;
            }

            if (xs.Count == 0 || x > xs[^1])
            {
                xs.Add(x);
            }
        }
    }

    private static double EvaluateExpectedGaussianBinCount(
        double centerX,
        double halfBinWidth,
        double mean,
        double stdDev,
        int totalCount)
    {
        double halfSigma = stdDev * 0.5;
        double halfWidthScaled = halfBinWidth * 0.5;
        double halfMean = mean * 0.5;
        double halfX = centerX * 0.5;

        double lowDiff = (centerX - halfBinWidth) - mean;
        double zLow = double.IsFinite(lowDiff)
            ? lowDiff / stdDev
            : ((halfX - halfWidthScaled) - halfMean) / halfSigma;

        double highDiff = (centerX + halfBinWidth) - mean;
        double zHigh = double.IsFinite(highDiff)
            ? highDiff / stdDev
            : ((halfX + halfWidthScaled) - halfMean) / halfSigma;

        double prob = EvaluateNormalIntervalProbability(zLow, zHigh);
        double scaled = totalCount * prob;
        return double.IsFinite(scaled) ? Math.Clamp(scaled, 0.0, totalCount) : 0.0;
    }

    private static double EvaluateNormalIntervalProbability(double zLow, double zHigh)
    {
        if (!(zHigh > zLow))
        {
            return 0.0;
        }

        double prob = zLow >= 0.0
            ? EvaluateStandardNormalUpperTail(zLow) - EvaluateStandardNormalUpperTail(zHigh)
            : zHigh <= 0.0
                ? EvaluateStandardNormalUpperTail(-zHigh) - EvaluateStandardNormalUpperTail(-zLow)
                : 1.0 - EvaluateStandardNormalUpperTail(-zLow) - EvaluateStandardNormalUpperTail(zHigh);

        return Math.Clamp(prob, 0.0, 1.0);
    }

    private static double EvaluateStandardNormalUpperTail(double nonNegativeZ)
    {
        if (nonNegativeZ <= 0.0)
        {
            return 0.5;
        }

        if (!double.IsFinite(nonNegativeZ) || nonNegativeZ > 38.0)
        {
            return 0.0;
        }

        // Abramowitz & Stegun 7.1.26 approximation for erfc(z / sqrt(2)).
        const double p = 0.3275911;
        const double a1 = 0.254829592;
        const double a2 = -0.284496736;
        const double a3 = 1.421413741;
        const double a4 = -1.453152027;
        const double a5 = 1.061405429;

        double y = nonNegativeZ * 0.70710678118654752440;
        double t = 1.0 / (1.0 + (p * y));
        double poly = t * (a1 + (t * (a2 + (t * (a3 + (t * (a4 + (t * a5))))))));
        double q = 0.5 * poly * Math.Exp(-(y * y));
        return Math.Clamp(q, 0.0, 0.5);
    }
}
