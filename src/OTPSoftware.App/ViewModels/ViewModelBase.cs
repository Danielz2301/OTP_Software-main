using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using OTPSoftware.App.Services;

namespace OTPSoftware.App.ViewModels;

/// <summary>
/// Base class for WPF MVVM ViewModels providing <see cref="INotifyPropertyChanged"/> notifications.
/// </summary>
public abstract class ViewModelBase : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected virtual void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    /// <summary>
    /// Marshals <see cref="ICommand.CanExecuteChanged"/> onto the UI dispatcher when called off-UI-thread,
    /// or invokes synchronously when already on the UI thread or running headless without a dispatcher.
    /// </summary>
    internal static void DispatchCanExecuteChanged(
        object sender,
        EventHandler? currentHandler,
        Func<EventHandler?> latestHandlerAccessor,
        Dispatcher? dispatcherOverride = null)
    {
        if (currentHandler is null)
            return;

        Dispatcher? dispatcher = dispatcherOverride ?? Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            if (!dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
            {
                _ = dispatcher.BeginInvoke(() => latestHandlerAccessor()?.Invoke(sender, EventArgs.Empty));
            }
            return;
        }

        currentHandler.Invoke(sender, EventArgs.Empty);
    }
}

/// <summary>
/// Synchronous <see cref="ICommand"/> implementation supporting both parameterless and parameterized delegates.
/// </summary>
public sealed class RelayCommand : ICommand
{
    private readonly Action<object?> _execute;
    private readonly Func<object?, bool>? _canExecute;

    public RelayCommand(Action execute, Func<bool>? canExecute = null)
        : this(execute, canExecute, uiDispatcher: null)
    {
    }

    public RelayCommand(Action<object?> execute, Func<object?, bool>? canExecute = null)
        : this(execute, canExecute, uiDispatcher: null)
    {
    }

    internal RelayCommand(Action execute, Func<bool>? canExecute, Dispatcher? uiDispatcher)
    {
        ArgumentNullException.ThrowIfNull(execute);
        _execute = _ => execute();
        if (canExecute is not null) _canExecute = _ => canExecute();
        UiDispatcherOverride = uiDispatcher;
    }

    internal RelayCommand(Action<object?> execute, Func<object?, bool>? canExecute, Dispatcher? uiDispatcher)
    {
        ArgumentNullException.ThrowIfNull(execute);
        _execute = execute;
        _canExecute = canExecute;
        UiDispatcherOverride = uiDispatcher;
    }

    internal Dispatcher? UiDispatcherOverride { get; set; }

    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter) => _canExecute?.Invoke(parameter) ?? true;

    public void Execute(object? parameter) => _execute(parameter);

    public void RaiseCanExecuteChanged() =>
        ViewModelBase.DispatchCanExecuteChanged(this, CanExecuteChanged, () => CanExecuteChanged, UiDispatcherOverride);
}

/// <summary>
/// Asynchronous <see cref="ICommand"/> implementation guarding against concurrent re-execution.
/// </summary>
public sealed class AsyncRelayCommand : ICommand
{
    private readonly Func<object?, Task> _execute;
    private readonly Func<object?, bool>? _canExecute;
    private readonly Action<Exception>? _onError;
    private int _isExecuting;

    public AsyncRelayCommand(Func<Task> execute, Func<bool>? canExecute = null, Action<Exception>? onError = null)
        : this(execute, canExecute, onError, uiDispatcher: null)
    {
    }

    public AsyncRelayCommand(Func<object?, Task> execute, Func<object?, bool>? canExecute = null, Action<Exception>? onError = null)
        : this(execute, canExecute, onError, uiDispatcher: null)
    {
    }

    internal AsyncRelayCommand(Func<Task> execute, Func<bool>? canExecute, Action<Exception>? onError, Dispatcher? uiDispatcher)
    {
        ArgumentNullException.ThrowIfNull(execute);
        _execute = _ => execute();
        if (canExecute is not null) _canExecute = _ => canExecute();
        _onError = onError;
        UiDispatcherOverride = uiDispatcher;
    }

    internal AsyncRelayCommand(Func<object?, Task> execute, Func<object?, bool>? canExecute, Action<Exception>? onError, Dispatcher? uiDispatcher)
    {
        ArgumentNullException.ThrowIfNull(execute);
        _execute = execute;
        _canExecute = canExecute;
        _onError = onError;
        UiDispatcherOverride = uiDispatcher;
    }

    internal Dispatcher? UiDispatcherOverride { get; set; }

    public bool IsExecuting => Volatile.Read(ref _isExecuting) != 0;

    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter) =>
        Volatile.Read(ref _isExecuting) == 0 && (_canExecute?.Invoke(parameter) ?? true);

    public async void Execute(object? parameter)
    {
        try
        {
            await ExecuteAsync(parameter);
        }
        catch (Exception ex)
        {
            ReportExecutionError(ex, "Unhandled AsyncRelayCommand exception");
        }
    }

    public async Task ExecuteAsync(object? parameter = null)
    {
        if (!(_canExecute?.Invoke(parameter) ?? true)) return;
        if (Interlocked.CompareExchange(ref _isExecuting, 1, 0) != 0) return;

        try
        {
            RaiseCanExecuteChanged();
            await _execute(parameter);
        }
        catch (OperationCanceledException)
        {
            // Expected cancellation during refresh/shutdown; do not surface as an error.
        }
        catch (Exception ex)
        {
            ReportExecutionError(ex, "AsyncRelayCommand execution failed");
        }
        finally
        {
            Volatile.Write(ref _isExecuting, 0);
            try
            {
                RaiseCanExecuteChanged();
            }
            catch (Exception ex)
            {
                ReportExecutionError(ex, "AsyncRelayCommand RaiseCanExecuteChanged failed");
            }
        }
    }

    public void RaiseCanExecuteChanged() =>
        ViewModelBase.DispatchCanExecuteChanged(this, CanExecuteChanged, () => CanExecuteChanged, UiDispatcherOverride);

    private void ReportExecutionError(Exception ex, string traceContext)
    {
        System.Diagnostics.Trace.TraceError($"{traceContext}: {ex}");
        if (_onError is not null)
        {
            try
            {
                _onError(ex);
            }
            catch (Exception logEx)
            {
                System.Diagnostics.Trace.TraceError($"AsyncRelayCommand _onError failure: {logEx}");
            }
        }
        else
        {
            try
            {
                ErrorLoggerService.Default.LogException(ex, "AsyncRelayCommand");
            }
            catch
            {
            }
        }
    }
}
