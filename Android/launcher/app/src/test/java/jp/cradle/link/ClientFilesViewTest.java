package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

import org.junit.Test;

public final class ClientFilesViewTest {
    private static final ClientFilesGate.Reason READY = ClientFilesGate.Reason.READY;
    private static final ClientFilesGate.Reason RUNNING = ClientFilesGate.Reason.RUNNING;

    private static ClientFilesView.LastCheck last(String result, int count) {
        return ClientFilesView.LastCheck.restore(result, count, 1_700_000_000_000L, 42L, 42L);
    }

    @Test
    public void aMissingGameOffersOnlyGettingIt() {
        ClientFilesView view = ClientFilesView.of(false, READY, null, true, true, last("complete", 0));
        assertEquals(ClientFilesView.Status.NOT_INSTALLED, view.status);
        assertEquals(ClientFilesView.Action.GET_GAME, view.primary);
        assertTrue(view.primaryEnabled);
        assertFalse(view.deepCheckShown);
        // Setup that is not finished does not stop the download page from opening.
        assertTrue(ClientFilesView.of(false, ClientFilesGate.Reason.TERMUX_MISSING, null, false, false, null).primaryEnabled);
    }

    @Test
    public void aFirstVisitOffersTheQuickCheck() {
        ClientFilesView view = ClientFilesView.of(true, READY, null, false, false, null);
        assertEquals(ClientFilesView.Status.NOT_CHECKED, view.status);
        assertEquals(StatusTone.NEUTRAL, view.tone);
        assertEquals(ClientFilesView.Action.CHECK, view.primary);
        assertTrue(view.primaryEnabled);
        assertTrue(view.deepCheckShown);
        assertTrue(view.deepCheckEnabled);
        assertEquals(ClientFilesView.Wait.NONE, view.wait);
    }

    @Test
    public void foundMissingFilesMakeTheRepairTheMainButton() {
        ClientFilesView view = ClientFilesView.of(true, READY, null, true, false, null);
        assertEquals(ClientFilesView.Status.MISSING, view.status);
        assertEquals(StatusTone.ATTENTION, view.tone);
        assertEquals(ClientFilesView.Action.REPAIR, view.primary);
    }

    @Test
    public void aKeptAnswerWithoutAPlanChecksAgainRatherThanRepairingBlind() {
        ClientFilesView view = ClientFilesView.of(true, READY, null, false, false, last("missing", 3));
        assertEquals(ClientFilesView.Status.MISSING, view.status);
        assertEquals(ClientFilesView.Action.CHECK, view.primary);
        assertEquals(ClientFilesView.Status.COMPLETE, ClientFilesView.of(true, READY, null, false, false, last("complete", 0)).status);
        assertEquals(StatusTone.GOOD, ClientFilesView.of(true, READY, null, false, false, last("complete", 0)).tone);
        assertEquals(ClientFilesView.Status.REPAIRED, ClientFilesView.of(true, READY, null, false, false, last("repaired", 7)).status);
    }

    @Test
    public void aFailureShowsAsAProblemAndKeepsItsRepairPlan() {
        // "Close the game before repairing" keeps the plan: the main button is still the repair.
        ClientFilesView kept = ClientFilesView.of(true, READY, null, true, true, null);
        assertEquals(ClientFilesView.Status.PROBLEM, kept.status);
        assertEquals(StatusTone.BAD, kept.tone);
        assertEquals(ClientFilesView.Action.REPAIR, kept.primary);
        assertEquals(ClientFilesView.Action.CHECK, ClientFilesView.of(true, READY, null, false, true, last("complete", 0)).primary);
    }

    @Test
    public void aRunningCheckOrRepairShowsProgressWithoutButtons() {
        for (String operation : new String[] {"quick", "check"}) {
            ClientFilesView view = ClientFilesView.of(true, RUNNING, operation, false, false, null);
            assertEquals(ClientFilesView.Status.CHECKING, view.status);
            assertEquals(ClientFilesView.Action.NONE, view.primary);
            assertFalse(view.primaryEnabled);
            assertFalse(view.deepCheckShown);
        }
        ClientFilesView repair = ClientFilesView.of(true, RUNNING, "repair", true, false, null);
        assertEquals(ClientFilesView.Status.REPAIRING, repair.status);
        assertEquals(StatusTone.WORKING, repair.tone);
        assertEquals(ClientFilesView.Action.NONE, repair.primary);
    }

