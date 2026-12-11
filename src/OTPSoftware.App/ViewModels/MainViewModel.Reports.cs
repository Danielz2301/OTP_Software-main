namespace OTPSoftware.App.ViewModels;

using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using OTPSoftware.App.Interfaces;
using OTPSoftware.App.Services;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;
using OTPSoftware.Core.Services;

public sealed partial class MainViewModel
{
    private int ResolveShiftTargetUnits() => ResolveClampedShiftTargetMax();
    private int ResolveDailyTargetUnits() => (int)Math.Min(2_000_000L, ResolveShiftTargetUnits() * 2L);

    private int _isExportingReport;
    private int _autoReportQueued;
    private readonly SemaphoreSlim _autoReportGate = new(1, 1);
    private readonly HashSet<string> _completedAutoReportKeys = new(StringComparer.OrdinalIgnoreCase);
    private string? _lastCheckedEmptyShiftKey;

    internal async Task<bool> ExportReportAsync(string? targetFilePath = null)
    {
        if (_disposed || Interlocked.CompareExchange(ref _isExportingReport, 1, 0) != 0)
            return false;

        try
        {
            RaiseExportReportCanExecuteChanged();

            UnitRecord[] scopeSnapshot = await RunOnUiThreadAsync(
                () => DisplayState.ScopeUnits.ToArray(),
                CancellationToken.None).ConfigureAwait(true);

            if (scopeSnapshot.Length == 0)
            {
                await RunOnUiThreadAsync(
                    () => SetStatusLoc("Status_ReportNoData", "#F59E0B"),
                    CancellationToken.None).ConfigureAwait(true);
                return false;
            }

            ManualReportInput input = await RunOnUiThreadAsync(
                () => BuildManualReportInput(scopeSnapshot),
                CancellationToken.None).ConfigureAwait(true);

            string? chosenPath = targetFilePath;
            if (string.IsNullOrWhiteSpace(chosenPath))
            {
                string defaultDir = _shiftReportService.ResolveReportDirectory(
                    AppRootDir,
                    _tuning.AutoReportDirectory,
                    out _);

                chosenPath = await RunOnUiThreadAsync(
                    () => _dialogService.ShowSaveFileDialog(
                        _localization.Get("Report_DialogTitle"),
                        _localization.Get("Report_DialogFilter"),
                        ".html",
                        input.ReportKey,
                        initialDirectory: Directory.Exists(defaultDir) ? defaultDir : null),
                    CancellationToken.None).ConfigureAwait(true);

                if (string.IsNullOrWhiteSpace(chosenPath))
                    return false;
            }

            CancellationToken shutdownToken = TryCaptureShutdownToken();
            await RunOnUiThreadAsync(
                () => SetStatusLoc("Status_ReportGenerating", "#38BDF8"),
                shutdownToken).ConfigureAwait(true);

            ShiftReportSummary summary = await Task.Run(async () =>
            {
                var built = _shiftReportService.BuildReportSummary(input.Request);
                await _shiftReportService.SaveSingleReportFileAsync(
                    built,
                    chosenPath,
                    input.LanguageCode,
                    shutdownToken).ConfigureAwait(false);
                return built;
            }, shutdownToken).ConfigureAwait(true);

            await RunOnUiThreadAsync(
                () => SetStatusLoc(
                    "Status_ReportSavedFormat",
                    "#10B981",
                    Path.GetFileName(chosenPath),
                    summary.Kpi.TotalScope),
                CancellationToken.None).ConfigureAwait(true);

            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            _errorLogger.LogException(ex, "MainViewModel.ExportReportAsync");
            await RunOnUiThreadSafeAsync(
                () => SetStatusLoc("Status_ReportErrorFormat", "#EF4444", ex.Message)).ConfigureAwait(false);
            return false;
        }
        finally
        {
            Interlocked.Exchange(ref _isExportingReport, 0);
            RaiseExportReportCanExecuteChanged();
        }
    }

