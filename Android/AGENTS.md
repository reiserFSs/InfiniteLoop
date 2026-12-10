# Infinite Loop Android Agent Guide

This guide belongs at `Android/AGENTS.md` and applies to `Android/` and its descendants. Read the repository-root `AGENTS.MD` first. Its protocol, persistence, generated-data, and shared-checkout rules remain in force. For Android-related changes outside this directory (server compatibility, packaging workflows, or shared resources), read this guide explicitly as well.

This project runs Infinite Loop on Android. The current architecture is a Java Android launcher, a Termux/PRoot ARM64 Linux runtime, the .NET 8 AscNet server, MongoDB, and a Python relay. Preserve the existing non-root, on-device experience. Treat the optional remote mode as a distinct mode, not as a substitute for a working local installation.

## Target users and failure-prevention doctrine

**Assume an extraordinarily error-prone, completely non-technical first-time user.** Design for a user who has never used a terminal, does not know what a server or permission is, may not read instructions at all, cannot interpret an error message, and will repeatedly press the wrong button, skip steps, or close the app at the worst possible moment. Do not rely on technical competence, careful reading, memory, patience, or a correct sequence of manual actions.

**Prevent failure before explaining it.** A failure that can reasonably be prevented, detected, automatically repaired, or made safely recoverable is an implementation defect, not a documentation problem. Every Android change MUST reduce or preserve the probability of setup, update, launch, and recovery failure. Do not require a support article to compensate for avoidable friction.

- Prefer a single guided action over a sequence of user-managed commands. Automate deterministic, safe work; request system consent only when needed. Never hide or bypass required consent. If user action is unavoidable, show exactly one next step, in plain language, with the expected result, then verify it automatically when the user returns.
- Detect prerequisites and incompatible environments before starting expensive or state-changing work: architecture, OS support, free storage, dependency versions, package visibility, required permissions, network availability, and verified release assets. A negative or unknown check must have an actionable outcome, not a crash or an indefinite spinner.
- Treat repeated taps, wrong-order actions, accidental cancellation, backgrounding, rotation, app/process death, reboot, revoked permissions, denied dialogs, missing callbacks, and stale state as normal inputs. Reject invalid transitions safely; make valid operations idempotent and resume or reconcile from observed state.
- Treat unstable Wi-Fi/mobile data, interrupted or partial downloads, corrupt archives, low storage, exhausted resources, occupied ports, conflicting VPNs, and vendor battery restrictions as expected failure conditions. Use bounded retries only for transient errors, verify integrity and readiness, and keep a usable recovery path. Never loop forever or repeatedly prompt after an explicit refusal.
- Do not ask the user to diagnose internal subsystems, edit configuration files, choose ABI-specific downloads, paste long command sequences, remember prior steps, or guess which component failed when the app can determine that itself. Keep a documented manual fallback for cases the OS or device makes impossible to automate.
- Disable, hide, or explain actions that cannot succeed in the current state. Prevent accidental destructive actions, clearly identify what data will be affected, require explicit confirmation, and preserve user data by default. Do not use reinstall, data clearing, or factory reset as routine troubleshooting.
- State the outcome and one concrete next action in short, localized text. Keep technical details and redacted diagnostics separate. Recovery must not require technical knowledge.
- For every new or modified user flow, enumerate the plausible ways it can fail or be misused. Add prevention or safe recovery for each foreseeable case; test the highest-impact cases before considering the change complete. If a constraint cannot be removed, detect it early, explain it clearly, and document the remaining risk.
- Do not weaken authentication, app sandboxing, checksum verification, privilege boundaries, or database protections to make setup appear easier. Reliability includes preserving data and truthful status, not merely reaching the next screen.

## Non-negotiable Android rules

- A normal local server install/start/stop must not require root, Shizuku, a PC, or an external game server. Shizuku is an optional, explicitly authorized dependency for client-file operations and diagnostics, not for the server itself.
- Preserve the user's database, accounts, custom mods, and configuration across reinstall, update, interrupted update, rollback, and recovery. Never erase them to make setup pass. Destructive maintenance requires explicit user confirmation and must not run against the active database.
- Never report success based solely on starting a process, sending an intent, opening an installer, or receiving an empty callback. Verify the actual operation result, service readiness, and installed state.
- Do not solve device-specific failures with hardcoded package IDs, absolute workstation paths, fixed delays, silent exceptions, fake success responses, or broad permission changes. Fix the shared cause and add a regression test.
- Preserve existing release compatibility, app identity, signing continuity, user-facing settings, and supported region selection unless the task explicitly requires a migration.

