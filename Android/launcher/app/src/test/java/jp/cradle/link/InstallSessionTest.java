package jp.cradle.link;

import java.io.IOException;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.List;
import org.junit.Test;
import static org.junit.Assert.*;

public final class InstallSessionTest {
    @Test public void retryReclaimsInterruptedCopiesAndKeepsPendingConfirmation() throws IOException {
        List<Integer> abandoned = new ArrayList<>();
        AppUpdater.recoverInstallSession(17, false, -1, -1, abandoned::add);
        assertThrows(IOException.class, () -> AppUpdater.recoverInstallSession(23, true, -1, -1, abandoned::add));
        assertThrows(IOException.class, () -> AppUpdater.recoverInstallSession(24, false, 24, -1, abandoned::add));
        assertThrows(IOException.class, () -> AppUpdater.recoverInstallSession(25, false, -1, 25, abandoned::add));
        assertEquals(Arrays.asList(17), abandoned);
    }

    @Test public void startupSweepDropsOnlySessionsNobodyWillFinish() {
        assertTrue(AppUpdater.orphanSession(17, false, -1, -1));
        assertFalse("sent to the installer", AppUpdater.orphanSession(18, true, -1, -1));
        assertFalse("still being written", AppUpdater.orphanSession(19, false, 19, -1));
        assertFalse("waiting for its result", AppUpdater.orphanSession(20, false, -1, 20));
    }

}
