using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia.Threading;
using MonitorControl.Core.Abstractions;
using MonitorControl.Core.Models;
using MonitorControl.Core.Services;
using MonitorControl.Core.Settings;
using MonitorControl.App.Diagnostics;
using MonitorControl.App.Services;

namespace MonitorControl.App.ViewModels;

public sealed partial class ControlViewModel : ObservableObject
{
    private static readonly byte[] ContinuousCodes = [0x10, 0x12, 0x16, 0x18, 0x1A];
    private static readonly byte[] DiscreteCodes = [0x14, 0x60];

    private readonly IMonitorBackend _backend;
    private readonly IPlatformDisplaySettingsBackend? _displaySettingsBackend;
    private readonly IMonitorLayoutProvider? _layoutProvider;
    private readonly RefreshRateTrialCoordinator? _refreshRateTrialCoordinator;
    private readonly ProfileStore _profileStore;
    private readonly ICurveSettingsStore _curveStore;
    private readonly ILoginStartupService? _loginStartupService;
    private readonly IDisplayColorProfileService? _displayColorProfileService;
    private readonly IForegroundApplicationMonitor? _foregroundApplicationMonitor;
    private readonly AutomationRuleStore _automationRuleStore;
    // 显示器发现与显示器 DDC/CI 分开加锁：发现只与发现互斥，不阻塞任何一次显示器操作。
    private readonly SemaphoreSlim _discoveryGate = new(1, 1);
    // 每台显示器一把锁：同一显示器的读写串行，不同显示器互不阻塞（后台预取因此不会拖慢前台切换）。
    private readonly ConcurrentDictionary<MonitorId, SemaphoreSlim> _monitorGates = new();
    private readonly SemaphoreSlim _automationApplyGate = new(1, 1);
    private readonly SemaphoreSlim _displayModeApplyGate = new(1, 1);
    // 设置来源仲裁的唯一协调器：手动 / 曲线 / 预设 / 前台应用自动化都在这里竞争。
    private readonly SettingCoordinator _settings;
    private MonitorDescriptor? _selectedMonitor;
    // The picker label callback runs for every item and on every render, so only the first
    // occurrence of a label state is logged; the cap keeps a long session from growing the
    // dedupe table without limit (a renumbering adds new keys).
    private readonly HashSet<string> _loggedPickerLabels = new(StringComparer.Ordinal);
    private const int MaxLoggedPickerLabels = 64;
    private bool _isLoading;
    private bool _isScanning;
    private bool _isRefreshing;
    private bool _hasScanError;
    private bool _settingSelectionInternally;
    private long _loadVersion;
    private string _statusText = "就绪。";
    private string _profileName = "";
    private string _profileStatus = "";
    private bool _isProfilesTab;
    private bool _isSettingsTab;
    private bool _isColorManagementTab;
    private DisplayColorProfile? _selectedDisplayColorProfile;
    private string _displayColorProfileStatus = "选择显示器以读取关联的 ICC 配置文件。";
    private string _displayColorProfileInspectionStatus = "选择配置文件后，可查看 ICC 文件头和校准标签摘要。";
    private string _displayColorPipelineStatus = "色彩管线能力尚未读取。";
    private int _redRgbGainPercent = 100;
    private int _greenRgbGainPercent = 100;
    private int _blueRgbGainPercent = 100;
    private int _appliedRedRgbGainPercent = 100;
    private int _appliedGreenRgbGainPercent = 100;
    private int _appliedBlueRgbGainPercent = 100;
    private bool _hasKnownAppliedRgbGains;
    private CancellationTokenSource? _rgbPreviewDebounce;
    private string? _rgbPreviewDisplayName;
    private bool _supportsVcgtAdjustment;
    private bool _calibrationLoaderEnabled;
    private string _rgbGainStatus = "当前活动 profile 的 RGB 校准状态尚未读取。";
    private bool _loginStartupEnabled;
    private string _loginStartupStatus = "";
    private MonitorProfile? _selectedProfile;
    private MonitorProfile? _draftProfile;
    private bool _isEditingProfile;
    private string _draftProfileName = "";
    private ProfileSettingItemViewModel? _selectedProfileSetting;
    private bool _isLoadingProfiles;
    private bool _isAutomationEnabled;
    private string _automationStatus = "";
    private ApplicationProfileRule? _selectedAutomationRule;
    private MonitorProfile? _defaultAutomationProfile;
    private IReadOnlyList<MonitorProfileDefault> _automationDefaults = [];
    private string? _legacyDefaultProfileName;
    private readonly IInstalledApplicationCatalog? _installedApplicationCatalog;
    private bool _isLoadingAutomationSettings;
    // While the profiles page state is rebuilt, bound controls push write-backs (null
    // selections from clearing collections) into the intent setters below; those must be
    // ignored so a rebuild can never delete stored defaults or selections as a side effect.
    private bool _suppressProfilesPageWriteBack;
    // Serializes profiles-page rebuilds with public intent setters: a setter arriving while
    // a background-thread rebuild is in flight waits for it to finish instead of having its
    // intent silently swallowed by the write-back suppression below. The rebuild itself is
    // synchronous and never awaits, so the wait is bounded and tiny. Same-thread re-entry
    // (binding write-back during the rebuild) is still handled by the flag.
    private readonly object _profilesPageRefreshGate = new();
    private readonly Task _profilesLoadTask;
    private readonly Task _automationLoadTask;
    private Task? _profilesAndAutomationLoadsForTests;
    /// <summary>Test seam: completion of the constructor's profile/rule loads (fire-and-forget in production).</summary>
    internal Task ProfilesAndAutomationLoadsForTests =>
        _profilesAndAutomationLoadsForTests ??= Task.WhenAll(_profilesLoadTask, _automationLoadTask);
    private readonly HashSet<string> _lastAutomationKeys = new(StringComparer.OrdinalIgnoreCase);
    private bool _isLoadingRefreshRates;
    private bool _canSetRefreshRate;
    private bool _canSetResolution;
    private bool _hdrSupported;
    private bool _hdrEnabled;
    private string _hdrStatus = "";
    private string? _refreshRateError;
    private string _refreshRateStatusText = "";
    private string? _resolutionError;
    private string _resolutionStatusText = "";
    private DisplayMode? _selectedRefreshRateMode;
    private DisplayMode? _selectedResolutionMode;
    private IReadOnlyList<DisplayMode> _availableDisplayModes = [];
    private string? _availableDisplayModesMonitorId;
    private string? _activeRefreshRateTrialId;
    private string? _restoreFailureTrialId;
    private CurveScheduler? _curveScheduler;

    /// <summary>Semaphore that serializes DDC/CI work for one monitor; never shared across monitors.</summary>
    private SemaphoreSlim MonitorGate(MonitorId id) =>
        _monitorGates.GetOrAdd(id, static _ => new SemaphoreSlim(1, 1));

    public ControlViewModel(
        IMonitorBackend backend,
        IPlatformDisplaySettingsBackend? displaySettingsBackend = null,
        RefreshRateTrialCoordinator? refreshRateTrialCoordinator = null,
        ProfileStore? profileStore = null,
        ICurveSettingsStore? curveStore = null,
        ILoginStartupService? loginStartupService = null,
        IForegroundApplicationMonitor? foregroundApplicationMonitor = null,
        AutomationRuleStore? automationRuleStore = null,
        IInstalledApplicationCatalog? installedApplicationCatalog = null,
        IDisplayColorProfileService? displayColorProfileService = null,
        IMonitorLayoutProvider? layoutProvider = null,
        IAutoDimSettingsStore? autoDimSettingsStore = null,
        AutoDimAvailability autoDimAvailability = AutoDimAvailability.RuntimeNotConnected,
        AppearanceSettings? appearanceSettings = null,
        IAppearanceSettingsStore? appearanceStore = null,
        IAppearanceSettingsApplier? appearanceApplier = null)
    {
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        _displaySettingsBackend = displaySettingsBackend;
        _layoutProvider = layoutProvider;
        _refreshRateTrialCoordinator = refreshRateTrialCoordinator;
        _profileStore = profileStore ?? new ProfileStore();
        _curveStore = curveStore ?? new CurveSettingsStore();
        _loginStartupService = loginStartupService;
        _displayColorProfileService = displayColorProfileService;
        _foregroundApplicationMonitor = foregroundApplicationMonitor;
        _installedApplicationCatalog = installedApplicationCatalog;
        _automationRuleStore = automationRuleStore ?? new AutomationRuleStore();
        _autoDimSettingsStore = autoDimSettingsStore;
        _autoDimAvailability = autoDimAvailability;
        _appearanceStore = appearanceStore;
        _appearanceApplier = appearanceApplier;
        _appearanceSettings = appearanceSettings
            ?? new AppearanceSettings(AppearanceMode.System, AccentColor.SoftBlue, UiLanguage.Chinese);
        _settingsLocalizationLanguage = _appearanceSettings.Language;
        _settings = CreateSettingCoordinator();
        BuildSettingsOptions();
        RefreshSettingsPageState();
        _loginStartupLoadTask = LoadLoginStartupAsync();
        // Auto-dim preferences are loaded by the policy itself when the composition root attaches
        // it (AttachAutoDimPolicy), or explicitly via LoadAutoDimAsync on policy-less platforms.
        // 订阅开关/配方事件：曲线页在还没有选中显示器时也可以操作开关，若等到第一次载入才订阅，
        // 这次用户操作就不会落盘。HookCurveAuto 自身幂等，载入时再次调用是空操作。
        // 自动模式是每台显示器自己的来源模式，载入显示器时从该显示器文档恢复（见 InitializeCurvesAsync）。
        HookCurveAuto();
        if (_refreshRateTrialCoordinator is not null)
        {
            _refreshRateTrialCoordinator.StateChanged += OnRefreshRateTrialStateChanged;
        }
        RescanCommand = new AsyncCommand(RescanAsync, () => !IsScanning);
        IdentifyDisplaysCommand = new AsyncCommand(IdentifyDisplaysAsync, () => CanIdentifyDisplays);
        ApplyRefreshRateCommand = new AsyncCommand(ApplyRefreshRateAsync, CanApplyRefreshRate);
        ApplyResolutionCommand = new AsyncCommand(ApplyResolutionAsync, CanApplyResolution);
        RetryRefreshRateRestoreCommand = new AsyncCommand(RetryRefreshRateRestoreAsync,
            () => _restoreFailureTrialId is not null);
        ToggleHdrCommand = new AsyncCommand(ToggleHdrAsync, () => IsHdrSupported && SelectedMonitor is not null);
        SaveProfileCommand = new AsyncCommand(SaveProfileAsync, () => SelectedMonitor is not null && !string.IsNullOrWhiteSpace(ProfileName) && !IsEditingProfile && !IsLoading);
        ApplyProfileCommand = new AsyncCommand(ApplyProfileAsync, () => SelectedMonitor is { } monitor && SelectedProfile is { } profile && !IsLoading && !IsEditingProfile && ProfileMonitorMatching.Matches(profile, monitor));
        DeleteProfileCommand = new AsyncCommand(RequestDeleteProfileAsync, () => SelectedProfile is not null && !IsEditingProfile);
        EditProfileCommand = new AsyncCommand(BeginEditProfileAsync, () => SelectedProfile is not null && SelectedMonitor is not null && !IsEditingProfile);
        SaveProfileEditsCommand = new AsyncCommand(SaveProfileEditsAsync, () => IsEditingProfile && !string.IsNullOrWhiteSpace(DraftProfileName));
        CancelProfileEditsCommand = new AsyncCommand(CancelProfileEditsAsync, () => IsEditingProfile);
        AddAutomationRuleCommand = new AsyncCommand(AddAutomationRuleAsync, CanAddAutomationRule);
        RemoveAutomationRuleCommand = new AsyncCommand(RemoveAutomationRuleAsync, () => SelectedAutomationRule is not null);
        RefreshDisplayColorProfilesCommand = new AsyncCommand(LoadDisplayColorProfilesAsync, () => _displayColorProfileService?.IsSupported == true && SelectedMonitor is not null);
        ApplyDisplayColorProfileCommand = new AsyncCommand(ApplyDisplayColorProfileAsync, () => SelectedDisplayColorProfile is not null && SelectedMonitor is not null);
        RestoreDisplayColorProfileCommand = new AsyncCommand(RestoreDisplayColorProfileAsync, () => _hasOriginalDisplayColorProfile && SelectedMonitor is not null);
        ImportDisplayColorProfileCommand = new AsyncCommand(ImportDisplayColorProfileAsync, () => _displayColorProfileService?.IsSupported == true && SelectedMonitor is not null);
        DeleteGeneratedRgbProfileCommand = new AsyncCommand(DeleteGeneratedRgbProfileAsync, () => CanDeleteSelectedGeneratedRgbProfile);
        ApplyRgbAdjustmentCommand = new AsyncCommand(ApplyRgbAdjustmentAsync, CanApplyRgbAdjustment);
        ResetRgbAdjustmentCommand = new AsyncCommand(() => { ResetRgbAdjustment(); return Task.CompletedTask; });
        if (_foregroundApplicationMonitor is not null)
        {
            _foregroundApplicationMonitor.ForegroundApplicationChanged += OnForegroundApplicationChanged;
            _ = StartForegroundTrackingAsync();
        }
        _profilesLoadTask = LoadProfilesAsync();
        _automationLoadTask = LoadAutomationRulesAsync();

        // 曲线调度器随应用生命周期启停，不由页面标签页拥有，因而窗口隐藏到托盘后
        // 调度仍继续，进程退出时随 ViewModel 一并释放。
        _curveScheduler = new CurveScheduler(GetCurveScheduleSet, WriteCurveOutputAsync,
            OnCurveScheduleDiagnostic);
        _curveScheduler.Start();
    }

