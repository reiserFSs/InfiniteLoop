# InfiniteLoop

<img width="1500" height="500" alt="image" src="https://github.com/user-attachments/assets/4f627927-7078-49cb-9ce9-67244b87acbf" />



Play **Punishing: Gray Raven** on your own PC, against a private server that runs on your machine. InfiniteLoop is a branch of [AscNet](https://github.com/rafi1212122/AscNet).

This is a fan project, not an official service. Everything runs locally: your progress is stored on your computer, and there are no other players unless you share your server.

> **InfiniteLoop is free.** It runs on your own PC, and the only official source is this repository and its [releases](https://github.com/reiserFSs/InfiniteLoop/releases). If anyone charged you to play, to download it, or for access to a server they run, you were scammed. Please [report it](https://github.com/reiserFSs/InfiniteLoop/issues/new/choose) or tell us on [Discord](https://discord.gg/UVzx3rRkdK).

## What you need

- A Windows 10/11 PC (64-bit). macOS and Linux work through CrossOver or Wine.
- About 72 GB of free space if the launcher downloads the game for you.
- An internet connection for the first setup and the game download.

Game version **7.0.0** is supported, in these editions: English (Global), 繁體中文 (Taiwan), 한국어 (Korea), 日本語 (Japan) and 简体中文 (China).

## Getting started

1. Download `AscNetLauncher.zip` from the [latest release](https://github.com/reiserFSs/InfiniteLoop/releases/latest) and extract it to its own folder.
2. Run `AscNetLauncher.exe`.
3. Press **SELECT GAME** and choose a language and an install folder:
   - An empty folder: press **DOWNLOAD** to install the game.
   - A folder that already has the game (official launcher or Steam): press **ADOPT** to use it, or **UPDATE** if it's an older version.
4. Press **SETUP**. The first setup downloads the tools it needs and builds your local server, so it takes a while.
5. Press **PLAY**.
6. In the game's login screen, enter any email and password. The account is created the first time you use it; use the same details next time to get the same save.

After the first time, just open the launcher and press **PLAY**.

# Infinite Loop for Android

Runs the Infinite Loop server on your phone and points the game at it. Needs an ARM64 Android phone with the Punishing: Gray Raven client installed. Root is not required.

The server runs inside [Termux](https://f-droid.org/packages/com.termux/). Client mods also need [Shizuku](https://shizuku.rikka.app/download/). The app installs both for you; the server's own dependencies (.NET, MongoDB, Python) are installed inside Termux by the **Install server** step.

## Install with the app

Install `Infinite-Loop.apk` and open it. The big button at the top always shows the one thing to do next:

1. **Install Termux** downloads Termux and opens the Android installer. The first time, Android asks you to allow installs from Infinite Loop. Tap Install and come back.
2. **Allow Termux control** asks for the permission that lets this app run commands in Termux. Right after a Termux install the app started, the question opens by itself.
3. **Copy command and open Termux** copies one short line and opens Termux. The first time, Termux needs about a minute before it shows the `$` prompt; then long-press, Paste, press Enter, and tap Allow if Android asks for storage access. Termux refuses commands from other apps until this is done, and an app cannot do it for you.
4. Coming back to the app, it checks that the command ran and installs the server by itself; **I pasted it — continue** (later **Install server**) is the fallback. Before the first server install, Android asks to let Termux and Infinite Loop run in the background (if restricted). Allow both to reduce background interruptions; setup continues even if you decline. It downloads the server from this app's release, checks it and installs it. This takes a few minutes.
5. **PLAY** starts the server and the relay and opens the game. The relay redirects the game's traffic through Android's VPN service, so Android asks you once to allow a VPN connection. Tap it again while it is working to cancel.

The region is chosen from the game build installed on the phone. The list below the big button changes it.

## Install by hand

Use this when the app cannot reach Termux. Everything runs in Termux; no app is needed for the server itself.

1. In Termux, allow storage access and install the tools:

   ```sh
   termux-setup-storage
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
   grep ' Infinite-Loop-Android.zip$' SHA256SUMS | tr -d '\r' | sha256sum -c -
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

If a game update invalidates the Lua backup, **Apply Mods** verifies and restores the original before rebuilding.

Mods need Shizuku to be installed and running. The app shows **Install Shizuku** when it is missing. The server also sends the game its debug setting every time it starts; without it the game ignores the mods.

By hand, with the server and the relay running (use the package name of your region's client):

```sh
bash ~/.local/share/infinite-loop/setup.sh mod-list                      # the MODs you can choose
bash ~/.local/share/infinite-loop/setup.sh mod-apply <package> mods gm-menu,arena-forge
bash ~/.local/share/infinite-loop/setup.sh mod-apply <package> mods -    # restore the original game
```

## Updates

**App.** The app checks GitHub Releases each time it is opened. When a newer version exists, a banner appears and **Download and install** fetches the APK, verifies its SHA-256 and opens the Android installer. A release counts when its tag is `android-v<versionName>` (for example `android-v1.0.0`), it is not a draft or pre-release, and it has `Infinite-Loop.apk` and `SHA256SUMS` attached. `versionName` must increase. The APK must be signed with the same key as the installed app, otherwise Android refuses it and you must uninstall first. The repository to read is `updateRepository` in `Android/launcher/gradle.properties` (override with `-PupdateRepository=owner/name`).

**Server.** After the app is updated, **Update server** appears when the installed server is older than the app. It downloads `Infinite-Loop-Android.zip` from the release `android-v<app version>`, checks it against that release's `SHA256SUMS`, and runs `setup.sh install` from it, the same as the manual steps above. The database and custom mods are kept, and the server restarts. Termux needs internet access, and the release must have both files attached.

## Logs

**Export Logs** saves one text file with the app's recent events and these logs, when they exist:

- the server log (`start-cradle.log`), kept after a normal stop too
- the relay log (`relay.log`) and the MongoDB log (`mongodb.log`)
- the game's logcat (`client.log`), collected through Shizuku when you tap Export Logs. Export right after the problem, because Android keeps only recent lines.

The first time, the app asks you to pick `Download/InfiniteLoop`, where the server writes its logs. By hand, find the same files in that folder, or run `bash ~/.local/share/infinite-loop/setup.sh client-log <package>` to write `client.log`.

## Tips

- **Chat commands:** type `/help` in the in-game chat for commands that give currency, items, characters, levels and stage clears.
- **GM menu and client mods:** in the launcher, open **SETTINGS → CLIENT MODS**, switch on **Client mods (game debug mode)**, and enable the mods you want. Restart the game afterwards. The included GM menu opens with **Ctrl+Shift+D**. More in [Mods](Mods/README.md).
- **Repairing the game:** **SETTINGS → Game client…** has **VERIFY & REPAIR**, which re-checks every game file and re-downloads anything damaged. For the Global (EN) client it also restores the in-game patch files (`PGR_Data/StreamingAssets/document`: the newest audio, video and script patch) from Kuro's patch servers, so the game doesn't need to download them itself. That is about 3.7 GB the first time.

## What works

Most of the game is playable: story, characters and gear, gacha, shops, tasks, events, guilds, dorms, friends and the regular PvE modes.

Some things are missing or limited:

- **Multiplayer and co-op rooms** don't work yet.
- **Some older or minor events** have no server support.
- **A few rewards, shops and banners stay closed** because the game files don't contain the data needed to run them; [Docs/closed.md](Docs/closed.md) lists each one.
- **Event calendars:** the game files don't include the official event calendar, so some events are simply always open.

## Having a problem?

For quick questions and help from other players, join the **[InfiniteLoop Discord](https://discord.gg/UVzx3rRkdK)** and post in `#player-support`. Remove passwords and tokens (`ReconnectToken`, `access_token`) from logs before posting them anywhere. Staff never DM you first or ask for payment, and the launcher only comes from this repository's releases.

Confirmed, reproducible bugs go to [GitHub Issues](https://github.com/reiserFSs/InfiniteLoop/issues).

When you report a bug, include what you did, what happened, your game language, and these log files (`%LOCALAPPDATA%` is `C:\Users\<you>\AppData\Local`):

| Log | Where |
| --- | --- |
| Server | `%LOCALAPPDATA%\AscNetLauncher\local\logs\server.log` (the previous run is `server.previous.log`) |
| Launcher | `launcher.log`, next to `AscNetLauncher.exe` |
| Game patch | `ascnet-patch.log`, next to `PGR.exe` in the game folder |
| Game | the newest file in `%USERPROFILE%\AppData\LocalLow\kurogame\PGR\log\` |

If the game doesn't reach the login screen, the [player diagnostics guide](AscNet.Launcher/docs/player-diagnostics.md) explains what the patch log lines mean.

## For developers

Building the server, running it without the launcher, the protocol and feature notes, and the test suite are in the [developer guide](Docs/development.md). Repository rules for contributors and agents are in [AGENTS.md](AGENTS.md).
