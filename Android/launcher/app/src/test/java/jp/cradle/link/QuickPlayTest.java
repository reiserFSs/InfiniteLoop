package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

import org.junit.After;
import org.junit.Before;
import org.junit.Test;

public class QuickPlayTest {
    @Before
    public void clean() {
        QuickPlay.reset();
    }

    @After
    public void cleanAfter() {
        QuickPlay.reset();
    }

    private static QuickPlay.State home(HomeAction.Action action) {
        QuickPlay.State state = new QuickPlay.State();
        state.inFront = true;
        state.home = action;
        return state;
    }

    @Test
    public void playRunsTheButtonsOwnPathWhenTheButtonWouldPlay() {
        assertEquals(QuickPlay.Run.PLAY, QuickPlay.decide(home(HomeAction.Action.PLAY)));
    }

    @Test
    public void aPlayUnderWayIsNeverCancelledByTheShortcut() {
        assertEquals(QuickPlay.Run.ALREADY_PLAYING, QuickPlay.decide(home(HomeAction.Action.CANCEL_PLAY)));
        QuickPlay.State late = home(HomeAction.Action.CANCEL_PLAY);
        late.tries = QuickPlay.WAIT_TRIES;
        assertEquals(QuickPlay.Run.ALREADY_PLAYING, QuickPlay.decide(late));
    }

    @Test
    public void setUpAndGetTheGameAreLeftToTheHomeButton() {
        assertEquals(QuickPlay.Run.NEXT_STEP, QuickPlay.decide(home(HomeAction.Action.SET_UP)));
        assertEquals(QuickPlay.Run.NEXT_STEP, QuickPlay.decide(home(HomeAction.Action.GET_GAME)));
    }

    @Test
    public void unfinishedSetupShowsTheSetupScreenAndNeverPlays() {
        for (HomeAction.Action action : HomeAction.Action.values()) {
            QuickPlay.State state = home(action);
            state.setupScreen = true;
            assertEquals(action.toString(), QuickPlay.Run.SETUP, QuickPlay.decide(state));
        }
    }

    @Test
    public void aSetupScreenStillCheckingWaitsThenShowsSetup() {
        QuickPlay.State state = home(HomeAction.Action.PLAY);
        state.setupScreen = true;
        state.setupChecking = true;
        assertEquals(QuickPlay.Run.WAIT, QuickPlay.decide(state));
        state.tries = QuickPlay.WAIT_TRIES - 1;
        assertEquals(QuickPlay.Run.SETUP, QuickPlay.decide(state));
    }

    @Test
    public void busyWorkWaitsABoundedTimeThenSaysSo() {
        QuickPlay.State state = home(HomeAction.Action.NONE);
        int waits = 0;
        while (QuickPlay.decide(state) == QuickPlay.Run.WAIT) {
            waits++;
            state.tries++;
            assertTrue("the wait must end", waits < 100);
        }
        assertEquals(QuickPlay.Run.BUSY, QuickPlay.decide(state));
        assertEquals(QuickPlay.WAIT_TRIES - 1, waits);
        assertTrue(QuickPlay.WAIT_TRIES * QuickPlay.WAIT_STEP_MS <= 10_000);
    }

    @Test
    public void becomingFreeDuringTheWaitPlays() {
        QuickPlay.State state = home(HomeAction.Action.NONE);
        assertEquals(QuickPlay.Run.WAIT, QuickPlay.decide(state));
        state.tries = 3;
        state.home = HomeAction.Action.PLAY;
        assertEquals(QuickPlay.Run.PLAY, QuickPlay.decide(state));
    }

    @Test
    public void notInFrontOrAQuestionOpenNeverPlays() {
        QuickPlay.State state = home(HomeAction.Action.PLAY);
        state.inFront = false;
        assertEquals(QuickPlay.Run.WAIT, QuickPlay.decide(state));
        state.tries = QuickPlay.WAIT_TRIES;
        assertEquals(QuickPlay.Run.BUSY, QuickPlay.decide(state));
    }

