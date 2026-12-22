package jp.cradle.link;

/**
 * What the first-run setup screen shows (see WizardViewTest): its title, which of the four steps it is on and how that
 * step reads, its one main button and whether it can be tapped, and the quieter extras around it. The screen draws
 * this; it decides nothing itself. The order of the checks is the one the setup screen always used: a finished setup
 * names itself first, a running install draws its phases, a failed install offers a retry.
 */
final class WizardView {
    /** The chain's steps: Termux, Allow, Paste, Server. */
    static final int STEPS = 4;

    enum Title { TERMUX, ALLOW, PASTE, CONFIRM, SERVER, NO_CLIENT, READY, INSTALLING, FAILED }

    enum Primary {
        /** The setup step's own button (SetupFlow decides what it does). */
        STEP,
        /** Setup is done: closes the wizard (and plays when the home action would). */
        GET_STARTED,
        /** The first install failed: install again. */
        RETRY,
        /** Nothing to press: the install runs, or this phone cannot run the server. */
        NONE
    }

    static final class State {
        /** The step the wizard is on (MainActivity.wizardBase). */
        SetupFlow.Step base = SetupFlow.Step.TERMUX_MISSING;
        /** What the button does now (MainActivity.wizardStep): a check or a busy state can stand in for the base step. */
        SetupFlow.Step step = SetupFlow.Step.TERMUX_MISSING;
        boolean finished;
        /** A server install runs (any update phase). */
        boolean installing;
        boolean failed;
        /** The install failed because this phone cannot run the server: a retry would only fail the same way. */
        boolean deviceUnsupported;
        /** Termux or Shizuku is downloading: the button shows its progress. */
        boolean dependencyBusy;
        /** A download of an app can start now (MainActivity.canInstallAppUpdate). */
        boolean canInstallApp;
        /** The game's download page is being looked up. */
        boolean distributionLoading;
        /** An error is shown. */
        boolean error;
    }

    final Title title;
    /** The chain's step (0..3), or 4 once every step is done or the game is missing. */
    final int segment;
    /** How the current step reads: ATTENTION waits for the user, WORKING runs, BAD failed, GOOD all done. */
    final StatusTone current;
    /** "Step n of 4" over the title, or 0 when no step is current. */
    final int stepNumber;
    final Primary primary;
    final boolean primaryEnabled;
    /** The command to paste, shown over the button on the paste step. */
    final boolean command;
    /** "Copy again" under the button on the "Did you paste it?" step. */
    final boolean recopy;
    final boolean skip;
    /** The install's phases as rows under the card. */
    final boolean phases;
    /** The failed install's Export Logs as a full button; elsewhere it is a quiet link at the bottom. */
    final boolean exportButton;
    /** The step's error under its button, with its fix. */
    final boolean stepError;
    /** The download bar under the button while Termux or Shizuku downloads. */
    final boolean dependencyBar;

    private WizardView(Title title, int segment, StatusTone current, Primary primary, boolean primaryEnabled, State state) {
        this.title = title;
        this.segment = segment;
        this.current = current;
        this.stepNumber = segment < STEPS ? segment + 1 : 0;
        this.primary = primary;
        this.primaryEnabled = primaryEnabled;
        boolean step = primary == Primary.STEP;
        this.command = step && state.base == SetupFlow.Step.TERMUX_BOOTSTRAP;
        this.recopy = step && state.base == SetupFlow.Step.TERMUX_CONFIRM;
        this.skip = step && !state.dependencyBusy;
        this.phases = state.installing;
        this.exportButton = !state.installing && !state.finished && state.failed;
        this.stepError = step && !state.dependencyBusy && state.error;
        this.dependencyBar = step && state.dependencyBusy;
    }

    static WizardView of(State state) {
        Title title;
        int segment;
        switch (state.base) {
            case TERMUX_MISSING: title = Title.TERMUX; segment = 0; break;
            case TERMUX_PERMISSION: title = Title.ALLOW; segment = 1; break;
            case TERMUX_BOOTSTRAP: title = Title.PASTE; segment = 2; break;
            case TERMUX_CONFIRM: title = Title.CONFIRM; segment = 2; break;
            case RUNTIME: title = Title.SERVER; segment = 3; break;
            default: title = Title.NO_CLIENT; segment = 4; break;
        }
        StatusTone current = StatusTone.ATTENTION;
        if (state.finished) {
            title = Title.READY;
            segment = 4;
            current = StatusTone.GOOD;
        } else if (state.installing) {
            title = Title.INSTALLING;
            segment = 3;
            current = StatusTone.WORKING;
        } else if (state.failed) {
            // This is the first install: "update failed" would name something the player never started.
            title = Title.FAILED;
            segment = 3;
            current = StatusTone.BAD;
        }
        Primary primary;
        boolean enabled = true;
        if (state.installing) {
            primary = Primary.NONE;
            enabled = false;
        } else if (state.finished) {
            primary = Primary.GET_STARTED;
        } else if (state.failed) {
            // A phone that cannot run the server gets no "Try again": it would only fail the same way.
            primary = state.deviceUnsupported ? Primary.NONE : Primary.RETRY;
            enabled = !state.deviceUnsupported;
        } else {
            primary = Primary.STEP;
            SetupFlow.Step step = state.step;
            // While a check runs the button says so and takes no second tap; its answer moves the wizard on. BUSY (a
            // start or an update runs) has nothing to press: greyed out, never a button that does nothing.
            enabled = !state.dependencyBusy && step != SetupFlow.Step.CHECKING && step != SetupFlow.Step.BUSY
                && (step != SetupFlow.Step.TERMUX_MISSING || state.canInstallApp)
                && !(step == SetupFlow.Step.NO_CLIENT && state.distributionLoading);
        }
        return new WizardView(title, segment, current, primary, enabled, state);
    }
}
