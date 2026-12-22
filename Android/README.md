# Infinite Loop for Android

Runs the Infinite Loop server on your phone and points the game at it. Needs an ARM64 Android phone with the Punishing: Gray Raven client installed. Root is not required. The server runs in Termux alone; client mods additionally need Shizuku running, which on a non-rooted phone is started through Wireless debugging and must be started again after a reboot, and Termux must be allowed in Shizuku (open Shizuku, tap Use Shizuku in terminal apps, then allow Termux).

The server runs inside [Termux](https://f-droid.org/packages/com.termux/). Client mods also need [Shizuku](https://shizuku.rikka.app/download/). The app installs both for you; the server's own dependencies (.NET, MongoDB, Python) are installed inside Termux by the **Install server** step.

## Install with the app

Install `Infinite-Loop.apk` and open it. The big button at the top always shows the one thing to do next:

1. **Install Termux** downloads Termux and opens the Android installer. The first time, Android asks you to allow installs from Infinite Loop; turn the switch on and come back, and the download continues by itself. Tap Install and come back.
2. **Allow Termux control** asks for the permission that lets this app run commands in Termux. Right after a Termux install the app started, the question opens by itself.
3. **Copy command and open Termux** copies one short line and opens Termux. The first time, Termux needs about a minute before it shows the `$` prompt; then long-press, Paste, press Enter, and tap Allow if Android asks for storage access. Termux refuses commands from other apps until this is done, and an app cannot do it for you.
4. Coming back to the app, it checks that the command ran and installs the server by itself; **I pasted it — continue** (later **Install server**) is the fallback. It downloads the server from this app's release, checks it and installs it. This takes a few minutes.
5. **PLAY** starts the server and the relay and opens the game, in one tap. The relay redirects the game's traffic through Android's VPN service, so Android asks you once to allow a VPN connection. Tap it again while it is working to cancel. Without the game installed, the button is **Get the game** (on the setup screen **Download the game**) and opens the official download page for your region.

   To play without opening the app first, long-press its icon and pick **PLAY**, or add the **PLAY** tile to Quick Settings.

When something fails, the message under the button says what happened and, when you can fix it yourself, shows one button that does it (Allow, Open Termux settings, Fix in Termux, Open Shizuku, VPN settings, Free up space, Set up, Restart Server, Open MOD settings, Get the game); otherwise it offers Export Logs. The message shows no error codes: long-press it to copy the code and details for a support request, and Export Logs includes them too. On Android 13 and later the app asks once to show notifications, so a pending install and a running relay stay visible.

The region is chosen from the game build installed on the phone, and follows a game of another region installed later if the chosen region has none. The list below the big button changes it.

## Install by hand

Use this when the app cannot reach Termux. Everything runs in Termux; no app is needed for the server itself.

1. In Termux, allow storage access and install the tools:

   ```sh
   ls /sdcard/Download >/dev/null 2>&1 || yes | termux-setup-storage
   pkg install -y curl unzip
   ```

2. Download the release archive and its checksums. Replace `1.0.6` with the version you want:

   ```sh
   cd ~
   base=https://github.com/reiserFSs/InfiniteLoop/releases/download/android-v1.0.6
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

Stop the game, keep the server and the relay running, switch each MOD on or off, and tap **Apply Mods**. Turning every MOD off restores the original game files. Restart the game afterwards. Put your own MODs in Termux's `~/.local/share/infinite-loop/Mods` folder, one folder with a `mod.json` per MOD.

Mods need Shizuku to be installed and running. The app shows **Install Shizuku** when it is missing. The server also sends the game its debug setting every time it starts; without it the game ignores the mods.

By hand, with the server and the relay running (use the package name of your region's client):

```sh
bash ~/.local/share/infinite-loop/setup.sh mod-list                      # the MODs you can choose
bash ~/.local/share/infinite-loop/setup.sh mod-apply <package> mods gm-menu,arena-forge
bash ~/.local/share/infinite-loop/setup.sh mod-apply <package> mods -    # restore the original game
```

## Online play

Turn it on in **Settings › Online play**, then tap **PLAY**. To add a friend, exchange friend codes on the same screen.

```sh
INFINITE_LOOP_ONLINE=1 bash ~/.local/share/infinite-loop/setup.sh start   # start with online play
bash ~/.local/share/infinite-loop/setup.sh offline                        # disconnect, the server keeps running
```

## Accounts

**Settings → Account** lists the accounts in the server database. Tap one to play as it, **Add account** creates one from a name alone, and sliding a row to the left (or long-pressing it) deletes the account with its game data and its entries in other players' lists and in guilds. The account in use cannot be deleted. The launcher edits the database directly, so only MongoDB has to be running.

## Updates

**App.** The app checks GitHub Releases each time it is opened. When a newer version exists, a banner appears and **Download and install** fetches the APK, verifies its SHA-256 and opens the Android installer. A release counts when its tag is `android-v<versionName>` (for example `android-v1.5.2`), it is not a draft or pre-release, and it has `Infinite-Loop.apk` and `SHA256SUMS` attached. `versionName` must increase. The APK must be signed with the same key as the installed app, otherwise Android refuses it and you must uninstall first. The repository to read is `updateRepository` in `Android/launcher/gradle.properties` (override with `-PupdateRepository=owner/name`).

While Android is handling an APK install, the launcher keeps the install buttons reserved without waiting for the package installer on its UI thread. If the installer loses its result, the launcher reconciles the session automatically when it is open again.

**Server.** After the app is updated, **Update server** appears when the installed server is older than the app. It downloads `Infinite-Loop-Android.zip` from the release `android-v<app version>`, checks it against that release's `SHA256SUMS`, and runs `setup.sh install` from it, the same as the manual steps above. The database and custom mods are kept, and the server restarts. Termux needs internet access, and the release must have both files attached.

## Diagnostic APK signing

On this diagnostic branch, `adb shell am start -n jp.cradle.link/.DiagnosticSignerActivity` opens a file picker. Pick an APK, then choose where to save the signed copy. The game signing key stays in AndroidKeyStore on the phone; the activity requires `android.permission.DUMP`, which the ADB shell has on the tested device. Remove this entry point before a public release.

For local C++ iterations, push a built `libred_tide_shield.so` to `/sdcard/Android/data/jp.cradle.link/files/libred_tide_shield.so` and run the local game patch again. The launcher validates and uses that file when present; without it, the bundled shield is used. For the JP crash probe, put the verified Frida Gadget 17.27.4 ARM64 library at `/sdcard/Android/data/jp.cradle.link/files/libfrida-gadget.so` (SHA-256 `4b7d3eaf5d5a3dc605bd460a6b4d38bae5db7aeb1b09a216e22ed5886782f4b2`). The local patch adds it to the game's ARM64 split and enables `debuggable` in the game manifest. Set `debug.redtide.frida=1` before starting the game to load Gadget on a C++ shield background thread; its default listener waits on device localhost port 27042 until attached. Keep the property at `0` outside a diagnostic session. For the hook A/B, `debug.redtide.mode=2` skips `pthread_create` tracking, and `mode=3` also skips the anort sleep hook; the signal patch and URL hook remain active in both. Set `debug.redtide.tree_probe=1` for a dynamic-signature VM tree lookup probe that logs unmapped nodes before the original lookup runs; leave it unset for normal play. This is for a private diagnostic build only.

## Logs

**Export Logs** saves one text file with the app's recent events and these logs, when they exist:

- the server log (`start-cradle.log`), kept after a normal stop too
- the relay log (`relay.log`) and the MongoDB log (`mongodb.log`)
- the server update log (`update-runtime.log`): every download with its HTTP status, size, time and retries, each checksum, unpack and install step, and the free space before and after
- the game's logcat (`client.log`), collected through Shizuku when you tap Export Logs. Export right after the problem, because Android keeps only recent lines.

The command logs (`start-cradle.log`, `install.log` and the others) begin with the phone's details (Android version, model, Termux and package versions, CPU, memory, free space, limits) and add timestamped diagnostic lines such as `2026-01-31T12:34:56.789+0900 [termux/step] ...`: how long each step took, how every important program ended, each service's memory and open files every 10 minutes, every restart and stop, and on a failure where it happened with the end of each service log. These lines never hold passwords, tokens or URL queries, and the app's own messages do not show them. Sizes stay bounded: a command log is cut back to its first 64 KiB past 3 MiB (the rest goes to `NAME.log.1` in Termux's cache); the service logs move to `NAME.log.1` past 5 MiB at the next start, or past 16 MiB while the server runs; `update-runtime.log` moves to `update-runtime.log.1` past 2 MiB.

The first time, the app asks you to pick `Download/InfiniteLoop`, where the server writes its logs. By hand, find the same files in that folder, or run `bash ~/.local/share/infinite-loop/setup.sh client-log <package>` to write `client.log`.

The app's own part of the export also holds a snapshot of the phone's state (Android and app versions, memory, storage, battery and power limits, network kind, Termux and game packages and their installers) and the launcher's log from earlier runs: why Android ended earlier processes (Android 11+), crashes, freezes of the screen, memory and heat warnings, network changes and changes to Termux, Shizuku or the game. It holds no account names, phone numbers, device serials, network names or addresses.

## Publishing a release

Releases are built by the **Android release** workflow, which signs the APK, tags the release `android-v<version>` and attaches `Infinite-Loop.apk`, `SHA256SUMS` and `Infinite-Loop-Android.zip`. The app's updater only offers releases with that tag and those assets.

1. Once, add these repository secrets: `ASCNET_KEYSTORE_BASE64` (the release keystore on one line: `base64 -w0 release.jks`, or `[Convert]::ToBase64String([IO.File]::ReadAllBytes("release.jks"))`), `ASCNET_KEYSTORE_PASSWORD`, `ASCNET_KEY_ALIAS` and `ASCNET_KEY_PASSWORD`. Use the same keystore as earlier releases, otherwise Android refuses to update installed copies.
2. Raise `versionName` and `versionCode` in `launcher/app/build.gradle.kts`, commit, and push or merge to `main`. The workflow triggers automatically on push to `main` whenever `android-v<versionName>` does not exist yet (otherwise it skips cleanly), or it can be triggered manually from the Actions tab (*Run workflow*).

The built app updates from the repository that publishes it, so a fork or upstream needs no change to `gradle.properties`.

## Build

Prepare the ARM64 runtime dependencies using the steps in `.github/workflows/android-release.yml`. On Linux ARM64 with Python 3.12, build the static mod detector, build and check the wheelhouse, and build the signed-index Ubuntu/MongoDB DEB set. Copy the detector, `wheels/`, `requirements.lock`, and `debs/` into `Android/runtime/`.

On Windows, install the .NET SDK, Android SDK 35, JDK 17+, and PowerShell. Set `ASCNET_KEYSTORE`, `ASCNET_KEYSTORE_PASSWORD`, `ASCNET_KEY_ALIAS`, and `ASCNET_KEY_PASSWORD` in the environment. Run `pwsh Android/pack.ps1 -OutputDirectory <empty-directory>`. The output contains a signed release APK, ZIP, and SHA-256 manifest. Keep the signing key private.

## CN HTTPS relay (requires root)

The unmodified CN client (`com.kurogame.haru.hero` 7.0.0) fetches `config.tab` over HTTPS (`prod-zspns-txcdn.kurogame.com:443`, falling back to `prod-zspns-volccdn.kurogame.com:443` when port `443` is blocked) and calls KuroSDK (`sdkapi.kurogame.com:443`). Because its release `network_security_config.xml` restricts `src="user"` certificates to `debug-overrides`, intercepting those HTTPS endpoints **requires a rooted Android device (or rooted emulator) with the mitmproxy CA installed in the system trust store**.

By default, `setup.sh` runs `mitmdump` with `--ignore-hosts '.*'` and `relay.py` ignores HTTPS so non-root devices keep working normally. On a rooted device with the mitmproxy system CA installed, opt in by setting `CRADLE_RELAY_HTTPS=1` before starting the server:

```sh
CRADLE_RELAY_HTTPS=1 bash setup.sh start
```

When `CRADLE_RELAY_HTTPS=1`, `mitmdump` TLS-intercepts only `prod-zspns-txcdn.kurogame.com`, `prod-zspns-volccdn.kurogame.com`, `prod-zspnsalicdn.kurogame.com`, `sdkapi.kurogame.com`, and `sdkapi.kurogame.xyz`, while `relay.py` rewrites CN `config.tab` `ServerListStr` URLs and forwards allowed CN SDK paths to `http://127.0.0.1:8080`.

> Note: End-to-end device verification on a rooted Android device with a system CA has not yet been performed (no rooted Android device is currently available); code-level certificate pinning in the CN client is also unverified.
