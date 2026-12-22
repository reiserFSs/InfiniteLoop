package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertSame;
import static org.junit.Assert.assertTrue;

import org.junit.Test;

public final class ModLivenessTest {
    private static final long SENT = 1_000_000L;

    @Test
    public void answersAreReadFromWhatSetupPrints() {
        ModLiveness.Answer running = ModLiveness.parse(true,
            "mod-run=running\ncommand=mod-apply\nphase=Building selected MODs\nlog-age=3\n");
        assertEquals(ModLiveness.Run.RUNNING, running.run);
        assertEquals("mod-apply", running.command);
        assertEquals("Building selected MODs", running.phase);
        assertEquals("3", running.logAge);
        assertEquals(ModLiveness.Run.ENDED, ModLiveness.parse(true, "mod-run=ended\nphase=Installing MOD bundle\n").run);
        // No run was ever recorded: the command never started (Termux was stopped before it ran it).
        assertEquals(ModLiveness.Run.ENDED, ModLiveness.parse(true, "mod-run=none\n").run);
    }

    @Test
    public void anythingElseIsNoAnswerAboutTheRun() {
        // An older setup.sh without mod-alive prints its usage and fails: the wait goes on to its deadline, as before.
        assertEquals(ModLiveness.Run.UNKNOWN, ModLiveness.parse(false, "Usage: bash setup.sh {install ...}\n").run);
        assertEquals(ModLiveness.Run.UNKNOWN, ModLiveness.parse(false, "mod-run=ended\n").run);
        assertEquals(ModLiveness.Run.UNKNOWN, ModLiveness.parse(true, "").run);
        assertEquals(ModLiveness.Run.UNKNOWN, ModLiveness.parse(true, null).run);
        assertEquals(ModLiveness.Run.UNKNOWN, ModLiveness.parse(true, "mod-run=maybe\n").run);
        ModLiveness.Answer odd = ModLiveness.parse(true, "mod-run=ended\nlog-age=soon\n");
        assertNull(odd.logAge);
    }

    @Test
    public void theFirstQuestionWaitsAMinuteThenOneEveryFortyFiveSeconds() {
        ModLiveness state = ModLiveness.NONE;
        assertFalse(state.probeDue(SENT, SENT + ModLiveness.FIRST_PROBE_MS - 1, false));
        assertTrue(state.probeDue(SENT, SENT + ModLiveness.FIRST_PROBE_MS, false));
        assertEquals(SENT + ModLiveness.FIRST_PROBE_MS, state.nextCheckAt(SENT, false));
        long asked = SENT + ModLiveness.FIRST_PROBE_MS;
        state = state.probeSent(asked);
        // Outstanding: no second question on top of it, and the next look is when its time is up.
        assertFalse(state.probeDue(SENT, asked + ModLiveness.INTERVAL_MS, true));
        assertEquals(asked + ModLiveness.ANSWER_MS, state.nextCheckAt(SENT, true));
        state = state.answered(ModLiveness.Run.RUNNING);
        assertFalse(state.probeDue(SENT, asked + ModLiveness.INTERVAL_MS - 1, false));
        assertTrue(state.probeDue(SENT, asked + ModLiveness.INTERVAL_MS, false));
        assertEquals(asked + ModLiveness.INTERVAL_MS, state.nextCheckAt(SENT, false));
    }

    @Test
    public void twoOverAnswersInARowEndTheWait() {
        ModLiveness state = ModLiveness.NONE.probeSent(SENT + 60_000).answered(ModLiveness.Run.ENDED);
        // One is not enough: a run that has just finished delivers its own result before the next question.
        assertFalse(state.interrupted());
        state = state.probeSent(SENT + 105_000).answered(ModLiveness.Run.ENDED);
        assertTrue(state.interrupted());
    }

    @Test
    public void aRunningOrUnclearAnswerStartsTheCountAgain() {
        ModLiveness state = ModLiveness.NONE.probeSent(1).answered(ModLiveness.Run.ENDED)
            .probeSent(2).answered(ModLiveness.Run.RUNNING).probeSent(3).answered(ModLiveness.Run.ENDED);
        assertFalse(state.interrupted());
        state = ModLiveness.NONE.probeSent(1).answered(ModLiveness.Run.ENDED)
            .probeSent(2).answered(ModLiveness.Run.UNKNOWN).probeSent(3).answered(ModLiveness.Run.ENDED);
        assertFalse(state.interrupted());
    }

    @Test
    public void unansweredQuestionsOnlyAddAHintAndNeverEndTheWait() {
        long asked = SENT + 60_000;
        ModLiveness state = ModLiveness.NONE.probeSent(asked);
        assertFalse(state.probeOverdue(asked + ModLiveness.ANSWER_MS - 1, true));
        assertTrue(state.probeOverdue(asked + ModLiveness.ANSWER_MS, true));
        // Answered meanwhile (the channel is gone): nothing is overdue.
        assertFalse(state.probeOverdue(asked + ModLiveness.ANSWER_MS, false));
        state = state.unanswered();
        assertFalse(state.termuxSilent());
        state = state.probeSent(asked + ModLiveness.INTERVAL_MS).unanswered();
        assertTrue(state.termuxSilent());
        assertFalse(state.interrupted());
        // Termux answers again: the hint goes.
        state = state.probeSent(asked + 2 * ModLiveness.INTERVAL_MS).answered(ModLiveness.Run.RUNNING);
        assertFalse(state.termuxSilent());
    }

    @Test
    public void anOverAnswerBeforeASilenceStillCounts() {
        ModLiveness state = ModLiveness.NONE.probeSent(1).answered(ModLiveness.Run.ENDED).probeSent(2).unanswered()
            .probeSent(3).answered(ModLiveness.Run.ENDED);
        assertTrue(state.interrupted());
    }

    @Test
    public void theStateSurvivesARecreatedScreenButNotAReboot() {
        ModLiveness state = ModLiveness.NONE.probeSent(SENT + 60_000).answered(ModLiveness.Run.ENDED).probeSent(SENT + 105_000)
            .unanswered();
        ModLiveness restored = ModLiveness.restore(state.save(), SENT + 120_000);
        assertEquals(state.ended, restored.ended);
        assertEquals(state.silent, restored.silent);
        assertEquals(state.lastProbeAt, restored.lastProbeAt);
        // elapsedRealtime started again: a time ahead of now was saved before a reboot.
        assertSame(ModLiveness.NONE, ModLiveness.restore(state.save(), 5_000));
        assertSame(ModLiveness.NONE, ModLiveness.restore(null, SENT));
        assertSame(ModLiveness.NONE, ModLiveness.restore("garbage", SENT));
        assertSame(ModLiveness.NONE, ModLiveness.restore("1|x|3", SENT));
    }
}
