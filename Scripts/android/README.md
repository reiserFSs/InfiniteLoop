# Infinite Loop for Android

64-bit ARM Android and [Termux](https://github.com/termux/termux-app#installation) are required. No root needed.

1. Install `Infinite-Loop.apk`. Copy `setup.sh`, `server-arm64.tar.gz`, and the `runtime` directory to Downloads.
2. In Termux, run `termux-setup-storage`, then `bash ~/storage/downloads/setup.sh install ~/storage/downloads/server-arm64.tar.gz`.
3. Enable `allow-external-apps=true` in `~/.termux/termux.properties` and grant Infinite Loop the [Run commands in Termux](https://github.com/termux/termux-app/wiki/RUN_COMMAND-Intent) permission. Open Infinite Loop and tap **Start Server**.

Client MOD files are placed with the bundled Shizuku `rish` CLI; no root is used. Install and start [Shizuku](https://shizuku.rikka.app/download/), then allow Termux in Shizuku. Verify access with:

```sh
bash ~/.local/share/infinite-loop/setup.sh mod-probe com.herogame.gplay.punishing.grayraven.jp
```

The command writes, reads, and removes a marker under the selected client's `files/Lua/Matrix`. Run actual MOD apply/remove commands only while Infinite Loop Server and VPN are active.

The same button starts and stops MongoDB, the server, and the local relay. **Export Logs** reads `Downloads/InfiniteLoop`. The database starts empty. The relay handles the Android config request on `127.0.0.1:18084`; start VPN from the app before opening a supported PGR client.

## Build

With .NET SDK, Android SDK 35, JDK 17+, and Gradle 8.10.2 installed, run `pwsh Scripts/android/pack.ps1 -OutputDirectory <directory>` from the repository root.
