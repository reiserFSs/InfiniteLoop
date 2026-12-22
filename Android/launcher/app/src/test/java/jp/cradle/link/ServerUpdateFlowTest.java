package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

import org.junit.Test;

public final class ServerUpdateFlowTest {
    @Test
    public void elapsedTicksInSecondsAsMinutesAndSeconds() {
        assertEquals("0:00", ServerUpdateFlow.elapsed(0));
        assertEquals("0:00", ServerUpdateFlow.elapsed(999));
        assertEquals("0:01", ServerUpdateFlow.elapsed(1_000));
        assertEquals("0:59", ServerUpdateFlow.elapsed(59_999));
        assertEquals("1:00", ServerUpdateFlow.elapsed(60_000));
        assertEquals("12:05", ServerUpdateFlow.elapsed(725_000));
        assertEquals("75:00", ServerUpdateFlow.elapsed(4_500_000));
        assertEquals("0:00", ServerUpdateFlow.elapsed(-5_000));
    }

    @Test
    public void percentIsEmptyUntilKnownAndNeverAboveAHundred() {
        assertEquals("", ServerUpdateFlow.percent(-1f));
        assertEquals("", ServerUpdateFlow.percent(Float.NaN));
        assertEquals("0%", ServerUpdateFlow.percent(0f));
        assertEquals("42%", ServerUpdateFlow.percent(0.42f));
        assertEquals("100%", ServerUpdateFlow.percent(1f));
        assertEquals("100%", ServerUpdateFlow.percent(1.2f));
    }

    @Test
    public void playUpdatesAServerMadeForAnotherLauncherVersion() {
        assertTrue(ServerUpdateFlow.updateBeforePlay(false, true, "1.6.0", "1.6.1", null));
        assertTrue(ServerUpdateFlow.updateBeforePlay(false, true, "legacy", "1.6.1", null));
        assertTrue(ServerUpdateFlow.updateBeforePlay(false, true, "", "1.6.1", null));
        // An earlier try for an older launcher version does not count for this one.
        assertTrue(ServerUpdateFlow.updateBeforePlay(false, true, "1.6.0", "1.6.1", "1.6.0"));
    }

    @Test
    public void playPlaysWhenNoUpdateIsNeededOrPossible() {
        assertFalse("same version", ServerUpdateFlow.updateBeforePlay(false, true, "1.6.1", "1.6.1", null));
        assertFalse("custom server", ServerUpdateFlow.updateBeforePlay(true, true, "1.6.0", "1.6.1", null));
        assertFalse("nothing installed: the setup installs it", ServerUpdateFlow.updateBeforePlay(false, false, "", "1.6.1", null));
        assertFalse("unknown launcher version", ServerUpdateFlow.updateBeforePlay(false, true, "1.6.0", "0", null));
        assertFalse("unknown launcher version", ServerUpdateFlow.updateBeforePlay(false, true, "1.6.0", "", null));
        assertFalse("unknown launcher version", ServerUpdateFlow.updateBeforePlay(false, true, "1.6.0", null, null));
    }

    @Test
    public void playTriesTheUpdateOnlyOncePerVersionSoAFailureNeverLocksThePlayerOut() {
        assertFalse(ServerUpdateFlow.updateBeforePlay(false, true, "1.6.0", "1.6.1", "1.6.1"));
    }

    @Test
    public void onlyTheUpdatePlayStartedOpensTheGameAndOnlyIfItWorked() {
        long asked = 1_000_000;
        assertTrue(ServerUpdateFlow.playAfterUpdate(true, true, asked, asked + 3_000));
        assertTrue(ServerUpdateFlow.playAfterUpdate(true, true, asked, asked + ServerUpdateFlow.PLAY_START_WINDOW_MS));
        assertFalse("failed", ServerUpdateFlow.playAfterUpdate(false, true, asked, asked + 3_000));
        assertFalse("player left", ServerUpdateFlow.playAfterUpdate(true, false, asked, asked + 3_000));
        assertFalse("no PLAY asked", ServerUpdateFlow.playAfterUpdate(true, true, 0, asked + 3_000));
        assertFalse("update time unknown", ServerUpdateFlow.playAfterUpdate(true, true, asked, 0));
        assertFalse("started long after the tap", ServerUpdateFlow.playAfterUpdate(true, true, asked,
            asked + ServerUpdateFlow.PLAY_START_WINDOW_MS + 1));
        assertFalse("started before the tap", ServerUpdateFlow.playAfterUpdate(true, true, asked, asked - 1));
    }
}
