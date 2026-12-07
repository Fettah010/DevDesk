using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;

namespace DevDesk.Services;

public enum AppTheme
{
    System,
    Light,
    Dark
}

/// <summary>
/// Applies the requested theme to the window content and native title bar.
/// The main window registers both targets so pages and the theme toggle can
/// switch them together without knowing the window.
/// </summary>
public static class ThemeService
{
    public static FrameworkElement? Root { get; set; }
    public static AppWindowTitleBar? TitleBar { get; set; }

    public static void Apply(AppTheme theme) => ApplyTheme(ToElement(theme));

    public static void ApplyTheme(ElementTheme element)
    {
        if (Root is not null)
            Root.RequestedTheme = element;

        var titleBar = TitleBar;
        if (titleBar is not null && AppWindowTitleBar.IsCustomizationSupported())
        {
            titleBar.PreferredTheme = ToTitleBarTheme(element);
        }
    }

    public static ElementTheme ToElement(AppTheme theme) => theme switch
    {
        AppTheme.Light => ElementTheme.Light,
        AppTheme.Dark => ElementTheme.Dark,
        _ => ElementTheme.Default
    };

    public static TitleBarTheme ToTitleBarTheme(ElementTheme theme) => theme switch
    {
        ElementTheme.Light => TitleBarTheme.Light,
        ElementTheme.Dark => TitleBarTheme.Dark,
        _ => TitleBarTheme.UseDefaultAppMode
    };
}