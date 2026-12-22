package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

import java.util.ArrayList;
import java.util.Arrays;
import java.util.List;
import org.junit.Test;

public final class ModCatalogTest {
    private static final String JP = "com.herogame.gplay.punishing.grayraven.jp";
    private static final String EN = "com.kurogame.gplay.punishing.grayraven.en";
    /** What modctl.py mod_list prints for the bundled MODs and two of the player's own (see test_modctl.py). */
    private static final String LIST = "cradle-mod-list 1\n"
        + "mod\tarena-forge\tbundled\tArena Forge\tCustom waves.\n"
        + "mod\tascnet-menu\tbundled\tAscNet Menu\tServer commands.\n"
        + "mod\tclassic-lobby\tbundled\t旧ロビー互換\t\n"
        + "mod\tgm-menu\tbundled\tGM Menu\tThe game's own GM menu.\n"
        + "mod\thidden-coatings\tbundled\tHidden Coatings\tUnhides region-gated cosmetics.\n"
        + "mod\tzeta\town\tAlpha tools\t\n"
        + "mod\tbeta\town\tbeta\tMine.\n"
        + "skip\tbad name\tname\n";

    private static List<String> ids(ModCatalog catalog) {
        List<String> ids = new ArrayList<>();
        for (ModCatalog.Entry entry : catalog.entries) ids.add(entry.id);
        return ids;
    }

    @Test
    public void theListIsShownBundledFirstInAFixedOrderThenThePlayersOwnByName() {
        ModCatalog catalog = ModCatalog.parse(LIST);
        assertEquals(Arrays.asList("gm-menu", "ascnet-menu", "arena-forge", "hidden-coatings", "classic-lobby", "zeta", "beta"), ids(catalog));
        ModCatalog.Entry own = catalog.find("zeta");
        assertFalse(own.bundled);
        assertEquals("Alpha tools", own.name);
        assertEquals("", own.description);
        assertEquals("旧ロビー互換", catalog.find("classic-lobby").name);
        assertEquals("name", catalog.skipped.get("bad name"));
        assertEquals("gm-menu, ascnet-menu, arena-forge, hidden-coatings, classic-lobby, zeta*, beta*; skipped {bad name=name}",
            catalog.describe());
    }

    @Test
    public void theClassicLobbyIsOfferedOnlyForTheJapaneseGame() {
        ModCatalog catalog = ModCatalog.parse(LIST);
        assertTrue(catalog.ids(JP).contains("classic-lobby"));
        assertFalse(catalog.ids(EN).contains("classic-lobby"));
        assertEquals(6, catalog.ids(EN).size());
        assertTrue(ModCatalog.availableFor("gm-menu", EN));
    }

    @Test
    public void theEarlierLuaSwitchBuiltTheBundledModsItKnewAndThePlayersOwn() {
        ModCatalog catalog = ModCatalog.parse(LIST);
        // Hidden Coatings came after the per-MOD switches: the Lua switch never built it in, so it is not under it.
        assertEquals(Arrays.asList("ascnet-menu", "arena-forge", "classic-lobby", "zeta", "beta"), catalog.legacyLuaIds(JP));
        assertEquals(Arrays.asList("ascnet-menu", "arena-forge", "zeta", "beta"), catalog.legacyLuaIds(EN));
        assertFalse(ModCatalog.builtByLegacyLua(catalog.find("gm-menu")));
        assertFalse(ModCatalog.builtByLegacyLua(catalog.find("hidden-coatings")));
        // A bundled MOD unknown to this launcher (added by a later server) is not under it either.
        ModCatalog later = ModCatalog.parse("cradle-mod-list 1\nmod\tnew-mod\tbundled\tNew\t\n");
        assertTrue(later.legacyLuaIds(EN).isEmpty());
    }

    @Test
    public void anythingElseIsNotAList() {
        assertNull(ModCatalog.parse(null));
        assertNull(ModCatalog.parse(""));
        assertNull(ModCatalog.parse("Usage: bash setup.sh {install <server-arm64.tar.gz>|start|stop}\n"));
        // An empty list is a list: no MOD is on the phone.
        ModCatalog empty = ModCatalog.parse("cradle-mod-list 1\n");
        assertTrue(empty.entries.isEmpty());
        assertEquals("none", empty.describe());
        // Lines that break the format are left out, the rest is kept; core is never offered.
        ModCatalog odd = ModCatalog.parse("noise\r\ncradle-mod-list 1\r\nmod\tok\town\tOK\t\r\nmod\ta,b\town\tX\t\n"
            + "mod\tcore\tbundled\tCore\t\nmod\t_x\town\tX\t\nmod\tshort\town\n");
        assertEquals(Arrays.asList("ok"), ids(odd));
    }

    @Test
    public void onlyAnOlderServersUsageLineAsksForAnUpdate() {
        assertTrue(ModCatalog.olderRuntime("Usage: bash setup.sh {install <server-arm64.tar.gz>|start|stop|status}\n"
            + "phase=initializing status=failed exit=1 line=2330 command=die"));
        assertFalse(ModCatalog.olderRuntime("Another operation is using the runtime files."));
        assertFalse(ModCatalog.olderRuntime(null));
    }

    @Test
    public void contentFingerprintsAreReadBesideTheList() {
        ModCatalog catalog = ModCatalog.parse(LIST + "fp\tgm-menu\t0123456789abcdef01234567\nfp\tzeta\tfedcba9876543210fedcba98\n"
            + "fp\tgone\t0123456789abcdef01234567\nfp\tbeta\tNOT-HEX\nfp-core\t00000000000000000000aaaa\n"
            + "fp-builder\t11111111111111111111bbbb\n");
        assertEquals("0123456789abcdef01234567", catalog.fingerprint("gm-menu"));
        assertEquals("fedcba9876543210fedcba98", catalog.fingerprint("zeta"));
        // Not a listed MOD, or not a fingerprint: unknown.
        assertNull(catalog.fingerprint("gone"));
        assertNull(catalog.fingerprint("beta"));
        assertNull(catalog.fingerprint("arena-forge"));
        assertEquals("00000000000000000000aaaa", catalog.coreFingerprint);
        assertEquals("11111111111111111111bbbb", catalog.builderFingerprint);
        // The MODs themselves are the same as without them.
        assertEquals(ids(ModCatalog.parse(LIST)), ids(catalog));
        // An older runtime prints none.
        ModCatalog older = ModCatalog.parse(LIST);
        assertNull(older.coreFingerprint);
        assertNull(older.builderFingerprint);
        assertNull(older.fingerprint("gm-menu"));
    }
}
