using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Runtime.Versioning;
using System.Diagnostics;
using MonitorControl.Core.Abstractions;
using MonitorControl.Core.Models;
using MonitorControl.Core.Services;

namespace MonitorControl.Platform.Windows;

[SupportedOSPlatform("windows")]
public sealed class WindowsDisplayColorProfileService : IDisplayColorProfileService
{
    private const uint QdcOnlyActivePaths = 0x00000002;
    private const int ScopeSystemWide = 0;
    private const int ScopeCurrentUser = 1;
    private const int ProfileTypeIcc = 0;
    // CPST_STANDARD_DISPLAY_COLOR_MODE: the SDR display-default subtype. Passing CPST_NONE (0)
    // here made Windows accept set-default calls yet silently not apply them on some displays
    // (field-observed on a secondary-source Dell panel: success codes, empty readback).
    // HDR/advanced-color displays need CPST_EXTENDED_DISPLAY_COLOR_MODE (8) — not handled yet;
    // RGB apply is refused under HDR anyway, plain ICC apply on HDR panels may not stick.
    private const int ProfileSubtypeStandardDisplayColorMode = 7;
    private const int CapabilityVideoCardGammaTable = 1;
    private const int CapabilityMicrosoftHardwareColorV2 = 2;
    private readonly SemaphoreSlim _gate = new(1, 1);
    // Keyed by the resolved display path (adapter+source), not the GDI name: cloned outputs
    // sharing one GDI name must not share a saved gamma ramp.
    private readonly Dictionary<TargetDisplay, ushort[]> _rgbPreviewOriginalRamps = new();
    private readonly ColorProfileBackupStore _backupStore;

    public WindowsDisplayColorProfileService(string? backupPath = null) =>
        _backupStore = backupPath is not null
            ? new ColorProfileBackupStore(backupPath)
            : ColorProfileBackupStore.CreateDefault();

