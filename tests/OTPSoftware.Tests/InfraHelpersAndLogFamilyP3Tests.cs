using System.IO;
using System.Text;
using OTPSoftware.Core.Helpers;
using Xunit;

namespace OTPSoftware.Tests;

public sealed class InfraHelpersAndLogFamilyP3Tests : IDisposable
{
    private readonly List<string> _tempDirs = [];

    public void Dispose()
    {
        foreach (string dir in _tempDirs)
        {
            try
            {
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, recursive: true);
                }
            }
            catch
            {
            }
        }
    }

    private string CreateTempDir(string? leafName = null)
    {
        string baseDir = Path.Combine(Path.GetTempPath(), "OTP_P3_T1_" + Guid.NewGuid().ToString("N"));
        string dir = string.IsNullOrEmpty(leafName) ? baseDir : Path.Combine(baseDir, leafName);
        Directory.CreateDirectory(dir);
        _tempDirs.Add(baseDir);
        return dir;
    }

    [Fact]
    public void SecurityPathValidator_IsTrustedFactoryPath_RejectsCrossShareJump_AndLeadingControlChars()
    {
        Assert.False(SecurityPathValidator.IsTrustedFactoryPath(
            @"\\cam1.factory.local\c$\Windows",
            [@"\\cam1.factory.local\e\LOG"]));

        Assert.True(SecurityPathValidator.IsTrustedFactoryPath(
            @"\\cam1.factory.local\e\LOG\2026\panel",
            [@"\\cam1.factory.local\e\LOG\OTP_1.log"]));

        Assert.Equal(string.Empty, SecurityPathValidator.ExtractUncServerName("\r\n\\\\192.168.3.206\\c\\GoArms"));
        Assert.Equal(string.Empty, SecurityPathValidator.ExtractUncServerName(@"\\..\share"));
        Assert.Equal(string.Empty, SecurityPathValidator.ExtractUncServerName(@"\\server   "));
        Assert.Equal(string.Empty, SecurityPathValidator.ExtractUncServerName(@"\\[::1]:445\share"));
        Assert.Equal(string.Empty, SecurityPathValidator.ExtractUncServerName(@"\\user@evil.local\share"));

        Assert.Equal("e", SecurityPathValidator.ExtractUncShareName(@"\\cam1.factory.local\e\LOG"));
        Assert.Equal("c$", SecurityPathValidator.ExtractUncShareName(@"\\cam1.factory.local\c$\Windows"));
        Assert.Equal(string.Empty, SecurityPathValidator.ExtractUncShareName(@"\\cam1.factory.local"));

        Assert.False(SecurityPathValidator.IsTrustedFactoryPath("\t\\\\192.168.3.206\\c\\GoArms\\OTP_1.log"));
        Assert.False(SecurityPathValidator.IsPathWithinOrEqualRoot("\tC:\\Logs", @"C:\Logs\OTP_1.log"));
    }

    [Fact]
    public void SecurityPathValidator_RejectsWindowsReservedDeviceNames_InTokensAndPaths()
    {
        Assert.False(SecurityPathValidator.IsSafeIdentifierToken("CON"));
        Assert.False(SecurityPathValidator.IsSafeIdentifierToken("nul.txt"));
        Assert.False(SecurityPathValidator.IsSafeIdentifierToken("COM1"));
        Assert.False(SecurityPathValidator.IsSafeIdentifierToken("LPT9.log"));
        Assert.False(SecurityPathValidator.IsSafeIdentifierToken("PANEL."));
        Assert.False(SecurityPathValidator.IsSafeIdentifierToken("PANEL "));

        Assert.True(SecurityPathValidator.IsSafeIdentifierToken("CON123"));
        Assert.True(SecurityPathValidator.IsSafeIdentifierToken("PANEL_01"));

        Assert.True(SecurityPathValidator.IsReservedWindowsDeviceName("CON"));
        Assert.True(SecurityPathValidator.IsReservedWindowsDeviceName("nul.txt"));
        Assert.True(SecurityPathValidator.IsReservedWindowsDeviceName("LPT9.log"));
        Assert.True(SecurityPathValidator.IsReservedWindowsDeviceName("COM1 . "));
        Assert.True(SecurityPathValidator.IsReservedWindowsDeviceName("CON:stream"));
        Assert.True(SecurityPathValidator.IsReservedWindowsDeviceName("nul:ads"));
        Assert.False(SecurityPathValidator.IsReservedWindowsDeviceName("CON123"));
        Assert.False(SecurityPathValidator.IsReservedWindowsDeviceName("PANEL."));
        Assert.False(SecurityPathValidator.IsReservedWindowsDeviceName("COM0"));

        Assert.False(SecurityPathValidator.IsTrustedFactoryPath(@"C:\Logs\CON.log"));
        Assert.False(SecurityPathValidator.IsTrustedFactoryPath(@"C:\Logs\CON:stream"));
        Assert.False(SecurityPathValidator.IsTrustedFactoryPath(@"C:\Logs\NUL\OTP_1.log"));
        Assert.False(SecurityPathValidator.IsTrustedFactoryPath(@"\\192.168.3.201\e\LOG\COM1.log"));
    }

    [Fact]
    public void FileIoRetryHelper_AttemptZeroHasJitter_AndWaitHandleGuardsDisposedCts_AndMoveFileRetries()
    {
        var delays = new List<int>(64);
        for (int i = 0; i < 64; i++)
        {
            int delay = FileIoRetryHelper.ComputeBackoffDelayMs(0, 25);
            Assert.InRange(delay, 25, 50);
            delays.Add(delay);
        }
        Assert.True(delays.Distinct().Count() >= 2, "Attempt 0 backoff delay should exhibit jitter instead of a fixed value.");

        using var cts = new CancellationTokenSource();
        CancellationToken token = cts.Token;
        int attempt = 0;
        string retryResult = FileIoRetryHelper.ExecuteWithSharingRetry(
            () =>
            {
                attempt++;
                if (attempt == 1)
                {
                    cts.Dispose();
                    throw new IOException("Simulated sharing violation", unchecked((int)0x80070020));
                }

                return "recovered";
            },
            maxAttempts: 3,
            cancellationToken: token);

        Assert.Equal("recovered", retryResult);
        Assert.Equal(2, attempt);

        string dir = CreateTempDir();
        string sourcePath = Path.Combine(dir, "source.tmp");
        string destPath = Path.Combine(dir, "dest.json");
        File.WriteAllText(sourcePath, "updated-payload", Encoding.UTF8);
        File.WriteAllText(destPath, "stale-payload", Encoding.UTF8);

        FileIoRetryHelper.MoveFileWithRetry(sourcePath, destPath, overwrite: true);

        Assert.False(File.Exists(sourcePath));
        Assert.Equal("updated-payload", File.ReadAllText(destPath, Encoding.UTF8));

        // Verify overwrite: false preserves existing destination and throws IOException without waiting on sharing error.
        string secondSource = Path.Combine(dir, "second.tmp");
        File.WriteAllText(secondSource, "second-payload", Encoding.UTF8);
        Assert.Throws<IOException>(() => FileIoRetryHelper.MoveFileWithRetry(secondSource, destPath, overwrite: false));
        Assert.Equal("updated-payload", File.ReadAllText(destPath, Encoding.UTF8));
    }

    [Fact]
    public void LogFileFamilyHelper_OneArchiveWithoutTimestamp_StillOrdersTimestampedArchives_AndProbesBeyond4KB()
    {
        string dir = CreateTempDir();
        string activePath = Path.Combine(dir, "MES_1.log");
        string archiveA = Path.Combine(dir, "MES_1.1.log");
        string archiveB = Path.Combine(dir, "MES_1.2.log");
        string archiveC = Path.Combine(dir, "MES_1.3.log");
        string archiveD = Path.Combine(dir, "MES_1.4.log");

        // Archive A: 10 KB of XML prologue before first timestamp with 7 fractional digits.
        string xmlPrologue = "<mesHeader>" + new string('X', 10 * 1024) + "</mesHeader>\r\n";
        File.WriteAllText(archiveA, xmlPrologue + "[2026-12-01 08:00:00.1234567] PANEL_A PASS\r\n", Encoding.UTF8);

        // Archive B: later first timestamp with 1 fractional digit.
        File.WriteAllText(archiveB, "[2026-12-01 09:00:00.1] PANEL_B PASS\r\n", Encoding.UTF8);

        // Archive C: non-empty garbage with no timestamp.
        File.WriteAllText(archiveC, "NON_TIMESTAMPED_GARBAGE_LINE_1\r\nNON_TIMESTAMPED_GARBAGE_LINE_2\r\n", Encoding.UTF8);

        // Archive D: 0-byte empty file.
        File.WriteAllBytes(archiveD, []);

        // Active log file.
        File.WriteAllText(activePath, "[2026-12-01 10:00:00.000] PANEL_ACTIVE PASS\r\n", Encoding.UTF8);

        // Deliberately invert LastWriteTimeUtc so mtime ordering would fail if timestamps were poisoned.
        File.SetLastWriteTimeUtc(archiveA, new DateTime(2026, 12, 1, 20, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(archiveB, new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(archiveC, new DateTime(2026, 12, 1, 15, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(archiveD, new DateTime(2026, 12, 1, 16, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(activePath, new DateTime(2026, 12, 1, 5, 0, 0, DateTimeKind.Utc));

        LogFileFamily? family = LogFileFamilyHelper.ResolveLogFileFamily(
            activePath,
            maxRotatedFiles: null,
            includeFirstTimestamps: true);

        Assert.NotNull(family);
        Assert.Equal(5, family!.OldestToNewest.Count);

        LogFileFamilyEntry entryA = Assert.Single(family.OldestToNewest, e => string.Equals(e.Path, archiveA, StringComparison.OrdinalIgnoreCase));
        LogFileFamilyEntry entryB = Assert.Single(family.OldestToNewest, e => string.Equals(e.Path, archiveB, StringComparison.OrdinalIgnoreCase));
        LogFileFamilyEntry entryC = Assert.Single(family.OldestToNewest, e => string.Equals(e.Path, archiveC, StringComparison.OrdinalIgnoreCase));
        LogFileFamilyEntry entryD = Assert.Single(family.OldestToNewest, e => string.Equals(e.Path, archiveD, StringComparison.OrdinalIgnoreCase));

        Assert.Equal(new DateTime(2026, 12, 1, 8, 0, 0).AddTicks(1234567), entryA.FirstLogTimestamp);
        Assert.Equal(new DateTime(2026, 12, 1, 9, 0, 0).AddTicks(1_000_000), entryB.FirstLogTimestamp);
        Assert.Null(entryC.FirstLogTimestamp);
        Assert.Null(entryD.FirstLogTimestamp);

        int idxA = family.OldestToNewest.ToList().IndexOf(entryA);
        int idxB = family.OldestToNewest.ToList().IndexOf(entryB);
        Assert.True(idxA < idxB, $"Expected archive A (idx={idxA}) to precede archive B (idx={idxB}) in OldestToNewest.");
        Assert.Equal(0, family.OldestToNewest[^1].RotationIndex);
        Assert.Equal(0, family.NewestToOldest[0].RotationIndex);

        // Beyond 64 KB probe cap returns null.
        string over64KbPath = Path.Combine(dir, "over64kb.log");
        File.WriteAllText(over64KbPath, new string('Z', 70 * 1024) + "\r\n[2026-12-01 11:00:00.000] LATE\r\n", Encoding.UTF8);
        Assert.Null(LogFileFamilyHelper.TryReadFirstLogTimestamp(over64KbPath));
    }

    [Fact]
    public void LogFileFamilyHelper_RelativeBareFileName_DiscoversRotatedSiblings_AndSurvivesMalformedPath()
    {
        string dir = CreateTempDir();
        string activePath = Path.Combine(dir, "OTP_1.log");
        string rot1Path = Path.Combine(dir, "OTP_1.1.log");
        string rot2Path = Path.Combine(dir, "OTP_1.2.log");

        File.WriteAllText(rot2Path, "[2026-12-01 08:00:00.000] R2\r\n", Encoding.UTF8);
        File.WriteAllText(rot1Path, "[2026-12-01 09:00:00.000] R1\r\n", Encoding.UTF8);
        File.WriteAllText(activePath, "[2026-12-01 10:00:00.000] ACT\r\n", Encoding.UTF8);

        string subDir = Path.Combine(dir, "sub");
        Directory.CreateDirectory(subDir);
        File.WriteAllText(Path.Combine(subDir, "OTP_2.1.log"), "[2026-12-01 08:00:00.000] SR1\r\n", Encoding.UTF8);
        File.WriteAllText(Path.Combine(subDir, "OTP_2.log"), "[2026-12-01 09:00:00.000] SACT\r\n", Encoding.UTF8);

        LogFileFamily? bareFamily = LogFileFamilyHelper.ResolveLogFileFamilyCore(
            "OTP_1.log",
            currentDirectory: dir,
            maxRotatedFiles: null,
            includeFirstTimestamps: true);

        Assert.NotNull(bareFamily);
        Assert.Equal(3, bareFamily!.OldestToNewest.Count);
        Assert.Equal(0, bareFamily.OldestToNewest[^1].RotationIndex);
        Assert.Contains(bareFamily.OldestToNewest, e => string.Equals(e.Path, rot1Path, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(bareFamily.OldestToNewest, e => string.Equals(e.Path, rot2Path, StringComparison.OrdinalIgnoreCase));

        LogFileFamily? subFamily = LogFileFamilyHelper.ResolveLogFileFamilyCore(
            Path.Combine("sub", "OTP_2.log"),
            currentDirectory: dir,
            maxRotatedFiles: null,
            includeFirstTimestamps: false);

        Assert.NotNull(subFamily);
        Assert.Equal(2, subFamily!.OldestToNewest.Count);

        string?[] malformedPaths =
        [
            null,
            string.Empty,
            "   ",
            "bad\0dir\\OTP_1.log",
            "bad\"name.log",
            "bad|name\\OTP_1.log",
            ":::\\OTP_1.log",
            new string('a', 40_000) + ".log"
        ];

        foreach (string? malformed in malformedPaths)
        {
            LogFileFamily? result = LogFileFamilyHelper.ResolveLogFileFamilyCore(malformed, currentDirectory: dir);
            Assert.True(result is null || result.OldestToNewest.Count == 0);
        }
    }
}
