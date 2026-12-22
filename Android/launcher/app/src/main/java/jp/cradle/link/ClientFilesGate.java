package jp.cradle.link;

/**
 * Whether the game-files buttons (check, repair, update) can run now, or the one reason why not. The same answer
 * enables the buttons and guards the command, so a button is never enabled for a command that would silently not run.
 */
final class ClientFilesGate {
    enum Reason {
        READY,
        /** A game-files job of this screen runs; its progress shows instead. */
        RUNNING,
        /** Termux is not installed: setup installs it. */
        TERMUX_MISSING,
        /** Termux is disabled in Android's app settings. */
        TERMUX_DISABLED,
        /** Setup was skipped or is unfinished: the tools the check runs with are not installed yet. */
        NO_RUNTIME,
        /** Another task that uses Termux or the game (MOD, game APK, server update, start or stop, uninstall) runs. */
        BUSY
    }

    private ClientFilesGate() { }

    static Reason check(boolean filesRunning, boolean otherTask, boolean termuxInstalled, boolean termuxDisabled,
                        boolean runtimeInstalled) {
        if (filesRunning) return Reason.RUNNING;
        if (!termuxInstalled) return Reason.TERMUX_MISSING;
        if (termuxDisabled) return Reason.TERMUX_DISABLED;
        if (!runtimeInstalled) return Reason.NO_RUNTIME;
        if (otherTask) return Reason.BUSY;
        return Reason.READY;
    }
}
