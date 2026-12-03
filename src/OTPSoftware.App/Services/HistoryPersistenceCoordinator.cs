using System.Diagnostics;
using System.Threading.Channels;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;
using OTPSoftware.Core.Services;

namespace OTPSoftware.App.Services;

/// <summary>
/// Captures per-stream baseline epochs and database generation at the start of a data-sync window.
/// </summary>
public readonly record struct DataSyncWindow(
    long UnitsBaselineEpoch,
    long UnloadBaselineEpoch,
    long ExpectedDbGeneration,
    bool UsesExplicitWindow);

/// <summary>
/// Reports per-stream dirty-latch commit results for a data-sync barrier.
/// </summary>
public readonly record struct DataSyncBarrierResult(
    bool OtpCommitted,
    bool UnloadCommitted)
{
    public bool AllCommitted => OtpCommitted && UnloadCommitted;

    public bool IsStreamCommitted(string? streamKind)
    {
        if (string.IsNullOrWhiteSpace(streamKind))
            return false;

        ReadOnlySpan<char> trimmed = streamKind.AsSpan().Trim();
        if (trimmed.Equals("otp", StringComparison.OrdinalIgnoreCase))
            return OtpCommitted;
        if (trimmed.Equals("unload", StringComparison.OrdinalIgnoreCase))
            return UnloadCommitted;

        return false;
    }
}

/// <summary>
/// Coordinates non-blocking single-writer persistence of OTP unit records and <c>UnLoad_1.log</c> enrichment runs,
/// coalescing queued batches up to 2,000 rows and triggering automatic Day-16 calendar rollover purges.
/// </summary>
public sealed class HistoryPersistenceCoordinator : IDisposable
{
    private const int ChannelCapacity = 128;
    private const int MaxUpsertBatchSize = 2000;
    private const string StreamKindOtp = "otp";
    private const string StreamKindUnload = "unload";
    private static readonly TimeSpan DefaultPurgeCheckInterval = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan DropDiagnosticThrottleInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ForceCancelWaitTimeout = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan MinimumInFlightStoreDisposeTimeout = TimeSpan.FromMilliseconds(250);

    private readonly IHistoryStore? _store;
    private readonly ErrorLoggerService _errorLogger;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _purgeCheckInterval;

    private readonly Channel<WorkItem>? _channel;
    private readonly CancellationTokenSource? _timerCts;
    private readonly CancellationTokenSource? _workerCts;
    private readonly Task? _timerTask;
    private readonly Task? _workerTask;

    private readonly Lock _signalLock = new();
    private readonly Lock _disposeLock = new();
    private readonly StreamSyncState _unitsState = new();
    private readonly StreamSyncState _unloadState = new();

    private DateOnly _lastPurgedDate;
    private int _lastPurgedDayNumber;
    private int _lastSignaledPurgeDayNumber;
    private int _deferredPurgeRequested;
    private long _droppedBatchCount;
    private long _droppedRecordCount;
    private long _lastDropLogUtcTicks = long.MinValue;
    private long _dirtyRecordedForGeneration = long.MinValue;
    private int _shutdownStarted;
    private int _storeDisposed;
    private Task? _disposeTask;

    public HistoryPersistenceCoordinator(
        IHistoryStore? store,
        ErrorLoggerService errorLogger,
        TimeProvider? timeProvider = null,
        TimeSpan? purgeCheckInterval = null)
    {
        ArgumentNullException.ThrowIfNull(errorLogger);

        TimeSpan effectiveInterval = purgeCheckInterval ?? DefaultPurgeCheckInterval;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(effectiveInterval, TimeSpan.Zero);

        _store = store;
        _errorLogger = errorLogger;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _purgeCheckInterval = effectiveInterval;

        if (_store is null)
            return;

        _lastSignaledPurgeDayNumber = DateOnly.FromDateTime(_timeProvider.GetLocalNow().Date).DayNumber;

        _channel = Channel.CreateBounded<WorkItem>(new BoundedChannelOptions(ChannelCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });

        _timerCts = new CancellationTokenSource();
        _workerCts = new CancellationTokenSource();
        _workerTask = Task.Run(() => RunWorkerLoopAsync(_workerCts.Token));
        _timerTask = Task.Run(() => RunPurgeTimerLoopAsync(_timerCts.Token));
    }

    public long DroppedBatchCount => Interlocked.Read(ref _droppedBatchCount);

    public long DroppedRecordCount => Interlocked.Read(ref _droppedRecordCount);

    public void EnqueueUnits(IReadOnlyList<UnitRecord> units)
    {
        if (_store is null ||
            _channel is null ||
            units is null ||
            units.Count == 0 ||
            Volatile.Read(ref _shutdownStarted) != 0)
        {
            return;
        }

        UnitRecord[] snapshot = [.. units];
        if (snapshot.Length == 0)
            return;

        if (!_unitsState.TryEnqueue(_channel.Writer, WorkItem.CreateUnits(snapshot), () => Volatile.Read(ref _shutdownStarted) != 0))
        {
            HandleChannelDrop(snapshot.Length, "units");
        }
    }

    public void EnqueueUnloadRuns(IReadOnlyList<UnloadRecordInfo> runs)
    {
        if (_store is null ||
            _channel is null ||
            runs is null ||
            runs.Count == 0 ||
            Volatile.Read(ref _shutdownStarted) != 0)
        {
            return;
        }

        UnloadRecordInfo[] snapshot = [.. runs];
        if (snapshot.Length == 0)
            return;

        if (!_unloadState.TryEnqueue(_channel.Writer, WorkItem.CreateUnloadRuns(snapshot), () => Volatile.Read(ref _shutdownStarted) != 0))
        {
            HandleChannelDrop(snapshot.Length, "unload runs");
        }
    }

    public bool IsStreamDirty(string streamKind) =>
        ResolveStreamState(streamKind)?.IsDirty ?? false;

    public void MarkStreamDirty(string streamKind) =>
        ResolveStreamState(streamKind)?.RecordWorkerPersistenceError();

