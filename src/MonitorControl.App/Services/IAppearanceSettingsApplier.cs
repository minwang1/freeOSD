using System;

namespace MonitorControl.App.Services;

/// <summary>
/// Executes appearance changes on the running application (theme, language pack, tray texts).
/// The settings-page view model owns the stored preference values and calls this as the effect
/// step of an intent; implementations apply first and throw on failure so the view model can
/// refuse to adopt (and persist) a value that never took effect.
/// </summary>
public interface IAppearanceSettingsApplier
{
    void ApplyAppearance(AppearanceMode mode, AccentColor accent);
    void ApplyLanguage(UiLanguage language);

    /// <summary>
    /// Whether the given mode/accent pair is the one currently in effect (the last successful
    /// apply, including the startup apply). Stored preferences can name a pair that was never
    /// successfully applied (startup apply failed); the view model uses this to keep a re-pick
    /// of the stored value retryable instead of treating it as a no-op.
    /// </summary>
    bool IsAppearanceApplied(AppearanceMode mode, AccentColor accent);
}
