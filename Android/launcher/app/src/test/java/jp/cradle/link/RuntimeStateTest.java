package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

import org.junit.Test;

public class RuntimeStateTest {
    @Test
    public void stopIsAvailableForActiveOrPartiallyReachableRuntime() {
        RuntimeState stopped = RuntimeState.read("stopped");
        assertFalse(stopped.canStop(false, false, 0));
        assertFalse(stopped.canStop(false, false, -1));
        assertTrue(stopped.canStop(false, false, 1));
        for (String state : new String[] {"local", "remote\nhttps://example.org", "maintenance", "recovery"}) {
            RuntimeState runtime = RuntimeState.read(state);
            assertTrue(state, runtime.canStop(false, false, 0));
            assertTrue(state, runtime.canStop(false, false, -1));
            assertFalse(state, runtime.canStop(true, false, 4));
            assertFalse(state, runtime.canStop(false, true, 4));
        }
    }
    @Test
    public void wholeOriginAndPortAreValidated() {
        assertEquals("http://[2001:db8::1]:65535", RuntimeState.origin("http://[2001:db8::1]:65535"));
        assertEquals("https://example.net", RuntimeState.origin("https://example.net"));
        assertEquals("https://example.org", RuntimeState.origin("https://example.org/"));
        assertEquals("http://a:443", RuntimeState.origin("http://a:443/"));
        assertEquals("http://[::1]:8080", RuntimeState.origin("http://[::1]:8080/"));
        assertTrue(RuntimeState.read("remote\nhttps://example.org\n").matches(true, RuntimeState.origin("https://example.org/")));
        assertTrue(RuntimeState.read("remote\nhttps://example.org/\n").matches(true, RuntimeState.origin("https://example.org")));
        // An older server connection MOD saved the normalized address: the same server with or without a trailing slash.
        assertEquals(ModSelection.Play.READY, ModSelection.play("remote|https://example.org", true, "https://example.org/", 1, 1, 1, 1));
        for (String invalid : new String[] {"http://a:65536", "http://a:0", "http://a:", "http://a:443//", "http://a:443/path",
            "http://[2001:::1]", "http://[fe80::1%eth0]", "http://a?key=1", "http://user@a", "file://a",
            // What the address field holds part-way through typing: never saved, never turns the custom server on.
            "", "h", "http", "http:", "http://", "example.org", "example.org:8080", "http://[::1"}) {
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

    /** Termux state asks over ten minutes of 15 s port checks, the ports changing at {@code changeAt} (-1: never). */
    private static int stateAsks(boolean busy, RuntimeState.Mode mode, int online, long changeAt) {
        long asked = -1;
        long portsSince = 0;
        int asks = 0;
        for (long now = 1_000; now <= 600_000; now += 15_000) {
            if (portsSince == 0 || changeAt >= 0 && now >= changeAt && now - 15_000 < changeAt) portsSince = now;
            long interval = RuntimeState.stateInterval(2_000, busy, mode, online, 4, now, portsSince);
            if (RuntimeState.probeDue(now, asked, false, interval)) {
                asked = now;
                asks++;
            }
        }
        return asks;
    }

    @Test
    public void aSettledServerIsAskedForItsStateOnceAMinute() {
        // Before: every 15 s port check asked Termux, 40 times in ten minutes; settled now about once a minute.
        assertEquals(13, stateAsks(false, RuntimeState.Mode.STOPPED, 0, -1));
        assertEquals(13, stateAsks(false, RuntimeState.Mode.LOCAL, 4, -1));
        // Anything under way, or ports and state that do not agree on a settled server: every port check, as before.
        assertEquals(40, stateAsks(true, RuntimeState.Mode.LOCAL, 4, -1));
        assertEquals(40, stateAsks(false, RuntimeState.Mode.REMOTE, 1, -1));
        assertEquals(40, stateAsks(false, RuntimeState.Mode.RECOVERY, 2, -1));
        assertEquals(40, stateAsks(false, RuntimeState.Mode.STOPPED, 4, -1));
        assertEquals(40, stateAsks(false, RuntimeState.Mode.LOCAL, 0, -1));
        // A change of the ports brings back every port check for a minute.
        assertTrue(stateAsks(false, RuntimeState.Mode.STOPPED, 0, 300_000) > 13);
    }

    @Test
    public void theStateIsAskedAtTheUsualPaceForAMinuteAfterThePortsChange() {
        assertEquals(2_000, RuntimeState.stateInterval(2_000, false, RuntimeState.Mode.LOCAL, 4, 4, 59_999, 1));
        assertEquals(60_000, RuntimeState.stateInterval(2_000, false, RuntimeState.Mode.LOCAL, 4, 4, 60_001, 1));
        // Not seen since the screen showed, or a clock that went back: the usual pace.
        assertEquals(2_000, RuntimeState.stateInterval(2_000, false, RuntimeState.Mode.LOCAL, 4, 4, 100_000, 0));
        assertEquals(2_000, RuntimeState.stateInterval(2_000, false, RuntimeState.Mode.LOCAL, 4, 4, 100, 5_000));
        // Ports not checked yet.
        assertEquals(2_000, RuntimeState.stateInterval(2_000, false, RuntimeState.Mode.STOPPED, -1, 4, 100_000, 1));
    }

    @Test
    public void theRuntimeStateIsAskedForAsSoonAsEveryPortAnswersDuringAStart() {
        assertTrue(RuntimeState.confirmAtOnce(true, 3, 4, 4, false, false));
        assertTrue(RuntimeState.confirmAtOnce(true, 0, 4, 4, false, false));
        // Only on the probe that first finds them all: later probes follow the usual interval.
        assertFalse(RuntimeState.confirmAtOnce(true, 4, 4, 4, false, false));
        assertFalse(RuntimeState.confirmAtOnce(true, 2, 3, 4, false, false));
        // Not outside a start, not once it is confirmed, not while a question is still on its way.
        assertFalse(RuntimeState.confirmAtOnce(false, 3, 4, 4, false, false));
        assertFalse(RuntimeState.confirmAtOnce(true, 3, 4, 4, true, false));
        assertFalse(RuntimeState.confirmAtOnce(true, 3, 4, 4, false, true));
    }

    @Test
    public void vpnFailureReleasesOnlyTheVpnWaitStep() {
        assertEquals(0, RuntimeState.playStepAfterVpnFailure(2));
        assertEquals(1, RuntimeState.playStepAfterVpnFailure(1));
        assertEquals(0, RuntimeState.playStepAfterVpnFailure(0));
    }

    @Test
    public void aStartRequestThatNeverLeftEndsThePlayWait() {
        assertEquals(0, RuntimeState.playStepAfterStartRequest(1, false, false));
        // The permission dialog is still up: its answer decides, the wait stays.
        assertEquals(1, RuntimeState.playStepAfterStartRequest(1, false, true));
        assertEquals(1, RuntimeState.playStepAfterStartRequest(1, true, false));
        // Step 2 (relay) and no play at all are not this request's to end.
        assertEquals(2, RuntimeState.playStepAfterStartRequest(2, false, false));
        assertEquals(0, RuntimeState.playStepAfterStartRequest(0, false, false));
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

    @Test
    public void aStartThatBringsServicesUpIsGivenMoreTime() {
        // MongoDB came up at 150 s of a 200 s window: the start now has until 350 s.
        assertEquals(350_000L, RuntimeState.startDeadline(200_000L, 150_000L, 1, 2, 200_000L));
        // Nothing new came up: the deadline stands.
        assertEquals(200_000L, RuntimeState.startDeadline(200_000L, 150_000L, 2, 2, 200_000L));
        assertEquals(200_000L, RuntimeState.startDeadline(200_000L, 150_000L, 2, 1, 200_000L));
        // A later deadline (an automatic recovery's) is never shortened.
        assertEquals(900_000L, RuntimeState.startDeadline(900_000L, 150_000L, 1, 2, 200_000L));
        // No start under way: nothing to extend.
        assertEquals(0L, RuntimeState.startDeadline(0L, 150_000L, 1, 2, 200_000L));
    }
}
