using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Markup;
using System.Windows.Threading;
using OTPSoftware.App.Services;
using OTPSoftware.App.ViewModels;
using OTPSoftware.Core.Services;

namespace OTPSoftware.App;

/// <summary>
/// Application entry point, CLI parameter resolution, and global unhandled exception bootstrapper.
/// </summary>
public partial class App : Application, IDisposable
{
    private ErrorLoggerService _errorLogger = ErrorLoggerService.Default;
    private LocalizationService _localizationService = LocalizationService.Default;
    private MainViewModel? _mainViewModel;

    public App()
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        try
        {
            base.OnStartup(e);

            var (initialLogFile, initialLogFile2, cliRootDir) = ParseCliArguments(e.Args);
            string appRootDir = ResolveAppRootDir(cliRootDir);

            _errorLogger = new ErrorLoggerService(appRootDir);
            ErrorLoggerService.Default = _errorLogger;

            var settingsService = new SettingsService();
            var userState = settingsService.LoadUserState(appRootDir);
            var localizationService = new LocalizationService(userState.Language);
            LocalizationService.Default = localizationService;
            _localizationService = localizationService;

            bool isValidation = e.Args?.Any(a => string.Equals(a, "--validate-startup", StringComparison.OrdinalIgnoreCase)) == true;
            _isValidationMode = isValidation;
            _validationFailed = false;

            _mainViewModel = new MainViewModel(
                appRootDir: appRootDir,
                initialLogFile: initialLogFile,
                initialLogFile2: initialLogFile2,
                settingsService: settingsService,
                errorLogger: _errorLogger,
                localizationService: _localizationService,
                enableHistoryPersistence: !isValidation);

            var window = new MainWindow
            {
                DataContext = _mainViewModel,
                Language = XmlLanguage.GetLanguage(LocalizationService.GetIetfLanguageTag(_localizationService.CurrentLanguage))
            };

            MainWindow = window;

            _mainViewModel.PersistUserStateOnClose = !isValidation;

            if (isValidation)
            {
                window.Show();
                var frame = new DispatcherFrame();
                _validationFrame = frame;
                var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
                timer.Tick += (s, ev) =>
                {
                    timer.Stop();
                    frame.Continue = false;
                };
                timer.Start();
                Dispatcher.PushFrame(frame);
                _validationFrame = null;

                if (_validationFailed)
                {
                    Shutdown(1);
                    return;
                }

                Console.WriteLine("STARTUP_VALIDATION_SUCCESS");
                Shutdown(0);
                return;
            }

            window.Show();
        }
        catch (Exception ex)
        {
            bool isValidation = e.Args?.Any(a => string.Equals(a, "--validate-startup", StringComparison.OrdinalIgnoreCase)) == true;
            _errorLogger.HandleStartupError(
                $"Failed to start application: {ex.Message}",
                ex,
                showMessageBox: !isValidation);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            Dispose(true);
        }
        catch (Exception ex)
        {
            _errorLogger.LogException(ex, "App.OnExit");
        }
        finally
        {
            base.OnExit(e);
        }
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (Interlocked.Exchange(ref _handlersDetached, 1) == 0)
            {
                DispatcherUnhandledException -= OnDispatcherUnhandledException;
                AppDomain.CurrentDomain.UnhandledException -= OnDomainUnhandledException;
                TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;
            }

