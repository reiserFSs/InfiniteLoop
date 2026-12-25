package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

import java.util.Arrays;
import java.util.Collections;
import java.util.Locale;
import org.junit.Test;

public final class ClientPackagesTest {
    private static final String[] REGIONS = {"EN", "JP", "TW", "KR"};

    @Test
    public void everyRegionAndStoreBuildIsRecognised() {
        assertEquals("EN", ClientPackages.region("com.kurogame.punishing.grayraven.en"));
        assertEquals("EN", ClientPackages.region("com.kurogame.gplay.punishing.grayraven.en"));
        assertEquals("JP", ClientPackages.region("com.herogame.gplay.punishing.grayraven.jp"));
        assertEquals("JP", ClientPackages.region("com.kurogame.punishing.grayraven.jp"));
        assertEquals("TW", ClientPackages.region("com.kurogame.gplay.punishing.grayraven.tw"));
        assertEquals("TW", ClientPackages.region("com.herogame.gplay.punishing.grayraven.tw"));
        assertEquals("KR", ClientPackages.region("com.kurogame.gplay.punishing.grayraven.kr"));
        assertEquals("KR", ClientPackages.region("com.herogame.gplay.punishing.grayraven.kr"));
        assertNull(ClientPackages.region("com.kurogame.haru.kuro"));
        assertNull(ClientPackages.region("com.kurogame.haru.hero"));
    }

    @Test
    public void otherPackagesAreNotClients() {
        assertNull(ClientPackages.region(null));
        assertNull(ClientPackages.region(""));
        assertNull(ClientPackages.region("com.termux"));
        assertNull(ClientPackages.region("com.kurogame.punishing.grayraven.en.evil"));
        assertNull(ClientPackages.region("evil.com.kurogame.punishing.grayraven.en"));
        assertNull(ClientPackages.region("com.kurogame.punishing.grayraven.xx"));
        assertNull(ClientPackages.region("com.kurogame.punishing.grayraven.EN"));
    }

    @Test
    public void installedStoreBuildIsUsedWhenTheCanonicalIdIsMissing() {
        String canonical = "com.kurogame.punishing.grayraven.en";
        String play = "com.kurogame.gplay.punishing.grayraven.en";
        assertEquals(play, ClientPackages.choose("EN", Arrays.asList(play, "com.termux"), canonical));
        assertEquals(canonical, ClientPackages.choose("EN", Arrays.asList(play, canonical), canonical));
        assertEquals(canonical, ClientPackages.choose("EN", Collections.emptyList(), canonical));
        assertEquals(canonical, ClientPackages.choose("EN", Collections.singletonList("com.herogame.gplay.punishing.grayraven.jp"), canonical));
    }

    @Test
    public void firstRegionWithAnInstalledBuildIsDetected() {
        assertEquals(0, ClientPackages.detect(REGIONS, Collections.singletonList("com.kurogame.gplay.punishing.grayraven.en")));
        assertEquals(2, ClientPackages.detect(REGIONS, Arrays.asList("com.termux", "com.kurogame.punishing.grayraven.tw")));
        assertEquals(-1, ClientPackages.detect(REGIONS, Collections.singletonList("com.termux")));
        assertEquals(-1, ClientPackages.detect(REGIONS, Collections.emptyList()));
    }
    @Test
    public void savedRegionIsKeptEvenWhenOnlyAnotherClientIsInstalled() {
        String en = "com.kurogame.gplay.punishing.grayraven.en";
        String jp = "com.herogame.gplay.punishing.grayraven.jp";
        assertEquals(1, ClientPackages.startupRegion(REGIONS, Arrays.asList(en, jp), 1, Locale.ENGLISH));
        assertEquals(1, ClientPackages.startupRegion(REGIONS, Collections.singletonList(en), 1, Locale.ENGLISH));
        assertEquals(0, ClientPackages.startupRegion(REGIONS, Collections.singletonList(en), -1, Locale.JAPANESE));
        assertEquals(1, ClientPackages.startupRegion(REGIONS, Collections.emptyList(), 1, Locale.ENGLISH));
    }

