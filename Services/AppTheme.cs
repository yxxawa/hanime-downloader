using Hanime1Downloader.CSharp.Models;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;

namespace Hanime1Downloader.CSharp.Services;

public static class AppTheme
{
    public const string Light = "light";
    public const string Dark = "dark";

    private const string ThemeDictionaryMarkerKey = "AppThemeDictionaryMarker";
    private static readonly string SettingsFilePath = AppPaths.SettingsFile;
    private static readonly Uri LightThemeUri = new("Themes/LightTheme.xaml", UriKind.Relative);
    private static readonly Uri DarkThemeUri = new("Themes/DarkTheme.xaml", UriKind.Relative);

    public static string Normalize(string? themeMode)
    {
        return string.Equals(themeMode, Dark, StringComparison.OrdinalIgnoreCase) ? Dark : Light;
    }

    public static string ReadSavedThemeMode()
    {
        try
        {
            if (!File.Exists(SettingsFilePath))
            {
                return Light;
            }

            var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsFilePath));
            return Normalize(settings?.ThemeMode);
        }
        catch
        {
            return Light;
        }
    }

    public static void Apply(Application? application, string? themeMode)
    {
        if (application is null)
        {
            return;
        }

        var targetSource = Normalize(themeMode) == Dark ? DarkThemeUri : LightThemeUri;
        var mergedDictionaries = application.Resources.MergedDictionaries;
        var existingDictionary = mergedDictionaries.FirstOrDefault(IsThemeDictionary);
        if (existingDictionary?.Source == targetSource)
        {
            return;
        }

        var themeDictionary = new ResourceDictionary
        {
            Source = targetSource
        };
        themeDictionary[ThemeDictionaryMarkerKey] = true;

        var isDark = Normalize(themeMode) == Dark;

        if (existingDictionary is null)
        {
            mergedDictionaries.Insert(0, themeDictionary);
        }
        else
        {
            mergedDictionaries[mergedDictionaries.IndexOf(existingDictionary)] = themeDictionary;
        }

        ApplySystemColors(application, isDark);
        TitleBarTheme.SetDark(isDark);
    }

    private static void ApplySystemColors(Application application, bool isDark)
    {
        if (isDark)
        {
            application.Resources[SystemColors.WindowBrushKey] = new SolidColorBrush(Color.FromRgb(0x1E, 0x1E, 0x20));
            application.Resources[SystemColors.WindowTextBrushKey] = new SolidColorBrush(Color.FromRgb(0xF5, 0xF5, 0xF7));
            application.Resources[SystemColors.ControlBrushKey] = new SolidColorBrush(Color.FromRgb(0x2C, 0x2C, 0x2E));
            application.Resources[SystemColors.ControlTextBrushKey] = new SolidColorBrush(Color.FromRgb(0xE5, 0xE5, 0xEA));
            application.Resources[SystemColors.ScrollBarBrushKey] = new SolidColorBrush(Color.FromRgb(0x19, 0x19, 0x1B));
            application.Resources[SystemColors.MenuBrushKey] = new SolidColorBrush(Color.FromRgb(0x26, 0x26, 0x28));
            application.Resources[SystemColors.MenuTextBrushKey] = new SolidColorBrush(Color.FromRgb(0xE5, 0xE5, 0xEA));
            application.Resources[SystemColors.HighlightBrushKey] = new SolidColorBrush(Color.FromArgb(0x26, 0x0A, 0x84, 0xFF));
            application.Resources[SystemColors.HighlightTextBrushKey] = new SolidColorBrush(Color.FromRgb(0xF5, 0xF5, 0xF7));
            application.Resources[SystemColors.GrayTextBrushKey] = new SolidColorBrush(Color.FromRgb(0x8E, 0x8E, 0x93));
        }
        else
        {
            application.Resources[SystemColors.WindowBrushKey] = new SolidColorBrush(Colors.White);
            application.Resources[SystemColors.WindowTextBrushKey] = new SolidColorBrush(Color.FromRgb(0x1D, 0x1D, 0x1F));
            application.Resources[SystemColors.ControlBrushKey] = new SolidColorBrush(Colors.White);
            application.Resources[SystemColors.ControlTextBrushKey] = new SolidColorBrush(Color.FromRgb(0x1D, 0x1D, 0x1F));
            application.Resources[SystemColors.ScrollBarBrushKey] = new SolidColorBrush(Color.FromRgb(0xF5, 0xF5, 0xF7));
            application.Resources[SystemColors.MenuBrushKey] = new SolidColorBrush(Colors.White);
            application.Resources[SystemColors.MenuTextBrushKey] = new SolidColorBrush(Color.FromRgb(0x1D, 0x1D, 0x1F));
            application.Resources[SystemColors.HighlightBrushKey] = new SolidColorBrush(Color.FromRgb(0xE6, 0xF2, 0xFF));
            application.Resources[SystemColors.HighlightTextBrushKey] = new SolidColorBrush(Color.FromRgb(0x1D, 0x1D, 0x1F));
            application.Resources[SystemColors.GrayTextBrushKey] = new SolidColorBrush(Color.FromRgb(0x86, 0x86, 0x8B));
        }
    }

    public static Brush GetBrush(string resourceKey)
    {
        return (Brush)Application.Current.FindResource(resourceKey);
    }

    private static bool IsThemeDictionary(ResourceDictionary dictionary)
    {
        if (dictionary.Contains(ThemeDictionaryMarkerKey))
        {
            return true;
        }

        var source = dictionary.Source?.OriginalString;
        if (string.IsNullOrWhiteSpace(source))
        {
            return false;
        }

        return source.EndsWith("Themes/LightTheme.xaml", StringComparison.OrdinalIgnoreCase)
            || source.EndsWith("Themes/DarkTheme.xaml", StringComparison.OrdinalIgnoreCase)
            || source.EndsWith("/Themes/LightTheme.xaml", StringComparison.OrdinalIgnoreCase)
            || source.EndsWith("/Themes/DarkTheme.xaml", StringComparison.OrdinalIgnoreCase);
    }
}