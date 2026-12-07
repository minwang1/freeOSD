using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using MonitorControl.Core.Services;
using MonitorControl.Core.Models;
using MonitorControl.App.Controls;
using MonitorControl.App.Diagnostics;
using MonitorControl.App.Localization;
using MonitorControl.App.ViewModels;
using MonitorControl.App.Services;
using Avalonia.VisualTree;
using ArcButton = TKCode.Arc.Button;
using TKCode.Arc.DesignTokens;

namespace MonitorControl.App;

public partial class MainWindow : Window
{
    private readonly ControlViewModel? _viewModel;
    private readonly WindowSettingsStore _windowSettingsStore = new();
    // Diagnostic dedupe: the picker label callbacks run for every item and on every selection
    // change, so only the first occurrence of a binding/label state is written to the log.
    private readonly HashSet<string> _loggedPickerStates = new(StringComparer.Ordinal);
    private const int MaxLoggedPickerStates = 64;
    // Temporary full-screen number windows; closed with the main window so a shutdown or a crash
    // path that ends the window never leaves an overlay behind.
    private readonly DisplayIdentifyOverlay _identifyOverlay = new();
    // Built per call (not cached) because the labels must follow the current language; a static
    // initializer would freeze them in whatever language was active when the type was first used.
    private static AppearanceOption[] CreateAppearanceOptions() =>
    [
        new(AppearanceMode.System, LocalizationService.Translate("Appearance.System")),
        new(AppearanceMode.Light, LocalizationService.Translate("Appearance.Light")),
        new(AppearanceMode.Dark, LocalizationService.Translate("Appearance.Dark"))
    ];

    private static AccentColorOption[] CreateAccentOptions() =>
    [
        new(AccentColor.SoftBlue, LocalizationService.Translate("Accent.Blue"), new SolidColorBrush(Color.FromRgb(105, 151, 190))),
        new(AccentColor.SoftGreen, LocalizationService.Translate("Accent.Green"), new SolidColorBrush(Color.FromRgb(105, 157, 130))),
        new(AccentColor.SoftOrange, LocalizationService.Translate("Accent.Orange"), new SolidColorBrush(Color.FromRgb(204, 139, 94))),
        new(AccentColor.Charcoal, LocalizationService.Translate("Accent.Charcoal"), new SolidColorBrush(Color.FromRgb(80, 88, 96)))
    ];

    private static readonly LanguageOption[] LanguageOptions = LanguageCatalog.All
        .Select(pack => new LanguageOption(pack.Id, pack.DisplayName))
        .ToArray();

    private sealed record AppearanceOption(AppearanceMode Mode, string Label);
    private sealed record LanguageOption(UiLanguage Language, string Label);

    public bool AllowClose { get; set; }
    public bool TrayAvailable { get; set; }

    public MainWindow()
    {
        InitializeComponent();
        ConfigureCurveAutoSwitchDiagnostics();
        Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://freeOSD/Assets/freeosd-logo.ico")));
        ConfigureArcPickerTextSelectors();
    }

    public MainWindow(
        ControlViewModel viewModel,
        AppearanceMode appearanceMode = AppearanceMode.System,
        AccentColor accentColor = AccentColor.SoftBlue,
        UiLanguage language = UiLanguage.Chinese)
    {
        InitializeComponent();
        ConfigureCurveAutoSwitchDiagnostics();
        Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://freeOSD/Assets/freeosd-logo.ico")));
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        ConfigureArcPickerTextSelectors();
        _viewModel.ConfirmInputSourceAsync = ConfirmInputSourceAsync;
        _viewModel.ConfirmDisplayModeTrialAsync = ConfirmDisplayModeTrialAsync;
        _viewModel.AddAutomationRuleDialogAsync = AddAutomationRuleDialogAsync;
        _viewModel.PickDisplayColorProfileFileAsync = PickDisplayColorProfileFileAsync;
        _viewModel.PromptRgbProfileFileNameAsync = PromptRgbProfileFileNameAsync;
        _viewModel.ConfirmGeneratedRgbProfileDeletionAsync = ConfirmGeneratedRgbProfileDeletionAsync;
        _viewModel.ResolveUnsavedProfileEditsAsync = PromptUnsavedProfileEditsAsync;
        _viewModel.ConfirmDiscardProfileEditsAsync = ConfirmDiscardProfileEditsAsync;
        _viewModel.ConfirmProfileDeletionAsync = ConfirmProfileDeletionAsync;
        _viewModel.ConfirmCurveFileResetAsync = ConfirmCurveFileResetAsync;
        _viewModel.ShowIdentifyOverlayAsync = ShowIdentifyOverlayAsync;
        _viewModel.CurveAutoSwitchRefreshRequested += OnCurveAutoSwitchRefreshRequested;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        DataContext = _viewModel;
        ConfigureAppearancePickers(appearanceMode, accentColor, language);
        if (this.FindControl<TextBlock>("VersionText") is { } versionText)
            versionText.Text = Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "1.0.0";
        Opened += RestoreWindowSettingsAsync;
        Opened += OnOpened;
        Closing += SaveWindowSettings;
        Closing += CloseToTray;
        Closed += OnClosed;
        PropertyChanged += (_, change) =>
        {
            if (change.Property == Window.WindowStateProperty && WindowState == WindowState.Minimized && TrayAvailable)
            {
                ShowInTaskbar = false;
                Hide();
            }
        };
    }

