using System;
using System.IO;
using System.Text.Json;
using MonitorControl.App.Localization;

namespace MonitorControl.App.Services;

public enum AppearanceMode
{
    System,
    Light,
    Dark
}

public enum AccentColor
{
    SoftBlue,
    SoftGreen,
    SoftOrange,
    Charcoal
}

public enum UiLanguage
{
    Chinese,
    TraditionalChinese,
    English,
    Spanish,
    Japanese
}

public sealed record AppearanceSettings(AppearanceMode Mode, AccentColor Accent, UiLanguage Language = UiLanguage.Chinese);

/// <summary>
/// Persistence boundary for the appearance preferences. The view model owns the stored values;
/// this store only reads/writes the JSON file (missing or malformed content degrades to defaults).
/// </summary>
public interface IAppearanceSettingsStore
{
    AppearanceSettings Load();
    void Save(AppearanceSettings settings);
}

public sealed class AppearanceSettingsStore : IAppearanceSettingsStore
{
    private readonly string _path;

    public AppearanceSettingsStore(string? path = null) => _path = path ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MonitorControl", "appearance-settings.json");

    public AppearanceSettings Load()
    {
        try
        {
            if (!File.Exists(_path)) return Default;
            using var stream = File.OpenRead(_path);
            using var document = JsonDocument.Parse(stream);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Default;
            var mode = TryReadEnum(root, "Mode", out AppearanceMode parsedMode)
                ? parsedMode
                : AppearanceMode.System;
            var accent = TryReadEnum(root, "Accent", out AccentColor parsedAccent)
                ? parsedAccent
                : AccentColor.SoftBlue;
            var language = root.TryGetProperty("Language", out var languageElement)
                && languageElement.ValueKind == JsonValueKind.String
                ? LanguageCodes.FromCode(languageElement.GetString())
                : LanguageCatalog.Fallback.Id;
            return new AppearanceSettings(mode, accent, language);
        }
        catch (IOException)
        {
            return Default;
        }
        catch (UnauthorizedAccessException)
        {
            return Default;
        }
        catch (JsonException)
        {
            return Default;
        }
    }

    public void Save(AppearanceSettings settings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temporaryPath = _path + ".tmp";
        File.WriteAllText(temporaryPath, JsonSerializer.Serialize(new
        {
            Mode = settings.Mode.ToString(),
            Accent = settings.Accent.ToString(),
            Language = LanguageCodes.ToCode(settings.Language)
        }));
        File.Move(temporaryPath, _path, overwrite: true);
    }

    private static AppearanceSettings Default => new(AppearanceMode.System, AccentColor.SoftBlue);

    private static bool TryReadEnum<TEnum>(JsonElement root, string propertyName, out TEnum value)
        where TEnum : struct, Enum
    {
        if (root.TryGetProperty(propertyName, out var element)
            && element.ValueKind == JsonValueKind.String
            && Enum.TryParse(element.GetString(), ignoreCase: true, out value))
        {
            return true;
        }

        value = default;
        return false;
    }
}
