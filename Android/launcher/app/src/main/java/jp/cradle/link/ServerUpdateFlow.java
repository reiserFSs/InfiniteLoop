package jp.cradle.link;

import java.util.Locale;

/**
 * The server (runtime) update as the launcher shows it and starts it from PLAY. Free of Android types, so the decisions
 * are unit-tested.
 */
final class ServerUpdateFlow {
    /**
     * How long after the PLAY tap the update it asked for may start (server metadata check, permission and "close the
     * game?" questions) and still open the game when it ends. A later update was started some other way.
     */
    static final long PLAY_START_WINDOW_MS = 120_000;

    private ServerUpdateFlow() { }

    /** Elapsed time as m:ss (minutes are not capped). Negative time reads as 0:00. */
    static String elapsed(long millis) {
        long seconds = Math.max(0, millis) / 1000;
        return String.format(Locale.US, "%d:%02d", seconds / 60, seconds % 60);
    }

    /** The whole update's progress as "42%", or "" while it is not known. */
    static String percent(float fraction) {
        if (fraction < 0 || Float.isNaN(fraction)) return "";
        return Math.round(Math.min(1f, fraction) * 100) + "%";
    }

    /**
     * Whether PLAY should update the server first: the installed server was made for another launcher version (the
     * launcher updated itself since). Not with a custom server (PLAY does not use this one), not when the launcher's own
     * version is unknown (there is no release to fetch), and only once per launcher version per launcher run: after an
     * update that PLAY started has ended, success or not, PLAY plays with what is installed, so a failing update (offline,
     * say) never keeps the player from the game. The update row on the Updates screen stays for another try.
     */
    static boolean updateBeforePlay(boolean customServer, boolean runtimeInstalled, String runtimeVersion,
            String appVersion, String alreadyTriedFor) {
        if (customServer || !runtimeInstalled) return false;
        if (appVersion == null || appVersion.isEmpty() || "0".equals(appVersion)) return false;
        if (appVersion.equals(runtimeVersion)) return false;
        return !appVersion.equals(alreadyTriedFor);
    }

    /**
     * Whether the server update that just ended carries the PLAY that asked for it on into the game: it succeeded, the
     * player is still in the launcher, and it is the update that PLAY started (it began soon after that tap).
     * {@code askedAt} is 0 when no PLAY asked for one; both times are from the same monotonic clock.
     */
    static boolean playAfterUpdate(boolean success, boolean visible, long askedAt, long updateStartedAt) {
        if (!success || !visible || askedAt <= 0 || updateStartedAt <= 0) return false;
        long delay = updateStartedAt - askedAt;
        return delay >= 0 && delay <= PLAY_START_WINDOW_MS;
    }
}