            Interlocked.Exchange(ref _mainViewModel, null)?.Dispose();
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = HandleDispatcherExceptionCore(
            _errorLogger,
            e.Exception,
            _isValidationMode,
            _validationFrame,
            ref _validationFailed,
            ref _handlingUiException,
            showMessageBox: () =>
            {
                long windowTicks = Stopwatch.Frequency * 5L;
                if (!ShouldShowUiErrorDialog(
                        ref _lastUiErrorDialogClosedTicks,
                        ref _rapidUiErrorCount,
                        Stopwatch.GetTimestamp(),
                        windowTicks))
                {
                    return;
                }

                try
                {
                    Window? owner = WpfDialogService.ResolveMessageOwnerWindow();
                    string message = _localizationService.Format("Dlg_UnexpectedUiErrorFormat", e.Exception.Message);
                    string title = _localizationService.Get("Dlg_AppErrorTitle");

                    if (owner is not null)
                    {
                        MessageBox.Show(owner, message, title, MessageBoxButton.OK, MessageBoxImage.Error);
                    }
                    else
                    {
                        MessageBox.Show(message, title, MessageBoxButton.OK, MessageBoxImage.Error);
                    }
                }
                finally
                {
                    RecordUiErrorDialogClosed(ref _lastUiErrorDialogClosedTicks, Stopwatch.GetTimestamp());
                }
            });
    }

    private bool _isValidationMode;
    private bool _validationFailed;
    private DispatcherFrame? _validationFrame;
    private int _handlingUiException;
    private int _handlersDetached;
    private long _lastUiErrorDialogClosedTicks;
    private int _rapidUiErrorCount;

    /// <summary>
    /// Determines whether an exception (or any nested inner/aggregate exception) is fatal to the process.
    /// </summary>
    internal static bool IsFatalException(Exception? ex)
    {
        if (ex is null)
            return false;

        var stack = new Stack<Exception>();
        var visited = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        stack.Push(ex);

        while (stack.Count > 0)
        {
            Exception current = stack.Pop();
            if (!visited.Add(current))
                continue;

            if (current is OutOfMemoryException
                or StackOverflowException
                or AccessViolationException
                or AppDomainUnloadedException
                or CannotUnloadAppDomainException
                or BadImageFormatException
                or InvalidProgramException
                or SEHException)
            {
                return true;
            }

            if (current is AggregateException aggregate)
            {
                foreach (Exception aggInner in aggregate.InnerExceptions)
                {
                    stack.Push(aggInner);
                }
            }

            if (current.InnerException is { } inner)
            {
                stack.Push(inner);
            }
        }

        return false;
    }

    /// <summary>
    /// Monotonic storm throttle measuring elapsed time after the previous error dialog closed.
    /// </summary>
    internal static bool ShouldShowUiErrorDialog(
        ref long lastDialogClosedTicks,
        ref int rapidCount,
        long nowStopwatchTicks,
        long windowStopwatchTicks,
        int maxRapidDialogs = 3)
    {
        if (maxRapidDialogs <= 0)
            return false;

        long closedTicks = Volatile.Read(ref lastDialogClosedTicks);
        bool withinWindow = closedTicks > 0 &&
                            nowStopwatchTicks >= closedTicks &&
                            (nowStopwatchTicks - closedTicks) < windowStopwatchTicks;

        int nextCount = withinWindow
            ? (Volatile.Read(ref rapidCount) == int.MaxValue ? int.MaxValue : Interlocked.Increment(ref rapidCount))
            : ResetRapidCount(ref rapidCount);

        return nextCount <= maxRapidDialogs;
    }

    private static int ResetRapidCount(ref int rapidCount)
    {
        Volatile.Write(ref rapidCount, 1);
        return 1;
    }

    internal static void RecordUiErrorDialogClosed(ref long lastDialogClosedTicks, long closedStopwatchTicks)
    {
        Volatile.Write(ref lastDialogClosedTicks, closedStopwatchTicks);
    }

    internal static bool HandleDispatcherExceptionCore(
        ErrorLoggerService logger,
        Exception ex,
        bool isValidationMode,
        DispatcherFrame? validationFrame,
        ref bool validationFailed,
        ref int handlingUiException,
        Action showMessageBox)
    {
        logger.LogException(ex, "DispatcherUnhandledException");

        if (IsFatalException(ex))
        {
            return false;
        }

        if (isValidationMode)
        {
            validationFailed = true;
            if (validationFrame is not null)
            {
                validationFrame.Continue = false;
            }
            return true;
        }

        if (Interlocked.CompareExchange(ref handlingUiException, 1, 0) != 0)
            return true;

        try
        {
            showMessageBox();
        }
        catch
        {
            // Ignore secondary dialog error
        }
        finally
        {
            Interlocked.Exchange(ref handlingUiException, 0);
        }

        return true;
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
        {
            _errorLogger.LogException(ex, "AppDomain.UnhandledException");
        }
        else
        {
            _errorLogger.LogError("AppDomain.UnhandledException", e.ExceptionObject?.ToString());
        }
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        _errorLogger.LogException(e.Exception, "TaskScheduler.UnobservedTaskException");
        e.SetObserved();
    }

    public static string ResolveAppRootDir(string? explicitRootDir = null) =>
        ResolveAppRootDirCore(AppContext.BaseDirectory, Directory.GetCurrentDirectory(), explicitRootDir);

    internal static string ResolveAppRootDirCore(string? baseDir, string? currentDir, string? explicitRootDir = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitRootDir) && Directory.Exists(explicitRootDir))
        {
            return Path.GetFullPath(explicitRootDir);
        }

        string? foundFromBase = ProbeUpwardForRoot(baseDir);
        if (foundFromBase is not null)
        {
            return foundFromBase;
        }

        string? foundFromCurrent = ProbeUpwardForRoot(currentDir);
        if (foundFromCurrent is not null)
        {
            return foundFromCurrent;
        }

        return !string.IsNullOrWhiteSpace(baseDir) && Directory.Exists(baseDir)
            ? baseDir
            : (currentDir ?? string.Empty);
    }

    private static string? ProbeUpwardForRoot(string? startDirectory)
    {
        if (string.IsNullOrWhiteSpace(startDirectory))
            return null;

        bool looksLikePublishOutput =
            startDirectory.Contains(@"\publish\", StringComparison.OrdinalIgnoreCase) ||
            startDirectory.Contains(@"/publish/", StringComparison.OrdinalIgnoreCase) ||
            startDirectory.EndsWith(@"\publish", StringComparison.OrdinalIgnoreCase) ||
            startDirectory.EndsWith(@"/publish", StringComparison.OrdinalIgnoreCase);

        bool looksLikeBinOutput =
            !looksLikePublishOutput &&
            (startDirectory.Contains(@"\bin\", StringComparison.OrdinalIgnoreCase) ||
             startDirectory.Contains(@"/bin/", StringComparison.OrdinalIgnoreCase) ||
             startDirectory.EndsWith(@"\bin", StringComparison.OrdinalIgnoreCase) ||
             startDirectory.EndsWith(@"/bin", StringComparison.OrdinalIgnoreCase));

        if (looksLikeBinOutput)
        {
            // Running from bin\...\ during local development/test: prefer repository root first.
            return ProbeUpwardMatching(startDirectory, dir =>
                       File.Exists(Path.Combine(dir, "OTPSoftware.sln")) &&
                       File.Exists(Path.Combine(dir, "config", "settings.json")))
                   ?? ProbeUpwardMatching(startDirectory, dir => File.Exists(Path.Combine(dir, "config", "settings.json")))
                   ?? ProbeUpwardMatching(startDirectory, dir => File.Exists(Path.Combine(dir, "OTPSoftware.sln")));
        }

        // Deployed / published folder (e.g. publish\OTPSoftware.App.exe): prefer local config/settings.json first.
        return ProbeUpwardMatching(startDirectory, dir => File.Exists(Path.Combine(dir, "config", "settings.json")))
               ?? ProbeUpwardMatching(startDirectory, dir => File.Exists(Path.Combine(dir, "OTPSoftware.sln")));
    }

    private static string? ProbeUpwardMatching(string startDirectory, Func<string, bool> predicate)
    {
        var dir = new DirectoryInfo(startDirectory);
        for (int depth = 0; depth < 8 && dir is not null; depth++, dir = dir.Parent)
        {
            if (predicate(dir.FullName))
            {
                return dir.FullName;
            }
        }
        return null;
    }

    public static (string InitialLogFile, string InitialLogFile2, string AppRootDir) ParseCliArguments(string[]? args)
    {
        string logFile1 = string.Empty;
        string logFile2 = string.Empty;
        string appRootDir = string.Empty;

        if (args is null || args.Length == 0)
            return (logFile1, logFile2, appRootDir);

        var positional = new List<string>();

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (string.IsNullOrWhiteSpace(arg)) continue;

            if (!IsSwitchToken(arg))
            {
                positional.Add(arg);
                continue;
            }

            string switchBody = arg.TrimStart('-', '/');
            if (switchBody.Length == 0) continue;

            int sepIndex = switchBody.IndexOfAny(['=', ':']);
            string name = sepIndex >= 0 ? switchBody[..sepIndex] : switchBody;
            string? inlineValue = sepIndex >= 0 ? switchBody[(sepIndex + 1)..] : null;

            if (IsMatchingFlag(name, "InitialLogFile", "LogFile"))
            {
                if (TryResolveSwitchValue(args, ref i, inlineValue, out string value))
                    logFile1 = value;
            }
            else if (IsMatchingFlag(name, "InitialLogFile2", "LogFile2"))
            {
                if (TryResolveSwitchValue(args, ref i, inlineValue, out string value))
                    logFile2 = value;
            }
            else if (IsMatchingFlag(name, "AppRootDir", "RootDir"))
            {
                if (TryResolveSwitchValue(args, ref i, inlineValue, out string value))
                    appRootDir = value;
            }
        }

        if (string.IsNullOrEmpty(logFile1) && positional.Count >= 1)
            logFile1 = positional[0];
        if (string.IsNullOrEmpty(logFile2) && positional.Count >= 2)
            logFile2 = positional[1];
        if (string.IsNullOrEmpty(appRootDir) && positional.Count >= 3)
            appRootDir = positional[2];

        return (logFile1, logFile2, appRootDir);
    }

    private static bool IsSwitchToken(string token) =>
        token.StartsWith('-') || token.StartsWith('/');

    private static bool IsMatchingFlag(string name, string longName, string shortName) =>
        string.Equals(name, longName, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(name, shortName, StringComparison.OrdinalIgnoreCase);

    private static bool TryResolveSwitchValue(string[] args, ref int index, string? inlineValue, out string value)
    {
        if (inlineValue is not null)
        {
            value = inlineValue;
            return true;
        }

        if (index + 1 < args.Length && args[index + 1] is { } next && !IsSwitchToken(next))
        {
            index++;
            value = next;
            return true;
        }

        value = string.Empty;
        return false;
    }
}
