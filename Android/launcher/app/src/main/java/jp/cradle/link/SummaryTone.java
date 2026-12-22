package jp.cradle.link;

/**
 * The tone of a settings row's second line, so a row that needs the user stands out from the rows that only say what is
 * set (see SummaryToneTest). Working and quiet states stay in the secondary colour; only what needs a tap, or failed, or
 * runs as it should is coloured.
 */
final class SummaryTone {
    private SummaryTone() { }

    /** Game management: a running files job, or a game that is not on the phone. */
    static StatusTone files(boolean jobRunning, boolean gameInstalled) {
        if (jobRunning) return StatusTone.WORKING;
        return gameInstalled ? StatusTone.NEUTRAL : StatusTone.ATTENTION;
    }

    /** MOD: a running apply or restore, or switches that are not applied yet. */
    static StatusTone mods(boolean busy, boolean notApplied) {
        if (busy) return StatusTone.WORKING;
        return notApplied ? StatusTone.ATTENTION : StatusTone.NEUTRAL;
    }

    /** Update: the same state the update screen shows. */
    static StatusTone updates(UpdatesView view) {
        return view.tone == StatusTone.GOOD ? StatusTone.NEUTRAL : view.tone;
    }

    /** Diagnostics: the server's state as the home screen's headline says it. */
    static StatusTone server(boolean busy, boolean timedOut, boolean checking, boolean ready, boolean partial) {
        if (busy || checking) return StatusTone.WORKING;
        if (timedOut) return StatusTone.BAD;
        if (ready) return StatusTone.GOOD;
        return partial ? StatusTone.ATTENTION : StatusTone.NEUTRAL;
    }
}