    public void EnqueueSyncCheckpoints(IReadOnlyList<SyncCheckpoint> checkpoints) =>
        EnqueueSyncCheckpoints(checkpoints, _store?.DatabaseGeneration ?? 0);

    public void EnqueueSyncCheckpoints(IReadOnlyList<SyncCheckpoint> checkpoints, long expectedDbGeneration)
    {
        if (_store is null ||
            _channel is null ||
            checkpoints is null ||
            checkpoints.Count == 0 ||
            Volatile.Read(ref _shutdownStarted) != 0)
        {
            return;
        }

        long currentGeneration = _store.DatabaseGeneration;
        if (currentGeneration != expectedDbGeneration)
        {
            MarkDatabaseGenerationChangedIfNotRecorded(currentGeneration);
            return;
        }

        var filtered = new List<SyncCheckpoint>(checkpoints.Count);
        foreach (var cp in checkpoints)
        {
            if (IsValidCheckpoint(cp) && !IsStreamDirty(cp.StreamKind))
            {
                filtered.Add(cp);
            }
        }

        if (filtered.Count == 0)
            return;

        if (!_channel.Writer.TryWrite(WorkItem.CreateSyncCheckpoints([.. filtered], expectedDbGeneration)) &&
            Volatile.Read(ref _shutdownStarted) == 0)
        {
            LogThrottledDropDiagnostic(
                $"[HistoryPersistenceCoordinator] Write channel saturated (capacity {ChannelCapacity}); " +
                $"dropped sync checkpoints batch of {filtered.Count} item(s).");
        }
    }

    public DataSyncWindow BeginDataSyncWindow(long expectedDbGeneration)
    {
        if (_store is null || Volatile.Read(ref _shutdownStarted) != 0)
        {
            return new DataSyncWindow(0, 0, expectedDbGeneration, UsesExplicitWindow: true);
        }

        long unitsEpoch = _unitsState.BeginExplicitWindow();
        long unloadEpoch = _unloadState.BeginExplicitWindow();
        return new DataSyncWindow(unitsEpoch, unloadEpoch, expectedDbGeneration, UsesExplicitWindow: true);
    }

    public async Task<bool> CommitDataSyncBarrierAsync(
        IReadOnlyList<SyncCheckpoint> checkpoints,
        long expectedDbGeneration,
        CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested ||
            _store is null ||
            _channel is null ||
            Volatile.Read(ref _shutdownStarted) != 0)
        {
            return false;
        }

        long currentGeneration = _store.DatabaseGeneration;
        if (currentGeneration != expectedDbGeneration)
        {
            MarkDatabaseGenerationChangedIfNotRecorded(currentGeneration);
            return false;
        }

        ComputeParticipatingStreams(checkpoints, out bool hasOtp, out bool hasUnload);
        DataSyncBarrierResult result = await CommitDataSyncBarrierCoreAsync(
            checkpoints,
            new DataSyncWindow(0, 0, expectedDbGeneration, UsesExplicitWindow: false),
            ct).ConfigureAwait(false);

