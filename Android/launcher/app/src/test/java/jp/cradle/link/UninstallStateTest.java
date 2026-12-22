package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

import jp.cradle.link.UninstallState.Restore;
import org.junit.Test;

public final class UninstallStateTest {
    @Test
    public void aRestoreThatRanStaysDoneWhenTheScreenIsOpenedAgain() {
        assertEquals(Restore.DONE, UninstallState.restore(true, "off|", "", true, false));
        assertEquals("even after the server data is gone", Restore.DONE, UninstallState.restore(true, "off|", "", false, false));
    }

    @Test
    public void restoreIsOfferedOnlyWhenItCanRun() {
        assertEquals(Restore.AVAILABLE, UninstallState.restore(true, "off|", "gm", true, true));
        assertEquals(Restore.AVAILABLE, UninstallState.restore(true, "local|http://127.0.0.1:8080", "", true, true));
        assertEquals(Restore.NEEDS_SHIZUKU, UninstallState.restore(true, "off|", "gm", true, false));
        assertEquals(Restore.NO_SERVER, UninstallState.restore(true, "off|", "gm", false, true));
        assertEquals(Restore.NO_GAME, UninstallState.restore(false, "off|", "gm", true, true));
        assertEquals(Restore.NOTHING_APPLIED, UninstallState.restore(true, null, null, true, true));
    }

    @Test
    public void anUnfinishedOrUnknownApplyCanStillBeRestored() {
        assertEquals(Restore.AVAILABLE, UninstallState.restore(true, ModSelection.PENDING, "", true, true));
        assertEquals(Restore.AVAILABLE, UninstallState.restore(true, ModSelection.PENDING, null, true, true));
        // An older version saved the state only: MODs may be applied.
        assertEquals(Restore.AVAILABLE, UninstallState.restore(true, "off|", null, true, true));
    }

    @Test
    public void serverDataIsGoneOnlyWhenTermuxSaidSo() {
        assertTrue(UninstallState.serverDataGone(true, false));
        assertFalse(UninstallState.serverDataGone(true, true));
        assertFalse("not installed is not proof the data is gone", UninstallState.serverDataGone(false, false));
    }
}
