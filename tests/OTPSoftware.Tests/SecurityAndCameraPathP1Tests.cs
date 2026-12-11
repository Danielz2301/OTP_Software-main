using System.Diagnostics;
using System.IO;
using OTPSoftware.App.Services;
using OTPSoftware.App.ViewModels;
using OTPSoftware.Core.Helpers;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;
using OTPSoftware.Core.Services;
using Xunit;

namespace OTPSoftware.Tests;

public sealed class SecurityAndCameraPathP1Tests : IDisposable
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
        string baseDir = Path.Combine(Path.GetTempPath(), "OTP_P1_T1_" + Guid.NewGuid().ToString("N"));
        string dir = string.IsNullOrEmpty(leafName) ? baseDir : Path.Combine(baseDir, leafName);
        Directory.CreateDirectory(dir);
        _tempDirs.Add(baseDir);
        return dir;
    }

    [Fact]
    public void IsTrustedFactoryPath_RejectsNonCanonicalIpv4AndBracketedIpv6AndDevicePrefixes()
    {
        string[] rejectedPaths =
        [
            @"\\012.0.0.1\c$",
            @"\\0177.0.0.1\c$",
            @"\\0x7f000001\c$",
            @"\\167772161\c$",
            @"\\10.1\share",
            @"\\[::1]:445\share",
            @"\\[::1]\share",
            @"\\?\UNC\192.168.3.201\e\LOG",
            @"\\.\C:\Logs",
            @"\??\C:\Logs",
            @"\\192.168.3.201",
            @"\\\192.168.3.201\e\LOG",
            @"\\192.168.3.201\share\..\secret"
        ];

        foreach (string path in rejectedPaths)
        {
            Assert.False(
                SecurityPathValidator.IsTrustedFactoryPath(path, [@"\\cam1.factory.local\e\LOG"]),
                $"Expected untrusted path to be rejected: '{path}'");
        }

        Assert.True(SecurityPathValidator.IsTrustedFactoryPath(@"\\192.168.3.201\e\LOG"));
        Assert.True(SecurityPathValidator.IsTrustedFactoryPath(@"\\10.0.0.5\share"));
        Assert.True(SecurityPathValidator.IsTrustedFactoryPath(@"\\172.16.0.2\share"));
        Assert.True(SecurityPathValidator.IsTrustedFactoryPath(@"\\localhost\share"));
        Assert.True(SecurityPathValidator.IsTrustedFactoryPath(
            @"\\cam1.factory.local\e\LOG\2026",
            [@"\\cam1.factory.local\e\LOG"]));
    }

    [Fact]
    public void IsPathWithinOrEqualRoot_RejectsRelativePathsDevicePrefixesAndServerOnlyUnc()
    {
        Assert.False(SecurityPathValidator.IsPathWithinOrEqualRoot(@"logs\otp", @"C:\Logs\otp\file.log"));
        Assert.False(SecurityPathValidator.IsPathWithinOrEqualRoot(@"C:\Logs", @"sub\panel"));
        Assert.False(SecurityPathValidator.IsPathWithinOrEqualRoot(@"\\?\C:\dir", @"\\?\C:\dir\sub"));
        Assert.False(SecurityPathValidator.IsPathWithinOrEqualRoot(@"\??\C:\dir", @"\??\C:\dir\sub"));
        Assert.False(SecurityPathValidator.IsPathWithinOrEqualRoot(@"\\server", @"\\server\c$"));
        Assert.False(SecurityPathValidator.IsPathWithinOrEqualRoot(@"C:\Log", @"C:\Logs\OTP_1.log"));

        Assert.True(SecurityPathValidator.IsPathWithinOrEqualRoot(@"C:\", @"C:\Logs\Lot,1"));
        Assert.True(SecurityPathValidator.IsPathWithinOrEqualRoot(@"\\server\share", @"\\server\share\2026\P1"));
        Assert.True(SecurityPathValidator.IsPathWithinOrEqualRoot(@"\\server\share", @"\\server\share"));
    }

    [Fact]
    public void SecurityPathValidator_RejectsNtfsAlternateDataStreamsAndWildcards()
    {
        string[] rejected =
        [
            @"C:\Logs\OTP_1.log:hidden",
            @"C:\Logs\OTP_1.log::$DATA",
            @"\\192.168.3.206\c\GoArms\logs\OTP_1.log:ads",
            @"C:\Logs\sub\..:ads",
            @"C:\Logs\file*.log",
            @"C:\Logs\file?.log",
            @"C:\Logs\bad<pipe>|name"
        ];

        foreach (string path in rejected)
        {
            Assert.False(
                SecurityPathValidator.IsTrustedFactoryPath(path),
                $"Expected ADS/wildcard path to be rejected by IsTrustedFactoryPath: '{path}'");
            Assert.False(
                SecurityPathValidator.IsTrustedLogPath(path),
                $"Expected ADS/wildcard path to be rejected by IsTrustedLogPath: '{path}'");
            Assert.False(
                SecurityPathValidator.IsPathWithinOrEqualRoot(@"C:\Logs", path),
                $"Expected ADS/wildcard path to be rejected by IsPathWithinOrEqualRoot: '{path}'");
            Assert.False(
                SecurityPathValidator.IsPathWithinOrEqualRoot(@"\\192.168.3.206\c\GoArms\logs", path),
                $"Expected ADS/wildcard UNC path to be rejected by IsPathWithinOrEqualRoot: '{path}'");
        }
    }

    [Fact]
    public async Task FindPanelImageFolderAsync_RejectsUntrustedRootBeforeSmbProbe()
    {
        var service = new CameraImageService();

        foreach (string untrustedRoot in new[] { @"\\012.0.0.1\share", @"\\evil.example.com\share" })
        {
            string? skipTrue = await service.FindPanelImageFolderAsync(
                rootPath: untrustedRoot,
                panelName: "P1",
                sideCode: "A",
                timestamp: null,
                preferredFolderPath: null,
                allowedRoots: null,
                skipHostCheck: true);

            string? skipFalse = await service.FindPanelImageFolderAsync(
                rootPath: untrustedRoot,
                panelName: "P1",
                sideCode: "A",
                timestamp: null,
                preferredFolderPath: null,
                allowedRoots: null,
                skipHostCheck: false);

            Assert.Null(skipTrue);
            Assert.Null(skipFalse);
            Assert.Equal(0, service.ProbeExecutionCount);
            Assert.False(service.IsHostCircuitOpen(untrustedRoot));
        }
    }

    [Fact]
    public async Task FindPanelImageFolderAsync_PreferredFolderFailsClosed_WhenRootAndAllowedRootsEmpty()
    {
        string tempDir = CreateTempDir("Lot,1_Panel");
        string parentDir = Path.GetDirectoryName(tempDir)!;
        var service = new CameraImageService();

        string? withNullAllowed = await service.FindPanelImageFolderAsync(
            rootPath: string.Empty,
            panelName: "P1",
            sideCode: "A",
            timestamp: null,
            preferredFolderPath: tempDir,
            allowedRoots: null);

        string? withEmptyAllowed = await service.FindPanelImageFolderAsync(
            rootPath: string.Empty,
            panelName: "P1",
            sideCode: "A",
            timestamp: null,
            preferredFolderPath: tempDir,
            allowedRoots: []);

        string? withParentAllowed = await service.FindPanelImageFolderAsync(
            rootPath: string.Empty,
            panelName: "P1",
            sideCode: "A",
            timestamp: null,
            preferredFolderPath: tempDir,
            allowedRoots: [parentDir]);

        Assert.Null(withNullAllowed);
        Assert.Null(withEmptyAllowed);
        Assert.Equal(Path.GetFullPath(tempDir), withParentAllowed);
    }

    [Fact]
    public async Task FindPanelImageFolderAsync_BuildEffectiveAllowedRoots_DoesNotSelfApproveUntrustedRoot()
    {
        var service = new CameraImageService();

        string? resolvedWithSkip = await service.FindPanelImageFolderAsync(
            rootPath: @"\\evil.example.com\share",
            panelName: "P1",
            sideCode: "A",
            timestamp: null,
            preferredFolderPath: @"\\evil.example.com\share\P1",
            allowedRoots: [@"\\192.168.3.201\e\LOG"],
            skipHostCheck: true);

        string? resolvedWithoutSkip = await service.FindPanelImageFolderAsync(
            rootPath: @"\\evil.example.com\share",
            panelName: "P1",
            sideCode: "A",
            timestamp: null,
            preferredFolderPath: @"\\evil.example.com\share\P1",
            allowedRoots: [@"\\192.168.3.201\e\LOG"],
            skipHostCheck: false);

        Assert.Null(resolvedWithSkip);
        Assert.Null(resolvedWithoutSkip);
        Assert.Equal(0, service.ProbeExecutionCount);
        Assert.False(service.IsHostCircuitOpen(@"\\evil.example.com\share"));
    }

    [Fact]
    public void BuildExplorerFolderStartInfo_UsesWindowsExplorerAndQuotesCommasAndRejectsQuotes()
    {
        string expectedExplorer = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "explorer.exe");

        ProcessStartInfo commaInfo = MainViewModel.BuildExplorerFolderStartInfo(@"C:\Logs\Lot,1\Panel");
        Assert.Equal(expectedExplorer, commaInfo.FileName);
        Assert.False(commaInfo.UseShellExecute);
        Assert.True(commaInfo.CreateNoWindow);
        Assert.Equal("\"C:\\Logs\\Lot,1\\Panel\"", commaInfo.Arguments);

        ProcessStartInfo driveRootInfo = MainViewModel.BuildExplorerFolderStartInfo(@"C:\");
        Assert.Equal(expectedExplorer, driveRootInfo.FileName);
        Assert.False(driveRootInfo.UseShellExecute);
        Assert.StartsWith("\"", driveRootInfo.Arguments, StringComparison.Ordinal);
        Assert.EndsWith("\"", driveRootInfo.Arguments, StringComparison.Ordinal);
        Assert.Equal("\"C:\\\\\"", driveRootInfo.Arguments);

        ProcessStartInfo uncInfo = MainViewModel.BuildExplorerFolderStartInfo(@"\\192.168.3.201\e\LOG\Lot,1\Panel\");
        Assert.Equal(expectedExplorer, uncInfo.FileName);
        Assert.False(uncInfo.UseShellExecute);
        Assert.Equal("\"\\\\192.168.3.201\\e\\LOG\\Lot,1\\Panel\"", uncInfo.Arguments);

        Assert.Throws<ArgumentException>(() => MainViewModel.BuildExplorerFolderStartInfo(@"C:\Logs\Bad""Name"));
        Assert.Throws<ArgumentException>(() => MainViewModel.BuildExplorerFolderStartInfo("C:\\Logs\\Null\0Byte"));
        Assert.Throws<ArgumentException>(() => MainViewModel.BuildExplorerFolderStartInfo("C:\\Logs\\Cr\rLf\nDir"));
        Assert.Throws<ArgumentException>(() => MainViewModel.BuildExplorerFolderStartInfo(@"Logs\RelativePanel"));
        Assert.Throws<ArgumentException>(() => MainViewModel.BuildExplorerFolderStartInfo(@"C:RelativePanel"));
        Assert.Throws<ArgumentException>(() => MainViewModel.BuildExplorerFolderStartInfo(@"\\?\C:\Logs"));
    }

    [Fact]
    public void IsAllowedImageDirectory_AllowsConfiguredFqdnAndRejectsUnconfiguredNetBios()
    {
        Assert.True(MainViewModel.IsAllowedImageDirectory(
            @"\\cam-b1.factory.local\e\LOG\20261130\P1",
            targetRoot: @"\\cam-b1.factory.local\e\LOG",
            allowedRoots: [@"\\cam-b1.factory.local\e\LOG"]));

        Assert.False(MainViewModel.IsAllowedImageDirectory(
            @"\\ROGUE-PC\c$\Windows",
            targetRoot: @"\\ROGUE-PC\c$",
            allowedRoots: [@"\\192.168.3.201\e\LOG"]));

        Assert.False(MainViewModel.IsAllowedImageDirectory(
            @"\\ROGUE-PC\c$\Windows",
            targetRoot: @"\\ROGUE-PC\c$",
            allowedRoots: null));

        Assert.False(MainViewModel.IsAllowedImageDirectory(
            @"\\ROGUE-PC\c$\Windows",
            targetRoot: @"\\ROGUE-PC\c$",
            allowedRoots: []));

        Assert.False(MainViewModel.IsAllowedImageDirectory(
            @"\\cam-b1.factory.local\c$\Windows",
            targetRoot: @"\\cam-b1.factory.local\e\LOG",
            allowedRoots: [@"\\cam-b1.factory.local\e\LOG"]));
    }

    [Fact]
    public void CollectTrustedRoots_IncludesParentDirectoriesForRotatedSiblingLogs()
    {
        var machine = new MachineConfig
        {
            Name = "M1",
            Enabled = true,
            LogPath = @"\\otp-b1.factory.local\c\GoArms\logs\OTP_1.log",
            MesLogPath = @"\\otp-b1.factory.local\c\GoArms\logs\MES_1.log",
            UnloadLogPath = @"\\otp-b1.factory.local\c\GoArms\logs\UnLoad_1.log",
            Images = [new CameraImageConfig(@"\\cam-b1.factory.local\e\LOG", "B1")]
        };

        List<string> roots = MainViewModel.CollectTrustedRoots([machine]);

        Assert.Contains(@"\\otp-b1.factory.local\c\GoArms\logs\OTP_1.log", roots);
        Assert.Contains(@"\\otp-b1.factory.local\c\GoArms\logs", roots);
        Assert.Contains(@"\\cam-b1.factory.local\e\LOG", roots);
        Assert.DoesNotContain(@"\\cam-b1.factory.local\e", roots);

        Assert.True(SecurityPathValidator.IsTrustedLogPath(
            @"\\otp-b1.factory.local\c\GoArms\logs\OTP_1.log.1",
            roots));
        Assert.True(SecurityPathValidator.IsPathWithinOrEqualRoot(
            @"\\otp-b1.factory.local\c\GoArms\logs",
            @"\\otp-b1.factory.local\c\GoArms\logs\OTP_1.log.1"));
    }

    [Fact]
    public async Task TestHostReachableAsync_RejectsDevicePrefixesAndMalformedHostsBeforeProbing()
    {
        string tempDir = CreateTempDir("ReachableLocal");
        var service = new CameraImageService();

        string[] rejected =
        [
            @"\\?\C:\Logs",
            @"\\.\C:\Logs",
            @"\??\C:\Logs",
            @"\\?\UNC\192.168.3.201\e\LOG",
            @"\\012.0.0.1\share",
            @"\\[::1]:445\share",
            @"\\192.168.3.201",
            @"\\192.168.3.201\share\..\secret",
            "C:\\Logs\\Bad\"Quote",
            @"relative\dir"
        ];

        foreach (string path in rejected)
        {
            Assert.False(await service.TestHostReachableAsync(path, timeoutMs: 200));
            Assert.False(service.IsHostCircuitOpen(path));
        }

        Assert.Equal(0, service.ProbeExecutionCount);
        Assert.True(await service.TestHostReachableAsync(tempDir, timeoutMs: 200));
        Assert.Equal(0, service.ProbeExecutionCount);
    }

    [Fact]
    public async Task BackgroundMonitorFindPanelImagesAsync_RejectsUntrustedRootBeforeProbeAndPassesTrustedRoots()
    {
        var fakeCamera = new RecordingCameraImageService();
        using var monitor = new BackgroundMonitorService(
            cameraImageService: fakeCamera,
            trustedLogRoots: [@"\\cam-b1.factory.local\e\LOG"]);

        var blockedResults = await monitor.FindPanelImagesAsync(
            [new PanelImageSearchTarget(@"\\evil.example.com\share", "B1", "B1")],
            panelName: "PANEL_1",
            timestamp: new DateTime(2026, 11, 30, 10, 0, 0));

        PanelImageSearchResult blocked = Assert.Single(blockedResults);
        Assert.Null(blocked.DirectoryPath);
        Assert.Equal(0, fakeCamera.TestHostReachableCalls);
        Assert.Equal(0, fakeCamera.FindFolderCalls);

        var allowedResults = await monitor.FindPanelImagesAsync(
            [new PanelImageSearchTarget(@"\\cam-b1.factory.local\e\LOG", "B1", "B1")],
            panelName: "PANEL_1",
            timestamp: new DateTime(2026, 11, 30, 10, 0, 0));

        PanelImageSearchResult allowed = Assert.Single(allowedResults);
        Assert.Equal(@"\\cam-b1.factory.local\e\LOG\PANEL_1", allowed.DirectoryPath);
        Assert.Equal(1, fakeCamera.TestHostReachableCalls);
        Assert.Equal(1, fakeCamera.FindFolderCalls);
        Assert.NotNull(fakeCamera.LastAllowedRoots);
        Assert.Contains(@"\\cam-b1.factory.local\e\LOG", fakeCamera.LastAllowedRoots);
    }

    private sealed class RecordingCameraImageService : ICameraImageService
    {
        public int TestHostReachableCalls { get; private set; }
        public int FindFolderCalls { get; private set; }
        public IReadOnlyList<string>? LastAllowedRoots { get; private set; }

        public Task<bool> TestHostReachableAsync(string? uncPath, int timeoutMs = 1200, CancellationToken cancellationToken = default)
        {
            TestHostReachableCalls++;
            return Task.FromResult(true);
        }

        public Task<string?> FindPanelImageFolderAsync(
            string rootPath,
            string panelName,
            string sideCode,
            DateTime? timestamp,
            bool skipHostCheck = false,
            CancellationToken cancellationToken = default)
        {
            FindFolderCalls++;
            LastAllowedRoots = null;
            return Task.FromResult<string?>(Path.Combine(rootPath, panelName));
        }

        public Task<string?> FindPanelImageFolderAsync(
            string rootPath,
            string panelName,
            string sideCode,
            DateTime? timestamp,
            string? preferredFolderPath,
            IReadOnlyList<string>? allowedRoots,
            bool skipHostCheck = false,
            CancellationToken cancellationToken = default)
        {
            FindFolderCalls++;
            LastAllowedRoots = allowedRoots;
            return Task.FromResult<string?>(Path.Combine(rootPath, panelName));
        }

        public IReadOnlyList<CameraEndpointDescriptor> GetCameraEndpoints(OtpSettings settings) => [];

        public Task<IReadOnlyList<CameraHealthStatus>> CheckCameraEndpointsHealthAsync(
            IReadOnlyList<CameraEndpointDescriptor> endpoints,
            int timeoutMs = 600,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<CameraHealthStatus>>([]);
    }
}