    internal async Task<int> TryAutoGenerateCompletedReportsAsync(CancellationToken ct = default)
    {
        if (_disposed || !_tuning.AutoReportEnabled || ct.IsCancellationRequested)
            return 0;

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, TryCaptureShutdownToken());
        CancellationToken effectiveCt = linkedCts.Token;

        await _autoReportGate.WaitAsync(effectiveCt).ConfigureAwait(false);
        try
        {
            if (_disposed || !_tuning.AutoReportEnabled || effectiveCt.IsCancellationRequested)
                return 0;

            AutoReportSnapshot snapshot = await RunOnUiThreadAsync(
                CaptureAutoReportSnapshot,
                effectiveCt).ConfigureAwait(false);

            string reportDir = _shiftReportService.ResolveReportDirectory(
                snapshot.AppRootDir,
                snapshot.ConfiguredDirectory,
                out bool redirected);

            if (redirected)
            {
                _errorLogger.LogDiagnostic(
                    $"Redirected automatic reports directory outside unsafe/unwritable path to '{reportDir}'.");
            }

            var periodsToBuild = new List<AutoPeriodCandidate>(snapshot.Candidates.Count);
            foreach (AutoPeriodCandidate candidate in snapshot.Candidates)
            {
                bool alreadyRecorded;
                lock (_completedAutoReportKeys)
                {
                    alreadyRecorded = _completedAutoReportKeys.Contains(candidate.ReportKey);
                }

                if (alreadyRecorded)
                    continue;

                string expectedHtml = Path.Combine(reportDir, $"{candidate.ReportKey}.html");
                string expectedCsv = Path.Combine(reportDir, $"{candidate.ReportKey}.csv");
                if (File.Exists(expectedHtml) && File.Exists(expectedCsv))
                {
                    lock (_completedAutoReportKeys)
                    {
                        _completedAutoReportKeys.Add(candidate.ReportKey);
                    }
                    continue;
                }

                periodsToBuild.Add(candidate);
            }

            if (periodsToBuild.Count == 0)
                return 0;

            // Only backfill from SQLite when RAM window doesn't cover the earliest required period.
            DateTime earliestStart = periodsToBuild.Min(p => p.WindowStart);
            DateTime latestEnd = periodsToBuild.Max(p => p.WindowEnd);
            IReadOnlyList<UnitRecord>? backfilledUnits = null;

            bool needsBackfill = _historyStore is not null &&
                (snapshot.RamEvicted ||
                 (snapshot.LoadedWindowStart.HasValue && earliestStart < snapshot.LoadedWindowStart.Value));

            if (needsBackfill)
            {
                backfilledUnits = await LoadBackfilledUnitsAsync(
                    snapshot.RamUnits,
                    earliestStart,
                    latestEnd,
                    effectiveCt).ConfigureAwait(false);
            }

            IReadOnlyList<UnitRecord> sourceUnits = backfilledUnits ?? snapshot.RamUnits;
            int generatedCount = 0;
            string? lastGeneratedKey = null;
            string? lastGeneratedPath = null;

            await Task.Run(async () =>
            {
                foreach (AutoPeriodCandidate candidate in periodsToBuild)
                {
                    effectiveCt.ThrowIfCancellationRequested();

                    IReadOnlyList<UnitRecord> periodUnits = SliceUnitsForWindow(
                        sourceUnits,
                        candidate.WindowStart,
                        candidate.WindowEnd);

                    if (periodUnits.Count == 0)
                        continue;

                    var request = new ShiftReportRequest
                    {
                        PeriodKind = candidate.PeriodKind,
                        Title = candidate.Title,
                        ReportKey = candidate.ReportKey,
                        ShiftName = candidate.ShiftName,
                        ProductionDate = candidate.ProductionDate,
                        WindowStart = candidate.WindowStart,
                        WindowEnd = candidate.WindowEnd,
                        GeneratedAtLocal = snapshot.LocalNow,
                        Units = periodUnits,
                        MesRecords = snapshot.MesRecords,
                        DayShiftStartHour = snapshot.DayStart.Hours,
                        DayShiftStartMinute = snapshot.DayStart.Minutes,
                        NightShiftStartHour = snapshot.NightStart.Hours,
                        NightShiftStartMinute = snapshot.NightStart.Minutes,
                        ConsecutiveNgThreshold = snapshot.ConsecutiveNgThreshold,
                        ShiftTarget = candidate.ShiftTarget,
                        SpcParameters = ChartViewModel.DefaultSpcParameters,
                        FilterSummary = "All"
                    };

                    ShiftReportSummary summary = _shiftReportService.BuildReportSummary(request);
                    ShiftReportSaveResult saved = await _shiftReportService.SaveReportAsync(
                        summary,
                        reportDir,
                        candidate.ReportKey,
                        writeHtml: true,
                        writeCsv: true,
                        languageCode: snapshot.LanguageCode,
                        ct: effectiveCt).ConfigureAwait(false);

                    lock (_completedAutoReportKeys)
                    {
                        _completedAutoReportKeys.Add(candidate.ReportKey);
                    }

                    generatedCount++;
                    lastGeneratedKey = candidate.ReportKey;
                    lastGeneratedPath = saved.HtmlPath ?? saved.CsvPath;
                }
            }, effectiveCt).ConfigureAwait(false);

            if (generatedCount == 0)
            {
                Volatile.Write(ref _lastCheckedEmptyShiftKey, snapshot.PrimaryShiftKey);
                return 0;
            }

            Volatile.Write(ref _lastCheckedEmptyShiftKey, null);
            _errorLogger.LogDiagnostic($"Auto-generated {generatedCount} report bundle(s); latest='{lastGeneratedKey}' path='{lastGeneratedPath}'.");

            if (!_rtHadProblem && lastGeneratedKey is not null && lastGeneratedPath is not null)
            {
                await RunOnUiThreadSafeAsync(() =>
                    SetStatusLoc(
                        "Status_AutoReportSavedFormat",
                        "#10B981",
                        lastGeneratedKey,
                        Path.GetFileName(lastGeneratedPath))).ConfigureAwait(false);
            }

            return generatedCount;
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
        catch (Exception ex)
        {
            _errorLogger.LogException(ex, "MainViewModel.TryAutoGenerateCompletedReportsAsync");
            return 0;
        }
        finally
        {
            _autoReportGate.Release();
        }
    }

