package jp.cradle.link;

import static org.junit.Assert.assertArrayEquals;
import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

import java.util.Arrays;
import java.util.Collections;
import java.util.List;
import org.junit.Test;

public final class ModSelectionTest {
    private static final List<String> NONE = Collections.emptyList();
    private static final List<String> GM = Collections.singletonList("gm-menu");
    private static final String SETUP = "/home/infinite-loop/setup.sh";
    private static final String PACKAGE = "com.herogame.gplay.punishing.grayraven.jp";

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
    public void noModChosenRestoresTheOriginalBundle() {
        ModSelection none = new ModSelection(Collections.emptyList());
        assertTrue(none.restoring());
        assertArrayEquals(new String[] {SETUP, "mod-apply", PACKAGE, "mods", "-"}, none.setupArguments(SETUP, PACKAGE));
    }

    @Test
    public void chosenModsAreSentSortedAndOnce() {
        ModSelection chosen = new ModSelection(Arrays.asList("my-mod", "gm-menu", "arena-forge", "gm-menu"));
        assertFalse(chosen.restoring());
        assertEquals(Arrays.asList("arena-forge", "gm-menu", "my-mod"), chosen.mods);
        assertArrayEquals(new String[] {SETUP, "mod-apply", PACKAGE, "mods", "arena-forge,gm-menu,my-mod"},
            chosen.setupArguments(SETUP, PACKAGE));
        // The record, and the same as an earlier version saves it for a launcher that is put back.
        assertEquals("arena-forge,gm-menu,my-mod", chosen.modsState());
        assertEquals("gm,lua", chosen.legacyModsState());
        assertEquals("gm", new ModSelection(Collections.singletonList("gm-menu")).legacyModsState());
        assertEquals("lua", new ModSelection(Collections.singletonList("arena-forge")).legacyModsState());
        assertEquals("", new ModSelection(Collections.emptyList()).modsState());
    }

    @Test
    public void everyApplyAndRestoreLeavesTheGamesLoginAsShipped() {
        // Saved as the value older versions used for "no server connection MOD", so a downgrade reads it the same way.
        assertEquals("off|", new ModSelection(GM).appliedState());
        assertEquals("off|", new ModSelection(NONE).appliedState());
        assertTrue(ModSelection.leftoverConnection("local|http://127.0.0.1:8080"));
        assertTrue(ModSelection.leftoverConnection("remote|https://example.com"));
        assertFalse(ModSelection.leftoverConnection("off|"));
        assertFalse(ModSelection.leftoverConnection(ModSelection.PENDING));
        assertFalse(ModSelection.leftoverConnection(null));
    }

    @Test
    public void playIsReadyWithoutAnyServerConnectionMod() {
        // Nothing applied, or MODs applied by this version: the relay serves the local or the custom server.
        for (String state : new String[] {null, "off|"}) {
            assertEquals(ModSelection.Play.READY, ModSelection.play(state, false, null, 491, 491, 1000, 1000));
            assertEquals(ModSelection.Play.READY, ModSelection.play(state, true, "https://example.com", 491, 491, 1000, 1000));
        }
        // A game updated since its MODs were applied plays too: the update only took the MODs away.
        assertEquals(ModSelection.Play.READY, ModSelection.play("off|", false, null, 491, 492, 1000, 1000));
    }

    @Test
    public void anUnfinishedModCommandStillStopsPlay() {
        assertEquals(ModSelection.Play.UNFINISHED, ModSelection.play(ModSelection.PENDING, false, null, -1, 491, -1, 1000));
        assertEquals(ModSelection.Play.UNFINISHED, ModSelection.play(ModSelection.PENDING, true, "https://example.com", 491, 491, 1000, 1000));
    }

