package jp.cradle.link;

/**
 * Drops the second tap of a double tap. Every button and row of the launcher goes through one guard, so a hurried
 * double tap (or two taps landing on a screen that re-rendered between them) starts an operation once, not twice.
 */
final class TapGuard {
    static final long WINDOW_MS = 400;
    private long last = Long.MIN_VALUE;

    /** True when a tap at {@code now} (a monotonic clock in ms) should run; false when it repeats the last one. */
    synchronized boolean accept(long now) {
        if (last != Long.MIN_VALUE && now >= last && now - last < WINDOW_MS) return false;
        last = now;
        return true;
    }
}
