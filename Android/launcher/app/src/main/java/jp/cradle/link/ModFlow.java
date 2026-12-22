package jp.cradle.link;

/**
 * Decisions around a MOD apply or restore that do not need Android: when it may start, what a failed one proves about
 * the game's files, and which single button the MOD screen offers after it.
 */
final class ModFlow {
    private ModFlow() { }

    /** Another job that must finish before a MOD command may start; NONE when it may start now. */
    enum Wait {
        NONE,
        /** A MOD apply or restore already runs: the button shows its progress. */
        MOD,
        /** The server is being checked, stopped or installed again: its files and the MOD builder are replaced. */
        SERVER_UPDATE,
        /** The server's files or the shared folder are being deleted. */
        UNINSTALL,
        /** Game files are downloaded, checked or repaired: the same lock, and the same files, as a MOD change. */
        GAME_FILES,
        /** The game's own APK is staged or installed: its files are replaced under the MOD change. */
        GAME_INSTALL,
        /** Termux or Shizuku is being installed, or the server build is being looked up: a short wait. */
        OTHER
    }

    /** What must finish first, in the order the user would notice it. */
    static Wait waitFor(boolean modBusy, boolean serverUpdating, boolean uninstalling, boolean gameFiles, boolean gameInstalling,
                        boolean other) {
        if (modBusy) return Wait.MOD;
        if (serverUpdating) return Wait.SERVER_UPDATE;
        if (uninstalling) return Wait.UNINSTALL;
        if (gameFiles) return Wait.GAME_FILES;
        if (gameInstalling) return Wait.GAME_INSTALL;
        return other ? Wait.OTHER : Wait.NONE;
    }

    /** The line under the disabled MOD button that says what it waits for, or 0 when it says nothing (its label does). */
    static int waitMessage(Wait wait) {
        switch (wait) {
            case SERVER_UPDATE: return R.string.mod_wait_server_update;
            case UNINSTALL: return R.string.mod_wait_uninstall;
            case GAME_FILES: return R.string.mod_wait_game_files;
            case GAME_INSTALL: return R.string.mod_wait_game_install;
            case OTHER: return R.string.mod_wait_other;
            default: return 0;
        }
    }

    /** What setup.sh and modctl print when they stop before touching the game's files (lower case). */
    private static final String[] BEFORE_CHANGE = {
        // setup.sh: the MOD lock or the runtime files lock is held, or there is no server to build with.
        "mod operation lock is unavailable", "run install first", "start the server once before applying mods",
        // setup.sh: a chosen MOD was deleted since the list was read, or an older server does not know MODs chosen one by one.
        "a chosen mod is no longer on the phone", "invalid mod selection", "usage: bash setup.sh mod-apply",
        // setup.sh checks made before the game is stopped: package name, other jobs, server files, room, writable folder.
        "invalid game package name", "another mod operation is active", "another runtime update is still active",
        "server runtime is incomplete", "needed to change mods", "cannot write to /sdcard/download/infiniteloop",
        "could not clear the mod working folder", "termux runs in the phone's main user",
        // modctl: rish never reached Shizuku, so no command ran ("unavailable" is printed only for that).
        "\"unavailable\": true",
        // modctl discover: the game still runs, or its resource index is missing.
        "close pgr before changing mods", "game resource index is missing",
        // moddetect only reads the game's files: refused access, an index it cannot read, a scan that ran out of time.
        "cannot be read by shizuku", "format this mod checker does not know", "checking the game files takes long",
        "checking the game files took longer", "the game is still downloading or updating"};

