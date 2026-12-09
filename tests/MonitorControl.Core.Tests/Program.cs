namespace MonitorControl.Core.Tests;

internal static class Program
{
    private static async Task<int> Main()
    {
        var checks = new (string Name, Func<Task> Run)[]
        {
            (nameof(RefreshRateTrialCoordinatorTests.DisplayModeChangeKindIsPreserved), RefreshRateTrialCoordinatorTests.DisplayModeChangeKindIsPreserved),
            (nameof(RefreshRateTrialCoordinatorTests.ConfirmPreventsDeadlineRestore), RefreshRateTrialCoordinatorTests.ConfirmPreventsDeadlineRestore),
            (nameof(RefreshRateTrialCoordinatorTests.DeadlineExpiryRestoresPreviousMode), RefreshRateTrialCoordinatorTests.DeadlineExpiryRestoresPreviousMode),
            (nameof(RefreshRateTrialCoordinatorTests.UserCancelRestoresPreviousMode), RefreshRateTrialCoordinatorTests.UserCancelRestoresPreviousMode),
            (nameof(RefreshRateTrialCoordinatorTests.RestoreFailureIsObservableAndCanBeRetried), RefreshRateTrialCoordinatorTests.RestoreFailureIsObservableAndCanBeRetried),
            (nameof(RefreshRateTrialCoordinatorTests.DisposalRestoresActiveTrial), RefreshRateTrialCoordinatorTests.DisposalRestoresActiveTrial),
            (nameof(SolarCurveTests.BeijingEventsMatchTheLocalWallClock), Sync(SolarCurveTests.BeijingEventsMatchTheLocalWallClock)),
            (nameof(SolarCurveTests.NewYorkNoonFollowsEasternDaylightTime), Sync(SolarCurveTests.NewYorkNoonFollowsEasternDaylightTime)),
            (nameof(SolarCurveTests.LondonNoonFollowsBritishSummerTime), Sync(SolarCurveTests.LondonNoonFollowsBritishSummerTime)),
            (nameof(SolarCurveTests.InconsistentZoneIsMeasuredNotRejected), Sync(SolarCurveTests.InconsistentZoneIsMeasuredNotRejected)),
            (nameof(SolarCurveTests.SpringForwardDayIsTwentyThreeHours), Sync(SolarCurveTests.SpringForwardDayIsTwentyThreeHours)),
            (nameof(SolarCurveTests.FallBackDayIsTwentyFiveHours), Sync(SolarCurveTests.FallBackDayIsTwentyFiveHours)),
            (nameof(SolarCurveTests.CurveClockSeparatesLocalDateFromUtcDate), Sync(SolarCurveTests.CurveClockSeparatesLocalDateFromUtcDate)),
            (nameof(SolarCurveTests.PolarDayHasNoHorizonEvents), Sync(SolarCurveTests.PolarDayHasNoHorizonEvents)),
            (nameof(SolarCurveTests.PolarNightStaysBelowTheHorizon), Sync(SolarCurveTests.PolarNightStaysBelowTheHorizon)),
            (nameof(SolarCurveTests.AzimuthSweepsFromEastThroughSouthToWest), Sync(SolarCurveTests.AzimuthSweepsFromEastThroughSouthToWest)),
            (nameof(SolarCurveTests.SouthernHemisphereNoonFacesNorth), Sync(SolarCurveTests.SouthernHemisphereNoonFacesNorth)),
            (nameof(SolarCurveTests.AzimuthIsUndefinedAtTheZenith), Sync(SolarCurveTests.AzimuthIsUndefinedAtTheZenith)),
            (nameof(SolarCurveTests.SolarEventsAcrossMidnightAreFoldedNotClamped), Sync(SolarCurveTests.SolarEventsAcrossMidnightAreFoldedNotClamped)),
            (nameof(SolarCurveTests.TemperatureCurveSharesTheBrightnessAnchorTimes), Sync(SolarCurveTests.TemperatureCurveSharesTheBrightnessAnchorTimes)),
            (nameof(SolarCurveTests.ZeroBlendStillProducesDistinctAnchors), Sync(SolarCurveTests.ZeroBlendStillProducesDistinctAnchors)),
            (nameof(SolarCurveTests.PolarCurvesAreFlatButStillUsable), Sync(SolarCurveTests.PolarCurvesAreFlatButStillUsable)),
            (nameof(SolarCurveTests.InvalidCoordinatesAreRejected), Sync(SolarCurveTests.InvalidCoordinatesAreRejected)),
            (nameof(SolarCurveTests.ClockLabelsFoldIntoTheDailyClock), Sync(SolarCurveTests.ClockLabelsFoldIntoTheDailyClock)),
            (nameof(CurveEvaluatorTests.SampledCurveStaysBetweenItsAnchors), Sync(CurveEvaluatorTests.SampledCurveStaysBetweenItsAnchors)),
            (nameof(CurveEvaluatorTests.SamplingWrapsAcrossMidnight), Sync(CurveEvaluatorTests.SamplingWrapsAcrossMidnight)),
            (nameof(CurveEvaluatorTests.ThinningIsDeterministicAndKeepsEndpoints), Sync(CurveEvaluatorTests.ThinningIsDeterministicAndKeepsEndpoints)),
            (nameof(CurveEvaluatorTests.WritableValuesAreClampedToTheReportedRange), Sync(CurveEvaluatorTests.WritableValuesAreClampedToTheReportedRange)),
            (nameof(CurveEvaluatorTests.ColorTemperatureSnapsToReportedPresets), Sync(CurveEvaluatorTests.ColorTemperatureSnapsToReportedPresets)),
            (nameof(CurveEvaluatorTests.ContrastIsRegisteredAsAContinuousPercentChannel), Sync(CurveEvaluatorTests.ContrastIsRegisteredAsAContinuousPercentChannel)),
            (nameof(CurveEvaluatorTests.ContrastRecipePercentsMapOntoTheReportedRange), Sync(CurveEvaluatorTests.ContrastRecipePercentsMapOntoTheReportedRange)),
            (nameof(CurveEvaluatorTests.ContrastCapabilitiesAreMappedFromVcp0x12), Sync(CurveEvaluatorTests.ContrastCapabilitiesAreMappedFromVcp0x12)),
            (nameof(CurveEvaluatorTests.UnsupportedChannelIsReportedNotBuilt), Sync(CurveEvaluatorTests.UnsupportedChannelIsReportedNotBuilt)),
            (nameof(CurveEvaluatorTests.ColorTemperatureWithoutKelvinCodesIsUnavailable), Sync(CurveEvaluatorTests.ColorTemperatureWithoutKelvinCodesIsUnavailable)),
            (nameof(CurveEvaluatorTests.SuccessfulBuildCarriesNoWarning), Sync(CurveEvaluatorTests.SuccessfulBuildCarriesNoWarning)),
            (nameof(CurveEvaluatorTests.ColorTemperatureUsesTheResolverForBothEnds), Sync(CurveEvaluatorTests.ColorTemperatureUsesTheResolverForBothEnds)),
            (nameof(CurveEvaluatorTests.OnlyDamagedDocumentsMayBeRebuilt), Sync(CurveEvaluatorTests.OnlyDamagedDocumentsMayBeRebuilt)),
            (nameof(CurveSettingsStoreTests.Schema1To5MigrateToFalseWhilePreservingCurvesAsync), CurveSettingsStoreTests.Schema1To5MigrateToFalseWhilePreservingCurvesAsync),
            (nameof(CurveSettingsStoreTests.Schema6RestoresPerMonitorModeAsync), CurveSettingsStoreTests.Schema6RestoresPerMonitorModeAsync),
            (nameof(CurveSettingsStoreTests.MissingDocumentIsMissingAndDefaultsToManualAsync), CurveSettingsStoreTests.MissingDocumentIsMissingAndDefaultsToManualAsync),
            (nameof(CurveSettingsStoreTests.TwoMonitorsKeepIndependentModes), Sync(CurveSettingsStoreTests.TwoMonitorsKeepIndependentModes)),
            (nameof(CurveSettingsStoreTests.PerChannelSelectionAndManualEnableGateAreIndependent), Sync(CurveSettingsStoreTests.PerChannelSelectionAndManualEnableGateAreIndependent)),
            (nameof(CurvePageReduceTests.WrongIdentityAndStaleGenerationAreIgnored), Sync(CurvePageReduceTests.WrongIdentityAndStaleGenerationAreIgnored)),
            (nameof(CurvePageReduceTests.EveryActionProducesItsTransition), Sync(CurvePageReduceTests.EveryActionProducesItsTransition)),
            (nameof(CurvePageReduceTests.SwitchingMonitorsDoesNotLeakState), Sync(CurvePageReduceTests.SwitchingMonitorsDoesNotLeakState)),
            (nameof(CurvePageReduceTests.ReducerOutputMatchesThePersistedDocument), Sync(CurvePageReduceTests.ReducerOutputMatchesThePersistedDocument)),
            (nameof(CurvePageReduceTests.EvictionAndReinsertAllocateANewGeneration), Sync(CurvePageReduceTests.EvictionAndReinsertAllocateANewGeneration)),
            (nameof(CurvePageReduceTests.CanToggleAutoFollowsLoadStatus), Sync(CurvePageReduceTests.CanToggleAutoFollowsLoadStatus)),
            (nameof(CurvePageReduceTests.DuplicateLoadRequestsAreCoalesced), CurvePageReduceTests.DuplicateLoadRequestsAreCoalesced),
            (nameof(CurvePageReduceTests.SaveFailureKeepsPageReadyAndDirtyThenRetryClears), CurvePageReduceTests.SaveFailureKeepsPageReadyAndDirtyThenRetryClears),
            (nameof(CurvePageReduceTests.WritesAreSerializedPerMonitorAndOldWriteCannotOverwriteNewer), CurvePageReduceTests.WritesAreSerializedPerMonitorAndOldWriteCannotOverwriteNewer),
            (nameof(CurvePageReduceTests.FlushFailureKeepsMemoryStateAndALaterRetrySavesTheLatestSnapshot), CurvePageReduceTests.FlushFailureKeepsMemoryStateAndALaterRetrySavesTheLatestSnapshot),
            (nameof(MonitorNumberingTests.NumbersRunLeftToRightThenTopToBottom), Sync(MonitorNumberingTests.NumbersRunLeftToRightThenTopToBottom)),
            (nameof(MonitorNumberingTests.TiesBreakOnDisplayNameThenPhysicalIndex), Sync(MonitorNumberingTests.TiesBreakOnDisplayNameThenPhysicalIndex)),
            (nameof(MonitorNumberingTests.NumberingIsIndependentOfInputOrder), Sync(MonitorNumberingTests.NumberingIsIndependentOfInputOrder)),
            (nameof(MonitorNumberingTests.MirroredOutputsShareOneDesktopArea), Sync(MonitorNumberingTests.MirroredOutputsShareOneDesktopArea)),
            (nameof(MonitorNumberingTests.EmptyPlacementsProduceNoNumbers), Sync(MonitorNumberingTests.EmptyPlacementsProduceNoNumbers)),
            (nameof(MonitorNumberingTests.TryGetNumberFindsOnlyNumberedMonitors), Sync(MonitorNumberingTests.TryGetNumberFindsOnlyNumberedMonitors)),
            (nameof(MonitorEdidTests.MonitorNameDescriptorIsParsed), Sync(MonitorEdidTests.MonitorNameDescriptorIsParsed)),
            (nameof(MonitorEdidTests.NameStopsAtThePaddingTerminator), Sync(MonitorEdidTests.NameStopsAtThePaddingTerminator)),
            (nameof(MonitorEdidTests.EdidWithoutNameDescriptorHasNoName), Sync(MonitorEdidTests.EdidWithoutNameDescriptorHasNoName)),
            (nameof(MonitorEdidTests.GenericPlaceholderIsNotAModel), Sync(MonitorEdidTests.GenericPlaceholderIsNotAModel)),
            (nameof(MonitorEdidTests.RealNamesResolveAndBlankDoesNot), Sync(MonitorEdidTests.RealNamesResolveAndBlankDoesNot)),
            (nameof(MonitorEdidTests.MissingOrGenericModelFallsBackToTheDescription), Sync(MonitorEdidTests.MissingOrGenericModelFallsBackToTheDescription)),
            (nameof(MonitorEdidTests.IdentityDecodesManufacturerAndProduct), Sync(MonitorEdidTests.IdentityDecodesManufacturerAndProduct)),
            (nameof(MonitorEdidTests.IdentityRejectsAnInvalidManufacturerField), Sync(MonitorEdidTests.IdentityRejectsAnInvalidManufacturerField)),
            (nameof(MonitorEdidTests.MalformedEdidIsRejected), Sync(MonitorEdidTests.MalformedEdidIsRejected)),
            (nameof(MonitorCapabilityModelTests.ExampleResponseYieldsTheModel), Sync(MonitorCapabilityModelTests.ExampleResponseYieldsTheModel)),
            (nameof(MonitorCapabilityModelTests.LabelIsOptionalAndCaseInsensitive), Sync(MonitorCapabilityModelTests.LabelIsOptionalAndCaseInsensitive)),
            (nameof(MonitorCapabilityModelTests.WhitespaceIsIgnored), Sync(MonitorCapabilityModelTests.WhitespaceIsIgnored)),
            (nameof(MonitorCapabilityModelTests.EmptyOrMalformedSectionsAreRejected), Sync(MonitorCapabilityModelTests.EmptyOrMalformedSectionsAreRejected)),
            (nameof(MonitorCapabilityModelTests.PlaceholderValuesAreRejected), Sync(MonitorCapabilityModelTests.PlaceholderValuesAreRejected)),
            (nameof(MonitorCapabilityModelTests.MissingModelSectionYieldsNothing), Sync(MonitorCapabilityModelTests.MissingModelSectionYieldsNothing)),
            (nameof(MonitorCapabilityModelTests.NestedOrOversizedValuesAreRejected), Sync(MonitorCapabilityModelTests.NestedOrOversizedValuesAreRejected)),
            (nameof(MonitorCapabilityModelTests.TokenMustBeAWholeWord), Sync(MonitorCapabilityModelTests.TokenMustBeAWholeWord)),
            (nameof(MonitorCapabilityModelTests.LaterValidSectionIsUsed), Sync(MonitorCapabilityModelTests.LaterValidSectionIsUsed)),
            (nameof(RetryingMonitorBackendTests.TransientVcpFailureRetriesOnceThenSucceedsAsync), RetryingMonitorBackendTests.TransientVcpFailureRetriesOnceThenSucceedsAsync),
            (nameof(RetryingMonitorBackendTests.NonRetryableVcpFailureIsNotRetriedAsync), RetryingMonitorBackendTests.NonRetryableVcpFailureIsNotRetriedAsync),
            (nameof(RetryingMonitorBackendTests.TransientCapabilityFailureRetriesOnceAsync), RetryingMonitorBackendTests.TransientCapabilityFailureRetriesOnceAsync),
            (nameof(RetryingMonitorBackendTests.PersistentTransientFailureStopsAfterOneRetryAsync), RetryingMonitorBackendTests.PersistentTransientFailureStopsAfterOneRetryAsync),
            (nameof(RetryingMonitorBackendTests.PartialValuesCannotBecomeACompleteSnapshot), Sync(RetryingMonitorBackendTests.PartialValuesCannotBecomeACompleteSnapshot)),
            (nameof(RetryingMonitorBackendTests.FailedChannelStaysUnknownAndCannotWrite), Sync(RetryingMonitorBackendTests.FailedChannelStaysUnknownAndCannotWrite)),
            (nameof(RetryingMonitorBackendTests.CapabilityReadFailureRemainsUnknown), Sync(RetryingMonitorBackendTests.CapabilityReadFailureRemainsUnknown)),
            (nameof(SettingArbitrationTests.PriorityOrderIsAutomationOverCurve), SettingArbitrationTests.PriorityOrderIsAutomationOverCurve),
            (nameof(SettingArbitrationTests.LowerPriorityUpdateIsMaskedAndWritesNothing), SettingArbitrationTests.LowerPriorityUpdateIsMaskedAndWritesNothing),
            (nameof(SettingArbitrationTests.AutomationReplacementLeavesNoStaleFields), SettingArbitrationTests.AutomationReplacementLeavesNoStaleFields),
            (nameof(SettingArbitrationTests.CurveChannelRemovalOnlyAffectsItsOwnKey), SettingArbitrationTests.CurveChannelRemovalOnlyAffectsItsOwnKey),
            (nameof(SettingArbitrationTests.MonitorsAndSettingsStayIndependent), SettingArbitrationTests.MonitorsAndSettingsStayIndependent),
            (nameof(SettingArbitrationTests.ConcurrentUpdatesConvergeToTheLatestWinner), SettingArbitrationTests.ConcurrentUpdatesConvergeToTheLatestWinner),
            (nameof(SettingArbitrationTests.WriteFailureIsReportedAndNeverFaked), SettingArbitrationTests.WriteFailureIsReportedAndNeverFaked),
            (nameof(SettingArbitrationTests.OutputOverrideIsAppliedAfterTheWinnerAndNeverWins), SettingArbitrationTests.OutputOverrideIsAppliedAfterTheWinnerAndNeverWins),
            (nameof(SettingArbitrationTests.RemovingTheLastCandidateWritesNothing), SettingArbitrationTests.RemovingTheLastCandidateWritesNothing),
            (nameof(SettingArbitrationTests.ReplacingWithAnEmptyCandidateSetClearsTheSource), SettingArbitrationTests.ReplacingWithAnEmptyCandidateSetClearsTheSource),
            (nameof(SettingArbitrationTests.DisablingAutomationFallsBackToCurve), SettingArbitrationTests.DisablingAutomationFallsBackToCurve),
            (nameof(SettingArbitrationTests.AutomationWithoutFallbackLeavesNoCandidate), SettingArbitrationTests.AutomationWithoutFallbackLeavesNoCandidate),
            (nameof(SettingArbitrationTests.DisplayModeCandidateIsRemovedWithItsSource), SettingArbitrationTests.DisplayModeCandidateIsRemovedWithItsSource),
            (nameof(SettingArbitrationTests.ManualOneShotWritesWithoutCandidateAndDoesNotBlockAutomation), SettingArbitrationTests.ManualOneShotWritesWithoutCandidateAndDoesNotBlockAutomation),
            (nameof(SettingArbitrationTests.ManualWriteFailureStillInvalidatesAutomationCache), SettingArbitrationTests.ManualWriteFailureStillInvalidatesAutomationCache),
            (nameof(SettingArbitrationTests.ManualSourceCannotEnterArbitration), SettingArbitrationTests.ManualSourceCannotEnterArbitration),
            (nameof(SettingArbitrationTests.OutputOverrideWithoutBaseCandidateReturnsNoCandidate), SettingArbitrationTests.OutputOverrideWithoutBaseCandidateReturnsNoCandidate),
            (nameof(SettingArbitrationTests.FailedTrialRestoresThePreviousCandidate), SettingArbitrationTests.FailedTrialRestoresThePreviousCandidate),
            (nameof(SettingArbitrationTests.FailedTrialWithoutPreviousCandidateLeavesNoCandidate), SettingArbitrationTests.FailedTrialWithoutPreviousCandidateLeavesNoCandidate),
            (nameof(SettingArbitrationTests.RemovingOneMonitorSourceKeepsOtherMonitors), SettingArbitrationTests.RemovingOneMonitorSourceKeepsOtherMonitors),
            (nameof(SettingArbitrationTests.CurveRemovalUnderAHigherSourceWritesNothing), SettingArbitrationTests.CurveRemovalUnderAHigherSourceWritesNothing),
            (nameof(SettingWriterTests.HdrWriteWithoutReadbackSupportIsFailed), SettingWriterTests.HdrWriteWithoutReadbackSupportIsFailed),
            (nameof(SettingWriterTests.HdrWriteIsAppliedWhenReadbackMatches), SettingWriterTests.HdrWriteIsAppliedWhenReadbackMatches),
            (nameof(SettingWriterTests.VcpPercentReadFailureIsFailedNotThrown), SettingWriterTests.VcpPercentReadFailureIsFailedNotThrown),
            (nameof(SettingWriterTests.VcpPercentUsesDeviceMaximum), SettingWriterTests.VcpPercentUsesDeviceMaximum),
            (nameof(SettingWriterTests.VcpPercentReadbackMismatchIsFailed), SettingWriterTests.VcpPercentReadbackMismatchIsFailed),
            (nameof(SettingWriterTests.RgbGainIsWrittenAsOneAtomicValue), SettingWriterTests.RgbGainIsWrittenAsOneAtomicValue),
            (nameof(SettingWriterTests.StaleVcpCompletionIsRejected), Sync(SettingWriterTests.StaleVcpCompletionIsRejected)),
            (nameof(AutoDimPolicyTests.DefaultsAndValidation), Sync(AutoDimPolicyTests.DefaultsAndValidation)),
            (nameof(AutoDimPolicyTests.LayoutMapUsesHalfOpenRectangles), Sync(AutoDimPolicyTests.LayoutMapUsesHalfOpenRectangles)),
            (nameof(AutoDimPolicyTests.SingleMonitorIsAlwaysActiveAndNeverDims), Sync(AutoDimPolicyTests.SingleMonitorIsAlwaysActiveAndNeverDims)),
            (nameof(AutoDimPolicyTests.PointerGapKeepsTheLastActiveMonitor), Sync(AutoDimPolicyTests.PointerGapKeepsTheLastActiveMonitor)),
            (nameof(AutoDimPolicyTests.IdleTimeoutDimsOnceAndOnlyOnce), Sync(AutoDimPolicyTests.IdleTimeoutDimsOnceAndOnlyOnce)),
            (nameof(AutoDimPolicyTests.LeavingAMonitorRestartsItsIdlePeriod), Sync(AutoDimPolicyTests.LeavingAMonitorRestartsItsIdlePeriod)),
            (nameof(AutoDimPolicyTests.VanishedMonitorIsDroppedWithoutAWrite), Sync(AutoDimPolicyTests.VanishedMonitorIsDroppedWithoutAWrite)),
            (nameof(AutoDimPolicyTests.PolicyDimsTheIdleScreenThroughTheGateway), AutoDimPolicyTests.PolicyDimsTheIdleScreenThroughTheGateway),
            (nameof(AutoDimPolicyTests.PolicyDoesNotWriteWhenThePointerIsUnknown), AutoDimPolicyTests.PolicyDoesNotWriteWhenThePointerIsUnknown),
            (nameof(AutoDimPolicyTests.DisabledPolicyStaysIdleAndStopClearsOverrides), AutoDimPolicyTests.DisabledPolicyStaysIdleAndStopClearsOverrides),
            (nameof(AutoDimPolicyTests.WriteFailureIsReportedOnceAndDoesNotBlockOtherMonitors), AutoDimPolicyTests.WriteFailureIsReportedOnceAndDoesNotBlockOtherMonitors),
            (nameof(AutoDimPolicyTests.SettingsAreValidatedBeforeTheyAreSaved), AutoDimPolicyTests.SettingsAreValidatedBeforeTheyAreSaved),
            (nameof(AutoDimPolicyTests.SaveFailureIsReportedAndThePreviousSettingsStayInEffect), AutoDimPolicyTests.SaveFailureIsReportedAndThePreviousSettingsStayInEffect),
            (nameof(AutoDimPolicyTests.ConcurrentSetSettingsCallsCommitInCallOrder), AutoDimPolicyTests.ConcurrentSetSettingsCallsCommitInCallOrder),
            (nameof(AutoDimPolicyTests.StateSnapshotsStayUsableWhileTheLoopUpdatesThem), AutoDimPolicyTests.StateSnapshotsStayUsableWhileTheLoopUpdatesThem),
            (nameof(BrightnessOutputOverrideGatewayTests.CandidatePresentSetAndClearPassThrough), BrightnessOutputOverrideGatewayTests.CandidatePresentSetAndClearPassThrough),
            (nameof(BrightnessOutputOverrideGatewayTests.NoCandidateCapturesDimsAndRestoresRaw), BrightnessOutputOverrideGatewayTests.NoCandidateCapturesDimsAndRestoresRaw),
            (nameof(BrightnessOutputOverrideGatewayTests.RepeatSetDoesNotRecaptureSnapshot), BrightnessOutputOverrideGatewayTests.RepeatSetDoesNotRecaptureSnapshot),
            (nameof(BrightnessOutputOverrideGatewayTests.FailedManualDimClearsDanglingOverride), BrightnessOutputOverrideGatewayTests.FailedManualDimClearsDanglingOverride),
            (nameof(BrightnessOutputOverrideGatewayTests.ClearWithCandidateDiscardsSnapshot), BrightnessOutputOverrideGatewayTests.ClearWithCandidateDiscardsSnapshot),
            (nameof(BrightnessOutputOverrideGatewayTests.DimAboveCurrentIsClampedOnCandidatePath), BrightnessOutputOverrideGatewayTests.DimAboveCurrentIsClampedOnCandidatePath),
            (nameof(BrightnessOutputOverrideGatewayTests.DimAboveCurrentIsClampedOnNoCandidatePath), BrightnessOutputOverrideGatewayTests.DimAboveCurrentIsClampedOnNoCandidatePath),
            (nameof(BrightnessOutputOverrideGatewayTests.RepeatSetOnCandidatePathUsesSnapshotBasis), BrightnessOutputOverrideGatewayTests.RepeatSetOnCandidatePathUsesSnapshotBasis),
            (nameof(BrightnessOutputOverrideGatewayTests.CandidateVanishingMidDimRestoresSnapshotOnClear), BrightnessOutputOverrideGatewayTests.CandidateVanishingMidDimRestoresSnapshotOnClear),
            (nameof(BrightnessOutputOverrideGatewayTests.FailedReapplyRetainsSnapshotFromEarlierDim), BrightnessOutputOverrideGatewayTests.FailedReapplyRetainsSnapshotFromEarlierDim),
            (nameof(AutoDimPolicyTests.FailedClearIsRetriedOnLaterTicks), AutoDimPolicyTests.FailedClearIsRetriedOnLaterTicks),
            (nameof(AutoDimPolicyTests.StopThrowsWhenClearFailsAndRetryThenSucceeds), AutoDimPolicyTests.StopThrowsWhenClearFailsAndRetryThenSucceeds),
            (nameof(AutoDimPolicyTests.RemovedMonitorIsForgottenByGateway), AutoDimPolicyTests.RemovedMonitorIsForgottenByGateway),
            (nameof(BrightnessOutputOverrideGatewayTests.ForgetMonitorDropsSnapshotWithoutRestoreWrite), BrightnessOutputOverrideGatewayTests.ForgetMonitorDropsSnapshotWithoutRestoreWrite),
            (nameof(BrightnessOutputOverrideGatewayTests.ClearWithoutSnapshotDoesNotTouchCoordinator), BrightnessOutputOverrideGatewayTests.ClearWithoutSnapshotDoesNotTouchCoordinator)
        };

        var failures = 0;
        foreach (var check in checks)
        {
            try
            {
                await check.Run();
                Console.WriteLine($"PASS {check.Name}");
            }
            catch (Exception exception)
            {
                failures++;
                Console.Error.WriteLine($"FAIL {check.Name}: {exception}");
            }
        }

        Console.WriteLine($"{checks.Length - failures}/{checks.Length} contract checks passed.");
        return failures == 0 ? 0 : 1;
    }

    /// <summary>Adapts a synchronous check body to the runner's asynchronous shape.</summary>
    private static Func<Task> Sync(Action check)
        => () =>
        {
            check();
            return Task.CompletedTask;
        };
}
