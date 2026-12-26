package jp.cradle.link;

import android.content.Intent;

/**
 * The app icon's long-press shortcuts (res/xml/shortcuts.xml): PLAY, open the database tool, or export the logs; plus the
 * Quick Settings tile's PLAY and "home". Only the known names are accepted; an intent from elsewhere with any other value
 * does nothing, and PLAY and home only count when this app's own shortcut or tile armed them ({@link QuickPlay#arm}).
 */
final class LauncherShortcuts {
    static final String EXTRA = "jp.cradle.link.SHORTCUT";
    static final String DB_TOOL = "dbtool";
    static final String LOGS = "logs";
    /** PLAY, as the home screen's button ({@link QuickPlay}); from the PLAY shortcut and the idle tile. */
    static final String PLAY = "play";
    /** The home screen with its Stop button: the tile tapped while the server or the game connection runs. */
    static final String HOME = "home";
    /** The database shortcut waits up to WAIT_TRIES × WAIT_STEP_MS for the server check after a cold start. */
    static final int WAIT_TRIES = 8;
    static final long WAIT_STEP_MS = 1_000;

    private LauncherShortcuts() { }

    /** The shortcut a launch intent asks for, or null. */
    static String from(Intent intent) {
        if (intent == null) return null;
        try {
            return kind(intent.getStringExtra(EXTRA));
        } catch (RuntimeException unreadable) {
            return null;
        }
    }

    /**
     * As {@link #from}, and removes the extra so a restored or re-delivered intent does not run it again. PLAY and home
     * without this app's own mark (another app's intent, a launch from the recent apps) are dropped.
     */
    static String take(Intent intent) {
        String kind = from(intent);
        if (kind != null) {
            try {
                intent.removeExtra(EXTRA);
            } catch (RuntimeException ignored) {
                // The shortcut still runs once; this launch only.
            }
        }
        if (QuickPlay.needsArming(kind) && !QuickPlay.takeArmed(kind, android.os.SystemClock.elapsedRealtime())) {
            LauncherLog.event("nav", "shortcut " + kind + " ignored: not opened by this app's own shortcut or tile just now");
            return null;
        }
        return kind;
    }

    /**
     * How QuickPlayActivity opens the launcher for {@code kind}, always on the running one (never a new task, which a
     * static shortcut aimed at MainActivity would get). PLAY and home bring it forward and keep what is open above it; the
     * database tool and the log export close what is above it (an older database tool) and open their screen there.
     */
    static int openFlags(String kind) {
        int flags = Intent.FLAG_ACTIVITY_NEW_TASK | Intent.FLAG_ACTIVITY_SINGLE_TOP;
        return flags | (DB_TOOL.equals(kind) || LOGS.equals(kind) ? Intent.FLAG_ACTIVITY_CLEAR_TOP : Intent.FLAG_ACTIVITY_REORDER_TO_FRONT);
    }

    static String kind(String value) {
        return DB_TOOL.equals(value) || LOGS.equals(value) || PLAY.equals(value) || HOME.equals(value) ? value : null;
    }
}
