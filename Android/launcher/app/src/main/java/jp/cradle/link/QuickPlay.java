package jp.cradle.link;

/**
 * One-tap PLAY from outside the launcher: the app icon's PLAY shortcut and the Quick Settings tile. Both only open the
 * launcher (a tile cannot show the VPN consent or a question), and the launcher then does exactly what its PLAY button
 * would do in the state it is in. Free of Android types, so every state is unit-tested.
 */
final class QuickPlay {
    /** What the launcher does with a PLAY that came from a shortcut or the tile. */
    enum Run {
        /** The PLAY button's own path (it asks every question the button asks). */
        PLAY,
        /** Not decided yet: the launcher is still finding out its state, or is not in front. Asked again shortly. */
        WAIT,
        /** Setup is not finished (or the game is missing): the setup screen and its one next step, no PLAY. */
        SETUP,
        /** A PLAY is already under way: the home screen only. A shortcut never cancels it. */
        ALREADY_PLAYING,
        /** The home button leads somewhere else first (set up, get the game): the home screen shows that step. */
        NEXT_STEP,
        /** Other work still holds the server after the wait: the home screen says to press PLAY once it is done. */
        BUSY
    }

    static final class State {
        /** The guided setup (or "game not found") fills the home screen. */
        boolean setupScreen;
        /** That setup screen is still finding out which step comes next. */
        boolean setupChecking;
        /** The launcher's window has the focus: it is in front and no dialog is open over it. */
        boolean inFront;
        /** What the home screen's main button does now. */
        HomeAction.Action home = HomeAction.Action.NONE;
        /** How many times this PLAY has waited already. */
        int tries;
    }

    /** Waits of {@link #WAIT_STEP_MS}; together a few seconds, long enough for the first checks after a cold start. */
    static final int WAIT_TRIES = 8;
    static final long WAIT_STEP_MS = 1_000;
    /** How long a tap on the shortcut or the tile stays good for the launcher to pick up (a cold start can be slow). */
    static final long ARM_MS = 30_000;
    /** How long the launcher's last word on its server counts for the tile once the launcher stops checking. */
    static final long SERVER_FRESH_MS = 2 * 60_000L;

    private static String armedKind;
    private static long armedAt;
    private static boolean publishedServerUp;
    private static boolean publishedBusy;
    private static boolean publishedVpn;
    private static long publishedAt = Long.MIN_VALUE;

    private QuickPlay() { }

    static Run decide(State state) {
        boolean canWait = state.tries + 1 < WAIT_TRIES;
        if (state.setupScreen) return state.setupChecking && canWait ? Run.WAIT : Run.SETUP;
        // The user could not press PLAY either while a question is open or the launcher is behind something else.
        if (!state.inFront) return canWait ? Run.WAIT : Run.BUSY;
        switch (state.home) {
            case PLAY:
                return Run.PLAY;
            case CANCEL_PLAY:
                return Run.ALREADY_PLAYING;
            case SET_UP:
            case GET_GAME:
                return Run.NEXT_STEP;
            default:
                return canWait ? Run.WAIT : Run.BUSY;
        }
    }

    /** Whether {@code kind} only runs when this app's own shortcut or tile asked for it (see {@link #arm}). */
    static boolean needsArming(String kind) {
        return LauncherShortcuts.PLAY.equals(kind) || LauncherShortcuts.HOME.equals(kind);
    }

    /**
     * Called by {@link QuickPlayActivity}, which only this app's shortcut and tile can open, right before it opens the
     * launcher. The launcher accepts the PLAY only with this mark, so an intent from another app, a launch from the
     * recent apps or a restored activity never starts PLAY.
     */
    static synchronized void arm(String kind, long now) {
        armedKind = kind;
        armedAt = now;
    }

    /** True once for an {@link #arm armed} kind still within {@link #ARM_MS}; a used or stale mark is dropped. */
    static synchronized boolean takeArmed(String kind, long now) {
        boolean armed = kind != null && kind.equals(armedKind) && now >= armedAt && now - armedAt <= ARM_MS;
        if (armed || (armedKind != null && now - armedAt > ARM_MS)) armedKind = null;
        return armed;
    }

    /**
     * The launcher's view of its server for the tile. True when what the tile would show changed, so the tile is asked
     * to look again; the time is refreshed on every call.
     */
    static synchronized boolean publish(boolean serverUp, boolean busy, boolean vpn, long now) {
        boolean changed = publishedAt == Long.MIN_VALUE || serverUp != publishedServerUp || busy != publishedBusy
            || vpn != publishedVpn;
        publishedServerUp = serverUp;
        publishedBusy = busy;
        publishedVpn = vpn;
        publishedAt = now;
        return changed;
    }

    /** The tile's state from the live VPN and what the launcher last saw ({@link #publish}). */
    static synchronized boolean tileActive(boolean vpnConnected, long now) {
        return tileActive(vpnConnected, publishedServerUp || publishedBusy, publishedAt, now);
    }

    /**
     * ACTIVE while the game connection is on, or while the launcher saw its server running (or a PLAY or start under way)
     * a short time ago. Anything older is not known any more and shows as idle: a tap then runs PLAY, which checks again.
     */
    static boolean tileActive(boolean vpnConnected, boolean serverRunning, long seenAt, long now) {
        if (vpnConnected) return true;
        return serverRunning && seenAt != Long.MIN_VALUE && now >= seenAt && now - seenAt <= SERVER_FRESH_MS;
    }

    /** What a tile tap asks the launcher for: PLAY when idle; when running, the home screen with its Stop button. */
    static String tileTap(boolean active) {
        return active ? LauncherShortcuts.HOME : LauncherShortcuts.PLAY;
    }

    /** For tests: forgets the mark and the published state. */
    static synchronized void reset() {
        armedKind = null;
        armedAt = 0;
        publishedServerUp = false;
        publishedBusy = false;
        publishedVpn = false;
        publishedAt = Long.MIN_VALUE;
    }
}
