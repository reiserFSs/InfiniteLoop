package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

import org.junit.Test;

public final class HomeActionTest {
    private static HomeAction.State stopped() {
        HomeAction.State state = new HomeAction.State();
        state.gameInstalled = true;
        return state;
    }

    private static void assertAction(HomeAction.State state, HomeAction.Action action, HomeAction.Label label, boolean enabled) {
        HomeAction home = HomeAction.decide(state);
        assertEquals(action, home.action);
        assertEquals(label, home.label);
        assertEquals(enabled, home.enabled);
    }

    @Test
    public void aStoppedServerIsOneTapOnPlay() {
        HomeAction.State state = stopped();
        assertAction(state, HomeAction.Action.PLAY, HomeAction.Label.PLAY, true);
        assertEquals(R.string.step_play, HomeAction.decide(state).labelRes());
    }

    @Test
    public void aRunningServerIsPlayToo() {
        HomeAction.State state = stopped();
        state.ready = true;
        assertAction(state, HomeAction.Action.PLAY, HomeAction.Label.PLAY, true);
        // A stale "timed out" flag does not turn a running server into Try again.
        state.timedOut = true;
        assertAction(state, HomeAction.Action.PLAY, HomeAction.Label.PLAY, true);
    }

    @Test
    public void aFailedOrHalfStartedServerSaysTryAgainAndPlays() {
        HomeAction.State state = stopped();
        state.timedOut = true;
        assertAction(state, HomeAction.Action.PLAY, HomeAction.Label.TRY_AGAIN, true);
        assertEquals(R.string.ex_retry, HomeAction.decide(state).labelRes());
        state.timedOut = false;
        state.partial = true;
        assertAction(state, HomeAction.Action.PLAY, HomeAction.Label.TRY_AGAIN, true);
    }

    @Test
    public void startingAndStoppingAreShownAndCannotBePressed() {
        HomeAction.State state = stopped();
        state.starting = true;
        assertAction(state, HomeAction.Action.NONE, HomeAction.Label.STARTING, false);
        assertEquals(R.string.starting, HomeAction.decide(state).labelRes());
        state.stopping = true;
        assertAction(state, HomeAction.Action.NONE, HomeAction.Label.STOPPING, false);
        assertEquals(R.string.stopping, HomeAction.decide(state).labelRes());
    }

    @Test
    public void aPlayUnderWayCanAlwaysBeCancelled() {
        HomeAction.State state = stopped();
        state.playing = true;
        state.starting = true;
        assertAction(state, HomeAction.Action.CANCEL_PLAY, HomeAction.Label.CANCEL, true);
        state.updating = true;
        state.accountWork = true;
        state.gameInstalled = false;
        assertAction(state, HomeAction.Action.CANCEL_PLAY, HomeAction.Label.CANCEL, true);
        assertEquals(R.string.step_cancel, HomeAction.decide(state).labelRes());
    }

    @Test
    public void aRestartThatWillOpenTheGameCanBeCancelled() {
        HomeAction.State state = stopped();
        state.starting = true;
        state.stopping = true;
        state.playAfterRestart = true;
        assertAction(state, HomeAction.Action.CANCEL_PLAY, HomeAction.Label.CANCEL, true);
    }

    @Test
    public void accountWorkIsNamedAndNotADeadButton() {
        HomeAction.State state = stopped();
        state.accountWork = true;
        assertAction(state, HomeAction.Action.NONE, HomeAction.Label.ACCOUNTS, false);
        assertEquals(R.string.home_accounts_busy, HomeAction.decide(state).labelRes());
        // Account work that stops the server first still says what it is for.
        state.starting = true;
        state.stopping = true;
        assertAction(state, HomeAction.Action.NONE, HomeAction.Label.ACCOUNTS, false);
        state.ready = true;
        state.timedOut = true;
        assertAction(state, HomeAction.Action.NONE, HomeAction.Label.ACCOUNTS, false);
    }

    @Test
    public void anUpdateComesBeforeEverythingButAPlay() {
        HomeAction.State state = stopped();
        state.updating = true;
        state.accountWork = true;
        state.starting = true;
        assertAction(state, HomeAction.Action.NONE, HomeAction.Label.UPDATING, false);
        assertEquals(R.string.st_updating, HomeAction.decide(state).labelRes());
    }

