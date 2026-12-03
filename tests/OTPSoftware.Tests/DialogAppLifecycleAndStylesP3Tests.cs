using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Threading;
using System.Xml.Linq;
using OTPSoftware.App.Services;
using Xunit;

namespace OTPSoftware.Tests;

public sealed class DialogAppLifecycleAndStylesP3Tests : IDisposable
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

    private string CreateTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "OTP_P3_T4_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    [Fact]
    public void App_HandleDispatcherExceptionCore_DoesNotSwallowFatalExceptions_IncludingWrapped()
    {
        string root = CreateTempDir();
        var logger = new ErrorLoggerService(root);

        Exception[] fatalExceptions =
        [
            new OutOfMemoryException("fatal oom"),
            new AccessViolationException("fatal av"),
            new TargetInvocationException(new OutOfMemoryException("wrapped fatal oom")),
            new AggregateException(
                new InvalidOperationException("non-fatal sibling"),
                new SEHException("wrapped fatal seh")),
            new StackOverflowException("fatal so"),
            new AppDomainUnloadedException("fatal unload"),
            new CannotUnloadAppDomainException("fatal cannot unload"),
            new BadImageFormatException("fatal bad image"),
            new InvalidProgramException("fatal invalid program")
        ];

        foreach (Exception fatalEx in fatalExceptions)
        {
            Assert.True(OTPSoftware.App.App.IsFatalException(fatalEx));

            bool validationFailed = false;
            int handlingUiException = 0;
            int showCalls = 0;

            bool handled = OTPSoftware.App.App.HandleDispatcherExceptionCore(
                logger,
                fatalEx,
                isValidationMode: false,
                validationFrame: null,
                ref validationFailed,
                ref handlingUiException,
                showMessageBox: () => showCalls++);

            Assert.False(handled);
            Assert.Equal(0, showCalls);
            Assert.Equal(0, handlingUiException);
        }

        Assert.False(OTPSoftware.App.App.IsFatalException(null));
        Assert.False(OTPSoftware.App.App.IsFatalException(new InvalidOperationException("recoverable")));

        bool normalValidationFailed = false;
        int normalHandling = 0;
        int normalShowCalls = 0;
        bool normalHandled = OTPSoftware.App.App.HandleDispatcherExceptionCore(
            logger,
            new InvalidOperationException("recoverable ui error"),
            isValidationMode: false,
            validationFrame: (DispatcherFrame?)null,
            ref normalValidationFailed,
            ref normalHandling,
            showMessageBox: () => normalShowCalls++);

        Assert.True(normalHandled);
        Assert.Equal(1, normalShowCalls);
        Assert.Equal(0, normalHandling);

        Assert.True(File.Exists(logger.LogFilePath));
        string logText = File.ReadAllText(logger.LogFilePath);
        Assert.Contains("fatal oom", logText);
        Assert.Contains("recoverable ui error", logText);
    }

    [Fact]
    public void App_RapidErrorStormThrottle_MeasuresFromDialogCloseTime_NotBeforeShow()
    {
        long windowTicks = 5L * Stopwatch.Frequency;
        long dialogOpenDurationTicks = 6L * Stopwatch.Frequency;
        long postCloseGapTicks = Stopwatch.Frequency / 10; // 100ms after previous dialog closed

        long lastDialogClosedTicks = 0;
        int rapidCount = 0;
        long nowTicks = 10L * Stopwatch.Frequency;

        var decisions = new List<bool>();
        for (int i = 0; i < 5; i++)
        {
            bool shouldShow = OTPSoftware.App.App.ShouldShowUiErrorDialog(
                ref lastDialogClosedTicks,
                ref rapidCount,
                nowTicks,
                windowTicks);

            decisions.Add(shouldShow);

            if (shouldShow)
            {
                // Dialog remains open for 6 seconds (> 5s storm window), so measuring from before-show would fail to throttle.
                nowTicks += dialogOpenDurationTicks;
                OTPSoftware.App.App.RecordUiErrorDialogClosed(ref lastDialogClosedTicks, nowTicks);
            }

            nowTicks += postCloseGapTicks;
        }

        Assert.Equal([true, true, true, false, false], decisions);

        // After a full window without dialog closes, throttling resets and allows showing again.
        nowTicks += windowTicks + postCloseGapTicks;
        bool allowedAfterCooldown = OTPSoftware.App.App.ShouldShowUiErrorDialog(
            ref lastDialogClosedTicks,
            ref rapidCount,
            nowTicks,
            windowTicks);
        Assert.True(allowedAfterCooldown);
        Assert.Equal(1, rapidCount);
    }

    [Fact]
    public void App_ResolveAppRootDirCore_TreatsPublishFolderUnderBinAsAppRoot_NotDevBin()
    {
        string repoDir = CreateTempDir();
        File.WriteAllText(Path.Combine(repoDir, "OTPSoftware.sln"), string.Empty);

        string repoConfigDir = Path.Combine(repoDir, "config");
        Directory.CreateDirectory(repoConfigDir);
        File.WriteAllText(Path.Combine(repoConfigDir, "settings.json"), "{}");

        string binConfigDir = Path.Combine(repoDir, "src", "OTPSoftware.App", "bin", "Release", "net10.0-windows");
        Directory.CreateDirectory(binConfigDir);

        string publishDir = Path.Combine(binConfigDir, "win-x64", "publish");
        string publishConfigDir = Path.Combine(publishDir, "config");
        Directory.CreateDirectory(publishConfigDir);
        File.WriteAllText(Path.Combine(publishConfigDir, "settings.json"), "{}");

        string resolvedPublish = OTPSoftware.App.App.ResolveAppRootDirCore(publishDir, publishDir);
        Assert.Equal(
            Path.GetFullPath(publishDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetFullPath(resolvedPublish).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            ignoreCase: true);

        string resolvedDevBin = OTPSoftware.App.App.ResolveAppRootDirCore(binConfigDir, binConfigDir);
        Assert.Equal(
            Path.GetFullPath(repoDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetFullPath(resolvedDevBin).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            ignoreCase: true);
    }

    [Fact]
    public void App_ParseCliArguments_HandlesFlagsEqualsSyntax_AndPositionalNamedLogFile()
    {
        var equalsAndColon = OTPSoftware.App.App.ParseCliArguments(["--LogFile=C:\\a.log", "/RootDir:D:\\app"]);
        Assert.Equal("C:\\a.log", equalsAndColon.InitialLogFile);
        Assert.Equal(string.Empty, equalsAndColon.InitialLogFile2);
        Assert.Equal("D:\\app", equalsAndColon.AppRootDir);

        var positional = OTPSoftware.App.App.ParseCliArguments(["LogFile", "RootDir"]);
        Assert.Equal("LogFile", positional.InitialLogFile);
        Assert.Equal("RootDir", positional.InitialLogFile2);
        Assert.Equal(string.Empty, positional.AppRootDir);

        var missingFlagValueBeforeSwitch = OTPSoftware.App.App.ParseCliArguments(["--LogFile", "--validate-startup"]);
        Assert.Equal(string.Empty, missingFlagValueBeforeSwitch.InitialLogFile);
        Assert.Equal(string.Empty, missingFlagValueBeforeSwitch.InitialLogFile2);
        Assert.Equal(string.Empty, missingFlagValueBeforeSwitch.AppRootDir);

        var unknownSlashSwitch = OTPSoftware.App.App.ParseCliArguments(["/unknown", "--LogFile2=C:\\b.log"]);
        Assert.Equal(string.Empty, unknownSlashSwitch.InitialLogFile);
        Assert.Equal("C:\\b.log", unknownSlashSwitch.InitialLogFile2);
        Assert.Equal(string.Empty, unknownSlashSwitch.AppRootDir);
    }

    [Fact]
    public void ErrorLoggerService_LockedArchiveFile_StillAppendsNewEntry()
    {
        string root = CreateTempDir();
        var logger = new ErrorLoggerService(root);
        Directory.CreateDirectory(logger.LogDirectory);

        using (var initial = new FileStream(logger.LogFilePath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            initial.SetLength((10L * 1024L * 1024L) + 1L);
        }

        string archivePath = Path.Combine(logger.LogDirectory, "gui-error.1.log");
        using (var archiveLock = new FileStream(archivePath, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        {
            logger.LogError("AFTER_LOCKED_ROTATION", "detail");
        }

        using var readerStream = new FileStream(logger.LogFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        long readStart = Math.Max(0, readerStream.Length - 4096);
        readerStream.Seek(readStart, SeekOrigin.Begin);
        byte[] buffer = new byte[(int)(readerStream.Length - readStart)];
        int bytesRead = readerStream.Read(buffer, 0, buffer.Length);
        string tail = Encoding.UTF8.GetString(buffer, 0, bytesRead);

        Assert.Contains("AFTER_LOCKED_ROTATION", tail);
        Assert.Contains("detail", tail);
    }

    [Fact]
    public void WpfDialogService_ReuseDecision_DoesNotCloseUnloadedSameViewModel_AndRejectsClosingWindow()
    {
        object vm = new();
        object otherVm = new();

        Assert.True(WpfDialogService.ShouldReuseExistingWindow(vm, vm, isClosing: false, isClosed: false));
        Assert.False(WpfDialogService.ShouldReuseExistingWindow(vm, vm, isClosing: true, isClosed: false));
        Assert.False(WpfDialogService.ShouldReuseExistingWindow(vm, vm, isClosing: false, isClosed: true));
        Assert.False(WpfDialogService.ShouldReuseExistingWindow(otherVm, vm, isClosing: false, isClosed: false));
        Assert.False(WpfDialogService.ShouldReuseExistingWindow(null, vm, isClosing: false, isClosed: false));
        Assert.Null(WpfDialogService.ResolveMessageOwnerWindow());
    }

    [Fact]
    public void AppXaml_Styles_DefineSortDirectionIndicators_AndTemplateBindingsForTextBoxAndComboBox()
    {
        string appXamlPath = ResolveAppXamlPath();
        XDocument doc = XDocument.Load(appXamlPath);
        XNamespace presNs = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace xNs = "http://schemas.microsoft.com/winfx/2006/xaml";

        static string? GetName(XElement el, XNamespace x) =>
            el.Attribute("Name")?.Value ?? el.Attribute(x + "Name")?.Value;

        static XElement FindStyle(XDocument d, XNamespace ns, string targetType) =>
            d.Descendants(ns + "Style")
             .First(s => string.Equals(s.Attribute("TargetType")?.Value, targetType, StringComparison.Ordinal));

        static string? GetStyleSetterValue(XElement style, XNamespace ns, string property) =>
            style.Elements(ns + "Setter")
                 .FirstOrDefault(s => string.Equals(s.Attribute("Property")?.Value, property, StringComparison.Ordinal))
                 ?.Attribute("Value")?.Value;

        // 1. DataGridColumnHeader sort direction indicators
        XElement headerStyle = FindStyle(doc, presNs, "DataGridColumnHeader");
        XElement headerTemplate = headerStyle.Descendants(presNs + "ControlTemplate").First();
        XElement sortArrow = headerTemplate.Descendants(presNs + "Path")
            .First(p => string.Equals(GetName(p, xNs), "SortArrow", StringComparison.Ordinal));
        Assert.Equal("Collapsed", sortArrow.Attribute("Visibility")?.Value);

        List<XElement> sortTriggers = headerTemplate.Descendants(presNs + "Trigger")
            .Where(t => string.Equals(t.Attribute("Property")?.Value, "SortDirection", StringComparison.Ordinal))
            .ToList();
        XElement ascTrigger = Assert.Single(sortTriggers, t => string.Equals(t.Attribute("Value")?.Value, "Ascending", StringComparison.Ordinal));
        XElement descTrigger = Assert.Single(sortTriggers, t => string.Equals(t.Attribute("Value")?.Value, "Descending", StringComparison.Ordinal));

        Assert.Contains(ascTrigger.Elements(presNs + "Setter"), s =>
            s.Attribute("TargetName")?.Value == "SortArrow" &&
            s.Attribute("Property")?.Value == "Visibility" &&
            s.Attribute("Value")?.Value == "Visible");
        Assert.Contains(descTrigger.Elements(presNs + "Setter"), s =>
            s.Attribute("TargetName")?.Value == "SortArrow" &&
            s.Attribute("Property")?.Value == "Visibility" &&
            s.Attribute("Value")?.Value == "Visible");

        // 2. TextBox PART_ContentHost ScrollViewer TemplateBindings
        XElement textBoxStyle = FindStyle(doc, presNs, "TextBox");
        Assert.Equal("Hidden", GetStyleSetterValue(textBoxStyle, presNs, "ScrollViewer.HorizontalScrollBarVisibility"));
        Assert.Equal("Hidden", GetStyleSetterValue(textBoxStyle, presNs, "ScrollViewer.VerticalScrollBarVisibility"));

        XElement contentHost = textBoxStyle.Descendants(presNs + "ScrollViewer")
            .First(sv => string.Equals(GetName(sv, xNs), "PART_ContentHost", StringComparison.Ordinal));
        Assert.Equal("{TemplateBinding ScrollViewer.HorizontalScrollBarVisibility}", contentHost.Attribute("HorizontalScrollBarVisibility")?.Value);
        Assert.Equal("{TemplateBinding ScrollViewer.VerticalScrollBarVisibility}", contentHost.Attribute("VerticalScrollBarVisibility")?.Value);

        // 3. ComboBox TemplateBindings & Style defaults
        XElement comboStyle = FindStyle(doc, presNs, "ComboBox");
        Assert.Equal("260", GetStyleSetterValue(comboStyle, presNs, "MaxDropDownHeight"));
        Assert.Equal("Left", GetStyleSetterValue(comboStyle, presNs, "HorizontalContentAlignment"));
        Assert.Equal("Center", GetStyleSetterValue(comboStyle, presNs, "VerticalContentAlignment"));
        Assert.Equal("{StaticResource TextPrimaryBrush}", GetStyleSetterValue(comboStyle, presNs, "Foreground"));

        XElement comboTemplate = comboStyle.Descendants(presNs + "ControlTemplate")
            .First(ct => string.Equals(ct.Attribute("TargetType")?.Value, "ComboBox", StringComparison.Ordinal));

        XElement toggleButton = comboTemplate.Descendants(presNs + "ToggleButton")
            .First(tb => string.Equals(GetName(tb, xNs), "ToggleButton", StringComparison.Ordinal));
        Assert.Equal("{TemplateBinding Background}", toggleButton.Attribute("Background")?.Value);
        Assert.Equal("{TemplateBinding BorderBrush}", toggleButton.Attribute("BorderBrush")?.Value);
        Assert.Equal("{TemplateBinding BorderThickness}", toggleButton.Attribute("BorderThickness")?.Value);

        XElement comboBorder = toggleButton.Descendants(presNs + "Border")
            .First(b => string.Equals(GetName(b, xNs), "ComboBorder", StringComparison.Ordinal));
        Assert.Equal("{TemplateBinding Background}", comboBorder.Attribute("Background")?.Value);
        Assert.Equal("{TemplateBinding BorderBrush}", comboBorder.Attribute("BorderBrush")?.Value);
        Assert.Equal("{TemplateBinding BorderThickness}", comboBorder.Attribute("BorderThickness")?.Value);

        XElement contentSite = comboTemplate.Descendants(presNs + "ContentPresenter")
            .First(cp => string.Equals(GetName(cp, xNs), "ContentSite", StringComparison.Ordinal));
        Assert.Equal("{TemplateBinding Padding}", contentSite.Attribute("Margin")?.Value);
        Assert.Equal("{TemplateBinding HorizontalContentAlignment}", contentSite.Attribute("HorizontalAlignment")?.Value);
        Assert.Equal("{TemplateBinding VerticalContentAlignment}", contentSite.Attribute("VerticalAlignment")?.Value);
        Assert.Equal("{TemplateBinding Foreground}", contentSite.Attribute("TextElement.Foreground")?.Value);

        // ContentSite TextBlock style must not override ComboBox.Foreground.
        Assert.DoesNotContain(
            contentSite.Descendants(presNs + "Setter"),
            s => string.Equals(s.Attribute("Property")?.Value, "Foreground", StringComparison.Ordinal));

        XElement popupBorder = comboTemplate.Descendants(presNs + "Popup")
            .First(p => string.Equals(GetName(p, xNs), "Popup", StringComparison.Ordinal))
            .Elements(presNs + "Border")
            .First();
        Assert.Equal("{TemplateBinding MaxDropDownHeight}", popupBorder.Attribute("MaxHeight")?.Value);
    }

    private static string ResolveAppXamlPath()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string candidate = Path.Combine(dir.FullName, "src", "OTPSoftware.App", "App.xaml");
            if (File.Exists(candidate))
            {
                return candidate;
            }
            dir = dir.Parent;
        }

        throw new FileNotFoundException("Could not locate src/OTPSoftware.App/App.xaml.");
    }
}
