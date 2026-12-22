package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

import org.junit.Test;

public final class ShizukuStateTest {
    @Test
    public void eachAnswerHasItsOwnState() {
        assertEquals(ShizukuState.MISSING, ShizukuState.of(false, true, Boolean.TRUE, true));
        assertEquals(ShizukuState.CHECKING, ShizukuState.of(true, true, null, false));
        assertEquals(ShizukuState.RUNNING, ShizukuState.of(true, false, Boolean.TRUE, false));
        assertEquals(ShizukuState.STOPPED, ShizukuState.of(true, false, Boolean.FALSE, false));
        assertEquals(ShizukuState.UNAUTHORIZED, ShizukuState.of(true, false, null, true));
        assertEquals(ShizukuState.UNKNOWN, ShizukuState.of(true, false, null, false));
    }

    @Test
    public void noAnswerIsCheckedAgainNotBlamedOnShizuku() {
        assertEquals(ShizukuState.Next.CHECK_AGAIN, ShizukuState.UNKNOWN.next());
        assertEquals(ShizukuState.Next.OPEN_SHIZUKU, ShizukuState.UNAUTHORIZED.next());
        assertEquals(ShizukuState.Next.OPEN_SHIZUKU, ShizukuState.STOPPED.next());
        assertEquals(ShizukuState.Next.WAIT, ShizukuState.CHECKING.next());
        assertEquals(ShizukuState.Next.INSTALL, ShizukuState.MISSING.next());
        assertEquals(ShizukuState.Next.NONE, ShizukuState.RUNNING.next());
    }

    @Test
    public void repeatedSilenceOpensTermuxInsteadOfAskingAgainForever() {
        assertEquals(ShizukuState.Next.CHECK_AGAIN, ShizukuState.UNKNOWN.next(0));
        assertEquals(ShizukuState.Next.CHECK_AGAIN, ShizukuState.UNKNOWN.next(1));
        assertEquals(ShizukuState.Next.OPEN_TERMUX, ShizukuState.UNKNOWN.next(2));
        assertEquals(ShizukuState.Next.OPEN_TERMUX, ShizukuState.UNKNOWN.next(5));
        // Only silence counts: an answer from Shizuku keeps its own step whatever came before.
        assertEquals(ShizukuState.Next.OPEN_SHIZUKU, ShizukuState.UNAUTHORIZED.next(5));
        assertEquals(ShizukuState.Next.OPEN_SHIZUKU, ShizukuState.STOPPED.next(5));
        assertEquals(ShizukuState.Next.NONE, ShizukuState.RUNNING.next(5));
        assertEquals(ShizukuState.Next.WAIT, ShizukuState.CHECKING.next(5));
    }

    @Test
    public void theWaitOutlastsTheStatusScriptsOwnRetries() {
        // setup.sh shizuku-status: three rish tries of timeout -k 2 8, with 1.5 s between them.
        long scriptWorstCase = 3 * (8 + 2) * 1000L + 2 * 1500L;
        assertTrue(ShizukuState.CHECK_TIMEOUT_MS >= scriptWorstCase + 20_000L);
    }

    @Test
    public void aLateAnswerToTheLatestCheckIsUsed() {
        assertTrue(ShizukuState.useAnswer(42L, 42L, false));
        assertFalse(ShizukuState.useAnswer(41L, 42L, false));
        assertFalse(ShizukuState.useAnswer(0L, 0L, false));
        assertFalse(ShizukuState.useAnswer(42L, 42L, true));
    }

    @Test
    public void toneSaysWhetherTheUserHasSomethingToDo() {
        assertEquals(StatusTone.ATTENTION, ShizukuState.MISSING.tone());
        assertEquals(StatusTone.ATTENTION, ShizukuState.STOPPED.tone());
        assertEquals(StatusTone.ATTENTION, ShizukuState.UNAUTHORIZED.tone());
        assertEquals(StatusTone.GOOD, ShizukuState.RUNNING.tone());
        assertEquals(StatusTone.WORKING, ShizukuState.CHECKING.tone());
        // No answer has no known cause: it does not ask the user for anything by colour.
        assertEquals(StatusTone.NEUTRAL, ShizukuState.UNKNOWN.tone());
    }
}
