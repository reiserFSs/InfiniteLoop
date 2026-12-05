package jp.cradle.link;

import java.io.Closeable;
import java.io.DataInputStream;
import java.io.IOException;
import java.io.OutputStream;
import java.net.InetSocketAddress;
import java.net.Socket;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.util.ArrayList;
import java.util.List;
import java.util.Map;

/** The database commands the launcher issues, spoken to MongoDB over one connection (OP_MSG, no authentication). */
final class MongoClient implements Closeable, PlayerAccounts.Db {
    /** MongoDB answered {@code ok: 0} or reported a write error. */
    static final class CommandException extends IOException {
        final int code;

        CommandException(int code, String message) {
            super(message);
            this.code = code;
        }
    }

    static final int OP_MSG = 2013;
    private static final int MAX_REPLY = 48 * 1024 * 1024;

    private final Socket socket = new Socket();
    private final String database;
    private DataInputStream in;
    private OutputStream out;
    private int requestId = 1;

    MongoClient(String host, int port, String database, int timeoutMs) throws IOException {
        this.database = database;
        socket.connect(new InetSocketAddress(host, port), timeoutMs);
        socket.setSoTimeout(timeoutMs);
        in = new DataInputStream(socket.getInputStream());
        out = socket.getOutputStream();
    }

    @Override
    public void close() {
        try {
            socket.close();
        } catch (IOException ignored) {
            // Nothing left to release.
        }
    }

    /** One OP_MSG request with a single body section; returns the reply body, or throws when ok is not 1. */
    Map<String, Object> command(Map<String, Object> body) throws IOException {
        body.put("$db", database);
        byte[] payload = Bson.encode(body);
        ByteBuffer request = ByteBuffer.allocate(16 + 4 + 1 + payload.length).order(ByteOrder.LITTLE_ENDIAN);
        request.putInt(request.capacity()).putInt(requestId++).putInt(0).putInt(OP_MSG).putInt(0).put((byte) 0).put(payload);
        out.write(request.array());
        out.flush();
        return checked(readReply());
    }

    private Map<String, Object> readReply() throws IOException {
        byte[] header = new byte[16];
        in.readFully(header);
        ByteBuffer head = ByteBuffer.wrap(header).order(ByteOrder.LITTLE_ENDIAN);
        int length = head.getInt();
        head.getInt();
        head.getInt();
        int opCode = head.getInt();
        if (opCode != OP_MSG) throw new IOException("Unexpected MongoDB opcode " + opCode);
        if (length < 16 + 4 + 1 + 5 || length > MAX_REPLY) throw new IOException("Bad MongoDB reply length " + length);
        byte[] rest = new byte[length - 16];
        in.readFully(rest);
        ByteBuffer body = ByteBuffer.wrap(rest).order(ByteOrder.LITTLE_ENDIAN);
        int flags = body.getInt();
        if ((flags & 1) != 0) body.limit(body.limit() - 4); // checksum
        Map<String, Object> reply = null;
        while (body.hasRemaining()) {
            int kind = body.get();
            if (kind == 0) {
                if (reply != null) throw new IOException("Duplicate OP_MSG body");
                reply = Bson.decode(body);
            } else if (kind == 1) {
                if (body.remaining() < 4) throw new IOException("Truncated OP_MSG section");
                int size = body.getInt();
                if (size < 5 || size - 4 > body.remaining()) throw new IOException("Bad OP_MSG section length");
                body.position(body.position() + size - 4);
            } else {
                throw new IOException("Unexpected OP_MSG section " + kind);
            }
        }
        if (reply == null) throw new IOException("MongoDB reply has no body");
        return reply;
    }

    /** Throws {@link CommandException} unless the reply says ok and has no write errors. */
    static Map<String, Object> checked(Map<String, Object> reply) throws IOException {
        Object ok = reply.get("ok");
        boolean good = ok instanceof Double ? (Double) ok == 1.0 : ok != null && Long.valueOf(1L).equals(Bson.asLong(ok));
        if (!good) {
            Long code = Bson.asLong(reply.get("code"));
            throw new CommandException(code == null ? -1 : code.intValue(), String.valueOf(reply.get("errmsg")));
        }
        Object errors = reply.get("writeErrors");
        if (reply.containsKey("writeConcernError")) throw new IOException("MongoDB write was not confirmed");
        if (errors instanceof List && !((List<?>) errors).isEmpty()) {
            Object first = ((List<?>) errors).get(0);
            Long code = null;
            Object message = "write error";
            if (first instanceof Map) {
                code = Bson.asLong(((Map<?, ?>) first).get("code"));
                message = ((Map<?, ?>) first).get("errmsg");
            }
            throw new CommandException(code == null ? -1 : code.intValue(), String.valueOf(message));
        }
        return reply;
    }

