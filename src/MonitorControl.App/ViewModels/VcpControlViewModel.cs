using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using MonitorControl.Core.Models;

namespace MonitorControl.App.ViewModels;

public sealed class VcpControlViewModel : ObservableObject
{
    private readonly ControlViewModel _owner;
    private readonly string _name;
    private readonly bool _isContinuous;
    private CancellationTokenSource? _debounce;
    private double _value;
    private uint? _confirmedValue;
    private VcpValueOption? _selectedOption;
    private string? _errorText;
    private bool _isWriting;
    private bool _isReadable;

    internal VcpControlViewModel(
        ControlViewModel owner,
        byte code,
        string name,
        bool isContinuous,
        MonitorId monitorId,
        uint maximum,
        string? errorText,
        uint? currentValue,
        IReadOnlyList<VcpValueOption>? options = null)
    {
        _owner = owner;
        Code = code;
        _name = name;
        MonitorId = monitorId;
        _isContinuous = isContinuous;
        Maximum = isContinuous ? Math.Max(1u, maximum) : uint.MaxValue;
        Options = new ObservableCollection<VcpValueOption>(options ?? []);
        _errorText = errorText;
        _isReadable = currentValue.HasValue;
        if (currentValue.HasValue)
        {
            _confirmedValue = currentValue.Value;
            _value = Math.Min((double)currentValue.Value, Maximum);
            _selectedOption = Options.FirstOrDefault(option => option.Value == currentValue.Value);
            if (_selectedOption is null && !_isContinuous)
            {
                var observed = new VcpValueOption(currentValue.Value, $"当前值 0x{currentValue.Value:X2}（未映射）");
                Options.Insert(0, observed);
                _selectedOption = observed;
            }
        }
        ApplyCommand = new AsyncCommand(() => _owner.ApplyDiscreteAsync(this),
            () => !_isContinuous && IsReadable && SelectedOption is not null && !IsWriting);
    }

    public byte Code { get; }
    public string Name => _name;
    public string DisplayName => Localize(_name);
    public MonitorId MonitorId { get; }
    public bool IsReadable
    {
        get => _isReadable;
        private set
        {
            if (!SetField(ref _isReadable, value)) return;
            if (ApplyCommand is AsyncCommand command) command.RaiseCanExecuteChanged();
        }
    }
    public bool IsContinuous => _isContinuous;
    public double Minimum => 0;
    public double Maximum { get; }
    public ObservableCollection<VcpValueOption> Options { get; }
    public ICommand ApplyCommand { get; }

    /// <summary>
    /// User intent (slider drag): records the draft value and schedules the debounced hardware
    /// write. Programmatic code must use <see cref="SetValueCore"/> or the adoption methods
    /// below so a rebuild can never be mistaken for a user drag. The draft is adopted as the
    /// confirmed value only after a verified readback (<see cref="SetReadValue"/>).
    /// </summary>
    public double Value
    {
        get => _value;
        set
        {
            var clamped = Math.Clamp(value, Minimum, Maximum);
            if (!SetValueCore(clamped)) return;
            if (_isContinuous && IsReadable)
            {
                _owner.OnContinuousValueChanged(this, clamped);
            }
        }
    }

    /// <summary>Core write path: backing field + derived notifications only, no hardware intent.</summary>
    internal bool SetValueCore(double value)
    {
        var clamped = Math.Clamp(value, Minimum, Maximum);
        if (!SetField(ref _value, clamped)) return false;
        OnPropertyChanged(nameof(ValueText));
        return true;
    }

    /// <summary>
    /// Whether the shown value differs from the last hardware-confirmed value (slider draft in
    /// flight, or an unapplied discrete selection). Consulted at adoption points
    /// (<see cref="SetReadValue"/>): a dirty draft is never mirrored over — the confirmed value
    /// still advances underneath it, and the draft resolves through its own write/apply path or
    /// an explicit restore-to-confirmed. The control-page rebuild likewise never writes drafts.
    /// </summary>
    internal bool HasUnconfirmedDraft
    {
        get
        {
            if (!TryGetConfirmedValue(out var confirmed)) return false;
            return _isContinuous
                ? (uint)Math.Round(_value, MidpointRounding.AwayFromZero) != confirmed
                : SelectedOption?.Value != confirmed;
        }
    }

