using System.Buffers;
using System.Globalization;
using System.Text;
using OTPSoftware.Core.Helpers;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;

namespace OTPSoftware.Core.Services;

/// <summary>
/// Exports unit inspection data to UTF-8 CSV and resolves production shift windows.
/// Neutralizes spreadsheet formula injection risks according to OWASP guidelines.
/// </summary>
public sealed class ExportService : IExportService
{
    private static readonly UTF8Encoding Utf8WithBom = new(encoderShouldEmitUTF8Identifier: true);
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private const int FileStreamBufferSize = 65536;
    private const int CsvFlushThresholdChars = 32768;

    private static bool IsIgnorableLeadingChar(char c) =>
        char.IsWhiteSpace(c) ||
        char.IsControl(c) ||
        CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.Format;

    private static bool IsLeadingFormulaTrigger(char c) =>
        c is '=' or '+' or '-' or '@' or '|' or '\t' or '\r' or '\n';

    private static bool IsMultilineFormulaTrigger(char c) =>
        c is '=' or '+' or '-' or '@' or '|';

    public string ConvertToSafeCsvText(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return text ?? string.Empty;

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (IsLeadingFormulaTrigger(c))
            {
                return "'" + text;
            }

            if (!IsIgnorableLeadingChar(c))
            {
                break;
            }
        }

