package jp.cradle.link;

import static org.junit.Assert.assertEquals;

import org.junit.Test;

public final class AccountGuardTest {
    @Test
    public void anIdleInstalledServerAllowsDeleting() {
        assertEquals(AccountGuard.Delete.ALLOWED, AccountGuard.delete(true, false, false, false));
    }

    @Test
    public void aConnectedGameIsNeverStoppedByADeletion() {
        assertEquals(AccountGuard.Delete.IN_GAME, AccountGuard.delete(true, false, true, false));
        assertEquals(AccountGuard.Delete.IN_GAME, AccountGuard.delete(true, false, false, true));
        assertEquals(AccountGuard.Delete.IN_GAME, AccountGuard.delete(true, true, true, true));
    }

    @Test
    public void otherAccountWorkWaits() {
        assertEquals(AccountGuard.Delete.BUSY, AccountGuard.delete(true, true, false, false));
    }

    @Test
    public void withoutTheServerThereIsNothingToDeleteFrom() {
        assertEquals(AccountGuard.Delete.NO_SERVER, AccountGuard.delete(false, false, false, false));
        assertEquals(AccountGuard.Delete.NO_SERVER, AccountGuard.delete(false, true, true, true));
    }
}
