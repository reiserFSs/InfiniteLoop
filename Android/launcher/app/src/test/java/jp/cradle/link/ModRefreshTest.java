package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotEquals;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

import java.util.Arrays;
import java.util.Collections;
import java.util.List;
import org.junit.Test;

public final class ModRefreshTest {
    private static final String CORE = "c0c0c0c0c0c0c0c0c0c0c0c0";
    private static final String BUILDER = "b1b1b1b1b1b1b1b1b1b1b1b1";
    private static final List<String> GM = Collections.singletonList("gm-menu");
    private static final List<String> NONE = Collections.emptyList();

    private static ModCatalog list(String core, String builder, String gm, String mine) {
        StringBuilder text = new StringBuilder("cradle-mod-list 1\n")
            .append("mod\tgm-menu\tbundled\tGM Menu\t\n").append("mod\tmine\town\tMine\t\n");
        if (gm != null) text.append("fp\tgm-menu\t").append(gm).append('\n');
        if (mine != null) text.append("fp\tmine\t").append(mine).append('\n');
        if (core != null) text.append("fp-core\t").append(core).append('\n');
        if (builder != null) text.append("fp-builder\t").append(builder).append('\n');
        return ModCatalog.parse(text.toString());
    }

    private static ModCatalog list() {
        return list(CORE, BUILDER, "1111111111111111aaaaaaaa", "2222222222222222bbbbbbbb");
    }

    @Test
    public void theFingerprintFollowsTheCoreTheBuilderAndEveryChosenMod() {
        String applied = ModRefresh.fingerprint(list(), Arrays.asList("mine", "gm-menu"));
        assertTrue(applied.matches("[0-9a-f]{32}"));
        // The order of the switches does not matter, the content does.
        assertEquals(applied, ModRefresh.fingerprint(list(), Arrays.asList("gm-menu", "mine")));
        assertNotEquals(applied, ModRefresh.fingerprint(list("c0c0c0c0c0c0c0c0c0c0c0c1", BUILDER, "1111111111111111aaaaaaaa",
            "2222222222222222bbbbbbbb"), Arrays.asList("gm-menu", "mine")));
        assertNotEquals(applied, ModRefresh.fingerprint(list(CORE, "b1b1b1b1b1b1b1b1b1b1b1b2", "1111111111111111aaaaaaaa",
            "2222222222222222bbbbbbbb"), Arrays.asList("gm-menu", "mine")));
        assertNotEquals(applied, ModRefresh.fingerprint(list(CORE, BUILDER, "1111111111111111aaaaaaaa",
            "2222222222222222bbbbbbbc"), Arrays.asList("gm-menu", "mine")));
        // A MOD that is not chosen changes nothing.
        assertEquals(ModRefresh.fingerprint(list(), GM), ModRefresh.fingerprint(list(CORE, BUILDER, "1111111111111111aaaaaaaa",
            "9999999999999999bbbbbbbb"), GM));
        assertNotEquals(applied, ModRefresh.fingerprint(list(), GM));
    }

    @Test
    public void withoutEveryPieceTheFingerprintIsUnknown() {
        assertNull(ModRefresh.fingerprint(null, GM));
        assertNull(ModRefresh.fingerprint(list(), NONE));
        assertNull(ModRefresh.fingerprint(list(null, BUILDER, "1111111111111111aaaaaaaa", null), GM));
        assertNull(ModRefresh.fingerprint(list(CORE, null, "1111111111111111aaaaaaaa", null), GM));
        assertNull(ModRefresh.fingerprint(list(CORE, BUILDER, "1111111111111111aaaaaaaa", null), Arrays.asList("gm-menu", "mine")));
        // A MOD the list no longer has.
        assertNull(ModRefresh.fingerprint(list(), Arrays.asList("gm-menu", "gone")));
        // An older runtime prints no fingerprints at all.
        assertNull(ModRefresh.fingerprint(ModCatalog.parse("cradle-mod-list 1\nmod\tgm-menu\tbundled\tGM\t\n"), GM));
    }

    @Test
    public void modsAreOlderWhenTheirContentChanged() {
        assertFalse(ModRefresh.outdated("aa", "aa", 3, 3));
        assertTrue(ModRefresh.outdated("aa", "bb", 3, 3));
        // A server update with the same MOD files changes nothing.
        assertFalse(ModRefresh.outdated("aa", "aa", 3, 4));
        // Nothing can be told now: never "older".
        assertFalse(ModRefresh.outdated("aa", null, 3, 9));
        assertFalse(ModRefresh.outdated(null, null, -1, 9));
    }

    @Test
    public void anApplyWithoutAContentRecordIsUpdatedOnceAfterTheNextServerUpdate() {
        // Applied by an earlier version (nothing counted): taken as it is until this launcher finishes a server update.
        assertFalse(ModRefresh.outdated(null, "aa", -1, 0));
        assertTrue(ModRefresh.outdated(null, "aa", -1, 1));
        // Applied by this version while the list was not read: older only after a later update.
        assertFalse(ModRefresh.outdated(null, "aa", 2, 2));
        assertTrue(ModRefresh.outdated(null, "aa", 2, 3));
    }

    @Test
    public void onlyModsAppliedAsSwitchedOnAreOfferedAnUpdate() {
        ModSelection.Applied applied = new ModSelection.Applied(GM, false);
        assertTrue(ModRefresh.showUpdate(applied, true));
        assertFalse(ModRefresh.showUpdate(applied, false));
        // A switch changed since (or an unfinished change) already reads "Not applied yet".
        assertFalse(ModRefresh.showUpdate(new ModSelection.Applied(GM, true), true));
        // Nothing on: nothing to update.
        assertFalse(ModRefresh.showUpdate(new ModSelection.Applied(NONE, false), true));
        // What is applied is not known.
        assertFalse(ModRefresh.showUpdate(new ModSelection.Applied(GM, false, false), true));
        assertFalse(ModRefresh.showUpdate(null, true));
    }

