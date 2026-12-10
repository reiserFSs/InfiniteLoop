package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

import org.junit.Test;

public class RuntimeStateTest {
    @Test
    public void wholeOriginAndPortAreValidated() {
        assertEquals("http://[2001:db8::1]:65535", RuntimeState.origin("http://[2001:db8::1]:65535"));
        assertEquals("https://example.net", RuntimeState.origin("https://example.net"));
        assertEquals("https://example.org", RuntimeState.origin("https://example.org/"));
        assertEquals("http://a:443", RuntimeState.origin("http://a:443/"));
        assertEquals("http://[::1]:8080", RuntimeState.origin("http://[::1]:8080/"));
        assertTrue(RuntimeState.read("remote\nhttps://example.org\n").matches(true, RuntimeState.origin("https://example.org/")));
        assertTrue(RuntimeState.read("remote\nhttps://example.org/\n").matches(true, RuntimeState.origin("https://example.org")));
        assertTrue(ModSelection.gateMatches("remote|https://example.org", true, true, RuntimeState.origin("https://example.org/")));
        for (String invalid : new String[] {"http://a:65536", "http://a:0", "http://a:", "http://a:443//", "http://a:443/path",
            "http://[2001:::1]", "http://[fe80::1%eth0]", "http://a?key=1", "http://user@a", "file://a"}) {
            assertNull(invalid, RuntimeState.origin(invalid));
        }
    }

    @Test
    public void listeningRelayDoesNotMatchAnotherServerOrMode() {
        RuntimeState relay = RuntimeState.read("remote\nhttps://server-a.example\n");
        assertTrue(relay.matches(true, "https://server-a.example"));
        assertFalse(relay.matches(true, "https://server-b.example"));
        assertFalse(relay.matches(false, null));
        assertFalse(RuntimeState.read("maintenance").matches(false, null));
        assertTrue(RuntimeState.read("local").matches(false, null));
    }

    @Test
    public void remoteStopIgnoresOtherLocalServicesButWaitsForItsRelayAndRuntime() {
        RuntimeState stopped = RuntimeState.read("stopped");
        RuntimeState remote = RuntimeState.read("remote\nhttps://server.example\n");
        assertTrue(stopped.stopComplete(true, false, 3));
        assertFalse(stopped.stopComplete(true, true, 4));
        assertFalse(remote.stopComplete(true, false, 3));
        assertFalse(stopped.stopComplete(false, false, 3));
        assertTrue(stopped.stopComplete(false, false, 0));
    }

    @Test
    public void anExitedStartFailsOnlyWhileStartupIsPending() {
        assertTrue(RuntimeState.startEndedDuringStartup(true, false));
        assertFalse(RuntimeState.startEndedDuringStartup(true, true));
        assertFalse(RuntimeState.startEndedDuringStartup(false, false));
        assertFalse(RuntimeState.startEndedDuringStartup(false, true));
    }

    @Test
    public void slowStateReplySurvivesPollsAndLostReplyExpires() {
        assertTrue(RuntimeState.probeDue(100, -1, false, 2000));
        assertFalse(RuntimeState.probeDue(2100, 100, true, 2000));
        assertFalse(RuntimeState.probeDue(15100, 100, true, 2000));
        assertTrue(RuntimeState.probeDue(15100, 100, false, 2000));
        assertTrue(RuntimeState.probeDue(60100, 100, true, 2000));
        assertTrue(RuntimeState.probeDue(50, 100, true, 2000));
    }

    @Test
    public void vpnFailureReleasesOnlyTheVpnWaitStep() {
        assertEquals(0, RuntimeState.playStepAfterVpnFailure(2));
        assertEquals(1, RuntimeState.playStepAfterVpnFailure(1));
        assertEquals(0, RuntimeState.playStepAfterVpnFailure(0));
    }

    @Test
    public void logsMaskCredentialsAndAccountIdentifiers() {
        String raw = "Authorization: Bearer hidden\n12-07 03:22:00.000 7 7 I Unity: URL: https://alice:secret@example.org/?token=hidden&region=jp\n"
            + "{\"player_id\": 101, \"username\": \"Player One\"}\nUID 900\nAccount added: Player Two\n"
            + "db-credential=012345\nplayer@example.org\n";
        String safe = LogRedaction.text(raw);
        for (String restricted : new String[] {"hidden", "alice", "secret", "101", "Player One", "900",
            "Player Two", "012345", "player@example.org"}) assertFalse(restricted, safe.contains(restricted));
        assertTrue(safe.contains("region=jp"));
    }
}
