package jp.cradle.link;

import static org.junit.Assert.assertEquals;

import org.junit.Test;

public final class SummaryToneTest {
    @Test
    public void gameFilesRow() {
        assertEquals(StatusTone.WORKING, SummaryTone.files(true, false));
        assertEquals(StatusTone.ATTENTION, SummaryTone.files(false, false));
        assertEquals(StatusTone.NEUTRAL, SummaryTone.files(false, true));
    }

    @Test
    public void modRow() {
        assertEquals(StatusTone.WORKING, SummaryTone.mods(true, true));
        assertEquals(StatusTone.ATTENTION, SummaryTone.mods(false, true));
        assertEquals(StatusTone.NEUTRAL, SummaryTone.mods(false, false));
    }

    @Test
    public void updateRowIsQuietWhenUpToDate() {
        UpdatesView.State state = new UpdatesView.State();
        state.checked = true;
        assertEquals(StatusTone.NEUTRAL, SummaryTone.updates(UpdatesView.of(state)));
        state.appAvailable = true;
        assertEquals(StatusTone.ATTENTION, SummaryTone.updates(UpdatesView.of(state)));
    }

    @Test
    public void serverRowFollowsTheHeadline() {
        assertEquals(StatusTone.WORKING, SummaryTone.server(true, true, false, false, false));
        assertEquals(StatusTone.WORKING, SummaryTone.server(false, false, true, false, false));
        assertEquals(StatusTone.BAD, SummaryTone.server(false, true, false, false, true));
        assertEquals(StatusTone.GOOD, SummaryTone.server(false, false, false, true, false));
        assertEquals(StatusTone.ATTENTION, SummaryTone.server(false, false, false, false, true));
        assertEquals(StatusTone.NEUTRAL, SummaryTone.server(false, false, false, false, false));
    }
}