    public ObservableCollection<MonitorDescriptor> Monitors { get; } = [];
    private IReadOnlyList<NumberedMonitor> _numbering = [];
    /// <summary>
    /// Transient identification numbers for the current discovery, computed from the desktop
    /// layout. Empty when the platform cannot report positions; the picker then shows plain names.
    /// </summary>
    public IReadOnlyList<NumberedMonitor> Numbering => _numbering;
    public ICommand IdentifyDisplaysCommand { get; }
    public bool CanIdentifyDisplays => _numbering.Count > 0;
    /// <summary>Set by the owning window to show the identify overlay on every display.</summary>
    public Func<IReadOnlyList<NumberedMonitor>, Task>? ShowIdentifyOverlayAsync { get; set; }
    public ObservableCollection<VcpControlViewModel> ContinuousControls { get; } = [];
    public ObservableCollection<VcpControlViewModel> DiscreteControls { get; } = [];
    public ICommand RescanCommand { get; }
    public ObservableCollection<DisplayMode> RefreshRateModes { get; } = [];
    public ObservableCollection<DisplayMode> ResolutionModes { get; } = [];
    public ICommand ApplyRefreshRateCommand { get; }
    public ICommand ApplyResolutionCommand { get; }
    public ICommand RetryRefreshRateRestoreCommand { get; }
    public ICommand ToggleHdrCommand { get; }
    public bool IsHdrSupported { get => _hdrSupported; private set => SetField(ref _hdrSupported, value); }
    /// <summary>Core state only; adoption (RGB preview side effects + rebuild) lives in AdoptHdrEnabled.</summary>
    public bool IsHdrEnabled
    {
        get => _hdrEnabled;
        private set => SetField(ref _hdrEnabled, value);
    }
    public string HdrStatus { get => Localize(_hdrStatus); private set => SetField(ref _hdrStatus, value); }
    /// <summary>Every saved profile, unfiltered. Rule/default bookkeeping reads this list.</summary>
    public ObservableCollection<MonitorProfile> Profiles { get; } = [];
    /// <summary>Only the selected monitor's own profiles; this is what the profile list shows.</summary>
    public ObservableCollection<MonitorProfile> VisibleProfiles { get; } = [];
    public ObservableCollection<ProfileSettingItemViewModel> ProfileSettingItems { get; } = [];
    public ObservableCollection<DisplayMode> AvailableProfileDisplayModes { get; } = [];
    public ProfileSettingItemViewModel? SelectedProfileSetting
    {
        get => _selectedProfileSetting;
        set => SetField(ref _selectedProfileSetting, value);
    }
    public bool IsEditingProfile
    {
        get => _isEditingProfile;
        private set
        {
            if (!SetField(ref _isEditingProfile, value)) return;
            if (SaveProfileEditsCommand is AsyncCommand save) save.RaiseCanExecuteChanged();
            if (CancelProfileEditsCommand is AsyncCommand cancel) cancel.RaiseCanExecuteChanged();
            if (EditProfileCommand is AsyncCommand edit) edit.RaiseCanExecuteChanged();
            OnPropertyChanged(nameof(CanEditProfiles));
            OnPropertyChanged(nameof(CanChangeProfileSelection));
            OnPropertyChanged(nameof(CanChangeMonitorSelection));
            OnPropertyChanged(nameof(IsNotEditingProfile));
            OnPropertyChanged(nameof(HasProfileDetail));
            OnPropertyChanged(nameof(HasProfilesOrEditing));
            RaiseProfileCommands();
        }
    }
    public bool CanEditProfiles => IsEditingProfile;
    public bool CanChangeProfileSelection => !IsEditingProfile;
    public bool CanChangeMonitorSelection => HasMonitors && CanChangeProfileSelection;
    public bool IsNotEditingProfile => !IsEditingProfile;
    public bool HasProfileDetail => HasSelectedProfile || IsEditingProfile;
    public bool HasProfilesOrEditing => HasProfiles || IsEditingProfile;
    public async Task<bool> PrepareForLeavingProfileEditorAsync()
    {
        if (!IsEditingProfile) return true;
        if (ResolveUnsavedProfileEditsAsync is null) return false;
        var choice = await ResolveUnsavedProfileEditsAsync();
        if (choice == "save")
        {
            await SaveProfileEditsAsync();
            return !IsEditingProfile;
        }
        if (choice == "discard")
        {
            await DiscardProfileEditsAsync();
            return true;
        }
        return false;
    }
    public string DraftProfileName { get => _draftProfileName; set { if (SetField(ref _draftProfileName, value) && SaveProfileEditsCommand is AsyncCommand command) command.RaiseCanExecuteChanged(); } }
    public bool HasProfiles => Profiles.Count > 0;
    public bool HasNoProfiles => Profiles.Count == 0;
    public bool HasNoVisibleProfiles => VisibleProfiles.Count == 0;
    public ICommand SaveProfileCommand { get; }
    public ICommand ApplyProfileCommand { get; }
    public ICommand DeleteProfileCommand { get; }
    public ICommand EditProfileCommand { get; }
    public ICommand SaveProfileEditsCommand { get; }
    public ICommand CancelProfileEditsCommand { get; }
    public ObservableCollection<ApplicationProfileRule> AutomationRules { get; } = [];
    /// <summary>Only the selected monitor's own rules; this is what the rule picker shows.</summary>
    public ObservableCollection<ApplicationProfileRule> VisibleAutomationRules { get; } = [];
    public ICommand AddAutomationRuleCommand { get; }
    public ICommand RemoveAutomationRuleCommand { get; }
    public ObservableCollection<DisplayColorProfile> DisplayColorProfiles { get; } = [];
    public DisplayColorProfile? SelectedDisplayColorProfile
    {
        get => _selectedDisplayColorProfile;
        set
        {
            if (!SetField(ref _selectedDisplayColorProfile, value)) return;
            if (ApplyDisplayColorProfileCommand is AsyncCommand command) command.RaiseCanExecuteChanged();
            if (DeleteGeneratedRgbProfileCommand is AsyncCommand delete) delete.RaiseCanExecuteChanged();
            OnPropertyChanged(nameof(CanDeleteSelectedGeneratedRgbProfile));
            _ = InspectSelectedDisplayColorProfileAsync(value);
        }
    }
    public string DisplayColorProfileStatus { get => Localize(_displayColorProfileStatus); private set => SetField(ref _displayColorProfileStatus, value); }
    public string DisplayColorProfileInspectionStatus { get => Localize(_displayColorProfileInspectionStatus); private set => SetField(ref _displayColorProfileInspectionStatus, value); }
    public string DisplayColorPipelineStatus { get => Localize(_displayColorPipelineStatus); private set => SetField(ref _displayColorPipelineStatus, value); }
    public int RedRgbGainPercent { get => _redRgbGainPercent; set { if (SetField(ref _redRgbGainPercent, value)) OnRgbGainChanged(); } }
    public int GreenRgbGainPercent { get => _greenRgbGainPercent; set { if (SetField(ref _greenRgbGainPercent, value)) OnRgbGainChanged(); } }
    public int BlueRgbGainPercent { get => _blueRgbGainPercent; set { if (SetField(ref _blueRgbGainPercent, value)) OnRgbGainChanged(); } }
    public string RedRgbGainLabel => $"{Localize("红色")} {RedRgbGainPercent}%";
    public string GreenRgbGainLabel => $"{Localize("绿色")} {GreenRgbGainPercent}%";
    public string BlueRgbGainLabel => $"{Localize("蓝色")} {BlueRgbGainPercent}%";
    public string RgbGainStatus { get => Localize(_rgbGainStatus); private set => SetField(ref _rgbGainStatus, value); }
    public bool IsRgbAdjustmentPending => !_hasKnownAppliedRgbGains || RedRgbGainPercent != _appliedRedRgbGainPercent || GreenRgbGainPercent != _appliedGreenRgbGainPercent || BlueRgbGainPercent != _appliedBlueRgbGainPercent;
    public string RgbGainPendingStatus => Localize(!_hasKnownAppliedRgbGains ? "当前活动配置的 RGB 参数未知；应用后会保存本应用的参数。" : IsRgbAdjustmentPending ? "参数有更改，尚未应用。" : "参数与当前应用的 RGB 配置一致。");
    public ICommand ApplyRgbAdjustmentCommand { get; }
    public ICommand ResetRgbAdjustmentCommand { get; }
    private bool _hasOriginalDisplayColorProfile;
    public bool IsDisplayColorProfileSupported => _displayColorProfileService?.IsSupported == true;
    public bool HasOriginalDisplayColorProfile { get => _hasOriginalDisplayColorProfile; private set { if (!SetField(ref _hasOriginalDisplayColorProfile, value)) return; if (RestoreDisplayColorProfileCommand is AsyncCommand command) command.RaiseCanExecuteChanged(); } }
    public ICommand RefreshDisplayColorProfilesCommand { get; }
    public ICommand ApplyDisplayColorProfileCommand { get; }
    public ICommand RestoreDisplayColorProfileCommand { get; }
    public ICommand ImportDisplayColorProfileCommand { get; }
    public ICommand DeleteGeneratedRgbProfileCommand { get; }
    public bool CanDeleteSelectedGeneratedRgbProfile => _displayColorProfileService?.IsSupported == true &&
        SelectedMonitor is not null && SelectedDisplayColorProfile is { IsDefault: false } profile &&
        Path.GetFileName(profile.Path).StartsWith("MonitorControl-RGB-", StringComparison.OrdinalIgnoreCase);
    public Func<string, Task<string?>>? PromptRgbProfileFileNameAsync { get; set; }
    public Func<Task<string?>>? ResolveUnsavedProfileEditsAsync { get; set; }
    public Func<Task<bool>>? ConfirmDiscardProfileEditsAsync { get; set; }
    /// <summary>Set by the owning window to confirm preset deletion with a modal dialog.</summary>
    public Func<string, Task<bool>>? ConfirmProfileDeletionAsync { get; set; }
    public Func<string, Task<bool>>? ConfirmGeneratedRgbProfileDeletionAsync { get; set; }
    public Func<Task<string?>>? PickDisplayColorProfileFileAsync { get; set; }
    /// <summary>
    /// Set by the owning window to confirm rebuilding a curve file that cannot be read. The old
    /// document is copied aside first, so the dialog says what will be kept rather than what will be
    /// deleted.
    /// </summary>
    public Func<Task<bool>>? ConfirmCurveFileResetAsync { get; set; }
    public bool IsAutomationSupported => _foregroundApplicationMonitor is not null;
    public IInstalledApplicationCatalog? InstalledApplicationCatalog => _installedApplicationCatalog;
    public ValueTask<string?> GetPreviousForegroundExecutablePathAsync() =>
        _foregroundApplicationMonitor?.GetPreviousForegroundExecutablePathAsync() ?? ValueTask.FromResult<string?>(null);
    public bool IsAutomationEnabled
    {
        get => _isAutomationEnabled;
        set
        {
            if (_suppressProfilesPageWriteBack)
            {
                SetField(ref _isAutomationEnabled, value);
                return;
            }
            lock (_profilesPageRefreshGate)
            {
                if (!SetField(ref _isAutomationEnabled, value)) return;
                _ = SetAutomationEnabledAsync(value);
                _ = SaveAutomationRulesAsync();
            }
        }
    }

