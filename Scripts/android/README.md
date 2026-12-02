# Infinite Loop for Android

Requires ARM64 Android, [Termux](https://f-droid.org/packages/com.termux/), and (only for client mods) [Shizuku](https://shizuku.rikka.app/download/); the app installs both for you. Root is not required. The server's own dependencies (.NET runtime, MongoDB, Python) are installed automatically inside Termux by the **Install server** step.

Install `Infinite-Loop.apk` and open it. The big button at the top always shows the one thing to do next:

1. **Install Termux** downloads Termux from its GitHub releases and opens the Android installer (the first time, Android asks you to allow installs from Infinite Loop). Tap Install and come back.
2. **Allow Termux control** asks for the permission that lets this app run commands in Termux.
3. **Copy command and open Termux** copies one short line and opens Termux. Wait for the `$` prompt, long-press, Paste, press Enter, tap Allow if Android asks for storage access, and come back. (Termux does not accept commands from other apps until this is done, and the server needs storage access; an app cannot do either for you.)
4. **I pasted it — continue** (and later **Install server**) downloads the server from this app's release, checks it, and installs it. It takes a few minutes.
5. **PLAY** starts the server and the VPN (Android asks you to allow the VPN once) and opens the game. Tap it again while it is working to cancel.

The region is picked from the PGR build installed on the phone; the controls below the big button are for changing it or running each part by hand.

To change client mods, stop PGR, keep the server and VPN running, select **GM Menu** and/or **Lua Mods**, and tap **Apply Mods**. Turning both off restores the original bundle. The database starts empty. Use **Export Logs** to collect failure logs.

When a newer launcher is published, a banner appears and **Download and install** fetches the APK, verifies its SHA-256, and opens the system installer to confirm (Android asks once to allow installs from Infinite Loop). The app checks at most every six hours. A release counts when its tag is `android-v<versionName>` (for example `android-v0.4.0`), it is not a draft or pre-release, and it has `Infinite-Loop.apk` and `SHA256SUMS` attached; `versionName` must increase. The APK must be signed with the same key as the installed app, otherwise Android refuses it and you must uninstall first. Releases are read from `updateRepository` in `Scripts/android/launcher/gradle.properties` (override with `-PupdateRepository=owner/name`).

To update the runtime (the server), tap **Update Runtime**. The app asks Termux to download `Infinite-Loop-Android.zip` from the release `android-v<installed versionName>` (the runtime always matches the installed app), checks it against that release's `SHA256SUMS`, and runs `setup.sh install` from it. Termux needs internet access, and the release must have `Infinite-Loop-Android.zip` and `SHA256SUMS` attached. The app reuses the single `infinite-loop` environment, preserves the database and custom MODs, and restarts the server. Install the new APK first (the banner does this), then tap **Update Runtime**.

## Publishing a release

Releases are built by the **Android release** workflow (Actions tab, *Run workflow*), which signs the APK, tags the release `android-v<version>` and attaches `Infinite-Loop.apk`, `SHA256SUMS` and `Infinite-Loop-Android.zip`. The app's updater only offers releases with that tag and those assets.

1. Raise `versionName` and `versionCode` in `launcher/app/build.gradle.kts`, commit, and merge to the default branch.
2. Once, add these repository secrets: `ASCNET_KEYSTORE_BASE64` (the release keystore on one line: `base64 -w0 release.jks`, or `[Convert]::ToBase64String([IO.File]::ReadAllBytes("release.jks"))`), `ASCNET_KEYSTORE_PASSWORD`, `ASCNET_KEY_ALIAS` and `ASCNET_KEY_PASSWORD`. Use the same keystore as earlier releases, otherwise Android refuses to update installed copies.
3. Run the workflow from the default branch with the same version. It stops if `versionName` differs, the tag exists, or a secret is missing.

The built app updates from the repository that publishes it, so a fork or upstream needs no change to `gradle.properties`.

## Build

Install .NET SDK, Android SDK 35, JDK 17+, and Gradle. Set `ASCNET_KEYSTORE`, `ASCNET_KEYSTORE_PASSWORD`, `ASCNET_KEY_ALIAS`, and `ASCNET_KEY_PASSWORD` in the environment. Run `pwsh Scripts/android/pack.ps1 -OutputDirectory <empty-directory>`. The output contains a signed release APK, ZIP, and SHA-256 manifest. Keep the signing key private.
