using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Markup;
using System.Windows.Threading;
using System.Xml.Linq;
using OTPSoftware.App.Interfaces;

namespace OTPSoftware.App.Services;

/// <summary>
/// Manages runtime XAML ResourceDictionary swapping and C# localized string lookups for en / zh / vi.
/// Operates both inside the WPF UI process and in headless unit test environments.
/// </summary>
public sealed class LocalizationService : ILocalizationService
{
    internal const string OverlayMarkerKey = "__OTPSoftware_LocalizationOverlay__";

    private static readonly string[] SupportedCodes = ["en", "zh", "vi"];
    private static readonly ConcurrentDictionary<string, FrozenDictionary<string, string>> SharedStringMaps =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly Lock _sync = new();
    private readonly Func<string, FrozenDictionary<string, string>> _stringMapLoader;
    private readonly ConcurrentDictionary<string, FrozenDictionary<string, string>> _stringMapCache;
    private readonly Action<Action>? _uiDispatcherPoster;
    private readonly Func<bool>? _checkUiAccess;
    private readonly FrozenDictionary<string, string> _enMap;
    private readonly Dictionary<string, ResourceDictionary> _uiDictionaries = new(StringComparer.OrdinalIgnoreCase);
    private FrozenDictionary<string, string> _activeMap;
    private ResourceDictionary? _uiEnDict;
    private ResourceDictionary? _attachedOverlayDict;
    private bool _enAttachedToApp;
    private string _currentLanguage = "en";
    private long _languageGeneration;
    private bool _pendingLanguageChange;

    public static LocalizationService Default { get; set; } = new();

    internal ResourceDictionary? TargetResourcesOverride { get; set; }

    public string CurrentLanguage
    {
        get
        {
            lock (_sync)
            {
                return _currentLanguage;
            }
        }
    }

    public IReadOnlyList<string> SupportedLanguages => SupportedCodes;

    public event EventHandler<string>? LanguageChanged;

    public LocalizationService(string initialLanguage = "en")
        : this(
            initialLanguage,
            LoadStringMapCore,
            SharedStringMaps,
            uiDispatcherPoster: null,
            checkUiAccess: null)
    {
    }

    internal LocalizationService(
        string initialLanguage,
        Func<string, FrozenDictionary<string, string>> stringMapLoader,
        Action<Action>? uiDispatcherPoster,
        Func<bool>? checkUiAccess = null)
        : this(
            initialLanguage,
            stringMapLoader ?? throw new ArgumentNullException(nameof(stringMapLoader)),
            new ConcurrentDictionary<string, FrozenDictionary<string, string>>(StringComparer.OrdinalIgnoreCase),
            uiDispatcherPoster,
            checkUiAccess)
    {
    }

    private LocalizationService(
        string initialLanguage,
        Func<string, FrozenDictionary<string, string>> stringMapLoader,
        ConcurrentDictionary<string, FrozenDictionary<string, string>> stringMapCache,
        Action<Action>? uiDispatcherPoster,
        Func<bool>? checkUiAccess)
    {
        _stringMapLoader = stringMapLoader;
        _stringMapCache = stringMapCache;
        _uiDispatcherPoster = uiDispatcherPoster;
        _checkUiAccess = checkUiAccess;

        // Load maps outside lock (_sync) so readers never contend with XAML/file I/O.
        _enMap = GetOrLoadFromCache(_stringMapCache, "en", _stringMapLoader);

        string normalized = NormalizeLanguageCode(initialLanguage);
        if (string.IsNullOrEmpty(normalized))
        {
            normalized = "en";
        }

        FrozenDictionary<string, string> initialMap =
            string.Equals(normalized, "en", StringComparison.OrdinalIgnoreCase) && _enMap.Count > 0
                ? _enMap
                : GetOrLoadFromCache(_stringMapCache, normalized, _stringMapLoader);

        long initialGen;
        lock (_sync)
        {
            _currentLanguage = normalized;
            _activeMap = initialMap;
            initialGen = _languageGeneration;
        }

        if (Application.Current is not null)
        {
            SyncLanguageChangeWithUi(initialGen);
        }
    }

