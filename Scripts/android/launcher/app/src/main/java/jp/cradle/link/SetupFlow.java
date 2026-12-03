package jp.cradle.link;

/**
 * The first-run wizard: from what is installed and granted, decide the single next action the primary button
 * offers. Free of Android types so the order and wording are unit-testable.
 */
final class SetupFlow {
    enum Step {
        TERMUX_MISSING("1 · Install Termux", "Downloads Termux. Tap Install on the next screen.", true),
        TERMUX_PERMISSION("2 · Allow Termux control", "Tap Allow on the next screen.", true),
        TERMUX_BOOTSTRAP("3 · Copy command and open Termux", "Wait for the $ prompt, long-press, Paste, Enter. Tap Allow if asked.", true),
        TERMUX_CONFIRM("4 · I pasted it — continue", "Installs the server. This takes a few minutes.", true),
        RUNTIME("Install server", "Downloads and installs the server. This takes a few minutes.", true),
        NO_CLIENT("Install Punishing: Gray Raven first", "No game client was found on this phone.", false),
        PLAY("PLAY", "Starts the server and relay, then opens the game.", true),
        CANCEL("Cancel", "Starting… tap to cancel.", true),
        BUSY("Working…", "Please wait.", false);

        final String label;
        final String hint;
        final boolean enabled;

        Step(String label, String hint, boolean enabled) {
            this.label = label;
            this.hint = hint;
            this.enabled = enabled;
        }
    }

    static final class State {
        boolean termuxInstalled;
        boolean termuxPermission;
        /** Termux accepts commands from this app (allow-external-apps is on), proven by a command that worked. */
        boolean termuxReady;
        boolean bootstrapOpened;
        boolean runtimeInstalled;
        boolean clientInstalled;
        boolean busy;
        boolean playing;
    }

    /**
     * Termux refuses commands from other apps until allow-external-apps is set, and an app cannot set it for
     * Termux, so the user runs this one harmless line once. It also asks for Termux's storage permission, which
     * setup.sh needs for /sdcard/Download/InfiniteLoop (logs and Mod staging). Everything after that is done by the launcher.
     */
    static final String BOOTSTRAP_COMMAND =
        "termux-setup-storage; mkdir -p ~/.termux && { grep -qx 'allow-external-apps=true' ~/.termux/termux.properties 2>/dev/null"
            + " || echo 'allow-external-apps=true' >> ~/.termux/termux.properties; }; termux-reload-settings";

    private SetupFlow() { }

    /** True until Termux, its permission, its command access and the server are all in place: the full-screen wizard. */
    static boolean setupPending(State state) {
        return !state.termuxInstalled || !state.termuxPermission || !state.termuxReady || !state.runtimeInstalled;
    }

    static Step next(State state) {
        if (state.playing) return Step.CANCEL;
        if (state.busy) return Step.BUSY;
        if (!state.termuxInstalled) return Step.TERMUX_MISSING;
        if (!state.termuxPermission) return Step.TERMUX_PERMISSION;
        if (!state.termuxReady) return state.bootstrapOpened ? Step.TERMUX_CONFIRM : Step.TERMUX_BOOTSTRAP;
        if (!state.runtimeInstalled) return Step.RUNTIME;
        if (!state.clientInstalled) return Step.NO_CLIENT;
        return Step.PLAY;
    }
}
