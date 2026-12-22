package jp.cradle.link;

import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

import org.junit.Test;

public class TapGuardTest {
    @Test
    public void aDoubleTapRunsOnceAndALaterTapRunsAgain() {
        TapGuard guard = new TapGuard();
        assertTrue(guard.accept(1_000));
        assertFalse(guard.accept(1_000));
        assertFalse(guard.accept(1_000 + TapGuard.WINDOW_MS - 1));
        assertTrue(guard.accept(1_000 + TapGuard.WINDOW_MS));
    }

    @Test
    public void aRejectedTapDoesNotExtendTheWindow() {
        TapGuard guard = new TapGuard();
        assertTrue(guard.accept(0));
        assertFalse(guard.accept(300));
        assertTrue(guard.accept(TapGuard.WINDOW_MS));
    }

    @Test
    public void aClockThatWentBackwardsNeverLocksTheButtonsOut() {
        TapGuard guard = new TapGuard();
        assertTrue(guard.accept(10_000));
        assertTrue(guard.accept(5_000));
    }
}
