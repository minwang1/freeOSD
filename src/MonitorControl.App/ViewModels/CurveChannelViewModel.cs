using System;
using System.Windows.Input;
using MonitorControl.Core.Models;
using MonitorControl.Core.Services;

namespace MonitorControl.App.ViewModels;

/// <summary>
/// One curve channel as the curve page sees it: the chart, the manual and automatic curves behind
/// it, whether automatic mode drives it, and the day/night recipe fields that belong to it.
///
/// The page binds to a list of these and never names a channel, so a new entry in
/// <see cref="CurveChannels"/> appears with no XAML and no view-model change. This type only holds
/// state and raises events: the owner (<see cref="ControlViewModel"/>) pushes loaded curves in,
/// reads the recipe text out and performs the save/publish work.
/// </summary>
public sealed partial class CurveChannelViewModel : ObservableObject
{
    private CurveSettings _manual;
    private CurveAutoSlot? _auto;
    private bool _isSelected;
    private string _dayText;
    private string _nightText;

    public CurveChannelViewModel(CurveChannelDefinition definition)
    {
        Definition = definition;
        Kind = definition.Kind;
        Chart = new CurveChartViewModel(definition);

        _manual = CurveSettings.Create(false, 0);
        var defaults = new CurveAutoSettings();
        _dayText = FormatRecipeValue(definition.DayValue(defaults));
        _nightText = FormatRecipeValue(definition.NightValue(defaults));

        CommitDraftCommand = new RelayCommand(
            () => CommitDraftRequested?.Invoke(this, EventArgs.Empty),
            () => Chart.HasDraft);
        CancelDraftCommand = new RelayCommand(
            () => CancelDraftRequested?.Invoke(this, EventArgs.Empty),
            () => Chart.HasDraft);
        Chart.PropertyChanged += OnChartPropertyChanged;
    }

    /// <summary>The channel this row describes; carries titles, unit, range and conversions.</summary>
    public CurveChannelDefinition Definition { get; }

    public CurveControlKind Kind { get; }

    /// <summary>Localized card and field title, for example 亮度 / Brightness.</summary>
    public string Title => Localize(Definition.TitleZh);

    /// <summary>The chart of this channel; the page template binds to it directly.</summary>
    public CurveChartViewModel Chart { get; }

    /// <summary>The stored manual curve. The owner writes it; the chart is refreshed from it.</summary>
    public CurveSettings Manual
    {
        get => _manual;
        internal set => SetField(ref _manual, value);
    }

    /// <summary>The stored automatic curve, or null when this channel has none.</summary>
    public CurveAutoSlot? Auto
    {
        get => _auto;
        internal set => SetField(ref _auto, value);
    }

    /// <summary>Whether automatic mode drives this channel. Two-way bound by the page.</summary>
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (!SetField(ref _isSelected, value)) return;
            AutoSelectionChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>The "day" recipe value as text, for example 80 or 6500.</summary>
    public string DayText
    {
        get => _dayText;
        set => SetRecipeField(ref _dayText, value, nameof(DayText));
    }

    /// <summary>The "night" recipe value as text.</summary>
    public string NightText
    {
        get => _nightText;
        set => SetRecipeField(ref _nightText, value, nameof(NightText));
    }

    /// <summary>Localized field label such as 白天亮度 / Day brightness.</summary>
    public string DayLabel => $"{Localize("白天")}{Title}";

    /// <summary>Localized field label such as 夜间亮度 / Night brightness.</summary>
    public string NightLabel => $"{Localize("夜间")}{Title}";

    /// <summary>Day field label with its unit, for example 白天亮度 % / Day brightness %.</summary>
    public string DayFieldLabel => $"{DayLabel} {Unit}";

    /// <summary>Night field label with its unit, for example 夜间亮度 % / Night brightness %.</summary>
    public string NightFieldLabel => $"{NightLabel} {Unit}";

    /// <summary>Unit of both recipe fields, for example % or K.</summary>
    public string Unit => Definition.RecipeUnit;

    /// <summary>Lowest value the recipe accepts, from the channel descriptor.</summary>
    public double RecipeMinimum => Definition.RecipeMinimum;

    /// <summary>Highest value the recipe accepts, from the channel descriptor.</summary>
    public double RecipeMaximum => Definition.RecipeMaximum;

    /// <summary>Saves the open draft of this channel (Ctrl+S in its chart).</summary>
    public RelayCommand CommitDraftCommand { get; }

    /// <summary>Restores the anchors the draft started from (Esc in its chart).</summary>
    public RelayCommand CancelDraftCommand { get; }

    /// <summary>Raised when the user ticks or unticks this channel for automatic mode.</summary>
    public event EventHandler? AutoSelectionChanged;

    /// <summary>Raised when the user edits one of the recipe fields.</summary>
    public event EventHandler? RecipeTextChanged;

    /// <summary>Raised when the user asks to save the open draft.</summary>
    public event EventHandler? CommitDraftRequested;

    /// <summary>Raised when the user asks to discard the open draft.</summary>
    public event EventHandler? CancelDraftRequested;

    /// <summary>Pushes the loaded selection without raising <see cref="AutoSelectionChanged"/>.</summary>
    public void LoadSelection(bool isSelected)
    {
        _isSelected = isSelected;
        OnPropertyChanged(nameof(IsSelected));
    }

    /// <summary>Pushes the loaded recipe without raising <see cref="RecipeTextChanged"/>.</summary>
    public void LoadRecipe(CurveAutoSettings recipe)
    {
        _dayText = FormatRecipeValue(Definition.DayValue(recipe));
        _nightText = FormatRecipeValue(Definition.NightValue(recipe));
        OnPropertyChanged(nameof(DayText));
        OnPropertyChanged(nameof(NightText));
    }

    /// <summary>Formats one recipe value the way the field shows it.</summary>
    public static string FormatRecipeValue(double value) =>
        Math.Round(value, 2, MidpointRounding.AwayFromZero).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Why the day field cannot be used, in the user's language.</summary>
    public string DescribeDayRangeError() => DescribeRangeError(DayLabel);

    /// <summary>Why the night field cannot be used, in the user's language.</summary>
    public string DescribeNightRangeError() => DescribeRangeError(NightLabel);

    private string DescribeRangeError(string label) => Localize2(
        $"{label}必须是 {FormatRecipeValue(RecipeMinimum)} 到 {FormatRecipeValue(RecipeMaximum)} {Unit} 之间的数值。",
        $"{label} must be between {FormatRecipeValue(RecipeMinimum)} and {FormatRecipeValue(RecipeMaximum)} {Unit}.");

    private static string Localize2(string chinese, string english) =>
        Services.LocalizationService.Instance.Language == Services.UiLanguage.Chinese ? chinese : english;

    private void SetRecipeField(ref string field, string? value, string propertyName)
    {
        var text = value ?? string.Empty;
        if (!SetField(ref field, text, propertyName)) return;
        RecipeTextChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnChartPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(CurveChartViewModel.HasDraft) or null or "")) return;
        CommitDraftCommand.RaiseCanExecuteChanged();
        CancelDraftCommand.RaiseCanExecuteChanged();
    }
}