    @Test
    public void anOlderServerConnectionModPlaysOnlyWhileItPointsAtTheServerPlayUses() {
        String local = "local|http://127.0.0.1:8080";
        String remote = "remote|https://example.com";
        // Same server as the relay serves: nothing differs, the game opens (Apply on the MOD screen cleans it up).
        assertEquals(ModSelection.Play.READY, ModSelection.play(local, false, null, 491, 491, 1000, 1000));
        assertEquals(ModSelection.Play.READY, ModSelection.play(remote, true, "https://example.com", 491, 491, 1000, 1000));
        // Another server: the game would sign in elsewhere, so it asks for the MODs to be applied again.
        assertEquals(ModSelection.Play.OTHER_SERVER, ModSelection.play(local, true, "https://example.com", 491, 491, 1000, 1000));
        assertEquals(ModSelection.Play.OTHER_SERVER, ModSelection.play(remote, false, null, 491, 491, 1000, 1000));
        assertEquals(ModSelection.Play.OTHER_SERVER, ModSelection.play(remote, true, "https://other.example", 491, 491, 1000, 1000));
        assertEquals(ModSelection.Play.OTHER_SERVER, ModSelection.play(remote, true, "https://user@example.com", 491, 491, 1000, 1000));
        // No build in the record: it cannot prove the game replaced its files.
        assertEquals(ModSelection.Play.OTHER_SERVER, ModSelection.play(remote, false, null, -1, 491, -1, 1000));
        // The game was updated or installed again since: its files, and the old connection with them, were replaced.
        assertEquals(ModSelection.Play.READY, ModSelection.play(remote, false, null, 491, 492, 1000, 1000));
        assertEquals(ModSelection.Play.READY, ModSelection.play(remote, false, null, 491, 491, 1000, 2000));
    }

    @Test
    public void theSummaryNamesOnlyWhatWasApplied() {
        ModSelection.Applied applied = ModSelection.applied("off|", GM, false, GM);
        assertEquals(GM, applied.mods);
        assertFalse(applied.notApplied);
        ModSelection.Applied nothing = ModSelection.applied(null, null, false, NONE);
        assertTrue(nothing.mods.isEmpty());
        assertFalse(nothing.notApplied);
    }

    @Test
    public void aSwitchThatWasNotAppliedIsNotShownAsActive() {
        // Arena Forge switched on after the GM menu was applied: the GM menu is still the only thing applied.
        ModSelection.Applied applied = ModSelection.applied("off|", GM, false, Arrays.asList("arena-forge", "gm-menu"));
        assertEquals(GM, applied.mods);
        assertTrue(applied.notApplied);
        // The same MODs in another order are the same choice.
        assertFalse(ModSelection.applied("off|", Arrays.asList("gm-menu", "arena-forge"), false,
            Arrays.asList("arena-forge", "gm-menu")).notApplied);
        // Switched on, never applied.
        assertTrue(ModSelection.applied(null, null, false, GM).notApplied);
        // A MOD applied before and deleted from the phone since: applying again builds the game without it.
        assertTrue(ModSelection.applied("off|", Arrays.asList("gm-menu", "gone"), false, GM).notApplied);
    }

    @Test
    public void anOlderServerConnectionModInTheFilesIsNotAppliedUntilApplyCleansItUp() {
        ModSelection.Applied leftover = ModSelection.applied("local|http://127.0.0.1:8080", GM, false, GM);
        assertEquals(GM, leftover.mods);
        assertTrue(leftover.notApplied);
        assertTrue(ModSelection.applied("remote|https://example.com", NONE, false, NONE).notApplied);
        // Replaced by a game update or reinstall: nothing of it is left.
        assertFalse(ModSelection.applied("remote|https://example.com", NONE, true, NONE).notApplied);
    }

    @Test
    public void anUnfinishedOrOutdatedApplyIsNotApplied() {
        ModSelection.Applied pending = ModSelection.applied(ModSelection.PENDING, GM, false, GM);
        assertTrue(pending.mods.isEmpty());
        assertTrue(pending.notApplied);
        // The game was installed again: its files were replaced, so nothing the launcher applied is left.
        ModSelection.Applied replaced = ModSelection.applied("off|", GM, true, GM);
        assertTrue(replaced.mods.isEmpty());
        assertTrue(replaced.notApplied);
        assertFalse(ModSelection.applied("off|", GM, true, NONE).notApplied);
    }

    @Test
    public void aRecordWithoutModsIsUnknownNotNone() {
        // Saved by an older version: the state alone does not say which MODs went with it.
        assertTrue(ModSelection.applied("off|", null, false, GM).notApplied);
        assertTrue(ModSelection.applied("off|", null, false, GM).mods.isEmpty());
        assertFalse(ModSelection.applied("off|", null, false, NONE).notApplied);
        assertFalse(ModSelection.applied("off|", null, false, NONE).known);
    }

    @Test
    public void theLaunchersOwnUpdateAsksSetupNeverToCloseTheGame() {
        ModSelection chosen = new ModSelection(Arrays.asList("my-mod", "gm-menu"));
        assertArrayEquals(new String[] {SETUP, "mod-apply", PACKAGE, "mods", "gm-menu,my-mod", "keep-game"},
            chosen.setupArguments(SETUP, PACKAGE, true));
        assertArrayEquals(chosen.setupArguments(SETUP, PACKAGE), chosen.setupArguments(SETUP, PACKAGE, false));
    }
}
