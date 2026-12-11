using OTPSoftware.Core.Models;
using OTPSoftware.Core.Services;
using Xunit;

namespace OTPSoftware.Tests;

public sealed class MesEvaluationAndOpticalParseP1Tests
{
    [Theory]
    [InlineData("320.5nit", 320.5)]
    [InlineData("250.5 cd/m2", 250.5)]
    [InlineData("310cd/m^2", 310.0)]
    [InlineData("310cd/m²", 310.0)]
    [InlineData("310cd/㎡", 310.0)]
    [InlineData("4000K", 4000.0)]
    [InlineData("800:1", 800.0)]
    [InlineData("35.0dB", 35.0)]
    [InlineData("45%", 45.0)]
    [InlineData("[12.5]", 12.5)]
    [InlineData("1.5e2K", 150.0)]
    [InlineData("45°", 45.0)]
    [InlineData("45deg", 45.0)]
    [InlineData("1.25eV", 1.25)]
    [InlineData("500lux", 500.0)]
    [InlineData("120Hz", 120.0)]
    public void TryParseOpticalNumericValue_AcceptsValidUnits(string raw, double expected)
    {
        bool parsed = StatisticsService.TryParseOpticalNumericValue(raw.AsSpan(), requirePositive: false, out double actual);

        Assert.True(parsed, $"Expected '{raw}' to parse as optical numeric value.");
        Assert.Equal(expected, actual, precision: 9);
    }

