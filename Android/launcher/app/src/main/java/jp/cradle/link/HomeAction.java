package jp.cradle.link;

/**
 * The home screen's one main button: what it says, whether it can be pressed and what it does. Free of Android types,
 * so every state the screen can be in is unit-tested. PLAY is the whole path (server, relay, game), never a separate
 * "start the server" step the user must follow with a second tap.
 */
final class HomeAction {
    /** What a press does. NONE is a button shown greyed out while other work runs. */
    enum Action { PLAY, CANCEL_PLAY, SET_UP, GET_GAME, NONE }

    /** The label shown, mapped to a string resource by {@link #labelRes()}. */
    enum Label { PLAY, TRY_AGAIN, CANCEL, SET_UP, GET_GAME, STARTING, STOPPING, UPDATING, ACCOUNTS, MODS }

    static final class State {
        /** A PLAY is under way (server, accounts, relay, then the game). */
        boolean playing;
        /** A restart was asked for from an error, and the game opens once it is ready. */
        boolean playAfterRestart;
        boolean updating;
        /** The server is starting or stopping. */
        boolean starting;
        boolean stopping;
        /** Accounts are being listed, switched or deleted; the database is in use for it. */
        boolean accountWork;
        /** Termux, which runs the server and the relay, is installed. */
        boolean termuxInstalled = true;
        /** MOD files are being applied or restored; the game must not open over a half-written bundle. */
        boolean modWork;
        /** The game of the selected region is installed. */
        boolean gameInstalled = true;
        /** Every service the selected mode needs answers. */
        boolean ready;
        /** Some services answer but not all, or the last start timed out. */
        boolean partial;
        boolean timedOut;
    }

    final Action action;
    final Label label;
    final boolean enabled;

    private HomeAction(Action action, Label label, boolean enabled) {
        this.action = action;
        this.label = label;
        this.enabled = enabled;
    }

    static HomeAction decide(State state) {
        // A play in progress (or one promised after a restart) can always be cancelled: it is the user's own request.
        if (state.playing || state.playAfterRestart) return new HomeAction(Action.CANCEL_PLAY, Label.CANCEL, true);
        if (state.updating) return busy(Label.UPDATING);
        // Account work can stop the server for the database first: say what it is for, not just "Stopping".
        if (state.accountWork) return busy(Label.ACCOUNTS);
        if (state.starting) return busy(state.stopping ? Label.STOPPING : Label.STARTING);
        if (state.modWork) return busy(Label.MODS);
        // Without Termux nothing can start: lead back to the guided setup instead of a PLAY that can only fail.
        if (!state.termuxInstalled) return new HomeAction(Action.SET_UP, Label.SET_UP, true);
        // Without the game, PLAY would start the server for minutes and then stop: get the game first.
        if (!state.gameInstalled) return new HomeAction(Action.GET_GAME, Label.GET_GAME, true);
        if (!state.ready && (state.timedOut || state.partial)) return new HomeAction(Action.PLAY, Label.TRY_AGAIN, true);
        return new HomeAction(Action.PLAY, Label.PLAY, true);
    }

    private static HomeAction busy(Label label) {
        return new HomeAction(Action.NONE, label, false);
    }

    int labelRes() {
        switch (label) {
            case TRY_AGAIN: return R.string.ex_retry;
            case CANCEL: return R.string.step_cancel;
            case SET_UP: return R.string.fix_setup;
            case MODS: return R.string.building;
            case GET_GAME: return R.string.home_get_game;
            case STARTING: return R.string.starting;
            case STOPPING: return R.string.stopping;
            case UPDATING: return R.string.st_updating;
            case ACCOUNTS: return R.string.home_accounts_busy;
            default: return R.string.step_play;
        }
    }

    /**
     * "Get started" at the end of the guided setup: it plays at once when the home button would say PLAY, so the player
     * does not have to find and press PLAY again. Anything else (get the game, try again, busy) only closes the setup
     * screen and leaves that one button on the home screen.
     */
    boolean playsOnGetStarted() {
        return action == Action.PLAY && label == Label.PLAY && enabled;
    }

    @Override
    public String toString() {
        return action + "/" + label + (enabled ? "" : " (disabled)");
    }
}