## Repository map

Paths below are relative to `Android/` unless otherwise stated. This guide assumes the Android subtree has been moved from `Scripts/android/` to `Android/`. During migration, apply these same rules to the existing subtree and use its actual path for build/test commands. Keep CI, packaging, tests, documentation, and cross-language references synchronized with the directory move; do not change on-device paths or package identities as a side effect.

- `launcher/app/src/main/java/jp/cradle/link/`: native Java application; `MainActivity` coordinates UI and operations. Keep independently testable state and business rules in small helper classes instead of adding unrelated logic to the activity.
- `SetupFlow.java`, `RuntimeState.java`, `ProgressSteps.java`, `ErrorHints.java`: first-run state, runtime status, progress mapping, and actionable failure messages (inside the Java directory above).
- `TermuxCommands.java`, `TermuxResultReceiver.java`, `Dependencies.java`: Termux command transport, results, and dependency handling; `GameProxyVpnService.java`: selected-game VPN lifecycle.
- `ClientPackages.java`, `ModSelection.java`: regional package selection and mod configuration; `PlayerAccounts.java`, `MongoClient.java`, `Bson.java`: account and database access.
- `AppUpdater.java`, `UpdateChecker.java`, `RuntimeUpdate.java`: app and server update coordination; `LogExport.java`, `LogZip.java`, `LogRedaction.java`: diagnostics and export.
- `launcher/app/src/main/AndroidManifest.xml` and `res/`: manifest, permissions, package visibility, and UI resources; `launcher/app/src/test/`: JVM regression tests.
- `launcher/app/src/main/assets/update-runtime.sh`: download, verification, cache, and runtime update entry point invoked by Termux.
- `setup.sh`: installation, guest runtime, process supervision, state/recovery, maintenance, and command dispatch; `relay.py`: game traffic relay.
- `runtime/modctl.py`, `runtime/rish/`, `moddetect/`: optional client mod handling and detection; `../Mods/` and `../Scripts/` helpers contain source mods and build tooling.
- `wheelhouse.py`, `debbundle.py`, `runtime/requirements.txt`, `pack.ps1`, `gradle.ps1`: dependency bundling, reproducible packaging, and build entry points.
- `tests/`: Python regression tests for distribution, relay, mod handling, release/update contracts, credentials, and progress.
- `../.github/workflows/android-ci.yml`, `../.github/workflows/android-release.yml`: Android CI and release contracts.
- `../AscNet.Test/Program.AndroidCompat.cs`, `../AscNet.Test/Program.AndroidGateTcp.cs`: shared server-side Android compatibility tests.

## Before coding

1. Read the relevant implementation, its caller, its existing tests, and `README.md`. For an interface change, inspect both ends (Java, shell, Python, server, or workflow as applicable).
2. Identify the affected mode, exact client region/package, Android version, architecture, runtime version, and operation phase when available. Distinguish observed facts from assumptions.
3. Reproduce the failure at the narrowest useful layer. Add a regression test that fails before the fix, then fix the root cause rather than the symptom.
4. Keep the change narrow. Preserve working paths and do not rewrite unrelated modules or alter shared server protocol rules to accommodate a launcher-only bug.
5. For a user-facing change, map the full path from a fresh install and from an existing installation. Identify every prerequisite, state transition, external operation, timeout, possible misuse, and recovery path. Prefer a deterministic check or safe automated recovery over another instruction the user must remember.

## Setup, lifecycle, and permissions

- `SetupFlow.next()` is the source of the primary action. Keep setup steps deterministic, resumable, and testable without Android framework objects where possible. A permission request is not a granted permission; recheck on return from system UI.
- Keep install, update, start, stop, cancel, and recovery coordinated across the activity, Termux, guest runtime, and VPN. Respect existing operation locks and callback/journal recovery; duplicate taps, stale callbacks, timeouts, and activity recreation must not start duplicate work.
- Distinguish `STOPPED`, `LOCAL`, `REMOTE`, `MAINTENANCE`, and `RECOVERY`. Validate remote origins using the existing parser. Do not infer mode or service health from a cached UI flag.
- Keep blocking I/O, downloads, database work, and process waits off the UI thread. Use bounded waits and cancellation, and clean up resources on every failure path. A service start is complete only when its required endpoints are ready; a stop is complete only when the required services have stopped.
- Respect Android foreground-service, VPN consent, package-visibility, storage-access, and Termux command-permission contracts. Keep normal runtime operations separate from optional Shizuku operations. Distinguish absent, stopped, unauthorized, timed out, and unknown dependency states where the evidence permits.
- Restrict VPN routing to the selected game as designed. Handle consent denial/revocation, service exit, conflicting VPNs, and cancellation without leaving a stale running state. Keep local services bound to their intended interfaces and preserve existing authentication.

