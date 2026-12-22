package jp.cradle.link;

/**
 * What to do with the install session the launcher handed to Android's installer and recorded as pending. While it is
 * pending, every install and update button waits, so a session nobody will finish must not hold them forever: the
 * installer's answer can be lost, its confirmation can be closed without an answer, or it cannot be shown again after
 * the launcher's process was restarted. Times are {@code elapsedRealtime} values; after a reboot that clock starts again,
 * and a time ahead of now counts as long past.
 */
final class InstallSessionCheck {
    /** Sent to the installer, and neither a confirmation request nor a result came back. */
    static final long NO_ANSWER_MS = 5 * 60_000L;
    /** The confirmation was asked for and nothing came back since. */
    static final long CONFIRM_MS = 10 * 60_000L;
    /** The installer reports that it is installing (a large game APK can take a while). */
    static final long INSTALLING_MS = 30 * 60_000L;
    /** How often the confirmation is shown again when the user comes back to the launcher without answering it. */
    static final int MAX_REOPEN = 2;
    /** How often the launcher reconciles a recorded session while it is in front. */
    static final long POLL_MS = 30_000L;

    enum Action {
        /** Nothing is recorded. */
        NONE,
        /** The installer no longer knows the session: forget it. */
        CLEAR,
        /** Leave it: the installer or the user may still answer. */
        WAIT,
        /** Show the saved confirmation again. */
        REOPEN,
        /** Nobody will finish it: abandon it and free the buttons. */
        ABANDON
    }

    private InstallSessionCheck() { }

    /**
     * @param recorded   a session id is recorded
     * @param present    the installer still knows that session
     * @param sealed     it was sent to the installer (an open one is still being written, and AppUpdater's sweep owns it)
     * @param installing the installer reports install progress past the copy (the user already confirmed)
     * @param waiting    the installer asked for the user's confirmation
     * @param reopenable that confirmation was saved and can be read back
     * @param reopened   how often it was shown again since it was asked for
     * @param focused    the launcher has the window focus (no installer dialog over it)
     * @param committed  when the session was recorded, or 0 when unknown (an older version recorded it)
     * @param asked      when the confirmation was asked for, or 0 when unknown
     */
    static Action decide(boolean recorded, boolean present, boolean sealed, boolean installing, boolean waiting,
            boolean reopenable, int reopened, boolean focused, long committed, long asked, long now) {
        if (!recorded) return Action.NONE;
        if (!present) return Action.CLEAR;
        if (!sealed) return Action.WAIT;
        if (installing) return passed(waiting ? asked : committed, now, INSTALLING_MS) ? Action.ABANDON : Action.WAIT;
        if (!waiting) return passed(committed, now, NO_ANSWER_MS) ? Action.ABANDON : Action.WAIT;
        // The confirmation may be in front of the launcher right now: only act once the launcher is back in front.
        if (!focused) return Action.WAIT;
        // The confirmation deadline counts only once it was shown in front of the launcher: one asked while the launcher
        // was in the background (only a notification) is shown again first, however long ago that was.
        if (!reopenable || reopened >= MAX_REOPEN || reopened > 0 && passed(asked, now, CONFIRM_MS)) return Action.ABANDON;
        return Action.REOPEN;
    }

    /** Whether the launcher should look again later (and how soon), or -1 when nothing is left to wait for. */
    static long nextCheck(Action action) {
        return action == Action.WAIT || action == Action.REOPEN ? POLL_MS : -1;
    }

    static boolean passed(long since, long now, long timeout) {
        return since > 0 && (now - since >= timeout || now < since);
    }
}
