package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.fail;

import org.junit.Test;

public final class GameGuardTest {
    @Test
    public void withoutAConnectedGameEverythingGoesAhead() {
        GameGuard guard = new GameGuard();
        assertEquals(GameGuard.Decision.PROCEED, guard.check(false, false));
        assertEquals(GameGuard.Decision.PROCEED, guard.check(false, true));
    }

    @Test
    public void aConnectedGameIsAskedAboutOnce() {
        GameGuard guard = new GameGuard();
        assertEquals(GameGuard.Decision.ASK, guard.check(true, false));
        // A second tap while the question is open shows no second question.
        assertEquals(GameGuard.Decision.WAIT, guard.check(true, true));
    }

    @Test
    public void theConfirmedRunGoesThroughWithoutAskingAgain() {
        GameGuard guard = new GameGuard();
        GameGuard.Decision[] inside = new GameGuard.Decision[2];
        guard.runConfirmed(() -> {
            inside[0] = guard.check(true, false);
            // A nested step of the same action (the address saved by the server switch) does not ask either.
            inside[1] = guard.check(true, true);
        });
        assertEquals(GameGuard.Decision.PROCEED, inside[0]);
        assertEquals(GameGuard.Decision.PROCEED, inside[1]);
    }

    @Test
    public void laterActionsAskAgainEvenAfterAFailedConfirmedRun() {
        GameGuard guard = new GameGuard();
        guard.runConfirmed(() -> { });
        assertEquals(GameGuard.Decision.ASK, guard.check(true, false));
        try {
            guard.runConfirmed(() -> { throw new IllegalStateException("boom"); });
            fail("the failure must reach the caller");
        } catch (IllegalStateException expected) {
            // The yes for that action must not carry over to the next one.
        }
        assertEquals(GameGuard.Decision.ASK, guard.check(true, false));
    }

    @Test
    public void nestedConfirmedRunsKeepTheOuterYes() {
        GameGuard guard = new GameGuard();
        GameGuard.Decision[] after = new GameGuard.Decision[1];
        guard.runConfirmed(() -> {
            guard.runConfirmed(() -> { });
            after[0] = guard.check(true, false);
        });
        assertEquals(GameGuard.Decision.PROCEED, after[0]);
        assertEquals(GameGuard.Decision.ASK, guard.check(true, false));
    }
}
