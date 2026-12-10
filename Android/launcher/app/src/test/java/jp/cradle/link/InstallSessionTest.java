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
        AppUpdater.recoverInstallSession(17, false, abandoned::add);
        assertThrows(IOException.class, () -> AppUpdater.recoverInstallSession(23, true, abandoned::add));
        assertEquals(Arrays.asList(17), abandoned);
    }
}
