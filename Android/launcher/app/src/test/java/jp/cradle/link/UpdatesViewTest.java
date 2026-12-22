package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

import org.junit.Test;

public final class UpdatesViewTest {
    @Test
    public void nothingKnownOffersTheCheck() {
        UpdatesView view = UpdatesView.of(new UpdatesView.State());
        assertEquals(UpdatesView.Status.NOT_CHECKED, view.status);
        assertEquals(StatusTone.NEUTRAL, view.tone);
        assertEquals(UpdatesView.Action.CHECK, view.primary);
        assertFalse(view.checkLink);
        assertFalse(view.serverRow);
    }

    @Test
    public void upToDateAndFailedChecks() {
        UpdatesView.State state = new UpdatesView.State();
        state.checked = true;
        assertEquals(UpdatesView.Status.UP_TO_DATE, UpdatesView.of(state).status);
        assertEquals(StatusTone.GOOD, UpdatesView.of(state).tone);
        state.checkFailed = true;
        assertEquals(UpdatesView.Status.CHECK_FAILED, UpdatesView.of(state).status);
        assertEquals(StatusTone.BAD, UpdatesView.of(state).tone);
        assertEquals(UpdatesView.Action.CHECK, UpdatesView.of(state).primary);
    }

    @Test
    public void theLauncherUpdateLeadsAndTheServerGetsItsOwnRow() {
        UpdatesView.State state = new UpdatesView.State();
        state.appAvailable = true;
        state.serverOutdated = true;
        state.checkFailed = true;
        UpdatesView view = UpdatesView.of(state);
        assertEquals(UpdatesView.Status.APP_AVAILABLE, view.status);
        assertEquals(StatusTone.ATTENTION, view.tone);
        assertEquals(UpdatesView.Action.APP_UPDATE, view.primary);
        assertTrue(view.checkLink);
        assertTrue(view.serverRow);
    }

    @Test
    public void anOutdatedServerAloneIsTheMainButton() {
        UpdatesView.State state = new UpdatesView.State();
        state.serverOutdated = true;
        UpdatesView view = UpdatesView.of(state);
        assertEquals(UpdatesView.Status.SERVER_AVAILABLE, view.status);
        assertEquals(UpdatesView.Action.SERVER_UPDATE, view.primary);
        assertTrue(view.checkLink);
        assertFalse(view.serverRow);
    }

    @Test
    public void aRunningServerPhaseHidesTheServerButton() {
        UpdatesView.State state = new UpdatesView.State();
        state.serverOutdated = true;
        state.serverBusy = true;
        state.serverInstalling = true;
        UpdatesView view = UpdatesView.of(state);
        assertEquals(UpdatesView.Status.UPDATING_SERVER, view.status);
        assertEquals(StatusTone.WORKING, view.tone);
        assertEquals(UpdatesView.Action.CHECK, view.primary);
        state.appAvailable = true;
        assertFalse(UpdatesView.of(state).serverRow);
    }

    @Test
    public void aDownloadingLauncherKeepsItsButton() {
        UpdatesView.State state = new UpdatesView.State();
        state.appAvailable = true;
        state.appDownloading = true;
        UpdatesView view = UpdatesView.of(state);
        assertEquals(UpdatesView.Status.DOWNLOADING, view.status);
        assertEquals(UpdatesView.Action.APP_UPDATE, view.primary);
        state.appDownloading = false;
        state.installPending = true;
        assertEquals(UpdatesView.Status.INSTALLING, UpdatesView.of(state).status);
        state.installPending = false;
        state.checking = true;
        assertEquals(UpdatesView.Status.CHECKING, UpdatesView.of(state).status);
    }
}
