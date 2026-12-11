using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;

namespace OTPSoftware.App.Services;

/// <summary>
/// Thread-safe error and diagnostic logger writing to logs/gui-error.log under the application root directory.
/// </summary>
public sealed class ErrorLoggerService
{
    private static readonly ConcurrentDictionary<string, Lock> PathLocks = new(StringComparer.OrdinalIgnoreCase);

    public static ErrorLoggerService Default { get; set; } = new(App.ResolveAppRootDir());

    public ErrorLoggerService(string? appRootDir = null)
    {
        AppRootDir = string.IsNullOrWhiteSpace(appRootDir)
            ? App.ResolveAppRootDir()
            : appRootDir;
    }

    public string AppRootDir
    {
        get => field;
        set => field = string.IsNullOrWhiteSpace(value) ? App.ResolveAppRootDir() : value;
    } = string.Empty;

    public string LogDirectory => Path.Combine(AppRootDir, "logs");

    public string LogFilePath => Path.Combine(LogDirectory, "gui-error.log");

    public void LogError(string message, Exception? exception = null)
    {
        string detail = exception?.ToString() ?? string.Empty;
        LogError(message, detail);
    }

    public void LogError(string message, string? detail)
    {
        try
        {
            string logPath = LogFilePath;
            string lockKey;
            try
            {
                lockKey = Path.GetFullPath(logPath);
            }
            catch
            {
                lockKey = logPath;
            }

            var pathLock = PathLocks.GetOrAdd(lockKey, static _ => new Lock());
            lock (pathLock)
            {
                string logDir = Path.GetDirectoryName(logPath) ?? LogDirectory;
                if (!Directory.Exists(logDir))
                {
                    Directory.CreateDirectory(logDir);
                }

                string timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                string entry = string.IsNullOrWhiteSpace(detail)
                    ? $"[{timestamp}] {message}\r\n\r\n"
                    : $"[{timestamp}] {message}\r\n{detail}\r\n\r\n";

                try
                {
                    if (File.Exists(logPath) && new FileInfo(logPath).Length > 10 * 1024 * 1024)
                    {
                        string archivePath = Path.Combine(logDir, "gui-error.1.log");
                        File.Move(logPath, archivePath, overwrite: true);
                    }
                }
                catch (IOException)
                {
                    // Continue appending to the active log if the archive file is locked or rotation fails.
                }
                catch (UnauthorizedAccessException)
                {
                    // Continue appending to the active log if archive replacement is denied.
                }

                using var stream = new FileStream(
                    logPath,
                    FileMode.Append,
                    FileAccess.Write,
                    FileShare.ReadWrite | FileShare.Delete);
                using var writer = new StreamWriter(stream, Encoding.UTF8);
                writer.Write(entry);
            }
        }
        catch
        {
            // Swallow secondary logging failures (e.g. read-only directory) so UI never crashes on logging.
        }
    }

    public void LogException(Exception exception, string? context = null)
    {
        if (exception is null) return;
        string header = string.IsNullOrWhiteSpace(context)
            ? $"Unhandled exception: {exception.Message}"
            : $"{context}: {exception.Message}";
        LogError(header, exception.ToString());
    }

    public void LogDiagnostic(string message)
    {
        LogError($"[DIAG] {message}", string.Empty);
    }

    public IReadOnlyList<string> ReadRecentLines(int maxLines = 40)
    {
        if (maxLines <= 0)
            return [];

        try
        {
            string logPath = LogFilePath;
            if (!File.Exists(logPath))
                return [];

            const int MaxTailBytes = 32 * 1024;
            using var fs = new FileStream(
                logPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);

            long length = fs.Length;
            if (length <= 0)
                return [];

            bool truncatedStart = length > MaxTailBytes;
            int toRead = (int)Math.Min(length, MaxTailBytes);
            if (truncatedStart)
            {
                fs.Seek(-toRead, SeekOrigin.End);
            }

            byte[] buffer = new byte[toRead];
            int totalRead = 0;
            while (totalRead < toRead)
            {
                int n = fs.Read(buffer, totalRead, toRead - totalRead);
                if (n <= 0)
                    break;
                totalRead += n;
            }

            if (totalRead == 0)
                return [];

            int startIdx = 0;
            if (truncatedStart)
            {
                // Skip leading UTF-8 continuation bytes (10xxxxxx) when seeking mid-codepoint.
                while (startIdx < totalRead && startIdx < 4 && (buffer[startIdx] & 0xC0) == 0x80)
                {
                    startIdx++;
                }
            }

            string tailText = Encoding.UTF8.GetString(buffer, startIdx, totalRead - startIdx);
            string[] rawLines = tailText.Split(["\r\n", "\n", "\r"], StringSplitOptions.None);
            int firstLine = truncatedStart && rawLines.Length > 1 ? 1 : 0;

            var nonEmpty = new List<string>(Math.Min(maxLines, rawLines.Length));
            for (int i = firstLine; i < rawLines.Length; i++)
            {
                if (!string.IsNullOrWhiteSpace(rawLines[i]))
                {
                    nonEmpty.Add(rawLines[i]);
                }
            }

            if (nonEmpty.Count <= maxLines)
                return nonEmpty;

            return nonEmpty.GetRange(nonEmpty.Count - maxLines, maxLines);
        }
        catch
        {
            return [];
        }
    }

    public void HandleStartupError(string message, Exception? exception = null, bool showMessageBox = true)
    {
        LogError(message, exception);

        try
        {
            Console.Error.WriteLine($"[STARTUP ERROR] {message}");
            if (exception is not null)
            {
                Console.Error.WriteLine(exception.ToString());
            }
        }
        catch
        {
            // Ignore console redirect issues
        }

        if (!showMessageBox) return;

        try
        {
            string detail = exception is not null ? $"\n\nException Details:\n{exception}" : string.Empty;
            MessageBox.Show(
                $"{message}{detail}\n\nDetails have been logged to: logs\\gui-error.log",
                "OTP Log Monitor - Startup Error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        catch
        {
            // Ignore UI dialog errors if windowing subsystem is unavailable.
        }
    }
}
