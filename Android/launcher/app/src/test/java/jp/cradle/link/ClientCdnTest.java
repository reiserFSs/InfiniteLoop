package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertThrows;
import static org.junit.Assert.assertTrue;

import java.io.IOException;
import java.nio.charset.StandardCharsets;
import java.util.Map;

import org.junit.Test;

public class ClientCdnTest {

    private static byte[] bytes(String text) {
        return text.getBytes(StandardCharsets.UTF_8);
    }

    private static ClientCdn.Fetcher officialFixture(String host, String target, String catalog, String contents) {
        return (url, limit) -> {
            assertTrue(url.startsWith("https://" + host + "/prod/"));
            if (url.endsWith("/config.tab")) return bytes(
                "LeastVersionFile\tstring\t111\nLeastLaunchVersion\tstring\t110\n"
                + "PreloadEnable\tint\t1\nPreloadSvnVersion\tstring\t" + target + "\n"
                + "PreloadSha\tstring\ta9993e364706816aba3e25717850c26c9cd0d89d\nPreloadSize\tint\t3\n");
            if (url.endsWith("/config.js")) return bytes(catalog);
            if (url.endsWith("/" + target + "/LastBuildVersion.json")) return bytes(
                "{\"LeastLaunchVersion\":\"" + target + "\"}");
            if (url.endsWith("/" + target + "/matrix/index")) return bytes(contents);
            if (url.endsWith("/" + target + "/launch/index")) return bytes("UnityFS\0");
            if (url.endsWith(".json")) return bytes("{}");
            throw new IOException("Unexpected test URL " + url);
        };
    }

    @Test public void downloadsEachRegionsVerifiedPreloadAndLaunchIndex() throws Exception {
        Map<String, String> hosts = Map.of("EN", "prod-encdn-ak.pgr-game.com",
            "KR", "prod-krcdn-ak.pgr-game.com",
            "TW", "prod-twcdn-ak.pgr-game.com");
        int revision = 200;
        for (var region : hosts.entrySet()) {
            String target = Integer.toString(++revision);
            ClientCdn.Result result = ClientCdn.fetch(region.getKey(), null,
                officialFixture(region.getValue(), target, "{}", "abc"));
            assertEquals(target, result.preloadBuild);
            assertEquals(target, result.launchBuild);
            assertEquals("4.9.0", result.applicationVersion);
            assertNotNull(result.matrixHash);
        }
    }

    @Test public void readsOfficialApkLinksAndIgnoresUnapprovedHosts() throws Exception {
        ClientCdn.Result tw = ClientCdn.fetch("TW", null,
            officialFixture("prod-twcdn-ak.pgr-game.com", "203",
                "{\"1776\":\"https://unrelated.example/unknown.apk\"}", "abc"));
        assertEquals("play.google.com", tw.androidSource.getHost());
        ClientCdn.Result twDirect = ClientCdn.fetch("TW", null,
            officialFixture("prod-twcdn-ak.pgr-game.com", "203",
                "{\"A1776\":\"https://media-cdn-zspms.kurogame.net/install/tw/official.apk\"}", "abc"));
        assertEquals("media-cdn-zspms.kurogame.net", twDirect.androidSource.getHost());
        ClientCdn.Result krStore = ClientCdn.fetch("KR", null,
            officialFixture("prod-krcdn-ak.pgr-game.com", "204",
                "{\"A1815\":\"https://play.google.com/store/apps/details?id=com.herogame.gplay.punishing.grayraven.kr\"}", "abc"));
        assertTrue(krStore.androidSource.toString().endsWith("id=com.herogame.gplay.punishing.grayraven.kr"));

    }

