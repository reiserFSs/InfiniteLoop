# Infinite Loop for Android

Requires ARM64 Android, [Termux](https://github.com/termux/termux-app#installation), and [Shizuku](https://shizuku.rikka.app/download/). Root is not required.

1. Extract the ZIP into Downloads and install `Infinite-Loop.apk`.
2. Run `termux-setup-storage`, then `bash ~/storage/downloads/setup.sh install ~/storage/downloads/server-arm64.tar.gz` in Termux.
3. Set `allow-external-apps=true` in `~/.termux/termux.properties`. Grant Infinite Loop permission to run Termux commands and grant Termux Shizuku access.
4. Open Infinite Loop, select a region, start the server and VPN, and open PGR.

EN, JP, TW, KR, and CN are selectable. Only JP has been verified on a physical device.

To change client mods, stop PGR, keep the server and VPN running, select **GM Menu** and/or **Lua Mods**, and tap **Apply Mods**. Turning both off restores the original bundle. The database starts empty. Use **Export Logs** to collect failure logs.

When a newer launcher is published, a banner appears and **Download and install** fetches the APK, verifies its SHA-256, and opens the system installer to confirm (Android asks once to allow installs from Infinite Loop). The app checks at most every six hours. A release counts when its tag is `android-v<versionName>` (for example `android-v0.3.0`), it is not a draft or pre-release, and it has `Infinite-Loop.apk` and `SHA256SUMS` attached; `versionName` must increase. The APK must be signed with the same key as the installed app, otherwise Android refuses it and you must uninstall first. Releases are read from `updateRepository` in `Scripts/android/launcher/gradle.properties` (override with `-PupdateRepository=owner/name`).

To update the runtime, replace the extracted files and APK, then tap **Update Runtime**. The app reuses the single `infinite-loop` environment, preserves the database and custom MODs, and restarts the server.

## Build

Install .NET SDK, Android SDK 35, JDK 17+, and Gradle. Set `ASCNET_KEYSTORE`, `ASCNET_KEYSTORE_PASSWORD`, `ASCNET_KEY_ALIAS`, and `ASCNET_KEY_PASSWORD` in the environment. Run `pwsh Scripts/android/pack.ps1 -OutputDirectory <empty-directory>`. The output contains a signed release APK, ZIP, and SHA-256 manifest. Keep the signing key private.
