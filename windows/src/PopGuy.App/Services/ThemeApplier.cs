using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using PopGuy.Core.Settings;

namespace PopGuy.Services;

/// <summary>
/// Applies Settings → Appearance's theme (<see cref="AppSettings.AppTheme"/>: system, light or dark; macOS
/// <c>appTheme</c>) to the app's XAML. Static, so windows made by their own controllers (toolbar, Composer, Emoji Picker),
/// the hover tooltip and dialog sites use it without plumbing. <see cref="AppServices"/> calls <see cref="Initialize"/>
/// once, before it creates any window.
/// <list type="bullet">
/// <item><see cref="Attach"/> themes a window's root from the setting and follows its changes until the window closes.
/// Before <see cref="Initialize"/> it applies the system theme (Default), and re-applies once the store is set.</item>
/// <item><see cref="Apply(ContentDialog, FrameworkElement)"/>, <see cref="Apply(FrameworkElement, FrameworkElement)"/>
/// and <see cref="Hook"/> copy an owner element's actual theme to a dialog, a popup's child or a flyout's popups, which
/// are not inside the window root's tree.</item>
/// <item><see cref="Brush(string, FrameworkElement)"/> and <see cref="ThemeValue{T}"/> read a theme resource for an element's actual theme in code:
/// the app-level lookup keeps the theme the app started in (the system's), not the root's forced one.</item>
/// </list>
/// </summary>
internal static class ThemeApplier
{
    private static SettingsStore? _store;

    /// <summary>
    /// Raised when the theme may have changed: a settings change (any thread) or <see cref="Initialize"/>. Each
    /// attached window re-applies on its own UI thread.
    /// </summary>
    private static event Action? ThemeChanged;

    /// <summary>Sets the settings store and re-applies to windows attached before. A second call replaces the first. UI thread.</summary>
    public static void Initialize(SettingsStore store)
    {
        var previous = Interlocked.Exchange(ref _store, store);
        if (previous is not null) previous.Changed -= OnSettingsChanged;
        store.Changed += OnSettingsChanged;
        ThemeChanged?.Invoke();
    }

    /// <summary>
    /// Themes <paramref name="root"/> from the setting now and after each settings change (applied through the
    /// window's dispatcher queue) until <paramref name="window"/> closes. Call once per window. UI thread.
    /// </summary>
    public static void Attach(Window window, FrameworkElement root)
    {
        var closed = false;
        var queue = window.DispatcherQueue;
        void Reapply()
        {
            if (!closed) root.RequestedTheme = CurrentTheme();
        }
        Action onChanged = () => queue.TryEnqueue(Reapply);
        ThemeChanged += onChanged;
        window.Closed += (_, _) =>
        {
            closed = true;
            ThemeChanged -= onChanged;
        };
        Reapply();
    }

    /// <summary>
    /// Gives <paramref name="dialog"/> <paramref name="owner"/>'s actual theme; call before showing it. C# picks this overload
    /// over the <see cref="FrameworkElement"/> one for a dialog argument; both do the same. UI thread.
    /// </summary>
    public static void Apply(ContentDialog dialog, FrameworkElement owner) => dialog.RequestedTheme = owner.ActualTheme;

    /// <summary>Gives a popup's child <paramref name="owner"/>'s actual theme; call before opening the popup. UI thread.</summary>
    public static void Apply(FrameworkElement popupChild, FrameworkElement owner) =>
        popupChild.RequestedTheme = owner.ActualTheme;

    /// <summary>
    /// Gives each popup that <paramref name="flyout"/> opens <paramref name="owner"/>'s actual theme, at every opening:
    /// the popups open in the owner's XAML root just before the flyout opens are noted, and every popup open there once
    /// it has opened that was not in that list is themed (so it works for any flyout type, without knowing its
    /// presenter). A submenu that opens later is not themed. Call once per flyout. UI thread.
    /// </summary>
    public static void Hook(FlyoutBase flyout, FrameworkElement owner)
    {
        var before = new HashSet<Popup>();
        flyout.Opening += (_, _) =>
        {
            before.Clear();
            if (owner.XamlRoot is { } root) before.UnionWith(VisualTreeHelper.GetOpenPopupsForXamlRoot(root));
        };
        flyout.Opened += (_, _) =>
        {
            if (owner.XamlRoot is not { } root) return;
            foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(root))
            {
                if (!before.Contains(popup) && popup.Child is FrameworkElement child) child.RequestedTheme = owner.ActualTheme;
            }
            before.Clear();
        };
    }

    /// <summary>
    /// The theme brush <paramref name="key"/> for <paramref name="element"/>'s actual theme: the app-level lookup when
    /// that is the app's own theme (so "system" and High Contrast stay as before), else <see cref="ThemeValue{T}"/>.
    /// Pass an element already in the window's tree (a new element has no forced theme yet) and resolve again on its
    /// theme change. UI thread.
    /// </summary>
    public static Brush Brush(string key, FrameworkElement element) => IsAppTheme(element.ActualTheme)
        ? (Brush)Application.Current.Resources[key]
        : ThemeValue<Brush>(key, element.ActualTheme);

    /// <summary>
    /// <paramref name="key"/>'s value in the theme dictionary of <paramref name="theme"/> (WinUI keeps Dark under
    /// "Default"), searched through the app resources and their merged dictionaries (the Fluent control resources).
    /// The app-level lookup is the fallback only, when no theme dictionary has the key: it keeps the theme the app
    /// started in. UI thread.
    /// </summary>
    public static T ThemeValue<T>(string key, ElementTheme theme)
    {
        string[] names = theme == ElementTheme.Light ? ["Light"] : ["Dark", "Default"];
        var resources = Application.Current.Resources;
        if (FindThemeValue(resources, key, names) is T value) return value;
        return (T)resources[key];
    }

    private static bool IsAppTheme(ElementTheme theme) => theme switch
    {
        ElementTheme.Light => Application.Current.RequestedTheme == ApplicationTheme.Light,
        ElementTheme.Dark => Application.Current.RequestedTheme == ApplicationTheme.Dark,
        _ => true,
    };

    private static object? FindThemeValue(ResourceDictionary dictionary, string key, string[] names)
    {
        foreach (var name in names)
        {
            if (dictionary.ThemeDictionaries.TryGetValue(name, out var found)
                && found is ResourceDictionary themed
                && themed.TryGetValue(key, out var value))
            {
                return value;
            }
        }
        foreach (var merged in dictionary.MergedDictionaries)
        {
            if (FindThemeValue(merged, key, names) is { } value) return value;
        }
        return null;
    }

    private static void OnSettingsChanged(object? sender, EventArgs e) => ThemeChanged?.Invoke();

    /// <summary>The setting as an element theme: Default (follow the app, so the system) for "system" and before <see cref="Initialize"/>.</summary>
    private static ElementTheme CurrentTheme() => Volatile.Read(ref _store)?.Current.AppTheme switch
    {
        "light" => ElementTheme.Light,
        "dark" => ElementTheme.Dark,
        _ => ElementTheme.Default,
    };
}
