# Infinite Loop for Android

Runs the Infinite Loop server on your phone and points the game at it. Needs an ARM64 Android phone with the Punishing: Gray Raven client installed. Root is not required. The server runs in Termux alone; client mods additionally need Shizuku running, which on a non-rooted phone is started through Wireless debugging and must be started again after a reboot, and Termux must be allowed in Shizuku (open Shizuku, tap Use Shizuku in terminal apps, then allow Termux).

The server runs inside [Termux](https://f-droid.org/packages/com.termux/). Client mods also need [Shizuku](https://shizuku.rikka.app/download/). The app installs both for you; the server's own dependencies (.NET, MongoDB, Python) are installed inside Termux by the **Install server** step.

## Install with the app

Install `Infinite-Loop.apk` and open it. The big button at the top always shows the one thing to do next:

1. **Install Termux** downloads Termux and opens the Android installer. The first time, Android asks you to allow installs from Infinite Loop; turn the switch on and come back, and the download continues by itself. Tap Install and come back.
2. **Allow Termux control** asks for the permission that lets this app run commands in Termux. Right after a Termux install the app started, the question opens by itself.
3. **Copy command and open Termux** copies one short line and opens Termux. The first time, Termux needs about a minute before it shows the `$` prompt; then long-press, Paste, press Enter, and tap Allow if Android asks for storage access. Termux refuses commands from other apps until this is done, and an app cannot do it for you.
4. Coming back to the app, it checks that the command ran and installs the server by itself; **I pasted it — continue** (later **Install server**) is the fallback. Before the first server install, Android asks to let Termux and Infinite Loop run in the background (if restricted). Allow both to reduce background interruptions; setup continues even if you decline. It downloads the server from this app's release, checks it and installs it. This takes a few minutes.
5. **PLAY** starts the server and the relay and opens the game, in one tap. The relay redirects the game's traffic through Android's VPN service, so Android asks you once to allow a VPN connection. Tap it again while it is working to cancel. Without the game installed, the button is **Get the game** (on the setup screen **Download the game**) and opens the official download page for your region.

   To play without opening the app first, long-press its icon and pick **PLAY**, or add the **PLAY** tile to Quick Settings.

The region is chosen from the game build installed on the phone, and follows a game of another region installed later if the chosen region has none. The list below the big button changes it.

## Install by hand

Use this when the app cannot reach Termux. Everything runs in Termux; no app is needed for the server itself.

1. In Termux, allow storage access and install the tools:

   ```sh
   ls /sdcard/Download >/dev/null 2>&1 || yes | termux-setup-storage
   pkg install -y curl unzip
   ```

2. Download the release archive and its checksums. Replace `1.1.1` with the version you want:

   ```sh
   cd ~
   base=https://github.com/reiserFSs/InfiniteLoop/releases/download/android-v1.1.1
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
The rolling server update includes the online-play program. Existing installations need a runtime release containing this support before server-only updates can replace it.

```sh
INFINITE_LOOP_ONLINE=1 bash ~/.local/share/infinite-loop/setup.sh start   # start with online play
bash ~/.local/share/infinite-loop/setup.sh offline                        # disconnect, the server keeps running
```

## Accounts

**Settings → Account** lists the accounts in the server database. Tap one to play as it, **Add account** creates one from a name alone, and sliding a row to the left (or long-pressing it) deletes the account with its game data and its entries in other players' lists and in guilds. The account in use cannot be deleted. The launcher edits the database directly, so only MongoDB has to be running.

## Updates

**App.** The app checks GitHub Releases for updates. Enable **Receive prerelease updates** on the update screen to include prereleases.

**Server.** **Update server** installs the newer server while keeping the database and custom mods.
