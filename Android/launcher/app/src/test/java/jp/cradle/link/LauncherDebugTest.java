package jp.cradle.link;

import org.junit.Test;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertNull;

public final class LauncherDebugTest {
    @Test
    public void sevenTapsWithinWindowEnablesAndDisables() {
        LauncherDebug.TapTracker tracker = new LauncherDebug.TapTracker();
        assertEquals(LauncherDebug.TapOutcome.NONE, tracker.tap(100, false).outcome);
        assertEquals(LauncherDebug.TapOutcome.NONE, tracker.tap(200, false).outcome);
        assertEquals(LauncherDebug.TapOutcome.NONE, tracker.tap(300, false).outcome);
        LauncherDebug.TapResult fourth = tracker.tap(400, false);
        assertEquals(LauncherDebug.TapOutcome.REMAINING, fourth.outcome);
        assertEquals(3, fourth.remaining);
        assertEquals(2, tracker.tap(500, false).remaining);
        assertEquals(1, tracker.tap(600, false).remaining);
        assertEquals(LauncherDebug.TapOutcome.ENABLED, tracker.tap(700, false).outcome);

        for (int i = 0; i < 6; i++) {
            assertEquals(LauncherDebug.TapOutcome.NONE, tracker.tap(1000 + i * 100L, true).outcome);
        }
        assertEquals(LauncherDebug.TapOutcome.DISABLED, tracker.tap(1700, true).outcome);
    }

    @Test
    public void expiredWindowResetsTapCount() {
        LauncherDebug.TapTracker tracker = new LauncherDebug.TapTracker();
        for (int i = 0; i < 6; i++) {
            tracker.tap(100 + i * 100L, false);
        }
        LauncherDebug.TapResult afterTimeout = tracker.tap(5000, false);
        assertEquals(LauncherDebug.TapOutcome.NONE, afterTimeout.outcome);
        assertEquals(6, afterTimeout.remaining);
    }

    @Test
    public void normalizeOriginAcceptsHttpAndRejectsInvalid() {
        assertEquals("http://127.0.0.1:8080", LauncherDebug.normalizeOrigin(" http://127.0.0.1:8080/// "));
        assertEquals("https://local.example:8443", LauncherDebug.normalizeOrigin("https://local.example:8443/"));
        assertNull(LauncherDebug.normalizeOrigin(""));
        assertNull(LauncherDebug.normalizeOrigin("ftp://127.0.0.1:8080"));
        assertNull(LauncherDebug.normalizeOrigin("http://user:pass@127.0.0.1:8080"));
        assertNull(LauncherDebug.normalizeOrigin("http://127.0.0.1:8080\n"));
    }

    @Test
    public void debugCommandNormalization() {
        assertEquals("status", LauncherDebugCommand.normalizeCommand(" STATUS "));
        assertEquals("patch_apk", LauncherDebugCommand.normalizeCommand("patch_apk"));
        assertNull(LauncherDebugCommand.normalizeCommand("drop_tables"));
        assertEquals("DEVELOPER", LauncherDebugCommand.normalizeScreen("developer"));
        assertNull(LauncherDebugCommand.normalizeScreen("UNKNOWN"));
        assertEquals("JP", LauncherDebugCommand.normalizeRegion("jp"));
        assertNull(LauncherDebugCommand.normalizeRegion("US"));
        assertEquals("health", LauncherDebugCommand.normalizeCommand("HEALTH"));
        assertEquals("inspect_apk", LauncherDebugCommand.normalizeCommand("inspect_apk"));
        assertEquals("offline", LauncherDebug.normalizePatchMode(" OFFLINE "));
        assertEquals("native", LauncherDebug.normalizePatchMode("native"));
        assertNull(LauncherDebug.normalizePatchMode("hybrid"));
        assertEquals("Fokiiiiiii/Cradle", LauncherDebug.normalizeRepo(" Fokiiiiiii/Cradle "));
        assertNull(LauncherDebug.normalizeRepo("../evil"));
        assertNull(LauncherDebug.normalizeRepo("onlyonepart"));
    }
}