## Regional clients, mods, and server compatibility

- EN, JP, TW, KR, and CN are distinct regional targets. Preserve store-build variants and detect the installed package rather than assuming one canonical ID per region. Keep `ClientPackages.java`, `AndroidManifest.xml` queries, `relay.py`, `runtime/modctl.py`, and relevant tests consistent.
- Keep optional mod operations explicit, repeatable, and reversible; preserve original and user-owned files. Do not treat selected toggles as proof that files were successfully applied. Keep client-specific resources and version-dependent behavior out of generic launcher logic.
- Do not claim a region/build is working without evidence. A recognized package, successful setup, and successful game login are different verification levels.
- Android server behavior belongs in the appropriate shared AscNet project, following root `AGENTS.MD`. Do not invent wire fields, embed captured responses, or change desktop behavior just to make an Android test pass.

## Runtime, data, and updates

- Preserve the host (Termux) versus guest (PRoot/Linux ARM64) boundary, including paths, binaries, environment, dependency manifests, and exit statuses. Do not assume desktop tools or host binaries run in the guest.
- Bundle the required ARM64 runtime dependencies through `wheelhouse.py`, `debbundle.py`, and release CI. Keep pinned Python dependencies and native ABI checks intact. The guest installation must not acquire unbundled dependencies from the network as a fallback.
- Treat downloaded archives as untrusted until verified against the release manifest. Keep checksum verification, archive validation, update locks, staging, recovery, and rollback intact. A failed or incomplete update must not replace a working install or mark itself complete.
- Preserve split-update support (`Infinite-Loop-Server.zip`, `Infinite-Loop-Runtime.zip`, `Infinite-Loop-Runtime.id`) and full-archive fallback for older releases. Reuse a runtime only when its identity and required contents are verified; replace the server payload when required.
- Keep database credential recovery non-destructive. Never log or export passwords, tokens, credentials, or sensitive raw account data. Do not access a real player database in tests; use isolated test fixtures/databases.

## UI, diagnostics, and support

- Show one clear next action, actual progress, and a useful recovery action on failure. Keep setup progress monotonic and map script phases through `ProgressSteps`; do not advance the UI to completion on an unverified operation.
- Keep all UI text short, direct, and actionable. Use plain words, concise labels, and one instruction at a time. For errors, state what failed and what to do next; omit background explanations, repeated instructions, and technical jargon. Put optional details in diagnostics, not the primary UI.
- Maintain native UI conventions and the existing design system (`UiKit`, `Widgets`, `Palette`, styles). Preserve accessibility, touch targets, and readability at large font/display sizes.
- When adding or changing user-facing strings, update `res/values/strings.xml` and its Japanese, Korean, Simplified Chinese, and Traditional Chinese variants. Preserve resource IDs, placeholder types/counts, and formatting semantics.
- Preserve structured phase/status/exit/line diagnostics across script and Java boundaries. For player reports, inspect launcher events, `install.log`, `start-cradle.log`, `relay.log`, `mongodb.log`, `mod-apply.log`, and `client.log`/`client-log.log` where present. Identify the earliest failed phase, not just the last visible error.
- Treat missing, stale, partial, and truncated logs as such. Keep log export bounded, redacted, and useful even if an optional diagnostic dependency is unavailable. Record the device/runtime/client versions and exact reproduction steps when known.

## Build and test

Run from the repository root. Current Android build configuration: Java 17 in CI, Gradle 8.10.2, Android SDK 35, minSdk 29, ARM64 runtime, and Python 3.12 in CI. Read the current Gradle files and workflows before changing these requirements.

```sh
# JVM unit tests and debug APK (same commands as Android CI)
gradle -p Android/launcher :app:testDebugUnitTest :app:assembleDebug --no-daemon --console=plain

# Python runtime/distribution regression tests
python -m pip install PyYAML==6.0.2 lz4==4.4.5
python -m unittest discover -s Android/tests

# Rust mod detector
cargo test --locked --manifest-path Android/moddetect/Cargo.toml

# Shell syntax checks (also run behavioral regression tests)
bash -n Android/setup.sh
bash -n Android/launcher/app/src/main/assets/update-runtime.sh
```

On Windows use `Android/gradle.ps1` as in the release workflow. For shared Android server changes, follow root `AGENTS.MD`, use an isolated MongoDB test database as required by the harness, and run the applicable selector:

