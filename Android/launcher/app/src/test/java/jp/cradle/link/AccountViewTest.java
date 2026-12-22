package jp.cradle.link;

import static org.junit.Assert.assertEquals;

import org.junit.Test;

public final class AccountViewTest {
    private static AccountScreen idle(boolean databaseUp, boolean otherAccounts) {
        return AccountScreen.of(false, false, false, false, false, databaseUp, false, false, otherAccounts);
    }

    @Test
    public void runningWorkLeadsAndKeepsStartServerWhenTheServerIsOff() {
        AccountScreen opening = AccountScreen.of(false, true, false, false, true, false, false, false, true);
        AccountView view = AccountView.of(opening, false, false, false, true);
        assertEquals(AccountView.Status.WORKING, view.status);
        assertEquals(StatusTone.WORKING, view.tone);
        assertEquals(AccountView.Primary.START_SERVER, view.primary);
    }

    @Test
    public void aCustomServerHasNothingToDoHere() {
        AccountView view = AccountView.of(idle(false, true), false, true, false, false);
        assertEquals(AccountView.Status.REMOTE, view.status);
        assertEquals(StatusTone.NEUTRAL, view.tone);
        assertEquals(AccountView.Primary.NONE, view.primary);
    }

    @Test
    public void aRunningDatabaseIsReady() {
        AccountView view = AccountView.of(idle(true, true), true, false, false, false);
        assertEquals(AccountView.Status.READY, view.status);
        assertEquals(StatusTone.GOOD, view.tone);
        assertEquals(AccountView.Primary.NONE, view.primary);
    }

    @Test
    public void aStoppedServerSaysWhatStartingItAllows() {
        AccountView view = AccountView.of(idle(false, true), false, false, false, true);
        assertEquals(AccountView.Status.START_TO_SWITCH, view.status);
        assertEquals(StatusTone.ATTENTION, view.tone);
        assertEquals(AccountView.Primary.START_SERVER, view.primary);
        view = AccountView.of(idle(false, false), false, false, false, true);
        assertEquals(AccountView.Status.SERVER_OFF, view.status);
        assertEquals(StatusTone.NEUTRAL, view.tone);
        assertEquals(AccountView.Primary.START_SERVER, view.primary);
    }

    @Test
    public void aStartInProgressIsWork() {
        AccountScreen starting = AccountScreen.of(false, false, false, false, false, false, false, true, true);
        AccountView view = AccountView.of(starting, false, false, true, true);
        assertEquals(AccountView.Status.STARTING, view.status);
        assertEquals(StatusTone.WORKING, view.tone);
    }
}
