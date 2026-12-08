package jp.cradle.link;

final class ModSelection {
    final boolean gm;
    final boolean lua;
    final String gateMode;
    final String gateOrigin;

    ModSelection(boolean gm, boolean lua) {
        this(gm, lua, "off", "");
    }

    ModSelection(boolean gm, boolean lua, String gateMode, String gateOrigin) {
        this.gm = gm;
        this.lua = lua;
        this.gateMode = gateMode;
        this.gateOrigin = gateOrigin;
    }

    boolean restoring() { return !gm && !lua && gateMode.equals("off"); }

    String gateState() { return gateMode + "|" + gateOrigin; }

    static boolean gateMatches(String applied, boolean enabled, boolean remote, String origin) {
        String mode = enabled ? (remote ? "remote" : "local") : "off";
        String target = mode.equals("local") ? "http://127.0.0.1:8080" : mode.equals("remote") ? RuntimeState.origin(origin == null ? "" : origin) : "";
        return target != null && (mode + "|" + target).equals(applied);
    }

    static boolean gateMatches(String applied, boolean enabled, boolean remote, String origin, long savedVersion, long currentVersion, long savedInstall, long currentInstall) {
        return gateMatches(applied, enabled, remote, origin)
            && (!enabled || savedVersion >= 0 && savedVersion == currentVersion && savedInstall >= 0 && savedInstall == currentInstall);
    }

    /** bash arguments that run the bundled update script (assets/update-runtime.sh) for one release. */
    static String[] runtimeUpdateArguments(String script, String repository, String tag) {
        return new String[] {"-c", script, "update-runtime", repository, tag};
    }

    /** bash arguments that write the game's logcat to Download/InfiniteLoop/client.log. */
    static String[] clientLogArguments(String setup, String packageName) {
        return new String[] {setup, "client-log", packageName};
    }

    static String[] clientLogArguments(String setup, String packageName, String captureId) {
        return new String[] {setup, "client-log", packageName, captureId};
    }

    static boolean restartAfterRuntimeUpdate(boolean success) {
        return success;
    }

    String[] setupArguments(String setup, String packageName) {
        if (!gateMode.equals("off")) return new String[] {setup, "mod-apply", packageName, gm ? "1" : "0", lua ? "1" : "0", gateMode, gateOrigin};
        return new String[] {
            setup,
            "mod-apply",
            packageName,
            gm ? "1" : "0",
            lua ? "1" : "0"
        };
    }
}
