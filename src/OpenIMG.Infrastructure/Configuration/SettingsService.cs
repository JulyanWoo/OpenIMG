using System.IO;
using System.Text.Json;
using OpenIMG.Application.Configuration;

namespace OpenIMG.Infrastructure.Configuration;

public class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static string DefaultBaseDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenIMG");

    public static string DefaultSettingsPath =>
        Path.Combine(DefaultBaseDirectory, "settings.json");

    public static OpenImgOptions LoadOrCreateSettings(string? customPath = null)
    {
        var path = customPath ?? DefaultSettingsPath;
        var dir = Path.GetDirectoryName(path) ?? DefaultBaseDirectory;
        Directory.CreateDirectory(dir);

        if (File.Exists(path))
        {
            try
            {
                var json = File.ReadAllText(path);
                var options = JsonSerializer.Deserialize<OpenImgOptions>(json, JsonOptions);
                if (options != null)
                {
                    EnsureDefaultPaths(options, dir);
                    return options;
                }
            }
            catch
            {
                // In case of parsing error, return new default instance
            }
        }

        var newOptions = new OpenImgOptions();
        EnsureDefaultPaths(newOptions, dir);
        SaveSettings(newOptions, path);
        return newOptions;
    }

    public static void SaveSettings(OpenImgOptions options, string? customPath = null)
    {
        var path = customPath ?? DefaultSettingsPath;
        var dir = Path.GetDirectoryName(path) ?? DefaultBaseDirectory;
        Directory.CreateDirectory(dir);

        var json = JsonSerializer.Serialize(options, JsonOptions);
        File.WriteAllText(path, json);
    }

    private static void EnsureDefaultPaths(OpenImgOptions options, string baseDir)
    {
        if (string.IsNullOrWhiteSpace(options.DatabasePath))
            options.DatabasePath = Path.Combine(baseDir, "openimg.db");

        if (string.IsNullOrWhiteSpace(options.WebView2ProfilePath))
            options.WebView2ProfilePath = Path.Combine(baseDir, "WebView2Profile");

        if (string.IsNullOrWhiteSpace(options.LogsDirectory))
            options.LogsDirectory = Path.Combine(baseDir, "Logs");

        if (string.IsNullOrWhiteSpace(options.DefaultOutputDirectory))
            options.DefaultOutputDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "OpenIMG_Output");

        options.SettingsPath = Path.Combine(baseDir, "settings.json");
    }
}
