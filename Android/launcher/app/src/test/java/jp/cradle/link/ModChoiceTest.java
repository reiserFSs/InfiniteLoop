package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

import java.util.Arrays;
import java.util.Collections;
import java.util.HashMap;
import java.util.List;
import java.util.Map;
import org.junit.Test;

public final class ModChoiceTest {
    private static final List<String> AVAILABLE = Arrays.asList("gm-menu", "ascnet-menu", "arena-forge", "my-mod");

    @Test
    public void eachModHasItsOwnSwitchKey() {
        assertEquals("mod:arena-forge", ModChoice.key("arena-forge"));
        assertEquals("arena-forge", ModChoice.idOfKey("mod:arena-forge"));
        assertNull(ModChoice.idOfKey("gm"));
        assertNull(ModChoice.idOfKey("mod:a,b"));
        assertNull(ModChoice.idOfKey(null));
    }

    /** The bundled MODs, one bundled MOD added after the per-MOD switches (Hidden Coatings) and one of the player's own. */
    private static final ModCatalog CATALOG = ModCatalog.parse("cradle-mod-list 1\n"
        + "mod\tarena-forge\tbundled\tArena Forge\t\n"
        + "mod\tascnet-menu\tbundled\tAscNet Menu\t\n"
        + "mod\tgm-menu\tbundled\tGM Menu\t\n"
        + "mod\thidden-coatings\tbundled\tHidden Coatings\t\n"
        + "mod\tmy-mod\town\tMine\t\n");
    private static final String EN = "com.kurogame.gplay.punishing.grayraven.en";

    private static List<String> migrated(boolean legacyGm, boolean legacyLua) {
        Map<String, Boolean> saved = new HashMap<>(ModChoice.migration(CATALOG.entries, new HashMap<>(), legacyGm, legacyLua));
        return ModChoice.selected(CATALOG.ids(EN), saved);
    }

    @Test
    public void anUpdateKeepsWhatTheEarlierTwoSwitchesHadOn() {
        // GM on: the GM menu only.
        assertEquals(Collections.singletonList("gm-menu"), migrated(true, false));
        // Lua on: every MOD it built in, the player's own too; a bundled MOD added since starts off.
        assertEquals(Arrays.asList("arena-forge", "ascnet-menu", "my-mod"), migrated(false, true));
        assertEquals(Arrays.asList("arena-forge", "ascnet-menu", "gm-menu", "my-mod"), migrated(true, true));
        assertTrue(migrated(false, false).isEmpty());
        assertEquals(Boolean.FALSE, ModChoice.migration(CATALOG.entries, new HashMap<>(), true, true).get("hidden-coatings"));
    }

    @Test
    public void aModWithoutItsOwnSwitchIsOff() {
        // After the one-time move, a MOD listed later (bundled or the player's own) has no switch yet: it is off.
        assertFalse(ModChoice.on(null));
        assertTrue(ModChoice.on(true));
        assertFalse(ModChoice.on(false));
        assertTrue(ModChoice.selected(AVAILABLE, new HashMap<>()).isEmpty());
    }

    @Test
    public void aModsOwnSwitchWinsOverTheEarlierOnes() {
        Map<String, Boolean> saved = new HashMap<>();
        saved.put("arena-forge", false);
        saved.put("gm-menu", true);
        saved.put("hidden-coatings", true);
        Map<String, Boolean> moved = ModChoice.migration(CATALOG.entries, saved, false, true);
        // Only MODs without a switch get one; the player's own choices stay.
        assertEquals(Arrays.asList("ascnet-menu", "my-mod"), new java.util.ArrayList<>(new java.util.TreeSet<>(moved.keySet())));
        saved.putAll(moved);
        assertEquals(Arrays.asList("ascnet-menu", "gm-menu", "hidden-coatings", "my-mod"), ModChoice.selected(CATALOG.ids(EN), saved));
        // A switch saved for a MOD the game cannot take, or that is gone, is not sent.
        saved.put("gone", true);
        assertFalse(ModChoice.selected(CATALOG.ids(EN), saved).contains("gone"));
    }

    @Test
    public void theRecordIsStableAndReadBack() {
        assertEquals("arena-forge,gm-menu", ModChoice.record(Arrays.asList("gm-menu", "arena-forge")));
        assertEquals("", ModChoice.record(Collections.emptyList()));
        assertEquals(Arrays.asList("arena-forge", "gm-menu"), ModChoice.parseRecord("gm-menu,arena-forge"));
        assertTrue(ModChoice.parseRecord("").isEmpty());
        assertNull(ModChoice.parseRecord(null));
        assertNull(ModChoice.parseRecord("a,,b"));
        assertEquals("gm,lua", ModChoice.legacyRecord(Arrays.asList("gm-menu", "my-mod")));
        assertEquals("", ModChoice.legacyRecord(Collections.emptyList()));
    }

    @Test
    public void anEarlierRecordIsReadAsTheModsItBuiltIn() {
        assertEquals(Collections.singletonList("gm-menu"), ModChoice.fromLegacy("gm", null));
        assertTrue(ModChoice.fromLegacy("", null).isEmpty());
        assertEquals(Arrays.asList("arena-forge", "ascnet-menu", "gm-menu", "my-mod"), ModChoice.fromLegacy("gm,lua", AVAILABLE));
        // "lua" means every MOD of the list the Lua switch built in: unknown until the list is read.
        assertNull(ModChoice.fromLegacy("lua", null));
        assertNull(ModChoice.fromLegacy("something", AVAILABLE));
        assertNull(ModChoice.fromLegacy(null, AVAILABLE));
        // A bundled MOD added since the Lua switch was never built in by it, so an earlier "lua" record does not name it.
        assertEquals(Arrays.asList("arena-forge", "ascnet-menu", "my-mod"), ModChoice.fromLegacy("lua", CATALOG.legacyLuaIds(EN)));
        // The new record wins; without it the earlier one is read.
        assertEquals(Collections.singletonList("my-mod"), ModChoice.applied("my-mod", "gm,lua", AVAILABLE));
        assertEquals(Collections.singletonList("gm-menu"), ModChoice.applied(null, "gm", AVAILABLE));
        assertNull(ModChoice.applied(null, null, AVAILABLE));
    }

    @Test
    public void aMigratedPlayerSeesTheModsAppliedAsBefore() {
        // GM and Lua were on and applied by the earlier version: the same MODs are on now, and they show as applied, even
        // with a bundled MOD added since in the list (it is off and was never applied).
        List<String> selected = migrated(true, true);
        ModSelection.Applied applied = ModSelection.applied("off|",
            ModChoice.applied(null, "gm,lua", CATALOG.legacyLuaIds(EN)), false, selected);
        assertFalse(applied.notApplied);
        assertEquals(selected, applied.mods);
        assertFalse(applied.mods.contains("hidden-coatings"));
    }
}
