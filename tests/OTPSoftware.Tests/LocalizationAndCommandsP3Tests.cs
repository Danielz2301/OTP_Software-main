using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using System.Xml.Linq;
using OTPSoftware.App.Interfaces;
using OTPSoftware.App.Services;
using OTPSoftware.App.ViewModels;
using OTPSoftware.Core.Display;
using OTPSoftware.Core.Models;
using OTPSoftware.Core.Services;
using Xunit;

namespace OTPSoftware.Tests;

public sealed class LocalizationAndCommandsP3Tests : IDisposable
{
    private readonly List<string> _tempDirs = [];
    private readonly List<IDisposable> _disposables = [];

    public void Dispose()
    {
        for (int i = _disposables.Count - 1; i >= 0; i--)
        {
            try
            {
                _disposables[i].Dispose();
            }
            catch
            {
            }
        }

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
        string dir = Path.Combine(Path.GetTempPath(), "OTP_P3_T3_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    private T Track<T>(T disposable) where T : IDisposable
    {
        _disposables.Add(disposable);
        return disposable;
    }

    [Fact]
    public async Task LocalizationService_SetLanguage_AppliesResourcesBeforeRaisingEvent_AndPreservesLatestGenerationOrder()
    {
        var enMap = LoadRepoStringMap("en");
        var viMap = LoadRepoStringMap("vi");
        var zhMap = LoadRepoStringMap("zh");

        FrozenDictionary<string, string> LoadMap(string code) => code switch
        {
            "vi" => viMap,
            "zh" => zhMap,
            _ => enMap
        };

        await WpfStaTestHelper.RunAsync(async () =>
        {
            int uiThreadId = Environment.CurrentManagedThreadId;
            var rootResources = new ResourceDictionary();
            var uiQueue = new ConcurrentQueue<Action>();

            var svc = new LocalizationService(
                "en",
                LoadMap,
                action => uiQueue.Enqueue(action),
                () => Environment.CurrentManagedThreadId == uiThreadId)
            {
                TargetResourcesOverride = rootResources
            };

            var observedEvents = new List<(string Language, int ThreadId, string? ResourceTitle, string ServiceTitle)>();
            svc.LanguageChanged += (_, lang) =>
            {
                observedEvents.Add((
                    lang,
                    Environment.CurrentManagedThreadId,
                    rootResources["Window_Title"] as string,
                    svc.Get("Window_Title")));
            };

            await Task.Run(() =>
            {
                Assert.NotEqual(uiThreadId, Environment.CurrentManagedThreadId);
                Assert.True(svc.SetLanguage("zh"));
                Assert.True(svc.SetLanguage("vi"));
            });

            // (a) LanguageChanged must NOT fire on the background thread before UI dispatcher drains.
            Assert.Empty(observedEvents);
            Assert.Equal(2, uiQueue.Count);
            Assert.Empty(rootResources.MergedDictionaries);

            while (uiQueue.TryDequeue(out Action? work))
            {
                work();
            }

            // (b) MergedDictionaries must already be switched to "vi" before LanguageChanged fires.
            // (c) Stale "zh" generation is coalesced/dropped so final observed language is "vi".
            var delivered = Assert.Single(observedEvents);
            Assert.Equal("vi", delivered.Language);
            Assert.Equal(uiThreadId, delivered.ThreadId);
            Assert.Equal(viMap["Window_Title"], delivered.ResourceTitle);
            Assert.Equal(viMap["Window_Title"], delivered.ServiceTitle);
            Assert.Equal("vi", svc.CurrentLanguage);
            Assert.Equal(viMap["Window_Title"], rootResources["Window_Title"] as string);

            // Stale background callback queued before a newer UI-thread SetLanguage("en") must not overwrite "en".
            observedEvents.Clear();
            await Task.Run(() => Assert.True(svc.SetLanguage("zh")));
            Assert.Empty(observedEvents);
            Assert.Single(uiQueue);

            Assert.True(svc.SetLanguage("en"));
            var uiEvent = Assert.Single(observedEvents);
            Assert.Equal("en", uiEvent.Language);
            Assert.Equal(enMap["Window_Title"], uiEvent.ResourceTitle);

            while (uiQueue.TryDequeue(out Action? staleWork))
            {
                staleWork();
            }

            Assert.Single(observedEvents);
            Assert.Equal("en", svc.CurrentLanguage);
            Assert.Equal(enMap["Window_Title"], rootResources["Window_Title"] as string);
        });
    }

    [Fact]
    public async Task LocalizationService_DoesNotPoisonCacheOnTransientEmptyLoad_AndCleansPriorOverlay()
    {
        var enMap = LoadRepoStringMap("en");
        var viMap = LoadRepoStringMap("vi");
        var zhMap = LoadRepoStringMap("zh");

        int zhAttempts = 0;
        int viAttempts = 0;
        FrozenDictionary<string, string> FlakyLoader(string code)
        {
            if (code == "zh")
            {
                int attempt = Interlocked.Increment(ref zhAttempts);
                if (attempt == 1)
                    throw new IOException("Simulated transient file lock while reading Strings.zh.xaml.");
                return zhMap;
            }

            if (code == "vi")
            {
                int attempt = Interlocked.Increment(ref viAttempts);
                return attempt == 1 ? FrozenDictionary<string, string>.Empty : viMap;
            }

            return enMap;
        }

        var svc = new LocalizationService("en", FlakyLoader, uiDispatcherPoster: null);

        // First "zh" throws transiently -> falls back to English without poisoning.
        Assert.True(svc.SetLanguage("zh"));
        Assert.Equal(enMap["Window_Title"], svc.Get("Window_Title"));

        // Second "zh" succeeds and returns Chinese translation.
        Assert.True(svc.SetLanguage("zh"));
        Assert.Equal(zhMap["Window_Title"], svc.Get("Window_Title"));

        // Subsequent switch back to "zh" uses cached non-empty map without reloading.
        Assert.True(svc.SetLanguage("en"));
        Assert.True(svc.SetLanguage("zh"));
        Assert.Equal(2, zhAttempts);

        // First "vi" returns empty -> falls back to English without poisoning.
        Assert.True(svc.SetLanguage("vi"));
        Assert.Equal(enMap["Window_Title"], svc.Get("Window_Title"));

        // Second "vi" succeeds and returns Vietnamese translation.
        Assert.True(svc.SetLanguage("vi"));
        Assert.Equal(viMap["Window_Title"], svc.Get("Window_Title"));
        Assert.True(svc.SetLanguage("en"));
        Assert.True(svc.SetLanguage("vi"));
        Assert.Equal(2, viAttempts);

        // Also verify GetOrLoadFromCache directly on an isolated ConcurrentDictionary.
        var isolatedCache = new ConcurrentDictionary<string, FrozenDictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        int cacheLoaderCalls = 0;
        FrozenDictionary<string, string> CacheProbe(string c) => Interlocked.Increment(ref cacheLoaderCalls) switch
        {
            1 => throw new IOException("Transient error"),
            2 => FrozenDictionary<string, string>.Empty,
            _ => zhMap
        };

        Assert.Empty(LocalizationService.GetOrLoadFromCache(isolatedCache, "zh", CacheProbe));
        Assert.False(isolatedCache.ContainsKey("zh"));
        Assert.Empty(LocalizationService.GetOrLoadFromCache(isolatedCache, "zh", CacheProbe));
        Assert.False(isolatedCache.ContainsKey("zh"));
        Assert.Equal(zhMap["Window_Title"], LocalizationService.GetOrLoadFromCache(isolatedCache, "zh", CacheProbe)["Window_Title"]);
        Assert.True(isolatedCache.ContainsKey("zh"));
        Assert.Equal(zhMap["Window_Title"], LocalizationService.GetOrLoadFromCache(isolatedCache, "zh", CacheProbe)["Window_Title"]);
        Assert.Equal(3, cacheLoaderCalls);

        // Verify OverlayMarkerKey allows a fresh LocalizationService instance to clean up prior overlays.
        await WpfStaTestHelper.RunAsync(() =>
        {
            var sharedResources = new ResourceDictionary();
            FrozenDictionary<string, string> RepoLoader(string c) => c switch
            {
                "zh" => zhMap,
                "vi" => viMap,
                _ => enMap
            };

            var svc1 = new LocalizationService("en", RepoLoader, uiDispatcherPoster: null)
            {
                TargetResourcesOverride = sharedResources
            };
            Assert.True(svc1.SetLanguage("zh"));
            Assert.Single(sharedResources.MergedDictionaries, d => d.Contains(LocalizationService.OverlayMarkerKey));
            Assert.Equal(zhMap["Window_Title"], sharedResources["Window_Title"] as string);

            // Second instance switching to "en" must remove svc1's marked "zh" overlay.
            var svc2 = new LocalizationService("en", RepoLoader, uiDispatcherPoster: null)
            {
                TargetResourcesOverride = sharedResources
            };
            Assert.True(svc2.SetLanguage("en"));
            Assert.DoesNotContain(sharedResources.MergedDictionaries, d => d.Contains(LocalizationService.OverlayMarkerKey));
            Assert.Equal(enMap["Window_Title"], sharedResources["Window_Title"] as string);

            // Third instance switching from svc1's "zh" overlay directly to "vi" must leave only the "vi" overlay.
            Assert.True(svc1.SetLanguage("zh"));
            Assert.Equal(zhMap["Window_Title"], sharedResources["Window_Title"] as string);

            var svc3 = new LocalizationService("en", RepoLoader, uiDispatcherPoster: null)
            {
                TargetResourcesOverride = sharedResources
            };
            Assert.True(svc3.SetLanguage("vi"));
            Assert.Single(sharedResources.MergedDictionaries, d => d.Contains(LocalizationService.OverlayMarkerKey));
            Assert.Equal(viMap["Window_Title"], sharedResources["Window_Title"] as string);
        });
    }

    [Fact]
    public async Task StringsXaml_ChartLeadingSpaceKeys_HaveXmlSpacePreserve_AndDeadMesDetailLoadingRemoved()
    {
        string langDir = ResolveLanguagesDirectory();
        XNamespace xNs = "http://schemas.microsoft.com/winfx/2006/xaml";

        int? syncedKeyCount = null;
        foreach (string lang in new[] { "en", "vi", "zh" })
        {
            string filePath = Path.Combine(langDir, $"Strings.{lang}.xaml");
            var doc = XDocument.Load(filePath, LoadOptions.PreserveWhitespace);
            var elementsByKey = (doc.Root?.Elements() ?? [])
                .Where(el => el.Attribute(xNs + "Key") is not null)
                .ToDictionary(el => el.Attribute(xNs + "Key")!.Value, el => el, StringComparer.Ordinal);

            foreach (string leadingSpaceKey in new[] { "Chart_SummaryTopFormat", "Chart_ParetoCutoffInfoFormat" })
            {
                Assert.True(elementsByKey.TryGetValue(leadingSpaceKey, out XElement? el), $"Missing '{leadingSpaceKey}' in Strings.{lang}.xaml");
                Assert.Equal("preserve", el!.Attribute(XNamespace.Xml + "space")?.Value);
                Assert.StartsWith(" | ", el.Value, StringComparison.Ordinal);
            }

            Assert.True(elementsByKey.Count >= 388, $"Expected at least 388 keys in Strings.{lang}.xaml, found {elementsByKey.Count}");
            syncedKeyCount ??= elementsByKey.Count;
            Assert.Equal(syncedKeyCount.Value, elementsByKey.Count);
            Assert.False(elementsByKey.ContainsKey("MesDetail_Loading"), $"Dead key 'MesDetail_Loading' should be removed from Strings.{lang}.xaml");
            Assert.True(elementsByKey.ContainsKey("DatePicker_OpenCalendarTooltip"), $"Key 'DatePicker_OpenCalendarTooltip' must remain in Strings.{lang}.xaml");
            Assert.False(string.IsNullOrWhiteSpace(elementsByKey["DatePicker_OpenCalendarTooltip"].Value));
        }

        // Also verify compiled BAML resources preserve leading " | " whitespace when loaded via Application.LoadComponent.
        await WpfStaTestHelper.RunAsync(() =>
        {
            foreach (string lang in new[] { "en", "vi", "zh" })
            {
                var uri = new Uri($"/OTPSoftware.App;component/Resources/Languages/Strings.{lang}.xaml", UriKind.Relative);
                var dict = Assert.IsType<ResourceDictionary>(Application.LoadComponent(uri));

                Assert.StartsWith(" | ", Assert.IsType<string>(dict["Chart_SummaryTopFormat"]), StringComparison.Ordinal);
                Assert.StartsWith(" | ", Assert.IsType<string>(dict["Chart_ParetoCutoffInfoFormat"]), StringComparison.Ordinal);
                Assert.False(dict.Contains("MesDetail_Loading"));
                Assert.True(dict.Contains("DatePicker_OpenCalendarTooltip"));
            }
        });
    }

    [Fact]
    public async Task AsyncRelayCommand_ThrowingCanExecuteChangedSubscriber_DoesNotDeadlockIsExecuting()
    {
        var loggedErrors = new List<Exception>();
        int executeCalls = 0;
        var cmd = new AsyncRelayCommand(
            () =>
            {
                executeCalls++;
                return Task.CompletedTask;
            },
            onError: ex => loggedErrors.Add(ex));

        int startHandlerCalls = 0;
        cmd.CanExecuteChanged += (_, _) =>
        {
            if (Interlocked.Increment(ref startHandlerCalls) == 1)
            {
                throw new InvalidOperationException("Simulated CanExecuteChanged listener failure on start.");
            }
        };

        Exception? escaped = await Record.ExceptionAsync(() => cmd.ExecuteAsync());
        Assert.Null(escaped);
        Assert.False(cmd.IsExecuting);
        Assert.True(cmd.CanExecute(null));
        Assert.Single(loggedErrors);

        await cmd.ExecuteAsync();
        Assert.Equal(1, executeCalls);
        Assert.False(cmd.IsExecuting);
        Assert.True(cmd.CanExecute(null));

        // Also verify throwing in the finally CanExecuteChanged notification resets _isExecuting = 0 and never escapes.
        var finallyErrors = new List<Exception>();
        int finallyExecuteCalls = 0;
        var cmdFinally = new AsyncRelayCommand(
            () =>
            {
                finallyExecuteCalls++;
                return Task.CompletedTask;
            },
            onError: ex => finallyErrors.Add(ex));

        int finallyHandlerCalls = 0;
        cmdFinally.CanExecuteChanged += (_, _) =>
        {
            if (Interlocked.Increment(ref finallyHandlerCalls) == 2)
            {
                throw new InvalidOperationException("Simulated CanExecuteChanged listener failure in finally.");
            }
        };

        Exception? finallyEscaped = await Record.ExceptionAsync(() => cmdFinally.ExecuteAsync());
        Assert.Null(finallyEscaped);
        Assert.Equal(1, finallyExecuteCalls);
        Assert.False(cmdFinally.IsExecuting);
        Assert.True(cmdFinally.CanExecute(null));
        Assert.Single(finallyErrors);

        await cmdFinally.ExecuteAsync();
        Assert.Equal(2, finallyExecuteCalls);
        Assert.False(cmdFinally.IsExecuting);
    }

    [Fact]
    public async Task AsyncRelayCommand_AndRelayCommand_MarshalCanExecuteChangedToUiDispatcher_WhenCalledOffUiThread()
    {
        int uiThreadId = await WpfStaTestHelper.Dispatcher.InvokeAsync(() => Environment.CurrentManagedThreadId);

        // 1. Off-UI-thread marshalling against real WPF STA Dispatcher.
        await Task.Run(async () =>
        {
            Assert.NotEqual(uiThreadId, Environment.CurrentManagedThreadId);

            var relayTcs = new TaskCompletionSource<(int ThreadId, Dispatcher Dispatcher)>(TaskCreationOptions.RunContinuationsAsynchronously);
            var relayCmd = new RelayCommand(() => { }, canExecute: null, uiDispatcher: WpfStaTestHelper.Dispatcher);
            relayCmd.CanExecuteChanged += (_, _) =>
                relayTcs.TrySetResult((Environment.CurrentManagedThreadId, Dispatcher.CurrentDispatcher));

            relayCmd.RaiseCanExecuteChanged();
            var relayResult = await relayTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(uiThreadId, relayResult.ThreadId);
            Assert.Same(WpfStaTestHelper.Dispatcher, relayResult.Dispatcher);

            var asyncThreads = new ConcurrentQueue<int>();
            var asyncDoneTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var asyncCmd = new AsyncRelayCommand(
                async () => await Task.Delay(15).ConfigureAwait(false),
                canExecute: null,
                onError: null,
                uiDispatcher: WpfStaTestHelper.Dispatcher);
            asyncCmd.CanExecuteChanged += (_, _) =>
            {
                asyncThreads.Enqueue(Environment.CurrentManagedThreadId);
                if (asyncThreads.Count >= 2)
                {
                    asyncDoneTcs.TrySetResult(true);
                }
            };

            await asyncCmd.ExecuteAsync().ConfigureAwait(false);
            await asyncDoneTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, asyncThreads.Count);
            Assert.All(asyncThreads, tid => Assert.Equal(uiThreadId, tid));
        });

        // 2. Synchronous invocation when already on the UI dispatcher thread.
        await WpfStaTestHelper.RunAsync(async () =>
        {
            Assert.Equal(uiThreadId, Environment.CurrentManagedThreadId);

            int relaySyncCount = 0;
            int relayThreadId = 0;
            var relayOnUi = new RelayCommand(() => { }) { UiDispatcherOverride = WpfStaTestHelper.Dispatcher };
            relayOnUi.CanExecuteChanged += (_, _) =>
            {
                relaySyncCount++;
                relayThreadId = Environment.CurrentManagedThreadId;
            };

            relayOnUi.RaiseCanExecuteChanged();
            Assert.Equal(1, relaySyncCount);
            Assert.Equal(uiThreadId, relayThreadId);

            int asyncSyncCount = 0;
            var asyncOnUi = new AsyncRelayCommand(() => Task.CompletedTask) { UiDispatcherOverride = WpfStaTestHelper.Dispatcher };
            asyncOnUi.CanExecuteChanged += (_, _) => asyncSyncCount++;

            await asyncOnUi.ExecuteAsync();
            Assert.Equal(2, asyncSyncCount);
        });

        // 3. Synchronous fallback when Application.Current is null and no Dispatcher override is set.
        Assert.Null(Application.Current);
        await Task.Run(async () =>
        {
            int callerThreadId = Environment.CurrentManagedThreadId;
            int headlessRelayCount = 0;
            int observedRelayThread = 0;
            var headlessRelay = new RelayCommand(() => { });
            headlessRelay.CanExecuteChanged += (_, _) =>
            {
                headlessRelayCount++;
                observedRelayThread = Environment.CurrentManagedThreadId;
            };
            headlessRelay.RaiseCanExecuteChanged();
            Assert.Equal(1, headlessRelayCount);
            Assert.Equal(callerThreadId, observedRelayThread);

            int headlessAsyncCount = 0;
            var headlessAsync = new AsyncRelayCommand(() => Task.CompletedTask);
            headlessAsync.CanExecuteChanged += (_, _) => headlessAsyncCount++;
            await headlessAsync.ExecuteAsync();
            Assert.Equal(2, headlessAsyncCount);
        });

        // 4. Concurrent add/remove/raise on CanExecuteChanged must remain thread-safe without throwing.
        var stressRelay = new RelayCommand(() => { });
        var stressAsync = new AsyncRelayCommand(() => Task.CompletedTask);
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            EventHandler handler = (_, _) => { };
            for (int i = 0; i < 200; i++)
            {
                stressRelay.CanExecuteChanged += handler;
                stressRelay.RaiseCanExecuteChanged();
                stressRelay.CanExecuteChanged -= handler;

                stressAsync.CanExecuteChanged += handler;
                stressAsync.RaiseCanExecuteChanged();
                stressAsync.CanExecuteChanged -= handler;
            }
        })));
    }

    [Fact]
    public async Task MainViewModel_ShowMesDetailsForItemAsync_ThrowingCanExecuteChangedListener_DoesNotDeadlockReentry()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            string dir = CreateTempDir();
            var dialogService = new StubDialogService();
            var vm = Track(new MainViewModel(
                appRootDir: dir,
                dialogService: dialogService,
                localizationService: new LocalizationService("en"),
                enableHistoryPersistence: false));
            vm.PersistUserStateOnClose = false;
            vm.UiDispatcherOverride = WpfStaTestHelper.Dispatcher;

            var row = new DisplayRowViewModel
            {
                PanelName = "PANEL_001",
                Source = "M1",
                AoiResult = "NG"
            };

            var showMesCmd = Assert.IsType<AsyncRelayCommand>(vm.ShowMesDetailCommand);
            vm.OpenShiftHeatmapCommand.Execute(null);
            ShiftHeatmapViewModel heatmapVm = Assert.IsType<ShiftHeatmapViewModel>(vm.ActiveShiftHeatmapViewModelForTest);
            await heatmapVm.ActiveRebuildTask;

            int listenerCalls = 0;
            bool throwOnNextEntryAndExit = true;
            showMesCmd.CanExecuteChanged += (_, _) =>
            {
                int call = Interlocked.Increment(ref listenerCalls);
                if (throwOnNextEntryAndExit && call <= 2)
                {
                    if (call == 1)
                    {
                        // Simulate a heatmap sync tick arriving while _isOpeningMesDetail == 1 before entry throws.
                        vm.InvokeHeatmapSyncTimerTickForTest();
                        throw new InvalidOperationException("Simulated entry binding error on ShowMesDetailCommand.CanExecuteChanged.");
                    }

                    throw new InvalidOperationException("Simulated exit binding error on ShowMesDetailCommand.CanExecuteChanged.");
                }

                if (!throwOnNextEntryAndExit && call == 4)
                {
                    throw new InvalidOperationException("Simulated exit-only binding error on ShowMesDetailCommand.CanExecuteChanged.");
                }
            };

            Exception? firstEx = await Record.ExceptionAsync(() => vm.ShowMesDetailsForItemAsync(row));
            InvalidOperationException entryEx = Assert.IsType<InvalidOperationException>(firstEx);
            Assert.Contains("entry", entryEx.Message, StringComparison.Ordinal);
            Assert.Equal(2, listenerCalls);
            Assert.False(vm.IsOpeningMesDetailForTest);
            Assert.False(vm.IsHeatmapSyncDeferredByModalForTest);
            Assert.True(vm.ShowMesDetailCommand.CanExecute(row));

            // Second run: entry succeeds, modal defers heatmap sync during ShowMesDetailDialog, exit CanExecuteChanged throws.
            throwOnNextEntryAndExit = false;
            dialogService.OnShowMesDetail = () => vm.InvokeHeatmapSyncTimerTickForTest();
            Exception? secondEx = await Record.ExceptionAsync(() => vm.ShowMesDetailsForItemAsync(row));
            Assert.Null(secondEx);
            Assert.Equal(1, dialogService.ShowMesDetailCalls);
            Assert.Equal(4, listenerCalls);
            Assert.False(vm.IsOpeningMesDetailForTest);
            Assert.False(vm.IsHeatmapSyncDeferredByModalForTest);
            Assert.True(vm.ShowMesDetailCommand.CanExecute(row));
        });
    }

    private static FrozenDictionary<string, string> LoadRepoStringMap(string lang)
    {
        string path = Path.Combine(ResolveLanguagesDirectory(), $"Strings.{lang}.xaml");
        var doc = XDocument.Load(path, LoadOptions.PreserveWhitespace);
        XNamespace xNs = "http://schemas.microsoft.com/winfx/2006/xaml";
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (XElement el in doc.Root?.Elements() ?? [])
        {
            string? key = el.Attribute(xNs + "Key")?.Value;
            if (!string.IsNullOrEmpty(key))
            {
                map[key] = el.Value;
            }
        }
        return map.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static string ResolveLanguagesDirectory()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string candidate = Path.Combine(dir.FullName, "src", "OTPSoftware.App", "Resources", "Languages");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate src/OTPSoftware.App/Resources/Languages directory.");
    }

    private sealed class StubDialogService : IDialogService
    {
        public int ShowMesDetailCalls { get; private set; }
        public Action? OnShowMesDetail { get; set; }
        public string? ShowOpenFileDialog(string title, string filter, string? initialDirectory = null) => null;
        public string? ShowSaveFileDialog(string title, string filter, string defaultExt, string initialFileName, string? initialDirectory = null) => null;
        public void ShowMessage(string message, string title, DialogMessageSeverity severity = DialogMessageSeverity.Information) { }
        public void ShowMesDetailDialog(
            DisplayRowViewModel item,
            IReadOnlyList<MesPanelDetailRecord> details,
            string mesLogPath,
            BackgroundMonitorService? backgroundMonitor = null,
            IReadOnlyList<CameraImageConfig>? cameraConfigs = null)
        {
            ShowMesDetailCalls++;
            OnShowMesDetail?.Invoke();
        }
    }
}
