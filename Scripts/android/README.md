# Infinite Loop for Android

64-bit ARM Android and [Termux](https://github.com/termux/termux-app#installation) are required. No root needed.

1. Install `Infinite-Loop.apk`. Copy `setup.sh` and `server-arm64.tar.gz` to Downloads.
2. In Termux, run `termux-setup-storage`, then `bash ~/storage/downloads/setup.sh install ~/storage/downloads/server-arm64.tar.gz`.
3. Enable `allow-external-apps=true` in `~/.termux/termux.properties` and grant Infinite Loop the [Run commands in Termux](https://github.com/termux/termux-app/wiki/RUN_COMMAND-Intent) permission. Open Infinite Loop and tap **Start Server**.

The same button starts and stops the server. **Export Logs** reads `Downloads/InfiniteLoop`. The database starts empty. Connect a client that supports configuring a local server to `127.0.0.1:8080` (SDK) and `127.0.0.1:2335` (game). This package leaves Android network settings alone.

## Build

With .NET SDK, Android SDK 35, JDK 17+, and Gradle 8.10.2 installed, run `pwsh Scripts/android/pack.ps1 -OutputDirectory <directory>` from the repository root.
