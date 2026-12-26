package jp.cradle.link;

/**
 * What the uninstall screen shows as done or possible, from the launcher's records and the installed packages rather
 * than from taps in this screen, so a reopened screen or a restarted launcher shows the same thing.
 */
final class UninstallState {
    private UninstallState() { }

    /** What "Restore MODs" can do now. */
    enum Restore {
        /** The last MOD command restored the original client (or applied nothing). */
        DONE,
        /** The game is not installed, so there is nothing to restore. */
        NO_GAME,
        /** The launcher never changed this game's files. */
        NOTHING_APPLIED,
        /** The restore runs in the server's files, which were deleted. */
        NO_SERVER,
        /** The restore changes the game's files through Shizuku, which is not ready. */
        NEEDS_SHIZUKU,
        AVAILABLE
    }

    /**
     * @param appliedState the saved MOD state for the game ({@link ModSelection#CLEAN}, an older version's server
     *                     connection, {@link ModSelection#PENDING}, or null)
     * @param appliedMods the saved {@link ModSelection#modsState()}, or null when unknown (no record, or an older version)
     */
    static Restore restore(boolean gameInstalled, String appliedState, String appliedMods, boolean serverInstalled,
                           boolean shizukuRunning) {
        if (!gameInstalled) return Restore.NO_GAME;
        if (!ModSelection.PENDING.equals(appliedState)) {
            if (appliedState == null && appliedMods == null) return Restore.NOTHING_APPLIED;
            // Only a record that names the MODs can say none are left: an older version saved the state alone. An older
            // server connection MOD left in the game's files is restored too.
            if ("".equals(appliedMods) && (appliedState == null || ModSelection.CLEAN.equals(appliedState))) return Restore.DONE;
        }
        if (!serverInstalled) return Restore.NO_SERVER;
        return shizukuRunning ? Restore.AVAILABLE : Restore.NEEDS_SHIZUKU;
    }

    /**
     * Whether "Delete server data" must warn first: MODs are recorded as applied and "Restore MODs" can still remove them
     * (now, or once Shizuku runs). The restore runs in the server's files, so after the delete only reinstalling the game
     * removes them.
     */
    static boolean restoreFirst(Restore restore) {
        return restore == Restore.AVAILABLE || restore == Restore.NEEDS_SHIZUKU;
    }

    /**
     * Whether the server's data is gone: the uninstall screen's delete step finished and no runtime was installed or
     * reported since. Anything else keeps the step offered.
     */
    static boolean serverDataGone(boolean deleteStepFinished, boolean runtimeInstalled) {
        // Only the delete step itself proves the data is gone: "not installed" also covers a half-finished install or a
        // runtime whose check failed, whose files are still on the phone.
        return deleteStepFinished && !runtimeInstalled;
    }

    /** Where the runtime keeps its logs and MOD working files on shared storage. */
    static final String SHARED_FOLDER = "/sdcard/Download/InfiniteLoop";

    /**
     * The "Delete logs and temporary files" step, run by Termux's bash on {@code folder}. The database tool's file picker
     * opens where the launcher last picked a folder, which is often this one: the database and player copies saved there
     * (.ildb, .ilplayer) are the player's and stay, with the folders that hold them. Everything else goes.
     */
    static String sharedFilesScript(String folder) {
        // The lock a MOD change holds while it runs (setup.sh mod_operation_lock), also one started before the launcher restarted.
        // Emptied once held: this step does not record itself, so no MOD command takes it for an ended run's.
        return "if command -v flock >/dev/null; then mkdir -p -- \"$HOME/.cache\" "
            + "&& exec 6>>\"$HOME/.cache/infinite-loop-mod.lock\" || exit $?; "
            + "flock -n 6 || { echo 'Another MOD operation is active.' >&2; exit 1; }; : > \"$HOME/.cache/infinite-loop-mod.lock\"; fi; "
            + "d='" + folder + "'; [ -d \"$d\" ] || exit 0; "
            + "find \"$d\" -mindepth 1 ! -type d ! -iname '*.ildb' ! -iname '*.ilplayer' -delete || exit $?; "
            + "find \"$d\" -depth -type d -empty -delete";
    }
}
