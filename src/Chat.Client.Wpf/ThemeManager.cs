using System;
using System.IO;
using System.Text.Json;
using System.Windows;

namespace Chat.Client.Wpf;

/// <summary>
/// M3-T5 (P0 USER-04): application theme management.
///
/// - Two themes: Light and Dark, each a ResourceDictionary of semantic
///   brush keys (Themes/LightTheme.xaml, Themes/DarkTheme.xaml).
/// - The selected theme is stored LOCALLY only (JSON file under
///   %APPDATA%\ChatApp\theme.json). It is never sent to Chat.Server
///   and never stored in PostgreSQL — per the approved settings split,
///   the server stores privacy policy while the client stores UI
///   preferences such as theme.
/// - Runtime switching replaces the merged dictionary in
///   Application.Resources; every open window re-reads the dynamic
///   resource references, so all views update without restart.
/// </summary>
public static class ThemeManager
{
    /// <summary>Semantic theme names persisted in the local file.</summary>
    public const string Light = "Light";
    public const string Dark = "Dark";

    private static readonly string SettingsDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "ChatApp");

    private static readonly string SettingsFilePath = Path.Combine(
        SettingsDirectory, "theme.json");

    /// <summary>Currently applied theme name ("Light" or "Dark").</summary>
    public static string Current { get; private set; } = Light;

    /// <summary>
    /// Loads the persisted theme (defaulting to Light) and applies it.
    /// A missing or corrupt file falls back to Light without failing
    /// application startup.
    /// </summary>
    public static void Initialize()
    {
        string saved = ReadSavedTheme();
        Apply(saved);
    }

    /// <summary>
    /// Applies a theme by name at runtime and persists the choice.
    /// Unknown names are ignored (the current theme stays active).
    /// </summary>
    public static void Apply(string themeName)
    {
        if (themeName != Light && themeName != Dark)
            return;

        var source = new Uri(
            $"pack://application:,,,/Themes/{themeName}Theme.xaml",
            UriKind.Absolute);

        var dictionary = new ResourceDictionary { Source = source };

        // Replace the previous theme dictionary (identified by its
        // source) so dynamic references re-resolve in all open windows.
        var merged = Application.Current.Resources.MergedDictionaries;
        for (int i = merged.Count - 1; i >= 0; i--)
        {
            if (merged[i].Source is not null &&
                merged[i].Source!.OriginalString.Contains("/Themes/"))
            {
                merged.RemoveAt(i);
            }
        }

        merged.Add(dictionary);
        Current = themeName;

        WriteSavedTheme(themeName);
    }

    /// <summary>Convenience toggle used by the runtime switch UI.</summary>
    public static void Toggle()
    {
        Apply(Current == Light ? Dark : Light);
    }

    private static string ReadSavedTheme()
    {
        try
        {
            if (!File.Exists(SettingsFilePath))
                return Light;

            using JsonDocument document = JsonDocument.Parse(
                File.ReadAllText(SettingsFilePath));

            string? theme = document.RootElement
                .GetProperty("theme")
                .GetString();

            return theme == Dark ? Dark : Light;
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is JsonException ||
            ex is UnauthorizedAccessException)
        {
            return Light;
        }
    }

    private static void WriteSavedTheme(string themeName)
    {
        try
        {
            Directory.CreateDirectory(SettingsDirectory);

            File.WriteAllText(
                SettingsFilePath,
                JsonSerializer.Serialize(
                    new { theme = themeName },
                    new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is UnauthorizedAccessException)
        {
            // Persistence is best-effort: the in-memory theme still
            // applies for this session even if the file cannot be
            // written.
        }
    }
}
