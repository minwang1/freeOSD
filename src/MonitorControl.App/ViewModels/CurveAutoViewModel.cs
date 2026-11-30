using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows.Input;
using MonitorControl.App.Services;
using MonitorControl.Core.Models;
using MonitorControl.Core.Services;

namespace MonitorControl.App.ViewModels;

/// <summary>
/// Location, recipe and generation controls for the automatic curves. This view model only edits
/// text and validates it: the owner (<see cref="ControlViewModel"/>) reads <see cref="TryBuildRecipe"/>
/// and decides what to write to which monitor, so the view model itself never touches a display or
/// a file and can be validated without hardware.
/// </summary>
/// <remarks>
/// The automatic curve is a recipe, not a saved shape: the anchors are rebuilt from the location and
/// the date, so the same monitor follows the season instead of a fixed curve. Every text field is
/// editable and the recipe is applied as soon as it parses (the owner debounces this), which is why
/// invalid intermediate typing never reaches a display or the status line until the user asks for it
/// explicitly with <see cref="RegenerateCommand"/>.
///
/// Per-channel values (day/night text, checkbox state, recipe limits and units) live on the channel
/// view models in <see cref="Channels"/>, so this type knows the location, the zone and the two blend
/// windows and nothing else; adding a curve channel adds no field here.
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

    private readonly IReadOnlyList<CurveChannelViewModel> _channels;

    private bool _isEnabled;
    private string _latitudeText = "39.9042";
    private string _longitudeText = "116.4074";
    private string _timeZoneText = "Asia/Shanghai";
    private string _morningBlendText = "60";
    private string _eveningBlendText = "90";
    private CanonicalText? _summary;
    private CanonicalText? _status;
    private CanonicalText? _validation;
    private CanonicalText? _locationWarning;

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

    public CurveAutoViewModel(IReadOnlyList<CurveChannelViewModel> channels)
    {
        _channels = channels;
        RegenerateCommand = new RelayCommand(
            () => RegenerateRequested?.Invoke(this, EventArgs.Empty));
        foreach (var channel in _channels)
        {
            channel.AutoSelectionChanged += OnChannelAutoSelectionChanged;
            channel.RecipeTextChanged += OnChannelRecipeTextChanged;
        }
    }

    /// <summary>The per-channel view models, in display order. The view renders this list twice.</summary>
    public IReadOnlyList<CurveChannelViewModel> Channels => _channels;

    /// <summary>
    /// Per-monitor automatic/manual source mode. Loading a monitor restores that monitor's own value;
    /// toggling it changes only the current monitor's document/runtime. The owner persists it in the
    /// monitor's curve document and never changes it while switching to another display.
    /// </summary>
    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            if (!SetField(ref _isEnabled, value)) return;
            AutoModeChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Reads one channel's checkbox without allocating, for the owner's live-curve lookup.</summary>
    public bool IsSelected(CurveControlKind kind) => Find(kind)?.IsSelected ?? false;

    /// <summary>True while at least one channel runs on its automatic curve.</summary>
    public bool AnySelected => _channels.Any(channel => channel.IsSelected);

    /// <summary>How many channels run on their automatic curve.</summary>
    public int SelectedCount => _channels.Count(channel => channel.IsSelected);

    public string LatitudeText { get => _latitudeText; set => SetRecipeField(ref _latitudeText, value); }
    public string LongitudeText { get => _longitudeText; set => SetRecipeField(ref _longitudeText, value); }
    public string TimeZoneText { get => _timeZoneText; set => SetRecipeField(ref _timeZoneText, value); }
    public string MorningBlendText { get => _morningBlendText; set => SetRecipeField(ref _morningBlendText, value); }
    public string EveningBlendText { get => _eveningBlendText; set => SetRecipeField(ref _eveningBlendText, value); }

    /// <summary>What the last generation produced, e.g. "日出 04:46 · 日落 19:47 · 白天 15 小时". </summary>
    /// <remarks>The owner stores the sentence in its canonical form and this property renders it, so a
    /// language switch re-renders the line instead of leaving the previous language on screen.</remarks>
    public string SummaryText => _summary?.Render() ?? string.Empty;

    /// <summary>Last generation failure or warning; empty when the curve is exactly what was requested.</summary>
    public string StatusText => _status?.Render() ?? string.Empty;

    /// <summary>Why the current text cannot be used; empty when it parses.</summary>
    public string ValidationText => _validation?.Render() ?? string.Empty;

    /// <summary>
    /// True while <see cref="ValidationText"/> carries a message, so the view can hide the label
    /// instead of leaving an empty line. Kept separate because <c>IsVisible</c> cannot bind to a string.
    /// </summary>
    public bool HasValidation => _validation is not null && !_validation.IsEmpty;

    /// <summary>
    /// Non-blocking hint that the location and the zone probably describe different places.
    ///
    /// This never stops a save and never rewrites <see cref="TimeZoneText"/>: the user's settings are
    /// always applied exactly as entered, and the curve is still generated. It exists so a mistaken
    /// pairing is visible while it can still be corrected cheaply.
    /// </summary>
    public string LocationWarningText => _locationWarning?.Render() ?? string.Empty;

    /// <summary>True while <see cref="LocationWarningText"/> carries a message.</summary>
    public bool HasLocationWarning => _locationWarning is not null && !_locationWarning.IsEmpty;

    /// <summary>Stores the generation summary in its canonical form.</summary>
    internal void SetSummary(CanonicalText? text) => SetField(ref _summary, text, nameof(SummaryText));

    /// <summary>Stores the last status line in its canonical form.</summary>
    internal void SetStatus(CanonicalText? text) => SetField(ref _status, text, nameof(StatusText));

    /// <summary>Stores the validation message in its canonical form.</summary>
    internal void SetValidation(CanonicalText? text)
    {
        if (!SetField(ref _validation, text, nameof(ValidationText))) return;
        OnPropertyChanged(nameof(HasValidation));
    }

    /// <summary>Stores the location hint in its canonical form.</summary>
    internal void SetLocationWarning(CanonicalText? text)
    {
        if (!SetField(ref _locationWarning, text, nameof(LocationWarningText))) return;
        OnPropertyChanged(nameof(HasLocationWarning));
    }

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
    /// Replaces the shared fields from a persisted recipe and pushes each channel's own day/night
    /// values into its view model, so a load never flashes the defaults.
    /// </summary>
    public void LoadRecipe(CurveAutoSettings recipe)
    {
        // Direct field assignment, not the setters: loading a document must not look like a user edit
        // and must not queue a regeneration of the curves that were just read from disk.
        _latitudeText = FormatDouble(recipe.Latitude);
        _longitudeText = FormatDouble(recipe.Longitude);
        _timeZoneText = recipe.TimeZoneId ?? string.Empty;
        _morningBlendText = FormatDouble(recipe.MorningBlendMinutes);
        _eveningBlendText = FormatDouble(recipe.EveningBlendMinutes);
        foreach (var channel in _channels)
        {
            channel.LoadRecipe(recipe);
        }

        OnPropertyChanged(string.Empty);
        SetValidation(null);
        SetLocationWarning(null);
    }

    /// <summary>
    /// Validates every field and returns the recipe, or the first problem the user has to fix.
    /// Text that only fails while it is being typed is reported once the user asks for a generation.
    /// </summary>
    public bool TryBuildRecipe(out CurveAutoSettings recipe, out CanonicalText? error)
    {
        recipe = new CurveAutoSettings();
        error = null;

        if (!TryReadDouble(_latitudeText, MinLatitude, MaxLatitude, out var latitude))
        {
            error = new CanonicalText("纬度必须是 -90 与 90 之间的数字。");
            return false;
        }

        if (!TryReadDouble(_longitudeText, MinLongitude, MaxLongitude, out var longitude))
        {
            error = new CanonicalText("经度必须是 -180 与 180 之间的数字。");
            return false;
        }

        if (!CurveTimeZone.TryResolve(_timeZoneText, out var timeZone))
        {
            error = new CanonicalText(
                "无法识别时区“{0}”，请使用 IANA 名称，例如 Asia/Shanghai。",
                _timeZoneText);
            return false;
        }

        // The blend limits are formatted from the constants rather than typed out: the builder clamps
        // with the same numbers, so a message written by hand would start lying the moment one side moves.
        if (!TryReadDouble(_morningBlendText, MinBlendMinutes, MaxBlendMinutes, out var morningBlend))
        {
            error = new CanonicalText("日出过渡必须是 {0} 之间的分钟数。", BlendRangeText());
            return false;
        }

        if (!TryReadDouble(_eveningBlendText, MinBlendMinutes, MaxBlendMinutes, out var eveningBlend))
        {
            error = new CanonicalText("日落过渡必须是 {0} 之间的分钟数。", BlendRangeText());
            return false;
        }

        recipe = new CurveAutoSettings
        {
            Latitude = latitude,
            Longitude = longitude,
            TimeZoneId = timeZone.Id,
            MorningBlendMinutes = morningBlend,
            EveningBlendMinutes = eveningBlend
        };

        // Each channel validates its own text against its own limits and unit, and writes its own
        // two fields back into the recipe; no channel is special-cased here.
        foreach (var channel in _channels)
        {
            if (!TryReadDouble(channel.DayText, channel.RecipeMinimum, channel.RecipeMaximum, out var day))
            {
                error = channel.DescribeDayRangeError();
                return false;
            }

            if (!TryReadDouble(channel.NightText, channel.RecipeMinimum, channel.RecipeMaximum, out var night))
            {
                error = channel.DescribeNightRangeError();
                return false;
            }

            recipe = channel.Definition.WithDayValue(recipe, day);
            recipe = channel.Definition.WithNightValue(recipe, night);
        }

        error = null;
        return true;
    }

    private CurveChannelViewModel? Find(CurveControlKind kind) =>
        _channels.FirstOrDefault(channel => channel.Kind == kind);

    private void OnChannelAutoSelectionChanged(object? sender, EventArgs e) =>
        AutoSelectionChanged?.Invoke(this, EventArgs.Empty);

    private void OnChannelRecipeTextChanged(object? sender, EventArgs e) =>
        RecipeChanged?.Invoke(this, EventArgs.Empty);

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

    private static string FormatDouble(double value) =>
        Math.Round(value, 2, MidpointRounding.AwayFromZero).ToString("0.##", CultureInfo.InvariantCulture);

    /// <summary>
    /// The allowed blend range as one canonical phrase. The pack owns the word that joins the two
    /// numbers, so the sentence around it stays a single template key.
    /// </summary>
    private static CanonicalText BlendRangeText() => new(
        "{0} 与 {1}",
        FormatDouble(MinBlendMinutes),
        FormatDouble(MaxBlendMinutes));

}