    public bool IsSupported => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348);

    public Task<IReadOnlyList<DisplayColorProfile>> GetProfilesAsync(DisplayColorTarget displayTarget, CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<DisplayColorProfile>>(() =>
        {
            EnsureSupported();
            cancellationToken.ThrowIfCancellationRequested();
            var target = ResolveTarget(displayTarget);
            var scope = Native.ColorProfileGetDisplayUserScope(target.AdapterId, target.SourceId, out var currentScope);
            EnsureHResult(scope, "Could not determine the active color-profile scope");
            var active = GetActivePath(target, currentScope);
            // Folder-only listing: the dropdown shows exactly this monitor's own folder
            // (GeneratedProfiles/{identityHash16}). WCS association enumeration is not used
            // as a listing source anymore — on some displays it stays empty no matter what
            // was associated (observed: secondary-source Dell panel), while the local
            // copies are always there. External imports are copied into the folder first
            // (see ImportProfileAsync), so imported profiles appear here too. The active
            // profile is marked by readback; stock system profiles outside the folder are
            // not listed (import them to bring them into the folder).
            var identityHash16 = MonitorColorIdentity.Hash16(displayTarget.Id);
            var localDirectory = GetLocalGeneratedDirectory(displayTarget.Id);
            List<DisplayColorProfile> profiles;
            try
            {
                profiles = MergeLocalGeneratedProfiles(new List<DisplayColorProfile>(), active, localDirectory, null, identityHash16);
            }
            catch (Exception ex)
            {
                Trace.TraceWarning($"display.icc.profiles.local-merge-failed display={displayTarget.DisplayName} error={ex.Message}");
                profiles = new List<DisplayColorProfile>();
            }
            Trace.TraceInformation($"display.icc.profiles.enumerated display={displayTarget.DisplayName} scope={currentScope} count={profiles.Count} active={active ?? "<none>"} paths={string.Join("|", profiles.Select(profile => profile.Path))}");
            return profiles.OrderByDescending(profile => profile.IsDefault).ThenBy(profile => profile.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        }, cancellationToken);

    public Task<string?> GetActiveProfilePathAsync(DisplayColorTarget displayTarget, CancellationToken cancellationToken = default) =>
        Task.Run<string?>(() =>
        {
            EnsureSupported(); cancellationToken.ThrowIfCancellationRequested();
            var target = ResolveTarget(displayTarget);
            var result = Native.ColorProfileGetDisplayUserScope(target.AdapterId, target.SourceId, out var scope);
            EnsureHResult(result, "Could not determine the active color-profile scope");
            return GetActivePath(target, scope);
        }, cancellationToken);

    public Task<DisplayColorPipelineCapabilities> GetPipelineCapabilitiesAsync(DisplayColorTarget displayTarget, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            EnsureSupported();
            cancellationToken.ThrowIfCancellationRequested();
            var target = ResolveTarget(displayTarget);
            var scopeResult = Native.ColorProfileGetDisplayUserScope(target.AdapterId, target.SourceId, out var scope);
            EnsureHResult(scopeResult, "Could not determine the color-profile scope for capability detection");

            var vcgt = new Native.DeviceVcgtCapabilities { Size = (uint)Marshal.SizeOf<Native.DeviceVcgtCapabilities>() };
            var vcgtResult = Native.ColorProfileGetDeviceCapabilities(scope, target.AdapterId, target.SourceId, CapabilityVideoCardGammaTable, ref vcgt);
            var mhc2 = new Native.DeviceMhc2Capabilities { Size = (uint)Marshal.SizeOf<Native.DeviceMhc2Capabilities>() };
            var mhc2Result = Native.ColorProfileGetDeviceCapabilities(scope, target.AdapterId, target.SourceId, CapabilityMicrosoftHardwareColorV2, ref mhc2);
            var calibrationStateRead = Native.WcsGetCalibrationManagementState(out var calibrationManagementEnabled);
            var calibrationManagementError = calibrationStateRead ? 0 : Marshal.GetLastWin32Error();

            var capabilities = new DisplayColorPipelineCapabilities(
                scope,
                vcgtResult >= 0,
                vcgtResult >= 0 && vcgt.SupportsVcgt != 0,
                vcgtResult,
                mhc2Result >= 0,
                mhc2Result >= 0 && mhc2.SupportsMhc2 != 0,
                mhc2.RegammaLutEntryCount,
                mhc2.CscXyzMatrixRows,
                mhc2.CscXyzMatrixColumns,
                mhc2Result,
                calibrationStateRead,
                calibrationStateRead && calibrationManagementEnabled,
                calibrationManagementError);
            Trace.TraceInformation($"display.icc.pipeline.capabilities display={displayTarget.DisplayName} scope={scope} adapter={target.AdapterId.HighPart:X8}:{target.AdapterId.LowPart:X8} source={target.SourceId} vcgtHResult=0x{vcgtResult:X8} supportsVcgt={capabilities.SupportsVcgt} mhc2HResult=0x{mhc2Result:X8} supportsMhc2={capabilities.SupportsMhc2} lutEntries={mhc2.RegammaLutEntryCount} csc={mhc2.CscXyzMatrixRows}x{mhc2.CscXyzMatrixColumns} calibrationStateRead={calibrationStateRead} calibrationManagementEnabled={capabilities.IsCalibrationManagementEnabled} calibrationWin32Error={calibrationManagementError}");
            return capabilities;
        }, cancellationToken);

    public async Task<string> ImportProfileAsync(DisplayColorTarget displayTarget, string sourcePath, CancellationToken cancellationToken = default)
    {
        EnsureSupported();
        if (!File.Exists(sourcePath)) throw new FileNotFoundException("ICC/ICM profile file was not found.", sourcePath);
        var extension = Path.GetExtension(sourcePath);
        if (!extension.Equals(".icc", StringComparison.OrdinalIgnoreCase) && !extension.Equals(".icm", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Choose a file with an .icc or .icm extension.");
        // A generated profile belonging to another monitor must not even be installed for
        // this display through the import path (user-imported plain ICCs stay allowed).
        EnsureGeneratedProfileOrigin(sourcePath, displayTarget);

        // Do not derive the COLOR directory from the Windows System directory: Windows
        // owns this location and exposes it through GetColorDirectoryW.
        var systemColorDirectory = GetColorDirectory();
        var installedPath = Path.Combine(systemColorDirectory, Path.GetFileName(sourcePath));
        if (!PathsEqual(Path.GetFullPath(sourcePath), Path.GetFullPath(installedPath)))
        {
            if (!Native.InstallColorProfile(IntPtr.Zero, Path.GetFullPath(sourcePath)))
            {
                var error = Marshal.GetLastWin32Error();
                if (error == 5) throw new UnauthorizedAccessException("Installing an ICC profile requires administrator permission. Run Monitor Control as administrator, then retry.");
                throw new InvalidOperationException($"Windows could not install the ICC profile (Win32 error {error}).");
            }
        }
        if (!File.Exists(installedPath))
            throw new FileNotFoundException($"Windows reported the profile as installed, but the expected installed file was not found: {installedPath}", installedPath);

        var target = ResolveTarget(displayTarget);
        var result = Native.ColorProfileGetDisplayUserScope(target.AdapterId, target.SourceId, out var scope);
        EnsureHResult(result, "Could not determine the active color-profile scope");

        // Folder-first import: copy the installed file into this monitor's own folder — the
        // listing source — so the profile is visible/selectable here regardless of whether
        // Windows association listing ever shows it on this display.
        var localCopyPath = CopyProfileToLocalFolder(installedPath, GetLocalGeneratedDirectory(displayTarget.Id));
        Trace.TraceInformation($"display.icc.import.local-copy display={displayTarget.DisplayName} scope={scope} installed={installedPath} local={localCopyPath}");

        Trace.TraceInformation($"display.icc.import.association.started display={displayTarget.DisplayName} scope={scope} adapter={target.AdapterId.HighPart:X8}:{target.AdapterId.LowPart:X8} source={target.SourceId} profile={installedPath}");
        result = Native.ColorProfileAddDisplayAssociation(scope, installedPath, target.AdapterId, target.SourceId, false, false);
        Trace.TraceInformation($"display.icc.import.association.returned display={displayTarget.DisplayName} hresult=0x{result:X8} profile={installedPath}");
        EnsureHResult(result, "Windows installed the profile but could not associate it with this display");
        return localCopyPath;
    }

    public async Task<string> GetDefaultRgbProfileFileNameAsync(DisplayColorTarget displayTarget, RgbGainAdjustment gains, CancellationToken cancellationToken = default)
    {
        EnsureSupported();
        gains.Validate();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var target = ResolveTarget(displayTarget);
            var scopeResult = Native.ColorProfileGetDisplayUserScope(target.AdapterId, target.SourceId, out var scope);
            EnsureHResult(scopeResult, "Could not determine the active color-profile scope");
            // No active profile (empty association list) is not fatal: the system sRGB
            // profile becomes the derivation base (see SelectRgbBaseProfile).
            var activePath = GetActivePath(target, scope);
            var backups = await LoadBackupsAsync(cancellationToken).ConfigureAwait(false);
            var backupOriginalPath = backups.TryGetValue(displayTarget.Id.Value, out var backup) ? backup.OriginalProfilePath : null;
            var sourcePath = SelectRgbBaseProfile(
                backupOriginalPath,
                activePath,
                backupOriginalPath is null && activePath is null ? ResolveFallbackBaseProfilePath(displayTarget) : null);
            if (!File.Exists(sourcePath)) throw new FileNotFoundException("The original ICC profile used as the RGB-adjustment base is unavailable.", sourcePath);
            // The base must not be another monitor's generated file: deriving from it would
            // compound its baked-in gains into this monitor's new profile under our own stamp.
            // A legacy (v1, unprovenanced) file that IS this display's current active profile
            // is allowed as the base — it is the user's current state, explicitly adjusted.
            EnsureBaseProfileOrigin(sourcePath, activePath ?? string.Empty, displayTarget);
            var contentHash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(sourcePath, cancellationToken).ConfigureAwait(false))).ToLowerInvariant();
            return GeneratedRgbProfileFileName.DefaultName(MonitorColorIdentity.Hash16(displayTarget.Id), contentHash, gains);
        }
        finally { _gate.Release(); }
    }

    public Task PreviewRgbAdjustmentAsync(DisplayColorTarget displayTarget, RgbGainAdjustment gains, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            EnsureSupported();
            gains.Validate();
            _gate.Wait(cancellationToken);
            try
            {
                var target = ResolveTarget(displayTarget);
                if (gains == RgbGainAdjustment.Neutral)
                {
                    RestoreRgbPreviewCore(displayTarget.DisplayName, target);
                    return;
                }

                var displayDc = Native.CreateDisplayDc("DISPLAY", displayTarget.DisplayName, null, IntPtr.Zero);
                if (displayDc == IntPtr.Zero)
                    throw new InvalidOperationException($"Windows could not open display '{displayTarget.DisplayName}' for temporary gamma preview (Win32 error {Marshal.GetLastWin32Error()}).");
                try
                {
                    if (!_rgbPreviewOriginalRamps.TryGetValue(target, out var originalRamp))
                    {
                        originalRamp = new ushort[3 * 256];
                        if (!Native.GetDeviceGammaRamp(displayDc, originalRamp))
                            throw new PlatformNotSupportedException("The display driver does not expose a readable gamma ramp; temporary RGB preview is unavailable.");
                        _rgbPreviewOriginalRamps[target] = originalRamp;
                    }

                    var previewRamp = new ushort[3 * 256];
                    var gainPercent = new[] { gains.RedPercent, gains.GreenPercent, gains.BluePercent };
                    for (var channel = 0; channel < 3; channel++)
                    {
                        for (var sample = 0; sample < 256; sample++)
                        {
                            var index = channel * 256 + sample;
                            previewRamp[index] = checked((ushort)Math.Clamp(
                                Math.Round(originalRamp[index] * gainPercent[channel] / 100.0, MidpointRounding.AwayFromZero),
                                0,
                                ushort.MaxValue));
                        }
                    }

                    if (!Native.SetDeviceGammaRamp(displayDc, previewRamp))
                    {
                        RestoreRgbPreviewCore(displayTarget.DisplayName, target, displayDc);
                        throw new PlatformNotSupportedException($"The display driver rejected temporary gamma preview (Win32 error {Marshal.GetLastWin32Error()}).");
                    }
                    var actualRamp = new ushort[3 * 256];
                    if (!Native.GetDeviceGammaRamp(displayDc, actualRamp) || !actualRamp.SequenceEqual(previewRamp))
                    {
                        RestoreRgbPreviewCore(displayTarget.DisplayName, target, displayDc);
                        throw new InvalidOperationException("Windows reported the gamma preview request, but readback did not match. The driver may have silently ignored it.");
                    }
                    Trace.TraceInformation($"display.icc.rgb.preview.applied display={displayTarget.DisplayName} red={gains.RedPercent} green={gains.GreenPercent} blue={gains.BluePercent} readback=true");
                }
                finally { Native.DeleteDeviceDc(displayDc); }
            }
            finally { _gate.Release(); }
        }, cancellationToken);

    public Task RestoreRgbPreviewAsync(DisplayColorTarget displayTarget, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            EnsureSupported();
            _gate.Wait(cancellationToken);
            try { RestoreRgbPreviewCore(displayTarget.DisplayName, ResolveTarget(displayTarget)); }
            finally { _gate.Release(); }
        }, cancellationToken);

    private void RestoreRgbPreviewCore(string displayName, TargetDisplay resolvedTarget, IntPtr existingDisplayDc = default)
    {
        if (!_rgbPreviewOriginalRamps.TryGetValue(resolvedTarget, out var originalRamp)) return;
        var displayDc = existingDisplayDc;
        var ownsDisplayDc = displayDc == IntPtr.Zero;
        if (ownsDisplayDc) displayDc = Native.CreateDisplayDc("DISPLAY", displayName, null, IntPtr.Zero);
        if (displayDc == IntPtr.Zero)
            throw new InvalidOperationException($"Windows could not open display '{displayName}' to restore its original gamma ramp.");
        try
        {
            if (!Native.SetDeviceGammaRamp(displayDc, originalRamp))
                throw new InvalidOperationException($"Windows could not restore the original gamma ramp for '{displayName}' (Win32 error {Marshal.GetLastWin32Error()}).");
            var actualRamp = new ushort[3 * 256];
            if (!Native.GetDeviceGammaRamp(displayDc, actualRamp) || !actualRamp.SequenceEqual(originalRamp))
                throw new InvalidOperationException($"Gamma ramp restoration for '{displayName}' could not be verified.");
            _rgbPreviewOriginalRamps.Remove(resolvedTarget);
            Trace.TraceInformation($"display.icc.rgb.preview.restored display={displayName} readback=true");
        }
        finally
        {
            if (ownsDisplayDc) Native.DeleteDeviceDc(displayDc);
        }
    }

    public async Task<string> ApplyRgbAdjustmentAsync(DisplayColorTarget displayTarget, RgbGainAdjustment gains, string? profileFileName = null, CancellationToken cancellationToken = default)
    {
        EnsureSupported();
        gains.Validate();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var target = ResolveTarget(displayTarget);
            var scopeResult = Native.ColorProfileGetDisplayUserScope(target.AdapterId, target.SourceId, out var scope);
            EnsureHResult(scopeResult, "Could not determine the active color-profile scope");
            // A display with no associated ICC profile at all (empty WCS list, no default)
            // has no active base: fall back to the system sRGB profile as the derivation
            // base instead of failing before the save dialog can even appear.
            var previousActivePath = GetActivePath(target, scope);
            var availableBefore = await GetProfilesAsync(displayTarget, cancellationToken).ConfigureAwait(false);
            var backups = await LoadBackupsAsync(cancellationToken).ConfigureAwait(false);
            var hadBackup = backups.TryGetValue(displayTarget.Id.Value, out var savedBackup);
            var backupOriginalPath = hadBackup ? savedBackup!.OriginalProfilePath : null;
            var sourceProfilePath = SelectRgbBaseProfile(
                backupOriginalPath,
                previousActivePath,
                backupOriginalPath is null && previousActivePath is null ? ResolveFallbackBaseProfilePath(displayTarget) : null);
            if (!File.Exists(sourceProfilePath))
                throw new FileNotFoundException("The original ICC profile used as the RGB-adjustment base is no longer available.", sourceProfilePath);
            // Same provenance gate as GetDefaultRgbProfileFileNameAsync: never derive this
            // monitor's profile from another monitor's generated file (legacy current-active
            // base excepted, see EnsureBaseProfileOrigin).
            EnsureBaseProfileOrigin(sourceProfilePath, previousActivePath ?? string.Empty, displayTarget);
            Trace.TraceInformation($"display.icc.apply.target display={displayTarget.DisplayName} monitor={displayTarget.Id.Value} scope={scope} targetAdapter={FormatLuid(target.AdapterId)} sourceAdapter={FormatLuid(target.SourceAdapterId)} sourceId={target.SourceId} previousActive={previousActivePath ?? "<none>"} base={sourceProfilePath} hadBackup={hadBackup}");

            var contentHash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(sourceProfilePath, cancellationToken).ConfigureAwait(false))).ToLowerInvariant();
            var identityHash16 = MonitorColorIdentity.Hash16(displayTarget.Id);
            var generatedName = GeneratedRgbProfileFileName.NormalizeCustom(
                profileFileName ?? GeneratedRgbProfileFileName.DefaultName(identityHash16, contentHash, gains),
                identityHash16);
            var generatedDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MonitorControl", "GeneratedProfiles", identityHash16);
            var generatedPath = Path.Combine(generatedDirectory, generatedName);
            IccRgbGainProfileWriter.Create(sourceProfilePath, generatedPath, gains, displayTarget.Id);
            var installedPath = Path.Combine(GetColorDirectory(), generatedName);
            if (File.Exists(installedPath))
            {
                var generatedHash = SHA256.HashData(await File.ReadAllBytesAsync(generatedPath, cancellationToken).ConfigureAwait(false));
                var installedHash = SHA256.HashData(await File.ReadAllBytesAsync(installedPath, cancellationToken).ConfigureAwait(false));
                if (!CryptographicOperations.FixedTimeEquals(generatedHash, installedHash))
                    throw new IOException($"A different color profile already uses the file name '{generatedName}'. Choose another name.");
            }
            else if (!Native.InstallColorProfile(IntPtr.Zero, generatedPath))
            {
                var error = Marshal.GetLastWin32Error();
                if (error == 5) throw new UnauthorizedAccessException("Installing the generated RGB profile requires administrator permission.");
                throw new InvalidOperationException($"Windows could not install the generated RGB profile (Win32 error {error}).");
            }
            if (!File.Exists(installedPath))
                throw new FileNotFoundException("Windows did not create the installed RGB profile file.", installedPath);

            var available = availableBefore;
            var isAssociated = available.Any(profile => PathsEqual(profile.Path, installedPath));
            Trace.TraceInformation($"display.icc.apply.association.before display={displayTarget.DisplayName} scope={scope} isAssociated={isAssociated} listed={available.Count}");
            if (!isAssociated)
            {
                Trace.TraceInformation($"display.icc.apply.association.attempt display={displayTarget.DisplayName} scope={scope} adapter={FormatLuid(target.AdapterId)} sourceId={target.SourceId} profile={installedPath}");
                var associationResult = Native.ColorProfileAddDisplayAssociation(scope, installedPath, target.AdapterId, target.SourceId, false, false);
                Trace.TraceInformation($"display.icc.apply.association.returned display={displayTarget.DisplayName} hresult=0x{associationResult:X8}");
                EnsureHResult(associationResult, "Windows installed the generated RGB profile but could not associate it with this display");
                var verifiedProfiles = await GetProfilesAsync(displayTarget, cancellationToken).ConfigureAwait(false);
                if (!verifiedProfiles.Any(profile => PathsEqual(profile.Path, installedPath)) &&
                    (target.SourceAdapterId.LowPart != target.AdapterId.LowPart || target.SourceAdapterId.HighPart != target.AdapterId.HighPart))
                {
                    // Some displays accept the association call under the target adapter but
                    // never list it there (observed on a secondary-source Dell panel); retry
                    // once under the source adapter before giving up on listing.
                    Trace.TraceInformation($"display.icc.apply.association.retry display={displayTarget.DisplayName} scope={scope} adapter={FormatLuid(target.SourceAdapterId)} sourceId={target.SourceId} profile={installedPath}");
                    var retryResult = Native.ColorProfileAddDisplayAssociation(scope, installedPath, target.SourceAdapterId, target.SourceId, false, false);
                    Trace.TraceInformation($"display.icc.apply.association.retry-returned display={displayTarget.DisplayName} hresult=0x{retryResult:X8}");
                    EnsureHResult(retryResult, "Windows installed the generated RGB profile but could not associate it with this display");
                    verifiedProfiles = await GetProfilesAsync(displayTarget, cancellationToken).ConfigureAwait(false);
                }
                if (!verifiedProfiles.Any(profile => PathsEqual(profile.Path, installedPath)))
                {
                    // Listing is not the success criterion — the set-default readback below is.
                    // Some displays never list freshly associated profiles yet accept them as
                    // default; proceed and let readback decide (rollback covers failure).
                    Trace.TraceWarning($"display.icc.rgb.apply.association.unlisted display={displayTarget.DisplayName} profile={installedPath}; proceeding to set-default readback verification");
                }
            }

            var rampBefore = TryReadCurrentGammaRamp(displayTarget.DisplayName);
            Trace.TraceInformation($"display.icc.apply.ramp.before display={displayTarget.DisplayName} {SummarizeRamp(rampBefore)}");

            var addedBackup = false;
            var defaultChangeAttempted = false;
            try
            {
                if (!hadBackup)
                {
                    // Record the base actually used (previous active, or the system sRGB
                    // fallback when the display had no active profile) so repeat applies
                    // derive from the same clean base instead of compounding gains.
                    backups[displayTarget.Id.Value] = new ColorProfileBackup(scope, sourceProfilePath, availableBefore.Select(profile => profile.Path).ToArray());
                    await SaveBackupsAsync(backups, cancellationToken).ConfigureAwait(false);
                    addedBackup = true;
                }

                defaultChangeAttempted = true;
                var applyResult = Native.ColorProfileSetDisplayDefaultAssociation(scope, installedPath, ProfileTypeIcc, ProfileSubtypeStandardDisplayColorMode, target.AdapterId, target.SourceId);
                Trace.TraceInformation($"display.icc.rgb.apply.default-returned display={displayTarget.DisplayName} hresult=0x{applyResult:X8} profile={installedPath}");
                EnsureHResult(applyResult, "Windows could not set the generated RGB profile as the display default");
                var actual = GetActivePath(target, scope);
                var rampAfter = TryReadCurrentGammaRamp(displayTarget.DisplayName);
                var expectedRamp = TryReadVcgtRamp(installedPath);
                TraceRampVerification("display.icc.rgb.apply", displayTarget.DisplayName, rampBefore, rampAfter, expectedRamp);
                if (!PathsEqual(actual, installedPath))
                    throw new InvalidOperationException($"Windows returned a different active profile after RGB apply. Expected '{installedPath}', actual '{actual}'.");
                EnsureVcgtLoaded("display.icc.rgb.apply", displayTarget.DisplayName, rampAfter, expectedRamp);

                Trace.TraceInformation($"display.icc.rgb.apply.completed display={displayTarget.DisplayName} scope={scope} base={sourceProfilePath} active={actual} red={gains.RedPercent} green={gains.GreenPercent} blue={gains.BluePercent}");
                return installedPath;
            }
            catch (Exception applyException)
            {
                if (!defaultChangeAttempted) throw;
                try
                {
                    // With no previous active profile there is no default to roll back to;
                    // the failed default-set leaves the display without a default, as before.
                    if (previousActivePath is not null)
                    {
                        var rollbackResult = Native.ColorProfileSetDisplayDefaultAssociation(scope, previousActivePath, ProfileTypeIcc, ProfileSubtypeStandardDisplayColorMode, target.AdapterId, target.SourceId);
                        EnsureHResult(rollbackResult, "Windows could not roll back the active profile after RGB apply failed");
                        var rolledBack = GetActivePath(target, scope);
                        if (!PathsEqual(rolledBack, previousActivePath))
                            throw new InvalidOperationException($"RGB apply failed and rollback readback did not match. Expected '{previousActivePath}', actual '{rolledBack}'.");
                    }
                    if (addedBackup)
                    {
                        backups.Remove(displayTarget.Id.Value);
                        await SaveBackupsAsync(backups, cancellationToken).ConfigureAwait(false);
                    }
                    Trace.TraceWarning($"display.icc.rgb.apply.rolled_back display={displayTarget.DisplayName} previous={previousActivePath ?? "<none>"} error={applyException.Message}");
                    throw;
                }
                catch (Exception rollbackException) when (!ReferenceEquals(rollbackException, applyException))
                {
                    throw new AggregateException("RGB profile apply failed and restoring the previous active profile also failed. Restore it manually via Windows Color Management.", applyException, rollbackException);
                }
            }
        }
        finally { _gate.Release(); }
    }

    public async Task ApplyProfileAsync(DisplayColorTarget displayTarget, string profilePath, CancellationToken cancellationToken = default)
    {
        EnsureSupported();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var target = ResolveTarget(displayTarget);
            var result = Native.ColorProfileGetDisplayUserScope(target.AdapterId, target.SourceId, out var scope);
            EnsureHResult(result, "Could not determine the active color-profile scope");
            var available = GetProfilesAsync(displayTarget, cancellationToken).GetAwaiter().GetResult();
            if (!available.Any(profile => PathsEqual(profile.Path, profilePath)))
                throw new InvalidOperationException("The selected profile is not associated with this display.");
            // Provenance beats association: a generated profile created for another monitor
            // stays unusable here even if Windows lists it for this display. Checked before
            // any backup is written, so a refused apply leaves no side effects.
            EnsureGeneratedProfileOrigin(profilePath, displayTarget);
            // The dropdown now lists local-folder copies; Windows default association works
            // on the installed copy in the COLOR directory, so resolve (and install if needed).
            var installedPath = ResolveInstalledPathForApply(profilePath, displayTarget);

            var previousActivePath = GetActivePath(target, scope)
                ?? throw new InvalidOperationException("Windows did not return the current display profile; refusing to apply without a recoverable previous profile.");

            var backups = await LoadBackupsAsync(cancellationToken).ConfigureAwait(false);
            var hadBackup = backups.ContainsKey(displayTarget.Id.Value);
            if (!hadBackup)
            {
                backups[displayTarget.Id.Value] = new ColorProfileBackup(scope, previousActivePath, available.Select(profile => profile.Path).ToArray());
                await SaveBackupsAsync(backups, cancellationToken).ConfigureAwait(false);
            }

            Trace.TraceInformation($"display.icc.apply.target display={displayTarget.DisplayName} monitor={displayTarget.Id.Value} scope={scope} targetAdapter={FormatLuid(target.AdapterId)} sourceAdapter={FormatLuid(target.SourceAdapterId)} sourceId={target.SourceId} previousActive={previousActivePath} profile={profilePath}");
            // Associate before set-default: on displays whose association list is not
            // observable (secondary-source Dell panel), set-default without a prior
            // association silently no-ops and readback keeps the old profile. The RGB
            // generation path already associates first; do the same here (best-effort:
            // log and continue into the set attempt either way).
            Trace.TraceInformation($"display.icc.apply.association.attempt display={displayTarget.DisplayName} scope={scope} adapter={FormatLuid(target.AdapterId)} sourceId={target.SourceId} profile={installedPath}");
            var associationResult = Native.ColorProfileAddDisplayAssociation(scope, installedPath, target.AdapterId, target.SourceId, false, false);
            Trace.TraceInformation($"display.icc.apply.association.returned display={displayTarget.DisplayName} hresult=0x{associationResult:X8} profile={installedPath}");
            if (associationResult < 0)
                Trace.TraceWarning($"display.icc.apply.association.failed display={displayTarget.DisplayName} hresult=0x{associationResult:X8}; proceeding to set-default attempt");
            var rampBefore = TryReadCurrentGammaRamp(displayTarget.DisplayName);
            Trace.TraceInformation($"display.icc.apply.ramp.before display={displayTarget.DisplayName} {SummarizeRamp(rampBefore)}");

            var defaultChangeAttempted = false;
            try
            {
                Trace.TraceInformation($"display.icc.apply.default.started display={displayTarget.DisplayName} scope={scope} profile={installedPath} previous={previousActivePath}");
                defaultChangeAttempted = true;
                result = Native.ColorProfileSetDisplayDefaultAssociation(scope, installedPath, ProfileTypeIcc, ProfileSubtypeStandardDisplayColorMode, target.AdapterId, target.SourceId);
                Trace.TraceInformation($"display.icc.apply.default.returned display={displayTarget.DisplayName} hresult=0x{result:X8} profile={installedPath}");
                EnsureHResult(result, "Windows could not set the selected display profile as the default");
                var actual = GetActivePath(target, scope);
                var rampAfter = TryReadCurrentGammaRamp(displayTarget.DisplayName);
                var expectedRamp = TryReadVcgtRamp(installedPath);
                TraceRampVerification("display.icc.apply", displayTarget.DisplayName, rampBefore, rampAfter, expectedRamp);
                if (!PathsEqual(actual, installedPath))
                    throw new InvalidOperationException($"Windows returned a different active profile after applying. Expected '{installedPath}', actual '{actual}'.");
                EnsureVcgtLoaded("display.icc.apply", displayTarget.DisplayName, rampAfter, expectedRamp);
                Trace.TraceInformation($"display.icc.apply.completed display={displayTarget.DisplayName} active={actual}");
            }
            catch (Exception applyException)
            {
                if (!defaultChangeAttempted) throw;
                try
                {
                    var rollbackResult = Native.ColorProfileSetDisplayDefaultAssociation(scope, previousActivePath, ProfileTypeIcc, ProfileSubtypeStandardDisplayColorMode, target.AdapterId, target.SourceId);
                    EnsureHResult(rollbackResult, "Windows could not restore the previous default profile after apply failed");
                    var restored = GetActivePath(target, scope);
                    if (!PathsEqual(restored, previousActivePath))
                        throw new InvalidOperationException($"Profile apply failed and rollback readback did not match. Expected '{previousActivePath}', actual '{restored}'.");
                    if (!hadBackup)
                    {
                        backups.Remove(displayTarget.Id.Value);
                        await SaveBackupsAsync(backups, cancellationToken).ConfigureAwait(false);
                    }
                    Trace.TraceWarning($"display.icc.apply.rolled_back display={displayTarget.DisplayName} previous={previousActivePath} error={applyException.Message}");
                    throw;
                }
                catch (Exception rollbackException) when (!ReferenceEquals(rollbackException, applyException))
                {
                    throw new AggregateException("Applying the selected profile failed and restoring the previous profile also failed. Restore it manually via Windows Color Management.", applyException, rollbackException);
                }
            }
        }
        finally { _gate.Release(); }
    }

    public async Task DeleteGeneratedRgbProfileAsync(DisplayColorTarget displayTarget, string profilePath, CancellationToken cancellationToken = default)
    {
        EnsureSupported();
        ArgumentException.ThrowIfNullOrWhiteSpace(profilePath);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // The dropdown now lists local-folder copies; resolve the installed counterpart
            // (same filename in the COLOR directory) and operate on that.
            var requestedPath = Path.GetFullPath(profilePath);
            var colorDirectory = Path.GetFullPath(GetColorDirectory());
            var localDirectory = GetLocalGeneratedDirectory(displayTarget.Id);
            var isLocalCopy = requestedPath.StartsWith(localDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                              requestedPath.StartsWith(localDirectory + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            var fullPath = isLocalCopy ? Path.Combine(colorDirectory, Path.GetFileName(requestedPath)) : requestedPath;
            var localCopyPath = isLocalCopy ? requestedPath : Path.Combine(localDirectory, Path.GetFileName(requestedPath));
            if (!PathsEqual(Path.GetDirectoryName(fullPath), colorDirectory) ||
                !(Path.GetFileName(fullPath).StartsWith(GeneratedRgbProfileFileName.Prefix, StringComparison.OrdinalIgnoreCase) ||
                  GeneratedRgbProfileFileName.IsGeneratedFor(fullPath, MonitorColorIdentity.Hash16(displayTarget.Id))) ||
                (!File.Exists(fullPath) && !File.Exists(localCopyPath)))
                throw new InvalidOperationException("Only an installed Monitor Control RGB profile can be deleted here.");
            if (!File.Exists(fullPath))
            {
                // Installed copy already gone (e.g. an earlier partial delete uninstalled it);
                // the local copy is all that remains to clean up.
                File.Delete(localCopyPath);
                Trace.TraceInformation($"display.icc.rgb.profile.deleted-local-only display={displayTarget.DisplayName} profile={localCopyPath}");
                return;
            }

            var inspection = IccProfileInspector.Inspect(fullPath);
            // Provenance gate (see ValidateDeletableGeneratedProfile): own-origin v2 files
            // delete by rights; legacy v1 files delete as cleanup under the association,
            // protection and activity guards below (and must still be associated with this
            // display — unlike provenanced files they get no uninstall-retry pass).
            var gains = ValidateDeletableGeneratedProfile(inspection, Path.GetFileName(fullPath), displayTarget);
            var legacyUnprovenanced = gains is null;

            var targetsWithKeys = GetActiveTargetsWithKeys();
            var targets = targetsWithKeys.Select(item => item.Display).ToArray();
            // The requesting display must still resolve (identity-verified), but the file need
            // not still be associated with it: a retry after a failed uninstall lands here with
            // associations already removed, and must be allowed to finish the job.
            _ = ResolveTarget(displayTarget);
            var backups = await LoadBackupsAsync(cancellationToken).ConfigureAwait(false);
            var protectedPaths = backups.Values
                .SelectMany(backup => new[] { backup.OriginalProfilePath }.Concat(backup.OriginalAssociatedProfiles))
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (protectedPaths.Contains(fullPath))
                throw new InvalidOperationException("This profile is saved as an original or original-associated profile and cannot be deleted.");

            foreach (var target in targets)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var display = new TargetDisplay(target.AdapterId, target.SourceId, target.SourceAdapterId);
                var scopeResult = Native.ColorProfileGetDisplayUserScope(display.AdapterId, display.SourceId, out var scope);
                EnsureHResult(scopeResult, "Could not determine an active display's profile scope");
                if (PathsEqual(GetActivePath(display, scope), fullPath))
                    throw new InvalidOperationException("The selected profile is currently active on a display and cannot be deleted.");
            }

            // Preflight: classify every display still associating the file BEFORE mutating
            // anything. Another (or unknown-identity) display's association blocks the delete
            // outright — the installed file is system-global, so uninstalling it from here
            // would destroy the other monitor's profile.
            var relatedScopes = new List<(TargetDisplay Display, int Scope, string? StableKey)>();
            foreach (var (targetDisplay, stableKey) in targetsWithKeys)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var display = new TargetDisplay(targetDisplay.AdapterId, targetDisplay.SourceId, targetDisplay.SourceAdapterId);
                var scopeResult = Native.ColorProfileGetDisplayUserScope(display.AdapterId, display.SourceId, out var scope);
                EnsureHResult(scopeResult, "Could not determine an active display's profile scope");
                if (!GetAssociatedProfilePaths(display, scope).Any(path => PathsEqual(path, fullPath))) continue;
                if (stableKey is null || !string.Equals(stableKey, displayTarget.Id.Value, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("The selected profile is still associated with another display and cannot be deleted here.");
                relatedScopes.Add((display, scope, stableKey));
            }

            if (legacyUnprovenanced && relatedScopes.Count == 0)
                throw new InvalidOperationException("The selected profile is not associated with this display.");

            foreach (var (display, scope, _) in relatedScopes)
            {
                var result = Native.ColorProfileRemoveDisplayAssociation(scope, fullPath, display.AdapterId, display.SourceId, false);
                EnsureHResult(result, "Windows could not remove the selected profile association");
                if (GetAssociatedProfilePaths(display, scope).Any(path => PathsEqual(path, fullPath)))
                    throw new InvalidOperationException("Windows still lists the profile as associated after removal.");
            }

            if (!Native.UninstallColorProfile(IntPtr.Zero, Path.GetFileName(fullPath), true))
            {
                var error = Marshal.GetLastWin32Error();
                throw new InvalidOperationException($"Windows could not uninstall the selected profile (Win32 error {error}).");
            }
            if (File.Exists(fullPath)) throw new IOException("Windows reported the profile removed, but its file remains.");

            if (File.Exists(localCopyPath)) File.Delete(localCopyPath);
            Trace.TraceInformation($"display.icc.rgb.profile.deleted display={displayTarget.DisplayName} profile={fullPath} red={gains?.RedPercent.ToString() ?? "legacy"} green={gains?.GreenPercent.ToString() ?? "legacy"} blue={gains?.BluePercent.ToString() ?? "legacy"}");
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Belt-and-suspenders for displays where Windows accepts the default association but its
    /// calibration loader never loads the profile's vcgt into the gamma ramp (field-observed
    /// on a secondary-source Dell panel: set-default reads back fine, ramp stays identity).
    /// When the ramp does not already match the expected vcgt, write it directly (the same
    /// mechanism preview uses). The effect lasts until Windows resets the ramp (logon/display
    /// mode change); the stored default remains correct for CM-aware apps either way.
    /// Diagnostic-grade: failures are logged, never thrown.
    /// </summary>
    private static void EnsureVcgtLoaded(string stage, string displayName, ushort[]? rampAfter, ushort[]? expectedRamp)
    {
        if (expectedRamp is null) return;
        if (rampAfter is not null && rampAfter.SequenceEqual(expectedRamp)) return;
        var applied = TrySetGammaRamp(displayName, expectedRamp);
        Trace.TraceWarning($"{stage}.ramp.self-loaded display={displayName} applied={applied} (default accepted but loader did not apply vcgt; wrote gamma ramp directly)");
    }

    internal static bool TrySetGammaRamp(string displayName, ushort[] ramp)
    {
        try
        {
            var displayDc = Native.CreateDisplayDc("DISPLAY", displayName, null, IntPtr.Zero);
            if (displayDc == IntPtr.Zero) return false;
            try { return Native.SetDeviceGammaRamp(displayDc, ramp); }
            finally { Native.DeleteDeviceDc(displayDc); }
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"display.icc.ramp.self-load-failed display={displayName} error={ex.Message}");
            return false;
        }
    }

    /// <summary>Reads the display's current gamma ramp via a temporary device context; null when unreadable. Diagnostic only — never affects apply success.</summary>
    private static ushort[]? TryReadCurrentGammaRamp(string displayName)
    {
        try
        {
            var displayDc = Native.CreateDisplayDc("DISPLAY", displayName, null, IntPtr.Zero);
            if (displayDc == IntPtr.Zero) return null;
            try
            {
                var ramp = new ushort[3 * 256];
                return Native.GetDeviceGammaRamp(displayDc, ramp) ? ramp : null;
            }
            finally { Native.DeleteDeviceDc(displayDc); }
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"display.icc.ramp.read-failed display={displayName} error={ex.Message}");
            return null;
        }
    }

    private static string SummarizeRamp(ushort[]? ramp) =>
        ramp is null || ramp.Length < 768
            ? "ramp=<unreadable>"
            : $"rampHash={RampDigest(ramp)} r[128]={ramp[128]} g[128]={ramp[384]} b[128]={ramp[640]} b[255]={ramp[767]}";

    private static string RampDigest(ushort[] ramp)
    {
        var bytes = new byte[ramp.Length * 2];
        Buffer.BlockCopy(ramp, 0, bytes, 0, bytes.Length);
        return Convert.ToHexString(SHA256.HashData(bytes))[..8].ToLowerInvariant();
    }

    /// <summary>Logs whether the device gamma ramp actually changed across a set-default, and whether it matches the profile's vcgt table.</summary>
    private static void TraceRampVerification(string stage, string displayName, ushort[]? rampBefore, ushort[]? rampAfter, ushort[]? expectedRamp)
    {
        var changed = rampBefore is not null && rampAfter is not null && !rampBefore.SequenceEqual(rampAfter);
        var matchesExpected = expectedRamp is null || rampAfter is null
            ? "<unknown>"
            : rampAfter.SequenceEqual(expectedRamp).ToString();
        Trace.TraceInformation(
            $"{stage}.ramp.verdict display={displayName} changed={changed} matchesExpectedVcgt={matchesExpected} before={SummarizeRamp(rampBefore)} after={SummarizeRamp(rampAfter)}");
    }

    /// <summary>Parses the 256×3 16-bit table entries of a profile's vcgt tag (writer format); null when absent/unsupported.</summary>
    internal static ushort[]? TryReadVcgtRamp(string profilePath)
    {
        try
        {
            var bytes = File.ReadAllBytes(profilePath);
            if (bytes.Length < 132) return null;
            var tagCount = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(128, 4));
            for (var i = 0; i < tagCount; i++)
            {
                var entry = 132 + i * 12;
                if (entry + 12 > bytes.Length) return null;
                if (Encoding.ASCII.GetString(bytes.AsSpan(entry, 4)) != "vcgt") continue;
                var offset = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(entry + 4, 4));
                var size = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(entry + 8, 4));
                if (offset + 18 > bytes.Length || size < 18 + 3 * 256 * 2) return null;
                if (BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan((int)offset + 8, 4)) != 0) return null;
                if (BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan((int)offset + 12, 2)) != 3 ||
                    BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan((int)offset + 14, 2)) != 256 ||
                    BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan((int)offset + 16, 2)) != 2) return null;
                var ramp = new ushort[3 * 256];
                for (var sample = 0; sample < ramp.Length; sample++)
                    ramp[sample] = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan((int)offset + 18 + sample * 2, 2));
                return ramp;
            }
            return null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// The display's current default profile. Reads the standard subtype (7) first, then the
    /// legacy subtype-0 bucket (defaults set before the subtype fix live there). Both
    /// not-found HRESULTs mean "no default for this subtype" and yield null rather than
    /// throwing: WCS reports FILE_NOT_FOUND for one and TAG_NOT_FOUND (0x800707DC) for the
    /// other depending on path/scope state — treating only the first used to make first-ever
    /// applies on untouched displays fail instantly with a COM exception.
    /// </summary>
    private static string? GetActivePath(TargetDisplay target, int scope) =>
        GetActivePathSubtype(target, scope, ProfileSubtypeStandardDisplayColorMode)
        ?? GetActivePathSubtype(target, scope, ProfileSubtypeNone);

    private static string? GetActivePathSubtype(TargetDisplay target, int scope, int profileSubtype)
    {
        var result = Native.ColorProfileGetDisplayDefault(scope, target.AdapterId, target.SourceId, ProfileTypeIcc, profileSubtype, out var pathPointer);
        if (result == HResultFileNotFound || result == HResultTagNotFound)
        {
            if (pathPointer != IntPtr.Zero) Native.LocalFree(pathPointer);
            return null;
        }
        if (result < 0) Marshal.ThrowExceptionForHR(result);
        try
        {
            var path = pathPointer == IntPtr.Zero ? null : Marshal.PtrToStringUni(pathPointer);
            return string.IsNullOrWhiteSpace(path) ? null : NormalizeInstalledProfilePath(path);
        }
        finally { if (pathPointer != IntPtr.Zero) Native.LocalFree(pathPointer); }
    }

    private static string NormalizeInstalledProfilePath(string path)
    {
        // ColorProfileGetDisplayList/GetDisplayDefault may return only the installed
        // profile's filename (for example, "sRGB Color Space Profile.icm"). Resolve
        // those names against Windows' COLOR directory before comparing or displaying.
        var fullPath = Path.IsPathRooted(path)
            ? path
            : Path.Combine(GetColorDirectory(), path);
        return Path.GetFullPath(fullPath);
    }

    private const int HResultFileNotFound = unchecked((int)0x80070002);
    private const int HResultTagNotFound = unchecked((int)0x800707DC);
    private const int ProfileSubtypeNone = 0;

    private static string GetColorDirectory()
    {
        uint bufferSizeBytes = 512;
        while (bufferSizeBytes <= 32768)
        {
            var buffer = new System.Text.StringBuilder(checked((int)((bufferSizeBytes + 1) / 2)));
            if (Native.GetColorDirectory(IntPtr.Zero, buffer, ref bufferSizeBytes))
                return buffer.ToString().TrimEnd('\\');

            var error = Marshal.GetLastWin32Error();
            if (error != 122) // ERROR_INSUFFICIENT_BUFFER
                throw new InvalidOperationException($"Windows could not locate its color-profile directory (Win32 error {error}).");
        }

        throw new InvalidOperationException("Windows returned an unexpectedly large color-profile directory path.");
    }

    /// <summary>
    /// Resolves the requested monitor to one Windows display path, verified by stable identity:
    /// candidates share the GDI name, and only the candidate whose EDID stable key equals the
    /// requested <see cref="DisplayColorTarget.Id"/> may be used. A name-only first match is
    /// never accepted when the enumeration actually identified the candidates (two physical
    /// monitors can share one GDI name). Slot-fallback identities (session-only, unverifiable)
    /// route only when exactly one candidate exists — the same session semantics
    /// presets/curves already have for them.
    /// </summary>
    private static TargetDisplay ResolveTarget(DisplayColorTarget displayTarget)
    {
        var withKeys = GetActiveTargetsWithKeys();
        var simple = withKeys.Select(item => (item.Display.DisplayName, item.StableKey)).ToArray();
        var index = ChooseCandidateIndex(displayTarget, simple);
        var chosen = withKeys[index].Display;
        return new TargetDisplay(chosen.AdapterId, chosen.SourceId, chosen.SourceAdapterId);
    }

    /// <summary>
    /// Pure candidate decision (headless-testable): find the candidate for
    /// <paramref name="displayTarget"/> among (GDI name, stable key) pairs.
    /// Exact stable-key match wins. Otherwise:
    ///  - slot-fallback identities route when exactly one candidate shares the name;
    ///  - a single candidate whose key is unknown (identity enumeration missed it this round)
    ///    also routes — a transient enumeration miss must not brick the color page when the
    ///    name is unambiguous; a candidate positively identified as a different monitor
    ///    (known key, not requested) is a genuine mismatch and throws;
    ///  - anything else (no candidate, or several unidentified candidates) throws.
    /// </summary>
    internal static int ChooseCandidateIndex(
        DisplayColorTarget displayTarget,
        IReadOnlyList<(string GdiName, string? StableKey)> candidates)
    {
        var named = new List<int>();
        for (var i = 0; i < candidates.Count; i++)
        {
            if (string.Equals(candidates[i].GdiName, displayTarget.DisplayName, StringComparison.OrdinalIgnoreCase))
                named.Add(i);
        }
        if (named.Count == 0)
            throw new InvalidOperationException($"Could not find an active Windows display path for '{displayTarget.DisplayName}' (monitor {displayTarget.Id.Value}).");

        foreach (var index in named)
        {
            if (candidates[index].StableKey is not null &&
                string.Equals(candidates[index].StableKey, displayTarget.Id.Value, StringComparison.OrdinalIgnoreCase))
                return index;
        }

        if (named.Count == 1)
        {
            var only = candidates[named[0]];
            if (!MonitorColorIdentity.IsVerifiable(displayTarget.Id) || only.StableKey is null)
            {
                if (only.StableKey is null && MonitorColorIdentity.IsVerifiable(displayTarget.Id))
                    Trace.TraceWarning($"display.icc.identity.unresolved display={displayTarget.DisplayName} monitor={displayTarget.Id.Value}; routing by unique display name");
                return named[0];
            }
        }

        throw new InvalidOperationException(
            $"Display '{displayTarget.DisplayName}' does not match monitor identity '{displayTarget.Id.Value}'; refusing to operate on a possibly different display.");
    }

    /// <summary>
    /// Every active display path joined with its EDID stable key (null when no identity could
    /// be computed for it). The join key is target-side (GDI name, target adapter LUID,
    /// target id) from the same DisplayConfig enumeration: cloned paths share a source but
    /// have distinct targets, so a source-side join would assign both paths the first key.
    /// </summary>
    private static IReadOnlyList<(ActiveTargetDisplay Display, string? StableKey)> GetActiveTargetsWithKeys()
    {
        var actives = GetActiveTargets();
        var keyed = WindowsMonitorInfoRegistry.ComputeKeys(WindowsMonitorBackend.ReadActiveTargetInfos());
        var result = new List<(ActiveTargetDisplay Display, string? StableKey)>(actives.Count);
        foreach (var active in actives)
        {
            result.Add((active, FindStableKey(active.DisplayName, FormatLuid(active.AdapterId), active.TargetId, keyed)));
        }
        return result;
    }

    internal static string? FindStableKey(
        string gdiName, string targetAdapterLuidText, uint targetId,
        IReadOnlyList<(TargetKeyInputs Inputs, string StableKey)> keyed)
    {
        foreach (var pair in keyed)
        {
            if (pair.Inputs.TargetId == targetId &&
                string.Equals(pair.Inputs.AdapterLuidText, targetAdapterLuidText, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(pair.Inputs.GdiName, gdiName, StringComparison.OrdinalIgnoreCase))
                return pair.StableKey;
        }
        return null;
    }

    private static string FormatLuid(Native.Luid luid) => $"{luid.LowPart:X8}:{luid.HighPart:X8}";

    /// <summary>
    /// Picks the RGB derivation base: the recorded original (if any), else the currently
    /// active profile, else the system sRGB fallback. Throws only when all three are absent —
    /// a display with no associated ICC profile at all (empty WCS list) must still be able to
    /// create its first generated profile instead of failing before the save dialog.
    /// </summary>
    internal static string SelectRgbBaseProfile(string? backupOriginalPath, string? activePath, string? systemFallbackPath) =>
        backupOriginalPath ?? activePath ?? systemFallbackPath
        ?? throw new InvalidOperationException(
            "The display has no active ICC profile and no system sRGB fallback profile was found; import an ICC profile for this display first.");

    /// <summary>
    /// Last-resort derivation base for displays with no backup and no active profile.
    /// Probes the Windows-shipped sRGB profiles in preference order (v4 display-class first —
    /// the class designed for display association) and keeps the first one the RGB writer
    /// would accept; damaged/replaced system files are skipped, not trusted blindly. When no
    /// system candidate qualifies, writes the built-in synthetic sRGB base (see
    /// <see cref="SyntheticSrgbProfile"/>) under this monitor's generated-profiles directory —
    /// it is a derivation source only and is never installed or associated itself. This makes
    /// first-apply possible on every display regardless of its association state.
    /// </summary>
    private static string ResolveFallbackBaseProfilePath(DisplayColorTarget displayTarget)
    {
        var colorDirectory = GetColorDirectory();
        foreach (var candidate in new[] { "sRGB_v4_ICC_preference_displayclass.icc", "sRGB2014.icc", "sRGB Color Space Profile.icm", "sRGB.icm" })
        {
            var path = Path.Combine(colorDirectory, candidate);
            if (!File.Exists(path)) continue;
            try
            {
                if (IccRgbGainProfileWriter.CanAcceptBase(IccProfileInspector.Inspect(path)))
                    return path;
                Trace.TraceWarning($"display.icc.base.candidate-rejected display={displayTarget.DisplayName} candidate={path} reason=writer-preconditions");
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException)
            {
                Trace.TraceWarning($"display.icc.base.candidate-rejected display={displayTarget.DisplayName} candidate={path} reason={ex.Message}");
            }
        }

        var syntheticPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MonitorControl", "GeneratedProfiles", MonitorColorIdentity.Hash16(displayTarget.Id), "system-srgb-base.icc");
        SyntheticSrgbProfile.WriteTo(syntheticPath);
        Trace.TraceInformation($"display.icc.base.synthetic display={displayTarget.DisplayName} base={syntheticPath}");
        return syntheticPath;
    }

    /// <summary>
    /// Provenance gate for the RGB-adjustment <em>base</em> profile. Stricter than a plain
    /// import in one way, looser in another: a positively foreign (v2, mismatched token) base
    /// is always refused because deriving from it would compound another display's baked-in
    /// gains under this monitor's stamp. But a legacy unprovenanced (v1) file that is this
    /// display's <em>current active</em> profile is allowed: it is the user's present state
    /// being explicitly adjusted (pre-isolation behavior), and refusing it would block the
    /// save dialog entirely for machines whose active profile predates v2. A v1 file arriving
    /// via the backup record (not the current active profile) is still refused.
    /// </summary>
    internal static void EnsureBaseProfileOrigin(string sourcePath, string currentActivePath, DisplayColorTarget displayTarget)
    {
        var looksGenerated = GeneratedRgbProfileFileName.LooksGenerated(sourcePath);
        var isCurrentActive = PathsEqual(sourcePath, currentActivePath);
        IccProfileInspection inspection;
        try { inspection = IccProfileInspector.Inspect(sourcePath); }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            if (looksGenerated && !isCurrentActive)
                throw new InvalidOperationException(
                    $"The RGB adjustment base profile appears to be a generated profile but could not be verified for monitor {displayTarget.Id.Value}.", ex);
            return;
        }
        var hasGainMetadata = inspection.Tags.Any(tag => tag.Signature == "mcRG");
        if (!hasGainMetadata && !looksGenerated) return;
        if (MonitorColorIdentity.MatchesOrigin(inspection.RgbGainOriginIdentityHash, displayTarget.Id)) return;
        if (inspection.RgbGainOriginIdentityHash is null && isCurrentActive) return;
        throw new InvalidOperationException(
            $"The RGB adjustment base profile was generated for a different display (or is an unverifiable legacy generated profile that is not currently active); switch the active profile to a non-generated profile first (monitor {displayTarget.Id.Value}).");
    }

    /// <summary>
    /// Delete-side validation for generated files. Own-origin v2 files return their gains.
    /// Legacy v1/unprovenanced generated files return null and are allowed through — deletion
    /// is cleanup, and the caller still applies the association/protection/activity guards
    /// (including requiring a current association for legacy files). Positively foreign v2
    /// files and plain non-generated files are refused.
    /// </summary>
    internal static RgbGainAdjustment? ValidateDeletableGeneratedProfile(
        IccProfileInspection inspection, string fileName, DisplayColorTarget displayTarget)
    {
        var looksGenerated = GeneratedRgbProfileFileName.LooksGenerated(fileName);
        if (inspection.RgbGainAdjustment is { } gains)
        {
            gains.Validate();
            if (!MonitorColorIdentity.MatchesOrigin(inspection.RgbGainOriginIdentityHash, displayTarget.Id))
                throw new InvalidOperationException("The selected profile was generated for a different display and cannot be deleted here.");
            return gains;
        }
        var hasGainMetadata = inspection.Tags.Any(tag => tag.Signature == "mcRG");
        if (hasGainMetadata || looksGenerated) return null;
        throw new InvalidOperationException("The selected file does not contain Monitor Control RGB metadata.");
    }

    /// <summary>
    /// Provenance gate for generated files: a file that is (or claims to be) freeOSD-generated
    /// may be applied/imported/deleted only for the monitor whose identity token it embeds.
    /// Fail-closed for generated-looking files: an unreadable file carrying the generated
    /// name pattern, a stripped <c>mcRG</c> tag, or a v1 tag are all refused. Plain user ICC
    /// files (no generated pattern, no mcRG tag) pass and keep their later validation.
    /// Internal for headless tests; the gate itself performs only file IO.
    /// </summary>
    internal static void EnsureGeneratedProfileOrigin(string profilePath, DisplayColorTarget displayTarget)
    {
        var looksGenerated = GeneratedRgbProfileFileName.LooksGenerated(profilePath);
        IccProfileInspection inspection;
        try { inspection = IccProfileInspector.Inspect(profilePath); }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            if (looksGenerated)
                throw new InvalidOperationException(
                    $"The profile appears to be a generated RGB profile but could not be verified for monitor {displayTarget.Id.Value}.", ex);
            return;
        }
        var hasGainMetadata = inspection.Tags.Any(tag => tag.Signature == "mcRG");
        if ((hasGainMetadata || looksGenerated) &&
            !MonitorColorIdentity.MatchesOrigin(inspection.RgbGainOriginIdentityHash, displayTarget.Id))
            throw new InvalidOperationException(
                $"The profile was generated for a different display and cannot be used for monitor {displayTarget.Id.Value}.");
    }

    /// <summary>
    /// Merges this monitor's locally saved generated profiles into the WCS association list.
    /// Sources: the per-identity local-copies directory and the system color directory,
    /// keeping only files whose names carry this monitor's identity segment
    /// (<see cref="GeneratedRgbProfileFileName.IsGeneratedFor"/>) — which also excludes the
    /// synthetic base file and other monitors' generated profiles. Deduplicates by full path
    /// against the WCS entries; the active profile is marked default. Pure file IO, no Win32
    /// calls (headless-testable). A failing source directory yields the unmerged remainder.
    /// </summary>
    internal static List<DisplayColorProfile> MergeLocalGeneratedProfiles(
        List<DisplayColorProfile> wcsProfiles,
        string? activePath,
        string localGeneratedDirectory,
        string? colorDirectory,
        string identityHash16)
    {
        var merged = new List<DisplayColorProfile>(wcsProfiles);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var existing in merged)
        {
            try { seen.Add(Path.GetFullPath(existing.Path)); }
            catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { /* keep entry, just unindexed */ }
        }

        void Consider(string fullPath)
        {
            try
            {
                var normalized = Path.GetFullPath(fullPath);
                if (!seen.Add(normalized)) return;
                merged.Add(new DisplayColorProfile(
                    Path.GetFileNameWithoutExtension(normalized), normalized, PathsEqual(normalized, activePath)));
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
            {
                Trace.TraceWarning($"display.icc.profiles.local-merge-skip path={fullPath} error={ex.Message}");
            }
        }

        void ConsiderDirectory(string directory, Func<string, bool> include)
        {
            try
            {
                if (!Directory.Exists(directory)) return;
                foreach (var pattern in new[] { "*.icm", "*.icc" })
                {
                    foreach (var file in Directory.EnumerateFiles(directory, pattern, SearchOption.TopDirectoryOnly))
                    {
                        if (!include(file)) continue;
                        Consider(file);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Trace.TraceWarning($"display.icc.profiles.local-merge-dir-failed dir={directory} error={ex.Message}");
            }
        }

        // Local identity subdir: plain user-imported names belong here too (imports copy
        // their original filename in), so inclusion is "ours unless proven foreign":
        // own-segment names and plain names are in; the synthetic base and files carrying
        // another monitor's generated segment are out. The color directory (test seam /
        // legacy callers) keeps the stricter own-segment-only rule.
        ConsiderDirectory(localGeneratedDirectory, file => BelongsToLocalFolder(file, identityHash16));
        if (colorDirectory is not null)
            ConsiderDirectory(colorDirectory, file => GeneratedRgbProfileFileName.IsGeneratedFor(file, identityHash16));
        return merged;
    }

    /// <summary>The per-monitor local folder holding this display's saved profiles.</summary>
    private static string GetLocalGeneratedDirectory(MonitorId monitorId) => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MonitorControl", "GeneratedProfiles", MonitorColorIdentity.Hash16(monitorId));

    /// <summary>
    /// Copies an external profile into the monitor's own folder (the listing source) and
    /// returns the local path. Same-name collisions with different content are refused
    /// instead of silently overwriting the saved copy; identical content reuses the copy.
    /// </summary>
    internal static string CopyProfileToLocalFolder(string sourcePath, string localDirectory)
    {
        Directory.CreateDirectory(localDirectory);
        var destinationPath = Path.Combine(localDirectory, Path.GetFileName(sourcePath));
        if (File.Exists(destinationPath) && !PathsEqual(Path.GetFullPath(sourcePath), Path.GetFullPath(destinationPath)))
        {
            var sourceHash = SHA256.HashData(File.ReadAllBytes(sourcePath));
            var destinationHash = SHA256.HashData(File.ReadAllBytes(destinationPath));
            if (!CryptographicOperations.FixedTimeEquals(sourceHash, destinationHash))
                throw new IOException($"A different color profile already uses the file name '{Path.GetFileName(sourcePath)}' in this display's folder. Rename the imported file first.");
            return destinationPath;
        }
        if (!PathsEqual(Path.GetFullPath(sourcePath), Path.GetFullPath(destinationPath)))
            File.Copy(sourcePath, destinationPath, overwrite: false);
        return destinationPath;
    }

    /// <summary>
    /// Resolves a local-folder copy to its installed COLOR-directory counterpart for
    /// set-default calls, installing it first when missing or when content differs.
    /// Non-local paths (already installed) pass through unchanged.
    /// </summary>
    private static string ResolveInstalledPathForApply(string profilePath, DisplayColorTarget displayTarget)
    {
        var fullPath = Path.GetFullPath(profilePath);
        var localDirectory = GetLocalGeneratedDirectory(displayTarget.Id);
        var separator = Path.DirectorySeparatorChar;
        var altSeparator = Path.AltDirectorySeparatorChar;
        if (!fullPath.StartsWith(localDirectory + separator, StringComparison.OrdinalIgnoreCase) &&
            !fullPath.StartsWith(localDirectory + altSeparator, StringComparison.OrdinalIgnoreCase))
            return fullPath;

        var installedPath = Path.Combine(GetColorDirectory(), Path.GetFileName(fullPath));
        if (File.Exists(installedPath))
        {
            var localHash = SHA256.HashData(File.ReadAllBytes(fullPath));
            var installedHash = SHA256.HashData(File.ReadAllBytes(installedPath));
            if (CryptographicOperations.FixedTimeEquals(localHash, installedHash)) return installedPath;
        }
        if (!Native.InstallColorProfile(IntPtr.Zero, fullPath))
        {
            var error = Marshal.GetLastWin32Error();
            if (error == 5) throw new UnauthorizedAccessException("Installing the profile requires administrator permission. Run Monitor Control as administrator, then retry.");
            throw new InvalidOperationException($"Windows could not install the profile (Win32 error {error}).");
        }
        return installedPath;
    }

    /// <summary>
    /// Whether a file in this monitor's local folder belongs in its listing: own generated
    /// names (either naming shape) and plain user-imported names are in; the synthetic base
    /// and files carrying another monitor's generated segment are out.
    /// </summary>
    internal static bool BelongsToLocalFolder(string fileName, string identityHash16)
    {
        var name = Path.GetFileName(fileName);
        if (name.Equals("system-srgb-base.icc", StringComparison.OrdinalIgnoreCase)) return false;
        if (GeneratedRgbProfileFileName.IsGeneratedFor(name, identityHash16)) return true;
        if (GeneratedRgbProfileFileName.LooksGenerated(name)) return false;
        return true;
    }

    private static IReadOnlyList<string> GetAssociatedProfilePaths(TargetDisplay target, int scope)
    {
        var result = Native.ColorProfileGetDisplayList(scope, target.AdapterId, target.SourceId, out var names, out var count);
        EnsureHResult(result, "Could not enumerate display color profiles during cleanup");
        try
        {
            var paths = new List<string>((int)count);
            for (var index = 0; index < count; index++)
            {
                var namePointer = Marshal.ReadIntPtr(names, index * IntPtr.Size);
                var path = Marshal.PtrToStringUni(namePointer);
                if (!string.IsNullOrWhiteSpace(path)) paths.Add(NormalizeInstalledProfilePath(path));
            }
            return paths;
        }
        finally { if (names != IntPtr.Zero) Native.LocalFree(names); }
    }

    private static IReadOnlyList<ActiveTargetDisplay> GetActiveTargets()
    {
        var result = Native.GetDisplayConfigBufferSizes(QdcOnlyActivePaths, out var pathCount, out var modeCount);
        if (result != 0) throw new InvalidOperationException($"GetDisplayConfigBufferSizes failed with Win32 error {result}.");
        var paths = new Native.PathInfo[pathCount];
        var modes = new Native.ModeInfo[modeCount];
        result = Native.QueryDisplayConfig(QdcOnlyActivePaths, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero, 0);
        if (result != 0) throw new InvalidOperationException($"QueryDisplayConfig failed with Win32 error {result}.");
        var targets = new List<ActiveTargetDisplay>();
        foreach (var path in paths.Take(checked((int)pathCount)))
        {
            var request = new Native.SourceDeviceName
            {
                Header = new Native.DeviceInfoHeader { Type = 1, Size = (uint)Marshal.SizeOf<Native.SourceDeviceName>(), AdapterId = path.Source.AdapterId, Id = path.Source.Id },
                ViewGdiDeviceName = string.Empty
            };
            if (Native.DisplayConfigGetDeviceInfo(ref request) == 0)
                targets.Add(new ActiveTargetDisplay(request.ViewGdiDeviceName, path.Target.AdapterId, path.Source.Id, path.Target.Id, path.Source.AdapterId));
        }
        return targets;
    }

    private async Task<Dictionary<string, ColorProfileBackup>> LoadBackupsAsync(CancellationToken token) =>
        await _backupStore.LoadAsync(token).ConfigureAwait(false);

    private async Task SaveBackupsAsync(Dictionary<string, ColorProfileBackup> backups, CancellationToken token) =>
        await _backupStore.SaveAsync(backups, token).ConfigureAwait(false);

    private void EnsureSupported()
    {
        if (!IsSupported) throw new PlatformNotSupportedException("Display ICC profile selection requires Windows build 20348 or later.");
    }

    private static void EnsureHResult(int result, string message)
    {
        if (result < 0) Marshal.ThrowExceptionForHR(result, new IntPtr(-1));
        if (result < 0) throw new InvalidOperationException(message);
    }

    private static bool PathsEqual(string? left, string? right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private readonly record struct TargetDisplay(Native.Luid AdapterId, uint SourceId, Native.Luid SourceAdapterId);
    private sealed record ActiveTargetDisplay(string DisplayName, Native.Luid AdapterId, uint SourceId, uint TargetId, Native.Luid SourceAdapterId);

    private static class Native
    {
        [StructLayout(LayoutKind.Sequential)] internal struct Luid { public uint LowPart; public int HighPart; }
        [StructLayout(LayoutKind.Sequential)] internal struct DeviceVcgtCapabilities { public uint Size; public int SupportsVcgt; }
        [StructLayout(LayoutKind.Sequential)] internal struct DeviceMhc2Capabilities { public uint Size; public int SupportsMhc2; public uint RegammaLutEntryCount; public uint CscXyzMatrixRows; public uint CscXyzMatrixColumns; }
        [StructLayout(LayoutKind.Sequential)] internal struct PathSource { public Luid AdapterId; public uint Id; public uint ModeIndex; public uint StatusFlags; }
        [StructLayout(LayoutKind.Sequential)] internal struct Rational { public uint Numerator; public uint Denominator; }
        [StructLayout(LayoutKind.Sequential)] internal struct PathTarget { public Luid AdapterId; public uint Id, ModeIndex, OutputTechnology, Rotation, Scaling; public Rational RefreshRate; public uint ScanLineOrdering; [MarshalAs(UnmanagedType.Bool)] public bool Available; public uint StatusFlags; }
        [StructLayout(LayoutKind.Sequential)] internal struct PathInfo { public PathSource Source; public PathTarget Target; public uint Flags; }
        [StructLayout(LayoutKind.Sequential, Size = 64)] internal struct ModeInfo { private long _reserved; }
        [StructLayout(LayoutKind.Sequential)] internal struct DeviceInfoHeader { public int Type; public uint Size; public Luid AdapterId; public uint Id; }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] internal struct SourceDeviceName { public DeviceInfoHeader Header; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string ViewGdiDeviceName; }

        [DllImport("user32.dll", ExactSpelling = true)] internal static extern int GetDisplayConfigBufferSizes(uint flags, out uint pathCount, out uint modeCount);
        [DllImport("user32.dll", ExactSpelling = true)] internal static extern int QueryDisplayConfig(uint flags, ref uint pathCount, [Out] PathInfo[] paths, ref uint modeCount, [Out] ModeInfo[] modes, IntPtr topology, uint reserved);
        [DllImport("user32.dll", ExactSpelling = true)] internal static extern int DisplayConfigGetDeviceInfo(ref SourceDeviceName request);
        [DllImport("mscms.dll")] internal static extern int ColorProfileGetDisplayUserScope(Luid adapterId, uint sourceId, out int scope);
        [DllImport("mscms.dll")] internal static extern int ColorProfileGetDeviceCapabilities(int scope, Luid adapterId, uint sourceId, int capabilityType, ref DeviceVcgtCapabilities capabilities);
        [DllImport("mscms.dll", EntryPoint = "ColorProfileGetDeviceCapabilities")] internal static extern int ColorProfileGetDeviceCapabilities(int scope, Luid adapterId, uint sourceId, int capabilityType, ref DeviceMhc2Capabilities capabilities);
        [DllImport("mscms.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool WcsGetCalibrationManagementState([MarshalAs(UnmanagedType.Bool)] out bool isEnabled);
        [DllImport("mscms.dll")] internal static extern int ColorProfileGetDisplayDefault(int scope, Luid adapterId, uint sourceId, int profileType, int profileSubtype, out IntPtr profileName);
        [DllImport("mscms.dll")] internal static extern int ColorProfileGetDisplayList(int scope, Luid adapterId, uint sourceId, out IntPtr profileList, out uint profileCount);
        [DllImport("mscms.dll", CharSet = CharSet.Unicode)] internal static extern int ColorProfileAddDisplayAssociation(int scope, string profileName, Luid adapterId, uint sourceId, [MarshalAs(UnmanagedType.Bool)] bool setAsDefault, [MarshalAs(UnmanagedType.Bool)] bool associateAsAdvancedColor);
        [DllImport("mscms.dll", CharSet = CharSet.Unicode)] internal static extern int ColorProfileSetDisplayDefaultAssociation(int scope, string profileName, int profileType, int profileSubtype, Luid adapterId, uint sourceId);
        [DllImport("mscms.dll", CharSet = CharSet.Unicode)] internal static extern int ColorProfileRemoveDisplayAssociation(int scope, string profileName, Luid adapterId, uint sourceId, [MarshalAs(UnmanagedType.Bool)] bool associateAsAdvancedColor);
        [DllImport("mscms.dll", EntryPoint = "InstallColorProfileW", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool InstallColorProfile(IntPtr machineName, string profileName);
        [DllImport("mscms.dll", EntryPoint = "UninstallColorProfileW", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool UninstallColorProfile(IntPtr machineName, string profileName, [MarshalAs(UnmanagedType.Bool)] bool deleteProfile);
        [DllImport("mscms.dll", EntryPoint = "GetColorDirectoryW", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool GetColorDirectory(IntPtr machineName, System.Text.StringBuilder buffer, ref uint sizeBytes);
        [DllImport("gdi32.dll", EntryPoint = "CreateDCW", CharSet = CharSet.Unicode, SetLastError = true)] internal static extern IntPtr CreateDisplayDc(string driver, string device, string? output, IntPtr initData);
        [DllImport("gdi32.dll", EntryPoint = "DeleteDC", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool DeleteDeviceDc(IntPtr deviceContext);
        [DllImport("gdi32.dll", EntryPoint = "GetDeviceGammaRamp", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool GetDeviceGammaRamp(IntPtr deviceContext, [Out] ushort[] ramp);
        [DllImport("gdi32.dll", EntryPoint = "SetDeviceGammaRamp", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool SetDeviceGammaRamp(IntPtr deviceContext, ushort[] ramp);
        [DllImport("kernel32.dll")] internal static extern IntPtr LocalFree(IntPtr memory);
    }
}