    /// <summary>Internal write path for loads: backing field + notification, no persistence or apply.</summary>
    private void SetAutomationEnabledCore(bool value) => SetField(ref _isAutomationEnabled, value, nameof(IsAutomationEnabled));
    public bool CanAutomateSelectedProfileDisplayMode => IsAutomationSupported && SelectedMonitor is { } monitor &&
        (SelectedProfile ?? _draftProfile) is { } candidate && ProfileMonitorMatching.Matches(candidate, monitor) &&
        _displaySettingsBackend is not null && _refreshRateTrialCoordinator is not null && CanSetResolution && CanSetRefreshRate;
    public bool HasSelectedProfileDisplayMode => ProfileSettingItems.Any(item => item.Key == "display-mode");
    public bool HasSelectedProfile => SelectedProfile is not null;
    public string AutomationStatus { get => Localize(_automationStatus); private set => SetField(ref _automationStatus, value); }
    public ApplicationProfileRule? SelectedAutomationRule
    {
        get => _selectedAutomationRule;
        set
        {
            if (_suppressProfilesPageWriteBack) return;
            SetSelectedAutomationRuleCore(value);
        }
    }

    /// <summary>Internal write path for rule selection: backing field + Remove command re-eval, no other effects.</summary>
    private void SetSelectedAutomationRuleCore(ApplicationProfileRule? value)
    {
        if (!SetField(ref _selectedAutomationRule, value, nameof(SelectedAutomationRule))) return;
        if (RemoveAutomationRuleCommand is AsyncCommand command) command.RaiseCanExecuteChanged();
    }
    /// <summary>
    /// The fallback profile for the currently selected monitor. Setting it records a
    /// per-monitor default keyed by that monitor's slot id; the legacy global default
    /// is only ever read (for the monitor its profile belongs to), never rewritten here.
    /// Internal refreshes write the backing field through
    /// <see cref="SetDefaultAutomationProfileCore"/> instead — this setter is user intent.
    /// </summary>
    public MonitorProfile? DefaultAutomationProfile
    {
        get => _defaultAutomationProfile;
        set
        {
            if (_suppressProfilesPageWriteBack) return;
            lock (_profilesPageRefreshGate)
            {
                if (!SetField(ref _defaultAutomationProfile, value)) return;
                UpdateAutomationDefaultForCurrentMonitor(value);
                _ = SaveAutomationRulesAsync();
                RefreshProfilesPageState();
            }
        }
    }

    /// <summary>Internal write path: backing field + both notifications, no persistence.</summary>
    private void SetDefaultAutomationProfileCore(MonitorProfile? value)
    {
        if (!SetField(ref _defaultAutomationProfile, value, nameof(DefaultAutomationProfile))) return;
        OnPropertyChanged(nameof(DefaultAutomationProfileName));
    }

