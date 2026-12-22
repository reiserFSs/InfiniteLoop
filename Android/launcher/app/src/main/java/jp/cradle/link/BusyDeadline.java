package jp.cradle.link;

/**
 * Deadlines for the Termux commands that hold a button busy until their answer (MOD apply or restore, client files,
 * uninstall steps). A Termux that was force-stopped or killed never answers, so each wait ends by itself. The deadline is
 * an {@code elapsedRealtime} value kept in preferences, so it survives a recreated screen and process death; after a
 * reboot that clock starts again, and a deadline further ahead than its whole timeout counts as passed.
 */
final class BusyDeadline {
    /**
     * A MOD build and apply: the longest seen take a few minutes; this leaves a wide margin. While the screen shows, a run
     * that Termux lost is noticed much sooner by asking Termux ({@link ModLiveness}); this is the end for everything else.
     */
    static final long MOD_MS = 30 * 60_000L;
    /** Client files: from the last progress that moved, since a large download can run much longer than any fixed limit. */
    static final long CLIENT_FILES_MS = 30 * 60_000L;
    /** The one progress check asked before giving up on client files, for a job that ran while its screen was closed. */
    static final long CLIENT_FILES_LAST_CHECK_MS = 2 * 60_000L;
    /** Deleting the server's files or the shared folder. */
    static final long UNINSTALL_MS = 10 * 60_000L;

    enum State {
        /** Nothing is waited for (a leftover deadline is dropped). */
        IDLE,
        /** Busy without a deadline, as after an update from a version that kept none: one starts now. */
        UNARMED,
        WAITING,
        EXPIRED
    }

    private BusyDeadline() { }

    static State state(boolean busy, long expires, long now, long timeout) {
        if (!busy) return State.IDLE;
        if (expires <= 0) return State.UNARMED;
        return expired(expires, now, timeout) ? State.EXPIRED : State.WAITING;
    }

    static boolean expired(long expires, long now, long timeout) {
        return expires > 0 && (now >= expires || expires - now > timeout);
    }

    /** How long until the earliest of these deadlines (0 when one has passed), or -1 when none is set. */
    static long untilNext(long now, long... deadlines) {
        long next = -1;
        for (long expires : deadlines) {
            if (expires <= 0) continue;
            long left = Math.max(0, expires - now);
            if (next < 0 || left < next) next = left;
        }
        return next;
    }
}