    public string ValueText => IsReadable ? Math.Round(Value).ToString("0") : "—";
    public string? ErrorText
    {
        get => _errorText is null ? null : Localize(_errorText);
        internal set
        {
            if (!SetField(ref _errorText, value)) return;
            OnPropertyChanged(nameof(HasError));
        }
    }

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorText);

    public bool IsWriting
    {
        get => _isWriting;
        internal set
        {
            if (!SetField(ref _isWriting, value)) return;
            if (ApplyCommand is AsyncCommand command) command.RaiseCanExecuteChanged();
        }
    }

    /// <summary>
    /// User intent (picker draft): records the selection only; hardware is written by
    /// <see cref="ApplyCommand"/>. Null assignments are picker write-backs (selection clears
    /// while collections swap or the window cycles the picker to repaint a localized label) and
    /// are ignored — clearing happens only through the core path.
    /// </summary>
    public VcpValueOption? SelectedOption
    {
        get => _selectedOption;
        set
        {
            if (value is null) return;
            SetSelectedOptionCore(value);
        }
    }

    /// <summary>Core write path for the discrete draft: backing field + derived notifications only.</summary>
    internal void SetSelectedOptionCore(VcpValueOption? value)
    {
        if (!SetField(ref _selectedOption, value)) return;
        if (ApplyCommand is AsyncCommand command) command.RaiseCanExecuteChanged();
    }

    /// <summary>Unconditional re-read of the discrete selection (picker revert after a failed apply).</summary>
    internal void RaiseSelectionChanged() => OnPropertyChanged(nameof(SelectedOption));

    /// <summary>Unconditional re-reads of every bound value; used by the owner's single rebuild entry.</summary>
    internal void NotifyDerivedState()
    {
        OnPropertyChanged(nameof(Value));
        OnPropertyChanged(nameof(ValueText));
        OnPropertyChanged(nameof(SelectedOption));
        OnPropertyChanged(nameof(IsReadable));
    }

    /// <summary>
    /// Adoption point: a hardware readback (or a verified external write) becomes the confirmed
    /// value. The shown draft mirrors it too — unless a dirty draft is in flight (slider drag
    /// awaiting its debounced write, unapplied discrete selection): then only the confirmed
    /// value advances and the draft stays on screen to resolve through its own path (a
    /// background curve/profile write must not silently swallow the user's drag; the manual
    /// write paths are unaffected because their completion guard, IsVcpCompletionCurrent,
    /// already requires draft == requested value before adopting). For discrete controls the
    /// adopted option is still ensured in <see cref="Options"/> so a later restore finds it.
    /// </summary>
    internal void SetReadValue(uint value)
    {
        var draftIsDirty = HasUnconfirmedDraft;
        _confirmedValue = value;
        var option = !_isContinuous ? EnsureOption(value) : null;
        if (!draftIsDirty)
        {
            SetValueCore(_isContinuous ? Math.Clamp(value, Minimum, Maximum) : value);
            if (!_isContinuous) SetSelectedOptionCore(option);
        }
        else if (!_isContinuous)
        {
            // The discrete draft lives in _selectedOption; _value is only its hidden mirror of
            // the confirmed value (the key RestoreSelectedValue looks up). Advance the mirror
            // without touching the draft selection, or a later cancel-restore would revert to
            // the pre-adoption value instead of the newly confirmed one.
            SetValueCore(value);
        }
        OnPropertyChanged(nameof(Value));
        IsReadable = true;
        _owner.RefreshControlPageState();
    }

    private VcpValueOption EnsureOption(uint value)
    {
        var option = Options.FirstOrDefault(item => item.Value == value);
        if (option is null)
        {
            option = new VcpValueOption(value, $"当前值 0x{value:X2}（未映射）");
            Options.Insert(0, option);
        }
        return option;
    }

    internal void RestoreSelectedValue()
    {
        // Resolve by the confirmed value (the truth), falling back to the hidden mirror only
        // when nothing is confirmed yet.
        var target = _confirmedValue ?? (uint)_value;
        SetSelectedOptionCore(Options.FirstOrDefault(option => option.Value == target));
        // A failed/cancelled apply can leave the field unchanged (draft already equal), yet the
        // bound picker must still be told to revert its visual selection.
        RaiseSelectionChanged();
    }

    internal void RestoreConfirmedValue()
    {
        if (!_confirmedValue.HasValue) return;
        SetValueCore(_isContinuous
            ? Math.Clamp(_confirmedValue.Value, Minimum, Maximum)
            : _confirmedValue.Value);
        OnPropertyChanged(nameof(Value));
        if (!_isContinuous) RestoreSelectedValue();
        _owner.RefreshControlPageState();
    }

    internal void MarkValueUnknown()
    {
        _confirmedValue = null;
        IsReadable = false;
        SetSelectedOptionCore(null);
        OnPropertyChanged(nameof(ValueText));
        _owner.RefreshControlPageState();
    }

    internal bool IsSelectionCurrent(uint value) => _isContinuous
        ? (uint)Math.Round(Value, MidpointRounding.AwayFromZero) == value
        : SelectedOption?.Value == value;

    internal bool TryGetConfirmedValue(out uint value)
    {
        value = _confirmedValue.GetValueOrDefault();
        return IsReadable && _confirmedValue.HasValue;
    }

    internal CancellationToken RestartDebounce()
    {
        _debounce?.Cancel();
        _debounce?.Dispose();
        _debounce = new CancellationTokenSource();
        return _debounce.Token;
    }
}
