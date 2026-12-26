package jp.cradle.link;

/**
 * How often the launcher looks again at things it polls while its screen shows, and when a repeated look can be left
 * out, without Android types (see PollPlanTest). Nothing here runs while the launcher is in the background: the screen
 * stops its polls in onStop and starts the ones still needed again in onStart.
 */
final class PollPlan {
    /** The relay check while PLAY waits for the relay, or a relay start runs against its deadline. */
    static final long VPN_ACTIVE_MS = 500;
    /** The relay check otherwise: only notices the relay going up or down (the notification's Stop, a revoked VPN). */
    static final long VPN_IDLE_MS = 2_000;
    /**
     * Coming back to the launcher (from Termux, a system dialog, a file picker or the game) asks for the published server
     * build again only when the last answer is older than this; the Updates screen's button always asks.
     */
    static final long SERVER_CHECK_FRESH_MS = 5 * 60_000L;

    /**
     * Coming back to the launcher asks Termux for the server's status again (setup.sh status --json, which checks the
     * installed server under proot: Python imports, pip check, mongod and dotnet, seconds of work) only when the last
     * answer in this screen is older than this.
     */
    static final long STATUS_FRESH_MS = 5 * 60_000L;

    private PollPlan() { }

    /**
     * Whether coming back to the launcher asks Termux for the server's status. Always while it has not answered in this
     * screen (an answer assumed from an earlier run does not count), while it says no server is installed, while setup or a
     * server install or update is under way ({@code setupPending}), when Termux is another copy than the one that answered,
     * and once the answer ({@code lastAnswerAt}, same clock as {@code now}) is {@link #STATUS_FRESH_MS} old.
     */
    static boolean statusCheckDue(boolean answeredHere, boolean installed, boolean setupPending, boolean sameTermux,
                                  long now, long lastAnswerAt) {
        return !answeredHere || !installed || setupPending || !sameTermux || lastAnswerAt <= 0 || now < lastAnswerAt
            || now - lastAnswerAt >= STATUS_FRESH_MS;
    }

    /** The delay before the next relay check. */
    static long vpnRefreshMs(int playStep, long vpnStartDeadline) {
        return playStep != 0 || vpnStartDeadline != 0 ? VPN_ACTIVE_MS : VPN_IDLE_MS;
    }

    /**
     * Whether the published server build is asked for again. {@code lastAnswerAt} is when the last check answered (0:
     * never in this screen), on the same clock as {@code now}; a clock that went backwards asks again.
     */
    static boolean serverCheckDue(boolean manual, long now, long lastAnswerAt) {
        return manual || lastAnswerAt <= 0 || now < lastAnswerAt || now - lastAnswerAt >= SERVER_CHECK_FRESH_MS;
    }

    /**
     * Whether a background read may start now: one at a time, so that a slow read (a log folder on a slow storage
     * provider) cannot pile reads up on the queue behind it.
     */
    static boolean readMayStart(boolean reading, long now, long lastStartedAt, long interval) {
        return !reading && (lastStartedAt <= 0 || now < lastStartedAt || now - lastStartedAt >= interval);
    }
}
