package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;
import static org.junit.Assert.fail;

import java.util.TimeZone;

import org.junit.Test;

public class DbToolLinkTest {
    private static final String TOKEN = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    @Test
    public void thePageCarriesTheTokenOnlyInTheFragment() {
        assertEquals("http://127.0.0.1:8080/dbtool/#t=" + TOKEN, DbToolLink.pageUrl(TOKEN));
    }

    @Test
    public void thePageOpensInTheLaunchersTheme() {
        assertEquals("http://127.0.0.1:8080/dbtool/#t=" + TOKEN + "&theme=dark", DbToolLink.pageUrl(TOKEN, "dark"));
        assertEquals("http://127.0.0.1:8080/dbtool/#t=" + TOKEN + "&theme=asc", DbToolLink.pageUrl(TOKEN, "asc"));
        assertEquals("http://127.0.0.1:8080/dbtool/#t=" + TOKEN, DbToolLink.pageUrl(TOKEN, "neon&x=1"));
    }

    @Test
    public void aMalformedTokenNeverBuildsAnAddress() {
        for (String token : new String[] {null, "", "ABC", TOKEN.toUpperCase(), TOKEN + "0", TOKEN.substring(1) + "&", TOKEN.substring(1) + "#"}) {
            assertFalse(String.valueOf(token), DbToolLink.validToken(token));
            try {
                DbToolLink.pageUrl(token);
                fail("accepted " + token);
            } catch (IllegalArgumentException expected) {
                // refused
            }
        }
    }

    @Test
    public void onlyTheToolOnThisPhonesServerLoadsInTheScreen() {
        for (String url : new String[] {
            "http://127.0.0.1:8080/dbtool/", "http://127.0.0.1:8080/dbtool/#t=" + TOKEN, "http://127.0.0.1:8080/dbtool/app.js",
            "http://127.0.0.1:8080/dbtool/api/docs?collection=players", "HTTP://127.0.0.1:8080/dbtool/"}) {
            assertTrue(url, DbToolLink.inside(url));
            assertEquals(url, DbToolLink.Navigation.ALLOW, DbToolLink.navigation(url));
        }
        for (String url : new String[] {
            "http://127.0.0.1:8080/", "http://127.0.0.1:8080/dbtool", "http://127.0.0.1:8080/api/login",
            "http://127.0.0.1:8081/dbtool/", "http://localhost:8080/dbtool/", "http://127.0.0.2:8080/dbtool/",
            "https://127.0.0.1:8080/dbtool/", "http://user@127.0.0.1:8080/dbtool/", "http://127.0.0.1:8080/dbtool/../api/login",
            "http://127.0.0.1:8080/dbtool/%2e%2e/api", "http://127.0.0.1:8080/dbtool/..%2fapi", "http://127.0.0.1/dbtool/",
            "file:///sdcard/x.html", "content://jp.cradle.link/x", "javascript:alert(1)", "data:text/html,x", "about:blank",
            "intent://x#Intent;end", "http://evil.example/dbtool/", "", null, "http://127.0.0.1:8080/dbtool/ x"}) {
            assertFalse(String.valueOf(url), DbToolLink.inside(url));
            assertEquals(String.valueOf(url), DbToolLink.Navigation.BLOCK, DbToolLink.navigation(url));
        }
    }

    @Test
    public void anHttpsLinkMayOpenOutsideButNothingElseLeaves() {
        assertEquals(DbToolLink.Navigation.EXTERNAL, DbToolLink.navigation("https://github.com/Fokiiiiiii/Cradle"));
        assertEquals(DbToolLink.Navigation.BLOCK, DbToolLink.navigation("https://user:pw@example.com/"));
        assertEquals(DbToolLink.Navigation.BLOCK, DbToolLink.navigation("http://example.com/"));
        assertEquals(DbToolLink.Navigation.BLOCK, DbToolLink.navigation("market://details?id=x"));
        assertEquals(DbToolLink.Navigation.BLOCK, DbToolLink.navigation("https://localhost/"));
        assertEquals(DbToolLink.Navigation.BLOCK, DbToolLink.navigation("https://192.168.1.2/"));
        assertEquals(DbToolLink.Navigation.BLOCK, DbToolLink.navigation("https://[::1]/"));
        assertEquals(DbToolLink.Navigation.BLOCK, DbToolLink.navigation("https://router.local/"));
    }

    @Test
    public void theSavedFileIsNamedForThePhonesClock() {
        long millis = 1_797_000_000_000L; // 2026-12-11 14:40:00 UTC
        assertEquals("cradle-android-20261211-144000.ildb", DbToolLink.exportName(millis, TimeZone.getTimeZone("UTC")));
        assertEquals("cradle-android-20261211-234000.ildb", DbToolLink.exportName(millis, TimeZone.getTimeZone("Asia/Tokyo")));
    }

    @Test
    public void eachServerRefusalHasItsOwnNextStep() {
        assertEquals(DbToolLink.Failure.GAME_ONLINE, DbToolLink.failure(409,
            "{\"ok\":false,\"error\":\"game-online\",\"message\":\"Close the game first\"}"));
        assertEquals(DbToolLink.Failure.RESTART_FIRST, DbToolLink.failure(409, "{\"ok\":false,\"error\":\"restart-required\"}"));
        assertEquals(DbToolLink.Failure.BAD_FILE, DbToolLink.failure(400, "{\"ok\":false,\"error\":\"invalid-archive\",\"message\":\"x\"}"));
        assertEquals(DbToolLink.Failure.TOO_LARGE, DbToolLink.failure(413, ""));
        assertEquals(DbToolLink.Failure.TOO_LARGE, DbToolLink.failure(413, "{\"ok\":false,\"error\":\"too-large\"}"));
        assertEquals(DbToolLink.Failure.REOPEN, DbToolLink.failure(403, "{\"ok\":false,\"error\":\"forbidden\"}"));
        assertEquals(DbToolLink.Failure.REOPEN, DbToolLink.failure(401, null));
        assertEquals(DbToolLink.Failure.UNAVAILABLE, DbToolLink.failure(404, "{\"ok\":false,\"error\":\"disabled\"}"));
        assertEquals(DbToolLink.Failure.UNAVAILABLE, DbToolLink.failure(404, "<html>Not Found</html>"));
        assertEquals(DbToolLink.Failure.FAILED, DbToolLink.failure(500, "{\"ok\":false,\"error\":\"database\"}"));
        assertEquals(DbToolLink.Failure.FAILED, DbToolLink.failure(502, null));
    }