    @Test
    public void aMissingGameOffersToGetIt() {
        HomeAction.State state = stopped();
        state.gameInstalled = false;
        assertAction(state, HomeAction.Action.GET_GAME, HomeAction.Label.GET_GAME, true);
        assertEquals(R.string.home_get_game, HomeAction.decide(state).labelRes());
        state.ready = true;
        assertAction(state, HomeAction.Action.GET_GAME, HomeAction.Label.GET_GAME, true);
        state.timedOut = true;
        state.partial = true;
        assertAction(state, HomeAction.Action.GET_GAME, HomeAction.Label.GET_GAME, true);
        // Running work is still waited for first.
        state.starting = true;
        assertAction(state, HomeAction.Action.NONE, HomeAction.Label.STARTING, false);
    }

    @Test
    public void aCustomServerFollowsTheSameRules() {
        // With another server, "ready" means the relay alone is up; the button does not change meaning.
        HomeAction.State state = stopped();
        assertAction(state, HomeAction.Action.PLAY, HomeAction.Label.PLAY, true);
        state.ready = true;
        assertAction(state, HomeAction.Action.PLAY, HomeAction.Label.PLAY, true);
        state.ready = false;
        state.timedOut = true;
        assertAction(state, HomeAction.Action.PLAY, HomeAction.Label.TRY_AGAIN, true);
    }

    @Test
    public void onlyTheWaitingStatesAreDisabled() {
        for (int bits = 0; bits < 1 << 11; bits++) {
            HomeAction.State state = new HomeAction.State();
            state.playing = (bits & 1) != 0;
            state.playAfterRestart = (bits & 2) != 0;
            state.updating = (bits & 4) != 0;
            state.starting = (bits & 8) != 0;
            state.stopping = (bits & 16) != 0;
            state.accountWork = (bits & 32) != 0;
            state.gameInstalled = (bits & 64) != 0;
            state.ready = (bits & 128) != 0;
            state.timedOut = (bits & 256) != 0;
            state.termuxInstalled = (bits & 512) != 0;
            state.modWork = (bits & 1024) != 0;
            HomeAction home = HomeAction.decide(state);
            boolean waiting = !state.playing && !state.playAfterRestart
                && (state.updating || state.starting || state.accountWork || state.modWork);
            assertEquals("state " + bits, !waiting, home.enabled);
            // A pressable button always does something; a disabled one never does.
            assertEquals("state " + bits, home.enabled, home.action != HomeAction.Action.NONE);
            if (home.action == HomeAction.Action.PLAY) assertTrue(state.gameInstalled && state.termuxInstalled);
            if (!state.termuxInstalled) assertFalse(home.action == HomeAction.Action.GET_GAME);
            if (!state.gameInstalled) assertFalse(home.action == HomeAction.Action.PLAY);
        }
    }

    @Test
    public void withoutTermuxTheButtonLeadsBackToSetup() {
        HomeAction.State state = stopped();
        state.termuxInstalled = false;
        assertAction(state, HomeAction.Action.SET_UP, HomeAction.Label.SET_UP, true);
        assertEquals(R.string.fix_setup, HomeAction.decide(state).labelRes());
        // Termux comes before the game: setup ends with the game step itself.
        state.gameInstalled = false;
        assertAction(state, HomeAction.Action.SET_UP, HomeAction.Label.SET_UP, true);
    }

    @Test
    public void aMODApplyHoldsThePlayButton() {
        HomeAction.State state = stopped();
        state.modWork = true;
        assertAction(state, HomeAction.Action.NONE, HomeAction.Label.MODS, false);
        assertEquals(R.string.building, HomeAction.decide(state).labelRes());
        state.playing = true;
        assertAction(state, HomeAction.Action.CANCEL_PLAY, HomeAction.Label.CANCEL, true);
    }

    @Test
    public void getStartedPlaysOnlyWhenTheHomeButtonWouldSayPlay() {
        HomeAction.State state = stopped();
        assertTrue(HomeAction.decide(state).playsOnGetStarted());
        state.gameInstalled = false;
        assertFalse("get the game first", HomeAction.decide(state).playsOnGetStarted());
        state = stopped();
        state.timedOut = true;
        assertFalse("a failed start is shown, not retried", HomeAction.decide(state).playsOnGetStarted());
        state = stopped();
        state.modWork = true;
        assertFalse("busy", HomeAction.decide(state).playsOnGetStarted());
        state = stopped();
        state.termuxInstalled = false;
        assertFalse(HomeAction.decide(state).playsOnGetStarted());
        state = stopped();
        state.playing = true;
        assertFalse("never cancels a play", HomeAction.decide(state).playsOnGetStarted());
    }
}
