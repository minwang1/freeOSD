using MonitorControl.App.ViewModels;

using System;
using System.Collections.ObjectModel;

namespace MonitorControl.App.ViewModels;

public sealed class ProfileSettingItemViewModel : ObservableObject
{
    private bool _isEnabled;
    private string _value;
    private bool _canEdit;
    private bool _canEditForCurrentMonitor;
    private bool _usesSlider;
    private double _sliderValue;
    private uint _vcpMaximum;
    private ProfileSettingOptionViewModel? _selectedOption;

    public ProfileSettingItemViewModel(string key, string name, string value, bool isEnabled, byte? vcpCode = null, bool usesSlider = false, uint vcpMaximum = 0, bool canEditForCurrentMonitor = true)
    {
        Key = key;
        Name = name;
        _value = value;
        _isEnabled = isEnabled;
        VcpCode = vcpCode;
        _canEditForCurrentMonitor = canEditForCurrentMonitor;
        _usesSlider = usesSlider;
        _vcpMaximum = vcpMaximum;
        if (usesSlider && uint.TryParse(value, out var vcp))
            _sliderValue = VcpToSlider(vcp);
    }

    public string Key { get; }
    public string Name { get; }
    public string DisplayName => Localize(Name);
    public byte? VcpCode { get; }
    public ObservableCollection<ProfileSettingOptionViewModel> Options { get; } = [];
    public bool UsesDropdown => Options.Count > 0;
    public bool UsesSlider => _usesSlider;
    public bool UsesTextInput => !UsesSlider && !UsesDropdown;
    public ProfileSettingOptionViewModel? SelectedOption
    {
        get => _selectedOption;
        set
        {
            if (!SetField(ref _selectedOption, value) || value is null) return;
            Value = value.Value;
        }
    }
    public bool CanEdit { get => _canEdit; set { if (SetField(ref _canEdit, value)) { OnPropertyChanged(nameof(CanEditValue)); OnPropertyChanged(nameof(CanEditSlider)); } } }
    /// <summary>Whether this row may be edited given the currently selected monitor matches the preset's monitor.</summary>
    public bool CanEditForCurrentMonitor
    {
        get => _canEditForCurrentMonitor;
        set => SetField(ref _canEditForCurrentMonitor, value);
    }
    public bool CanEditValue => CanEdit && !UsesDropdown && !UsesSlider;
    public bool CanEditSlider => CanEdit && UsesSlider;
    public bool IsEnabled { get => _isEnabled; set => SetField(ref _isEnabled, value); }
    public string Value
    {
        get => _value;
        set
        {
            if (!SetField(ref _value, value)) return;
            if (UsesSlider && uint.TryParse(value, out var vcp))
                _sliderValue = VcpToSlider(vcp);
            OnPropertyChanged(nameof(SliderValue));
        }
    }
    public double SliderValue
    {
        get => _sliderValue;
        set
        {
            var clamped = Math.Clamp(value, 0, 100);
            if (!SetField(ref _sliderValue, clamped)) return;
            if (UsesSlider)
                Value = SliderToVcp(clamped).ToString();
        }
    }
    public double SliderMaximum => 100;
    public uint VcpMaximum => _vcpMaximum;

    private double VcpToSlider(uint vcp) => _vcpMaximum > 0 ? vcp * 100.0 / _vcpMaximum : 0;
    private uint SliderToVcp(double slider) => _vcpMaximum > 0 ? (uint)Math.Round(slider * _vcpMaximum / 100.0) : 0;

    public void AddOption(string value, string label, bool isAvailable = true)
    {
        Options.Add(new ProfileSettingOptionViewModel(value, label, isAvailable));
        OnPropertyChanged(nameof(UsesDropdown));
        OnPropertyChanged(nameof(UsesTextInput));
        OnPropertyChanged(nameof(CanEditValue));
        if (string.Equals(Value, value, StringComparison.OrdinalIgnoreCase))
            _selectedOption = Options[^1];
        OnPropertyChanged(nameof(SelectedOption));
    }
}

public sealed record ProfileSettingOptionViewModel(string Value, string Label, bool IsAvailable = true)
{
    public string LocalizedLabel => MonitorControl.App.Services.LocalizationService.Translate(Label);

    // Arc pickers fall back to ToString() when no TextSelector/ItemTemplate is supplied.
    // Returning the localized label keeps every picker readable in both UI languages.
    public override string ToString() => LocalizedLabel;
}
