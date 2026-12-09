using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using MonitorControl.App.Diagnostics;
using MonitorControl.App.Localization;
using MonitorControl.App.Services;
using MonitorControl.App.ViewModels;
using MonitorControl.Core.Abstractions;
using MonitorControl.Core.Models;
using MonitorControl.Core.Services;
using MonitorControl.Core.Settings;
using MonitorControl.Platform.Windows;
using TKCode.Arc;

namespace MonitorControl.App;

public partial class App : Application
{
    private static App? _current;
    private RefreshRateTrialCoordinator? _refreshRateTrialCoordinator;
    private bool _allowShutdown;
    private int _shutdownResolutionRunning;
    private MainWindow? _mainWindow;
    private IClassicDesktopStyleApplicationLifetime? _desktop;
    private TrayIcon? _trayIcon;
    private NativeMenuItem? _trayOpenItem;
    private NativeMenuItem? _trayExitItem;
    private AppearanceSettingsStore _appearanceSettingsStore = null!;
    private AppearanceMode _appearanceMode;
    private AccentColor _accentColor;
    private UiLanguage _language;

    public override void Initialize()
    {
        _current = this;
        DiagnosticLog.Initialize();
        AvaloniaXamlLoader.Load(this);
        _appearanceSettingsStore = new AppearanceSettingsStore();
        var appearanceSettings = _appearanceSettingsStore.Load();
        _appearanceMode = appearanceSettings.Mode;
        _accentColor = appearanceSettings.Accent;
        _language = appearanceSettings.Language;
        LocalizationService.SetLanguage(_language);
#if DEBUG
        LogLocalizationCatalog();
#endif
    }

#if DEBUG
    /// <summary>
    /// DEBUG-only startup line recording which catalog was loaded. It deliberately makes no
    /// completeness claim: a key a pack does not list in <c>Texts</c> may still be translated by
    /// that pack's <c>Fragments</c> table, so "missing from Texts" is not a defect. A template with
    /// the wrong placeholders surfaces as a <see cref="FormatException"/> from
    /// <c>LocalizationService.LocalizeFormat</c>, with the key in the message.
    /// </summary>
    private static void LogLocalizationCatalog()
    {
        DiagnosticLog.Write(
            "INFO",
            "localization.catalog.ready",
            $"packs={LanguageCatalog.All.Count}; keys={LanguageCatalog.UnionKeys.Count}");
    }
#endif

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            _desktop = desktop;
            if (OperatingSystem.IsWindows())
            {
                var monitorBackend = new WindowsMonitorBackend();
                var retryingMonitorBackend = new WindowsRetryingMonitorBackend(monitorBackend);
                var displaySettingsBackend = new WindowsDisplaySettingsBackend();
                _refreshRateTrialCoordinator = new RefreshRateTrialCoordinator(displaySettingsBackend);
                desktop.ShutdownRequested += OnShutdownRequested;
                var autoDimStore = new AutoDimSettingsStore();
                var viewModel = new ControlViewModel(
                    retryingMonitorBackend,
                    displaySettingsBackend,
                    _refreshRateTrialCoordinator,
                    loginStartupService: new WindowsLoginStartupService(),
                    foregroundApplicationMonitor: new WindowsForegroundApplicationMonitor(),
                    installedApplicationCatalog: new WindowsInstalledApplicationCatalog(),
                    displayColorProfileService: new WindowsDisplayColorProfileService(),
                    // The DXVA2 backend already enumerates the GDI desktop rectangles, so it is
                    // also the layout source for the picker numbers and the identify overlay.
                    layoutProvider: monitorBackend,
                    autoDimSettingsStore: autoDimStore,
                    autoDimAvailability: AutoDimAvailability.Available);
                // Auto-dim runtime: one pointer monitor instance serves both the policy's pointer
                // reads and its (2 s cached, single-flight) layout reads, so the 250 ms poll never
                // re-enumerates the desktop. The gateway is the policy's only write path and maps
                // onto the arbitration coordinator's output override for (monitor, Vcp 0x10).
                var pointerMonitor = new WindowsPointerMonitor(monitorBackend);
                var gateway = new BrightnessOutputOverrideGateway(
                    (id, percent, ct) => viewModel.SetOutputOverrideAsync(
                        new SettingKey(id, SettingId.Vcp(0x10)), OutputOverride.BrightnessPercent(percent), ct),
                    (id, ct) => viewModel.ClearOutputOverrideAsync(new SettingKey(id, SettingId.Vcp(0x10)), ct),
                    (id, value, ct) => viewModel.SubmitManualSettingAsync(id, SettingId.Vcp(0x10), value, ct),
                    (id, ct) => viewModel.CaptureVcpValueAsync(id, 0x10, ct));
                viewModel.AttachAutoDimPolicy(new AutoDimPolicyService(gateway, pointerMonitor, pointerMonitor, autoDimStore));
                desktop.MainWindow = _mainWindow = new MainWindow(viewModel, _appearanceMode, _accentColor, _language);
            }
            else
            {
                var viewModel = new ControlViewModel(
                    new UnsupportedPlatformMonitorBackend(),
                    autoDimSettingsStore: new AutoDimSettingsStore(),
                    autoDimAvailability: AutoDimAvailability.UnavailablePlatform);
                _ = viewModel.LoadAutoDimAsync();
                desktop.MainWindow = _mainWindow = new MainWindow(viewModel, _appearanceMode, _accentColor, _language);
            }

