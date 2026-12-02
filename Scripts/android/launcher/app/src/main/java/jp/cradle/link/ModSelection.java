package jp.cradle.link;

final class ModSelection {
    final boolean gm;
    final boolean lua;

    ModSelection(boolean gm, boolean lua) {
        this.gm = gm;
        this.lua = lua;
    }

    static String[] runtimeUpdateArguments() {
        return new String[] {"/sdcard/Download/InfiniteLoop/setup.sh", "install",
            "/sdcard/Download/InfiniteLoop/server-arm64.tar.gz"};
    }

    static boolean restartAfterRuntimeUpdate(boolean success) {
        return success;
    }

    String[] setupArguments(String setup, String packageName) {
        return new String[] {
            setup,
            "mod-apply",
            packageName,
            gm ? "1" : "0",
            lua ? "1" : "0"
        };
    }
}