    [Theory]
    [InlineData("2026-11-30")]
    [InlineData("12:34:56")]
    [InlineData("300~500")]
    [InlineData("100-200")]
    [InlineData("0x1A")]
    [InlineData("0NG")]
    [InlineData("1FAIL")]
    [InlineData("320nit%")]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("-Infinity")]
    [InlineData("NaN%")]
    public void TryParseOpticalNumericValue_RejectsDatesRangesHexAndStatus(string raw)
    {
        bool parsed = StatisticsService.TryParseOpticalNumericValue(raw.AsSpan(), requirePositive: false, out double actual);

        Assert.False(parsed, $"Expected '{raw}' to be rejected, but parsed {actual}.");
        Assert.Equal(0.0, actual);
    }

    [Fact]
    public void TryParseOpticalNumericValue_AcceptsValidUnits_AndRejectsDatesRangesHexAndStatus()
    {
        (string Input, double Expected)[] validCases =
        [
            ("320.5nit", 320.5),
            ("250.5 cd/m2", 250.5),
            ("310cd/m^2", 310.0),
            ("310cd/m²", 310.0),
            ("4000K", 4000.0),
            ("800:1", 800.0),
            ("35.0dB", 35.0),
            ("45%", 45.0),
            ("[12.5]", 12.5),
            ("1.5e2K", 150.0)
        ];

        foreach ((string input, double expected) in validCases)
        {
            Assert.True(
                StatisticsService.TryParseOpticalNumericValue(input.AsSpan(), requirePositive: false, out double value),
                $"Expected '{input}' to parse.");
            Assert.Equal(expected, value, precision: 9);
        }

        string[] invalidCases =
        [
            "2026-11-30",
            "12:34:56",
            "300~500",
            "100-200",
            "0x1A",
            "0NG",
            "1FAIL",
            "320nit%",
            "NaN",
            "Infinity"
        ];

        foreach (string input in invalidCases)
        {
            Assert.False(
                StatisticsService.TryParseOpticalNumericValue(input.AsSpan(), requirePositive: false, out _),
                $"Expected '{input}' to be rejected.");
        }
    }

    [Fact]
    public void EvaluateParameter_WithOpticalUnits_EvaluatesNumericSpecInsteadOfFakeOk()
    {
        var sut = new MesDetailService();

        MesParameterEvaluation lowWhiteLv = sut.EvaluateParameter("White_Lv", "250nit", groupIsNg: false);
        Assert.Equal("NG", lowWhiteLv.StatusText);
        Assert.Equal(MesEvaluationStatus.Ng, lowWhiteLv.EvaluationStatus);

        MesParameterEvaluation lowCct = sut.EvaluateParameter("CCT", "4000K", groupIsNg: false);
        Assert.Equal("NG", lowCct.StatusText);
        Assert.Equal(MesEvaluationStatus.Ng, lowCct.EvaluationStatus);

        MesParameterEvaluation lowContrast = sut.EvaluateParameter("Contrast", "800:1", groupIsNg: false);
        Assert.Equal("NG", lowContrast.StatusText);
        Assert.Equal(MesEvaluationStatus.Ng, lowContrast.EvaluationStatus);

        MesParameterEvaluation highWhiteLvInNgGroup = sut.EvaluateParameter("White_Lv", "450nit", groupIsNg: true);
        Assert.Equal("OK", highWhiteLvInNgGroup.StatusText);
        Assert.Equal(MesEvaluationStatus.Ok, highWhiteLvInNgGroup.EvaluationStatus);

        MesParameterEvaluation zeroContrast = sut.EvaluateParameter("Contrast", "0:1", groupIsNg: false);
        Assert.Equal("N/A", zeroContrast.StatusText);
        Assert.Equal(MesEvaluationStatus.Neutral, zeroContrast.EvaluationStatus);
    }

    [Fact]
    public void EvaluateParameter_PreservesNonFiniteNg_AndNtscPercentSemantics()
    {
        var sut = new MesDetailService();

        foreach ((string param, string val) in new[]
        {
            ("White_Lv", "NaN"),
            ("White_Lv", "Infinity"),
            ("White_Lv", "-Infinity"),
            ("NTSC", "NaN%"),
            ("NTSC", "Infinity%"),
            ("Contrast", "NaN")
        })
        {
            MesParameterEvaluation eval = sut.EvaluateParameter(param, val, groupIsNg: false);
            Assert.Equal("NG", eval.StatusText);
            Assert.Equal(MesEvaluationStatus.Ng, eval.EvaluationStatus);
        }

        MesParameterEvaluation ntscLowPct = sut.EvaluateParameter("NTSC", "0.45%", groupIsNg: false);
        Assert.Equal("NG", ntscLowPct.StatusText);
        Assert.Equal(MesEvaluationStatus.Ng, ntscLowPct.EvaluationStatus);

        MesParameterEvaluation ntscValidRatio = sut.EvaluateParameter("NTSC", "0.45", groupIsNg: false);
        Assert.Equal("OK", ntscValidRatio.StatusText);
        Assert.Equal(MesEvaluationStatus.Ok, ntscValidRatio.EvaluationStatus);

        MesParameterEvaluation ntscValidPct = sut.EvaluateParameter("NTSC", "45%", groupIsNg: false);
        Assert.Equal("OK", ntscValidPct.StatusText);
        Assert.Equal(MesEvaluationStatus.Ok, ntscValidPct.EvaluationStatus);

        MesParameterEvaluation ntscZero = sut.EvaluateParameter("NTSC", "0", groupIsNg: false);
        Assert.Equal("N/A", ntscZero.StatusText);
        Assert.Equal(MesEvaluationStatus.Neutral, ntscZero.EvaluationStatus);

        MesParameterEvaluation ntscZeroPct = sut.EvaluateParameter("NTSC", "0%", groupIsNg: false);
        Assert.Equal("N/A", ntscZeroPct.StatusText);
        Assert.Equal(MesEvaluationStatus.Neutral, ntscZeroPct.EvaluationStatus);
    }

    [Fact]
    public void EvaluateParameter_FlagsFailErrorFalseTokensAsNg()
    {
        var sut = new MesDetailService();

        string[] ngTokens = ["FAIL", "ERROR", "FALSE", "fail", "Error", "false", "NG"];
        string[] paramNames = ["Result", "OTPResult", "White_Lv", "Contrast", "NTSC", "Red_LV"];

        foreach (string paramName in paramNames)
        {
            foreach (string token in ngTokens)
            {
                MesParameterEvaluation eval = sut.EvaluateParameter(paramName, token, groupIsNg: false);
                Assert.True(
                    eval.StatusText == "NG" && eval.EvaluationStatus == MesEvaluationStatus.Ng,
                    $"Expected ({paramName}, {token}) to evaluate to NG, got {eval.StatusText} ({eval.EvaluationStatus}).");
            }
        }
    }

    [Fact]
    public void ConvertFromOtpDefectDetail_StripsPerGroupBracketsAndDelimiters()
    {
        var sut = new MesDetailService();

        IReadOnlyList<MesParameterRow> rows = sut.ConvertFromOtpDefectDetail(
            "[OTP-XYLV-NG]|[OTP-FLICKER-OK]",
            "[White_Lv=250nit,White_x=0.310]|[Flk=5.2]");

        Assert.Equal(3, rows.Count);

        Assert.Equal("OTP-XYLV", rows[0].DefectCodeGroup);
        Assert.Equal("White_Lv", rows[0].ParamName);
        Assert.Equal("250nit", rows[0].ParamValue);
        Assert.Equal("NG", rows[0].StatusText);
        Assert.Equal(MesEvaluationStatus.Ng, rows[0].EvaluationStatus);

        Assert.Equal("OTP-XYLV", rows[1].DefectCodeGroup);
        Assert.Equal("White_x", rows[1].ParamName);
        Assert.Equal("0.310", rows[1].ParamValue);
        Assert.Equal("OK", rows[1].StatusText);
        Assert.Equal(MesEvaluationStatus.Ok, rows[1].EvaluationStatus);

        Assert.Equal("OTP-FLICKER", rows[2].DefectCodeGroup);
        Assert.Equal("Flk", rows[2].ParamName);
        Assert.Equal("5.2", rows[2].ParamValue);
        Assert.Equal("OK", rows[2].StatusText);
        Assert.Equal(MesEvaluationStatus.Ok, rows[2].EvaluationStatus);
    }

    [Fact]
    public void EvaluateParameter_RangeRulesWithEmptyOrPlaceholderValues_ReturnNeutralNaUnlessExplicitOkOrGroupNg()
    {
        var sut = new MesDetailService();

        foreach (string param in new[] { "White_Lv", "White_x", "CCT", "Flk" })
        {
            foreach (string rawVal in new[] { "", " ", "-", "N/A", "n/a", "invalid_num" })
            {
                MesParameterEvaluation neutral = sut.EvaluateParameter(param, rawVal, groupIsNg: false);
                Assert.Equal("N/A", neutral.StatusText);
                Assert.Equal(MesEvaluationStatus.Neutral, neutral.EvaluationStatus);

                MesParameterEvaluation ngFromGroup = sut.EvaluateParameter(param, rawVal, groupIsNg: true);
                Assert.Equal("NG", ngFromGroup.StatusText);
                Assert.Equal(MesEvaluationStatus.Ng, ngFromGroup.EvaluationStatus);
            }

            MesParameterEvaluation explicitOk = sut.EvaluateParameter(param, "OK", groupIsNg: false);
            Assert.Equal("OK", explicitOk.StatusText);
            Assert.Equal(MesEvaluationStatus.Ok, explicitOk.EvaluationStatus);
        }
    }
}