    @Test public void nextAppVersionUsesItsOwnConfigurationFamily() throws Exception {
        ClientCdn.Fetcher fixture = officialFixture("prod-jpcdn-ak.pgr-game.com", "203", "{}", "abc");
        ClientCdn.Result result = ClientCdn.fetchMetadata("JP", "5.1.2.2012345678", (url, limit) -> {
            if (url.endsWith("/5.1.2/android/config.tab")) throw new IOException("No maintenance-specific config");
            if (url.endsWith("/config.tab")) assertTrue(url.endsWith("/5.1.0/android/config.tab"));
            return fixture.read(url, limit);
        });
        assertEquals("5.1.0", result.applicationVersion);
        assertEquals("203", result.preloadBuild);
    }

    @Test public void checkingAvailabilityDoesNotDownloadIndexes() throws Exception {
        ClientCdn.Fetcher fixture = officialFixture("prod-jpcdn-ak.pgr-game.com", "203", "{}", "abc");
        ClientCdn.Result result = ClientCdn.fetchMetadata("JP", null, (url, limit) -> {
            assertTrue("Index downloaded during metadata check", !url.endsWith("/index"));
            return fixture.read(url, limit);
        });
        assertEquals("203", result.preloadBuild);
        assertEquals("203", result.launchBuild);
    }

    @Test public void aRuntimeFailureOfTheConnectionReachesTheCaller() {
        // Not only IOException comes out of a metadata check: the game files screen catches both, or its "checking" state
        // (clientCdnWorking) would outlive the check and the uncaught exception would end the launcher.
        assertThrows(IllegalStateException.class, () -> ClientCdn.fetchMetadata("JP", null, (url, limit) -> {
            throw new IllegalStateException("connection broke inside HttpURLConnection");
        }));
    }

    @Test public void aMismatchedIndexCannotBePassedToTheGameUpdater() {
        assertThrows(IOException.class, () -> ClientCdn.fetch("EN", null,
            officialFixture("prod-encdn-ak.pgr-game.com", "203", "{}", "xyz")));
    }
    @Test public void cachedOfficialDownloadMustMatchTheSelectedRegion() {
        String apk = "https://zspms-txcdn-media.kurogame.com/sdk/official.apk";
        ClientCdn.Fetcher offline = (url, limit) -> { throw new IOException(); };
        assertEquals("play.google.com", ClientCdn.fetchDownloadPage("JP", apk, offline).getHost());
        assertThrows(IllegalArgumentException.class, () -> ClientCdn.fetchDownloadPage("CN", apk, offline));
        assertThrows(IOException.class, () -> ClientCdn.fetch("CN", null, offline));
    }
    @Test public void readsNewKeyFromInstalledClientWithoutVersionTable() {
        String pkg = "com.herogame.gplay.punishing.grayraven.jp";
        String canonical = "com.kurogame.punishing.grayraven.jp";
        String marker = "\007\000\000\000Release\000\020\000\000\000";
        String record = "XBuildConfig\0" + pkg + "\0" + "8.1.0" + "\0" + marker + "FutureCdnKey1234";
        String unrelated = "XBuildConfig\0com.other.game\08.1.0\0" + marker + "InvalidKey123456";
        assertEquals(java.util.Set.of("FutureCdnKey1234"),
            ClientCdn.configKeys((record + unrelated).getBytes(StandardCharsets.ISO_8859_1), canonical, pkg, "8.1.0"));
        assertTrue(ClientCdn.configKeys(record.getBytes(StandardCharsets.ISO_8859_1), canonical, pkg, "9.1.0").isEmpty());
    }

    @Test public void discoveredCdnKeyIsUsedBeforeCompatibilityKeys() throws Exception {
        ClientCdn.Fetcher fixture = officialFixture("prod-jpcdn-ak.pgr-game.com", "203", "{}", "abc");
        ClientCdn.Result result = ClientCdn.fetchMetadata("JP", "8.1.0.2000000000",
            "com.herogame.gplay.punishing.grayraven.jp", java.util.Set.of("FutureCdnKey1234"), (url, limit) -> {
                if (url.endsWith("/config.tab")) assertTrue(url.contains("/FutureCdnKey1234/"));
                return fixture.read(url, limit);
            });
        assertEquals("FutureCdnKey1234", result.configKey);
        assertEquals("8.1.0", result.applicationVersion);
    }

}