    @Test
    public void onlyAFreshMarkFromThisAppCountsAndOnlyOnce() {
        assertFalse("no mark: another app's intent or a relaunch from recents", QuickPlay.takeArmed("play", 1_000));
        QuickPlay.arm("play", 1_000);
        assertFalse("another kind does not use the mark", QuickPlay.takeArmed("home", 1_500));
        assertTrue(QuickPlay.takeArmed("play", 1_500));
        assertFalse("used up: a re-delivered or restored intent does not play again", QuickPlay.takeArmed("play", 1_600));
    }

    @Test
    public void aStaleMarkIsDropped() {
        QuickPlay.arm("play", 1_000);
        assertFalse(QuickPlay.takeArmed("play", 1_000 + QuickPlay.ARM_MS + 1));
        assertFalse(QuickPlay.takeArmed("play", 1_000 + QuickPlay.ARM_MS));
        QuickPlay.arm("home", 5_000);
        assertTrue(QuickPlay.takeArmed("home", 5_000 + QuickPlay.ARM_MS));
        QuickPlay.arm("play", 9_000);
        assertFalse("a clock before the mark is not trusted", QuickPlay.takeArmed("play", 8_000));
        assertFalse(QuickPlay.takeArmed(null, 9_000));
    }

    @Test
    public void onlyPlayAndHomeNeedTheMark() {
        assertTrue(QuickPlay.needsArming(LauncherShortcuts.PLAY));
        assertTrue(QuickPlay.needsArming(LauncherShortcuts.HOME));
        assertFalse(QuickPlay.needsArming(LauncherShortcuts.DB_TOOL));
        assertFalse(QuickPlay.needsArming(LauncherShortcuts.LOGS));
        assertFalse(QuickPlay.needsArming(null));
    }

    @Test
    public void tileIsActiveWhileTheGameConnectionIsOn() {
        assertTrue(QuickPlay.tileActive(true, 0));
        assertFalse("nothing known yet", QuickPlay.tileActive(false, 0));
    }

    @Test
    public void tileFollowsTheLaunchersLastWordWhileItIsFresh() {
        assertTrue(QuickPlay.publish(true, false, false, 10_000));
        assertTrue(QuickPlay.tileActive(false, 10_000 + QuickPlay.SERVER_FRESH_MS));
        assertFalse("too old to claim the server runs", QuickPlay.tileActive(false, 10_001 + QuickPlay.SERVER_FRESH_MS));
        assertFalse("unchanged: no refresh asked", QuickPlay.publish(true, false, false, 20_000));
        assertTrue(QuickPlay.publish(false, false, false, 30_000));
        assertFalse(QuickPlay.tileActive(false, 30_000));
        assertTrue("a PLAY or start under way counts as running", QuickPlay.publish(false, true, false, 40_000));
        assertTrue(QuickPlay.tileActive(false, 40_000));
        assertTrue("a VPN change asks the tile to look again", QuickPlay.publish(false, true, true, 41_000));
    }

    @Test
    public void tileTapPlaysWhenIdleAndOpensHomeWhenRunning() {
        assertEquals(LauncherShortcuts.PLAY, QuickPlay.tileTap(false));
        assertEquals(LauncherShortcuts.HOME, QuickPlay.tileTap(true));
    }

    @Test
    public void tileStateAtTheEdges() {
        assertFalse(QuickPlay.tileActive(false, true, Long.MIN_VALUE, 0));
        assertFalse("a clock before the report is not trusted", QuickPlay.tileActive(false, true, 5_000, 4_000));
        assertTrue(QuickPlay.tileActive(false, true, 5_000, 5_000));
        assertFalse(QuickPlay.tileActive(false, false, 5_000, 5_000));
        assertTrue(QuickPlay.tileActive(true, false, Long.MIN_VALUE, 0));
    }
}
