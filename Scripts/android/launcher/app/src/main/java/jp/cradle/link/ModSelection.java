package jp.cradle.link;

final class ModSelection {
    final boolean gm;
    final boolean lua;

    ModSelection(boolean gm, boolean lua) {
        this.gm = gm;
        this.lua = lua;
    }

    /** bash arguments that run the bundled update script (assets/update-runtime.sh) for one release. */
    static String[] runtimeUpdateArguments(String script, String repository, String tag) {
        return new String[] {"-c", script, "update-runtime", repository, tag};
    }

    /** bash arguments that write the game's logcat to Download/InfiniteLoop/client.log. */
    static String[] clientLogArguments(String setup, String packageName) {
        return new String[] {setup, "client-log", packageName};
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