    private void UpdateAutomationDefaultForCurrentMonitor(MonitorProfile? profile)
    {
        var key = SelectedMonitor is { } monitor
            ? ProfileMonitorMatching.KeyOf(monitor)
            : profile?.MonitorIdentity;
        if (key is null) return;
        _automationDefaults = _automationDefaults
            .Where(entry => !string.Equals(entry.MonitorKey, key, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (profile is not null)
            _automationDefaults = [.. _automationDefaults, new MonitorProfileDefault(key, profile.Name)];
        else if (SelectedMonitor is { } current &&
                 FindProfileByName(_legacyDefaultProfileName, current) is { } legacy &&
                 ProfileMonitorMatching.Matches(legacy, current))
        {
            // Clearing the picker on the legacy profile's own monitor clears the legacy
            // slot too; otherwise the refresh would resurrect it on the next switch.
            _legacyDefaultProfileName = null;
        }
    }

    /// <summary>
    /// Finds a profile by name preferring the instance belonging to <paramref name="monitor"/>:
    /// same-named profiles can now coexist on different monitors, so a bare name lookup must
    /// never silently return the other monitor's twin.
    /// </summary>
    private MonitorProfile? FindProfileByName(string? name, MonitorDescriptor? monitor = null)
    {
        if (name is null) return null;
        MonitorProfile? Pick(bool exactCase, bool requireMatch) => Profiles.FirstOrDefault(profile =>
            string.Equals(profile.Name, name, exactCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase) &&
            (monitor is null || !requireMatch || ProfileMonitorMatching.Matches(profile, monitor)));
        return Pick(true, true) ?? Pick(false, true) ?? Pick(true, false) ?? Pick(false, false);
    }

    private static bool SameMonitorIdentity(string? first, string? second) =>
        !string.IsNullOrWhiteSpace(first) && !string.IsNullOrWhiteSpace(second) &&
        string.Equals(first, second, StringComparison.OrdinalIgnoreCase);

    /// <summary>Internal write path for selection: backing field only; derived state is rebuilt by the refresh.</summary>
    private void SetSelectedProfileCore(MonitorProfile? value) =>
        SetField(ref _selectedProfile, value, nameof(SelectedProfile));

    // Profiles page state model (unidirectional): stored truth is Profiles, AutomationRules,
    // _automationDefaults, _legacyDefaultProfileName, _isAutomationEnabled, the editing draft
    // and the selections. Everything else the page shows — VisibleProfiles, the resolved
    // default, setting items (except while editing, when they ARE the draft), Has* flags — is
    // derived in RefreshProfilesPageState, the single rebuild entry point. Public setters are
    // user intent only; internal code writes through the Core setters under the write-back guard.
    private void RefreshProfilesPageState(MonitorProfile? preferredSelection = null)
    {
        lock (_profilesPageRefreshGate)
        {
        var wasSuppressed = _suppressProfilesPageWriteBack;
        _suppressProfilesPageWriteBack = true;
        try
        {
            var desired = preferredSelection ??
                (IsEditingProfile
                    ? Profiles.FirstOrDefault(profile =>
                        string.Equals(profile.Name, _draftProfile?.Name, StringComparison.OrdinalIgnoreCase) &&
                        SameMonitorIdentity(profile.MonitorIdentity, _draftProfile?.MonitorIdentity)) ??
                      FindProfileByName(_draftProfile?.Name)
                    : _selectedProfile);

            VisibleProfiles.Clear();
            foreach (var profile in Profiles)
            {
                if (SelectedMonitor is null || ProfileMonitorMatching.Matches(profile, SelectedMonitor))
                    VisibleProfiles.Add(profile);
            }

            VisibleAutomationRules.Clear();
            foreach (var rule in AutomationRules)
            {
                if (SelectedMonitor is null ||
                    (ProfileMonitorMatching.KeyOf(SelectedMonitor) is { } monitorKey &&
                     string.Equals(KeyOfRule(rule), monitorKey, StringComparison.OrdinalIgnoreCase)))
                    VisibleAutomationRules.Add(rule);
            }

            MonitorProfile? resolvedDefault = null;
            if (SelectedMonitor is { } monitor)
            {
                var key = ProfileMonitorMatching.KeyOf(monitor);
                var entry = key is null
                    ? null
                    : _automationDefaults.FirstOrDefault(item => string.Equals(item.MonitorKey, key, StringComparison.OrdinalIgnoreCase));
                var candidate = entry is not null
                    ? FindProfileByName(entry.ProfileName, monitor)
                    : null;
                // Fall through to the legacy candidate when the per-monitor entry is stale,
                // exactly like the resolver's precedence — picker and automation must agree.
                if (candidate is null || !ProfileMonitorMatching.Matches(candidate, monitor))
                    candidate = FindProfileByName(_legacyDefaultProfileName, monitor);
                if (candidate is not null && ProfileMonitorMatching.Matches(candidate, monitor))
                    resolvedDefault = candidate;
            }
            SetDefaultAutomationProfileCore(resolvedDefault);

            // While editing, the draft's profile stays selected even when a monitor switch
            // makes it invisible here — the save path operates on that original profile, and
            // silently repointing the selection would make it edit the wrong preset.
            var target = IsEditingProfile && desired is not null
                ? desired
                : desired is not null && VisibleProfiles.Contains(desired)
                    ? desired
                    : VisibleProfiles.FirstOrDefault();
            SetSelectedProfileCore(target);

            var ruleTarget = _selectedAutomationRule is not null && VisibleAutomationRules.Contains(_selectedAutomationRule)
                ? _selectedAutomationRule
                : VisibleAutomationRules.FirstOrDefault();
            SetSelectedAutomationRuleCore(ruleTarget);

            if (!IsEditingProfile)
                RebuildProfileSettingItems(_selectedProfile);

            NotifyProfilesPageDerivedState();
        }
        finally
        {
            _suppressProfilesPageWriteBack = wasSuppressed;
        }
        }
    }

    /// <summary>Raises every derived profiles-page flag and command state; the only place they originate.</summary>
    private void NotifyProfilesPageDerivedState()
    {
        OnPropertyChanged(nameof(HasProfiles));
        OnPropertyChanged(nameof(HasNoProfiles));
        OnPropertyChanged(nameof(HasNoVisibleProfiles));
        OnPropertyChanged(nameof(HasProfilesOrEditing));
        OnPropertyChanged(nameof(HasProfileDetail));
        OnPropertyChanged(nameof(HasSelectedProfile));
        OnPropertyChanged(nameof(SelectedProfileDisplayName));
        OnPropertyChanged(nameof(HasSelectedProfileDisplayMode));
        OnPropertyChanged(nameof(CanAutomateSelectedProfileDisplayMode));
        OnPropertyChanged(nameof(DefaultAutomationProfileName));
        RaiseProfileCommands();
        RaiseAutomationCommands();
    }

    public string DefaultAutomationProfileName => DefaultAutomationProfile?.Name ?? Localize("不应用预设");
    public string ProfileName { get => _profileName; set { if (SetField(ref _profileName, value)) RaiseProfileCommands(); } }
    public string ProfileStatus { get => Localize(_profileStatus); private set => SetField(ref _profileStatus, value); }
    public bool IsProfilesTab
    {
        get => _isProfilesTab;
        set
        {
            if (!SetField(ref _isProfilesTab, value)) return;
            if (value) { _isSettingsTab = false; _isColorManagementTab = false; _isCurveTab = false; }
            OnPropertyChanged(nameof(IsControlTab));
            OnPropertyChanged(nameof(IsSettingsTab));
            OnPropertyChanged(nameof(IsColorManagementTab));
            OnPropertyChanged(nameof(IsCurveTab));
        }
    }
    public bool IsControlTab
    {
        get => !IsProfilesTab && !IsSettingsTab && !IsColorManagementTab && !IsCurveTab;
        set
        {
            if (!value) return;
            _isProfilesTab = false;
            _isSettingsTab = false;
            _isColorManagementTab = false;
            _isCurveTab = false;
            OnPropertyChanged(nameof(IsControlTab));
            OnPropertyChanged(nameof(IsProfilesTab));
            OnPropertyChanged(nameof(IsSettingsTab));
            OnPropertyChanged(nameof(IsColorManagementTab));
            OnPropertyChanged(nameof(IsCurveTab));
        }
    }
    public bool IsColorManagementTab
    {
        get => _isColorManagementTab;
        set
        {
            if (!SetField(ref _isColorManagementTab, value)) return;
            if (value) { _isProfilesTab = false; _isSettingsTab = false; _isCurveTab = false; }
            OnPropertyChanged(nameof(IsControlTab));
            OnPropertyChanged(nameof(IsProfilesTab));
            OnPropertyChanged(nameof(IsSettingsTab));
            OnPropertyChanged(nameof(IsCurveTab));
        }
    }
    public bool IsSettingsTab
    {
        get => _isSettingsTab;
        set
        {
            if (!SetField(ref _isSettingsTab, value)) return;
            if (value) { _isProfilesTab = false; _isColorManagementTab = false; _isCurveTab = false; }
            OnPropertyChanged(nameof(IsControlTab));
            OnPropertyChanged(nameof(IsProfilesTab));
            OnPropertyChanged(nameof(IsColorManagementTab));
            OnPropertyChanged(nameof(IsCurveTab));
        }
    }
    public bool IsLoginStartupSupported => _loginStartupService?.IsSupported == true;

    /// <summary>
    /// Adopted login-startup state; the switch reads this one-way and toggles through
    /// <see cref="ToggleLoginStartupCommand"/>, so a failed service call simply never adopts.
    /// </summary>
    public bool LoginStartupEnabled => _loginStartupEnabled;
    public string LoginStartupStatus { get => Localize(_loginStartupStatus); private set => SetField(ref _loginStartupStatus, value); }

    public MonitorProfile? SelectedProfile
    {
        get => _selectedProfile;
        set
        {
            // User intent only. Write-backs arriving while the page state is being rebuilt
            // (the bound list clears its selection mid-rebuild) are ignored; the rebuild
            // itself restores the intended selection through the core setter.
            if (_suppressProfilesPageWriteBack) return;
            lock (_profilesPageRefreshGate)
            {
                if (!SetField(ref _selectedProfile, value)) return;
                RefreshProfilesPageState();
            }
        }
    }
    public string SelectedProfileDisplayName => SelectedProfile?.Name ?? string.Empty;
    public bool IsLoadingProfiles { get => _isLoadingProfiles; private set => SetField(ref _isLoadingProfiles, value); }

    public bool HasRefreshRateSection => _displaySettingsBackend is not null;
    public bool HasHdrSection => _displaySettingsBackend is not null;
    public bool HasRefreshRateModes => RefreshRateModes.Count > 0;
    public bool HasNoRefreshRateModes => HasRefreshRateSection && !IsLoadingRefreshRates && !HasRefreshRateModes;
    public bool HasResolutionModes => ResolutionModes.Count > 0;
    public bool HasNoResolutionModes => HasRefreshRateSection && !IsLoadingRefreshRates && !HasResolutionModes;
    public bool IsLoadingRefreshRates
    {
        get => _isLoadingRefreshRates;
        private set
        {
            if (!SetField(ref _isLoadingRefreshRates, value)) return;
            RefreshControlPageState();
        }
    }
    public bool CanSetRefreshRate
    {
        get => _canSetRefreshRate;
        private set
        {
            if (!SetField(ref _canSetRefreshRate, value)) return;
            OnPropertyChanged(nameof(CanAutomateSelectedProfileDisplayMode));
            RefreshControlPageState();
        }
    }
    /// <summary>
    /// User intent (picker draft): records the selection, then funnels through the rebuild.
    /// Null is a picker clear write-back and is ignored; clearing happens only through the core
    /// setter during load/clear rebuilds. A queued write-back carrying the value a concurrent
    /// rebuild installed is swallowed by the epoch guard.
    /// </summary>
    public DisplayMode? SelectedRefreshRateMode
    {
        get => _selectedRefreshRateMode;
        set
        {
            if (value is null) return;
            var epochAtEntry = Volatile.Read(ref _controlPageRefreshEpoch);
            lock (_controlPageRefreshGate)
            {
                if (_suppressControlPageWriteBack) return;
                if (epochAtEntry != Volatile.Read(ref _controlPageRefreshEpoch) &&
                    value.ModeId == _selectedRefreshRateMode?.ModeId)
                    return;
                if (!SetField(ref _selectedRefreshRateMode, value)) return;
                RefreshControlPageState();
            }
        }
    }
    /// <summary>
    /// User intent (picker draft): records the selection and the explanatory status, then the
    /// rebuild repopulates the refresh-rate list for the new resolution. No cascade lives in
    /// this setter beyond the funnel; null clear write-backs are ignored (see refresh rate).
    /// </summary>
    public DisplayMode? SelectedResolutionMode
    {
        get => _selectedResolutionMode;
        set
        {
            if (value is null) return;
            var epochAtEntry = Volatile.Read(ref _controlPageRefreshEpoch);
            lock (_controlPageRefreshGate)
            {
                if (_suppressControlPageWriteBack) return;
                if (epochAtEntry != Volatile.Read(ref _controlPageRefreshEpoch) &&
                    value.ModeId == _selectedResolutionMode?.ModeId)
                    return;
                if (!SetField(ref _selectedResolutionMode, value)) return;
                RefreshRateStatusText = "仅列出所选分辨率下支持的刷新率，按从高到低排列。";
                RefreshControlPageState();
            }
        }
    }
    public bool CanSetResolution
    {
        get => _canSetResolution;
        private set
        {
            if (!SetField(ref _canSetResolution, value)) return;
            OnPropertyChanged(nameof(CanAutomateSelectedProfileDisplayMode));
            RefreshControlPageState();
        }
    }
    public string? ResolutionError
    {
        get => _resolutionError is null ? null : Localize(_resolutionError);
        private set
        {
            if (!SetField(ref _resolutionError, value)) return;
            OnPropertyChanged(nameof(HasResolutionError));
        }
    }
    public bool HasResolutionError => !string.IsNullOrWhiteSpace(ResolutionError);
    public string ResolutionStatusText
    {
        get => Localize(_resolutionStatusText);
        private set => SetField(ref _resolutionStatusText, value);
    }
    public string? RefreshRateError
    {
        get => _refreshRateError is null ? null : Localize(_refreshRateError);
        private set
        {
            if (!SetField(ref _refreshRateError, value)) return;
            OnPropertyChanged(nameof(HasRefreshRateError));
        }
    }
    public bool HasRefreshRateError => !string.IsNullOrWhiteSpace(RefreshRateError);
    public string RefreshRateStatusText
    {
        get => Localize(_refreshRateStatusText);
        private set => SetField(ref _refreshRateStatusText, value);
    }
    public bool HasRefreshRateRestoreFailure => _restoreFailureTrialId is not null;

    /// <summary>Set by the owner window to show the timed Keep/Revert prompt.</summary>
    public Func<RefreshRateTrialState, Task<bool>>? ConfirmDisplayModeTrialAsync { get; set; }

    public RefreshRateTrialState? GetRefreshRateTrialState(string trialId) =>
        _refreshRateTrialCoordinator?.GetState(trialId);

    public void Dispose()
    {
        _ = DisposeAutoDimPolicyAsync();
        DisposeCurveAuto();
        // Effect 的串行队列里可能还有未落盘的保存：先取消防抖再排一次最终写入。
        _curveEffects?.Dispose();
        _curveDrafts.Clear();
        // 每个通道的手动曲线都要摘掉订阅：通道数量来自描述表，不能在这里逐个点名。
        foreach (var channel in _curveChannels)
        {
            channel.Chart.SettingsChanged -= OnCurveSettingsChanged;
        }
        _curveScheduler?.Dispose();
        if (_foregroundApplicationMonitor is not null)
        {
            _foregroundApplicationMonitor.ForegroundApplicationChanged -= OnForegroundApplicationChanged;
            _foregroundApplicationMonitor.Dispose();
        }
    }
    private void OnRefreshRateTrialStateChanged(object? sender, RefreshRateTrialStateEventArgs eventArgs)
    {
        if (eventArgs.State.Status is not (RefreshRateTrialStatus.RestoreFailed or RefreshRateTrialStatus.Restored)) return;
        Dispatcher.UIThread.Post(() =>
        {
            var isResolutionTrial = eventArgs.State.Trial.ChangeKind == DisplayModeChangeKind.Resolution;
            if (eventArgs.State.Status == RefreshRateTrialStatus.RestoreFailed)
            {
                _restoreFailureTrialId = eventArgs.State.Trial.TrialId;
                var error = eventArgs.State.LastError ?? "恢复显示设置失败。";
                if (isResolutionTrial)
                {
                    ResolutionError = error;
                    ResolutionStatusText = "恢复原分辨率失败；可重试恢复。";
                }
                else
                {
                    RefreshRateError = error;
                    RefreshRateStatusText = "恢复原刷新率失败；可重试恢复。";
                }
            }
            else if (_restoreFailureTrialId == eventArgs.State.Trial.TrialId)
            {
                _restoreFailureTrialId = null;
                if (isResolutionTrial)
                {
                    ResolutionError = null;
                    ResolutionStatusText = $"已恢复原分辨率 {DescribeResolution(eventArgs.State.Trial.PreviousMode)}。";
                }
                else
                {
                    RefreshRateError = null;
                    RefreshRateStatusText = $"已恢复原刷新率 {DescribeRefreshRate(eventArgs.State.Trial.PreviousMode)}。";
                }
            }

            // The coordinator raises this on its worker thread and we marshal here, so the
            // status/error fields above are written before the single control-page rebuild.
            RefreshControlPageState();
        });
    }

    /// <summary>Set by the owning window so input-source changes can be confirmed.</summary>
    public Func<VcpControlViewModel, Task<bool>>? ConfirmInputSourceAsync { get; set; }
    public Func<IReadOnlyList<MonitorProfile>, string?, Task<(string? ExecutablePath, string? ProfileName)?>>? AddAutomationRuleDialogAsync { get; set; }

    public MonitorDescriptor? SelectedMonitor
    {
        get => _selectedMonitor;
        set
        {
            var previousDisplayName = GetSelectedDisplayName(_selectedMonitor);
            // 采样切换前的 ID：SetField 之后 _selectedMonitor 已经是新值，旧 ID 只能提前取。
            var previousId = _selectedMonitor?.Id.Value;
            if (!SetField(ref _selectedMonitor, value)) return;
            // 选择只改变界面展示/编辑哪一台：已发布的多显示器任务快照集合保持有效，
            // 其他显示器的曲线继续被调度。这里只重新发布一次（选中任务会在载入后同步）。
            RebuildAndPublishCurveSet();
            // Show the loading state synchronously: until the flush below completes nothing
            // else touches StatusText/IsLoading, and the header must not claim "connected"
            // for the new monitor while its data is still the previous monitor's.
            if (!_settingSelectionInternally && value is not null)
            {
                IsLoading = true;
                StatusText = $"正在读取 {value.Name}…";
            }
            RaiseSelectionProperties();
            try
            {
                RefreshControlPageState();
            }
            catch (Exception exception)
            {
                DiagnosticLog.Write("ERROR", "control.page.refresh.failed", $"monitor={value?.Id.Value}; error={exception.Message}");
            }
            OnPropertyChanged(nameof(CanChangeMonitorSelection));
            try
            {
                RefreshProfilesPageState();
            }
            catch (Exception exception)
            {
                // A profiles-page rebuild failure must never prevent the monitor load below.
                DiagnosticLog.Write("ERROR", "profiles.refresh.failed", $"monitor={value?.Id.Value}; error={exception.Message}");
            }
            RaiseProfileCommands();
            OnPropertyChanged(nameof(CanAutomateSelectedProfileDisplayMode));
            if (ApplyRgbAdjustmentCommand is AsyncCommand rgbCommand) rgbCommand.RaiseCanExecuteChanged();
            var nextDisplayName = GetSelectedDisplayName(value);
            if (!string.Equals(previousDisplayName, nextDisplayName, StringComparison.OrdinalIgnoreCase))
            {
                CancelRgbPreviewDebounce();
                _ = RestorePendingRgbPreviewAsync();
            }
            if (!_settingSelectionInternally && value is not null)
            {
                // 切换显示器的总耗时起点：旧曲线落盘、能力查询、初始 VCP 读、刷新率与 ICC 读取
                // 都累计在同一个时钟上，结束时由 monitor.selection.completed 输出总时长。
                // 前台 DDC 租约由 LoadSelectedMonitorWithFlushAsync 自己持有，保证异常/提前返回也能配对。
                var selectionClock = Stopwatch.StartNew();
                DiagnosticLog.Write("INFO", "monitor.selection.started",
                    $"monitor={value.Id.Value}; previous={previousId ?? "<none>"}; display={value.ConnectionDescription ?? "<unknown>"}");
                _ = LoadSelectedMonitorWithFlushAsync(value, selectionClock);
            }
            else if (!_settingSelectionInternally && value is null)
            {
                _ = UnselectMonitorAndClearCurvesAsync();
            }
        }
    }

    public bool IsLoading
    {
        get => _isLoading;
        private set
        {
            if (!SetField(ref _isLoading, value)) return;
            OnPropertyChanged(nameof(HasNoMonitors));
            OnPropertyChanged(nameof(ConnectionStatus));
            OnPropertyChanged(nameof(IsConnected));
            // HasNoContinuousControls is a control-page derived flag; the rebuild owns it.
            RefreshControlPageState();
        }
    }

    public bool IsRefreshing
    {
        get => _isRefreshing;
        private set
        {
            if (!SetField(ref _isRefreshing, value)) return;
            OnPropertyChanged(nameof(IsUiInteractionEnabled));
        }
    }

    public bool IsUiInteractionEnabled => !IsRefreshing;

    public bool IsScanning
    {
        get => _isScanning;
        private set
        {
            if (!SetField(ref _isScanning, value)) return;
            if (RescanCommand is AsyncCommand command) command.RaiseCanExecuteChanged();
            OnPropertyChanged(nameof(ConnectionStatus));
            OnPropertyChanged(nameof(IsConnected));
        }
    }

    public bool HasScanError
    {
        get => _hasScanError;
        private set
        {
            if (!SetField(ref _hasScanError, value)) return;
            OnPropertyChanged(nameof(HasNoMonitors));
        }
    }

    public bool HasMonitors => SelectedMonitor is not null;
    public bool HasNoMonitors => !IsLoading && !HasScanError && Monitors.Count == 0;
    public bool HasContinuousControls => ContinuousControls.Count > 0;
    public IReadOnlyList<VcpControlViewModel> ControlPanelContinuousControls =>
        ContinuousControls.Where(control => control.Code is not (0x16 or 0x18 or 0x1A)).ToArray();
    public bool HasNoContinuousControls => HasMonitors && !IsLoading && ControlPanelContinuousControls.Count == 0;
    public bool HasInputSource => DiscreteControls.Any(control => control.Code == 0x60);
    public string ConnectionStatus => Localize(IsLoading || IsScanning
        ? "正在读取"
        : SelectedMonitor is null ? "未连接" : "已连接");
    public bool IsConnected => SelectedMonitor is not null && !IsLoading && !IsScanning;

    public string StatusText
    {
        get => Localize(_statusText);
        private set => SetField(ref _statusText, value);
    }

    public Task InitializeAsync() => RescanAsync();

    /// <summary>
    /// Picker label: the transient number followed by the real model ("显示器 1 · DELL U2415").
    /// Model is the Windows friendly name or the EDID name; Name stays the DXVA2 description and
    /// is the last resort. A placeholder such as "Generic PnP Monitor" is never shown as a model.
    /// </summary>
    public string GetMonitorLabel(MonitorDescriptor monitor)
    {
        ArgumentNullException.ThrowIfNull(monitor);
        var model = MonitorModelName.Resolve(monitor.Model);
        var text = model ?? monitor.Name;
        var hasNumber = MonitorNumbering.TryGetNumber(_numbering, monitor.Id, out var number);
        var label = hasNumber ? LocalizationService.LocalizeFormat("显示器 {0} · {1}", number, text) : text;
        var logKey = $"{monitor.ConnectionDescription}|{number}|{model ?? "<fallback>"}|{label}";
        if (_loggedPickerLabels.Count >= MaxLoggedPickerLabels) _loggedPickerLabels.Clear();
        if (_loggedPickerLabels.Add(logKey))
        {
            DiagnosticLog.Write("INFO", "monitor.picker.label", $"display={monitor.ConnectionDescription ?? "<unknown>"}; hasNumber={hasNumber}; model={model ?? "<none>"}; source={(model is null ? "description" : "resolved-model")}; label={label}");
        }

        return label;
    }

    private Task IdentifyDisplaysAsync()
    {
        if (_numbering.Count == 0 || ShowIdentifyOverlayAsync is not { } show) return Task.CompletedTask;
        return show(_numbering);
    }

    /// <summary>
    /// Rebuilds the numbering from the platform layout. A provider that cannot answer leaves the
    /// numbering empty instead of failing the scan: discovery and control keep working, only the
    /// numbers and the identify overlay are unavailable.
    /// </summary>
    private async Task RefreshNumberingAsync()
    {
        IReadOnlyList<NumberedMonitor> numbering = [];
        if (_layoutProvider is not null)
        {
            try
            {
                numbering = MonitorNumbering.Create(await _layoutProvider.GetPlacementsAsync());
            }
            catch (Exception exception)
            {
                DiagnosticLog.Write("WARN", "monitor.numbering.unavailable", $"error={exception.Message}");
            }
        }

        _numbering = numbering;
        OnPropertyChanged(nameof(Numbering));
        OnPropertyChanged(nameof(CanIdentifyDisplays));
        if (IdentifyDisplaysCommand is AsyncCommand command) command.RaiseCanExecuteChanged();
    }

    private async Task RescanAsync()
    {
        if (IsScanning) return;
        IsScanning = true;
        IsRefreshing = Monitors.Count > 0;
        IsLoading = true;
        HasScanError = false;
        StatusText = "正在查找显示器…";
        // 扫描期间不允许后台预取发起新的设备请求；旧快照一律作废（硬件可能已变化）。
        // 租约由 using 声明持有，扫描的任何退出路径（含异常）都会配对释放。
        using var foreground = BeginForegroundDdcWork();
        ClearVcpSnapshots("rescan");
        var loadVersion = Interlocked.Increment(ref _loadVersion);
        var scanStage = "discovery";

        try
        {
            // 发现只与发现互斥：不放行中的显示器操作，也不被它们阻塞（后端按显示器串行）。
            await _discoveryGate.WaitAsync();
            IReadOnlyList<MonitorDescriptor> discovered;
            try
            {
                discovered = await _backend.DiscoverMonitorsAsync();
            }
            finally
            {
                _discoveryGate.Release();
            }

            // 发现已成功替换路由表：再清一次快照以推进 generation。
            // 只靠扫描开始时的 clear 不够——扫描与 per-monitor 读取不再互斥，某次读取可能在第一次
            // clear 之后、路由替换期间捕获 generation 并跨越替换，最终把旧能力写回 App 快照。
            // 这里推进 generation 后，所有跨越路由替换的提交都会被 StoreVcpSnapshot 拒绝。
            // 放在 discovery 成功之后：失败扫描不会走到这里，已有列表与快照语义保持不变。
            ClearVcpSnapshots("rescan-routes-replaced");

            scanStage = "display-numbering";
            await RefreshNumberingAsync();

            var previousId = SelectedMonitor?.Id;
            // Keep the last usable monitor list visible until discovery succeeds.
            var discoveredIds = discovered.Select(monitor => monitor.Id).ToHashSet();
            _settingSelectionInternally = true;
            try
            {
                for (var index = Monitors.Count - 1; index >= 0; index--)
                    if (!discoveredIds.Contains(Monitors[index].Id)) Monitors.RemoveAt(index);
                // A later scan can resolve metadata the first one could not (the EDID name, the
                // friendly name), so refresh existing entries rather than retaining stale labels.
                MergeDiscoveredMonitors(discovered);
            }
            finally
            {
                _settingSelectionInternally = false;
            }
            OnPropertyChanged(nameof(HasNoMonitors));

            // 为全部已发现显示器建立/保留曲线后台任务；只撤掉本次发现里已消失的显示器。
            // 任务独立于当前选择：切换/清空只改变界面展示，不删除或暂停其他显示器的任务。
            scanStage = "curve-page-sync";
            await SyncCurvePagesAsync(discovered, loadVersion);

            // Preserve selection by stable ID even though the descriptor instance may be refreshed.
            var selected = Monitors.FirstOrDefault(monitor => monitor.Id == previousId)
                ?? Monitors.FirstOrDefault();

            // 监视器身份变更时，先落盘旧曲线并清空快照，再切换到新显示器。
            // 在 _settingSelectionInternally 模式下 setter 不启动异步 wrapper，此处必须自己处理。
            if (!Equals(selected?.Id, previousId))
            {
                scanStage = "curve-page-flush";
                await FlushCurvesThenClearCurvesAsync("显示器已更换，重新加载曲线。");
            }

            _settingSelectionInternally = true;
            try
            {
                SelectedMonitor = selected;
            }
            finally
            {
                _settingSelectionInternally = false;
            }

            if (selected is null)
            {
                ClearControls();
                StatusText = "未发现可访问的显示器。请检查 DDC/CI 设置后重新扫描。";
            }
            else
            {
                scanStage = "selected-monitor-load";
                await LoadMonitorDataAsync(selected, loadVersion);
                scanStage = "refresh-rate-load";
                await LoadRefreshRateModesAsync(selected, loadVersion);
                scanStage = "color-profile-load";
                await LoadDisplayColorProfilesAsync();
                if (loadVersion == Volatile.Read(ref _loadVersion))
                    RefreshProfilesPageState();
            }
        }
        catch (Exception exception)
        {
            DiagnosticLog.Write("ERROR", "control.rescan.failed",
                $"stage={scanStage}; errorType={exception.GetType().Name}; message={exception.Message}");
            if (loadVersion == Volatile.Read(ref _loadVersion))
            {
                HasScanError = true;
                if (SelectedMonitor is { } currentMonitor && !ControlsBelongTo(currentMonitor.Id))
                {
                    // The rescan switched the selection to a different physical monitor and
                    // its load failed: the on-screen controls belong to the previous one.
                    ClearControls();
                    ClearRefreshRateModes();
                    StatusText = $"刷新 {currentMonitor.Name} 失败：{exception.Message}。未保留上次读取的数据，请重新扫描。";
                }
                else
                {
                    // Preserve existing monitor data and controls when a background refresh fails.
                    if (SelectedMonitor is null) ClearControls();
                    StatusText = SelectedMonitor is null
                        ? $"扫描显示器失败：{exception.Message}"
                        : $"刷新失败，仍显示上次读取的数据：{exception.Message}";
                }
            }
        }
        finally
        {
            if (loadVersion == Volatile.Read(ref _loadVersion))
            {
                IsLoading = false;
                // Command gates include !IsLoading (save) — re-evaluate after clearing it,
                // or profile commands would stay disabled until an unrelated setter runs.
                RaiseProfileCommands();
                RaiseAutomationCommands();
            }
            IsScanning = false;
            IsRefreshing = false;
        }
    }

    /// <summary>True when the on-screen controls were built for the given monitor (non-empty and all owned by it).</summary>
    private bool ControlsBelongTo(MonitorId monitorId)
    {
        var controls = ContinuousControls.Concat(DiscreteControls).ToArray();
        return controls.Length > 0 && controls.All(control => control.MonitorId == monitorId);
    }

    private async Task LoadSelectedMonitorAsync(MonitorDescriptor monitor, Stopwatch selectionClock)
    {
        var loadVersion = Interlocked.Increment(ref _loadVersion);
        IsLoading = true;
        StatusText = $"正在读取 {monitor.Name}…";
        try
        {
            try
            {
                await LoadMonitorDataAsync(monitor, loadVersion);
            }
            catch (Exception exception)
            {
                // After a switch, preserved controls belong to a different physical monitor:
                // clear them instead of presenting them under the new monitor's name.
                if (loadVersion == Volatile.Read(ref _loadVersion))
                {
                    ClearControls();
                    ClearRefreshRateModes();
                    StatusText = $"刷新 {monitor.Name} 失败：{exception.Message}。未保留上次读取的数据，请重新扫描。";
                }
            }
            if (loadVersion == Volatile.Read(ref _loadVersion))
            {
                await LoadRefreshRateModesAsync(monitor, loadVersion);
                try
                {
                    await LoadDisplayColorProfilesAsync();
                }
                catch (Exception exception)
                {
                    DiagnosticLog.Write("WARN", "monitor.colorprofiles.load.failed",
                        $"monitor={monitor.Id.Value}; error={exception.Message}");
                }
            }
        }
        finally
        {
            if (loadVersion == Volatile.Read(ref _loadVersion))
            {
                IsLoading = false;
                if (SelectedMonitor?.Id == monitor.Id)
                    RefreshProfilesPageState();
            }

            // 总时长：从 SelectedMonitor 赋值（含旧曲线落盘）到三个阶段全部结束。
            // current=false 表示这次加载已被更新的选择/扫描取代，其耗时只用于对比。
            DiagnosticLog.Write("INFO", "monitor.selection.completed",
                $"monitor={monitor.Id.Value}; loadVersion={loadVersion}; current={loadVersion == Volatile.Read(ref _loadVersion)}; elapsedMs={selectionClock.ElapsedMilliseconds}");
        }
    }

    /// <summary>切换到新监视器前先落盘旧监视器尚未持久化的曲线锚点/开关，再加载新监视器。</summary>
    private async Task LoadSelectedMonitorWithFlushAsync(MonitorDescriptor monitor, Stopwatch selectionClock)
    {
        // 整个选择包装（含 flush、提前返回与异常）都算前台 DDC 工作：using 声明保证 finally 配对。
        using var foreground = BeginForegroundDdcWork();
        var flushClock = Stopwatch.StartNew();
        try
        {
            // A stuck curve flush (locked file) must not brick monitor switching forever:
            // after 5s we stop waiting (the save itself is never cancelled and still
            // completes in the background) and proceed with the load.
            await FlushCurvesAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException)
        {
            DiagnosticLog.Write("WARN", "monitor.selection.curves_flush_timeout",
                $"monitor={monitor.Id.Value}; elapsedMs={flushClock.ElapsedMilliseconds}; timeoutMs=5000");
        }
        catch (Exception exception)
        {
            // 落盘失败同样输出耗时，然后原样抛出：切换流程的失败语义保持不变。
            DiagnosticLog.Write("WARN", "monitor.selection.curves_flush_failed",
                $"monitor={monitor.Id.Value}; elapsedMs={flushClock.ElapsedMilliseconds}");
            if (SelectedMonitor?.Id == monitor.Id)
            {
                StatusText = $"切换失败：{exception.Message}";
                IsLoading = false;
            }
            throw;
        }
        DiagnosticLog.Write("INFO", "monitor.selection.curves_flushed",
            $"monitor={monitor.Id.Value}; elapsedMs={flushClock.ElapsedMilliseconds}");
        // flush 期间用户可能已切换显示器，过期目标直接放弃，不启动错误监视器的加载。
        if (SelectedMonitor?.Id != monitor.Id)
        {
            DiagnosticLog.Write("WARN", "monitor.selection.superseded",
                $"monitor={monitor.Id.Value}; elapsedMs={selectionClock.ElapsedMilliseconds}");
            return;
        }
        // 旧曲线设置已落盘，并把旧页面的草稿收起来（切回来时恢复）。这里不清空界面：
        // 目标显示器已在缓存里时直接换页（无中间态），只有未命中时才由 LoadCurvePageAsync
        // 显示中性的"正在读取"，避免把上一台的曲线留在新显示器名下。
        StashDraftsAll();
        await LoadSelectedMonitorAsync(monitor, selectionClock);
    }

    /// <summary>取消选择监视器时，先落盘旧监视器曲线设置，再清空控件并发布 null 快照，避免旧显示器快照误写到新屏。</summary>
    private async Task UnselectMonitorAndClearCurvesAsync()
    {
        // capture load generation，用于检测 flush 期间是否有其他选择/扫描操作，防止过期异步清理。
        var generation = _loadVersion;
        await FlushCurvesAsync();
        // flush 期间用户可能已重新选择显示器，或发生了其他操作（Rescan 等），过期清理直接放弃。
        if (SelectedMonitor is not null || _loadVersion != generation) return;
        IsLoading = false;
        ClearControls();
        ClearRefreshRateModes();
        ClearCurvePageView("未选择显示器，曲线页只显示当前配置；其他显示器的后台曲线任务继续运行。");
    }

    private async Task LoadMonitorDataAsync(MonitorDescriptor monitor, long loadVersion)
    {
        var stageClock = Stopwatch.StartNew();
        // 只等这台显示器的锁：另一台显示器的后台预取或曲线写入不会拖慢本次切换。
        var gate = MonitorGate(monitor.Id);
        await gate.WaitAsync();
        // 等待显示器锁的时间单独计量：同一显示器的曲线调度/写入占用 DDC/CI 时，切换卡顿往往来自这里。
        var gateWaitMs = stageClock.ElapsedMilliseconds;
        MonitorCapabilities capabilities;
        var continuous = new List<VcpControlViewModel>();
        var discrete = new List<VcpControlViewModel>();
        var capabilityListEmpty = false;
        // capabilitiesMs 在查询成功和抛异常两条路径上都会写入；-1 只是防御性初值。
        // timing 行写在 finally 里，失败的加载同样能定位耗时。
        var capabilitiesMs = -1L;
        // 计数按“尝试过的读”统计：失败的读同样消耗 DDC/CI 时间，必须计入。
        var vcpReadAttempts = 0;
        var vcpReadsMs = 0L;
        // hardware = 真实读取；snapshot = 未过期的完整快照（未打开原生监视器）。
        var cacheSource = "hardware";
        try
        {
            if (TryGetVcpSnapshot(monitor.Id, out var snapshot) && snapshot is not null)
            {
                // 快照命中：能力与初始 VCP 值都来自内存，直接构建控件，跳过能力/值读取。
                cacheSource = "snapshot";
                capabilities = snapshot.Capabilities;
                capabilitiesMs = 0L;
                var cachedFeatures = GetAdvertisedFeatures(capabilities);
                capabilityListEmpty = cachedFeatures.Count == 0;
                DiagnosticLog.Write(cachedFeatures.Count == 0 ? "WARN" : "INFO", "control.capabilities.loaded",
                    $"monitor={monitor.Id.Value}; rawFeatureCount={capabilities.VcpFeatures.Count}; acceptedFeatureCount={cachedFeatures.Count}; rawResponsePresent={!string.IsNullOrWhiteSpace(capabilities.RawCapabilities)}; continuousCandidates={ContinuousCodes.Length}; discreteCandidates={DiscreteCodes.Length}; cacheSource=snapshot");
                BuildControlsFromValues(monitor, cachedFeatures, snapshot.Values, null, continuous, discrete);
            }
            else
            {
                // 读取前捕获 generation：若期间发生 invalidate/clear，提交时会被拒绝。
                var snapshotGeneration = BeginVcpSnapshotRead(monitor.Id);
                var capabilitiesClock = Stopwatch.StartNew();
                try
                {
                    capabilities = await _backend.GetCapabilitiesAsync(monitor.Id);
                }
                catch (Exception exception)
                {
                    // 能力查询失败仍可加载曲线文档，并把设备能力标记为未知；不要让一次瞬时 DDC 错误
                    // 把整台显示器扫描变成通用错误。
                    capabilitiesMs = capabilitiesClock.ElapsedMilliseconds;
                    DiagnosticLog.Write("WARN", "control.capabilities.failed",
                        $"monitor={monitor.Id.Value}; stage=capabilities; elapsedMs={capabilitiesMs}; errorType={exception.GetType().Name}; message={exception.Message}");
                    capabilities = new MonitorCapabilities([], Limitations: [$"Capability query failed: {exception.Message}"]);
                }
                capabilitiesMs = capabilitiesClock.ElapsedMilliseconds;
                // 后端可能命中自己的能力缓存；具体来源由 ddcci.capabilities.cache.* 记录。
                var features = GetAdvertisedFeatures(capabilities);
                capabilityListEmpty = features.Count == 0;
                DiagnosticLog.Write(features.Count == 0 ? "WARN" : "INFO", "control.capabilities.loaded",
                    $"monitor={monitor.Id.Value}; rawFeatureCount={capabilities.VcpFeatures.Count}; acceptedFeatureCount={features.Count}; rawResponsePresent={!string.IsNullOrWhiteSpace(capabilities.RawCapabilities)}; continuousCandidates={ContinuousCodes.Length}; discreteCandidates={DiscreteCodes.Length}; cacheSource=hardware");

                var values = new Dictionary<byte, VcpValue>();
                var readErrors = new Dictionary<byte, string>();
                foreach (var code in ContinuousCodes)
                {
                    if (!features.TryGetValue(code, out _)) continue;
                    var readClock = Stopwatch.StartNew();
                    try
                    {
                        var value = await _backend.ReadVcpAsync(monitor.Id, code);
                        var readMs = readClock.ElapsedMilliseconds;
                        vcpReadAttempts++;
                        vcpReadsMs += readMs;
                        DiagnosticLog.Write("INFO", "control.vcp.readable", $"code=0x{code:X2} current={value.Current} maximum={value.Maximum}; elapsedMs={readMs}");
                        values[code] = value;
                    }
                    catch (Exception exception)
                    {
                        // 读失败往往就是切换慢的原因（DDC/CI 超时），耗时必须与成功读一样可见。
                        var readMs = readClock.ElapsedMilliseconds;
                        vcpReadAttempts++;
                        vcpReadsMs += readMs;
                        DiagnosticLog.Write("WARN", "control.vcp.unreadable", $"stage=initial-vcp-read; code=0x{code:X2}; errorType={exception.GetType().Name}; message={exception.Message}; elapsedMs={readMs}");
                        readErrors[code] = exception.Message;
                    }
                }

                foreach (var code in DiscreteCodes)
                {
                    if (!features.TryGetValue(code, out _)) continue;
                    var readClock = Stopwatch.StartNew();
                    try
                    {
                        var value = await _backend.ReadVcpAsync(monitor.Id, code);
                        var readMs = readClock.ElapsedMilliseconds;
                        vcpReadAttempts++;
                        vcpReadsMs += readMs;
                        DiagnosticLog.Write("INFO", "control.vcp.readable", $"code=0x{code:X2} current={value.Current} maximum={value.Maximum}; elapsedMs={readMs}");
                        values[code] = value;
                    }
                    catch (Exception exception)
                    {
                        // 与连续通道一致：失败的读也计入尝试次数与耗时。
                        var readMs = readClock.ElapsedMilliseconds;
                        vcpReadAttempts++;
                        vcpReadsMs += readMs;
                        DiagnosticLog.Write("WARN", "control.vcp.unreadable", $"stage=initial-vcp-read; code=0x{code:X2}; errorType={exception.GetType().Name}; message={exception.Message}; elapsedMs={readMs}");
                        readErrors[code] = exception.Message;
                    }
                }

                BuildControlsFromValues(monitor, features, values, readErrors, continuous, discrete);
                // 只缓存完整读取：任一广告码失败都说明快照不完整，不能替代硬件读取。
                if (readErrors.Count > 0)
                {
                    DiagnosticLog.Write("WARN", "control.vcp.snapshot.skip",
                        $"monitor={monitor.Id.Value}; reason=partial-read; failedCodeCount={readErrors.Count}; failedCodes={string.Join(",", readErrors.Keys.Select(code => $"0x{code:X2}"))}");
                    StoreCurveVcpSnapshot(monitor.Id, snapshotGeneration, capabilities, values);
                }
                else if (values.Count > 0)
                {
                    // generation 不匹配（读取期间发生写入/扫描作废）时返回 false，快照被丢弃。
                    if (!StoreVcpSnapshot(monitor.Id, snapshotGeneration, capabilities, values))
                    {
                        DiagnosticLog.Write("WARN", "control.vcp.snapshot.skip",
                            $"monitor={monitor.Id.Value}; reason=invalidated-during-read");
                    }
                }
                else
                {
                    // 有效能力列表但没有候选 VCP 值，也足以判定当前曲线通道的能力状态。
                    StoreCurveVcpSnapshot(monitor.Id, snapshotGeneration, capabilities, values);
                }
            }
        }
        finally
        {
            gate.Release();
            // 前台租约不在这里释放：它由外层选择包装/扫描的 using 声明持有，
            // 这样 flush 抛异常或提前返回时计数也不会卡住。
            DiagnosticLog.Write("INFO", "control.capabilities.timing",
                $"monitor={monitor.Id.Value}; gateWaitMs={gateWaitMs}; capabilitiesMs={capabilitiesMs}; vcpReadAttempts={vcpReadAttempts}; vcpReadsMs={vcpReadsMs}; cacheSource={cacheSource}; stageTotalMs={stageClock.ElapsedMilliseconds}");
        }

        if (loadVersion != Volatile.Read(ref _loadVersion) || SelectedMonitor?.Id != monitor.Id)
        {
            return;
        }

        // 能力字符串已经在手，用它补齐型号不需要再做一次 DDC/CI 事务；已有的真实
        // Windows/EDID 型号优先，占位符（Generic PnP Monitor）不会覆盖 DDC 型号。
        // 放在提前返回之前，能力列表为空但响应里带 model(...) 时同样能命名。
        ApplyCapabilityModel(monitor, capabilities.RawCapabilities);

        if (capabilityListEmpty && ContinuousControls.Any(control => control.MonitorId == monitor.Id))
        {
            DiagnosticLog.Write("WARN", "control.capabilities.empty_preserved",
                $"monitor={monitor.Id.Value}; preservedContinuousControls={ContinuousControls.Count}; preservedDiscreteControls={DiscreteControls.Count}");
            StatusText = $"{monitor.Name} 本次未返回 DDC/CI 能力列表，保留上次读取的数据。请稍后重新扫描。";
            return;
        }

        ClearControls();
        foreach (var control in continuous) ContinuousControls.Add(control);
        foreach (var control in discrete) DiscreteControls.Add(control);
        RefreshControlPageState();
        StatusText = string.IsNullOrWhiteSpace(capabilities.RawCapabilities)
            ? $"{monitor.Name} 本次未能读取 DDC/CI 能力列表，曲线保持暂停；请稍后重新扫描。"
            : $"已读取 {monitor.Name} 的显示器能力。";

        // 在控制列表填充后载入曲线页，使用本次 MonitorCapabilities 与当前 VCP 控件读值。
        // capabilities 为空且无旧控件时，曲线范围会被标记为 unsupported（能力未知）。
        var curvesClock = Stopwatch.StartNew();
        await LoadCurvePageAsync(monitor, capabilities, loadVersion);
        DiagnosticLog.Write("INFO", "control.curves.initialize.timing",
            $"monitor={monitor.Id.Value}; elapsedMs={curvesClock.ElapsedMilliseconds}");

        // 选中显示器的 DDC/控制加载已完成：为其余已发现的显示器排队后台预取（不阻塞、不更新绑定控件）。
        StartPrefetch();
    }

    /// <summary>
    /// Fills the model from the DDC/CI capability response when Windows/EDID could not name the
    /// monitor, and refreshes the picker entry in place. The descriptor is replaced (records are
    /// immutable) but the monitor is not reloaded: the selected item is updated through the
    /// backing field, so no second capability read is started.
    /// </summary>
    private void ApplyCapabilityModel(MonitorDescriptor monitor, string? rawCapabilities)
    {
        if (MonitorModelName.Resolve(monitor.Model) is not null) return;
        if (!MonitorCapabilityModel.TryRead(rawCapabilities, out var capabilityModel)) return;

        var resolved = MonitorModelName.Resolve(capabilityModel);
        if (resolved is null) return;

        var updated = monitor with { Model = resolved };
        DiagnosticLog.Write("INFO", "monitor.model.resolved", $"monitor={monitor.Id.Value}; source=ddc-capabilities; model={resolved}");
        ReplaceMonitorDescriptor(updated);
        RebuildAndPublishSnapshot();
    }

    /// <summary>
    /// Swaps a descriptor in the picker collection without reloading the monitor. The selected
    /// item is written to the backing field first, so a selection change caused by the collection
    /// update is a no-op; the internal-selection guard absorbs any re-entrant setter call.
    /// </summary>
    private void ReplaceMonitorDescriptor(MonitorDescriptor updated)
    {
        var index = IndexOfMonitor(updated.Id);
        if (index < 0 || Monitors[index].Model == updated.Model) return;

        var wasSelected = SelectedMonitor?.Id == updated.Id;
        _settingSelectionInternally = true;
        try
        {
            if (wasSelected) _selectedMonitor = updated;
            Monitors[index] = updated;
        }
        finally
        {
            _settingSelectionInternally = false;
        }

        if (!wasSelected) return;

        // The collection change may have cleared the ComboBox selection; restore it in place.
        if (!ReferenceEquals(_selectedMonitor, updated)) _selectedMonitor = updated;
        OnPropertyChanged(nameof(SelectedMonitor));
    }

    private int IndexOfMonitor(MonitorId id)
    {
        for (var index = 0; index < Monitors.Count; index++)
        {
            if (Monitors[index].Id == id) return index;
        }

        return -1;
    }

    /// <summary>Refreshes current picker entries from the newest discovered metadata without changing IDs.</summary>
    private void MergeDiscoveredMonitors(IReadOnlyList<MonitorDescriptor> discovered)
    {
        foreach (var monitor in discovered)
        {
            var index = IndexOfMonitor(monitor.Id);
            if (index < 0)
            {
                Monitors.Add(monitor);
                continue;
            }

            var existing = Monitors[index];
            if (existing.Model != monitor.Model || existing.Name != monitor.Name)
            {
                DiagnosticLog.Write("INFO", "monitor.descriptor.refreshed",
                    $"display={monitor.ConnectionDescription ?? "<unknown>"}; oldModel={existing.Model ?? "<none>"}; newModel={monitor.Model ?? "<none>"}; oldDescription={existing.Name}; newDescription={monitor.Name}");
            }

            if (!ReferenceEquals(existing, monitor)) Monitors[index] = monitor;
        }
    }

    private async Task LoadRefreshRateModesAsync(MonitorDescriptor monitor, long loadVersion)
    {
        // Guard BEFORE clearing: a superseded invocation must not wipe the winning
        // selection's already-populated modes (rapid A->B->C switches).
        if (loadVersion != Volatile.Read(ref _loadVersion) || SelectedMonitor?.Id != monitor.Id) return;
        var stageClock = Stopwatch.StartNew();
        ClearRefreshRateModes();
        if (_displaySettingsBackend is null)
        {
            RefreshControlPageState();
            return;
        }

        IsLoadingRefreshRates = true;
        RefreshRateError = null;
        RefreshRateStatusText = "正在读取可用刷新率…";
        // -1 表示该阶段未执行（能力不支持 HDR/模式枚举、被更新的加载取代）；capabilitiesMs 抛异常时也会写入。
        var capabilitiesMs = -1L;
        var hdrStateMs = -1L;
        var modesMs = -1L;
        var modeCount = 0;
        try
        {
            var capabilitiesClock = Stopwatch.StartNew();
            PlatformDisplayCapabilities capabilities;
            try
            {
                capabilities = await _displaySettingsBackend.GetCapabilitiesAsync(monitor.Id);
            }
            catch (Exception exception)
            {
                // 与 DDC/CI 能力查询一致：抛异常时先记录耗时再原样抛出，timing 行不再是 -1。
                capabilitiesMs = capabilitiesClock.ElapsedMilliseconds;
                DiagnosticLog.Write("WARN", "display.refresh-rate.capabilities_failed",
                    $"monitor={monitor.Id.Value}; elapsedMs={capabilitiesMs}; errorType={exception.GetType().Name}; message={exception.Message}");
                throw;
            }
            capabilitiesMs = capabilitiesClock.ElapsedMilliseconds;
            if (loadVersion != Volatile.Read(ref _loadVersion) || SelectedMonitor?.Id != monitor.Id) return;

            CanSetRefreshRate = capabilities.SetRefreshRate == CapabilityAvailability.Supported;
            CanSetResolution = capabilities.SetResolution == CapabilityAvailability.Supported;
            IsHdrSupported = capabilities.ReadHdr == CapabilityAvailability.Supported &&
                             capabilities.SetHdr == CapabilityAvailability.Supported;
            if (IsHdrSupported)
            {
                var hdrClock = Stopwatch.StartNew();
                var hdrState = await _displaySettingsBackend.GetHdrStateAsync(monitor.Id);
                hdrStateMs = hdrClock.ElapsedMilliseconds;
                IsHdrSupported = hdrState.IsSupported;
                AdoptHdrEnabled(hdrState.IsEnabled);
                HdrStatus = IsHdrSupported ? (IsHdrEnabled ? "HDR 已开启。" : "HDR 已关闭。") : "当前显示器不支持 HDR。";
            }
            else HdrStatus = "当前显示器或连接路径不支持 HDR 控制。";
            RefreshControlPageState();
            if (capabilities.EnumerateDisplayModes != CapabilityAvailability.Supported)
            {
                RefreshRateStatusText = capabilities.EnumerateDisplayModes == CapabilityAvailability.Unsupported
                    ? "当前显示器或平台不支持查询显示模式。"
                    : "当前无法查询显示模式。";
                ResolutionStatusText = RefreshRateStatusText;
                RefreshControlPageState();
                return;
            }

            var modesClock = Stopwatch.StartNew();
            var modes = await _displaySettingsBackend.GetAvailableModesAsync(monitor.Id);
            modesMs = modesClock.ElapsedMilliseconds;
            if (loadVersion != Volatile.Read(ref _loadVersion) || SelectedMonitor?.Id != monitor.Id) return;

            var currentMode = modes.FirstOrDefault(mode => mode.IsCurrent);
            var compatibleModes = currentMode is null
                ? modes
                : modes.Where(mode => mode.BitsPerPixel == currentMode.BitsPerPixel &&
                                      mode.ScanLineOrdering == currentMode.ScanLineOrdering &&
                                      mode.Orientation == currentMode.Orientation);
            var uniqueModes = compatibleModes
                .GroupBy(mode => (
                    mode.Width,
                    mode.Height,
                    mode.RefreshRateNumerator,
                    mode.RefreshRateDenominator,
                    mode.BitsPerPixel))
                .Select(group => group
                    .OrderByDescending(mode => mode.IsCurrent)
                    .ThenBy(mode => mode.ScanLineOrdering == 0 ? 0 : 1)
                    .First())
                .OrderByDescending(mode => mode.IsCurrent)
                .ThenBy(mode => mode.RefreshRateNumerator / (double)Math.Max(1, mode.RefreshRateDenominator))
                .ThenBy(mode => mode.Width)
                .ThenBy(mode => mode.Height);

            var allModes = uniqueModes.ToArray();
            modeCount = allModes.Length;
            _availableDisplayModes = allModes;
            _availableDisplayModesMonitorId = monitor.Id.Value;
            if (SelectedProfile is not null || IsEditingProfile)
            {
                RebuildProfileSettingItems(SelectedProfile);
                NotifyProfilesPageDerivedState();
            }
            // The rebuild derives both bound lists and their selections from the stored modes.
            RefreshControlPageState();
            RefreshRateStatusText = CanSetRefreshRate
                ? "选择分辨率后显示该分辨率支持的刷新率。选择后可先试用 15 秒。"
                : "当前平台可读取刷新率，但不支持修改。";
            ResolutionStatusText = CanSetResolution
                ? "系统支持的分辨率按从高到低排列。"
                : "当前平台不支持修改分辨率。";
            RefreshControlPageState();
        }
        catch (Exception exception)
        {
            if (loadVersion == Volatile.Read(ref _loadVersion) && SelectedMonitor?.Id == monitor.Id)
            {
                CanSetRefreshRate = false;
                CanSetResolution = false;
                RefreshRateError = exception.Message;
                ResolutionError = exception.Message;
                RefreshRateStatusText = "读取刷新率失败。";
                ResolutionStatusText = "读取分辨率失败。";
                RefreshControlPageState();
            }
        }
        finally
        {
            if (loadVersion == Volatile.Read(ref _loadVersion) && SelectedMonitor?.Id == monitor.Id)
            {
                IsLoadingRefreshRates = false;
            }

            DiagnosticLog.Write("INFO", "display.refresh-rate.timing",
                $"monitor={monitor.Id.Value}; capabilitiesMs={capabilitiesMs}; hdrStateMs={hdrStateMs}; modesMs={modesMs}; modeCount={modeCount}; totalMs={stageClock.ElapsedMilliseconds}");
        }
    }

}
