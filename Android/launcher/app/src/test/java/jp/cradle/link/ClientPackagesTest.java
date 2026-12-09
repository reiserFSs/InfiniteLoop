package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertNull;

import java.util.Arrays;
import java.util.Collections;
import org.junit.Test;

public final class ClientPackagesTest {
    private static final String[] REGIONS = {"EN", "JP", "TW", "KR", "CN"};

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
        assertEquals("CN", ClientPackages.region("com.kurogame.haru.kuro"));
        assertEquals("CN", ClientPackages.region("com.kurogame.haru.hero"));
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
}
