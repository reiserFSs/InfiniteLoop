package jp.cradle.link;

/**
 * The first-run wizard: from what is installed and granted, decide the single next action the primary button
 * offers. Free of Android types so the order and wording are unit-testable.
 */
final class SetupFlow {
    enum Step {
        TERMUX_MISSING("1 · Install Termux", "Downloads Termux. Tap Install on the next screen.", true, R.string.step_termux_missing, R.string.step_termux_missing_hint),
        TERMUX_PERMISSION("2 · Allow Termux control", "Tap Allow on the next screen.", true, R.string.step_termux_permission, R.string.step_termux_permission_hint),
        TERMUX_BOOTSTRAP("3 · Copy command and open Termux", "Wait for the $ prompt, long-press, Paste, Enter. Tap Allow if asked.", true, R.string.step_termux_bootstrap, R.string.step_termux_bootstrap_hint),
        TERMUX_CONFIRM("4 · I pasted it — continue", "Installs the server. This takes a few minutes.", true, R.string.step_termux_confirm, R.string.step_termux_confirm_hint),
        RUNTIME("Install server", "Downloads and installs the server. This takes a few minutes.", true, R.string.step_runtime, R.string.step_runtime_hint),
        NO_CLIENT("Install Punishing: Gray Raven first", "No game client was found on this phone.", false, R.string.step_no_client, R.string.step_no_client_hint),
        PLAY("PLAY", "Starts the server and relay, then opens the game.", true, R.string.step_play, R.string.step_play_hint),
        CANCEL("Cancel", "Starting… tap to cancel.", true, R.string.step_cancel, R.string.step_cancel_hint),
        BUSY("Working…", "Please wait.", false, R.string.step_busy, R.string.step_busy_hint);

        final String label;
        final String hint;
        final boolean enabled;
        /** The same texts as string resources, in the device's language; label and hint stay as the English reference. */
        final int labelRes;
        final int hintRes;

        Step(String label, String hint, boolean enabled, int labelRes, int hintRes) {
            this.label = label;
            this.hint = hint;
            this.enabled = enabled;
            this.labelRes = labelRes;
            this.hintRes = hintRes;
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
     * setup.sh needs for /sdcard/Download/InfiniteLoop (logs and Mod staging). It asks only when shared storage is not
     * readable yet: termux-setup-storage stops at a (y/n) question when ~/storage already exists, hence the yes. Everything after that is done by the launcher.
     */
    static final String BOOTSTRAP_COMMAND =
        "ls /sdcard/Download >/dev/null 2>&1 || yes | termux-setup-storage; mkdir -p ~/.termux && { grep -qx 'allow-external-apps=true' ~/.termux/termux.properties 2>/dev/null"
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
