package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

import org.junit.Test;

public final class BusyDeadlineTest {
    private static final long TIMEOUT = BusyDeadline.MOD_MS;

    @Test
    public void aBusyButtonWaitsUntilItsDeadlineThenFreesItself() {
        long now = 1_000_000;
        long expires = now + TIMEOUT;
        assertEquals(BusyDeadline.State.WAITING, BusyDeadline.state(true, expires, now, TIMEOUT));
        assertEquals(BusyDeadline.State.WAITING, BusyDeadline.state(true, expires, expires - 1, TIMEOUT));
        assertEquals(BusyDeadline.State.EXPIRED, BusyDeadline.state(true, expires, expires, TIMEOUT));
        assertEquals(BusyDeadline.State.EXPIRED, BusyDeadline.state(true, expires, expires + 60_000, TIMEOUT));
    }

    @Test
    public void nothingBusyIgnoresALeftoverDeadline() {
        assertEquals(BusyDeadline.State.IDLE, BusyDeadline.state(false, 0, 5, TIMEOUT));
        assertEquals(BusyDeadline.State.IDLE, BusyDeadline.state(false, 10, 5, TIMEOUT));
    }

    @Test
    public void busyWithoutADeadlineGetsOneInsteadOfWaitingForever() {
        // A screen saved by a version that kept no deadline, or one lost with the preferences.
        assertEquals(BusyDeadline.State.UNARMED, BusyDeadline.state(true, 0, 5, TIMEOUT));
    }

    @Test
    public void aDeadlineFromBeforeARebootCountsAsPassed() {
        long beforeReboot = 50 * TIMEOUT;
        long afterReboot = 30_000;
        assertTrue(BusyDeadline.expired(beforeReboot, afterReboot, TIMEOUT));
        assertEquals(BusyDeadline.State.EXPIRED, BusyDeadline.state(true, beforeReboot, afterReboot, TIMEOUT));
        assertFalse(BusyDeadline.expired(0, afterReboot, TIMEOUT));
    }

    @Test
    public void theNextCheckIsTheEarliestDeadline() {
        assertEquals(-1, BusyDeadline.untilNext(100));
        assertEquals(-1, BusyDeadline.untilNext(100, 0, 0));
        assertEquals(50, BusyDeadline.untilNext(100, 0, 400, 150));
        assertEquals(0, BusyDeadline.untilNext(100, 90, 400));
    }
}
