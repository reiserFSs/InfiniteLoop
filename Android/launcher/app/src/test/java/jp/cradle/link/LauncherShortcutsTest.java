package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

import android.content.Intent;
import java.io.File;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.util.regex.Matcher;
import java.util.regex.Pattern;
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

    /** res/xml/shortcuts.xml, found from the test's working folder (Gradle runs tests in Android/launcher/app). */
    private static File shortcutsXml() {
        String relative = "src/main/res/xml/shortcuts.xml";
        for (File dir = new File(System.getProperty("user.dir")).getAbsoluteFile(); dir != null; dir = dir.getParentFile()) {
            for (String prefix : new String[] {"", "app/", "launcher/app/", "Android/launcher/app/"}) {
                File candidate = new File(dir, prefix + relative);
                if (candidate.isFile()) return candidate;
            }
        }
        throw new AssertionError("shortcuts.xml not found above " + System.getProperty("user.dir"));
    }

    /**
     * Android starts a static shortcut's intent with FLAG_ACTIVITY_CLEAR_TASK: one aimed at MainActivity closed the open
     * launcher and started a new one, losing a server start, a PLAY or an export under way. Every shortcut goes through
     * QuickPlayActivity, which brings the running launcher forward instead.
     */
    @Test
    public void everyShortcutGoesThroughTheTrampoline() throws Exception {
        String xml = new String(Files.readAllBytes(shortcutsXml().toPath()), StandardCharsets.UTF_8);
        Matcher target = Pattern.compile("android:targetClass=\"([^\"]+)\"").matcher(xml);
        int shortcuts = 0;
        while (target.find()) {
            shortcuts++;
            assertEquals("jp.cradle.link.QuickPlayActivity", target.group(1));
        }
        assertEquals(3, shortcuts);
    }

    @Test
    public void playKeepsWhatIsOpenAndTheOtherShortcutsOpenTheirScreenOnTheLauncher() {
        for (String kind : new String[] {LauncherShortcuts.PLAY, LauncherShortcuts.HOME, null}) {
            int flags = LauncherShortcuts.openFlags(kind);
            assertTrue((flags & Intent.FLAG_ACTIVITY_REORDER_TO_FRONT) != 0);
            assertFalse((flags & Intent.FLAG_ACTIVITY_CLEAR_TOP) != 0);
        }
        for (String kind : new String[] {LauncherShortcuts.DB_TOOL, LauncherShortcuts.LOGS}) {
            int flags = LauncherShortcuts.openFlags(kind);
            assertTrue((flags & Intent.FLAG_ACTIVITY_CLEAR_TOP) != 0);
            assertFalse((flags & Intent.FLAG_ACTIVITY_REORDER_TO_FRONT) != 0);
        }
        for (String kind : new String[] {LauncherShortcuts.PLAY, LauncherShortcuts.HOME, LauncherShortcuts.DB_TOOL,
                LauncherShortcuts.LOGS, null}) {
            int flags = LauncherShortcuts.openFlags(kind);
            assertTrue((flags & Intent.FLAG_ACTIVITY_NEW_TASK) != 0);
            assertTrue((flags & Intent.FLAG_ACTIVITY_SINGLE_TOP) != 0);
            assertFalse((flags & Intent.FLAG_ACTIVITY_CLEAR_TASK) != 0);
        }
    }
}
