package jp.cradle.link;

/**
 * Whether the game's relay still answers while the game is in front and the launcher is not. One missed check is not
 * enough (the relay is restarted within seconds when it fails); {@link #MISSES} in a row are, and the first answer after
 * that clears it again.
 */
final class RelayWatch {
    static final long INTERVAL_MS = 10_000;
    static final int MISSES = 3;
    /** Once the relay has been down this long (the server was stopped with the connection still on), look less often. */
    static final long DOWN_SLOWDOWN_AFTER_MS = 2 * 60_000L;
    static final long DOWN_INTERVAL_MS = 30_000;
    /** A summary that says the same as the last one written is left out for up to this long. */
    static final long SUMMARY_REPEAT_MS = 30 * 60_000L;
    /** A check that took this long to connect is worth a summary of its own. */
    static final long SLOW_PROBE_MS = 500;

    /** The delay before the next check: the usual pace, slower while the relay has been down for a while. */
    static long nextCheckMs(boolean down, long downForMs) {
        return down && downForMs >= DOWN_SLOWDOWN_AFTER_MS ? DOWN_INTERVAL_MS : INTERVAL_MS;
    }

    /** What a periodic summary says, in kind: up or down, how many checks answered, and whether one was slow. */
    static String summaryKind(long checks, long answered, boolean down, long maxProbeMs) {
        String answers = answered == checks ? "all" : answered == 0 ? "none" : "some";
        return (down ? "down" : "up") + "|" + answers + "|" + (maxProbeMs >= SLOW_PROBE_MS ? "slow" : "fast");
    }

    /** Whether a summary is written: it says something new, or the same was last written long enough ago. */
    static boolean summaryDue(String kind, String lastKind, long now, long lastWrittenAt) {
        return lastKind == null || !lastKind.equals(kind) || now < lastWrittenAt || now - lastWrittenAt >= SUMMARY_REPEAT_MS;
    }

    enum Change { NONE, DOWN, UP }

    private int misses;
    private boolean down;

    /** Missed checks in a row so far (for the log). */
    int misses() { return misses; }

    boolean down() { return down; }

    Change onCheck(boolean answered) {
        if (answered) {
            misses = 0;
            if (!down) return Change.NONE;
            down = false;
            return Change.UP;
        }
        if (down || ++misses < MISSES) return Change.NONE;
        down = true;
        return Change.DOWN;
    }
}
