package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertNull;

import org.junit.Test;

public class LauncherShortcutsTest {
    @Test
    public void onlyTheKnownShortcutsAreAccepted() {
        assertEquals(LauncherShortcuts.DB_TOOL, LauncherShortcuts.kind("dbtool"));
        assertEquals(LauncherShortcuts.LOGS, LauncherShortcuts.kind("logs"));
        assertNull(LauncherShortcuts.kind(null));
        assertNull(LauncherShortcuts.kind(""));
        assertNull(LauncherShortcuts.kind("DBTOOL"));
        assertNull(LauncherShortcuts.kind("dbtool "));
        assertEquals(LauncherShortcuts.PLAY, LauncherShortcuts.kind("play"));
        assertEquals(LauncherShortcuts.HOME, LauncherShortcuts.kind("home"));
        assertNull(LauncherShortcuts.kind("PLAY"));
        assertNull(LauncherShortcuts.kind("stop"));
    }

    @Test
    public void noIntentMeansNoShortcut() {
        assertNull(LauncherShortcuts.from(null));
        assertNull(LauncherShortcuts.take(null));
    }

    @Test
    public void theServerWaitIsBounded() {
        assertEquals(true, LauncherShortcuts.WAIT_TRIES * LauncherShortcuts.WAIT_STEP_MS <= 10_000);
    }
}