    public static string NormalizeLanguageCode(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
            return string.Empty;

        string trimmed = code.Trim();
        if (trimmed.StartsWith("en", StringComparison.OrdinalIgnoreCase))
        {
            return string.Equals(trimmed, "en", StringComparison.OrdinalIgnoreCase) ||
                   trimmed.StartsWith("en-", StringComparison.OrdinalIgnoreCase) ||
                   trimmed.StartsWith("en_", StringComparison.OrdinalIgnoreCase)
                ? "en"
                : string.Empty;
        }

        if (trimmed.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
        {
            return string.Equals(trimmed, "zh", StringComparison.OrdinalIgnoreCase) ||
                   trimmed.StartsWith("zh-", StringComparison.OrdinalIgnoreCase) ||
                   trimmed.StartsWith("zh_", StringComparison.OrdinalIgnoreCase)
                ? "zh"
                : string.Empty;
        }

        if (trimmed.StartsWith("vi", StringComparison.OrdinalIgnoreCase))
        {
            return string.Equals(trimmed, "vi", StringComparison.OrdinalIgnoreCase) ||
                   trimmed.StartsWith("vi-", StringComparison.OrdinalIgnoreCase) ||
                   trimmed.StartsWith("vi_", StringComparison.OrdinalIgnoreCase)
                ? "vi"
                : string.Empty;
        }

        return string.Empty;
    }

    public static string GetIetfLanguageTag(string? code) => NormalizeLanguageCode(code) switch
    {
        "zh" => "zh-CN",
        "vi" => "vi-VN",
        _ => "en-US"
    };

    public bool SetLanguage(string? languageCode)
    {
        string normalized = NormalizeLanguageCode(languageCode);
        if (string.IsNullOrEmpty(normalized))
            return false;

        // Load target map outside lock (_sync) so concurrent Get() calls stay lock-free of I/O.
        FrozenDictionary<string, string> targetMap =
            string.Equals(normalized, "en", StringComparison.OrdinalIgnoreCase) && _enMap.Count > 0
                ? _enMap
                : GetOrLoadFromCache(_stringMapCache, normalized, _stringMapLoader);

        long capturedGen;
        lock (_sync)
        {
            bool changed = !string.Equals(_currentLanguage, normalized, StringComparison.OrdinalIgnoreCase)
                || (_activeMap.Count == 0 && targetMap.Count > 0);
            _currentLanguage = normalized;
            _activeMap = targetMap;
            if (changed)
            {
                _pendingLanguageChange = true;
            }
            capturedGen = ++_languageGeneration;
        }

        SyncLanguageChangeWithUi(capturedGen);
        return true;
    }

    public string Get(string key)
    {
        if (string.IsNullOrEmpty(key))
            return string.Empty;

        FrozenDictionary<string, string> activeMap;
        lock (_sync)
        {
            activeMap = _activeMap;
        }

        if (activeMap.TryGetValue(key, out string? activeVal))
            return activeVal;

        if (!ReferenceEquals(activeMap, _enMap) && _enMap.TryGetValue(key, out string? enVal))
            return enVal;

        return key;
    }

    public string Format(string key, params object?[] args)
    {
        string template = Get(key);
        if (args is null || args.Length == 0)
            return template;

        try
        {
            return string.Format(CultureInfo.InvariantCulture, template, args);
        }
        catch (FormatException)
        {
            return template;
        }
    }

    private void SyncLanguageChangeWithUi(long capturedGen)
    {
        if (_uiDispatcherPoster is not null)
        {
            bool hasUiAccess = _checkUiAccess?.Invoke() ?? false;
            if (!hasUiAccess)
            {
                _uiDispatcherPoster(() => CompleteLanguageChangeOnUiThread(capturedGen));
                return;
            }

            CompleteLanguageChangeOnUiThread(capturedGen);
            return;
        }

        var app = Application.Current;
        if (app is not null)
        {
            var dispatcher = app.Dispatcher;
            if (dispatcher is not null && !dispatcher.CheckAccess())
            {
                if (!dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
                {
                    _ = dispatcher.BeginInvoke(
                        DispatcherPriority.DataBind,
                        new Action(() => CompleteLanguageChangeOnUiThread(capturedGen)));
                }
                return;
            }
        }

        CompleteLanguageChangeOnUiThread(capturedGen);
    }

    private void CompleteLanguageChangeOnUiThread(long capturedGen)
    {
        string latestLang;
        bool shouldNotify;
        lock (_sync)
        {
            if (capturedGen != Volatile.Read(ref _languageGeneration))
            {
                // Superseded by a newer SetLanguage generation; let the latest callback apply & notify.
                return;
            }

            latestLang = _currentLanguage;
            shouldNotify = _pendingLanguageChange;
            _pendingLanguageChange = false;
        }

        var app = Application.Current;
        ResourceDictionary? targetResources = TargetResourcesOverride ?? app?.Resources;
        if (targetResources is not null)
        {
            ApplyToResourcesOnUiThread(targetResources, app, latestLang);
        }

        if (shouldNotify)
        {
            LanguageChanged?.Invoke(this, latestLang);
        }
    }

    private void ApplyToResourcesOnUiThread(ResourceDictionary rootResources, Application? app, string normalizedCode)
    {
        var merged = rootResources.MergedDictionaries;

        ResourceDictionary? targetUiDict = null;
        if (!string.Equals(normalizedCode, "en", StringComparison.OrdinalIgnoreCase))
        {
            if (!_uiDictionaries.TryGetValue(normalizedCode, out targetUiDict) || targetUiDict.Count == 0)
            {
                var loadedDict = LoadUiDictionary(normalizedCode);
                if (loadedDict.Count > 0)
                {
                    if (loadedDict.IsReadOnly)
                    {
                        var wrapper = new ResourceDictionary();
                        wrapper.MergedDictionaries.Add(loadedDict);
                        loadedDict = wrapper;
                    }

                    loadedDict[OverlayMarkerKey] = true;
                    _uiDictionaries[normalizedCode] = loadedDict;
                    targetUiDict = loadedDict;
                }
                else
                {
                    targetUiDict = null;
                }
            }
            else if (!targetUiDict.Contains(OverlayMarkerKey))
            {
                targetUiDict[OverlayMarkerKey] = true;
            }
        }

        // Remove any prior localization overlays (including overlays added by an earlier instance such as Default).
        for (int i = merged.Count - 1; i >= 0; i--)
        {
            ResourceDictionary existing = merged[i];
            bool isOverlay = existing.Contains(OverlayMarkerKey) || ReferenceEquals(existing, _attachedOverlayDict);
            if (isOverlay && !ReferenceEquals(existing, targetUiDict))
            {
                merged.RemoveAt(i);
            }
        }

        if (!_enAttachedToApp)
        {
            var existingEn = merged.FirstOrDefault(d =>
                !d.Contains(OverlayMarkerKey) &&
                d.Source?.OriginalString is { } src &&
                src.EndsWith("Strings.en.xaml", StringComparison.OrdinalIgnoreCase));

            if (existingEn is not null)
            {
                _uiEnDict = existingEn;
                _enAttachedToApp = true;
            }
            else
            {
                if (_uiEnDict is null || _uiEnDict.Count == 0)
                {
                    var loadedEn = LoadUiDictionary("en");
                    if (loadedEn.Count > 0)
                    {
                        _uiEnDict = loadedEn;
                    }
                }

                if (_uiEnDict is not null && _uiEnDict.Count > 0)
                {
                    if (!merged.Contains(_uiEnDict))
                    {
                        int targetIdx = targetUiDict is not null ? merged.IndexOf(targetUiDict) : -1;
                        if (targetIdx >= 0)
                        {
                            merged.Insert(targetIdx, _uiEnDict);
                        }
                        else
                        {
                            merged.Add(_uiEnDict);
                        }
                    }
                    _enAttachedToApp = true;
                }
            }
        }

        if (targetUiDict is not null && targetUiDict.Count > 0)
        {
            if (!merged.Contains(targetUiDict))
            {
                merged.Add(targetUiDict);
            }
            _attachedOverlayDict = targetUiDict;
        }
        else
        {
            _attachedOverlayDict = null;
        }

        if (app?.MainWindow is not null)
        {
            try
            {
                app.MainWindow.Language = XmlLanguage.GetLanguage(GetIetfLanguageTag(normalizedCode));
            }
            catch
            {
                // Ignore if XmlLanguage cannot be set in non-standard window states
            }
        }
    }

    internal static FrozenDictionary<string, string> GetOrLoadFromCache(
        ConcurrentDictionary<string, FrozenDictionary<string, string>> cache,
        string code,
        Func<string, FrozenDictionary<string, string>> loader)
    {
        if (cache.TryGetValue(code, out var cached) && cached.Count > 0)
        {
            return cached;
        }

        FrozenDictionary<string, string> loaded;
        try
        {
            loaded = loader(code);
        }
        catch
        {
            return FrozenDictionary<string, string>.Empty;
        }

        if (loaded.Count > 0)
        {
            cache.TryAdd(code, loaded);
        }

        return loaded;
    }

    private static FrozenDictionary<string, string> LoadStringMapCore(string code)
    {
        try
        {
            var dict = LoadUiDictionary(code);
            if (dict.Count > 0)
            {
                var builder = new Dictionary<string, string>(dict.Count, StringComparer.Ordinal);
                foreach (DictionaryEntry entry in dict)
                {
                    if (entry.Key is string key && entry.Value is string value)
                    {
                        builder[key] = value;
                    }
                }
                if (builder.Count > 0)
                {
                    return builder.ToFrozenDictionary(StringComparer.Ordinal);
                }
            }
        }
        catch
        {
            // Fall through to XML file parsing below.
        }

        return ParseXamlFileToMap(code);
    }

    private static ResourceDictionary LoadUiDictionary(string code)
    {
        try
        {
            var uri = new Uri($"/OTPSoftware.App;component/Resources/Languages/Strings.{code}.xaml", UriKind.Relative);
            if (Application.LoadComponent(uri) is ResourceDictionary componentDict)
            {
                return componentDict;
            }
        }
        catch
        {
            // Fallback to XML file parsing when running in environments without pack URI registration
        }

        try
        {
            string? path = ResolveDictionaryFilePath(code);
            return path is not null
                ? ParseXamlFileToDictionary(path)
                : new ResourceDictionary();
        }
        catch
        {
            return new ResourceDictionary();
        }
    }

    private static FrozenDictionary<string, string> ParseXamlFileToMap(string code)
    {
        try
        {
            string? path = ResolveDictionaryFilePath(code);
            if (path is null)
                return FrozenDictionary<string, string>.Empty;

            var builder = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (DictionaryEntry entry in ParseXamlFileToDictionary(path))
            {
                if (entry.Key is string key && entry.Value is string value)
                {
                    builder[key] = value;
                }
            }
            return builder.ToFrozenDictionary(StringComparer.Ordinal);
        }
        catch
        {
            return FrozenDictionary<string, string>.Empty;
        }
    }

    private static string? ResolveDictionaryFilePath(string code)
    {
        string fileName = $"Strings.{code}.xaml";
        string[] candidatePaths =
        [
            Path.Combine(AppContext.BaseDirectory, "Resources", "Languages", fileName),
            Path.Combine(AppContext.BaseDirectory, fileName)
        ];

        foreach (string path in candidatePaths)
        {
            if (File.Exists(path))
                return path;
        }

        return null;
    }

    private static ResourceDictionary ParseXamlFileToDictionary(string filePath)
    {
        var dict = new ResourceDictionary();
        var doc = XDocument.Load(filePath, LoadOptions.PreserveWhitespace);
        if (doc.Root is null)
            return dict;

        XNamespace xNs = "http://schemas.microsoft.com/winfx/2006/xaml";
        foreach (var el in doc.Root.Elements())
        {
            string? key = el.Attribute(xNs + "Key")?.Value;
            if (!string.IsNullOrEmpty(key))
            {
                dict[key] = el.Value;
            }
        }

        return dict;
    }
}
