using System.Windows.Input;
using MonitorControl.Core.Models;

namespace MonitorControl.App.ViewModels;

/// <summary>
/// One row of the color-profile list: profile name, default marker, and per-row
/// Apply/Delete buttons. Rows are rebuilt from the profile snapshot on every color-page
/// refresh (derived projection, like the picker collection before it), so the captured
/// <see cref="CanDelete"/>/<see cref="CanApply"/> flags are always current at build time.
/// The buttons share the page's parameterized commands and pass <see cref="Profile"/>
/// as the command parameter, so a row acts on its own profile whether or not it is selected.
/// Row selection itself is mirrored through the page's SelectedDisplayColorProfileRow property.
/// </summary>
public sealed class DisplayColorProfileRowViewModel
{
    public DisplayColorProfileRowViewModel(DisplayColorProfile profile, ICommand applyCommand, ICommand deleteCommand, bool canApply, bool canDelete)
    {
        Profile = profile;
        ApplyCommand = applyCommand;
        DeleteCommand = deleteCommand;
        CanApply = canApply;
        CanDelete = canDelete;
    }

    public DisplayColorProfile Profile { get; }

    public string Name => Profile.Name;

    public bool IsDefault => Profile.IsDefault;

    public ICommand ApplyCommand { get; }

    public ICommand DeleteCommand { get; }

    public bool CanApply { get; }

    public bool CanDelete { get; }
}