    @Test
    public void initialRegionFollowsDeviceLanguageAndInstalledClients() {
        assertEquals(1, ClientPackages.startupRegion(REGIONS, Collections.emptyList(), -1, Locale.JAPANESE));
        assertEquals(0, ClientPackages.startupRegion(REGIONS, Collections.emptyList(), -1, Locale.ENGLISH));
        assertEquals(3, ClientPackages.startupRegion(REGIONS, Collections.emptyList(), -1, Locale.KOREAN));
        assertEquals(0, ClientPackages.startupRegion(REGIONS, Collections.emptyList(), -1, Locale.SIMPLIFIED_CHINESE));
        assertEquals(0, ClientPackages.startupRegion(REGIONS, Collections.singletonList("com.kurogame.haru.hero"), -1, Locale.SIMPLIFIED_CHINESE));
        assertEquals(2, ClientPackages.startupRegion(REGIONS, Collections.emptyList(), -1, Locale.TRADITIONAL_CHINESE));
        assertEquals(2, ClientPackages.startupRegion(REGIONS, Collections.emptyList(), -1, Locale.forLanguageTag("zh-HK")));
        assertEquals(0, ClientPackages.startupRegion(REGIONS, Collections.emptyList(), -1, Locale.forLanguageTag("zh-Hans-HK")));
        assertEquals(0, ClientPackages.startupRegion(REGIONS, Collections.emptyList(), -1, Locale.FRENCH));
        assertEquals(1, ClientPackages.startupRegion(REGIONS, Arrays.asList("com.kurogame.gplay.punishing.grayraven.en",
            "com.herogame.gplay.punishing.grayraven.jp"), -1, Locale.JAPANESE));
    }

    @Test
    public void reconcileKeepsTheSelectedRegionWhileAnyOfItsBuildsIsInstalled() {
        String en = "com.kurogame.gplay.punishing.grayraven.en";
        String jp = "com.kurogame.punishing.grayraven.jp";
        assertEquals(1, ClientPackages.reconcileRegion(REGIONS, Arrays.asList(en, jp), 1));
        assertEquals(0, ClientPackages.reconcileRegion(REGIONS, Arrays.asList(en, jp), 0));
    }

    @Test
    public void reconcileSwitchesToTheRegionWhoseGameIsInstalled() {
        String tw = "com.herogame.gplay.punishing.grayraven.tw";
        assertEquals(2, ClientPackages.reconcileRegion(REGIONS, Collections.singletonList(tw), 1));
        assertEquals(2, ClientPackages.reconcileRegion(REGIONS, Arrays.asList("com.termux", tw), 0));
        // Several other regions installed: the first in the list wins, as on a fresh start.
        assertEquals(0, ClientPackages.reconcileRegion(REGIONS,
            Arrays.asList("com.kurogame.haru.kuro", "com.kurogame.punishing.grayraven.en"), 3));
    }

    @Test
    public void reconcileWithNoGameOrABadIndexChangesNothingItCannotJustify() {
        assertEquals(1, ClientPackages.reconcileRegion(REGIONS, Collections.emptyList(), 1));
        assertEquals(1, ClientPackages.reconcileRegion(REGIONS, Collections.singletonList("com.termux"), 1));
        assertEquals(-1, ClientPackages.reconcileRegion(REGIONS, Collections.emptyList(), -1));
        assertEquals(-1, ClientPackages.reconcileRegion(REGIONS, Collections.singletonList("com.kurogame.haru.hero"), -1));
        assertEquals(0, ClientPackages.reconcileRegion(REGIONS, Collections.singletonList("com.kurogame.punishing.grayraven.en"), 9));
    }

    @Test
    public void aRegionCountsAsInstalledWithAnyOfItsBuilds() {
        java.util.List<String> installed = Arrays.asList("com.herogame.gplay.punishing.grayraven.jp", "com.kurogame.haru.hero",
            "com.example.other");
        assertTrue(ClientPackages.installedFor("JP", installed));
        assertFalse(ClientPackages.installedFor("CN", installed));
        assertFalse(ClientPackages.installedFor("EN", installed));
        assertFalse(ClientPackages.installedFor("KR", installed));
        assertFalse(ClientPackages.installedFor("JP", Collections.emptyList()));
        assertFalse(ClientPackages.installedFor(null, installed));
    }
}
