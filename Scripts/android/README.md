# Infinite Loop for Android

Runs the Infinite Loop server on your phone and points the game at it. Needs an ARM64 Android phone with the Punishing: Gray Raven client installed. Root is not required. The server runs in Termux alone; client mods additionally need Shizuku running, which on a non-rooted phone is started through Wireless debugging and must be started again after a reboot, and Termux must be allowed in Shizuku (open Shizuku, tap Use Shizuku in terminal apps, then allow Termux).

The server runs inside [Termux](https://f-droid.org/packages/com.termux/). Client mods also need [Shizuku](https://shizuku.rikka.app/download/). The app installs both for you; the server's own dependencies (.NET, MongoDB, Python) are installed inside Termux by the **Install server** step.

## Install with the app

Install `Infinite-Loop.apk` and open it. The big button at the top always shows the one thing to do next:

1. **Install Termux** downloads Termux and opens the Android installer. The first time, Android asks you to allow installs from Infinite Loop. Tap Install and come back.
2. **Allow Termux control** asks for the permission that lets this app run commands in Termux.
3. **Copy command and open Termux** copies one short line and opens Termux. Wait for the `$` prompt, long-press, Paste, press Enter, and tap Allow if Android asks for storage access. Termux refuses commands from other apps until this is done, and an app cannot do it for you.
4. **I pasted it — continue** (later **Install server**) downloads the server from this app's release, checks it and installs it. This takes a few minutes.
5. **PLAY** starts the server and the relay and opens the game. The relay redirects the game's traffic through Android's VPN service, so Android asks you once to allow a VPN connection. Tap it again while it is working to cancel.

The region is chosen from the game build installed on the phone. The list below the big button changes it.

## Install by hand

Use this when the app cannot reach Termux. Everything runs in Termux; no app is needed for the server itself.

1. In Termux, allow storage access and install the tools:

   ```sh
   ls /sdcard/Download >/dev/null 2>&1 || yes | termux-setup-storage
   pkg install -y curl unzip
   ```

2. Download the release archive and its checksums. Replace `1.0.0` with the version you want:

   ```sh
   cd ~
   base=https://github.com/reiserFSs/InfiniteLoop/releases/download/android-v1.0.0
   curl -fLO "$base/Infinite-Loop-Android.zip"
   curl -fLO "$base/SHA256SUMS"
   ```

3. Check the archive. The command must print `Infinite-Loop-Android.zip: OK`:

   ```sh
   tr -d '\r' < SHA256SUMS | grep ' Infinite-Loop-Android.zip$' | sha256sum -c -
   ```

4. Unpack it and install the server. This takes a few minutes and needs internet access:

   ```sh
   unzip -q Infinite-Loop-Android.zip -d infinite-loop-android
   bash infinite-loop-android/setup.sh install infinite-loop-android/server-arm64.tar.gz
   ```

5. Start and stop the server, or check which parts are running:

   ```sh
   bash ~/.local/share/infinite-loop/setup.sh start
   bash ~/.local/share/infinite-loop/setup.sh stop
   bash ~/.local/share/infinite-loop/setup.sh status
   ```

   `start` keeps running in that Termux session. Leave it open, or run it from a second session. `status` prints `127.0.0.1:<port> online` for MongoDB (27017), AscNet (8080 and 2335) and the relay (18084).

Running step 4 again updates the server. It keeps the database and your own mods. The APK is installed separately like any other app; the app and the server should be the same version.

## Client mods

Stop the game, keep the server and the relay running, switch **GM Menu** and/or **Lua Mods** on or off, and tap **Apply Mods**. Turning both off restores the original game files. Restart the game afterwards.

Mods need Shizuku to be installed and running. The app shows **Install Shizuku** when it is missing. The server also sends the game its debug setting every time it starts; without it the game ignores the mods.

By hand, with the server and the relay running (use the package name of your region's client):

```sh
bash ~/.local/share/infinite-loop/setup.sh mod-apply <package> <gm:0|1> <lua:0|1>
```

## Accounts

**Settings → Account** lists the accounts in the server database. Tap one to play as it, **Add account** creates one from a name alone, and sliding a row to the left (or long-pressing it) deletes the account with its game data and its entries in other players' lists and in guilds. The account in use cannot be deleted. The launcher edits the database directly, so only MongoDB has to be running.

## Updates

**App.** The app checks GitHub Releases each time it is opened. When a newer version exists, a banner appears and **Download and install** fetches the APK, verifies its SHA-256 and opens the Android installer. A release counts when its tag is `android-v<versionName>` (for example `android-v1.0.0`), it is not a draft or pre-release, and it has `Infinite-Loop.apk` and `SHA256SUMS` attached. `versionName` must increase. The APK must be signed with the same key as the installed app, otherwise Android refuses it and you must uninstall first. The repository to read is `updateRepository` in `Scripts/android/launcher/gradle.properties` (override with `-PupdateRepository=owner/name`).

**Server.** After the app is updated, **Update server** appears when the installed server is older than the app. It downloads `Infinite-Loop-Android.zip` from the release `android-v<app version>`, checks it against that release's `SHA256SUMS`, and runs `setup.sh install` from it, the same as the manual steps above. The database and custom mods are kept, and the server restarts. Termux needs internet access, and the release must have both files attached.

## Logs

**Export Logs** saves one text file with the app's recent events and these logs, when they exist:

- the server log (`start-cradle.log`), kept after a normal stop too
- the relay log (`relay.log`) and the MongoDB log (`mongodb.log`)
- the game's logcat (`client.log`), collected through Shizuku when you tap Export Logs. Export right after the problem, because Android keeps only recent lines.

The first time, the app asks you to pick `Download/InfiniteLoop`, where the server writes its logs. By hand, find the same files in that folder, or run `bash ~/.local/share/infinite-loop/setup.sh client-log <package>` to write `client.log`.

## Publishing a release

Releases are built by the **Android release** workflow, which signs the APK, tags the release `android-v<version>` and attaches `Infinite-Loop.apk`, `SHA256SUMS` and `Infinite-Loop-Android.zip`. The app's updater only offers releases with that tag and those assets.

1. Once, add these repository secrets: `ASCNET_KEYSTORE_BASE64` (the release keystore on one line: `base64 -w0 release.jks`, or `[Convert]::ToBase64String([IO.File]::ReadAllBytes("release.jks"))`), `ASCNET_KEYSTORE_PASSWORD`, `ASCNET_KEY_ALIAS` and `ASCNET_KEY_PASSWORD`. Use the same keystore as earlier releases, otherwise Android refuses to update installed copies.
2. Raise `versionName` and `versionCode` in `launcher/app/build.gradle.kts`, commit, and push or merge to `master`. The workflow triggers automatically on push to `master` whenever `android-v<versionName>` does not exist yet (otherwise it skips cleanly), or it can be triggered manually from the Actions tab (*Run workflow*).

The built app updates from the repository that publishes it, so a fork or upstream needs no change to `gradle.properties`.

## Build

Prepare the ARM64 runtime dependencies using the steps in `.github/workflows/android-release.yml`. On Linux ARM64 with Python 3.12, build the static mod detector, build and check the wheelhouse, and build the signed-index Ubuntu/MongoDB DEB set. Copy the detector, `wheels/`, `requirements.lock`, and `debs/` into `Scripts/android/runtime/`.

On Windows, install the .NET SDK, Android SDK 35, JDK 17+, and PowerShell. Set `ASCNET_KEYSTORE`, `ASCNET_KEYSTORE_PASSWORD`, `ASCNET_KEY_ALIAS`, and `ASCNET_KEY_PASSWORD` in the environment. Run `pwsh Scripts/android/pack.ps1 -OutputDirectory <empty-directory>`. The output contains a signed release APK, ZIP, and SHA-256 manifest. Keep the signing key private.
