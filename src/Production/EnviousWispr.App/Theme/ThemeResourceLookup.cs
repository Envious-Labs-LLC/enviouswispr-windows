using Microsoft.UI.Xaml;
using Windows.UI.ViewManagement;

namespace EnviousWispr.App;

/// <summary>
/// Resolves themed XAML resources against High Contrast first, then the active Light or Dark theme.
/// </summary>
internal static class ThemeResourceLookup
{
    private static readonly Lock HighContrastLock = new();
    private static AccessibilitySettings? _accessibilitySettings;
    private static int _cachedHighContrast = -1;

    internal static event Action? HighContrastChanged;

    internal static string? ResolveThemeDictionaryKey(
        ElementTheme actualTheme,
        bool isHighContrast,
        ApplicationTheme? appTheme = null)
    {
        if (isHighContrast)
        {
            return "HighContrast";
        }

        return actualTheme switch
        {
            ElementTheme.Dark => "Dark",
            ElementTheme.Light => "Light",
            _ => appTheme switch
            {
                ApplicationTheme.Dark => "Dark",
                ApplicationTheme.Light => "Light",
                _ => null,
            },
        };
    }

    internal static bool IsHighContrastActive()
    {
        var cached = Volatile.Read(ref _cachedHighContrast);
        return cached >= 0 ? cached == 1 : RefreshHighContrastCache();
    }

    private static bool RefreshHighContrastCache()
    {
        lock (HighContrastLock)
        {
            var cached = Volatile.Read(ref _cachedHighContrast);
            if (cached >= 0)
            {
                return cached == 1;
            }

            try
            {
                if (_accessibilitySettings is null)
                {
                    var settings = new AccessibilitySettings();
                    settings.HighContrastChanged += OnHighContrastChanged;
                    _accessibilitySettings = settings;
                }

                var current = _accessibilitySettings.HighContrast;
                Volatile.Write(ref _cachedHighContrast, current ? 1 : 0);
                return current;
            }
            catch
            {
                return false;
            }
        }
    }

    internal static void SetHighContrastCacheForTesting(bool? value) =>
        Volatile.Write(ref _cachedHighContrast, value switch
        {
            true => 1,
            false => 0,
            null => -1,
        });

    private static void OnHighContrastChanged(AccessibilitySettings sender, object args)
    {
        try
        {
            Volatile.Write(ref _cachedHighContrast, sender.HighContrast ? 1 : 0);
            HighContrastChanged?.Invoke();
        }
        catch
        {
        }
    }

    internal static T? Resolve<T>(FrameworkElement? scope, string key) where T : class
    {
        var app = Application.Current;
        var themeKey = ResolveThemeDictionaryKey(
            scope?.ActualTheme ?? ElementTheme.Default,
            IsHighContrastActive(),
            app?.RequestedTheme);

        if (scope is not null)
        {
            if (themeKey is not null
                && TryFindInThemeDictionaries<T>(scope.Resources, themeKey, key) is { } scopedThemed)
            {
                return scopedThemed;
            }

            if (scope.Resources.TryGetValue(key, out var local) && local is T localTyped)
            {
                return localTyped;
            }
        }

        var appResources = app?.Resources;
        if (appResources is null)
        {
            return null;
        }

        if (themeKey is not null
            && TryFindInThemeDictionaries<T>(appResources, themeKey, key) is { } themed)
        {
            return themed;
        }

        return appResources.TryGetValue(key, out var appRes) && appRes is T appTyped
            ? appTyped
            : null;
    }

    private static T? TryFindInThemeDictionaries<T>(
        ResourceDictionary dictionary,
        string themeKey,
        string key) where T : class
    {
        if (dictionary.ThemeDictionaries.TryGetValue(themeKey, out var themeObj)
            && themeObj is ResourceDictionary themeDict
            && themeDict.TryGetValue(key, out var themeVal)
            && themeVal is T typed)
        {
            return typed;
        }

        foreach (var merged in dictionary.MergedDictionaries)
        {
            if (TryFindInThemeDictionaries<T>(merged, themeKey, key) is { } found)
            {
                return found;
            }
        }

        return null;
    }
}
