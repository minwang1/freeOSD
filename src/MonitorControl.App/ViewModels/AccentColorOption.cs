using Avalonia.Media;
using MonitorControl.App.Services;

namespace MonitorControl.App.ViewModels;

public sealed record AccentColorOption(AccentColor Color, string Label, IBrush Swatch);

/// <summary>One appearance-mode entry of the settings picker; identity is the mode, label is localized.</summary>
public sealed record AppearanceOption(AppearanceMode Mode, string Label);

/// <summary>One language entry of the settings picker; the label is the pack's native display name.</summary>
public sealed record LanguageOption(UiLanguage Language, string Label);