    /**
     * Whether a failed MOD command's output proves that it stopped before it changed the game's files, so that the MOD
     * state saved before it still describes them. Anything else keeps the state pending: the files may be half changed.
     *
     * <p>A restore removes the MODs inside the detecting step, so only an apply may count that whole step as untouched;
     * staging and building never change the game, and installing does.
     */
    static boolean failedBeforeChange(String output, boolean restoring) {
        if (output == null || output.trim().isEmpty()) return false;
        if (ErrorHints.busy(output)) return true;
        String lower = output.toLowerCase(java.util.Locale.ROOT);
        for (String marker : BEFORE_CHANGE) if (lower.contains(marker)) return true;
        String phase = ErrorHints.phase(output);
        if (phase.equals("Staging original Lua bundle") || phase.equals("Building selected MODs")) return true;
        return !restoring && phase.equals("Detecting client Lua bundle");
    }

    /**
     * The MOD state to judge the game by. A pending state saved for an earlier install of the game (it was uninstalled
     * and installed again since, which deletes its files) no longer applies: the game is back to its original files.
     *
     * @param pendingInstall the game's first-install time saved with the pending state, or -1 when none was saved
     */
    static String effectiveState(String applied, long pendingInstall, long currentInstall) {
        if (!ModSelection.PENDING.equals(applied) || pendingInstall < 0 || pendingInstall == currentInstall) return applied;
        LogDetail.changed("state", "mods-pending-reinstalled", pendingInstall + "|" + currentInstall,
            "the unfinished MOD change was for an earlier install of the game (installed again since): its files are original");
        return null;
    }

    /** What a successful MOD command's answer can be recorded as. */
    enum Result {
        /** The same game build is installed: record what was applied. */
        RECORD,
        /** The game was updated or installed again while the command ran: its files are not what was applied. */
        GAME_CHANGED,
        /** The game was uninstalled while the command ran. */
        GAME_REMOVED,
        /** The answer does not say which game it was for (sent by an older version): nothing can be recorded. */
        UNKNOWN
    }

    static Result result(String commandPackage, boolean installed, long commandVersion, long version, long commandInstall,
                         long install) {
        if (commandPackage == null) return Result.UNKNOWN;
        if (!installed) return Result.GAME_REMOVED;
        return commandVersion == version && commandInstall == install ? Result.RECORD : Result.GAME_CHANGED;
    }

    /**
     * Whether the fix of the error shown on the MOD screen becomes its one main button. These fixes are a step that must
     * come before applying again (start Shizuku, free space, install the server again...); applying again before it
     * would only fail the same way. "Export Logs" and "Open MODs" are not: the main button stays "Try again".
     */
    static boolean fixLeads(ErrorHints.Fix fix) {
        if (fix == null) return false;
        switch (fix) {
            case ALLOW_TERMUX: case TERMUX_SETTINGS: case OPEN_TERMUX: case UPGRADE_TERMUX: case REPLACE_TERMUX:
            case OPEN_SHIZUKU: case REPLACE_SHIZUKU: case STORAGE: case SETUP: case START_SERVER: case UPDATE_SERVER:
            case SERVER_ADDRESS: case GET_GAME:
                return true;
            default:
                return false;
        }
    }

    /**
     * Every MOD switch is off and the records show nothing applied: "Apply" would only restore an original game, which ends
     * in "Applied" while nothing changed. The button waits for a switch instead. An unknown record (an older version saved
     * only the gate), or an older server connection MOD still in the game's files, keeps the button: a restore is needed.
     */
    static boolean nothingToApply(java.util.List<String> selected, ModSelection.Applied applied) {
        return selected != null && selected.isEmpty() && applied != null && applied.known && !applied.notApplied
            && applied.mods.isEmpty();
    }

    /** What a failed MOD command says about Shizuku, so the screen shows the Shizuku step instead of a stale "running". */
    enum Shizuku { UNCHANGED, STOPPED, UNAUTHORIZED }

    static Shizuku shizukuAfterFailure(String detail) {
        int hint = ErrorHints.messageFor("MOD_APPLY", detail == null ? "" : detail);
        if (hint == R.string.err_mod_shizuku_auth) return Shizuku.UNAUTHORIZED;
        return hint == R.string.err_mod_shizuku ? Shizuku.STOPPED : Shizuku.UNCHANGED;
    }
}