    @Test
    public void aPreDownloadOrAnotherGamesJobHoldsTheButtonsAndSaysWhy() {
        ClientFilesView preload = ClientFilesView.of(true, RUNNING, "update", false, false, last("complete", 0));
        assertEquals(ClientFilesView.Status.COMPLETE, preload.status);
        assertEquals(ClientFilesView.Action.CHECK, preload.primary);
        assertFalse(preload.primaryEnabled);
        assertFalse(preload.deepCheckEnabled);
        assertEquals(ClientFilesView.Wait.PRELOAD, preload.wait);
        assertEquals(ClientFilesView.Wait.OTHER_JOB, ClientFilesView.of(true, RUNNING, null, false, false, null).wait);
    }

    @Test
    public void anUnreadyGateDisablesWithoutAWaitLineOfItsOwn() {
        for (ClientFilesGate.Reason reason : new ClientFilesGate.Reason[] {ClientFilesGate.Reason.TERMUX_MISSING,
                ClientFilesGate.Reason.TERMUX_DISABLED, ClientFilesGate.Reason.NO_RUNTIME, ClientFilesGate.Reason.BUSY}) {
            ClientFilesView view = ClientFilesView.of(true, reason, null, true, false, null);
            assertFalse(reason.name(), view.primaryEnabled);
            assertFalse(reason.name(), view.deepCheckEnabled);
            assertTrue(reason.name(), view.deepCheckShown);
            // The gate's own reason line (with its fix button) explains these.
            assertEquals(reason.name(), ClientFilesView.Wait.NONE, view.wait);
        }
    }

    @Test
    public void progressComesFromBytesThenFilesAndIsNeverAheadOfTheWork() {
        assertEquals(0.5f, ClientFilesView.fraction(1, 10, 50, 100), 0.0001f);
        assertEquals(0.3f, ClientFilesView.fraction(3, 10, 0, 0), 0.0001f);
        assertEquals(-1f, ClientFilesView.fraction(0, 0, 0, 0), 0f);
        assertEquals(1f, ClientFilesView.fraction(12, 10, 500, 100), 0f);
        assertEquals(0f, ClientFilesView.fraction(-1, 10, 0, 0), 0f);
        assertEquals("99%", ClientFilesView.percent(0.999f));
        assertEquals("100%", ClientFilesView.percent(1f));
        assertEquals("0%", ClientFilesView.percent(0f));
        assertEquals("", ClientFilesView.percent(-1f));
        assertEquals("", ClientFilesView.percent(Float.NaN));
    }

    @Test
    public void aKeptAnswerBelongsToOneBuildOfTheGame() {
        assertNotNull(ClientFilesView.LastCheck.restore("missing", 4, 5L, 9L, 9L));
        assertEquals(4, ClientFilesView.LastCheck.restore("missing", 4, 5L, 9L, 9L).count);
        // Updated or reinstalled since: unknown again.
        assertNull(ClientFilesView.LastCheck.restore("missing", 4, 5L, 9L, 10L));
        assertNull(ClientFilesView.LastCheck.restore("complete", 0, 5L, 0L, 0L));
    }

    @Test
    public void malformedKeptAnswersAreIgnored() {
        assertNull(ClientFilesView.LastCheck.restore(null, 0, 5L, 9L, 9L));
        assertNull(ClientFilesView.LastCheck.restore("bogus", 1, 5L, 9L, 9L));
        assertNull(ClientFilesView.LastCheck.restore("complete", 2, 5L, 9L, 9L));
        assertNull(ClientFilesView.LastCheck.restore("missing", 0, 5L, 9L, 9L));
        assertNull(ClientFilesView.LastCheck.restore("repaired", -1, 5L, 9L, 9L));
        assertNull(ClientFilesView.LastCheck.restore("complete", 0, 0L, 9L, 9L));
        assertEquals("repaired", ClientFilesView.LastCheck.stored(ClientFilesView.LastCheck.Result.REPAIRED));
        assertEquals(ClientFilesView.LastCheck.Result.REPAIRED,
            ClientFilesView.LastCheck.restore("repaired", 3, 5L, 9L, 9L).result);
    }
}