    @Override
    @SuppressWarnings("unchecked")
    public List<Map<String, Object>> find(String collection, Map<String, Object> filter, Map<String, Object> sort,
                                          Map<String, Object> projection) throws IOException {
        Map<String, Object> request = Bson.doc("find", collection, "filter", filter);
        if (sort != null) request.put("sort", sort);
        if (projection != null) request.put("projection", projection);
        Object cursor = command(request).get("cursor");
        List<Map<String, Object>> found = new ArrayList<>();
        String batch = "firstBatch";
        while (true) {
            if (!(cursor instanceof Map)) throw new IOException("Missing MongoDB cursor");
            Map<?, ?> fields = (Map<?, ?>) cursor;
            Object rows = fields.get(batch);
            if (!(rows instanceof List)) throw new IOException("Invalid MongoDB cursor batch");
            for (Object item : (List<?>) rows) {
                if (!(item instanceof Map)) throw new IOException("Invalid MongoDB cursor document");
                found.add((Map<String, Object>) item);
            }
            Long id = Bson.asLong(fields.get("id"));
            if (id == null) throw new IOException("Invalid MongoDB cursor ID");
            if (id == 0) return found;
            cursor = command(Bson.doc("getMore", id, "collection", collection)).get("cursor");
            batch = "nextBatch";
        }
    }

    @Override
    public void insert(String collection, Map<String, Object> document) throws IOException {
        command(Bson.doc("insert", collection, "documents", Bson.list(document)));
    }

    @Override
    public long update(String collection, Map<String, Object> filter, Map<String, Object> update, boolean multi) throws IOException {
        Map<String, Object> reply = command(Bson.doc("update", collection,
            "updates", Bson.list(Bson.doc("q", filter, "u", update, "multi", multi))));
        Long matched = Bson.asLong(reply.get("n"));
        return matched == null ? 0 : matched;
    }

    @Override
    public void upsert(String collection, Map<String, Object> filter, Map<String, Object> update) throws IOException {
        Map<String, Object> reply = command(Bson.doc("update", collection,
            "updates", Bson.list(Bson.doc("q", filter, "u", update, "upsert", true))));
        if (!Long.valueOf(1).equals(Bson.asLong(reply.get("n")))) throw new IOException("MongoDB upsert was not confirmed");
    }

    @Override
    public long delete(String collection, Map<String, Object> filter, boolean multi) throws IOException {
        Map<String, Object> reply = command(Bson.doc("delete", collection,
            "deletes", Bson.list(Bson.doc("q", filter, "limit", multi ? 0 : 1))));
        Long removed = Bson.asLong(reply.get("n"));
        return removed == null ? 0 : removed;
    }

    @Override
    public boolean replace(String collection, Map<String, Object> filter, Map<String, Object> document) throws IOException {
        Map<String, Object> reply = command(Bson.doc("update", collection,
            "updates", Bson.list(Bson.doc("q", filter, "u", document, "multi", false))));
        Long matched = Bson.asLong(reply.get("n"));
        return matched != null && matched == 1;
    }

    @Override
    @SuppressWarnings("unchecked")
    public long nextValue(String collection, Object id, String field, long floor) throws IOException {
        // Never hand out a value at or below the highest one already in use, even if the counter lags behind it.
        command(Bson.doc("update", collection, "updates", Bson.list(Bson.doc("q", Bson.doc("_id", id),
            "u", Bson.doc("$max", Bson.doc(field, floor)), "upsert", true))));
        Object value = command(Bson.doc("findAndModify", collection,
            "query", Bson.doc("_id", id), "update", Bson.doc("$inc", Bson.doc(field, 1L)), "new", true)).get("value");
        Long result = value instanceof Map ? Bson.asLong(((Map<?, ?>) value).get(field)) : null;
        if (result == null) throw new IOException("Invalid MongoDB counter");
        return result;
    }
}
