package jp.cradle.link;

import static org.junit.Assert.assertEquals;

import org.junit.Test;

public final class DiagnosticsViewTest {
    @Test
    public void partsReadLikeTheHomeChain() {
        assertEquals(DiagnosticsView.Part.CHECKING, DiagnosticsView.part(false, true, true, true));
        assertEquals(DiagnosticsView.Part.UP, DiagnosticsView.part(true, true, true, true));
        assertEquals(DiagnosticsView.Part.STARTING, DiagnosticsView.part(true, false, true, true));
        assertEquals(DiagnosticsView.Part.FAILED, DiagnosticsView.part(true, false, false, true));
        assertEquals(DiagnosticsView.Part.DOWN, DiagnosticsView.part(true, false, false, false));
    }

    @Test
    public void onlyRunningFailedAndStartingPartsAreColoured() {
        assertEquals(StatusTone.GOOD, DiagnosticsView.tone(DiagnosticsView.Part.UP));
        assertEquals(StatusTone.WORKING, DiagnosticsView.tone(DiagnosticsView.Part.STARTING));
        assertEquals(StatusTone.BAD, DiagnosticsView.tone(DiagnosticsView.Part.FAILED));
        assertEquals(StatusTone.NEUTRAL, DiagnosticsView.tone(DiagnosticsView.Part.DOWN));
        assertEquals(StatusTone.NEUTRAL, DiagnosticsView.tone(DiagnosticsView.Part.CHECKING));
    }
}
