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
        assertArrayEquals(new String[] {SETUP, "client-log", PACKAGE, "0123456789abcdef0123456789abcdef"},
            ModSelection.clientLogArguments(SETUP, PACKAGE, "0123456789abcdef0123456789abcdef"));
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

    @Test
    public void gateCanBeAppliedWithoutOtherMods() {
        ModSelection local = new ModSelection(false, false, "local", "http://127.0.0.1:8080");
        assertFalse(local.restoring());
        assertArrayEquals(new String[] {SETUP, "mod-apply", PACKAGE, "0", "0", "local", "http://127.0.0.1:8080"}, local.setupArguments(SETUP, PACKAGE));
        assertTrue(new ModSelection(false, false).restoring());
        ModSelection remote = new ModSelection(false, true, "remote", "https://example.com:443");
        assertArrayEquals(new String[] {SETUP, "mod-apply", PACKAGE, "0", "1", "remote", "https://example.com:443"}, remote.setupArguments(SETUP, PACKAGE));
    }

    @Test
    public void launchRequiresTheAppliedModeAndOrigin() {
        assertTrue(ModSelection.gateMatches("off|", false, false, null));
        assertTrue(ModSelection.gateMatches("local|http://127.0.0.1:8080", true, false, null));
        assertTrue(ModSelection.gateMatches("remote|https://example.com", true, true, "https://example.com"));
        assertFalse(ModSelection.gateMatches("pending", false, false, null));
        assertFalse(ModSelection.gateMatches("local|http://127.0.0.1:8080", false, false, null));
        assertFalse(ModSelection.gateMatches("remote|https://example.com", true, true, "https://other.example"));
        assertFalse(ModSelection.gateMatches("remote|https://example.com", true, true, "https://user@example.com"));
    }

    @Test
    public void launchRequiresTheInstalledVersionAndInstallInstance() {
        String applied = "local|http://127.0.0.1:8080";
        assertTrue(ModSelection.gateMatches(applied, true, false, null, 491, 491, 1000, 1000));
        assertFalse(ModSelection.gateMatches(applied, true, false, null, 491, 492, 1000, 1000));
        assertFalse(ModSelection.gateMatches(applied, true, false, null, 491, 491, 1000, 2000));
        assertFalse(ModSelection.gateMatches(applied, true, false, null, -1, 491, -1, 1000));
        assertFalse(ModSelection.gateMatches("pending", true, false, null, 491, 491, 1000, 1000));
        assertTrue(ModSelection.gateMatches("off|", false, false, null, -1, 492, -1, 2000));
    }
}