        if (text[0] != '\'' && text.AsSpan().IndexOfAny('\r', '\n') >= 0)
        {
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] is '\r' or '\n')
                {
                    int j = i + 1;
                    while (j < text.Length && text[j] is not ('\r' or '\n') && IsIgnorableLeadingChar(text[j]))
                    {
                        j++;
                    }

                    if (j < text.Length && IsMultilineFormulaTrigger(text[j]))
                    {
                        return "'" + text;
                    }
                }
            }
        }

        return text;
    }

    private static void AppendEscapedCsv(StringBuilder sb, string? value)
    {
        sb.Append('"');
        if (!string.IsNullOrEmpty(value))
        {
            int quoteIdx = value.IndexOf('"');
            if (quoteIdx < 0)
            {
                sb.Append(value);
            }
            else
            {
                int start = 0;
                while (quoteIdx >= 0)
                {
                    sb.Append(value, start, quoteIdx - start);
                    sb.Append("\"\"");
                    start = quoteIdx + 1;
                    quoteIdx = value.IndexOf('"', start);
                }

                if (start < value.Length)
                {
                    sb.Append(value, start, value.Length - start);
                }
            }
        }
        sb.Append('"');
    }

    private static string CreateTempSiblingPath(string targetPath)
    {
        string fileName = Path.GetFileName(targetPath);
        string? dir = Path.GetDirectoryName(targetPath);
        string tempName = $".{fileName}.{Guid.NewGuid():N}.tmp";
        return string.IsNullOrEmpty(dir) ? tempName : Path.Combine(dir, tempName);
    }

    private static void CleanupTempFile(string tempPath)
    {
        try
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    private sealed class MachinePmntComparer : IEqualityComparer<(string Machine, string Pmnt)>
    {
        internal static readonly MachinePmntComparer Instance = new();

        public bool Equals((string Machine, string Pmnt) x, (string Machine, string Pmnt) y) =>
            string.Equals(x.Machine, y.Machine, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(x.Pmnt, y.Pmnt, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Machine, string Pmnt) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Machine),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Pmnt));
    }

    private static void PopulateUnitRunCounts(IReadOnlyList<UnitRecord> units, int[] runIndices, int[] totalRuns)
    {
        int count = units.Count;
        Array.Clear(runIndices, 0, count);
        Array.Clear(totalRuns, 0, count);

        var counters = new Dictionary<(string Machine, string Pmnt), int>(MachinePmntComparer.Instance);

        for (int i = 0; i < count; i++)
        {
            var u = units[i];
            if (u is null)
                continue;

            if (u.PassCount > 0)
            {
                runIndices[i] = u.PassCount;
                totalRuns[i] = Math.Max(u.PassCount, u.TotalRuns);
                continue;
            }

            if (string.IsNullOrEmpty(u.Pmnt))
            {
                runIndices[i] = 1;
                totalRuns[i] = Math.Max(1, u.TotalRuns);
                continue;
            }

            string machine = !string.IsNullOrEmpty(u.Source) ? u.Source : "MMAPI120";
            var key = (machine, u.Pmnt);
            counters.TryGetValue(key, out int run);
            counters[key] = ++run;
            runIndices[i] = run;
        }

        for (int i = 0; i < count; i++)
        {
            var u = units[i];
            if (u is null || u.PassCount > 0 || string.IsNullOrEmpty(u.Pmnt))
                continue;

            string machine = !string.IsNullOrEmpty(u.Source) ? u.Source : "MMAPI120";
            int countedTotal = counters[(machine, u.Pmnt)];
            totalRuns[i] = Math.Max(runIndices[i], Math.Max(u.TotalRuns, countedTotal));
        }
    }

    private string FormatTaktTimeCell(double? aoiTaktTime, double? otpTotalTimeMs)
    {
        if (aoiTaktTime is { } tt && double.IsFinite(tt))
        {
            if (otpTotalTimeMs is { } ms && double.IsFinite(ms))
            {
                return ConvertToSafeCsvText(
                    $"{tt.ToString("0.##", CultureInfo.InvariantCulture)}s / {ms.ToString("0", CultureInfo.InvariantCulture)}ms");
            }

            return ConvertToSafeCsvText($"{tt.ToString("0.##", CultureInfo.InvariantCulture)}s");
        }

        if (otpTotalTimeMs is { } msOnly && double.IsFinite(msOnly))
        {
            return ConvertToSafeCsvText($"{msOnly.ToString("0", CultureInfo.InvariantCulture)}ms");
        }

        return string.Empty;
    }

    private static void AppendCsvHeader(StringBuilder sb, bool includeMachine, bool includeAoiColumns)
    {
        if (includeMachine)
        {
            sb.Append("\"Machine\",");
        }

        sb.Append("\"Timestamp\",\"PMNT\",\"RunIndex\",\"TotalRuns\",\"PanelName\",\"BluName\",\"Status\"");

        if (includeAoiColumns)
        {
            sb.Append(",\"AoiWorkStation\",\"AoiResult\",\"AoiDefectCode\",\"AoiDefectGrade\",\"TaktTime\"");
        }

        sb.AppendLine();
    }

    private void AppendUnitCsvLine(
        StringBuilder sb,
        UnitRecord unit,
        int computedRunIndex,
        int computedTotalRuns,
        bool includeMachine,
        bool includeAoiColumns)
    {
        int runIndex = Math.Max(1, unit.PassCount > 0 ? unit.PassCount : computedRunIndex);
        int candidateTotal = Math.Max(
            unit.TotalRuns,
            computedTotalRuns > 0 ? computedTotalRuns : runIndex);
        int total = Math.Max(runIndex, candidateTotal);

        if (includeMachine)
        {
            string machine = !string.IsNullOrEmpty(unit.Source) ? unit.Source : "MMAPI120";
            AppendEscapedCsv(sb, ConvertToSafeCsvText(machine));
            sb.Append(',');
        }

        if (unit.Timestamp.HasValue)
        {
            sb.Append(CultureInfo.InvariantCulture, $"\"{unit.Timestamp.Value:yyyy-MM-dd HH:mm:ss}\",");
        }
        else
        {
            sb.Append("\"\",");
        }

        AppendEscapedCsv(sb, ConvertToSafeCsvText(unit.Pmnt));
        sb.Append(',');

        sb.Append(CultureInfo.InvariantCulture, $"\"{runIndex}\",\"{total}\",");

        AppendEscapedCsv(sb, ConvertToSafeCsvText(unit.PanelName));
        sb.Append(',');

        AppendEscapedCsv(sb, ConvertToSafeCsvText(unit.BluName));
        sb.Append(',');

        string statusStr = unit.IsNg
            ? "NG: " + string.Join(" | ", unit.Errors)
            : "OK";
        AppendEscapedCsv(sb, ConvertToSafeCsvText(statusStr));

        if (includeAoiColumns)
        {
            sb.Append(',');
            AppendEscapedCsv(sb, ConvertToSafeCsvText(unit.AoiWorkStation));
            sb.Append(',');
            AppendEscapedCsv(sb, ConvertToSafeCsvText(unit.AoiResult));
            sb.Append(',');
            AppendEscapedCsv(sb, ConvertToSafeCsvText(unit.AoiDefectCode));
            sb.Append(',');
            AppendEscapedCsv(sb, ConvertToSafeCsvText(unit.AoiDefectGrade));
            sb.Append(',');
            AppendEscapedCsv(sb, FormatTaktTimeCell(unit.AoiTaktTime, unit.OtpTotalTimeMs));
        }

        sb.AppendLine();
    }

    private static async ValueTask FlushBuilderAsync(
        StreamWriter writer,
        StringBuilder sb,
        CancellationToken cancellationToken)
    {
        if (sb.Length == 0)
            return;

        foreach (ReadOnlyMemory<char> chunk in sb.GetChunks())
        {
            await writer.WriteAsync(chunk, cancellationToken).ConfigureAwait(false);
        }

        sb.Clear();
    }

    public Task ExportUnitDataAsync(
        IReadOnlyList<UnitRecord> units,
        string path,
        bool append = false,
        bool includeMachine = false,
        CancellationToken cancellationToken = default) =>
        ExportUnitDataAsync(units, path, append, includeMachine, includeAoiColumns: false, cancellationToken);

    public async Task ExportUnitDataAsync(
        IReadOnlyList<UnitRecord> units,
        string path,
        bool append,
        bool includeMachine,
        bool includeAoiColumns,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        if (units == null || units.Count == 0)
            return;

        cancellationToken.ThrowIfCancellationRequested();

        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string writePath = append ? path : CreateTempSiblingPath(path);
        int count = units.Count;
        int[] computedRuns = ArrayPool<int>.Shared.Rent(count);
        int[] computedTotals = ArrayPool<int>.Shared.Rent(count);

        try
        {
            PopulateUnitRunCounts(units, computedRuns, computedTotals);

            var fs = await FileIoRetryHelper.ExecuteWithSharingRetryAsync(
                () => new FileStream(
                    writePath,
                    append ? FileMode.Append : FileMode.Create,
                    FileAccess.Write,
                    FileShare.ReadWrite | FileShare.Delete,
                    bufferSize: FileStreamBufferSize,
                    useAsync: true),
                cancellationToken: cancellationToken).ConfigureAwait(false);

            await using (fs.ConfigureAwait(false))
            {
                bool writeHeader = !append || fs.Length == 0;
                Encoding encoding = writeHeader ? Utf8WithBom : Utf8NoBom;

                var writer = new StreamWriter(fs, encoding, bufferSize: FileStreamBufferSize, leaveOpen: true);
                await using (writer.ConfigureAwait(false))
                {
                    var sb = new StringBuilder(capacity: Math.Min(CsvFlushThresholdChars + 4096, Math.Max(4096, count * 128)));

                    if (writeHeader)
                    {
                        AppendCsvHeader(sb, includeMachine, includeAoiColumns);
                    }

                    for (int i = 0; i < count; i++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var unit = units[i];
                        if (unit == null) continue;

                        AppendUnitCsvLine(sb, unit, computedRuns[i], computedTotals[i], includeMachine, includeAoiColumns);

                        if (sb.Length >= CsvFlushThresholdChars)
                        {
                            await FlushBuilderAsync(writer, sb, cancellationToken).ConfigureAwait(false);
                        }
                    }

                    await FlushBuilderAsync(writer, sb, cancellationToken).ConfigureAwait(false);
                    await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            if (!append)
            {
                FileIoRetryHelper.MoveFileWithRetry(writePath, path, overwrite: true, cancellationToken: cancellationToken);
            }
        }
        catch
        {
            if (!append)
            {
                CleanupTempFile(writePath);
            }
            throw;
        }
        finally
        {
            ArrayPool<int>.Shared.Return(computedRuns);
            ArrayPool<int>.Shared.Return(computedTotals);
        }
    }

    public static IReadOnlyList<ContainmentPanelRecord> BuildContainmentPanels(IReadOnlyList<UnitRecord> units)
    {
        if (units is null || units.Count == 0)
            return [];

        var ordered = new List<ContainmentAccumulator>();
        var byPanel = new Dictionary<string, ContainmentAccumulator>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < units.Count; i++)
        {
            UnitRecord? u = units[i];
            if (u is null || string.IsNullOrWhiteSpace(u.PanelName))
                continue;

            string panelKey = u.PanelName.Trim();
            if (!byPanel.TryGetValue(panelKey, out ContainmentAccumulator? acc))
            {
                acc = new ContainmentAccumulator(panelKey);
                byPanel[panelKey] = acc;
                ordered.Add(acc);
            }

            acc.AddRun(u, i);
        }

        if (ordered.Count == 0)
            return [];

        var result = new ContainmentPanelRecord[ordered.Count];
        for (int i = 0; i < ordered.Count; i++)
        {
            result[i] = ordered[i].ToRecord();
        }
        return result;
    }

    public static string BuildContainmentPanelsClipboardText(
        IReadOnlyList<UnitRecord> units,
        out int uniquePanelCount)
    {
        uniquePanelCount = 0;
        if (units is null || units.Count == 0)
            return string.Empty;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sb = new StringBuilder();
        for (int i = 0; i < units.Count; i++)
        {
            UnitRecord? u = units[i];
            if (u is null || string.IsNullOrWhiteSpace(u.PanelName))
                continue;

            string panel = u.PanelName.Trim();
            if (!seen.Add(panel))
                continue;

            if (uniquePanelCount > 0)
            {
                sb.AppendLine();
            }
            sb.Append(panel);
            uniquePanelCount++;
        }

        return sb.ToString();
    }

    public async Task ExportContainmentPanelsCsvAsync(
        IReadOnlyList<UnitRecord> units,
        string path,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (SecurityPathValidator.HasUnsafePathChars(path) ||
            SecurityPathValidator.ContainsRelativeTraversalSegment(path) ||
            SecurityPathValidator.IsDeviceNamespacePrefix(path) ||
            path.IndexOf(':', 2) >= 0)
        {
            throw new ArgumentException("Unsafe containment export path.", nameof(path));
        }

        if (units is null || units.Count == 0)
            return;

        IReadOnlyList<ContainmentPanelRecord> panels = BuildContainmentPanels(units);
        if (panels.Count == 0)
            return;

        cancellationToken.ThrowIfCancellationRequested();

        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string tempPath = CreateTempSiblingPath(path);
        try
        {
            var fs = await FileIoRetryHelper.ExecuteWithSharingRetryAsync(
                () => new FileStream(
                    tempPath,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.ReadWrite | FileShare.Delete,
                    bufferSize: FileStreamBufferSize,
                    useAsync: true),
                cancellationToken: cancellationToken).ConfigureAwait(false);

            await using (fs.ConfigureAwait(false))
            {
                var writer = new StreamWriter(fs, Utf8WithBom, bufferSize: FileStreamBufferSize, leaveOpen: true);
                await using (writer.ConfigureAwait(false))
                {
                    var sb = new StringBuilder(1024);
                    sb.AppendLine("\"PanelName\",\"BluName\",\"Machines\",\"Pmnts\",\"RunCount\",\"FirstSeen\",\"LastSeen\",\"LotResult\",\"Errors\",\"AoiResult\",\"AoiDefectCode\"");

                    foreach (ContainmentPanelRecord panel in panels)
                    {
                        AppendEscapedCsv(sb, ConvertToSafeCsvText(panel.PanelName));
                        sb.Append(',');
                        AppendEscapedCsv(sb, ConvertToSafeCsvText(panel.BluName));
                        sb.Append(',');
                        AppendEscapedCsv(sb, ConvertToSafeCsvText(panel.Machines));
                        sb.Append(',');
                        AppendEscapedCsv(sb, ConvertToSafeCsvText(panel.Pmnts));
                        sb.Append(',');
                        AppendEscapedCsv(sb, panel.RunCount.ToString(CultureInfo.InvariantCulture));
                        sb.Append(',');
                        AppendEscapedCsv(sb, panel.FirstSeen?.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) ?? string.Empty);
                        sb.Append(',');
                        AppendEscapedCsv(sb, panel.LastSeen?.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) ?? string.Empty);
                        sb.Append(',');
                        AppendEscapedCsv(sb, ConvertToSafeCsvText(panel.ResultSummary));
                        sb.Append(',');
                        AppendEscapedCsv(sb, ConvertToSafeCsvText(panel.Errors));
                        sb.Append(',');
                        AppendEscapedCsv(sb, ConvertToSafeCsvText(panel.AoiResult));
                        sb.Append(',');
                        AppendEscapedCsv(sb, ConvertToSafeCsvText(panel.AoiDefectCode));
                        sb.AppendLine();

                        if (sb.Length >= CsvFlushThresholdChars)
                        {
                            await FlushBuilderAsync(writer, sb, cancellationToken).ConfigureAwait(false);
                        }
                    }

                    await FlushBuilderAsync(writer, sb, cancellationToken).ConfigureAwait(false);
                    await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            FileIoRetryHelper.MoveFileWithRetry(tempPath, path, overwrite: true, cancellationToken: cancellationToken);
        }
        catch
        {
            CleanupTempFile(tempPath);
            throw;
        }
    }

    private sealed class ContainmentAccumulator(string panelName)
    {
        private readonly string _panelName = panelName;
        private readonly List<string> _machines = [];
        private readonly HashSet<string> _machineSet = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _pmnts = [];
        private readonly HashSet<string> _pmntSet = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _errors = [];
        private readonly HashSet<string> _errorSet = new(StringComparer.OrdinalIgnoreCase);
        private int _runCount;
        private DateTime? _firstSeen;
        private DateTime? _lastSeen;
        private bool _anyNg;
        private bool _anyOk;
        private long _latestOrderTicks = long.MinValue;
        private int _latestOrderIdx = -1;
        private bool _latestNg;
        private string _bluName = string.Empty;
        private string _aoiResult = string.Empty;
        private string _aoiDefectCode = string.Empty;

        public void AddRun(UnitRecord u, int sequenceIndex)
        {
            _runCount++;

            if (!string.IsNullOrWhiteSpace(u.Source))
            {
                string src = u.Source.Trim();
                if (_machineSet.Add(src))
                    _machines.Add(src);
            }

            if (!string.IsNullOrWhiteSpace(u.Pmnt))
            {
                string pmnt = u.Pmnt.Trim();
                if (_pmntSet.Add(pmnt))
                    _pmnts.Add(pmnt);
            }

            bool isNg = u.IsNg;
            if (isNg) _anyNg = true;
            else _anyOk = true;

            if (u.Errors is { Count: > 0 })
            {
                for (int i = 0; i < u.Errors.Count; i++)
                {
                    string err = u.Errors[i];
                    if (!string.IsNullOrWhiteSpace(err) && _errorSet.Add(err.Trim()))
                        _errors.Add(err.Trim());
                }
            }

            if (u.Timestamp is { } ts)
            {
                if (_firstSeen is null || ts < _firstSeen.Value)
                    _firstSeen = ts;
                if (_lastSeen is null || ts > _lastSeen.Value)
                    _lastSeen = ts;
            }

            long orderTicks = u.Timestamp?.Ticks ?? long.MinValue;
            if (orderTicks > _latestOrderTicks || (orderTicks == _latestOrderTicks && sequenceIndex > _latestOrderIdx))
            {
                _latestOrderTicks = orderTicks;
                _latestOrderIdx = sequenceIndex;
                _latestNg = isNg;

                if (!string.IsNullOrWhiteSpace(u.BluName))
                    _bluName = u.BluName.Trim();
                if (!string.IsNullOrWhiteSpace(u.AoiResult))
                    _aoiResult = u.AoiResult.Trim();
                if (!string.IsNullOrWhiteSpace(u.AoiDefectCode))
                    _aoiDefectCode = u.AoiDefectCode.Trim();
            }
            else
            {
                if (string.IsNullOrEmpty(_bluName) && !string.IsNullOrWhiteSpace(u.BluName))
                    _bluName = u.BluName.Trim();
                if (string.IsNullOrEmpty(_aoiResult) && !string.IsNullOrWhiteSpace(u.AoiResult))
                    _aoiResult = u.AoiResult.Trim();
                if (string.IsNullOrEmpty(_aoiDefectCode) && !string.IsNullOrWhiteSpace(u.AoiDefectCode))
                    _aoiDefectCode = u.AoiDefectCode.Trim();
            }
        }

        public ContainmentPanelRecord ToRecord()
        {
            string resultSummary = _anyNg
                ? (_anyOk ? (_latestNg ? "OK -> NG" : "NG -> OK") : "NG")
                : "OK";

            return new ContainmentPanelRecord
            {
                PanelName = _panelName,
                BluName = _bluName,
                Machines = string.Join(", ", _machines),
                Pmnts = string.Join(", ", _pmnts),
                RunCount = _runCount,
                FirstSeen = _firstSeen,
                LastSeen = _lastSeen,
                AnyNg = _anyNg,
                LatestNg = _latestNg,
                ResultSummary = resultSummary,
                Errors = string.Join(" | ", _errors),
                AoiResult = _aoiResult,
                AoiDefectCode = _aoiDefectCode
            };
        }
    }

    public ShiftWindow GetShiftWindow(
        DateTime referenceTime,
        bool completedShift = false) =>
        GetShiftWindow(referenceTime, 8, 30, 20, 30, completedShift);

    public ShiftWindow GetShiftWindow(
        DateTime referenceTime,
        int dayStartHour,
        int nightStartHour,
        bool completedShift = false) =>
        GetShiftWindow(referenceTime, dayStartHour, 0, nightStartHour, 0, completedShift);

    public ShiftWindow GetShiftWindow(
        DateTime referenceTime,
        int dayStartHour,
        int dayStartMinute,
        int nightStartHour,
        int nightStartMinute,
        bool completedShift = false)
    {
        bool validTimes =
            dayStartHour is >= 0 and <= 23 &&
            dayStartMinute is >= 0 and <= 59 &&
            nightStartHour is >= 0 and <= 23 &&
            nightStartMinute is >= 0 and <= 59;

        var dayStartOffset = validTimes ? new TimeSpan(dayStartHour, dayStartMinute, 0) : default;
        var nightStartOffset = validTimes ? new TimeSpan(nightStartHour, nightStartMinute, 0) : default;

        if (!validTimes || dayStartOffset >= nightStartOffset)
        {
            dayStartHour = 8;
            dayStartMinute = 30;
            nightStartHour = 20;
            nightStartMinute = 30;
            dayStartOffset = new TimeSpan(8, 30, 0);
            nightStartOffset = new TimeSpan(20, 30, 0);
        }

        var timeOfDay = referenceTime.TimeOfDay;

        string shiftName;
        DateTime startTime;
        DateTime endTime;

        if (timeOfDay >= dayStartOffset && timeOfDay < nightStartOffset)
        {
            shiftName = "DAY";
            startTime = referenceTime.Date + dayStartOffset;
            endTime = (referenceTime.Date + nightStartOffset).AddTicks(-1);
        }
        else if (timeOfDay >= nightStartOffset)
        {
            shiftName = "NIGHT";
            startTime = referenceTime.Date + nightStartOffset;
            endTime = (referenceTime.Date.AddDays(1) + dayStartOffset).AddTicks(-1);
        }
        else
        {
            shiftName = "NIGHT";
            startTime = referenceTime.Date.AddDays(-1) + nightStartOffset;
            endTime = (referenceTime.Date + dayStartOffset).AddTicks(-1);
        }

        if (completedShift)
        {
            return GetShiftWindow(
                startTime.AddSeconds(-1),
                dayStartHour,
                dayStartMinute,
                nightStartHour,
                nightStartMinute,
                completedShift: false);
        }

        string shiftDate = startTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        string shiftKey = $"{shiftDate}_{shiftName}";
        return new ShiftWindow(shiftName, shiftDate, shiftKey, startTime, endTime);
    }
}
