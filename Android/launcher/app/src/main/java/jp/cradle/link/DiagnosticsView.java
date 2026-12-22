package jp.cradle.link;

/**
 * How the diagnostics screen's card reads each server part (data, game server, connection): one word and one tone per
 * part, the same order of states as the home screen's chain (see DiagnosticsViewTest).
 */
final class DiagnosticsView {
    enum Part {
        /** The first answer of the server's ports has not come yet. */
        CHECKING,
        UP,
        /** The server is starting: the part is expected to come up. */
        STARTING,
        /** The last start timed out and this part never came up. */
        FAILED,
        DOWN
    }

    private DiagnosticsView() { }

    /**
     * @param known the server's ports were checked at least once
     * @param starting a start runs (not a stop)
     * @param timedOut the last start timed out
     */
    static Part part(boolean known, boolean up, boolean starting, boolean timedOut) {
        if (!known) return Part.CHECKING;
        if (up) return Part.UP;
        if (starting) return Part.STARTING;
        return timedOut ? Part.FAILED : Part.DOWN;
    }

    static StatusTone tone(Part part) {
        switch (part) {
            case UP: return StatusTone.GOOD;
            case STARTING: return StatusTone.WORKING;
            case FAILED: return StatusTone.BAD;
            default: return StatusTone.NEUTRAL;
        }
    }
}