    internal void QueueAutoReportCheckIfNeeded(bool hasNewUnits = false)
    {
        if (_disposed || !_tuning.AutoReportEnabled)
            return;

        DateTime localNow = _timeProvider.GetLocalNow().DateTime;
        (TimeSpan dayStart, TimeSpan nightStart) = GetConfiguredShiftBoundaries();
        ShiftWindow completed = _exportService.GetShiftWindow(
            localNow,
            dayStart.Hours,
            dayStart.Minutes,
            nightStart.Hours,
            nightStart.Minutes,
            completedShift: true);

        bool needDaily = string.Equals(completed.ShiftName, "NIGHT", StringComparison.OrdinalIgnoreCase);
        string dailyKey = $"{completed.ShiftDate}_DAILY";

        bool alreadyDone;
        lock (_completedAutoReportKeys)
        {
            bool shiftDone = _completedAutoReportKeys.Contains(completed.ShiftKey);
            bool dailyDone = !needDaily || _completedAutoReportKeys.Contains(dailyKey);
            alreadyDone = shiftDone && dailyDone;
        }

        if (alreadyDone)
            return;

        string? emptyKey = Volatile.Read(ref _lastCheckedEmptyShiftKey);
        if (!hasNewUnits && string.Equals(emptyKey, completed.ShiftKey, StringComparison.OrdinalIgnoreCase))
            return;

        if (Interlocked.CompareExchange(ref _autoReportQueued, 1, 0) != 0)
            return;

        CancellationToken ct = TryCaptureShutdownToken();
        if (ct.IsCancellationRequested)
        {
            Interlocked.Exchange(ref _autoReportQueued, 0);
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await TryAutoGenerateCompletedReportsAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _errorLogger.LogException(ex, "QueueAutoReportCheckIfNeeded");
            }
            finally
            {
                Interlocked.Exchange(ref _autoReportQueued, 0);
            }
        }, ct);
    }

    private ManualReportInput BuildManualReportInput(UnitRecord[] scopeSnapshot)
    {
        DateTime localNow = _timeProvider.GetLocalNow().DateTime;
        (TimeSpan dayStart, TimeSpan nightStart) = GetConfiguredShiftBoundaries();

        DateTime minTs = DateTime.MaxValue;
        DateTime maxTs = DateTime.MinValue;
        foreach (UnitRecord unit in scopeSnapshot)
        {
            if (unit.Timestamp is not { } ts) continue;
            if (ts < minTs) minTs = ts;
            if (ts > maxTs) maxTs = ts;
        }

        if (minTs == DateTime.MaxValue)
        {
            minTs = localNow.Date;
            maxTs = localNow;
        }

        ReportPeriodKind periodKind;
        string shiftName;
        string prodDate;
        string reportKey;
        string title;
        DateTime windowStart;
        DateTime windowEnd;
        int shiftTarget;

        if (_activeTimePreset == TimePresetFilter.CurrentShift)
        {
            ShiftWindow cur = _exportService.GetShiftWindow(
                localNow,
                dayStart.Hours,
                dayStart.Minutes,
                nightStart.Hours,
                nightStart.Minutes);

            periodKind = ReportPeriodKind.Shift;
            shiftName = cur.ShiftName;
            prodDate = cur.StartTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            reportKey = cur.ShiftKey;
            windowStart = _activeFilterStart ?? cur.StartTime;
            windowEnd = _activeFilterEnd ?? cur.EndTime;
            shiftTarget = ResolveShiftTargetUnits();
            title = $"OTP {cur.ShiftName} Shift Report ({prodDate})";
        }
        else if (_activeTimePreset == TimePresetFilter.Today)
        {
            windowStart = _activeFilterStart ?? localNow.Date;
            windowEnd = _activeFilterEnd ?? localNow.Date.AddDays(1).AddTicks(-1);
            periodKind = ReportPeriodKind.Daily;
            shiftName = "DAILY";
            prodDate = windowStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            reportKey = $"{windowStart:yyyyMMdd}_DAILY";
            shiftTarget = ResolveDailyTargetUnits();
            title = $"OTP Daily Report ({prodDate})";
        }
        else
        {
            windowStart = _activeFilterStart ?? minTs;
            windowEnd = _activeFilterEnd ?? maxTs;
            periodKind = (windowEnd - windowStart).TotalHours >= 18.0
                ? ReportPeriodKind.Daily
                : ReportPeriodKind.Shift;
            shiftName = periodKind == ReportPeriodKind.Daily ? "DAILY" : "FILTERED";
            prodDate = windowStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            reportKey = $"OTP_Report_{windowStart:yyyyMMdd_HHmm}";
            shiftTarget = periodKind == ReportPeriodKind.Daily ? ResolveDailyTargetUnits() : ResolveShiftTargetUnits();
            title = $"OTP Production Report ({windowStart:yyyy-MM-dd HH:mm} ~ {windowEnd:yyyy-MM-dd HH:mm})";
        }

        string machineFilter = SelectedSourceIndex > 0 && SelectedSourceIndex - 1 < MachineRows.Count
            ? MachineRows[SelectedSourceIndex - 1].Name
            : "All Machines";
        string filterSummary = string.IsNullOrWhiteSpace(SearchPmnt) && string.IsNullOrWhiteSpace(SearchPanel)
            ? machineFilter
            : $"{machineFilter} | PMNT:{(string.IsNullOrWhiteSpace(SearchPmnt) ? "*" : SearchPmnt)} | Panel:{(string.IsNullOrWhiteSpace(SearchPanel) ? "*" : SearchPanel)}";

        IReadOnlyList<MesPanelDetailRecord> mesSnapshot = ResolveMesRecordsForChartScope(scopeSnapshot);

        var request = new ShiftReportRequest
        {
            PeriodKind = periodKind,
            Title = title,
            ReportKey = reportKey,
            ShiftName = shiftName,
            ProductionDate = prodDate,
            WindowStart = windowStart,
            WindowEnd = windowEnd,
            GeneratedAtLocal = localNow,
            Units = scopeSnapshot,
            MesRecords = mesSnapshot,
            DayShiftStartHour = dayStart.Hours,
            DayShiftStartMinute = dayStart.Minutes,
            NightShiftStartHour = nightStart.Hours,
            NightShiftStartMinute = nightStart.Minutes,
            ConsecutiveNgThreshold = _tuning.ConsecutiveNgThreshold,
            ShiftTarget = shiftTarget,
            SpcParameters = ChartViewModel.DefaultSpcParameters,
            FilterSummary = filterSummary
        };

        return new ManualReportInput(request, reportKey, CurrentLanguage);
    }

    private AutoReportSnapshot CaptureAutoReportSnapshot()
    {
        DateTime localNow = _timeProvider.GetLocalNow().DateTime;
        (TimeSpan dayStart, TimeSpan nightStart) = GetConfiguredShiftBoundaries();

        ShiftWindow completedShift = _exportService.GetShiftWindow(
            localNow,
            dayStart.Hours,
            dayStart.Minutes,
            nightStart.Hours,
            nightStart.Minutes,
            completedShift: true);

        var candidates = new List<AutoPeriodCandidate>(2)
        {
            new(
                ReportPeriodKind.Shift,
                completedShift.ShiftKey,
                completedShift.ShiftName,
                completedShift.StartTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                $"OTP {completedShift.ShiftName} Shift Report ({completedShift.StartTime:yyyy-MM-dd})",
                completedShift.StartTime,
                completedShift.EndTime,
                ResolveShiftTargetUnits())
        };

        if (string.Equals(completedShift.ShiftName, "NIGHT", StringComparison.OrdinalIgnoreCase))
        {
            DateTime dayStartTime = completedShift.StartTime.Date + dayStart;
            candidates.Add(new(
                ReportPeriodKind.Daily,
                $"{completedShift.ShiftDate}_DAILY",
                "DAILY",
                dayStartTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                $"OTP Daily Report ({dayStartTime:yyyy-MM-dd})",
                dayStartTime,
                completedShift.EndTime,
                ResolveDailyTargetUnits()));
        }

        DateTime minWin = candidates.Min(c => c.WindowStart);
        DateTime maxWin = candidates.Max(c => c.WindowEnd);
        UnitRecord[] ramSlice = SliceUnitsForWindow(DisplayState.AllUnits, minWin, maxWin);
        IReadOnlyList<MesPanelDetailRecord> mesSnapshot = ResolveMesRecordsForChartScope(ramSlice);

        return new AutoReportSnapshot(
            AppRootDir,
            _tuning.AutoReportDirectory,
            localNow,
            dayStart,
            nightStart,
            _tuning.ConsecutiveNgThreshold,
            CurrentLanguage,
            completedShift.ShiftKey,
            candidates,
            ramSlice,
            mesSnapshot,
            DisplayState.State.EvictedCount > 0,
            _loadedWindowStart);
    }

    private async Task<IReadOnlyList<UnitRecord>> LoadBackfilledUnitsAsync(
        IReadOnlyList<UnitRecord> ramUnits,
        DateTime startTime,
        DateTime endTime,
        CancellationToken ct)
    {
        var (unitsOk, sqliteUnits) = await QueryHistoryUnitsWithStatusBestEffortAsync(
            [],
            startTime,
            endTime,
            0,
            ct).ConfigureAwait(false);

        if (!unitsOk || sqliteUnits.Count == 0)
            return ramUnits;

        var (unloadOk, unloadRuns) = await QueryHistoryUnloadRunsWithStatusBestEffortAsync(
            [],
            startTime,
            endTime,
            0,
            ct).ConfigureAwait(false);

        if (unloadOk && unloadRuns.Count > 0)
        {
            var tempUnloadStore = new UnloadEnrichmentStore(capacity: 0, timeProvider: _timeProvider);
            tempUnloadStore.UpsertRange(unloadRuns);
            tempUnloadStore.EnrichUnits(sqliteUnits);
        }

        var merged = new Dictionary<UnitDedupKey, UnitRecord>(UnitDedupKeyComparer.Instance);
        foreach (UnitRecord u in sqliteUnits)
        {
            if (u.Timestamp is { } ts)
            {
                merged[new UnitDedupKey(u.Source ?? string.Empty, ts.Ticks, u.PanelName ?? string.Empty, u.Pmnt ?? string.Empty)] = u;
            }
        }

        foreach (UnitRecord u in ramUnits)
        {
            if (u.Timestamp is { } ts)
            {
                merged[new UnitDedupKey(u.Source ?? string.Empty, ts.Ticks, u.PanelName ?? string.Empty, u.Pmnt ?? string.Empty)] = u;
            }
        }

        return merged.Values.ToArray();
    }

    private static UnitRecord[] SliceUnitsForWindow(
        IReadOnlyList<UnitRecord> units,
        DateTime startTime,
        DateTime endTime)
    {
        if (units.Count == 0)
            return [];

        var list = new List<UnitRecord>();
        foreach (UnitRecord u in units)
        {
            if (u?.Timestamp is { } ts && ts >= startTime && ts <= endTime)
            {
                list.Add(u);
            }
        }

        return list.ToArray();
    }

    private void RaiseExportReportCanExecuteChanged()
    {
        if (ExportReportCommand is AsyncRelayCommand cmd)
        {
            Dispatcher? dispatcher = UiDispatcherOverride ?? Application.Current?.Dispatcher;
            if (dispatcher is null || dispatcher.CheckAccess())
            {
                cmd.RaiseCanExecuteChanged();
            }
            else
            {
                _ = dispatcher.BeginInvoke(cmd.RaiseCanExecuteChanged);
            }
        }
    }

    private async Task<T> RunOnUiThreadAsync<T>(Func<T> func, CancellationToken ct)
    {
        Dispatcher? dispatcher = UiDispatcherOverride ?? Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
            return func();

        return await dispatcher.InvokeAsync(func, DispatcherPriority.Normal, ct).Task.ConfigureAwait(false);
    }

    private async Task RunOnUiThreadAsync(Action action, CancellationToken ct)
    {
        Dispatcher? dispatcher = UiDispatcherOverride ?? Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            action();
            return;
        }

        await dispatcher.InvokeAsync(action, DispatcherPriority.Normal, ct).Task.ConfigureAwait(false);
    }

    private async Task RunOnUiThreadSafeAsync(Action action)
    {
        try
        {
            if (!_disposed)
            {
                await RunOnUiThreadAsync(action, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch
        {
        }
    }

    private sealed record ManualReportInput(
        ShiftReportRequest Request,
        string ReportKey,
        string LanguageCode);

    private sealed record AutoPeriodCandidate(
        ReportPeriodKind PeriodKind,
        string ReportKey,
        string ShiftName,
        string ProductionDate,
        string Title,
        DateTime WindowStart,
        DateTime WindowEnd,
        int ShiftTarget);

    private sealed record AutoReportSnapshot(
        string AppRootDir,
        string? ConfiguredDirectory,
        DateTime LocalNow,
        TimeSpan DayStart,
        TimeSpan NightStart,
        int ConsecutiveNgThreshold,
        string LanguageCode,
        string PrimaryShiftKey,
        IReadOnlyList<AutoPeriodCandidate> Candidates,
        IReadOnlyList<UnitRecord> RamUnits,
        IReadOnlyList<MesPanelDetailRecord> MesRecords,
        bool RamEvicted,
        DateTime? LoadedWindowStart);
}
