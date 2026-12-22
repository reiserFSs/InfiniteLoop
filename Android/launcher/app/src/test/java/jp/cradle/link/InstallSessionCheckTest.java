package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

import jp.cradle.link.InstallSessionCheck.Action;
import org.junit.Test;

public final class InstallSessionCheckTest {
    private static final long T0 = 10_000_000L;

    private static Action sealed(boolean waiting, boolean reopenable, int reopened, boolean focused, long asked, long now) {
        return InstallSessionCheck.decide(true, true, true, false, waiting, reopenable, reopened, focused, T0, asked, now);
    }

    @Test
    public void nothingRecordedOrAGoneSessionIsNotWaitedFor() {
        assertEquals(Action.NONE, InstallSessionCheck.decide(false, false, false, false, false, false, 0, true, 0, 0, T0));
        assertEquals(Action.CLEAR, InstallSessionCheck.decide(true, false, false, false, true, true, 0, true, T0, T0, T0));
    }

    @Test
    public void aSessionStillBeingWrittenIsLeftToTheSweep() {
        Action action = InstallSessionCheck.decide(true, true, false, false, false, false, 0, true, T0, 0, T0 + InstallSessionCheck.INSTALLING_MS * 2);
        assertEquals(Action.WAIT, action);
        assertEquals("poll the reservation until the sweep or commit resolves it", InstallSessionCheck.POLL_MS, InstallSessionCheck.nextCheck(action));
    }

    @Test
    public void noAnswerFromTheInstallerEndsAfterItsDeadline() {
        assertEquals(Action.WAIT, sealed(false, false, 0, true, 0, T0 + InstallSessionCheck.NO_ANSWER_MS - 1));
        assertEquals(Action.ABANDON, sealed(false, false, 0, true, 0, T0 + InstallSessionCheck.NO_ANSWER_MS));
        assertEquals("even while another window is in front", Action.ABANDON,
            sealed(false, false, 0, false, 0, T0 + InstallSessionCheck.NO_ANSWER_MS));
    }

    @Test
    public void aConfirmationLeftOpenIsShownAgainAFewTimesThenGivenUp() {
        long now = T0 + 60_000;
        assertEquals(Action.REOPEN, sealed(true, true, 0, true, T0, now));
        assertEquals(Action.REOPEN, sealed(true, true, InstallSessionCheck.MAX_REOPEN - 1, true, T0, now));
        assertEquals(Action.ABANDON, sealed(true, true, InstallSessionCheck.MAX_REOPEN, true, T0, now));
        assertEquals("deadline passed after it was shown again", Action.ABANDON,
            sealed(true, true, 1, true, T0, T0 + InstallSessionCheck.CONFIRM_MS));
        assertEquals("asked only in the background: shown again first, however long ago", Action.REOPEN,
            sealed(true, true, 0, true, T0, T0 + InstallSessionCheck.CONFIRM_MS * 6));
    }

    @Test
    public void aConfirmationThatCannotBeShownAgainIsGivenUpAtOnce() {
        assertEquals(Action.ABANDON, sealed(true, false, 0, true, T0, T0 + 1));
    }

    @Test
    public void nothingIsShownOrAbandonedWhileTheInstallerIsInFront() {
        assertEquals(Action.WAIT, sealed(true, true, 0, false, T0, T0 + 1));
        assertEquals(Action.WAIT, sealed(true, false, InstallSessionCheck.MAX_REOPEN, false, T0, T0 + InstallSessionCheck.CONFIRM_MS * 3));
    }

    @Test
    public void anInstallInProgressIsNeitherShownAgainNorCutShort() {
        long confirmed = T0 + 30_000;
        assertEquals(Action.WAIT, InstallSessionCheck.decide(true, true, true, true, true, true, 5, true, T0, confirmed,
            confirmed + InstallSessionCheck.CONFIRM_MS));
        assertEquals(Action.ABANDON, InstallSessionCheck.decide(true, true, true, true, true, true, 0, true, T0, confirmed,
            confirmed + InstallSessionCheck.INSTALLING_MS));
    }

    @Test
    public void unknownTimesStartNowAndARebootCountsAsPassed() {
        assertFalse(InstallSessionCheck.passed(0, T0, InstallSessionCheck.NO_ANSWER_MS));
        assertEquals(Action.WAIT, InstallSessionCheck.decide(true, true, true, false, false, false, 0, true, 0, 0, T0));
        assertTrue("clock restarted by a reboot", InstallSessionCheck.passed(T0, 5_000, InstallSessionCheck.NO_ANSWER_MS));
    }

    @Test
    public void onlyAPendingSessionIsPolled() {
        assertEquals(InstallSessionCheck.POLL_MS, InstallSessionCheck.nextCheck(Action.WAIT));
        assertEquals(InstallSessionCheck.POLL_MS, InstallSessionCheck.nextCheck(Action.REOPEN));
        assertEquals(-1, InstallSessionCheck.nextCheck(Action.ABANDON));
        assertEquals(-1, InstallSessionCheck.nextCheck(Action.CLEAR));
        assertEquals(-1, InstallSessionCheck.nextCheck(Action.NONE));
    }
}
