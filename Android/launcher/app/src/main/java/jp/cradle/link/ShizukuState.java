package jp.cradle.link;

/**
 * What the launcher knows about Shizuku. {@link #UNAUTHORIZED} is the status check's own answer (rish reached Shizuku,
 * which refused Termux); {@link #UNKNOWN} is no answer at all (Termux did not reply in time, the check failed or could
 * not be sent), whose cause can be Termux as well as Shizuku, so it never tells the user to allow Termux in Shizuku.
 */
enum ShizukuState {
    MISSING,
    CHECKING,
    RUNNING,
    STOPPED,
    UNAUTHORIZED,
    UNKNOWN;

    /** What the one button next to it does. */
    enum Next { INSTALL, WAIT, NONE, OPEN_SHIZUKU, CHECK_AGAIN, OPEN_TERMUX }

    /**
     * How long the launcher waits for the status check. setup.sh's shizuku-status tries rish three times, each bounded by
     * {@code timeout -k 2 8}, with 1.5 s between tries: up to about 33 s when rish hangs, which is exactly what it does when
     * Shizuku waits for "Allow" or its app is kept from starting. Termux starting its service comes on top on a slow phone.
     * A shorter wait dropped the one answer that names the cause ("unknown": open Shizuku) and offered "Check again" forever.
     */
    static final long CHECK_TIMEOUT_MS = 60_000;

    /** Checks in a row that got no usable answer after which the one button opens Termux instead of asking again. */
    static final int NO_ANSWERS_BEFORE_TERMUX = 2;

    /**
     * Whether an answer to a status check may be used: it answers the latest check sent (a newer check replaces it), even
     * when it came after the launcher stopped waiting, and no MOD command has started since (its own answer decides).
     */
    static boolean useAnswer(long answerId, long latestId, boolean modBusy) {
        return answerId != 0 && answerId == latestId && !modBusy;
    }

    /**
     * @param running      the last answer: TRUE running, FALSE stopped, null no usable answer
     * @param unauthorized the last answer was "unknown": rish reached Shizuku without permission
     */
    static ShizukuState of(boolean installed, boolean checking, Boolean running, boolean unauthorized) {
        if (!installed) return MISSING;
        if (checking) return CHECKING;
        if (Boolean.TRUE.equals(running)) return RUNNING;
        if (Boolean.FALSE.equals(running)) return STOPPED;
        return unauthorized ? UNAUTHORIZED : UNKNOWN;
    }

    Next next() {
        return next(0);
    }

    /**
     * How its status line reads (the MOD screen's Shizuku row and card line): a state the user has to change needs them,
     * running is good, a check that runs is working, and no answer stays quiet since its cause is not known.
     */
    StatusTone tone() {
        switch (this) {
            case MISSING:
            case STOPPED:
            case UNAUTHORIZED: return StatusTone.ATTENTION;
            case RUNNING: return StatusTone.GOOD;
            case CHECKING: return StatusTone.WORKING;
            default: return StatusTone.NEUTRAL;
        }
    }

    /**
     * @param noAnswers checks in a row that got no usable answer. Termux runs the check and always answers when it runs
     *                  at all, so repeated silence means Termux did not run it (a phone that keeps Termux from starting in
     *                  the background): opening Termux once lets it run, and the check is asked again on return.
     */
    Next next(int noAnswers) {
        if (this == UNKNOWN && noAnswers >= NO_ANSWERS_BEFORE_TERMUX) return Next.OPEN_TERMUX;
        switch (this) {
            case MISSING: return Next.INSTALL;
            case CHECKING: return Next.WAIT;
            case RUNNING: return Next.NONE;
            case STOPPED:
            case UNAUTHORIZED: return Next.OPEN_SHIZUKU;
            default: return Next.CHECK_AGAIN;
        }
    }
}
