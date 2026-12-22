package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

import java.util.ArrayList;
import java.util.List;

import org.junit.Test;

public final class DiagnosticsSummaryTest {
    private static DiagnosticsSummary.State installed() {
        DiagnosticsSummary.State state = new DiagnosticsSummary.State();
        state.termuxInstalled = true;
        state.termuxPermission = true;
        state.termuxReady = true;
        state.runtimeInstalled = true;
        state.clientInstalled = true;
        state.servicesKnown = true;
        return state;
    }

    private static List<Integer> texts(DiagnosticsSummary summary, DiagnosticsSummary.Mark mark) {
        List<Integer> texts = new ArrayList<>();
        for (DiagnosticsSummary.Line line : summary.lines) if (line.mark == mark) texts.add(line.text);
        return texts;
    }

    @Test
    public void everythingRunningSaysPlay() {
        DiagnosticsSummary.State state = installed();
        java.util.Arrays.fill(state.partsUp, true);
        state.ready = true;
        DiagnosticsSummary summary = DiagnosticsSummary.of(state);
        assertEquals(DiagnosticsSummary.Next.PLAY, summary.next);
        assertTrue(texts(summary, DiagnosticsSummary.Mark.PROBLEM).isEmpty());
        assertEquals(3 + DiagnosticsSummary.PART_NAMES.length, texts(summary, DiagnosticsSummary.Mark.OK).size());
    }

    @Test
    public void missingTermuxComesFirstAndLeadsToSetup() {
        DiagnosticsSummary.State state = new DiagnosticsSummary.State();
        DiagnosticsSummary summary = DiagnosticsSummary.of(state);
        assertEquals(DiagnosticsSummary.Next.SETUP, summary.next);
        assertEquals(ErrorHints.Fix.SETUP, summary.next.fix);
        assertEquals(R.string.diag_termux_missing, summary.lines.get(0).text);
        assertTrue(texts(summary, DiagnosticsSummary.Mark.PROBLEM).contains(R.string.diag_game_missing));
        // Without a working Termux the parts cannot be checked, so none is listed as stopped.
        for (DiagnosticsSummary.Line line : summary.lines) assertEquals(0, line.part);
    }

    @Test
    public void turnedOffTermuxOpensItsSettings() {
        DiagnosticsSummary.State state = installed();
        state.termuxDisabled = true;
        DiagnosticsSummary summary = DiagnosticsSummary.of(state);
        assertEquals(DiagnosticsSummary.Next.TERMUX_SETTINGS, summary.next);
        assertEquals(ErrorHints.Fix.TERMUX_SETTINGS, summary.next.fix);
        assertEquals(R.string.diag_termux_off, summary.lines.get(0).text);
    }

    @Test
    public void missingServerAndGameAskForSetupFirst() {
        DiagnosticsSummary.State state = installed();
        state.runtimeInstalled = false;
        state.clientInstalled = false;
        assertEquals(DiagnosticsSummary.Next.SETUP, DiagnosticsSummary.of(state).next);
        state.runtimeInstalled = true;
        assertEquals(DiagnosticsSummary.Next.INSTALL_GAME, DiagnosticsSummary.of(state).next);
        // A missing game is not a dead end: the dialog's button gets it.
        assertEquals(ErrorHints.Fix.GET_GAME, DiagnosticsSummary.Next.INSTALL_GAME.fix);
        assertEquals(R.string.home_get_game, DiagnosticsSummary.Next.INSTALL_GAME.action);
    }

    @Test
    public void stoppedServerSaysStartAndHalfStartedSaysRetry() {
        DiagnosticsSummary.State state = installed();
        DiagnosticsSummary summary = DiagnosticsSummary.of(state);
        assertEquals(DiagnosticsSummary.Next.START, summary.next);
        // The home screen's button for a stopped server is PLAY, which starts it: the advice names that button.
        assertEquals(R.string.step_play, DiagnosticsSummary.Next.START.arg);
        assertEquals(DiagnosticsSummary.PART_NAMES.length, texts(summary, DiagnosticsSummary.Mark.PROBLEM).size());
        state.partsUp[0] = true;
        state.partial = true;
        assertEquals(DiagnosticsSummary.Next.RETRY, DiagnosticsSummary.of(state).next);
        state.partial = false;
        state.timedOut = true;
        assertEquals(DiagnosticsSummary.Next.RETRY, DiagnosticsSummary.of(state).next);
    }

    @Test
    public void runningWorkIsWaitedFor() {
        DiagnosticsSummary.State state = installed();
        state.starting = true;
        assertEquals(DiagnosticsSummary.Next.WAIT_START, DiagnosticsSummary.of(state).next);
        state.stopping = true;
        assertEquals(DiagnosticsSummary.Next.WAIT_STOP, DiagnosticsSummary.of(state).next);
        state.updating = true;
        assertEquals(DiagnosticsSummary.Next.WAIT_UPDATE, DiagnosticsSummary.of(state).next);
        assertEquals(0, DiagnosticsSummary.Next.WAIT_UPDATE.action);
    }

    @Test
    public void unansweredPortCheckIsNotReportedAsStopped() {
        DiagnosticsSummary.State state = installed();
        state.servicesKnown = false;
        DiagnosticsSummary summary = DiagnosticsSummary.of(state);
        assertEquals(DiagnosticsSummary.Next.WAIT_CHECK, summary.next);
        assertFalse(texts(summary, DiagnosticsSummary.Mark.PROBLEM).contains(R.string.diag_part_down));
    }

    @Test
    public void anotherServerListsOnlyTheConnection() {
        DiagnosticsSummary.State state = installed();
        state.customServer = true;
        state.partsUp[DiagnosticsSummary.PART_NAMES.length - 1] = true;
        state.ready = true;
        DiagnosticsSummary summary = DiagnosticsSummary.of(state);
        List<Integer> parts = new ArrayList<>();
        for (DiagnosticsSummary.Line line : summary.lines) if (line.part != 0) parts.add(line.part);
        assertEquals(List.of(R.string.chain_connection), parts);
        assertTrue(texts(summary, DiagnosticsSummary.Mark.INFO).contains(R.string.diag_remote));
        assertEquals(DiagnosticsSummary.Next.PLAY, summary.next);
    }

    @Test
    public void tapSentencesNameTheMainScreenButton() {
        for (DiagnosticsSummary.Next next : DiagnosticsSummary.Next.values()) {
            assertEquals(next.name(), next.text == R.string.diag_next_tap, next.arg != 0);
            assertEquals(next.name(), next.fix != ErrorHints.Fix.NONE || next.arg != 0, next.action != 0);
        }
    }
}
