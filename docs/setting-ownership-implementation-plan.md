# Manual and Automated Setting Ownership Plan

## Goal

Separate user commands from continuously active automation. Manual actions always issue the requested hardware command immediately and are not retained as arbitration candidates or history. Automated sources retain only their current desired values and compete by priority for each monitor setting.

## Ownership and priority

- Manual commands: control-panel changes, explicit profile application, and ICC/RGB actions from the color panel. These use the typed setting writers directly under the existing per-monitor gate.
- Automated source 1: foreground-application profile automation.
- Automated source 2: curve scheduling. A channel is active when its curve channel is enabled and its curve task is running. The automatic/manual curve mode chooses the curve shape; disabling solar mode still schedules the saved manual curve.
- Reserve priority 0 for inactive-monitor dimming. Do not implement this source in this change. (Implemented later via the brightness output override gateway in `BrightnessOutputOverrideGateway`, merged on `integration/arbitration-auto-dim`; see `docs/inactive-monitor-auto-dim-plan.md` §7–§8.)
- Priority applies per monitor and setting key. A foreground profile suppresses a curve only for keys both sources provide; unrelated keys remain active.

## State and write flow

- Keep coordinator candidates only for automated sources. Remove Manual candidates, automatic Manual-baseline capture, and manual writes from candidate arbitration.
- Manual actions call the registered writer directly, report that write's result, and invalidate the coordinator's applied-value cache for the affected key. This ensures the next automated refresh can overwrite a manual command even when its target equals the last automated target.
- Publishing or replacing an automated source updates its retained candidate set. The coordinator dispatches only the highest-priority candidate for each key; lower candidates remain available but do not write while masked.
- When foreground automation is disabled, no longer matches, targets a missing profile, or changes to a profile that omits previously supplied keys, remove its old candidates. Reconcile only those affected keys so the highest active lower-priority source (normally Curve) is dispatched once. If no automated candidate remains, leave the hardware at its current value; do not restore a remembered manual value.
- When a curve is disabled, paused, invalidated, or removed, revoke its candidate under that monitor's gate. If a higher source still owns the key, its output remains effective; otherwise do not synthesize a manual fallback.
- Preserve display-mode trial confirmation/rollback. Failed trials restore the source's last confirmed automated candidate; manual display-mode actions remain one-shot commands and do not become coordinator state.

## Implementation areas

- Refactor `SettingSource` / `SettingPriority` and `SettingCoordinator` to represent foreground automation and curves as the only active arbitration sources, with priority 1 over 2 and a reserved, inactive priority 0.
- Add a one-shot manual dispatch path in `ControlViewModel.Settings.cs`; route VCP controls, explicit profile application, HDR/display mode controls, ICC profile selection/restoration, and RGB calibration through it.
- Keep profile automation and curve publishing/revocation on the coordinator path. Ensure profile replacement and automation shutdown reconcile only the changed keys and retain lower candidates while masked.
- Remove manual-baseline service wiring and Manual-winner checks that are no longer part of arbitration. Keep device serialization and readback validation in the existing typed writers.
- Update README, UI-DESIGN, and plan documentation to describe manual one-shot commands, per-key automated priority, and the absence of automatic restoration to prior manual values.

## Acceptance checks

- A manual write succeeds immediately even while foreground automation or a curve is active; no Manual candidate is retained.
- The next automated event can overwrite that manual value. If the automated output equals the prior automated cache, the manual write's cache invalidation still causes the output to be sent.
- For the same key, foreground automation wins over Curve; Curve continues on keys absent from the foreground profile.
- Removing a foreground candidate refreshes the active Curve candidate once for that key. Removing the last automated candidate performs no synthetic manual write.
- Disabling, pausing, or invalidating a curve removes its candidate, while an active higher-priority candidate remains effective.
- Profile replacement clears stale keys, and failed display-mode trials preserve the last confirmed candidate.
- Run Core contract checks and the incremental solution build. Do not claim physical-monitor or Linux validation unless separately performed.

## Constraints

- Preserve existing profile and curve document formats; no schema migration is planned.
- Do not implement inactive-monitor dimming (priority 0) in this task.
- Do not commit changes as part of the implementation.
