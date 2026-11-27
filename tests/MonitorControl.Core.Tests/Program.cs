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
            (nameof(CurveEvaluatorTests.OnlyDamagedDocumentsMayBeRebuilt), Sync(CurveEvaluatorTests.OnlyDamagedDocumentsMayBeRebuilt))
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