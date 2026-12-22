package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

import org.junit.Test;

public final class AccountScreenTest {
    private static AccountScreen idle(boolean databaseUp, boolean custom, boolean starting, boolean others) {
        return AccountScreen.of(false, false, false, false, false, databaseUp, custom, starting, others);
    }

    @Test
    public void withTheServerRunningTheRowsSwitchAccounts() {
        AccountScreen screen = idle(true, false, false, true);
        assertEquals(AccountScreen.Status.NONE, screen.status);
        assertFalse(screen.busy);
        assertTrue(screen.rowsEnabled);
    }

    @Test
    public void openingTheListWithTheServerOffSaysSoWhileItWaits() {
        AccountScreen screen = AccountScreen.of(false, true, false, false, false, false, false, false, false);
        assertEquals(AccountScreen.Status.OPENING, screen.status);
        assertTrue(screen.busy);
        assertFalse(screen.rowsEnabled);
    }

    @Test
    public void everyAccountTaskShowsProgressAndHoldsTheRows() {
        AccountScreen deleting = AccountScreen.of(false, true, true, false, true, false, false, false, true);
        assertEquals(AccountScreen.Status.DELETING, deleting.status);
        AccountScreen creating = AccountScreen.of(false, false, false, true, true, true, false, false, true);
        assertEquals(AccountScreen.Status.CREATING, creating.status);
        AccountScreen changing = AccountScreen.of(false, false, false, false, true, true, false, false, true);
        assertEquals(AccountScreen.Status.CHANGING, changing.status);
        AccountScreen loading = AccountScreen.of(true, false, false, false, false, true, false, false, true);
        assertEquals(AccountScreen.Status.LOADING, loading.status);
        for (AccountScreen screen : new AccountScreen[] {deleting, creating, changing, loading}) {
            assertTrue(screen.busy);
            assertFalse(screen.rowsEnabled);
        }
    }

    @Test
    public void switchingWithTheServerOffSaysToStartItInsteadOfIgnoringTheTap() {
        AccountScreen screen = idle(false, false, false, true);
        assertEquals(AccountScreen.Status.START_TO_SWITCH, screen.status);
        assertFalse(screen.busy);
        assertFalse(screen.rowsEnabled);
        // Nothing to switch to, the server already starting, or another server's accounts: no such line.
        assertEquals(AccountScreen.Status.NONE, idle(false, false, false, false).status);
        assertEquals(AccountScreen.Status.NONE, idle(false, false, true, true).status);
        assertEquals(AccountScreen.Status.NONE, idle(false, true, false, true).status);
        assertFalse(idle(true, true, false, true).rowsEnabled);
    }
}