    private static ModRefresh.State ready() {
        ModRefresh.State state = new ModRefresh.State();
        state.due = true;
        state.visible = true;
        state.gameInstalled = true;
        state.listRead = true;
        state.needsUpdate = true;
        state.shizuku = ShizukuState.RUNNING;
        state.shizukuAsked = true;
        return state;
    }

    @Test
    public void afterAServerUpdateChangedModsAreAppliedAgainWhenItIsSafe() {
        assertEquals(ModRefresh.Decision.APPLY, ModRefresh.decide(ready()));
    }

    @Test
    public void nothingHappensWhenNothingIsDueOrNothingChanged() {
        ModRefresh.State state = ready();
        state.due = false;
        assertEquals(ModRefresh.Decision.NONE, ModRefresh.decide(state));
        state = ready();
        state.needsUpdate = false;
        assertEquals(ModRefresh.Decision.NONE, ModRefresh.decide(state));
        state = ready();
        state.gameInstalled = false;
        assertEquals(ModRefresh.Decision.NONE, ModRefresh.decide(state));
        // The new list could not be read: nothing can be told, nothing is started.
        state = ready();
        state.listRead = false;
        state.listFailed = true;
        assertEquals(ModRefresh.Decision.NONE, ModRefresh.decide(state));
    }

    @Test
    public void itWaitsForTheNewListOtherWorkAndTheLauncherInFront() {
        ModRefresh.State state = ready();
        state.listRead = false;
        assertEquals(ModRefresh.Decision.WAIT, ModRefresh.decide(state));
        state = ready();
        state.otherWork = true;
        assertEquals(ModRefresh.Decision.WAIT, ModRefresh.decide(state));
        state = ready();
        state.visible = false;
        assertEquals(ModRefresh.Decision.WAIT, ModRefresh.decide(state));
        state = ready();
        state.shizuku = ShizukuState.CHECKING;
        assertEquals(ModRefresh.Decision.WAIT, ModRefresh.decide(state));
    }

    @Test
    public void aRunningGameIsNeverClosedForIt() {
        ModRefresh.State state = ready();
        state.gameRunning = true;
        assertEquals(ModRefresh.Decision.SKIP, ModRefresh.decide(state));
    }

    @Test
    public void shizukuIsAskedOnceThenItsAnswerDecides() {
        ModRefresh.State state = ready();
        state.shizukuAsked = false;
        assertEquals(ModRefresh.Decision.CHECK_SHIZUKU, ModRefresh.decide(state));
        for (ShizukuState shizuku : new ShizukuState[] {ShizukuState.STOPPED, ShizukuState.UNAUTHORIZED, ShizukuState.UNKNOWN}) {
            state = ready();
            state.shizuku = shizuku;
            assertEquals(shizuku.toString(), ModRefresh.Decision.WARN, ModRefresh.decide(state));
        }
        // Not installed: nothing to ask; warned at once, even while the game runs.
        state = ready();
        state.shizukuAsked = false;
        state.shizuku = ShizukuState.MISSING;
        assertEquals(ModRefresh.Decision.WARN, ModRefresh.decide(state));
        state.gameRunning = true;
        assertEquals(ModRefresh.Decision.WARN, ModRefresh.decide(state));
    }

    @Test
    public void shizukuNotRunningIsOnlyAWarningThatHoldsNoPlay() {
        ModRefresh.State state = ready();
        state.shizuku = ShizukuState.STOPPED;
        ModRefresh.Decision decision = ModRefresh.decide(state);
        assertEquals(ModRefresh.Decision.WARN, decision);
        // No waiting: a PLAY that ended in the server update opens the game right away.
        assertFalse(ModRefresh.holdsPlay(decision));
        // Once warned, the due mark is gone: nothing is decided again (no retry, no later apply).
        state.due = false;
        state.shizuku = ShizukuState.RUNNING;
        assertEquals(ModRefresh.Decision.NONE, ModRefresh.decide(state));
    }

    @Test
    public void aPlayThatEndedInAServerUpdateWaitsOnlyForAModUpdateThatMayStillRun() {
        assertTrue(ModRefresh.holdsPlay(ModRefresh.Decision.APPLY));
        assertTrue(ModRefresh.holdsPlay(ModRefresh.Decision.WAIT));
        assertTrue(ModRefresh.holdsPlay(ModRefresh.Decision.CHECK_SHIZUKU));
        assertFalse(ModRefresh.holdsPlay(ModRefresh.Decision.NONE));
        assertFalse(ModRefresh.holdsPlay(ModRefresh.Decision.WARN));
        assertFalse(ModRefresh.holdsPlay(ModRefresh.Decision.SKIP));
    }

    @Test
    public void theGameOpensAfterTheModUpdateOnlyWhileThePlayerIsStillHere() {
        long asked = 1_000;
        assertTrue(ModRefresh.playAfter(true, true, false, asked, asked + 5 * 60_000));
        assertFalse(ModRefresh.playAfter(false, true, false, asked, asked + 1));
        assertFalse(ModRefresh.playAfter(true, false, false, asked, asked + 1));
        // Another PLAY already runs.
        assertFalse(ModRefresh.playAfter(true, true, true, asked, asked + 1));
        assertFalse(ModRefresh.playAfter(true, true, false, asked, asked + ModRefresh.PLAY_WINDOW_MS + 1));
        assertFalse(ModRefresh.playAfter(true, true, false, 0, asked));
        assertFalse(ModRefresh.playAfter(true, true, false, asked, asked - 1));
    }
}