    @Test
    public void anImportCountsOnlyWhenTheServerSaysSo() {
        String reply = "{\"ok\":true,\"restartRequired\":true,\"backup\":\"before-import.ildb\",\"collections\":12,\"documents\":3400}";
        assertTrue(DbToolLink.imported(200, reply));
        assertTrue(DbToolLink.restartRequired(reply));
        assertFalse(DbToolLink.imported(200, "{\"ok\":false,\"error\":\"database\"}"));
        assertFalse(DbToolLink.imported(200, ""));
        assertFalse(DbToolLink.imported(200, null));
        assertFalse(DbToolLink.imported(409, "{\"ok\":true}"));
        // A reply that does not say leaves the restart offer in place; only an explicit false removes it.
        assertTrue(DbToolLink.restartRequired("{\"ok\":true}"));
        assertTrue(DbToolLink.restartRequired(null));
        assertFalse(DbToolLink.restartRequired("{\"ok\":true,\"restartRequired\":false}"));
    }

    @Test
    public void theErrorCodeIsReadFromTheReplyAndNothingElse() {
        assertEquals("game-online", DbToolLink.errorCode("{\"ok\":false, \"error\" : \"game-online\"}"));
        assertNull(DbToolLink.errorCode("{\"ok\":false}"));
        assertNull(DbToolLink.errorCode(null));
        assertNull(DbToolLink.errorCode("{\"error\":\"</script><script>\"}"));
    }

    @Test
    public void aFileTooLargeForTheServerIsRefusedBeforeSending() {
        assertFalse(DbToolLink.tooLargeToImport(-1));
        assertFalse(DbToolLink.tooLargeToImport(4L << 30));
        assertTrue(DbToolLink.tooLargeToImport((4L << 30) + 1));
    }

    @Test
    public void textHandedToThePageCannotBreakOutOfItsString() {
        assertEquals("\"a\\\"b\\\\c\\n\\u003c/script\\u003e\\u0027\\u2028\\u0001\"",
            DbToolLink.jsString("a\"b\\c\n</script>'\u2028\u0001"));
        assertEquals("\"日本語\"", DbToolLink.jsString("日本語"));
        String script = DbToolLink.failedScript("x\");alert(1);//");
        assertTrue(script, script.contains("f(\"x\\\");alert(1);//\")"));
        assertTrue(DbToolLink.importedScript("{\"ok\":true}").contains("window.cradleImported"));
        assertTrue(DbToolLink.pageHandled("1"));
        assertFalse(DbToolLink.pageHandled("0"));
        assertFalse(DbToolLink.pageHandled(null));
        assertFalse(DbToolLink.pageHandled("null"));
    }

    @Test
    public void onePlayersDataGoesOnlyToThisPhonesServer() {
        assertEquals("http://127.0.0.1:8080/dbtool/api/player/export?uid=10001", DbToolLink.playerExportUrl("10001"));
        for (String uid : new String[] {null, "", "0", "-1", "10001&uid=2", "1e5", "10001/../x", "1234567890123456789"}) {
            assertNull(String.valueOf(uid), DbToolLink.playerExportUrl(uid));
        }
        assertEquals("cradle-player-10001-20261221-093000.ilplayer",
            DbToolLink.playerExportName("10001", 1_797_813_000_000L, TimeZone.getTimeZone("Asia/Tokyo")));
        assertEquals("cradle-player-data-20261221-093000.ilplayer",
            DbToolLink.playerExportName("../x", 1_797_813_000_000L, TimeZone.getTimeZone("Asia/Tokyo")));
    }

    @Test
    public void aPlayerFileIsSentAsANewPlayerOrOverOneExistingPlayer() {
        assertEquals("http://127.0.0.1:8080/dbtool/api/player/import?mode=new", DbToolLink.playerImportUrl("new", null, ""));
        assertEquals("http://127.0.0.1:8080/dbtool/api/player/import?mode=new&username=%E3%82%AA%E3%83%A9+%26x%3D1",
            DbToolLink.playerImportUrl("new", null, "オラ &x=1"));
        assertEquals("http://127.0.0.1:8080/dbtool/api/player/import?mode=replace&target=10002", DbToolLink.playerImportUrl("replace", "10002", null));
        assertNull(DbToolLink.playerImportUrl("replace", "abc", null));
        assertNull(DbToolLink.playerImportUrl("replace", null, null));
        assertNull(DbToolLink.playerImportUrl("all", "1", null));
        assertNull(DbToolLink.playerImportUrl("new", null, "a\nb"));
        assertNull(DbToolLink.playerImportUrl("new", null, "123456789012345678901234567890123"));
    }

    @Test
    public void thePlayerResultReachesThePageAsAString() {
        assertEquals("(function(){var f=window.cradlePlayerResult;if(typeof f!=='function')return 0;f(\"{\\\"ok\\\":true}\");return 1;})()",
            DbToolLink.playerResultScript("{\"ok\":true}"));
    }
}