    // 诊断：在视图 IsChecked 的实际变化点记录一次，与 VM 侧的 curve.auto.switch.clicked /
    // curve.auto.switch.state 对齐，用于区分“用户点击”“切换显示器时的程序化复位”和“草稿回滚”。
    private void ConfigureCurveAutoSwitchDiagnostics()
    {
        if (this.FindControl<TKCode.Arc.Switch>("CurveAutoSwitch") is not { } curveAutoSwitch)
            return;

        curveAutoSwitch.PropertyChanged += (_, change) =>
        {
            if (change.Property.Name != "IsChecked")
                return;

            var viewModel = DataContext as ControlViewModel;
            DiagnosticLog.Write("INFO", "curve.auto.switch.ischecked",
                $"old={FormatIsChecked(change.OldValue)}; new={FormatIsChecked(change.NewValue)}; " +
                $"monitor={viewModel?.CurveMonitorId?.Value ?? "<none>"}; " +
                $"selectedMonitor={viewModel?.SelectedMonitor?.Id.Value ?? "<none>"}; " +
                $"curveAutoEnabled={viewModel?.CurveAuto.IsEnabled.ToString() ?? "<none>"}; " +
                $"canToggle={viewModel?.CanToggleCurveAuto.ToString() ?? "<none>"}; " +
                $"hasDraft={viewModel?.HasCurveDraft.ToString() ?? "<none>"}");
        };
    }

    private static string FormatIsChecked(object? value) =>
        value switch
        {
            null => "<null>",
            bool enabled => enabled ? "True" : "False",
            _ => value.ToString() ?? "<null>"
        };

    private void OnCurveAutoSwitchRefreshRequested(object? sender, EventArgs e)
    {
        // Let the CanToggleCurveAuto binding apply first, then set the control target directly.
        // The TwoWay binding writes the same value back to the VM, which is a no-op in SetField.
        Dispatcher.UIThread.Post(() =>
        {
            if (_viewModel is null || this.FindControl<TKCode.Arc.Switch>("CurveAutoSwitch") is not { } curveAutoSwitch)
                return;

            curveAutoSwitch.IsChecked = _viewModel.CurveAuto.IsEnabled;
        }, DispatcherPriority.Loaded);
    }

    private void ConfigureAppearancePickers(AppearanceMode appearanceMode, AccentColor accentColor, UiLanguage language)
    {
        if (this.FindControl<TKCode.Arc.Combobox>("AppearancePicker") is { } appearancePicker)
        {
            // 两个选择器都只创建一次选项集合：AccentColorOption 内含 IBrush，重复创建会导致
            // SelectedItem 不在 ItemsSource 中（引用不相等），选中项无法高亮。
            var appearanceOptions = CreateAppearanceOptions();
            appearancePicker.ItemsSource = appearanceOptions;
            appearancePicker.TextSelector = static item => (item as AppearanceOption)?.Label;
            appearancePicker.SelectedItem = appearanceOptions.First(option => option.Mode == appearanceMode);
            appearancePicker.SelectionChanged += (_, _) =>
            {
                if (appearancePicker.SelectedItem is AppearanceOption option)
                    App.SetAppearanceMode(option.Mode);
            };
        }

        if (this.FindControl<TKCode.Arc.Combobox>("AccentPicker") is { } accentPicker)
        {
            var accentOptions = CreateAccentOptions();
            accentPicker.ItemsSource = accentOptions;
            accentPicker.TextSelector = static item => (item as AccentColorOption)?.Label;
            accentPicker.SelectedItem = accentOptions.First(option => option.Color == accentColor);
            accentPicker.SelectionChanged += (_, _) =>
            {
                if (accentPicker.SelectedItem is AccentColorOption option)
                    App.SetAccentColor(option.Color);
            };
        }

        if (this.FindControl<TKCode.Arc.Combobox>("LanguagePicker") is { } languagePicker)
        {
            languagePicker.ItemsSource = LanguageOptions;
            languagePicker.TextSelector = static item => (item as LanguageOption)?.Label;
            languagePicker.SelectedItem = LanguageOptions.FirstOrDefault(option => option.Language == language) ?? LanguageOptions[0];
            languagePicker.SelectionChanged += (_, _) =>
            {
                if (languagePicker.SelectedItem is LanguageOption option) App.SetLanguage(option.Language);
            };
        }
    }

    public void UpdateLocalizedOptions(UiLanguage language)
    {
        _viewModel?.NotifyLocalizationChanged();
        if (_viewModel is not null)
        {
            foreach (var control in _viewModel.ContinuousControls.Concat(_viewModel.DiscreteControls))
            {
                control.NotifyLocalizationChanged();
                foreach (var option in control.Options) option.NotifyLocalizationChanged();
            }

            // The curve page binds channel, chart and automatic-curve view models as list item data
            // contexts, so the root notification above never reaches them.
            foreach (var curve in _viewModel.Curves)
            {
                curve.NotifyLocalizationChanged();
                curve.Chart.NotifyLocalizationChanged();
            }

            _viewModel.CurveAuto.NotifyLocalizationChanged();
        }
        if (this.FindControl<TKCode.Arc.Combobox>("InputSourcePicker") is { SelectedItem: VcpValueOption selectedInput } inputPicker)
        {
            inputPicker.SelectedItem = null;
            inputPicker.SelectedItem = selectedInput;
        }
        static void ReplaceItems<T>(TKCode.Arc.Combobox picker, T[] items, Func<T, string> label, T selected)
        {
            picker.ItemsSource = items;
            picker.TextSelector = item => item is T value ? label(value) : null;
            picker.SelectedItem = selected;
        }
        if (this.FindControl<TKCode.Arc.Combobox>("AppearancePicker") is { SelectedItem: AppearanceOption selectedAppearance } appearancePicker)
        {
            var items = CreateAppearanceOptions();
            ReplaceItems(appearancePicker, items, option => option.Label, items.First(option => option.Mode == selectedAppearance.Mode));
        }
        if (this.FindControl<TKCode.Arc.Combobox>("AccentPicker") is { SelectedItem: AccentColorOption selectedAccent } accentPicker)
        {
            var items = CreateAccentOptions();
            ReplaceItems(accentPicker, items, option => option.Label, items.First(option => option.Color == selectedAccent.Color));
        }
        if (this.FindControl<TKCode.Arc.Combobox>("LanguagePicker") is { } languagePicker)
        {
            var items = LanguageOptions;
            languagePicker.ItemsSource = items;
            languagePicker.TextSelector = static item => (item as LanguageOption)?.Label;
            languagePicker.SelectedItem = items.FirstOrDefault(option => option.Language == language) ?? items[0];
        }
    }

