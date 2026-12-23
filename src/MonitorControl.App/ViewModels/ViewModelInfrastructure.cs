using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows.Input;

namespace MonitorControl.App.ViewModels;

public sealed class VcpValueOption : ObservableObject
{
    public VcpValueOption(uint value, string sourceLabel)
    {
        Value = value;
        SourceLabel = sourceLabel;
    }

    public uint Value { get; }
    public string SourceLabel { get; }
    public string Label => SourceLabel;
    public string LocalizedLabel => MonitorControl.App.Services.LocalizationService.Translate(SourceLabel);
    public override string ToString() => LocalizedLabel;
}

public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    /// <summary>
    /// Re-reads every bound property, used when the UI language changes. Overridden where a property
    /// is not enough — a curve chart also has to rebuild the rows that embed a device label.
    /// </summary>
    public virtual void NotifyLocalizationChanged() => OnPropertyChanged(string.Empty);

    protected static string Localize(string text) => MonitorControl.App.Services.LocalizationService.Translate(text);
}

public sealed class RelayCommand : ICommand
{
    private readonly Action _execute;
    private readonly Func<bool>? _canExecute;

    public RelayCommand(Action execute, Func<bool>? canExecute = null)
    {
        _execute = execute ?? throw new ArgumentNullException(nameof(execute));
        _canExecute = canExecute;
    }

    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter) => _canExecute?.Invoke() ?? true;

    public void Execute(object? parameter)
    {
        if (!CanExecute(parameter)) return;
        _execute();
    }

    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}

public sealed class AsyncCommand : ICommand
{
    private readonly Func<Task> _execute;
    private readonly Func<bool>? _canExecute;
    private readonly Func<object?, Task>? _executeWithParameter;
    private readonly Func<object?, bool>? _canExecuteWithParameter;
    private bool _isExecuting;

    public AsyncCommand(Func<Task> execute, Func<bool>? canExecute = null)
    {
        _execute = execute;
        _canExecute = canExecute;
    }

    /// <summary>Parameterized variant (list-row buttons): the command parameter is the row's
    /// target object; a null parameter must be resolved by the handler (usually the current
    /// selection), so parameterless programmatic execution keeps working unchanged.</summary>
    public AsyncCommand(Func<object?, Task> execute, Func<object?, bool>? canExecute = null)
    {
        _execute = () => Task.CompletedTask;
        _executeWithParameter = execute;
        _canExecuteWithParameter = canExecute;
    }

    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter) => !_isExecuting &&
        (_canExecuteWithParameter?.Invoke(parameter) ?? _canExecute?.Invoke() ?? true);

    public async void Execute(object? parameter)
    {
        if (!CanExecute(parameter)) return;
        _isExecuting = true;
        RaiseCanExecuteChanged();
        try
        {
            await (_executeWithParameter?.Invoke(parameter) ?? _execute());
        }
        finally
        {
            _isExecuting = false;
            RaiseCanExecuteChanged();
        }
    }

    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}
