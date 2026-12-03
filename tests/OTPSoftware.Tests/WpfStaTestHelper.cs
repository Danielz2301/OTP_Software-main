using System.IO.Packaging;
using System.Windows;
using System.Windows.Threading;

namespace OTPSoftware.Tests;

/// <summary>
/// Provides a single shared STA WPF <see cref="System.Windows.Threading.Dispatcher"/> thread and cached English resources for tests.
/// </summary>
public static class WpfStaTestHelper
{
    private static readonly Lazy<Dispatcher> SharedDispatcher = new(
        CreateStaDispatcher,
        LazyThreadSafetyMode.ExecutionAndPublication);

    private static readonly Lazy<ResourceDictionary> SharedEnglishDictionary = new(
        LoadEnglishDictionaryOnStaThread,
        LazyThreadSafetyMode.ExecutionAndPublication);

    static WpfStaTestHelper()
    {
        // Ensure pack:// URI scheme is registered before any test initializes WPF resources or LocalizationService.
        _ = PackUriHelper.UriSchemePack;
    }

    /// <summary>
    /// Gets the shared dedicated STA WPF <see cref="System.Windows.Threading.Dispatcher"/>.
    /// The dispatcher stays alive for the lifetime of the test host to avoid WPF static dispatcher corruption across xUnit tests.
    /// </summary>
    public static Dispatcher Dispatcher => SharedDispatcher.Value;

    /// <summary>
    /// Gets a reusable <see cref="ResourceDictionary"/> loaded from <c>Strings.en.xaml</c>.
    /// </summary>
    public static ResourceDictionary EnglishStringsDictionary => SharedEnglishDictionary.Value;

    /// <summary>
    /// Executes an asynchronous delegate on the shared STA WPF dispatcher thread and awaits its completion.
    /// </summary>
    public static Task RunAsync(Func<Task> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        return RunCoreAsync(action);
    }

    /// <summary>
    /// Executes a synchronous delegate on the shared STA WPF dispatcher thread and awaits its completion.
    /// </summary>
    public static Task RunAsync(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (Dispatcher.CheckAccess())
        {
            try
            {
                action();
                return Task.CompletedTask;
            }
            catch (Exception ex)
            {
                return Task.FromException(ex);
            }
        }

        return Dispatcher.InvokeAsync(action).Task;
    }

    private static async Task RunCoreAsync(Func<Task> action)
    {
        if (Dispatcher.CheckAccess())
        {
            await action().ConfigureAwait(false);
            return;
        }

        Task innerTask = await Dispatcher.InvokeAsync(action).Task.ConfigureAwait(false);
        await innerTask.ConfigureAwait(false);
    }

    private static Dispatcher CreateStaDispatcher()
    {
        using var ready = new ManualResetEventSlim(false);
        Dispatcher? dispatcher = null;
        Exception? startupError = null;

        var thread = new Thread(() =>
        {
            try
            {
                var currentDispatcher = Dispatcher.CurrentDispatcher;
                SynchronizationContext.SetSynchronizationContext(
                    new DispatcherSynchronizationContext(currentDispatcher));
                dispatcher = currentDispatcher;
            }
            catch (Exception ex)
            {
                startupError = ex;
            }
            finally
            {
                ready.Set();
            }

            if (startupError is null)
            {
                Dispatcher.Run();
            }
        })
        {
            IsBackground = true,
            Name = "WpfStaTestHelper.DispatcherThread"
        };

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        ready.Wait();

        if (startupError is not null)
        {
            throw new InvalidOperationException("Failed to initialize WPF STA Dispatcher thread.", startupError);
        }

        return dispatcher ?? throw new InvalidOperationException("WPF STA Dispatcher was not initialized.");
    }

    private static ResourceDictionary LoadEnglishDictionaryOnStaThread()
    {
        if (Dispatcher.CheckAccess())
        {
            return LoadEnglishDictionaryCore();
        }

        return Dispatcher.Invoke(LoadEnglishDictionaryCore);
    }

    private static ResourceDictionary LoadEnglishDictionaryCore()
    {
        var uri = new Uri("/OTPSoftware.App;component/Resources/Languages/Strings.en.xaml", UriKind.Relative);
        if (Application.LoadComponent(uri) is ResourceDictionary dict)
        {
            return dict;
        }

        throw new InvalidOperationException("Failed to load Strings.en.xaml ResourceDictionary.");
    }
}