    private void ConfigureArcPickerTextSelectors()
    {
        if (this.FindControl<TKCode.Arc.Combobox>("MonitorPicker") is { } monitorPicker)
            AttachMonitorPickerLabel(monitorPicker);
        else
            // A missing name silently disables both the selected text and the dropdown label;
            // record it once so the next log proves whether the picker was found.
            LogPickerState(
                "binding|missing",
                "monitor.picker.binding",
                "picker=MonitorPicker; found=False; textSelector=False; itemTemplate=False");
        if (this.FindControl<TKCode.Arc.Combobox>("InputSourcePicker") is { } inputPicker)
            inputPicker.TextSelector = static item => (item as VcpValueOption)?.LocalizedLabel;
        if (this.FindControl<TKCode.Arc.Combobox>("ResolutionPicker") is { } resolutionPicker)
            resolutionPicker.TextSelector = static item => item is DisplayMode mode ? $"{mode.Width} × {mode.Height}" : null;
        if (this.FindControl<TKCode.Arc.Combobox>("RefreshRatePicker") is { } refreshPicker)
            refreshPicker.TextSelector = static item => item is DisplayMode mode ? $"{mode.RefreshRateHz:0.##} Hz" : null;
        if (this.FindControl<TKCode.Arc.Combobox>("ProfilePicker") is { } profilePicker)
            profilePicker.TextSelector = static item => (item as MonitorProfile)?.Name;
        if (this.FindControl<TKCode.Arc.Combobox>("AutomationRulePicker") is { } rulePicker)
            rulePicker.TextSelector = static item => item is ApplicationProfileRule rule
                ? $"{Path.GetFileNameWithoutExtension(rule.ExecutablePath)} → {rule.ProfileName}"
                : null;
        if (this.FindControl<TKCode.Arc.Combobox>("FallbackProfilePicker") is { } fallbackPicker)
            fallbackPicker.TextSelector = static item => (item as MonitorProfile)?.Name;
        if (this.FindControl<TKCode.Arc.Combobox>("ColorProfilePicker") is { } colorProfilePicker)
            colorProfilePicker.TextSelector = static item => (item as DisplayColorProfile)?.Name;

        if (this.FindControl<TKCode.Arc.Slider>("RedRgbSlider") is { } redSlider)
            redSlider.ValueFormatter = static value => $"{value:0}%";
        if (this.FindControl<TKCode.Arc.Slider>("GreenRgbSlider") is { } greenSlider)
            greenSlider.ValueFormatter = static value => $"{value:0}%";
        if (this.FindControl<TKCode.Arc.Slider>("BlueRgbSlider") is { } blueSlider)
            blueSlider.ValueFormatter = static value => $"{value:0}%";
    }

    /// <summary>
    /// The label carries the transient identify number ("N · model"), so it is produced by the view
    /// model instead of a compiled binding; the selected text and the dropdown rows share it, which
    /// keeps the two identical. Re-applied when the numbering changes.
    /// </summary>
    private void AttachMonitorPickerLabel(TKCode.Arc.Combobox monitorPicker)
    {
        monitorPicker.TextSelector = item => DescribeMonitor(item as MonitorDescriptor, "selected-text");
        monitorPicker.ItemTemplate = new FuncDataTemplate<MonitorDescriptor>(
            (monitor, _) => new TextBlock { Text = DescribeMonitor(monitor, "dropdown-item") });

        // One line per distinct binding state (items/selection/model). This is written from the
        // attach path, not from a render callback, so it cannot spam per frame.
        var selected = monitorPicker.SelectedItem as MonitorDescriptor;
        var selectedModel = selected is null ? "<none>" : MonitorModelName.Resolve(selected.Model) ?? "<none>";
        var state = $"found=True; textSelector={monitorPicker.TextSelector is not null}; itemTemplate={monitorPicker.ItemTemplate is not null}; items={monitorPicker.ItemCount}; selected={(selected is null ? "<none>" : "present")}; selectedModel={selectedModel}";
        LogPickerState($"binding|{state}", "monitor.picker.binding", $"picker=MonitorPicker; {state}");
    }

    private string DescribeMonitor(MonitorDescriptor? monitor, string source)
    {
        if (monitor is null) return string.Empty;

        var label = _viewModel?.GetMonitorLabel(monitor)
            ?? (MonitorModelName.Resolve(monitor.Model) ?? monitor.Name);
        var model = MonitorModelName.Resolve(monitor.Model);
        var state = $"source={source}; display={monitor.ConnectionDescription ?? "<unknown>"}; model={model ?? "<none>"}; label={label}";
        LogPickerState(
            $"rendered|{source}|{monitor.ConnectionDescription}|{label}",
            "monitor.picker.rendered",
            state);
        return label;
    }

    /// <summary>
    /// Writes one diagnostic line per distinct key. The picker callbacks run for every item and on
    /// every selection change, so this is the guard against per-render log spam; the bounded set
    /// also keeps a long session from growing the dedupe table without limit.
    /// </summary>
    private void LogPickerState(string key, string eventName, string details)
    {
        if (_loggedPickerStates.Contains(key)) return;
        if (_loggedPickerStates.Count >= MaxLoggedPickerStates) _loggedPickerStates.Clear();
        _loggedPickerStates.Add(key);
        DiagnosticLog.Write("INFO", eventName, details);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs change)
    {
        if (change.PropertyName != nameof(ControlViewModel.Numbering)) return;
        if (this.FindControl<TKCode.Arc.Combobox>("MonitorPicker") is { } monitorPicker)
            AttachMonitorPickerLabel(monitorPicker);
    }

    /// <summary>
    /// Shows the identify numbers on every display. The overlay is owned by this window and is
    /// closed with it, so a shutdown never leaves a borderless window on screen.
    /// </summary>
    private Task ShowIdentifyOverlayAsync(IReadOnlyList<NumberedMonitor> numbering)
    {
        _identifyOverlay.Show(numbering);
        return Task.CompletedTask;
    }

