using System;
using System.Globalization;
using System.Windows.Input;
using MonitorControl.App.Services;
using MonitorControl.Core.Models;

namespace MonitorControl.App.ViewModels;

/// <summary>
/// Location, recipe and generation controls for the automatic brightness and color-temperature
/// curves. This view model only edits text and validates it: the owner (<see cref="ControlViewModel"/>)
/// reads <see cref="TryBuildRecipe"/> and decides what to write to which monitor, so the view model
/// itself never touches a display or a file and can be validated without hardware.
/// </summary>
/// <remarks>
/// The automatic curve is a recipe, not a saved shape: the anchors are rebuilt from the location and
/// the date, so the same monitor follows the season instead of a fixed curve. Every text field is
/// editable and the recipe is applied as soon as it parses (the owner debounces this), which is why
/// invalid intermediate typing never reaches a display or the status line until the user asks for it
/// explicitly with <see cref="RegenerateCommand"/>.
/// </remarks>
public sealed partial class CurveAutoViewModel : ObservableObject
{
    public const double MinLatitude = -90;
    public const double MaxLatitude = 90;
    public const double MinLongitude = -180;
    public const double MaxLongitude = 180;
    // Must match CurveAutoBuilder.MinBlendMinutes (Core). The builder clamps the recipe again, so a
    // lower bound below 5 here would let the UI accept "0 分钟（瞬时切换）" and then silently produce a
    // 5-minute ramp — the user would be shown a shape the curve does not have.
    public const double MinBlendMinutes = 5;
    public const double MaxBlendMinutes = 240;
    public const double MinKelvin = 1000;
    public const double MaxKelvin = 20000;
    public const double MinPercent = 0;
    public const double MaxPercent = 100;

    private bool _isEnabled;
    private bool _brightnessSelected = true;
    private bool _colorTemperatureSelected = true;
    private string _latitudeText = "39.9042";
    private string _longitudeText = "116.4074";
    private string _timeZoneText = "Asia/Shanghai";
    private string _dayBrightnessText = "80";
    private string _nightBrightnessText = "15";
    private string _dayKelvinText = "6500";
    private string _nightKelvinText = "4000";
    private string _morningBlendText = "60";
    private string _eveningBlendText = "90";
    private string _summaryText = "";
    private string _statusText = "";
    private string _validationText = "";
    private string _locationWarningText = "";

    /// <summary>Raised when the automatic mode switch is flipped by the user.</summary>
    public event EventHandler? AutoModeChanged;

    /// <summary>
    /// Raised when the user edits the recipe or the location. The owner applies the recipe once the
    /// text parses, so the curve follows the new location without an extra click.
    /// </summary>
    public event EventHandler? RecipeChanged;

    /// <summary>Raised when <see cref="RegenerateCommand"/> runs.</summary>
    public event EventHandler? RegenerateRequested;

    /// <summary>
    /// Raised when the user ticks or unticks one channel's checkbox. The owner re-points that channel
    /// at the stored curve, so the checkbox and the chart can never disagree about which curve is live.
    /// </summary>
    public event EventHandler? AutoSelectionChanged;

    public CurveAutoViewModel() => RegenerateCommand = new RelayCommand(
        () => RegenerateRequested?.Invoke(this, EventArgs.Empty));