```sh
dotnet run --project AscNet.Test/AscNet.Test.csproj -- --android-compat-only
dotnet run --project AscNet.Test/AscNet.Test.csproj -- --android-sdk-config-only
```

- Prefer focused tests first, then the relevant complete suite. Cover success, failure, repeated operation, invalid inputs, and interrupted/recovered state as applicable. Use mocked callbacks, temporary directories, and isolated state rather than modifying a real install.
- When changing package detection, progress, distribution, or update contracts, test the relevant cross-layer invariants as well as the local helper. For common server changes, follow the existing AscNet compatibility and full-harness rules.
- Apply a failure-injection matrix to affected flows: missing/denied/revoked permissions; dependency absent, stopped, or unreachable; double taps and overlapping operations; callback loss and process recreation; partial or corrupt download; insufficient storage; cancellation and reboot; service start/stop failure; existing-data update and rollback. Use deterministic fixtures or mocks where device testing is unavailable. Assert that the operation either completes correctly or reaches an actionable, safe state, with data intact and no false success.
- Check that a non-technical user can complete the affected flow without consulting external documentation except for an unavoidable OS-controlled step. Verify that every actionable failure has a localized next action, that progress is honest, and that retry does not duplicate work or destroy state.
- A passing JVM test, host test, or APK build is not proof of on-device behavior. Record actual verification separately from untested device/region combinations. When device testing is available, exercise fresh install, existing-data update, start/stop, cancel, and relevant permission-denied or recovery paths.

## Definition of done

Before delivery, confirm the following for every affected Android flow:

- [ ] Fresh and existing installations remain supported; preflight checks occur before mutation or long-running work.
- [ ] The next action is unambiguous and the user cannot accidentally start incompatible or overlapping operations.
- [ ] Success is independently verified; partial work, stale callbacks, and unexpected exits cannot display success.
- [ ] Anticipated failure and misuse paths have a bounded, non-destructive recovery or an actionable stop state.
- [ ] Repeated actions and interruption do not duplicate work, corrupt data, or require the user to start from scratch unnecessarily.
- [ ] Logs retain the first useful failure evidence without secrets, and UI messages explain what to do next.
- [ ] Relevant regression tests cover both success and failure; device/region results are distinguished from simulated or untested cases.

A feature is not complete merely because it works on the developer's phone. Record unresolved failures and limitations explicitly rather than moving them into support instructions or marking them as successful.

## Releases and change discipline

- Do not bump versions, publish releases, or modify signing configuration for an ordinary fix. Release only when requested. Read `launcher/app/build.gradle.kts`, `launcher/gradle.properties`, `pack.ps1`, and `.github/workflows/android-release.yml` at release time (paths from the repository root for the workflow).
- Maintain `applicationId` (`jp.cradle.link`) and signing-key continuity. Increase `versionName` and `versionCode` together for an authorized Android release; never commit a keystore or signing secrets.
- The workflow publishes `android-v<versionName>` and verifies the following six assets: `Infinite-Loop.apk`, `SHA256SUMS`, `Infinite-Loop-Android.zip`, `Infinite-Loop-Server.zip`, `Infinite-Loop-Runtime.zip`, and `Infinite-Loop-Runtime.id`. Preserve exact names and updater compatibility; verify SHA-256 and release metadata.
- The current Android release workflow uses `main` and publishes with `--latest=false` to keep desktop `releases/latest` behavior intact. Do not change that shared release contract without explicit maintainer direction. CI sets the publishing repository for the updater; do not hardcode a fork into shared code.
- Do not commit generated APKs, build outputs, runtime archives/dependency caches, signing material, private logs, game binaries, or player data. Update `README.md` when behavior, installation, troubleshooting, or packaging instructions change.
- Re-read shared files before editing. Do not revert other contributors' changes. Serialize builds that share outputs and avoid unrelated formatting. Do not commit or push without an explicit request.

## Related skills

Read `../.claude/skills/README.md` for the existing skill index and the matching `SKILL.md` before touching shared concerns:

- `ascnet-player-report-triage` for server-side diagnosis; supplement its PC log locations with the Android logs above.
- `ascnet-handler-checklist` and `pgr-packet-contract-reconstruction` for shared protocol changes.
- `ascnet-parallel-agent-work` and `ascnet-differential-full-harness` for shared checkout and regression coordination.
- `ascnet-installed-client-upgrade` and `pgr-lua-mods` for shared client-version and mod work; do not assume PC paths or tooling apply to Android.
- `ascnet-launcher-release` is a desktop release guide; for Android, follow this guide and `android-release.yml` instead.