    private async Task<string?> PickDisplayColorProfileFileAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = LocalizationService.Translate("选择显示器 ICC/ICM 配置文件"),
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType(LocalizationService.Translate("ICC/ICM 配置文件")) { Patterns = ["*.icc", "*.icm"] }
            ]
        });
        var selectedFile = files.FirstOrDefault();
        if (selectedFile is null) return null;
        var localPath = selectedFile.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(localPath))
            throw new InvalidOperationException("The selected ICC/ICM file is not available as a local Windows file.");
        return localPath;
    }

    private async Task<string?> PromptRgbProfileFileNameAsync(string defaultFileName)
    {
        var message = new TextBlock
        {
            Text = LocalizationService.Translate("为当前 RGB 调整设置 profile 文件名。应用后会安装并设为当前显示器的默认 ICC profile。"),
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            Margin = new Avalonia.Thickness(20, 18, 20, 8)
        };
        var fileNameBox = new TKCode.Arc.Input
        {
            Label = LocalizationService.Translate("Profile 文件名"),
            Text = defaultFileName,
            Margin = new Avalonia.Thickness(20, 0, 20, 8)
        };
        var cancelButton = new ArcButton { Content = LocalizationService.Translate("取消"), MinWidth = 88, Variant = TKCode.Arc.ButtonVariant.Secondary, Size = TKCode.Arc.ControlSize.Small };
        var saveButton = new ArcButton { Content = LocalizationService.Translate("确认并应用"), MinWidth = 110, Variant = TKCode.Arc.ButtonVariant.Primary, Size = TKCode.Arc.ControlSize.Small };
        var buttons = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            Spacing = 10,
            Margin = new Avalonia.Thickness(20, 8, 20, 16),
            Children = { cancelButton, saveButton }
        };
        var dialog = new Window
        {
            Title = LocalizationService.Translate("保存 RGB profile"),
            Width = 520,
            Height = 230,
            MinWidth = 520,
            MinHeight = 230,
            MaxWidth = 520,
            MaxHeight = 230,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
            Content = new StackPanel { Spacing = 8, Children = { message, fileNameBox, buttons } }
        };
        cancelButton.Click += (_, _) => dialog.Close(false);
        saveButton.Click += (_, _) => dialog.Close(true);
        dialog.Opened += (_, _) => { fileNameBox.Focus(); fileNameBox.SelectAll(); };
        var accepted = await dialog.ShowDialog<bool>(this);
        return accepted ? fileNameBox.Text?.Trim() : null;
    }

    private async Task<bool> ConfirmGeneratedRgbProfileDeletionAsync(string profileName)
    {
        var message = new TextBlock
        {
            Text = LocalizationService.LocalizeFormat("确定删除 RGB profile“{0}”吗？", profileName),
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            Margin = new Avalonia.Thickness(20, 18, 20, 12)
        };
        var cancelButton = new ArcButton { Content = LocalizationService.Translate("取消"), MinWidth = 88, Variant = TKCode.Arc.ButtonVariant.Secondary, Size = TKCode.Arc.ControlSize.Small };
        var deleteButton = new ArcButton { Content = LocalizationService.Translate("删除 profile"), MinWidth = 110, Variant = TKCode.Arc.ButtonVariant.Danger, Size = TKCode.Arc.ControlSize.Small };
        var buttons = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            Spacing = 10,
            Margin = new Avalonia.Thickness(20, 8, 20, 16),
            Children = { cancelButton, deleteButton }
        };
        var dialog = new Window
        {
            Title = LocalizationService.Translate("确认删除"),
            Width = 520,
            Height = 220,
            MinWidth = 520,
            MinHeight = 220,
            MaxWidth = 520,
            MaxHeight = 220,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
            Content = new StackPanel { Spacing = 8, Children = { message, buttons } }
        };
        cancelButton.Click += (_, _) => dialog.Close(false);
        deleteButton.Click += (_, _) => dialog.Close(true);
        return await dialog.ShowDialog<bool>(this);
    }

    /// <summary>
    /// Modal confirmation shown before a monitor preset and its app rules are removed.
    /// Closing the dialog with Esc or the title-bar close button returns false, so the
    /// caller leaves the profile, rules, default preset, and selection unchanged.
    /// </summary>
    private async Task<bool> ConfirmProfileDeletionAsync(string profileName)
    {
        var message = new TextBlock
        {
            Text = LocalizationService.LocalizeFormat(
                "确认删除预设“{0}”及其关联的应用规则吗？\n关联的应用规则会一并删除；若它是默认预设，默认预设将被清除。",
                profileName),
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            Margin = new Avalonia.Thickness(20, 18, 20, 12)
        };
        var cancelButton = new ArcButton { Content = LocalizationService.Translate("取消"), MinWidth = 88, Variant = TKCode.Arc.ButtonVariant.Secondary, Size = TKCode.Arc.ControlSize.Small };
        var deleteButton = new ArcButton { Content = LocalizationService.Translate("删除"), MinWidth = 110, Variant = TKCode.Arc.ButtonVariant.Danger, Size = TKCode.Arc.ControlSize.Small };
        var buttons = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            Spacing = 10,
            Margin = new Avalonia.Thickness(20, 8, 20, 16),
            Children = { cancelButton, deleteButton }
        };
        var dialog = new Window
        {
            Title = LocalizationService.Translate("确认删除"),
            Width = 520,
            Height = 210,
            MinWidth = 520,
            MinHeight = 210,
            MaxWidth = 520,
            MaxHeight = 210,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
            Content = new StackPanel { Spacing = 8, Children = { message, buttons } }
        };
        cancelButton.Click += (_, _) => dialog.Close(false);
        deleteButton.Click += (_, _) => dialog.Close(true);
        // Avalonia does not close a window on Esc by itself; treat it as an explicit cancel
        // so the caller leaves the profile and its rules untouched.
        dialog.KeyDown += (_, keyEvent) =>
        {
            if (keyEvent.Key != Key.Escape) return;
            keyEvent.Handled = true;
            dialog.Close(false);
        };
        dialog.Opened += (_, _) => cancelButton.Focus();
        return await dialog.ShowDialog<bool>(this);
    }

    /// <summary>
    /// Modal confirmation shown before the curve file of the selected monitor is rebuilt.
    /// Cancelling leaves the unusable document exactly where it is: it is the last copy of the
    /// anchors the user configured, so nothing may overwrite it until the user asks for it.
    /// </summary>
    private async Task<bool> ConfirmCurveFileResetAsync()
    {
        var message = new TextBlock
        {
            Text = LocalizationService.Translate("当前显示器的曲线文件已损坏，普通保存不会覆盖它。\n重置会先把现有文件另存为 corrupt 副本，再用界面上当前的曲线重建文件；若副本写不成，重置不会执行。"),
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            Margin = new Avalonia.Thickness(20, 18, 20, 12)
        };
        var cancelButton = new ArcButton { Content = LocalizationService.Translate("取消"), MinWidth = 88, Variant = TKCode.Arc.ButtonVariant.Secondary, Size = TKCode.Arc.ControlSize.Small };
        var resetButton = new ArcButton { Content = LocalizationService.Translate("重置"), MinWidth = 110, Variant = TKCode.Arc.ButtonVariant.Danger, Size = TKCode.Arc.ControlSize.Small };
        var buttons = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            Spacing = 10,
            Margin = new Avalonia.Thickness(20, 8, 20, 16),
            Children = { cancelButton, resetButton }
        };
        var dialog = new Window
        {
            Title = LocalizationService.Translate("重置曲线文件"),
            Width = 520,
            Height = 210,
            MinWidth = 520,
            MinHeight = 210,
            MaxWidth = 520,
            MaxHeight = 210,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
            Content = new StackPanel { Spacing = 8, Children = { message, buttons } }
        };
        cancelButton.Click += (_, _) => dialog.Close(false);
        resetButton.Click += (_, _) => dialog.Close(true);
        // Esc 与标题栏关闭都视为取消：两者都不会改动那份读不懂的文件。
        dialog.KeyDown += (_, keyEvent) =>
        {
            if (keyEvent.Key != Key.Escape) return;
            keyEvent.Handled = true;
            dialog.Close(false);
        };
        dialog.Opened += (_, _) => cancelButton.Focus();
        return await dialog.ShowDialog<bool>(this);
    }

    private void CloseToTray(object? sender, WindowClosingEventArgs eventArgs)
    {
        if (AllowClose || !TrayAvailable) return;
        eventArgs.Cancel = true;
        ShowInTaskbar = false;
        Hide();
    }

    private async void RestoreWindowSettingsAsync(object? sender, EventArgs eventArgs)
    {
        try
        {
            var settings = await _windowSettingsStore.LoadAsync();
            if (settings is null) return;
            Width = Math.Clamp(settings.Width, MinWidth, 4096);
            Height = Math.Clamp(settings.Height, MinHeight, 2160);
            Position = new Avalonia.PixelPoint((int)settings.X, (int)settings.Y);
            if (_viewModel is not null) _viewModel.IsProfilesTab = settings.IsProfilesTab;
        }
        catch { }
    }

    private void SaveWindowSettings(object? sender, WindowClosingEventArgs eventArgs)
    {
        try { _windowSettingsStore.Save(this, _viewModel?.IsProfilesTab ?? false); }
        catch { }
    }

    private async void OnOpened(object? sender, EventArgs eventArgs)
    {
        if (_viewModel is not null)
        {
            await _viewModel.InitializeAsync();
        }

        ProbeHoverHelpTooltip();
    }

    /// <summary>
    /// Diagnostic-only probe (opt-in via the FREESOD_HOVERHELP_PROBE=1 environment variable): opens the
    /// first hover-help tooltip programmatically and writes its configured style to a plain file next
    /// to the executable. It never runs in a normal session.
    /// </summary>
    private void ProbeHoverHelpTooltip()
    {
        if (Environment.GetEnvironmentVariable("FREESOD_HOVERHELP_PROBE") != "1") return;

        var reportPath = Path.Combine(AppContext.BaseDirectory, "hoverhelp-probe.txt");
        try { File.WriteAllText(reportPath, "probe-started"); }
        catch (Exception exception)
        {
            DiagnosticLog.Write("WARN", "hoverhelp.probe.report.failed", exception.Message);
        }

        Dispatcher.UIThread.Post(async () =>
        {
            await Task.Delay(500).ConfigureAwait(false);
            var help = this.FindDescendantOfType<HoverHelp>();
            if (help is null)
            {
                try { File.WriteAllText(reportPath, "no-hoverhelp-in-window"); } catch { }
                return;
            }

            ToolTip.SetIsOpen(help, true);
            await Task.Delay(700).ConfigureAwait(false);
            ToolTip.SetIsOpen(help, false);
            DiagnosticLog.Write("INFO", "hoverhelp.probe.done", "tooltip-opened-and-closed");

            try
            {
                File.WriteAllText(reportPath, HoverHelp.LastTooltipReport ?? "<no-tooltip-report>");
            }
            catch (Exception exception)
            {
                DiagnosticLog.Write("WARN", "hoverhelp.probe.report.failed", exception.Message);
            }
        });
    }

    private void OnClosed(object? sender, EventArgs eventArgs)
    {
        _identifyOverlay.Close();
        if (_viewModel is not null)
        {
            _viewModel.CurveAutoSwitchRefreshRequested -= OnCurveAutoSwitchRefreshRequested;
            _viewModel.ShowIdentifyOverlayAsync = null;
            _viewModel.ConfirmInputSourceAsync = null;
            _viewModel.ConfirmDisplayModeTrialAsync = null;
            _viewModel.AddAutomationRuleDialogAsync = null;
            _viewModel.PickDisplayColorProfileFileAsync = null;
            _viewModel.PromptRgbProfileFileNameAsync = null;
            _viewModel.ConfirmGeneratedRgbProfileDeletionAsync = null;
            _viewModel.ResolveUnsavedProfileEditsAsync = null;
            _viewModel.ConfirmDiscardProfileEditsAsync = null;
            _viewModel.ConfirmProfileDeletionAsync = null;
            _viewModel.ConfirmCurveFileResetAsync = null;
            _viewModel.Dispose();
        }
    }

    private async Task<string?> PromptUnsavedProfileEditsAsync()
    {
        var message = new TextBlock
        {
            Text = LocalizationService.Translate("有未保存的预设修改。要保存、放弃还是继续编辑？"),
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            Margin = new Avalonia.Thickness(20, 18, 20, 12)
        };
        var stayButton = new ArcButton { Content = LocalizationService.Translate("继续编辑"), MinWidth = 100, Variant = TKCode.Arc.ButtonVariant.Secondary, Size = TKCode.Arc.ControlSize.Small };
        var discardButton = new ArcButton { Content = LocalizationService.Translate("放弃修改"), MinWidth = 100, Variant = TKCode.Arc.ButtonVariant.Secondary, Size = TKCode.Arc.ControlSize.Small };
        var saveButton = new ArcButton { Content = LocalizationService.Translate("保存修改"), MinWidth = 100, Variant = TKCode.Arc.ButtonVariant.Primary, Size = TKCode.Arc.ControlSize.Small };
        var buttons = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            Spacing = 10,
            Margin = new Avalonia.Thickness(20, 8, 20, 16),
            Children = { stayButton, discardButton, saveButton }
        };
        var dialog = new Window
        {
            Title = LocalizationService.Translate("未保存的预设修改"),
            Width = 520,
            Height = 190,
            MinWidth = 520,
            MinHeight = 190,
            MaxWidth = 520,
            MaxHeight = 190,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
            Content = new StackPanel { Spacing = 8, Children = { message, buttons } }
        };
        stayButton.Click += (_, _) => dialog.Close("stay");
        discardButton.Click += (_, _) => dialog.Close("discard");
        saveButton.Click += (_, _) => dialog.Close("save");
        return await dialog.ShowDialog<string?>(this);
    }

    private async Task<bool> ConfirmDiscardProfileEditsAsync()
    {
        var message = new TextBlock
        {
            Text = LocalizationService.Translate("放弃对预设所做的未保存修改吗？"),
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            Margin = new Avalonia.Thickness(20, 18, 20, 12)
        };
        var cancelButton = new ArcButton { Content = LocalizationService.Translate("继续编辑"), MinWidth = 100, Variant = TKCode.Arc.ButtonVariant.Secondary, Size = TKCode.Arc.ControlSize.Small };
        var discardButton = new ArcButton { Content = LocalizationService.Translate("放弃修改"), MinWidth = 100, Variant = TKCode.Arc.ButtonVariant.Danger, Size = TKCode.Arc.ControlSize.Small };
        var buttons = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            Spacing = 10,
            Margin = new Avalonia.Thickness(20, 8, 20, 16),
            Children = { cancelButton, discardButton }
        };
        var dialog = new Window
        {
            Title = LocalizationService.Translate("放弃预设修改"),
            Width = 520,
            Height = 190,
            MinWidth = 520,
            MinHeight = 190,
            MaxWidth = 520,
            MaxHeight = 190,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
            Content = new StackPanel { Spacing = 8, Children = { message, buttons } }
        };
        cancelButton.Click += (_, _) => dialog.Close(false);
        discardButton.Click += (_, _) => dialog.Close(true);
        return await dialog.ShowDialog<bool>(this);
    }

    private async void OnControlTabClick(object? sender, Avalonia.Interactivity.RoutedEventArgs eventArgs)
    {
        if (_viewModel is not null && await _viewModel.PrepareForLeavingProfileEditorAsync()) _viewModel.IsControlTab = true;
    }

    private async void OnCurvesTabClick(object? sender, Avalonia.Interactivity.RoutedEventArgs eventArgs)
    {
        if (_viewModel is not null && await _viewModel.PrepareForLeavingProfileEditorAsync()) _viewModel.IsCurveTab = true;
    }

    private async void OnColorManagementTabClick(object? sender, Avalonia.Interactivity.RoutedEventArgs eventArgs)
    {
        if (_viewModel is not null && await _viewModel.PrepareForLeavingProfileEditorAsync()) _viewModel.IsColorManagementTab = true;
    }

    private async void OnProfilesTabClick(object? sender, Avalonia.Interactivity.RoutedEventArgs eventArgs)
    {
        if (_viewModel is not null && await _viewModel.PrepareForLeavingProfileEditorAsync()) _viewModel.IsProfilesTab = true;
    }

    private async void OnSettingsTabClick(object? sender, Avalonia.Interactivity.RoutedEventArgs eventArgs)
    {
        if (_viewModel is not null && await _viewModel.PrepareForLeavingProfileEditorAsync()) _viewModel.IsSettingsTab = true;
    }

    private async Task<(string? ExecutablePath, string? ProfileName)?> AddAutomationRuleDialogAsync(
        IReadOnlyList<MonitorProfile> profiles, string? defaultProfileName)
    {
        if (_viewModel?.InstalledApplicationCatalog is not { } catalog) return null;
        var apps = await catalog.GetApplicationsAsync();
        var profilePicker = new TKCode.Arc.Combobox
        {
            Label = LocalizationService.Translate("应用预设"),
            ItemsSource = profiles,
            SelectedItem = profiles.FirstOrDefault(profile => string.Equals(profile.Name, defaultProfileName, StringComparison.OrdinalIgnoreCase)) ?? profiles.FirstOrDefault(),
            TextSelector = static item => (item as MonitorProfile)?.Name,
            Margin = new Avalonia.Thickness(12, 4, 12, 8)
        };
        var title = new TextBlock
        {
            Text = LocalizationService.LocalizeFormat(
                "选择要应用预设“{0}”的已安装程序。",
                ((profilePicker.SelectedItem as MonitorProfile)?.Name ?? string.Empty)),
            Margin = new Avalonia.Thickness(12, 10, 12, 4)
        };
        profilePicker.ItemTemplate = new FuncDataTemplate<MonitorProfile>((profile, _) => new TextBlock { Text = profile?.Name ?? "" });
        var search = new TKCode.Arc.Input
        {
            Label = LocalizationService.Translate("搜索已安装程序"),
            Placeholder = LocalizationService.Translate("搜索已安装程序"),
            Margin = new Avalonia.Thickness(12, 4, 6, 8)
        };
        var previousApplicationButton = new ArcButton
        {
            Content = LocalizationService.Translate("使用上一个前台程序"),
            Variant = TKCode.Arc.ButtonVariant.Secondary,
            Size = TKCode.Arc.ControlSize.Medium,
            Background = Brushes.Black,
            Foreground = Brushes.White,
            VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Bottom,
            Classes = { "field-action" },
            Margin = new Avalonia.Thickness(6, 4, 12, 8)
        };
        var selectedApplicationText = new TextBlock
        {
            Text = LocalizationService.Translate("未选择程序"),
            Margin = new Avalonia.Thickness(12, 0, 12, 8),
            TextWrapping = TextWrapping.Wrap
        };
        TKCode.Arc.ArcTokens.Bind(selectedApplicationText, TextBlock.ForegroundProperty, ArcDesignTokenKind.TextSecondary);
        string? selectedExecutablePath = null;
        var applicationList = new ListBox
        {
            ItemsSource = apps,
            Margin = new Avalonia.Thickness(12, 0, 12, 8),
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch,
            ItemTemplate = new FuncDataTemplate<InstalledApplication>((app, _) =>
            {
                var executableName = new TextBlock
                {
                    Text = app is null ? "" : Path.GetFileName(app.ExecutablePath)
                };
                TKCode.Arc.ArcTokens.Bind(executableName, TextBlock.ForegroundProperty, ArcDesignTokenKind.TextSecondary);
                return new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 10,
                    Children =
                    {
                        new TextBlock { Text = app?.DisplayName ?? "", Width = 330, TextTrimming = TextTrimming.CharacterEllipsis },
                        executableName
                    }
                };
            })
        };
        var okButton = new ArcButton { Content = LocalizationService.Translate("添加规则"), MinWidth = 90, IsEnabled = false, Variant = TKCode.Arc.ButtonVariant.Primary, Size = TKCode.Arc.ControlSize.Small };
        var cancelButton = new ArcButton { Content = LocalizationService.Translate("取消"), MinWidth = 90, Variant = TKCode.Arc.ButtonVariant.Secondary, Size = TKCode.Arc.ControlSize.Small };
        var searchRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        searchRow.Children.Add(search);
        searchRow.Children.Add(previousApplicationButton);
        Grid.SetColumn(previousApplicationButton, 1);
        var buttonRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            Spacing = 8,
            Margin = new Avalonia.Thickness(12, 4, 12, 12),
            Children = { cancelButton, okButton }
        };
        var contentGrid = new Grid
        {
            RowDefinitions = new RowDefinitions
            {
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Auto),
                new RowDefinition(new GridLength(1, GridUnitType.Star)),
                new RowDefinition(GridLength.Auto)
            }
        };
        contentGrid.Children.Add(title);
        contentGrid.Children.Add(profilePicker);
        contentGrid.Children.Add(searchRow);
        contentGrid.Children.Add(selectedApplicationText);
        contentGrid.Children.Add(applicationList);
        contentGrid.Children.Add(buttonRow);
        Grid.SetRow(profilePicker, 1);
        Grid.SetRow(searchRow, 2);
        Grid.SetRow(selectedApplicationText, 3);
        Grid.SetRow(applicationList, 4);
        Grid.SetRow(buttonRow, 5);
        var dialog = new Window
        {
            Title = LocalizationService.Translate("添加应用规则"),
            Width = 820,
            Height = 620,
            MinWidth = 600,
            MinHeight = 480,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = true,
            Content = contentGrid
        };
        void UpdateAddButton() => okButton.IsEnabled = !string.IsNullOrWhiteSpace(selectedExecutablePath) && profilePicker.SelectedItem is MonitorProfile;
        applicationList.SelectionChanged += (_, _) =>
        {
            selectedExecutablePath = (applicationList.SelectedItem as InstalledApplication)?.ExecutablePath;
            selectedApplicationText.Text = selectedExecutablePath is null
                ? LocalizationService.Translate("未选择程序")
                : $"{Path.GetFileName(selectedExecutablePath)}\n{selectedExecutablePath}";
            UpdateAddButton();
        };
        profilePicker.SelectionChanged += (_, _) =>
        {
            UpdateAddButton();
            title.Text = LocalizationService.LocalizeFormat(
                "选择要应用预设“{0}”的已安装程序。",
                ((profilePicker.SelectedItem as MonitorProfile)?.Name ?? string.Empty));
        };
        search.TextChanged += (_, _) =>
        {
            var query = search.Text?.Trim() ?? "";
            applicationList.ItemsSource = string.IsNullOrEmpty(query)
                ? apps
                : apps.Where(app => app.DisplayName.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                    || app.ExecutablePath.Contains(query, StringComparison.CurrentCultureIgnoreCase)).ToArray();
            applicationList.SelectedItem = null;
            selectedExecutablePath = null;
            selectedApplicationText.Text = LocalizationService.Translate("未选择程序");
            UpdateAddButton();
        };
        previousApplicationButton.Click += async (_, _) =>
        {
            var previousPath = await _viewModel!.GetPreviousForegroundExecutablePathAsync();
            if (string.IsNullOrWhiteSpace(previousPath))
            {
                selectedExecutablePath = null;
                selectedApplicationText.Text = LocalizationService.Translate("还没有记录到上一个前台程序。先切换到目标程序，再返回此窗口添加规则。");
                UpdateAddButton();
                return;
            }
            selectedExecutablePath = previousPath;
            applicationList.SelectedItem = apps.FirstOrDefault(app => string.Equals(app.ExecutablePath, previousPath, StringComparison.OrdinalIgnoreCase));
                selectedApplicationText.Text = $"{Path.GetFileName(previousPath)}\n{previousPath}";
            UpdateAddButton();
        };
        cancelButton.Click += (_, _) => dialog.Close(false);
        okButton.Click += (_, _) => dialog.Close(true);
        if (apps.Count == 0)
        {
            title.Text = LocalizationService.Translate("没有找到可执行文件路径有效的已安装程序。也可以使用“上一个前台程序”。");
            applicationList.IsEnabled = false;
        }
        var accepted = await dialog.ShowDialog<bool>(this);
        return accepted && !string.IsNullOrWhiteSpace(selectedExecutablePath) && profilePicker.SelectedItem is MonitorProfile selectedProfile
            ? (selectedExecutablePath, selectedProfile.Name)
            : null;
    }

    private async Task<bool> ConfirmInputSourceAsync(VcpControlViewModel control)
    {
        var option = control.SelectedOption;
        if (option is null)
        {
            return false;
        }

        var dialog = new Window
        {
            Title = LocalizationService.Translate("切换输入源？"),
            Width = 430,
            Height = 190,
            MinWidth = 430,
            MinHeight = 190,
            MaxWidth = 430,
            MaxHeight = 190,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false
        };

        var message = new TextBlock
        {
            Text = LocalizationService.LocalizeFormat(
                "将显示器输入切换为“{0}”。画面可能暂时中断。是否继续？",
                option.LocalizedLabel),
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            Margin = new Avalonia.Thickness(20, 18, 20, 12)
        };
        var cancelButton = new ArcButton { Content = LocalizationService.Translate("取消"), MinWidth = 88, Variant = TKCode.Arc.ButtonVariant.Secondary, Size = TKCode.Arc.ControlSize.Small };
        var confirmButton = new ArcButton { Content = LocalizationService.Translate("切换输入源"), MinWidth = 108, Variant = TKCode.Arc.ButtonVariant.Primary, Size = TKCode.Arc.ControlSize.Small };
        var buttons = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            Spacing = 10,
            Margin = new Avalonia.Thickness(20, 8, 20, 16),
            Children = { cancelButton, confirmButton }
        };
        var content = new StackPanel
        {
            Spacing = 8,
            Children = { message, buttons }
        };
        dialog.Content = content;
        cancelButton.Click += (_, _) => dialog.Close(false);
        confirmButton.Click += (_, _) => dialog.Close(true);

        return await dialog.ShowDialog<bool>(this);
    }

    private async Task<bool> ConfirmDisplayModeTrialAsync(RefreshRateTrialState trial)
    {
        var countdown = new TextBlock
        {
            FontSize = 16,
            FontWeight = Avalonia.Media.FontWeight.SemiBold,
            Margin = new Avalonia.Thickness(20, 20, 20, 4)
        };
        var detail = new TextBlock
        {
            Text = LocalizationService.LocalizeFormat(
                "显示模式已临时切换到 {0}、{1}。\n如果画面显示正常，请在倒计时结束前保留；否则选择恢复或等待自动恢复。",
                ControlViewModel.DescribeResolution(trial.Trial.RequestedMode),
                ControlViewModel.DescribeRefreshRate(trial.Trial.RequestedMode)),
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            Margin = new Avalonia.Thickness(20, 4, 20, 8)
        };
        var revertButton = new ArcButton { Content = LocalizationService.Translate("立即恢复"), MinWidth = 96, Variant = TKCode.Arc.ButtonVariant.Secondary, Size = TKCode.Arc.ControlSize.Small };
        var keepButton = new ArcButton { Content = LocalizationService.Translate("保留此设置"), MinWidth = 110, Variant = TKCode.Arc.ButtonVariant.Primary, Size = TKCode.Arc.ControlSize.Small };
        var buttons = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            Spacing = 10,
            Margin = new Avalonia.Thickness(20, 8, 20, 18),
            Children = { revertButton, keepButton }
        };
        var dialog = new Window
        {
            Title = LocalizationService.Translate("确认显示设置"),
            Width = 500,
            Height = 230,
            MinWidth = 500,
            MinHeight = 230,
            MaxWidth = 500,
            MaxHeight = 230,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
            Content = new StackPanel
            {
                Spacing = 6,
                Children = { countdown, detail, buttons }
            }
        };
        revertButton.Click += (_, _) => dialog.Close(false);
        keepButton.Click += (_, _) => dialog.Close(true);

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        timer.Tick += (_, _) =>
        {
            var remaining = trial.Deadline - DateTimeOffset.UtcNow;
            if (remaining > TimeSpan.Zero)
            {
                countdown.Text = LocalizationService.LocalizeFormat("剩余 {0} 秒", Math.Ceiling(remaining.TotalSeconds));
                return;
            }

            countdown.Text = LocalizationService.Translate("时间已到，正在恢复原显示设置…");
            keepButton.IsEnabled = false;
            revertButton.IsEnabled = false;
            var state = _viewModel?.GetRefreshRateTrialState(trial.Trial.TrialId);
            if (state?.Status == RefreshRateTrialStatus.RestoreFailed)
            {
                countdown.Text = LocalizationService.LocalizeFormat(
                "自动恢复失败：{0}。请返回主界面重试恢复。",
                state.LastError ?? LocalizationService.Translate("未知错误"));
                timer.Stop();
                dialog.Close(false);
            }
            else if (state?.Status == RefreshRateTrialStatus.Restored)
            {
                timer.Stop();
                dialog.Close(false);
            }
        };
        dialog.Opened += (_, _) =>
        {
            countdown.Text = LocalizationService.LocalizeFormat(
                "剩余 {0} 秒",
                Math.Ceiling((trial.Deadline - DateTimeOffset.UtcNow).TotalSeconds));
            timer.Start();
        };
        dialog.Closed += (_, _) => timer.Stop();
        return await dialog.ShowDialog<bool>(this);
    }
}
