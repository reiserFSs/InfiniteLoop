package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

import java.io.BufferedReader;
import java.io.InputStreamReader;
import java.net.InetAddress;
import java.net.ServerSocket;
import java.net.Socket;
import java.nio.charset.StandardCharsets;
import org.junit.Test;

public final class OnlinePlayTest {
    private static final String OWN = "ab".repeat(32);
    private static final String FRIEND = "0123456789abcdef".repeat(4);

    private static String status(boolean network, String peers) {
        return "{\"event\":\"status\",\"node_id\":\"" + OWN + "\",\"synthetic_uid\":1200000001,\"network\":" + network
            + ",\"channels\":[1],\"peers\":[" + peers + "]}";
    }

    private static String peer(String code, long uid, boolean online, String name) {
        return "{\"peer_id\":\"" + code + "\",\"uid\":" + uid + ",\"online\":" + online + ",\"profile\":{\"name\":\"" + name + "\",\"level\":80}}";
    }

    private static OnlinePlay.Status of(boolean wanted, boolean applied, boolean custom, boolean up, OnlinePlay.Snapshot snapshot, boolean asked) {
        return OnlinePlay.of(wanted, applied, custom, up, snapshot, asked).status;
    }

    @Test
    public void theSwitchAloneNeverSaysOnline() {
        OnlinePlay.Snapshot reached = new OnlinePlay.Snapshot(OWN, true, 2);
        OnlinePlay.Snapshot waiting = new OnlinePlay.Snapshot(OWN, false, 0);
        assertEquals(OnlinePlay.Status.OFF, of(false, false, false, true, null, true));
        assertEquals(OnlinePlay.Status.ENDING, of(false, true, false, true, reached, true));
        assertEquals(OnlinePlay.Status.NEXT_PLAY, of(true, false, false, true, null, true));
        assertEquals(OnlinePlay.Status.NEXT_PLAY, of(true, true, false, false, null, true));
        assertEquals(OnlinePlay.Status.CUSTOM_SERVER, of(true, true, true, true, reached, true));
        assertEquals(OnlinePlay.Status.CONNECTING, of(true, true, false, true, null, false));
        assertEquals(OnlinePlay.Status.CONNECTING, of(true, true, false, true, waiting, true));
        assertEquals(OnlinePlay.Status.MISSING, of(true, true, false, true, null, true));
        assertEquals(OnlinePlay.Status.ONLINE, of(true, true, false, true, reached, true));
    }

    @Test
    public void aFriendCodeIsFoundInTheMessageItWasSentIn() {
        assertEquals(FRIEND, OnlinePlay.friendCode("Infinite Loop: " + FRIEND.toUpperCase() + "\nまたね"));
        assertEquals(FRIEND, OnlinePlay.friendCode(FRIEND + " " + FRIEND));
        assertNull(OnlinePlay.friendCode(""));
        assertNull(OnlinePlay.friendCode(FRIEND.substring(1)));
        assertNull(OnlinePlay.friendCode(FRIEND + "0"));
        assertNull("two different codes", OnlinePlay.friendCode(FRIEND + "\n" + OWN));
    }

    @Test
    public void onlyTheProgramsOwnWordsCount() {
        // A player named after the protocol's own words must not count as a connection, a player or a friend.
        String trick = "\\\"network\\\":true,\\\"uid\\\":1,\\\"online\\\":true {\\\"peer_id\\\":\\\"" + FRIEND + "\\\",\\\"uid\\\":7,\\\"online\\\":true";
        OnlinePlay.Snapshot snapshot = OnlinePlay.snapshot(status(false, peer("cd".repeat(32), 1300000001L, true, trick) + ","
            + peer("ef".repeat(32), 1300000002L, false, "Luna")));
        assertNotNull(snapshot);
        assertEquals(OWN, snapshot.code);
        assertFalse(snapshot.network);
        assertEquals(1, snapshot.players);
        assertNull(OnlinePlay.added(status(true, peer("cd".repeat(32), 1300000001L, true, trick)), FRIEND));
        assertNull(OnlinePlay.snapshot("{\"event\":\"world_chat\",\"msg\":{\"content\":\"{\\\"event\\\":\\\"status\\\"\"}}"));

        OnlinePlay.Added added = OnlinePlay.added(status(true, peer(FRIEND, 1300000003L, false, "Lee")), FRIEND);
        assertEquals(1300000003L, added.uid);
        assertFalse(added.answered);
    }

    @Test
    public void theLinkSkipsWhatItDidNotAskFor() throws Exception {
        try (ServerSocket server = new ServerSocket(0, 1, InetAddress.getByName("127.0.0.1"))) {
            Thread program = new Thread(() -> {
                try (Socket client = server.accept()) {
                    client.getOutputStream().write(("{\"event\":\"ready\",\"node_id\":\"" + OWN + "\",\"synthetic_uid\":1}\n").getBytes(StandardCharsets.UTF_8));
                    String asked = new BufferedReader(new InputStreamReader(client.getInputStream(), StandardCharsets.UTF_8)).readLine();
                    client.getOutputStream().write(("{\"event\":\"world_chat\",\"channel\":1}\n"
                        + (asked.equals("{\"op\":\"status\"}") ? status(true, "") : asked) + "\n").getBytes(StandardCharsets.UTF_8));
                } catch (Exception error) {
                    throw new IllegalStateException(error);
                }
            });
            program.start();
            OnlinePlay.Snapshot snapshot = OnlineLink.read(server.getLocalPort());
            program.join();
            assertNotNull(snapshot);
            assertTrue(snapshot.network);
            assertEquals(OWN, snapshot.code);
        }
    }

    @Test
    public void theExportedLogDoesNotNameOtherPlayers() {
        String log = "2026-12-22T04:34:10.002818Z  INFO ascnet_p2p::bridge: AscNet.P2P bridge listening on 127.0.0.1:2336 (node_id=" + OWN + ")\n"
            + "2026-12-22T04:34:11.002818Z  INFO ascnet_p2p::node: peer profile synced: " + FRIEND + " (uid=1300000001, name=\"Lee \\\"x\\\" Kim\")\n"
            + "2026-12-22T04:34:12.002818Z  WARN iroh: sending to 203.0.113.7:41234 and [2001:db8::7]:41234 failed; https://dns.iroh.link/pkarr/9s3c345n4ns3uko7fwn4wa1r9qdmhfr9qzwe3r1yz7azgsr5dkuo\n";
        String safe = LogRedaction.text(log, "p2p.log");
        for (String hidden : new String[] {OWN, FRIEND, "Lee", "Kim", "1300000001", "203.0.113.7", "2001:db8", "9s3c345n4ns3uko7fwn4wa1r9"}) {
            assertFalse(hidden + " in " + safe, safe.contains(hidden));
        }
        for (String kept : new String[] {"04:34:10.002818", "04:34:12.002818", "127.0.0.1:2336", "peer profile synced: 012345…", "sending to [address]:41234"}) {
            assertTrue(kept + " not in " + safe, safe.contains(kept));
        }
    }

    @Test
    public void nothingListeningIsNoAnswer() throws Exception {
        int port;
        try (ServerSocket server = new ServerSocket(0)) { port = server.getLocalPort(); }
        assertNull(OnlineLink.read(port));
    }
}