            InitializeTrayIcon();
        }

        base.OnFrameworkInitializationCompleted();

        try
        {
            ApplyArcTheme(_appearanceMode, _accentColor);
        }
        catch (Exception exception)
        {
            DiagnosticLog.Write("ERROR", "appearance.theme.apply.failed", $"mode={_appearanceMode}; error={exception}");
            _appearanceMode = AppearanceMode.System;
        }
    }

    public static void SetAppearanceMode(AppearanceMode mode)
    {
        var app = _current;
        if (app is null) return;
        app.SetAppearance(mode, app._accentColor);
    }

    public static void SetAccentColor(AccentColor accentColor)
    {
        var app = _current;
        if (app is null) return;
        app.SetAppearance(app._appearanceMode, accentColor);
    }

    public static void SetLanguage(UiLanguage language)
    {
        var app = _current;
        if (app is null || app._language == language) return;
        app._language = language;
        LocalizationService.SetLanguage(language);
        app.SaveAppearanceSettings();
        app._mainWindow?.UpdateLocalizedOptions(language);
        app.UpdateTrayLanguage();
    }

    private void SetAppearance(AppearanceMode mode, AccentColor accentColor)
    {
        if (_appearanceMode == mode && _accentColor == accentColor) return;
        try
        {
            ApplyArcTheme(mode, accentColor);
        }
        catch (Exception exception)
        {
            DiagnosticLog.Write("ERROR", "appearance.theme.apply.failed", $"mode={mode}; accent={accentColor}; error={exception}");
            return;
        }

        _appearanceMode = mode;
        _accentColor = accentColor;
        SaveAppearanceSettings();
    }

    private void SaveAppearanceSettings()
    {
        try { _appearanceSettingsStore.Save(new AppearanceSettings(_appearanceMode, _accentColor, _language)); }
        catch (Exception exception)
        {
            DiagnosticLog.Write("WARN", "appearance.settings.save.failed", $"error={exception.Message}");
        }
    }

    private static void ApplyArcTheme(AppearanceMode mode, AccentColor accentColor) => ArcTheme.Apply(theme => theme
        .Appearance(mode switch
        {
            AppearanceMode.Light => ArcAppearance.Light,
            AppearanceMode.Dark => ArcAppearance.Dark,
            _ => ArcAppearance.System
        })
        .Accent(accentColor switch
        {
            AccentColor.SoftGreen => Color.FromRgb(105, 157, 130),
            AccentColor.SoftOrange => Color.FromRgb(204, 139, 94),
            AccentColor.Charcoal => Color.FromRgb(80, 88, 96),
            _ => Color.FromRgb(105, 151, 190)
        }));

    private void InitializeTrayIcon()
    {
        try
        {
            var menu = new NativeMenu();
            _trayOpenItem = new NativeMenuItem(LocalizationService.Translate("打开 freeOSD"));
            _trayOpenItem.Click += (_, _) => ShowMainWindow();
            _trayExitItem = new NativeMenuItem(LocalizationService.Translate("退出"));
            _trayExitItem.Click += (_, _) => ExitApplication();
            menu.Items.Add(_trayOpenItem);
            menu.Items.Add(new NativeMenuItemSeparator());
            menu.Items.Add(_trayExitItem);

            _trayIcon = new TrayIcon
            {
                Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://freeOSD/Assets/freeosd-logo.ico"))),
                ToolTipText = "freeOSD",
                Menu = menu
            };
            _trayIcon.Clicked += (_, _) => ShowMainWindow();
            TrayIcon.SetIcons(this, new TrayIcons { _trayIcon });
            if (_mainWindow is not null) _mainWindow.TrayAvailable = true;
        }
        catch (Exception exception)
        {
            _trayIcon?.Dispose();
            _trayIcon = null;
            DiagnosticLog.Write("WARN", "tray.initialize.failed", $"error={exception.Message}");
        }
    }

    private void UpdateTrayLanguage()
    {
        if (_trayOpenItem is not null) _trayOpenItem.Header = LocalizationService.Translate("打开 freeOSD");
        if (_trayExitItem is not null) _trayExitItem.Header = LocalizationService.Translate("退出");
    }

    private void ShowMainWindow()
    {
        if (_mainWindow is null) return;
        _mainWindow.ShowInTaskbar = true;
        _mainWindow.Show();
        _mainWindow.WindowState = WindowState.Normal;
        _mainWindow.Activate();
    }

    public static void ActivatePrimaryWindow()
    {
        if (_current?._mainWindow is not { } window) return;
        _current.ShowMainWindow();
        if (OperatingSystem.IsWindows() && window.TryGetPlatformHandle() is { } handle)
            WindowsTaskbarAttention.Flash(handle.Handle);
    }

    private void ExitApplication()
    {
        if (_mainWindow is not null) _mainWindow.AllowClose = true;
        _desktop?.Shutdown();
    }

    private async void OnShutdownRequested(object? sender, ShutdownRequestedEventArgs eventArgs)
    {
        if (_allowShutdown)
        {
            return;
        }

        var activeTrials = _refreshRateTrialCoordinator?.GetStates()
            .Where(state => state.Status is not RefreshRateTrialStatus.Confirmed and not RefreshRateTrialStatus.Restored);
        var hasActiveTrials = activeTrials?.Any() == true;
        var viewModel = _mainWindow?.DataContext as ControlViewModel;
        var hasPendingPreview = viewModel?.HasPendingRgbPreview == true;
        // A running dim loop always joins the shutdown path: it must be stopped before the
        // (seconds-long) trial/preview restores below, or a screen could newly dim during them
        // and be left dimmed after exit because _allowShutdown short-circuits the next request.
        var hasRunningAutoDim = viewModel?.HasRunningAutoDim == true;
        if (!hasActiveTrials && !hasPendingPreview && !hasRunningAutoDim)
        {
            return;
        }

        // Keep the window alive until any unconfirmed display mode has been restored.
        eventArgs.Cancel = true;
        if (Interlocked.Exchange(ref _shutdownResolutionRunning, 1) != 0)
        {
            return;
        }

        try
        {
            // Stop auto-dim first, unconditionally: this both restores any dimmed displays
            // (after process death there is no in-memory override left to undo) and guarantees
            // no new dim can land while the trial/preview restores below are running.
            if (viewModel is not null && !await viewModel.StopAutoDimBeforeExitAsync())
            {
                return;
            }

            if (hasPendingPreview && viewModel is not null && !await viewModel.RestoreRgbPreviewBeforeExitAsync())
            {
                return;
            }

            if (_refreshRateTrialCoordinator is not null)
            {
                foreach (var trial in activeTrials ?? [])
                {
                    await _refreshRateTrialCoordinator.CancelAsync(trial.Trial.TrialId);
                }
            }

            _allowShutdown = true;
            if (sender is IClassicDesktopStyleApplicationLifetime desktop)
            {
                desktop.Shutdown();
            }
        }
        catch
        {
            // A failed restore is kept visible by the ViewModel and may be retried.
            // A subsequent close request retries it instead of discarding the trial.
        }
        finally
        {
            Interlocked.Exchange(ref _shutdownResolutionRunning, 0);
        }
    }

    private sealed class UnsupportedPlatformMonitorBackend : IMonitorBackend
    {
        private static BackendOperationException Unsupported() => new(
            BackendErrorKind.Unsupported,
            LocalizationService.Translate("当前平台的 DDC/CI 后端尚未实现。Windows 版本目前提供显示器控制。"));

        public ValueTask<IReadOnlyList<MonitorDescriptor>> DiscoverMonitorsAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromException<IReadOnlyList<MonitorDescriptor>>(Unsupported());

        public ValueTask<MonitorCapabilities> GetCapabilitiesAsync(MonitorId monitorId, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<MonitorCapabilities>(Unsupported());

        public ValueTask<VcpValue> ReadVcpAsync(MonitorId monitorId, byte code, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<VcpValue>(Unsupported());

        public ValueTask WriteVcpAsync(MonitorId monitorId, byte code, uint value, CancellationToken cancellationToken = default) =>
            ValueTask.FromException(Unsupported());
    }
}
