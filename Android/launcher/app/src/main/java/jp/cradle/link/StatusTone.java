package jp.cradle.link;

/**
 * How a status line reads at a glance: the colour of its dot or of a row's second line (see MainActivity.toneColor).
 * Shared by the screens' status cards and the settings rows, so one state looks the same everywhere.
 */
enum StatusTone {
    /** Nothing to do and nothing wrong; or not known yet. */
    NEUTRAL,
    /** Working as it should. */
    GOOD,
    /** The user has something to do here (an update, a missing app, changes not applied yet). */
    ATTENTION,
    /** Something failed; its message says what to do. */
    BAD,
    /** A job runs; it ends on its own. */
    WORKING
}
