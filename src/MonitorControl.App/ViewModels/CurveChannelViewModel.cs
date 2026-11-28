using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows.Input;
using MonitorControl.Core.Models;
using MonitorControl.Core.Services;
using MonitorControl.App.Services;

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
    private IReadOnlyList<CurveRecipeOption> _recipeOptions = Array.Empty<CurveRecipeOption>();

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

    /// <summary>自动曲线配方下拉的档位；连续通道没有档位，离散通道按显示器上报的升序给出。</summary>
    public IReadOnlyList<CurveRecipeOption> RecipeOptions
    {
        get => _recipeOptions;
        private set
        {
            SetField(ref _recipeOptions, value, nameof(RecipeOptions));
            OnPropertyChanged(nameof(HasRecipeOptions));
        }
    }

    /// <summary>是否存在可选择的配方档位；false 时页面回退成普通文本框。</summary>
    public bool HasRecipeOptions => _recipeOptions.Count > 0;

    /// <summary>白天配方对应的下拉项；文本不是数值时返回 null。</summary>
    public CurveRecipeOption? DayOption
    {
        get => MatchRecipeOption(_dayText);
        set
        {
            if (value is not null) DayText = value.Value;
        }
    }

    /// <summary>夜间配方对应的下拉项；文本不是数值时返回 null。</summary>
    public CurveRecipeOption? NightOption
    {
        get => MatchRecipeOption(_nightText);
        set
        {
            if (value is not null) NightText = value.Value;
        }
    }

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
    public CanonicalText DescribeDayRangeError() => DescribeRangeError(DayLabelText);

    /// <summary>Why the night field cannot be used, in the user's language.</summary>
    public CanonicalText DescribeNightRangeError() => DescribeRangeError(NightLabelText);

    /// <summary>Day field label in canonical form, so a stored message can be re-rendered.</summary>
    private CanonicalText DayLabelText => new("{0}{1}", new CanonicalText("白天"), TitleText);

    /// <summary>Night field label in canonical form, so a stored message can be re-rendered.</summary>
    private CanonicalText NightLabelText => new("{0}{1}", new CanonicalText("夜间"), TitleText);

    /// <summary>The channel title in canonical form.</summary>
    private CanonicalText TitleText => new(Definition.TitleZh);

    private CanonicalText DescribeRangeError(CanonicalText label) => new(
        "{0}必须是 {1} 到 {2} {3} 之间的数值。",
        label,
        FormatRecipeValue(RecipeMinimum),
        FormatRecipeValue(RecipeMaximum),
        Unit);

    private void SetRecipeField(ref string field, string? value, string propertyName)
    {
        var text = value ?? string.Empty;
        if (!SetField(ref field, text, propertyName)) return;
        RecipeTextChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnChartPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(CurveChartViewModel.Range):
                RebuildRecipeOptions();
                break;
            case nameof(CurveChartViewModel.HasDraft):
            case null:
            case "":
                CommitDraftCommand.RaiseCanExecuteChanged();
                CancelDraftCommand.RaiseCanExecuteChanged();
                break;
        }
    }

    /// <summary>
    /// 重新生成自动曲线配方下拉的档位。只有离散通道（色温）有档位，而且只有能被命名为开尔文
    /// 温度的档位才会出现，避免为一个无名码凭空造出温度；连续通道保持空列表，页面回退成文本框。
    /// </summary>
    private void RebuildRecipeOptions()
    {
        var options = new List<CurveRecipeOption>();
        if (Definition.IsDiscrete)
        {
            // CurveCapabilityMapper 已按升序给出档位，这里不再排序。
            foreach (var raw in Chart.Range.DiscreteValues)
            {
                if (!Services.CurveDisplayLabels.TryGetKelvin(raw, out var kelvin) &&
                    !Services.CurveDisplayLabels.TryParseKelvin(Chart.OptionLabel?.Invoke(raw), out kelvin))
                {
                    continue;
                }

                var text = FormatRecipeValue(kelvin);
                options.Add(new CurveRecipeOption(text, $"{text} K"));
            }
        }

        RecipeOptions = options;
        if (options.Count == 0) return;

        // 档位已知时把用户文本吸附到最近档位；走正常属性 setter，从而触发校验与 RecipeTextChanged。
        var dayMatch = MatchRecipeOption(_dayText);
        if (dayMatch is not null && dayMatch.Value != _dayText) DayText = dayMatch.Value;

        var nightMatch = MatchRecipeOption(_nightText);
        if (nightMatch is not null && nightMatch.Value != _nightText) NightText = nightMatch.Value;
    }

    /// <summary>
    /// 把配方文本吸附到最近的档位，语义与 <c>CurveEvaluator.NearestOption</c> 一致：并列时取先出现的档位。
    /// 文本不是数值或没有任何可解析的档位时返回 null。
    /// </summary>
    private CurveRecipeOption? MatchRecipeOption(string text)
    {
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)) return null;

        CurveRecipeOption? best = null;
        var bestDistance = double.MaxValue;
        foreach (var option in _recipeOptions)
        {
            if (!double.TryParse(option.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var optionValue)) continue;

            var distance = Math.Abs(optionValue - value);
            if (distance >= bestDistance) continue;

            best = option;
            bestDistance = distance;
        }

        return best;
    }
}

/// <summary>自动曲线配方下拉里的一项：配方空间数值字符串 + 下拉显示文本。</summary>
public sealed record CurveRecipeOption(string Value, string Label)
{
    public override string ToString() => Label;
}