    /// <summary>Global automatic-mode switch. Turning it on regenerates, turning it off keeps the anchors.</summary>
    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            if (!SetField(ref _isEnabled, value)) return;
            AutoModeChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// Whether the brightness channel runs on its automatic curve. Independent of
    /// <see cref="ColorTemperatureSelected"/> and of <see cref="IsEnabled"/>: with the mode on and
    /// both boxes clear the monitor simply stays on its manual curves, which is a valid state.
    /// </summary>
    public bool BrightnessSelected
    {
        get => _brightnessSelected;
        set
        {
            if (!SetField(ref _brightnessSelected, value)) return;
            AutoSelectionChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Whether the color-temperature channel runs on its automatic curve.</summary>
    public bool ColorTemperatureSelected
    {
        get => _colorTemperatureSelected;
        set
        {
            if (!SetField(ref _colorTemperatureSelected, value)) return;
            AutoSelectionChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Reads one channel's checkbox without allocating, for the owner's live-curve lookup.</summary>
    public bool IsSelected(CurveControlKind kind) =>
        kind == CurveControlKind.Brightness ? _brightnessSelected : _colorTemperatureSelected;

    /// <summary>
    /// Sets one channel's checkbox from code, raising the property changes but not
    /// <see cref="AutoSelectionChanged"/>: the owner is already reacting to whatever caused this.
    /// </summary>
    public void SetSelected(CurveControlKind kind, bool value)
    {
        if (kind == CurveControlKind.Brightness) _brightnessSelected = value;
        else _colorTemperatureSelected = value;

        OnPropertyChanged(nameof(BrightnessSelected));
        OnPropertyChanged(nameof(ColorTemperatureSelected));
    }

    public string LatitudeText { get => _latitudeText; set => SetRecipeField(ref _latitudeText, value); }
    public string LongitudeText { get => _longitudeText; set => SetRecipeField(ref _longitudeText, value); }
    public string TimeZoneText { get => _timeZoneText; set => SetRecipeField(ref _timeZoneText, value); }
    public string DayBrightnessText { get => _dayBrightnessText; set => SetRecipeField(ref _dayBrightnessText, value); }
    public string NightBrightnessText { get => _nightBrightnessText; set => SetRecipeField(ref _nightBrightnessText, value); }
    public string DayKelvinText { get => _dayKelvinText; set => SetRecipeField(ref _dayKelvinText, value); }
    public string NightKelvinText { get => _nightKelvinText; set => SetRecipeField(ref _nightKelvinText, value); }
    public string MorningBlendText { get => _morningBlendText; set => SetRecipeField(ref _morningBlendText, value); }
    public string EveningBlendText { get => _eveningBlendText; set => SetRecipeField(ref _eveningBlendText, value); }

    /// <summary>What the last generation produced, e.g. "日出 04:46 · 日落 19:47 · 白天 15 小时". </summary>
    /// <remarks>The owner localizes before assigning, so these three strings are stored and returned
    /// verbatim; translating them again would only corrupt text that is already localized.</remarks>
    public string SummaryText { get => _summaryText; set => SetField(ref _summaryText, value ?? string.Empty); }

    /// <summary>Last generation failure or warning; empty when the curve is exactly what was requested.</summary>
    public string StatusText { get => _statusText; set => SetField(ref _statusText, value ?? string.Empty); }

    /// <summary>Why the current text cannot be used; empty when it parses.</summary>
    public string ValidationText
    {
        get => _validationText;
        set
        {
            if (!SetField(ref _validationText, value ?? string.Empty)) return;
            OnPropertyChanged(nameof(HasValidation));
        }
    }

    /// <summary>
    /// True while <see cref="ValidationText"/> carries a message, so the view can hide the label
    /// instead of leaving an empty line. Kept separate because <c>IsVisible</c> cannot bind to a string.
    /// </summary>
    public bool HasValidation => !string.IsNullOrEmpty(_validationText);

    /// <summary>
    /// Non-blocking hint that the location and the zone probably describe different places.
    ///
    /// This never stops a save and never rewrites <see cref="TimeZoneText"/>: the user's settings are
    /// always applied exactly as entered, and the curve is still generated. It exists so a mistaken
    /// pairing is visible while it can still be corrected cheaply.
    /// </summary>
    public string LocationWarningText
    {
        get => _locationWarningText;
        set
        {
            if (!SetField(ref _locationWarningText, value ?? string.Empty)) return;
            OnPropertyChanged(nameof(HasLocationWarning));
        }
    }

    /// <summary>True while <see cref="LocationWarningText"/> carries a message.</summary>
    public bool HasLocationWarning => !string.IsNullOrEmpty(_locationWarningText);

    public ICommand RegenerateCommand { get; }

    /// <summary>
    /// Sets one recipe field and tells the owner to re-apply the recipe.
    ///
    /// Every text field of the recipe goes through here, because the owner is what turns the text into
    /// anchors: a setter that only raised <c>PropertyChanged</c> left the owner's parsed recipe stale,
    /// so the page silently kept generating from the previous coordinates and zone. The owner debounces
    /// this, and only applies a recipe that parses, so a half-typed field is still harmless.
    /// </summary>
    private void SetRecipeField(ref string field, string? value)
    {
        if (!SetField(ref field, value ?? string.Empty)) return;
        RecipeChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Sets the switch without notifying the owner, which is what the owner itself must do when it
    /// resets the mode (a generation that could not store anything, or a switch that has to be put
    /// back because a draft blocked the transition).
    /// </summary>
    public void SetEnabled(bool value) => SetField(ref _isEnabled, value);

    /// <summary>
    /// Restores the per-channel choice without notifying the owner, for the same reason as
    /// <see cref="SetEnabled"/>: the owner is the one applying the loaded document.
    /// </summary>
    public void LoadSelection(bool brightnessSelected, bool colorTemperatureSelected)
    {
        _brightnessSelected = brightnessSelected;
        _colorTemperatureSelected = colorTemperatureSelected;
        OnPropertyChanged(nameof(BrightnessSelected));
        OnPropertyChanged(nameof(ColorTemperatureSelected));
    }

    /// <summary>Replaces every field from a persisted recipe, so a load never flashes the defaults.</summary>
    public void LoadRecipe(CurveAutoSettings recipe)
    {
        // Direct field assignment, not the setters: loading a document must not look like a user edit
        // and must not queue a regeneration of the curves that were just read from disk.
        _latitudeText = FormatDouble(recipe.Latitude);
        _longitudeText = FormatDouble(recipe.Longitude);
        _timeZoneText = recipe.TimeZoneId ?? string.Empty;
        _dayBrightnessText = FormatDouble(recipe.DayBrightnessPercent);
        _nightBrightnessText = FormatDouble(recipe.NightBrightnessPercent);
        _dayKelvinText = FormatDouble(recipe.DayColorTemperatureKelvin);
        _nightKelvinText = FormatDouble(recipe.NightColorTemperatureKelvin);
        _morningBlendText = FormatDouble(recipe.MorningBlendMinutes);
        _eveningBlendText = FormatDouble(recipe.EveningBlendMinutes);
        OnPropertyChanged(string.Empty);
        ValidationText = "";
        LocationWarningText = "";
    }

    /// <summary>
    /// Validates every field and returns the recipe, or the first problem the user has to fix.
    /// Text that only fails while it is being typed is reported once the user asks for a generation.
    /// </summary>
    public bool TryBuildRecipe(out CurveAutoSettings recipe, out string error)
    {
        recipe = new CurveAutoSettings();
        error = string.Empty;

        if (!TryReadDouble(_latitudeText, MinLatitude, MaxLatitude, out var latitude))
        {
            error = Localize2(
                $"纬度必须是 -90 与 90 之间的数字。",
                "Latitude must be a number between -90 and 90.");
            return false;
        }

        if (!TryReadDouble(_longitudeText, MinLongitude, MaxLongitude, out var longitude))
        {
            error = Localize2(
                $"经度必须是 -180 与 180 之间的数字。",
                "Longitude must be a number between -180 and 180.");
            return false;
        }

        if (!TryResolveTimeZone(_timeZoneText, out var timeZone))
        {
            error = Localize2(
                $"无法识别时区“{_timeZoneText}”，请使用 IANA 名称，例如 Asia/Shanghai。",
                $"Unrecognized time zone \"{_timeZoneText}\"; use an IANA name such as Asia/Shanghai.");
            return false;
        }

        if (!TryReadDouble(_dayBrightnessText, MinPercent, MaxPercent, out var dayBrightness))
        {
            error = Localize2("白天亮度必须是 0 与 100 之间的百分比。", "Day brightness must be a percentage between 0 and 100.");
            return false;
        }

        if (!TryReadDouble(_nightBrightnessText, MinPercent, MaxPercent, out var nightBrightness))
        {
            error = Localize2("夜间亮度必须是 0 与 100 之间的百分比。", "Night brightness must be a percentage between 0 and 100.");
            return false;
        }

        if (!TryReadDouble(_dayKelvinText, MinKelvin, MaxKelvin, out var dayKelvin))
        {
            error = Localize2("白天色温必须是 1000 与 20000 之间的开尔文数。", "Day color temperature must be between 1000 and 20000 kelvin.");
            return false;
        }

        if (!TryReadDouble(_nightKelvinText, MinKelvin, MaxKelvin, out var nightKelvin))
        {
            error = Localize2("夜间色温必须是 1000 与 20000 之间的开尔文数。", "Night color temperature must be between 1000 and 20000 kelvin.");
            return false;
        }

        // The blend limits are formatted from the constants rather than typed out: the builder clamps
        // with the same numbers, so a message written by hand would start lying the moment one side moves.
        var blendRangeText = $"{FormatDouble(MinBlendMinutes)} 与 {FormatDouble(MaxBlendMinutes)}";
        if (!TryReadDouble(_morningBlendText, MinBlendMinutes, MaxBlendMinutes, out var morningBlend))
        {
            error = Localize2(
                $"日出过渡必须是 {blendRangeText} 之间的分钟数。",
                $"The sunrise blend must be between {FormatDouble(MinBlendMinutes)} and {FormatDouble(MaxBlendMinutes)} minutes.");
            return false;
        }

        if (!TryReadDouble(_eveningBlendText, MinBlendMinutes, MaxBlendMinutes, out var eveningBlend))
        {
            error = Localize2(
                $"日落过渡必须是 {blendRangeText} 之间的分钟数。",
                $"The sunset blend must be between {FormatDouble(MinBlendMinutes)} and {FormatDouble(MaxBlendMinutes)} minutes.");
            return false;
        }

        recipe = new CurveAutoSettings
        {
            Latitude = latitude,
            Longitude = longitude,
            TimeZoneId = timeZone.Id,
            DayBrightnessPercent = dayBrightness,
            NightBrightnessPercent = nightBrightness,
            DayColorTemperatureKelvin = dayKelvin,
            NightColorTemperatureKelvin = nightKelvin,
            MorningBlendMinutes = morningBlend,
            EveningBlendMinutes = eveningBlend
        };

        error = string.Empty;
        return true;
    }

    private static bool TryReadDouble(string text, double minimum, double maximum, out double value)
    {
        value = 0;
        var parsed = double.TryParse(text?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value)
            || double.TryParse(text?.Trim(), NumberStyles.Float, CultureInfo.CurrentCulture, out value);
        if (!parsed || !double.IsFinite(value)) return false;
        if (value < minimum || value > maximum)
        {
            value = 0;
            return false;
        }

        return true;
    }

    private static bool TryResolveTimeZone(string? text, out TimeZoneInfo timeZone)
    {
        timeZone = TimeZoneInfo.Utc;
        var id = text?.Trim();
        if (string.IsNullOrWhiteSpace(id)) return false;

        try
        {
            timeZone = TimeZoneInfo.FindSystemTimeZoneById(id);
            return true;
        }
        catch (Exception exception) when (exception is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return false;
        }
    }

    private static string FormatDouble(double value) =>
        Math.Round(value, 2, MidpointRounding.AwayFromZero).ToString("0.##", CultureInfo.InvariantCulture);

    private static string Localize2(string chinese, string english) =>
        LocalizationService.Instance.Language == UiLanguage.Chinese ? chinese : english;
}