using System.IO;
using System.Text;
using OTPSoftware.Core.Helpers;
using OTPSoftware.Core.Models;
using OTPSoftware.Core.Services;
using Xunit;

namespace OTPSoftware.Tests;

public sealed class LogTailPinningAndNetErrorP2Tests : IDisposable
{
    private readonly List<string> _tempDirs = [];

    public void Dispose()
    {
        LogTailReaderService.OnPinnedEntryOpenedForTest = null;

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

    private string CreateTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "OTP_P2_T1_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    private static string BuildOtpBlock(string panelName, int sequence)
    {
        int hour = 10 + (sequence / 3600);
        int minute = (sequence / 60) % 60;
        int second = sequence % 60;
        return
            $"[{2026:D4}-11-29 {hour:D2}:{minute:D2}:{second:D2}.000] [GovionLogger.cpp:100] START***\r\n" +
            $"[{2026:D4}-11-29 {hour:D2}:{minute:D2}:{second:D2}.100] [GovionLogger.cpp:101] PANELNAME:{panelName}\r\n" +
            $"[{2026:D4}-11-29 {hour:D2}:{minute:D2}:{second:D2}.200] [GovionLogger.cpp:102] END***\r\n";
    }

    private static string BuildOtpBlocks(string prefix, int startSeq, int count)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < count; i++)
        {
            int seq = startSeq + i;
            sb.Append(BuildOtpBlock($"{prefix}_{seq:D3}", seq));
        }
        return sb.ToString();
    }

    private static void ExecuteWithSharingRetry(Action action) =>
        FileIoRetryHelper.ExecuteWithSharingRetry<object?>(
            () =>
            {
                action();
                return null;
            },
            maxAttempts: 8);

    private static void MoveWithRetry(string sourceFileName, string destFileName) =>
        ExecuteWithSharingRetry(() => File.Move(sourceFileName, destFileName));

    private static void WriteAllTextWithRetry(string path, string contents, Encoding encoding) =>
        ExecuteWithSharingRetry(() => File.WriteAllText(path, contents, encoding));

    private static void SetCreationTimeUtcWithRetry(string path, DateTime creationTimeUtc) =>
        ExecuteWithSharingRetry(() => File.SetCreationTimeUtc(path, creationTimeUtc));

    private static void AppendUtf8TextWithDeleteShare(string path, string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        ExecuteWithSharingRetry(() =>
        {
            using var fs = new FileStream(
                path,
                FileMode.Append,
                FileAccess.Write,
                FileShare.ReadWrite | FileShare.Delete);
            fs.Write(bytes, 0, bytes.Length);
            fs.Flush();
        });
    }

    private static void RotateActivePast4096InPlace(
        string dir,
        string activePath,
        string appendText,
        string newActiveText,
        DateTime newActiveCreatedUtc)
    {
        AppendUtf8TextWithDeleteShare(activePath, appendText);
        for (int r = 40; r >= 1; r--)
        {
            string src = Path.Combine(dir, $"OTP_1.{r}.log");
            if (File.Exists(src))
            {
                MoveWithRetry(src, Path.Combine(dir, $"OTP_1.{r + 1}.log"));
            }
        }
        MoveWithRetry(activePath, Path.Combine(dir, "OTP_1.1.log"));
        WriteAllTextWithRetry(activePath, newActiveText, Encoding.UTF8);
        SetCreationTimeUtcWithRetry(activePath, newActiveCreatedUtc);
    }

    [Fact]
    public void OpenPinnedFamilyEntries_MoreThan32FilesInDir_StillPinsWhenDateFilterSelectsAtMost32()
    {
        string dir = CreateTempDir();
        string activePath = Path.Combine(dir, "OTP_1.log");

        // Create 35 files total: OTP_1.34.log (oldest) .. OTP_1.1.log .. OTP_1.log (newest)
        var baseCreatedUtc = new DateTime(2026, 11, 29, 10, 0, 0, DateTimeKind.Utc);
        for (int rot = 34; rot >= 1; rot--)
        {
            int seq = 35 - rot;
            string rotPath = Path.Combine(dir, $"OTP_1.{rot}.log");
            File.WriteAllText(rotPath, BuildOtpBlock($"P_{seq:D3}", seq), Encoding.UTF8);
            File.SetCreationTimeUtc(rotPath, baseCreatedUtc.AddSeconds(seq));
        }

        File.WriteAllText(activePath, BuildOtpBlock("P_035", 35), Encoding.UTF8);
        File.SetCreationTimeUtc(activePath, baseCreatedUtc.AddSeconds(35));

        var family = LogFileFamilyHelper.ResolveLogFileFamily(
            activePath,
            maxRotatedFiles: null,
            includeFirstTimestamps: true);
        Assert.NotNull(family);
        Assert.Equal(35, family!.OldestToNewest.Count);

        // 1) Selecting 3 out of 35 files (<= 32) must keep pinning enabled (Stream != null for the 3 selected)
        var pinnedSubset = LogTailReaderService.OpenPinnedFamilyEntries(
            activePath,
            family,
            entries =>
            {
                var flags = new bool[entries.Count];
                for (int i = entries.Count - 3; i < entries.Count; i++)
                {
                    flags[i] = true;
                }
                return flags;
            },
            CancellationToken.None,
            out _);

        try
        {
            Assert.Equal(35, pinnedSubset.Count);
            Assert.Equal(3, pinnedSubset.Count(p => p.ShouldRead));
            Assert.All(pinnedSubset.Where(p => p.ShouldRead), p => Assert.NotNull(p.Stream));
            Assert.All(pinnedSubset.Where(p => !p.ShouldRead), p => Assert.Null(p.Stream));
        }
        finally
        {
            LogTailReaderService.DisposePinnedFamilyEntries(pinnedSubset);
        }

        // 2) Selecting 33 out of 35 files (> 32) must fall back to unpinned (Stream == null for all)
        var unpinnedLarge = LogTailReaderService.OpenPinnedFamilyEntries(
            activePath,
            family,
            entries =>
            {
                var flags = new bool[entries.Count];
                for (int i = 2; i < entries.Count; i++)
                {
                    flags[i] = true;
                }
                return flags;
            },
            CancellationToken.None,
            out _);

        try
        {
            Assert.Equal(35, unpinnedLarge.Count);
            Assert.Equal(33, unpinnedLarge.Count(p => p.ShouldRead));
            Assert.All(unpinnedLarge, p => Assert.Null(p.Stream));
        }
        finally
        {
            LogTailReaderService.DisposePinnedFamilyEntries(unpinnedLarge);
        }

        // 3) On attempt > 0 (triggered by a rotation collision on attempt == 0), if selectedCount becomes > 32,
        //    the cap check inside the attempt loop must also degrade to Stream == null.
        string retryDir = CreateTempDir();
        string retryActivePath = Path.Combine(retryDir, "OTP_1.log");
        var retryCreatedUtc = new DateTime(2026, 11, 29, 11, 0, 0, DateTimeKind.Utc);

        for (int rot = 34; rot >= 1; rot--)
        {
            int seq = 35 - rot;
            string rotPath = Path.Combine(retryDir, $"OTP_1.{rot}.log");
            File.WriteAllText(rotPath, BuildOtpBlock($"R_{seq:D3}", seq), Encoding.UTF8);
            File.SetCreationTimeUtc(rotPath, retryCreatedUtc.AddSeconds(seq));
        }

        string initialActiveContent = BuildOtpBlocks("RA", 100, 11);
        Assert.InRange(Encoding.UTF8.GetByteCount(initialActiveContent), 1500, 4095);
        File.WriteAllText(retryActivePath, initialActiveContent, Encoding.UTF8);
        File.SetCreationTimeUtc(retryActivePath, retryCreatedUtc.AddSeconds(100));

        var retryFamily = LogFileFamilyHelper.ResolveLogFileFamily(
            retryActivePath,
            maxRotatedFiles: null,
            includeFirstTimestamps: true);
        Assert.NotNull(retryFamily);

        int computeCalls = 0;
        List<LogTailReaderService.PinnedFamilyEntry>? retryResult = null;
        try
        {
            LogTailReaderService.OnPinnedEntryOpenedForTest = (attempt, rotIdx) =>
            {
                if (attempt == 0 && rotIdx == 0)
                {
                    AppendUtf8TextWithDeleteShare(retryActivePath, BuildOtpBlocks("RA", 111, 19));
                    for (int r = 34; r >= 1; r--)
                    {
                        MoveWithRetry(
                            Path.Combine(retryDir, $"OTP_1.{r}.log"),
                            Path.Combine(retryDir, $"OTP_1.{r + 1}.log"));
                    }
                    MoveWithRetry(retryActivePath, Path.Combine(retryDir, "OTP_1.1.log"));
                    WriteAllTextWithRetry(retryActivePath, BuildOtpBlock("RB_001", 200), Encoding.UTF8);
                    SetCreationTimeUtcWithRetry(retryActivePath, retryCreatedUtc.AddSeconds(200));
                }
            };

            retryResult = LogTailReaderService.OpenPinnedFamilyEntries(
                retryActivePath,
                retryFamily!,
                entries =>
                {
                    computeCalls++;
                    var flags = new bool[entries.Count];
                    int toSelect = computeCalls == 1 ? 3 : 33;
                    for (int i = entries.Count - toSelect; i < entries.Count; i++)
                    {
                        flags[i] = true;
                    }
                    return flags;
                },
                CancellationToken.None,
                out _);

            Assert.Equal(2, computeCalls);
            Assert.Equal(36, retryResult.Count);
            Assert.Equal(33, retryResult.Count(p => p.ShouldRead));
            Assert.All(retryResult, p => Assert.Null(p.Stream));
        }
        finally
        {
            LogTailReaderService.OnPinnedEntryOpenedForTest = null;
            LogTailReaderService.DisposePinnedFamilyEntries(retryResult);
        }
    }

    [Fact]
    public void OpenPinnedFamilyEntries_DuplicateContentGrowingPast4096Bytes_DetectsCollisionAndDoesNotDoubleRead()
    {
        string dir = CreateTempDir();
        string activePath = Path.Combine(dir, "OTP_1.log");
        string rot1Path = Path.Combine(dir, "OTP_1.1.log");
        var baseCreatedUtc = new DateTime(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);

        WriteAllTextWithRetry(rot1Path, BuildOtpBlock("INIT_000", 0), Encoding.UTF8);
        SetCreationTimeUtcWithRetry(rot1Path, baseCreatedUtc);

        string activeBatchA = BuildOtpBlocks("A", 1, 11); // ~2,000B (< 4,096B)
        Assert.InRange(Encoding.UTF8.GetByteCount(activeBatchA), 1500, 4095);
        WriteAllTextWithRetry(activePath, activeBatchA, Encoding.UTF8);
        SetCreationTimeUtcWithRetry(activePath, baseCreatedUtc.AddSeconds(10));

        var hookAttempts = new List<int>();
        try
        {
            LogTailReaderService.OnPinnedEntryOpenedForTest = (attempt, rotIdx) =>
            {
                if (rotIdx != 0)
                {
                    return;
                }

                if (attempt == 0)
                {
                    hookAttempts.Add(attempt);
                    // Grow OTP_1.log past 4,096B (to > 5,000B) with identical prefix & CreationTimeUtc, then rotate to .1
                    AppendUtf8TextWithDeleteShare(activePath, BuildOtpBlocks("A", 12, 19));
                    Assert.True(new FileInfo(activePath).Length > 5000);

                    MoveWithRetry(rot1Path, Path.Combine(dir, "OTP_1.2.log"));
                    MoveWithRetry(activePath, rot1Path);

                    string activeBatchB = BuildOtpBlocks("B", 31, 11); // ~2,000B (< 4,096B)
                    Assert.InRange(Encoding.UTF8.GetByteCount(activeBatchB), 1500, 4095);
                    WriteAllTextWithRetry(activePath, activeBatchB, Encoding.UTF8);
                    SetCreationTimeUtcWithRetry(activePath, baseCreatedUtc.AddSeconds(20));
                }
                else if (attempt == 1)
                {
                    hookAttempts.Add(attempt);
                    // Inject a second rotation collision on attempt == 1 as well
                    AppendUtf8TextWithDeleteShare(activePath, BuildOtpBlocks("B", 42, 19));
                    Assert.True(new FileInfo(activePath).Length > 5000);

                    MoveWithRetry(Path.Combine(dir, "OTP_1.2.log"), Path.Combine(dir, "OTP_1.3.log"));
                    MoveWithRetry(rot1Path, Path.Combine(dir, "OTP_1.2.log"));
                    MoveWithRetry(activePath, rot1Path);

                    WriteAllTextWithRetry(activePath, BuildOtpBlock("C_061", 61), Encoding.UTF8);
                    SetCreationTimeUtcWithRetry(activePath, baseCreatedUtc.AddSeconds(30));
                }
            };

            var reader = new LogTailReaderService();
            var state = reader.CreateTailState(activePath, "EQP1");
            var units = new List<UnitRecord>();

            reader.ReadLogUnitsFromFile(state, units);

            Assert.Equal([0, 1], hookAttempts);
            Assert.NotEmpty(units);
            Assert.Equal(62, units.Count); // INIT_000 (1) + A (30) + B (30) + C_061 (1)
            Assert.Equal(units.Count, units.Select(u => u.PanelName).Distinct(StringComparer.Ordinal).Count());
            Assert.Contains(units, u => u.PanelName == "INIT_000");
            Assert.Contains(units, u => u.PanelName == "A_030");
            Assert.Contains(units, u => u.PanelName == "B_060");
            Assert.Contains(units, u => u.PanelName == "C_061");
        }
        finally
        {
            LogTailReaderService.OnPinnedEntryOpenedForTest = null;
        }
    }

    [Fact]
    public void OpenPinnedFamilyEntries_CollisionOnFinalAttempt_DeduplicatesAndNeverReturnsEmpty()
    {
        string dir = CreateTempDir();
        string activePath = Path.Combine(dir, "OTP_1.log");
        string rot1Path = Path.Combine(dir, "OTP_1.1.log");
        var baseCreatedUtc = new DateTime(2026, 11, 29, 13, 0, 0, DateTimeKind.Utc);

        WriteAllTextWithRetry(rot1Path, BuildOtpBlock("INIT_000", 0), Encoding.UTF8);
        SetCreationTimeUtcWithRetry(rot1Path, baseCreatedUtc);

        string activeBatch0 = BuildOtpBlocks("A", 1, 11);
        WriteAllTextWithRetry(activePath, activeBatch0, Encoding.UTF8);
        SetCreationTimeUtcWithRetry(activePath, baseCreatedUtc.AddSeconds(10));

        int highestAttemptObserved = -1;
        int rotationSeq = 0;
        try
        {
            LogTailReaderService.OnPinnedEntryOpenedForTest = (attempt, rotIdx) =>
            {
                if (rotIdx != 0)
                {
                    return;
                }

                highestAttemptObserved = attempt;
                rotationSeq++;
                RotateActivePast4096InPlace(
                    dir,
                    activePath,
                    BuildOtpBlocks($"X{attempt}", 12 + (attempt * 30), 19),
                    BuildOtpBlocks($"N{attempt}", 100 + (attempt * 30), 11),
                    baseCreatedUtc.AddSeconds(20 + rotationSeq));
            };

            var reader = new LogTailReaderService();
            var state = reader.CreateTailState(activePath, "EQP1");
            var units = new List<UnitRecord>();

            reader.ReadLogUnitsFromFile(state, units);

            Assert.Equal(2, highestAttemptObserved);
            Assert.NotEmpty(units);
            Assert.Equal(90, units.Count); // A+X0 (30) + N0+X1 (30) + N1+X2 (30), deduplicated
            Assert.Equal(units.Count, units.Select(u => u.PanelName).Distinct(StringComparer.Ordinal).Count());
            Assert.Contains(units, u => u.PanelName == "A_001");
            Assert.Contains(units, u => u.PanelName == "N0_100");
            Assert.Contains(units, u => u.PanelName == "N1_130");
            Assert.Contains(units, u => u.PanelName == "X2_090");

            // Also verify OpenPinnedFamilyEntries directly never returns [] when final attempt collides
            string directDir = CreateTempDir();
            string directActive = Path.Combine(directDir, "OTP_1.log");
            string directRot1 = Path.Combine(directDir, "OTP_1.1.log");
            var directCreatedUtc = new DateTime(2026, 11, 29, 14, 0, 0, DateTimeKind.Utc);
            WriteAllTextWithRetry(directRot1, BuildOtpBlock("D_INIT", 0), Encoding.UTF8);
            SetCreationTimeUtcWithRetry(directRot1, directCreatedUtc);
            WriteAllTextWithRetry(directActive, BuildOtpBlocks("DA", 1, 11), Encoding.UTF8);
            SetCreationTimeUtcWithRetry(directActive, directCreatedUtc.AddSeconds(10));

            int directHighestAttempt = -1;
            int directRotSeq = 0;
            var directFamily = LogFileFamilyHelper.ResolveLogFileFamily(directActive, maxRotatedFiles: null, includeFirstTimestamps: true);
            Assert.NotNull(directFamily);
            List<LogTailReaderService.PinnedFamilyEntry>? pinned = null;
            try
            {
                LogTailReaderService.OnPinnedEntryOpenedForTest = (attempt, rotIdx) =>
                {
                    if (rotIdx != 0)
                    {
                        return;
                    }

                    directHighestAttempt = attempt;
                    directRotSeq++;
                    RotateActivePast4096InPlace(
                        directDir,
                        directActive,
                        BuildOtpBlocks($"DX{attempt}", 12 + (attempt * 30), 19),
                        BuildOtpBlocks($"DN{attempt}", 100 + (attempt * 30), 11),
                        directCreatedUtc.AddSeconds(20 + directRotSeq));
                };

                pinned = LogTailReaderService.OpenPinnedFamilyEntries(
                    directActive,
                    directFamily!,
                    entries => Enumerable.Repeat(true, entries.Count).ToArray(),
                    CancellationToken.None,
                    out var resolvedAfterRetries);

                Assert.Equal(2, directHighestAttempt);
                Assert.NotNull(resolvedAfterRetries);
                Assert.NotEmpty(pinned);
                // resolvedAfterRetries at attempt 2 had 4 entries (.3, .2, .1, active); 1 colliding .1 entry was skipped -> 3 kept
                Assert.Equal(resolvedAfterRetries!.OldestToNewest.Count - 1, pinned.Count);
                Assert.All(pinned, p => Assert.NotNull(p.Stream));
            }
            finally
            {
                LogTailReaderService.OnPinnedEntryOpenedForTest = null;
                LogTailReaderService.DisposePinnedFamilyEntries(pinned);
            }
        }
        finally
        {
            LogTailReaderService.OnPinnedEntryOpenedForTest = null;
        }
    }

    [Theory]
    [InlineData(unchecked((int)0x80070033))]
    [InlineData(unchecked((int)0x80070035))]
    [InlineData(unchecked((int)0x80070036))]
    [InlineData(unchecked((int)0x80070037))]
    [InlineData(unchecked((int)0x8007003A))]
    [InlineData(unchecked((int)0x8007003B))]
    [InlineData(unchecked((int)0x80070040))]
    [InlineData(unchecked((int)0x80070041))]
    [InlineData(unchecked((int)0x80070043))]
    [InlineData(unchecked((int)0x80070047))]
    [InlineData(unchecked((int)0x80070079))]
    [InlineData(unchecked((int)0x800704B3))]
    [InlineData(unchecked((int)0x800704CF))]
    [InlineData(unchecked((int)0x800704D0))]
    [InlineData(unchecked((int)0x800704D4))]
    [InlineData(unchecked((int)0x800704E8))]
    [InlineData(unchecked((int)0x800705B4))]
    public void IsSmbNetworkIoError_DistinguishesNetworkHResultsFromMissingFilesAndSharingLocks_ReturnsTrueForSmbCodes(int hresult)
    {
        var ex = new IOException("Simulated SMB network failure", hresult);
        Assert.True(LogTailReaderService.IsSmbNetworkIoError(ex));
    }

    [Fact]
    public void IsSmbNetworkIoError_DistinguishesNetworkHResultsFromMissingFilesAndSharingLocks()
    {
        Assert.True(LogTailReaderService.IsSmbNetworkIoError(new IOException("bad netpath", unchecked((int)0x80070035))));
        Assert.True(LogTailReaderService.IsSmbNetworkIoError(new IOException("netname deleted", unchecked((int)0x80070040))));
        Assert.True(LogTailReaderService.IsSmbNetworkIoError(new IOException("sem timeout", unchecked((int)0x80070079))));
        Assert.True(LogTailReaderService.IsSmbNetworkIoError(new IOException("net unreachable", unchecked((int)0x800704CF))));

        Assert.False(LogTailReaderService.IsSmbNetworkIoError(null));
        Assert.False(LogTailReaderService.IsSmbNetworkIoError(new FileNotFoundException("missing file")));
        Assert.False(LogTailReaderService.IsSmbNetworkIoError(new DirectoryNotFoundException("missing dir")));
        Assert.False(LogTailReaderService.IsSmbNetworkIoError(new UnauthorizedAccessException("denied")));
        Assert.False(LogTailReaderService.IsSmbNetworkIoError(new OperationCanceledException()));
        Assert.False(LogTailReaderService.IsSmbNetworkIoError(new IOException("sharing violation", unchecked((int)0x80070020))));
        Assert.False(LogTailReaderService.IsSmbNetworkIoError(new IOException("lock violation", unchecked((int)0x80070021))));
        Assert.False(LogTailReaderService.IsSmbNetworkIoError(new IOException("generic io")));
    }

    [Fact]
    public void LogTailState_LastErrorWasNetworkIo_PropagatesThroughCloneAndCopyFrom()
    {
        var source = new LogTailState { Path = @"C:\logs\OTP_1.log", Source = "EQP1" };
        Assert.False(source.LastErrorWasNetworkIo);

        source.LastErrorWasNetworkIo = true;
        var cloned = source.Clone();
        Assert.True(cloned.LastErrorWasNetworkIo);

        var copied = new LogTailState { Path = @"C:\logs\other.log", Source = "EQP2" };
        copied.CopyFrom(source);
        Assert.True(copied.LastErrorWasNetworkIo);

        source.LastErrorWasNetworkIo = false;
        copied.CopyFrom(source);
        Assert.False(copied.LastErrorWasNetworkIo);

        // Verify read methods reset LastErrorWasNetworkIo at the start of reading
        string dir = CreateTempDir();
        string validPath = Path.Combine(dir, "OTP_1.log");
        File.WriteAllText(validPath, BuildOtpBlock("RESET_001", 1), Encoding.UTF8);
        string missingPath = Path.Combine(dir, "Missing_1.log");

        var reader = new LogTailReaderService();

        var tailState = reader.CreateTailState(validPath, "EQP1");
        tailState.LastErrorWasNetworkIo = true;
        var lines = new List<string>();
        reader.ReadLogTailLines(tailState, lines);
        Assert.False(tailState.LastErrorWasNetworkIo);
        Assert.Null(tailState.ErrorText);

        var missingTailState = reader.CreateTailState(missingPath, "EQP1");
        missingTailState.LastErrorWasNetworkIo = true;
        reader.ReadLogTailLines(missingTailState, lines);
        Assert.False(missingTailState.LastErrorWasNetworkIo);
        Assert.NotNull(missingTailState.ErrorText);

        var unitsState = reader.CreateTailState(validPath, "EQP1");
        unitsState.LastErrorWasNetworkIo = true;
        var units = new List<UnitRecord>();
        reader.ReadLogTailUnits(unitsState, units);
        Assert.False(unitsState.LastErrorWasNetworkIo);

        var missingFromFileState = reader.CreateTailState(missingPath, "EQP1");
        missingFromFileState.LastErrorWasNetworkIo = true;
        reader.ReadLogUnitsFromFile(missingFromFileState, units);
        Assert.False(missingFromFileState.LastErrorWasNetworkIo);
        Assert.NotNull(missingFromFileState.ErrorText);

        var familyLinesState = reader.CreateTailState(validPath, "EQP1");
        familyLinesState.LastErrorWasNetworkIo = true;
        reader.ReadLogFamilyLinesFromStart(familyLinesState, (_, _) => { });
        Assert.False(familyLinesState.LastErrorWasNetworkIo);
        Assert.Null(familyLinesState.ErrorText);
    }

    [Fact]
    public async Task OnPinnedEntryOpenedForTest_IsIsolatedAcrossConcurrentAsyncFlows()
    {
        string dirA = CreateTempDir();
        string activeA = Path.Combine(dirA, "OTP_1.log");
        File.WriteAllText(activeA, BuildOtpBlock("ISO_A", 1), Encoding.UTF8);

        string dirB = CreateTempDir();
        string activeB = Path.Combine(dirB, "OTP_1.log");
        File.WriteAllText(activeB, BuildOtpBlock("ISO_B", 2), Encoding.UTF8);

        var familyA = LogFileFamilyHelper.ResolveLogFileFamily(activeA, maxRotatedFiles: null, includeFirstTimestamps: true)!;
        var familyB = LogFileFamilyHelper.ResolveLogFileFamily(activeB, maxRotatedFiles: null, includeFirstTimestamps: true)!;

        var taskAHookArmed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var taskBCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        int taskACallCount = 0;
        int taskBObservedForeignCalls = 0;

        Task taskA = Task.Run(async () =>
        {
            try
            {
                LogTailReaderService.OnPinnedEntryOpenedForTest = (_, _) => Interlocked.Increment(ref taskACallCount);
                taskAHookArmed.TrySetResult();
                await taskBCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));

                var pinnedA = LogTailReaderService.OpenPinnedFamilyEntries(
                    activeA,
                    familyA,
                    entries => Enumerable.Repeat(true, entries.Count).ToArray(),
                    CancellationToken.None,
                    out _);
                LogTailReaderService.DisposePinnedFamilyEntries(pinnedA);
            }
            finally
            {
                LogTailReaderService.OnPinnedEntryOpenedForTest = null;
            }
        });

        Task taskB = Task.Run(async () =>
        {
            await taskAHookArmed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            try
            {
                if (LogTailReaderService.OnPinnedEntryOpenedForTest is not null)
                {
                    Interlocked.Increment(ref taskBObservedForeignCalls);
                }

                var pinnedB = LogTailReaderService.OpenPinnedFamilyEntries(
                    activeB,
                    familyB,
                    entries => Enumerable.Repeat(true, entries.Count).ToArray(),
                    CancellationToken.None,
                    out _);
                LogTailReaderService.DisposePinnedFamilyEntries(pinnedB);

                LogTailReaderService.OnPinnedEntryOpenedForTest = null;
            }
            finally
            {
                taskBCompleted.TrySetResult();
            }
        });

        await Task.WhenAll(taskA, taskB);
        Assert.Equal(0, taskBObservedForeignCalls);
        Assert.Equal(1, taskACallCount);
    }
}
