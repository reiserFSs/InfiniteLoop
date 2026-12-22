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
     * Whether the server's data is gone: the uninstall screen's delete step finished and no runtime was installed or
     * reported since. Anything else keeps the step offered.
     */
    static boolean serverDataGone(boolean deleteStepFinished, boolean runtimeInstalled) {
        // Only the delete step itself proves the data is gone: "not installed" also covers a half-finished install or a
        // runtime whose check failed, whose files are still on the phone.
        return deleteStepFinished && !runtimeInstalled;
    }
}
