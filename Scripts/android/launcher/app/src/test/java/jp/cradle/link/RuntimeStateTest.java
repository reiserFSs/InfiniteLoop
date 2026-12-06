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
        for (String invalid : new String[] {"http://a:65536", "http://a:0", "http://a:", "http://a:443/",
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
    public void logsMaskCredentialsAndAccountIdentifiers() {
        String raw = "Authorization: Bearer hidden\nURL: https://alice:secret@example.org/?token=hidden&region=jp\n"
            + "{\"player_id\": 101, \"username\": \"Player One\"}\nUID 900\nAccount added: Player Two\n"
            + "db-credential=012345\nplayer@example.org\n";
        String safe = LogRedaction.text(raw);
        for (String restricted : new String[] {"hidden", "alice", "secret", "101", "Player One", "900",
            "Player Two", "012345", "player@example.org"}) assertFalse(restricted, safe.contains(restricted));
        assertTrue(safe.contains("region=jp"));
    }
}
