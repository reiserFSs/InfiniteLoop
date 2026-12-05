package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertTrue;
import static org.junit.Assert.fail;

import java.io.DataInputStream;
import java.io.IOException;
import java.io.OutputStream;
import java.net.ServerSocket;
import java.net.Socket;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.util.ArrayList;
import java.util.List;
import java.util.Map;
import java.util.concurrent.CopyOnWriteArrayList;

import org.junit.After;
import org.junit.Before;
import org.junit.Test;

/** MongoClient against a stand-in server that speaks just enough OP_MSG. */
public class MongoClientTest {
    private ServerSocket server;
    private Thread thread;
    private final List<Map<String, Object>> received = new CopyOnWriteArrayList<>();
    private final List<Map<String, Object>> replies = new ArrayList<>();

    @Before
    public void listen() throws IOException {
        server = new ServerSocket(0, 1, java.net.InetAddress.getByName("127.0.0.1"));
        thread = new Thread(() -> {
            try (Socket socket = server.accept()) {
                DataInputStream in = new DataInputStream(socket.getInputStream());
                OutputStream out = socket.getOutputStream();
                for (Map<String, Object> reply : replies) {
                    byte[] header = new byte[16];
                    in.readFully(header);
                    ByteBuffer head = ByteBuffer.wrap(header).order(ByteOrder.LITTLE_ENDIAN);
                    int length = head.getInt();
                    int requestId = head.getInt();
                    byte[] rest = new byte[length - 16];
                    in.readFully(rest);
                    // flags (4) + kind 0 (1) + document
                    received.add(Bson.decode(java.util.Arrays.copyOfRange(rest, 5, rest.length)));
                    byte[] payload = Bson.encode(reply);
                    ByteBuffer answer = ByteBuffer.allocate(16 + 5 + payload.length).order(ByteOrder.LITTLE_ENDIAN);
                    answer.putInt(answer.capacity()).putInt(99).putInt(requestId).putInt(MongoClient.OP_MSG).putInt(0).put((byte) 0).put(payload);
                    out.write(answer.array());
                    out.flush();
                }
            } catch (IOException ignored) {
                // The client closed.
            }
        });
    }

    @After
    public void stop() throws IOException {
        server.close();
    }

    private MongoClient client() throws IOException {
        thread.start();
        return new MongoClient("127.0.0.1", server.getLocalPort(), "asc_net", 3000);
    }

    @Test
    @SuppressWarnings("unchecked")
    public void findFollowsTheCursorAndSendsTheDatabaseName() throws IOException {
        replies.add(Bson.doc("ok", 1.0, "cursor", Bson.doc("id", 55L, "ns", "asc_net.accounts", "firstBatch", Bson.list(Bson.doc("uid", 1L)))));
        replies.add(Bson.doc("ok", 1.0, "cursor", Bson.doc("id", 0L, "ns", "asc_net.accounts", "nextBatch", Bson.list(Bson.doc("uid", 2L), Bson.doc("uid", 3L)))));
        try (MongoClient client = client()) {
            List<Map<String, Object>> rows = client.find("accounts", Bson.doc("a", 1), Bson.doc("uid", -1), Bson.doc("uid", 1));
            assertEquals(3, rows.size());
            assertEquals(Long.valueOf(3L), rows.get(2).get("uid"));
        }
        assertEquals("accounts", received.get(0).get("find"));
        assertEquals("asc_net", received.get(0).get("$db"));
        assertEquals(Bson.doc("uid", -1), received.get(0).get("sort"));
        assertEquals(Bson.doc("uid", 1), received.get(0).get("projection"));
        assertEquals(Long.valueOf(55L), received.get(1).get("getMore"));
        assertEquals("accounts", received.get(1).get("collection"));
    }

    @Test
    public void aWriteReportsHowManyMatchedAndADuplicateKeyIsAnError() throws IOException {
        replies.add(Bson.doc("ok", 1.0, "n", 2, "nModified", 1));
        replies.add(Bson.doc("ok", 1.0, "n", 0, "writeErrors", Bson.list(Bson.doc("index", 0, "code", 11000, "errmsg", "E11000 duplicate key"))));
        replies.add(Bson.doc("ok", 0.0, "errmsg", "no such command", "code", 59));
        try (MongoClient client = client()) {
            assertEquals(2, client.update("players", Bson.doc(), Bson.doc("$set", Bson.doc("a", 1)), true));
            try {
                client.insert("accounts", Bson.doc("username", "x"));
                fail("A write error was ignored");
            } catch (MongoClient.CommandException error) {
                assertEquals(11000, error.code);
            }
            try {
                client.delete("accounts", Bson.doc(), false);
                fail("ok: 0 was ignored");
            } catch (MongoClient.CommandException error) {
                assertEquals(59, error.code);
                assertTrue(error.getMessage().contains("no such command"));
            }
        }
        Map<String, Object> update = received.get(0);
        assertEquals("players", update.get("update"));
        @SuppressWarnings("unchecked")
        Map<String, Object> spec = (Map<String, Object>) ((List<Object>) update.get("updates")).get(0);
        assertEquals(Boolean.TRUE, spec.get("multi"));
    }

    @Test
    @SuppressWarnings("unchecked")
    public void theCounterNeverLagsBehindTheHighestUidInUse() throws IOException {
        replies.add(Bson.doc("ok", 1.0, "n", 1));
        replies.add(Bson.doc("ok", 1.0, "value", Bson.doc("_id", "account_uid", "sequence", 10003235L)));
        try (MongoClient client = client()) {
            assertEquals(10003235L, client.nextValue("account_counters", "account_uid", "sequence", 10003234L));
        }
        Map<String, Object> raise = (Map<String, Object>) ((List<Object>) received.get(0).get("updates")).get(0);
        assertEquals(Bson.doc("$max", Bson.doc("sequence", 10003234L)), raise.get("u"));
        assertEquals(Boolean.TRUE, raise.get("upsert"));
        assertEquals("findAndModify", received.get(1).keySet().iterator().next());
    }
}
