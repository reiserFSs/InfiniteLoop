package jp.cradle.link;

import static org.junit.Assert.assertArrayEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

import org.junit.Test;

public final class ModSelectionTest {
    private static final String SETUP = "/home/infinite-loop/setup.sh";
    private static final String PACKAGE = "com.herogame.gplay.punishing.grayraven.jp";

    @Test
    public void runtimeUpdateRunsTheBundledScriptForOneRelease() {
        assertArrayEquals(new String[] {"-c", "echo hi", "update-runtime", "owner/repo", "android-v0.3.0"},
            ModSelection.runtimeUpdateArguments("echo hi", "owner/repo", "android-v0.3.0"));
    }

    @Test
    public void clientLogRunsSetupWithTheGamePackage() {
        assertArrayEquals(new String[] {SETUP, "client-log", PACKAGE}, ModSelection.clientLogArguments(SETUP, PACKAGE));
    }

    @Test
    public void successfulRuntimeUpdateRestartsTheSingleServerStack() {
        assertTrue(ModSelection.restartAfterRuntimeUpdate(true));
        assertFalse(ModSelection.restartAfterRuntimeUpdate(false));
    }

    @Test
    public void bothOffRestoresOriginalBundle() {
        assertArrayEquals(
            new String[] {SETUP, "mod-apply", PACKAGE, "0", "0"},
            new ModSelection(false, false).setupArguments(SETUP, PACKAGE));
    }

    @Test
    public void enabledModesKeepIndependentFlags() {
        assertArrayEquals(
            new String[] {SETUP, "mod-apply", PACKAGE, "1", "0"},
            new ModSelection(true, false).setupArguments(SETUP, PACKAGE));
        assertArrayEquals(
            new String[] {SETUP, "mod-apply", PACKAGE, "0", "1"},
            new ModSelection(false, true).setupArguments(SETUP, PACKAGE));
        assertArrayEquals(
            new String[] {SETUP, "mod-apply", PACKAGE, "1", "1"},
            new ModSelection(true, true).setupArguments(SETUP, PACKAGE));
    }
}