        return (hasOtp || hasUnload)
            ? (!hasOtp || result.OtpCommitted) && (!hasUnload || result.UnloadCommitted)
            : result.AllCommitted;
    }

    public Task<DataSyncBarrierResult> CommitDataSyncBarrierDetailedAsync(
        IReadOnlyList<SyncCheckpoint> checkpoints,
        DataSyncWindow window,
        CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested ||
            _store is null ||
            _channel is null ||
            Volatile.Read(ref _shutdownStarted) != 0)
        {
            if (window.UsesExplicitWindow)
            {
                _unitsState.AbortOpenWindow();
                _unloadState.AbortOpenWindow();
            }
            return Task.FromResult(new DataSyncBarrierResult(false, false));
        }

        long currentGeneration = _store.DatabaseGeneration;
        if (currentGeneration != window.ExpectedDbGeneration)
        {
            if (window.UsesExplicitWindow)
            {
                _unitsState.AbortOpenWindow();
                _unloadState.AbortOpenWindow();
            }
            MarkDatabaseGenerationChangedIfNotRecorded(currentGeneration);
            return Task.FromResult(new DataSyncBarrierResult(false, false));
        }

        return CommitDataSyncBarrierCoreAsync(checkpoints, window, ct);
    }

    public void NotifyRealtimeTick()
    {
        if (_store is null || _channel is null || Volatile.Read(ref _shutdownStarted) != 0)
            return;

        int todayDayNumber = DateOnly.FromDateTime(_timeProvider.GetLocalNow().Date).DayNumber;
        if (todayDayNumber <= Volatile.Read(ref _lastSignaledPurgeDayNumber))
            return;

        lock (_signalLock)
        {
            if (Volatile.Read(ref _shutdownStarted) != 0 || todayDayNumber <= _lastSignaledPurgeDayNumber)
                return;

            if (_channel.Writer.TryWrite(WorkItem.CreatePurge()))
            {
                Volatile.Write(ref _lastSignaledPurgeDayNumber, todayDayNumber);
            }
            else if (Volatile.Read(ref _shutdownStarted) == 0)
            {
                Interlocked.Exchange(ref _deferredPurgeRequested, 1);
            }
        }
    }

    public Task TriggerPurgeIfDueAsync(CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested)
            return Task.FromCanceled(ct);

        if (_store is null || _channel is null || Volatile.Read(ref _shutdownStarted) != 0)
            return Task.CompletedTask;

        return TriggerPurgeIfDueCoreAsync(ct);
    }

    public Task FlushAndDisposeAsync(TimeSpan timeout)
    {
        if (_store is null)
        {
            Volatile.Write(ref _shutdownStarted, 1);
            return Task.CompletedTask;
        }

        lock (_disposeLock)
        {
            if (_disposeTask is null)
            {
                Volatile.Write(ref _shutdownStarted, 1);
                _disposeTask = FlushAndDisposeCoreAsync(timeout);
            }

            return _disposeTask;
        }
    }

    public void Dispose()
    {
        if (_store is null)
        {
            Volatile.Write(ref _shutdownStarted, 1);
            return;
        }

        FlushAndDisposeAsync(TimeSpan.FromSeconds(1)).GetAwaiter().GetResult();
    }

    private async Task TriggerPurgeIfDueCoreAsync(CancellationToken ct)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var item = WorkItem.CreatePurge(tcs, ct);

        if (!_channel!.Writer.TryWrite(item))
        {
            try
            {
                await _channel.Writer.WriteAsync(item, ct).ConfigureAwait(false);
            }
            catch (ChannelClosedException)
            {
                return;
            }
        }

        await tcs.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    private async Task RunPurgeTimerLoopAsync(CancellationToken ct)
    {
        try
        {
            // Wall-clock PeriodicTimer evaluates _timeProvider.GetLocalNow() on each tick so
            // short intervals in tests still fire regardless of FakeTimeProvider timer semantics.
            using var timer = new PeriodicTimer(_purgeCheckInterval);
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                if (Volatile.Read(ref _shutdownStarted) != 0)
                    break;

                int todayDayNumber = DateOnly.FromDateTime(_timeProvider.GetLocalNow().Date).DayNumber;
                if (todayDayNumber > Volatile.Read(ref _lastPurgedDayNumber))
                {
                    if (!_channel!.Writer.TryWrite(WorkItem.CreatePurge()) && Volatile.Read(ref _shutdownStarted) == 0)
                    {
                        Interlocked.Exchange(ref _deferredPurgeRequested, 1);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Expected on shutdown.
        }
        catch (Exception ex)
        {
            _errorLogger.LogException(ex, "HistoryPersistenceCoordinator.RunPurgeTimerLoopAsync");
        }
    }

    private async Task RunWorkerLoopAsync(CancellationToken ct)
    {
        try
        {
            await ExecutePurgeIfDueCoreAsync(ct).ConfigureAwait(false);

            var unitBuffer = new List<UnitRecord>(MaxUpsertBatchSize);
            var unloadBuffer = new List<UnloadRecordInfo>(MaxUpsertBatchSize);

            while (await _channel!.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                while (!ct.IsCancellationRequested && _channel.Reader.TryRead(out WorkItem item))
                {
                    try
                    {
                        ct.ThrowIfCancellationRequested();

                        switch (item.Kind)
                        {
                            case WorkItemKind.Units when item.Units is { Length: > 0 } units:
                                await DrainAndPersistBatchAsync(
                                    units,
                                    WorkItemKind.Units,
                                    static w => w.Units,
                                    unitBuffer,
                                    _store!.UpsertUnitsAsync,
                                    _unitsState,
                                    "HistoryPersistenceCoordinator.UpsertUnitsAsync",
                                    ct).ConfigureAwait(false);
                                break;

                            case WorkItemKind.UnloadRuns when item.UnloadRuns is { Length: > 0 } runs:
                                await DrainAndPersistBatchAsync(
                                    runs,
                                    WorkItemKind.UnloadRuns,
                                    static w => w.UnloadRuns,
                                    unloadBuffer,
                                    _store!.UpsertUnloadRunsAsync,
                                    _unloadState,
                                    "HistoryPersistenceCoordinator.UpsertUnloadRunsAsync",
                                    ct).ConfigureAwait(false);
                                break;

                            case WorkItemKind.SyncCheckpoints when item.Checkpoints is { Length: > 0 } checkpoints:
                                await DrainAndPersistCheckpointsAsync(checkpoints, item.ExpectedDbGeneration, ct).ConfigureAwait(false);
                                break;

                            case WorkItemKind.DataSyncBarrier when item.Barrier is { } barrier:
                                await HandleDataSyncBarrierAsync(barrier, ct).ConfigureAwait(false);
                                break;

                            case WorkItemKind.PurgeIfDue:
                                await HandlePurgeItemAsync(item, ct).ConfigureAwait(false);
                                break;
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        ResolveUncompletedWorkItem(item);
                        throw;
                    }
                    catch (Exception ex)
                    {
                        ResolveUncompletedWorkItem(item);
                        _errorLogger.LogException(ex, "HistoryPersistenceCoordinator.RunWorkerLoopAsync");
                    }
                    finally
                    {
                        ResolveUncompletedWorkItem(item);
                    }

                    if (Interlocked.Exchange(ref _deferredPurgeRequested, 0) != 0)
                    {
                        await ExecutePurgeIfDueCoreAsync(ct).ConfigureAwait(false);
                    }
                }

                ct.ThrowIfCancellationRequested();
            }

            if (Interlocked.Exchange(ref _deferredPurgeRequested, 0) != 0)
            {
                await ExecutePurgeIfDueCoreAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Expected when shutdown timeout forces worker cancellation.
        }
        catch (Exception ex)
        {
            _errorLogger.LogException(ex, "HistoryPersistenceCoordinator.RunWorkerLoopAsync");
        }
        finally
        {
            _channel?.Writer.TryComplete();
            DrainUnprocessedCompletions();
        }
    }

    private async Task DrainAndPersistBatchAsync<T>(
        T[] initialRecords,
        WorkItemKind expectedKind,
        Func<WorkItem, T[]?> selector,
        List<T> buffer,
        Func<IReadOnlyList<T>, CancellationToken, Task> persistAsync,
        StreamSyncState streamState,
        string errorContext,
        CancellationToken ct)
        where T : class
    {
        buffer.Clear();
        T[]? current = initialRecords;
        int index = 0;

        while (current is not null)
        {
            while (index < current.Length)
            {
                ct.ThrowIfCancellationRequested();

                T record = current[index++];
                if (record is not null)
                {
                    buffer.Add(record);
                }

                if (buffer.Count >= MaxUpsertBatchSize)
                {
                    await PersistBufferedBatchAsync(buffer, persistAsync, streamState, errorContext, ct).ConfigureAwait(false);
                    buffer.Clear();
                }
            }

            current = null;
            if (_channel!.Reader.TryPeek(out WorkItem next) &&
                next.Kind == expectedKind &&
                _channel.Reader.TryRead(out WorkItem consumed))
            {
                current = selector(consumed);
                index = 0;
            }
        }

        if (buffer.Count > 0)
        {
            await PersistBufferedBatchAsync(buffer, persistAsync, streamState, errorContext, ct).ConfigureAwait(false);
            buffer.Clear();
        }
    }

    private async Task PersistBufferedBatchAsync<T>(
        IReadOnlyList<T> batch,
        Func<IReadOnlyList<T>, CancellationToken, Task> persistAsync,
        StreamSyncState streamState,
        string errorContext,
        CancellationToken ct)
    {
        long genBefore = _store!.DatabaseGeneration;
        try
        {
            await persistAsync(batch, ct).ConfigureAwait(false);
            long genAfter = _store.DatabaseGeneration;
            if (genAfter != genBefore)
            {
                MarkDatabaseGenerationChanged(genAfter);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref _storeDisposed) != 0)
        {
            // Store already disposed after shutdown timeout.
        }
        catch (Exception ex)
        {
            long genAfter = _store.DatabaseGeneration;
            if (genAfter != genBefore)
            {
                MarkDatabaseGenerationChanged(genAfter);
            }
            else
            {
                streamState.RecordWorkerPersistenceError();
            }
            _errorLogger.LogException(ex, errorContext);
        }
    }

    private async Task<DataSyncBarrierResult> CommitDataSyncBarrierCoreAsync(
        IReadOnlyList<SyncCheckpoint>? checkpoints,
        DataSyncWindow window,
        CancellationToken ct)
    {
        var coalesced = new Dictionary<CheckpointKey, SyncCheckpoint>();
        AddCoalescedCheckpoints(coalesced, checkpoints);

        SyncCheckpoint[] snapshot = coalesced.Count > 0 ? [.. coalesced.Values] : [];
        ComputeParticipatingStreams(snapshot, out bool hasOtp, out bool hasUnload);

        StreamBarrierCapture unitsCapture = window.UsesExplicitWindow
            ? _unitsState.CaptureExplicitBarrierSnapshot(window.UnitsBaselineEpoch)
            : (hasOtp ? _unitsState.CaptureBarrierSnapshot() : default);
        StreamBarrierCapture unloadCapture = window.UsesExplicitWindow
            ? _unloadState.CaptureExplicitBarrierSnapshot(window.UnloadBaselineEpoch)
            : (hasUnload ? _unloadState.CaptureBarrierSnapshot() : default);

        bool restoreOtpOnAbort = window.UsesExplicitWindow || hasOtp;
        bool restoreUnloadOnAbort = window.UsesExplicitWindow || hasUnload;

        var tcs = new TaskCompletionSource<DataSyncBarrierResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = new DataSyncBarrierRequest(
            snapshot,
            window.ExpectedDbGeneration,
            window.UsesExplicitWindow,
            hasOtp,
            hasUnload,
            unitsCapture,
            unloadCapture,
            tcs,
            ct);
        var item = WorkItem.CreateDataSyncBarrier(request);

        if (!_channel!.Writer.TryWrite(item))
        {
            try
            {
                await _channel.Writer.WriteAsync(item, ct).ConfigureAwait(false);
            }
            catch (ChannelClosedException)
            {
                RestoreAbortedBarrierCaptures(restoreOtpOnAbort, unitsCapture, restoreUnloadOnAbort, unloadCapture);
                return new DataSyncBarrierResult(false, false);
            }
            catch (OperationCanceledException)
            {
                RestoreAbortedBarrierCaptures(restoreOtpOnAbort, unitsCapture, restoreUnloadOnAbort, unloadCapture);
                return new DataSyncBarrierResult(false, false);
            }
        }

        try
        {
            return await tcs.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new DataSyncBarrierResult(false, false);
        }
    }

    private void RestoreAbortedBarrierCaptures(
        bool hasOtp,
        StreamBarrierCapture unitsCapture,
        bool hasUnload,
        StreamBarrierCapture unloadCapture)
    {
        if (hasOtp)
            _unitsState.RestoreWindowOnEnqueueAbort(unitsCapture);
        if (hasUnload)
            _unloadState.RestoreWindowOnEnqueueAbort(unloadCapture);
    }

    private async Task DrainAndPersistCheckpointsAsync(
        SyncCheckpoint[] initialCheckpoints,
        long expectedDbGeneration,
        CancellationToken ct)
    {
        var coalesced = new Dictionary<CheckpointKey, SyncCheckpoint>();
        AddCoalescedCheckpoints(coalesced, initialCheckpoints);

        while (_channel!.Reader.TryPeek(out WorkItem next) &&
               next.Kind == WorkItemKind.SyncCheckpoints &&
               next.ExpectedDbGeneration == expectedDbGeneration &&
               _channel.Reader.TryRead(out WorkItem consumed))
        {
            AddCoalescedCheckpoints(coalesced, consumed.Checkpoints);
        }

        if (coalesced.Count == 0)
            return;

        long currentGeneration = _store!.DatabaseGeneration;
        if (currentGeneration != expectedDbGeneration)
        {
            MarkDatabaseGenerationChangedIfNotRecorded(currentGeneration);
            return;
        }

        var eligible = new List<SyncCheckpoint>(coalesced.Count);
        foreach (var cp in coalesced.Values)
        {
            if (!IsStreamDirty(cp.StreamKind))
            {
                eligible.Add(cp);
            }
        }

        if (eligible.Count == 0)
            return;

        try
        {
            bool written = await _store.TryUpsertSyncCheckpointsAsync(
                eligible,
                expectedDbGeneration,
                ct).ConfigureAwait(false);
            if (!written)
            {
                MarkDatabaseGenerationChanged(_store.DatabaseGeneration);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref _storeDisposed) != 0)
        {
            // Store already disposed after shutdown timeout.
        }
        catch (Exception ex)
        {
            long genAfter = _store.DatabaseGeneration;
            if (genAfter != expectedDbGeneration)
            {
                MarkDatabaseGenerationChanged(genAfter);
            }
            _errorLogger.LogException(ex, "HistoryPersistenceCoordinator.TryUpsertSyncCheckpointsAsync");
        }
    }

    private async Task HandleDataSyncBarrierAsync(DataSyncBarrierRequest barrier, CancellationToken ct)
    {
        try
        {
            if (barrier.RequestToken.IsCancellationRequested ||
                Volatile.Read(ref _storeDisposed) != 0)
            {
                MarkParticipatingStreamsRejectedIfDirty(barrier);
                barrier.Completion.TrySetResult(new DataSyncBarrierResult(false, false));
                return;
            }

            long currentGeneration = _store!.DatabaseGeneration;
            if (currentGeneration != barrier.ExpectedDbGeneration)
            {
                MarkDatabaseGenerationChanged(currentGeneration);
                MarkParticipatingStreamsRejectedIfDirty(barrier);
                barrier.Completion.TrySetResult(new DataSyncBarrierResult(false, false));
                return;
            }

            bool participatesOtp = barrier.UsesExplicitWindow || barrier.HasOtp;
            bool participatesUnload = barrier.UsesExplicitWindow || barrier.HasUnload;

            bool unitsClean = participatesOtp && _unitsState.IsCleanForBarrier(barrier.UnitsCapture);
            bool unloadClean = participatesUnload && _unloadState.IsCleanForBarrier(barrier.UnloadCapture);

            var eligible = new List<SyncCheckpoint>(barrier.Checkpoints.Length);
            foreach (var cp in barrier.Checkpoints)
            {
                if (IsStreamKind(cp.StreamKind, StreamKindOtp))
                {
                    if (unitsClean)
                        eligible.Add(cp);
                }
                else if (IsStreamKind(cp.StreamKind, StreamKindUnload))
                {
                    if (unloadClean)
                        eligible.Add(cp);
                }
                else if (!IsStreamDirty(cp.StreamKind))
                {
                    eligible.Add(cp);
                }
            }

            if (eligible.Count > 0)
            {
                bool written;
                try
                {
                    written = await _store.TryUpsertSyncCheckpointsAsync(
                        eligible,
                        barrier.ExpectedDbGeneration,
                        ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    MarkParticipatingStreamsRejectedIfDirty(barrier);
                    barrier.Completion.TrySetResult(new DataSyncBarrierResult(false, false));
                    throw;
                }
                catch (ObjectDisposedException) when (Volatile.Read(ref _storeDisposed) != 0)
                {
                    MarkParticipatingStreamsRejectedIfDirty(barrier);
                    barrier.Completion.TrySetResult(new DataSyncBarrierResult(false, false));
                    return;
                }
                catch (Exception ex)
                {
                    if (_store.DatabaseGeneration != barrier.ExpectedDbGeneration)
                    {
                        MarkDatabaseGenerationChanged(_store.DatabaseGeneration);
                    }
                    MarkParticipatingStreamsRejectedIfDirty(barrier);
                    _errorLogger.LogException(ex, "HistoryPersistenceCoordinator.TryUpsertSyncCheckpointsAsync");
                    barrier.Completion.TrySetResult(new DataSyncBarrierResult(false, false));
                    return;
                }

                if (!written)
                {
                    MarkDatabaseGenerationChanged(_store.DatabaseGeneration);
                    MarkParticipatingStreamsRejectedIfDirty(barrier);
                    barrier.Completion.TrySetResult(new DataSyncBarrierResult(false, false));
                    return;
                }
            }

            currentGeneration = _store.DatabaseGeneration;
            if (currentGeneration != barrier.ExpectedDbGeneration)
            {
                MarkDatabaseGenerationChanged(currentGeneration);
                MarkParticipatingStreamsRejectedIfDirty(barrier);
                barrier.Completion.TrySetResult(new DataSyncBarrierResult(false, false));
                return;
            }

            bool otpCommitted = ResolveStreamCommit(
                participatesOtp,
                unitsClean,
                barrier.HasUnload,
                _unitsState,
                barrier.UnitsCapture);
            bool unloadCommitted = ResolveStreamCommit(
                participatesUnload,
                unloadClean,
                barrier.HasOtp,
                _unloadState,
                barrier.UnloadCapture);

            barrier.Completion.TrySetResult(new DataSyncBarrierResult(otpCommitted, unloadCommitted));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            MarkParticipatingStreamsRejectedIfDirty(barrier);
            barrier.Completion.TrySetResult(new DataSyncBarrierResult(false, false));
            throw;
        }
        catch (Exception ex)
        {
            MarkParticipatingStreamsRejectedIfDirty(barrier);
            _errorLogger.LogException(ex, "HistoryPersistenceCoordinator.HandleDataSyncBarrierAsync");
            barrier.Completion.TrySetResult(new DataSyncBarrierResult(false, false));
        }
    }

    private static bool ResolveStreamCommit(
        bool participates,
        bool clean,
        bool otherStreamExplicitlyRequested,
        StreamSyncState streamState,
        StreamBarrierCapture capture)
    {
        if (participates)
        {
            if (clean && streamState.TryClearDirtyIfUnchanged(capture))
                return true;

            streamState.EnsureRequiresCleanEnqueueIfDirtyAndNoOpenWindow();
            return false;
        }

        return !otherStreamExplicitlyRequested && streamState.IsIdleClean;
    }

    private bool TryAdvanceRecordedGeneration(long observedGeneration)
    {
        while (true)
        {
            long current = Volatile.Read(ref _dirtyRecordedForGeneration);
            if (observedGeneration <= current)
                return false;

            if (Interlocked.CompareExchange(ref _dirtyRecordedForGeneration, observedGeneration, current) == current)
                return true;
        }
    }

    private void MarkDatabaseGenerationChanged(long observedGeneration)
    {
        TryAdvanceRecordedGeneration(observedGeneration);
        _unitsState.RecordWorkerPersistenceError();
        _unloadState.RecordWorkerPersistenceError();
    }

    private void MarkDatabaseGenerationChangedIfNotRecorded(long observedGeneration)
    {
        if (!TryAdvanceRecordedGeneration(observedGeneration))
            return;

        _unitsState.RecordWorkerPersistenceError();
        _unloadState.RecordWorkerPersistenceError();
    }

    private void MarkParticipatingStreamsRejectedIfDirty(DataSyncBarrierRequest barrier)
    {
        if (barrier.UsesExplicitWindow || barrier.HasOtp)
            _unitsState.EnsureRequiresCleanEnqueueIfDirtyAndNoOpenWindow();
        if (barrier.UsesExplicitWindow || barrier.HasUnload)
            _unloadState.EnsureRequiresCleanEnqueueIfDirtyAndNoOpenWindow();
    }

    private async Task HandlePurgeItemAsync(WorkItem item, CancellationToken ct)
    {
        if (item.RequestToken.IsCancellationRequested)
        {
            item.Completion?.TrySetCanceled(item.RequestToken);
            return;
        }

        try
        {
            await ExecutePurgeIfDueCoreAsync(ct).ConfigureAwait(false);
            item.Completion?.TrySetResult();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            item.Completion?.TrySetResult();
            throw;
        }
    }

    private async Task ExecutePurgeIfDueCoreAsync(CancellationToken ct)
    {
        DateTime nowLocal = _timeProvider.GetLocalNow().DateTime;
        DateOnly today = DateOnly.FromDateTime(nowLocal.Date);
        if (today <= _lastPurgedDate)
            return;

        try
        {
            HistoryPurgeResult result = await _store!.PurgeExpiredAsync(nowLocal, ct).ConfigureAwait(false);
            _lastPurgedDate = today;
            Volatile.Write(ref _lastPurgedDayNumber, today.DayNumber);

            if (result.DeletedUnits > 0 || result.DeletedUnloadRuns > 0)
            {
                _errorLogger.LogDiagnostic(
                    $"[HistoryPersistenceCoordinator] Purged {result.DeletedUnits} expired unit(s) and " +
                    $"{result.DeletedUnloadRuns} unload run(s) prior to {result.CutoffLocal:yyyy-MM-dd HH:mm:ss}.");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref _storeDisposed) != 0)
        {
            // Store already disposed during shutdown.
        }
        catch (Exception ex)
        {
            _errorLogger.LogException(ex, "HistoryPersistenceCoordinator.PurgeExpiredAsync");
        }
    }

    private async Task FlushAndDisposeCoreAsync(TimeSpan timeout)
    {
        TimeSpan effectiveDrainTimeout = timeout > TimeSpan.Zero ? timeout : TimeSpan.Zero;
        TimeSpan totalBudget = effectiveDrainTimeout + ForceCancelWaitTimeout;
        long startTimestamp = Stopwatch.GetTimestamp();

        CancelCtsSafe(_timerCts);
        _channel?.Writer.TryComplete();

        bool drainedCleanly = false;
        if (_workerTask is not null)
        {
            if (effectiveDrainTimeout > TimeSpan.Zero || _workerTask.IsCompleted)
            {
                try
                {
                    await _workerTask.WaitAsync(effectiveDrainTimeout).ConfigureAwait(false);
                    drainedCleanly = true;
                }
                catch (TimeoutException)
                {
                    // Drain exceeded timeout; cancel worker below.
                }
                catch (Exception ex)
                {
                    _errorLogger.LogException(ex, "HistoryPersistenceCoordinator.FlushAndDisposeAsync");
                }
            }

            if (!drainedCleanly && !_workerTask.IsCompleted)
            {
                CancelCtsSafe(_workerCts);
            }
        }

        Task? pendingWorker = _workerTask is { IsCompleted: false } ? _workerTask : null;
        Task? pendingTimer = _timerTask is { IsCompleted: false } ? _timerTask : null;
        if (pendingWorker is not null || pendingTimer is not null)
        {
            TimeSpan cancelWaitTimeout = GetRemainingBudget(totalBudget, startTimestamp);
            if (cancelWaitTimeout > ForceCancelWaitTimeout)
            {
                cancelWaitTimeout = ForceCancelWaitTimeout;
            }

            if (cancelWaitTimeout > TimeSpan.Zero)
            {
                Task waitTarget = (pendingWorker, pendingTimer) switch
                {
                    (not null, not null) => Task.WhenAll(pendingWorker, pendingTimer),
                    (not null, null) => pendingWorker,
                    (null, not null) => pendingTimer,
                    _ => Task.CompletedTask
                };

                try
                {
                    await waitTarget.WaitAsync(cancelWaitTimeout).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Best-effort wait within shared shutdown deadline before disposing store.
                }
            }
        }

        if (drainedCleanly && _store is not null)
        {
            TimeSpan flushBudget = GetRemainingBudget(totalBudget, startTimestamp);
            if (flushBudget > TimeSpan.Zero)
            {
                try
                {
                    using var flushCts = new CancellationTokenSource(flushBudget);
                    await _store.FlushAsync(flushCts.Token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _errorLogger.LogException(ex, "HistoryPersistenceCoordinator.FlushAsync");
                }
            }
        }

        if (Interlocked.Exchange(ref _storeDisposed, 1) == 0 && _store is not null)
        {
            try
            {
                if (_store is SqliteHistoryStore sqliteStore)
                {
                    TimeSpan remainingBudget = GetRemainingBudget(totalBudget, startTimestamp);
                    TimeSpan storeDisposeTimeout = !drainedCleanly && remainingBudget < MinimumInFlightStoreDisposeTimeout
                        ? MinimumInFlightStoreDisposeTimeout
                        : remainingBudget;
                    sqliteStore.DisposeWithTimeout(storeDisposeTimeout);
                }
                else
                {
                    _store.Dispose();
                }
            }
            catch (Exception ex)
            {
                _errorLogger.LogException(ex, "HistoryPersistenceCoordinator.StoreDispose");
            }
        }

        DisposeCtsAfterTask(_timerCts, _timerTask);
        DisposeCtsAfterTask(_workerCts, _workerTask);
    }

    private static TimeSpan GetRemainingBudget(TimeSpan totalBudget, long startTimestamp)
    {
        TimeSpan remaining = totalBudget - Stopwatch.GetElapsedTime(startTimestamp);
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    private void DrainUnprocessedCompletions()
    {
        if (_channel is null)
            return;

        while (_channel.Reader.TryRead(out WorkItem leftover))
        {
            ResolveUncompletedWorkItem(leftover);
        }
    }

    private static void ResolveUncompletedWorkItem(in WorkItem item)
    {
        if (item.Completion is { } completion)
        {
            if (item.RequestToken.IsCancellationRequested)
            {
                completion.TrySetCanceled(item.RequestToken);
            }
            else
            {
                completion.TrySetResult();
            }
        }

        item.Barrier?.Completion.TrySetResult(new DataSyncBarrierResult(false, false));
    }

    private void HandleChannelDrop(int recordCount, string kindLabel)
    {
        if (Volatile.Read(ref _shutdownStarted) != 0)
            return;

        long totalDroppedBatches = Interlocked.Increment(ref _droppedBatchCount);
        long totalDroppedRecords = Interlocked.Add(ref _droppedRecordCount, recordCount);

        LogThrottledDropDiagnostic(
            $"[HistoryPersistenceCoordinator] Write channel saturated (capacity {ChannelCapacity}); " +
            $"dropped {kindLabel} batch of {recordCount} record(s) " +
            $"(total dropped batches={totalDroppedBatches}, total dropped records={totalDroppedRecords}).");
    }

    private void LogThrottledDropDiagnostic(string message)
    {
        long nowTicks = _timeProvider.GetUtcNow().UtcTicks;
        long lastTicks = Volatile.Read(ref _lastDropLogUtcTicks);
        if (lastTicks == long.MinValue || nowTicks - lastTicks >= DropDiagnosticThrottleInterval.Ticks)
        {
            if (Interlocked.CompareExchange(ref _lastDropLogUtcTicks, nowTicks, lastTicks) == lastTicks)
            {
                _errorLogger.LogDiagnostic(message);
            }
        }
    }

    private StreamSyncState? ResolveStreamState(string? streamKind)
    {
        if (IsStreamKind(streamKind, StreamKindOtp))
            return _unitsState;
        if (IsStreamKind(streamKind, StreamKindUnload))
            return _unloadState;
        return null;
    }

    private static bool IsStreamKind(string? streamKind, string targetKind) =>
        !string.IsNullOrWhiteSpace(streamKind) &&
        streamKind.AsSpan().Trim().Equals(targetKind, StringComparison.OrdinalIgnoreCase);

    private static bool IsValidCheckpoint(SyncCheckpoint? checkpoint) =>
        checkpoint is not null &&
        !string.IsNullOrWhiteSpace(checkpoint.Machine) &&
        !string.IsNullOrWhiteSpace(checkpoint.StreamKind);

    private static void ComputeParticipatingStreams(
        IReadOnlyList<SyncCheckpoint>? checkpoints,
        out bool hasOtp,
        out bool hasUnload)
    {
        hasOtp = false;
        hasUnload = false;
        if (checkpoints is null)
            return;

        foreach (var cp in checkpoints)
        {
            if (!IsValidCheckpoint(cp))
                continue;

            if (IsStreamKind(cp.StreamKind, StreamKindOtp))
                hasOtp = true;
            else if (IsStreamKind(cp.StreamKind, StreamKindUnload))
                hasUnload = true;
        }
    }

    private static void AddCoalescedCheckpoints(
        Dictionary<CheckpointKey, SyncCheckpoint> coalesced,
        IReadOnlyList<SyncCheckpoint>? checkpoints)
    {
        if (checkpoints is null)
            return;

        foreach (var cp in checkpoints)
        {
            if (!IsValidCheckpoint(cp))
                continue;

            coalesced[new CheckpointKey(cp.Machine.Trim(), cp.StreamKind.Trim())] = cp;
        }
    }

    private static void CancelCtsSafe(CancellationTokenSource? cts)
    {
        if (cts is null)
            return;

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static void DisposeCtsAfterTask(CancellationTokenSource? cts, Task? task)
    {
        if (cts is null)
            return;

        if (task is null || task.IsCompleted)
        {
            if (task is { IsFaulted: true })
            {
                _ = task.Exception;
            }
            DisposeCtsSafe(cts);
            return;
        }

        _ = task.ContinueWith(
            static (t, state) =>
            {
                _ = t.Exception;
                DisposeCtsSafe((CancellationTokenSource)state!);
            },
            cts,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private static void DisposeCtsSafe(CancellationTokenSource? cts)
    {
        if (cts is null)
            return;

        try
        {
            cts.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private readonly record struct StreamBarrierCapture(
        long BaselineEpoch,
        bool HadOpenWindow,
        bool RequiresCleanEnqueueAtCapture);

    private sealed class StreamSyncState
    {
        private readonly Lock _gate = new();
        private int _dropDirty;
        private long _failureEpoch;
        private long _windowBaselineEpoch;
        private bool _hasOpenWindow;
        private bool _requiresCleanEnqueue;

        public bool IsDirty => Volatile.Read(ref _dropDirty) != 0;

        public bool IsIdleClean
        {
            get
            {
                lock (_gate)
                {
                    return _dropDirty == 0 &&
                           !_requiresCleanEnqueue &&
                           (!_hasOpenWindow || _windowBaselineEpoch == _failureEpoch);
                }
            }
        }

        public void RecordWorkerPersistenceError()
        {
            lock (_gate)
            {
                MarkErrorLocked();
            }
        }

        public bool TryEnqueue<TWork>(ChannelWriter<TWork> writer, TWork item, Func<bool> isShuttingDown)
        {
            lock (_gate)
            {
                long epochBefore = _failureEpoch;
                if (writer.TryWrite(item))
                {
                    if (!_hasOpenWindow)
                    {
                        _windowBaselineEpoch = epochBefore;
                        _hasOpenWindow = true;
                        _requiresCleanEnqueue = false;
                    }
                    return true;
                }

                if (!isShuttingDown())
                {
                    MarkErrorLocked();
                }

                return false;
            }
        }

        public long BeginExplicitWindow()
        {
            lock (_gate)
            {
                _hasOpenWindow = true;
                _windowBaselineEpoch = _failureEpoch;
                _requiresCleanEnqueue = false;
                return _failureEpoch;
            }
        }

        public void AbortOpenWindow()
        {
            lock (_gate)
            {
                _hasOpenWindow = false;
                if (_dropDirty != 0)
                {
                    _requiresCleanEnqueue = true;
                }
            }
        }

        public StreamBarrierCapture CaptureBarrierSnapshot()
        {
            lock (_gate)
            {
                bool hadOpen = _hasOpenWindow;
                bool requiresCleanAtCapture = _requiresCleanEnqueue;
                long baseline = hadOpen ? _windowBaselineEpoch : _failureEpoch;
                _hasOpenWindow = false;
                return new StreamBarrierCapture(baseline, hadOpen, requiresCleanAtCapture);
            }
        }

        public StreamBarrierCapture CaptureExplicitBarrierSnapshot(long expectedBaseline)
        {
            lock (_gate)
            {
                bool hasMatchingOpenWindow = _hasOpenWindow && _windowBaselineEpoch == expectedBaseline;
                bool requiresCleanAtCapture = !hasMatchingOpenWindow || _requiresCleanEnqueue;
                _hasOpenWindow = false;
                return new StreamBarrierCapture(expectedBaseline, hasMatchingOpenWindow, requiresCleanAtCapture);
            }
        }

        public void RestoreWindowOnEnqueueAbort(StreamBarrierCapture capture)
        {
            lock (_gate)
            {
                if (capture.HadOpenWindow &&
                    !_hasOpenWindow &&
                    !capture.RequiresCleanEnqueueAtCapture &&
                    _failureEpoch == capture.BaselineEpoch)
                {
                    _windowBaselineEpoch = capture.BaselineEpoch;
                    _hasOpenWindow = true;
                }
                else if (_dropDirty != 0 && !_hasOpenWindow)
                {
                    _requiresCleanEnqueue = true;
                }

                if (capture.RequiresCleanEnqueueAtCapture)
                {
                    _requiresCleanEnqueue = true;
                }
            }
        }

        public bool IsCleanForBarrier(StreamBarrierCapture capture)
        {
            lock (_gate)
            {
                return !capture.RequiresCleanEnqueueAtCapture &&
                       !_requiresCleanEnqueue &&
                       _failureEpoch == capture.BaselineEpoch;
            }
        }

        public bool TryClearDirtyIfUnchanged(StreamBarrierCapture capture)
        {
            lock (_gate)
            {
                if (!capture.RequiresCleanEnqueueAtCapture &&
                    !_requiresCleanEnqueue &&
                    _failureEpoch == capture.BaselineEpoch)
                {
                    Volatile.Write(ref _dropDirty, 0);
                    return true;
                }

                return false;
            }
        }

        public void EnsureRequiresCleanEnqueueIfDirtyAndNoOpenWindow()
        {
            lock (_gate)
            {
                if (_dropDirty != 0 && !_hasOpenWindow)
                {
                    _requiresCleanEnqueue = true;
                }
            }
        }

        private void MarkErrorLocked()
        {
            Volatile.Write(ref _dropDirty, 1);
            _failureEpoch++;
            _requiresCleanEnqueue = true;
        }
    }

    private readonly record struct CheckpointKey(string Machine, string StreamKind)
    {
        public bool Equals(CheckpointKey other) =>
            string.Equals(Machine, other.Machine, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(StreamKind, other.StreamKind, StringComparison.OrdinalIgnoreCase);

        public override int GetHashCode() =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(Machine),
                StringComparer.OrdinalIgnoreCase.GetHashCode(StreamKind));
    }

    private sealed record DataSyncBarrierRequest(
        SyncCheckpoint[] Checkpoints,
        long ExpectedDbGeneration,
        bool UsesExplicitWindow,
        bool HasOtp,
        bool HasUnload,
        StreamBarrierCapture UnitsCapture,
        StreamBarrierCapture UnloadCapture,
        TaskCompletionSource<DataSyncBarrierResult> Completion,
        CancellationToken RequestToken);

    private enum WorkItemKind : byte
    {
        Units = 0,
        UnloadRuns = 1,
        PurgeIfDue = 2,
        SyncCheckpoints = 3,
        DataSyncBarrier = 4
    }

    private readonly record struct WorkItem(
        WorkItemKind Kind,
        UnitRecord[]? Units = null,
        UnloadRecordInfo[]? UnloadRuns = null,
        SyncCheckpoint[]? Checkpoints = null,
        long ExpectedDbGeneration = 0,
        DataSyncBarrierRequest? Barrier = null,
        TaskCompletionSource? Completion = null,
        CancellationToken RequestToken = default)
    {
        public static WorkItem CreateUnits(UnitRecord[] units) =>
            new(WorkItemKind.Units, Units: units);

        public static WorkItem CreateUnloadRuns(UnloadRecordInfo[] runs) =>
            new(WorkItemKind.UnloadRuns, UnloadRuns: runs);

        public static WorkItem CreateSyncCheckpoints(SyncCheckpoint[] checkpoints, long expectedDbGeneration) =>
            new(WorkItemKind.SyncCheckpoints, Checkpoints: checkpoints, ExpectedDbGeneration: expectedDbGeneration);

        public static WorkItem CreateDataSyncBarrier(DataSyncBarrierRequest barrier) =>
            new(WorkItemKind.DataSyncBarrier, Barrier: barrier);

        public static WorkItem CreatePurge(TaskCompletionSource? completion = null, CancellationToken requestToken = default) =>
            new(WorkItemKind.PurgeIfDue, Completion: completion, RequestToken: requestToken);
    }
}
