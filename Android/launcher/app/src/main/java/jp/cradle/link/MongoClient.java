package jp.cradle.link;

import java.io.Closeable;
import java.io.DataInputStream;
import java.io.IOException;
import java.io.OutputStream;
import java.net.InetSocketAddress;
import java.net.Socket;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.nio.charset.StandardCharsets;
import java.security.GeneralSecurityException;
import java.security.MessageDigest;
import java.security.SecureRandom;
import java.util.Arrays;
import java.util.Base64;
import java.util.HashMap;
import javax.crypto.Mac;
import javax.crypto.SecretKeyFactory;
import javax.crypto.spec.PBEKeySpec;
import javax.crypto.spec.SecretKeySpec;
import java.util.ArrayList;
import java.util.List;
import java.util.Map;

/** The database commands the launcher issues, spoken to MongoDB over one connection (OP_MSG). */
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
    private final String server;
    private final long openedAt = LogDetail.now();
    private int commands;

    MongoClient(String host, int port, String database, int timeoutMs) throws IOException {
        this.database = database;
        this.server = host + ":" + port;
        long started = LogDetail.now();
        try {
            socket.connect(new InetSocketAddress(host, port), timeoutMs);
        } catch (IOException | RuntimeException failure) {
            LogDetail.event("mongo", "connect " + server + " (timeout " + timeoutMs + " ms) failed after " + (LogDetail.now() - started)
                + " ms: " + LogDetail.brief(failure));
            throw failure;
        }
        socket.setSoTimeout(timeoutMs);
        in = new DataInputStream(socket.getInputStream());
        out = socket.getOutputStream();
        LogDetail.event("mongo", "connected to " + server + " database " + database + " in " + (LogDetail.now() - started)
            + " ms (read timeout " + timeoutMs + " ms)");
    }

    void authenticateLocal(String password) throws IOException {
        byte[] random = new byte[24];
        new SecureRandom().nextBytes(random);
        Base64.Encoder encoder = Base64.getEncoder();
        String nonce = encoder.encodeToString(random);
        String bare = "n=cradle_local,r=" + nonce;
        long started = LogDetail.now();
        LogDetail.event("mongo", "authenticating to " + server + " with SCRAM-SHA-256 (local user)");
        try {
            Map<String, Object> first = command(Bson.doc("saslStart", 1, "mechanism", "SCRAM-SHA-256",
                "payload", binary("n,," + bare), "options", Bson.doc("skipEmptyExchange", true)));
            String serverFirst = payload(first);
            Map<String, String> challenge = attributes(serverFirst);
            String serverNonce = challenge.getOrDefault("r", "");
            int rounds = Integer.parseInt(challenge.getOrDefault("i", "0"));
            byte[] salt = Base64.getDecoder().decode(challenge.getOrDefault("s", ""));
            Long conversation = Bson.asLong(first.get("conversationId"));
            if (conversation == null || !serverNonce.startsWith(nonce) || serverNonce.length() <= nonce.length()
                || rounds < 4096 || rounds > 1_000_000 || salt.length < 8 || challenge.containsKey("m"))
                throw new IOException("Invalid MongoDB authentication challenge");
            String finalBare = "c=biws,r=" + serverNonce;
            String signed = bare + "," + serverFirst + "," + finalBare;
            PBEKeySpec key = new PBEKeySpec(password.toCharArray(), salt, rounds, 256);
            byte[] salted;
            try {
                salted = SecretKeyFactory.getInstance("PBKDF2WithHmacSHA256").generateSecret(key).getEncoded();
            } finally {
                key.clearPassword();
            }
            byte[] clientKey = hmac(salted, "Client Key");
            byte[] storedKey = MessageDigest.getInstance("SHA-256").digest(clientKey);
            byte[] proof = hmac(storedKey, signed);
            for (int i = 0; i < proof.length; i++) proof[i] ^= clientKey[i];
            byte[] expected = hmac(hmac(salted, "Server Key"), signed);
            Map<String, Object> last = command(Bson.doc("saslContinue", 1,
                "conversationId", conversation.intValue(), "payload", binary(finalBare + ",p=" + encoder.encodeToString(proof))));
            byte[] signature = Base64.getDecoder().decode(attributes(payload(last)).getOrDefault("v", ""));
            if (!MessageDigest.isEqual(expected, signature)) throw new IOException("MongoDB authentication failed");
            if (!Boolean.TRUE.equals(last.get("done"))) {
                last = command(Bson.doc("saslContinue", 1, "conversationId", conversation.intValue(), "payload", binary("")));
                if (!Boolean.TRUE.equals(last.get("done"))) throw new IOException("MongoDB authentication did not complete");
            }
            LogDetail.event("mongo", "authenticated to " + server + " in " + (LogDetail.now() - started) + " ms (" + rounds + " iterations)");
        } catch (GeneralSecurityException | IllegalArgumentException error) {
            LogDetail.event("mongo", "authentication to " + server + " failed after " + (LogDetail.now() - started) + " ms: "
                + error.getClass().getName());
            throw new IOException("MongoDB authentication failed", error);
        } catch (IOException | RuntimeException error) {
            LogDetail.event("mongo", "authentication to " + server + " failed after " + (LogDetail.now() - started) + " ms: "
                + error.getClass().getName() + (error instanceof CommandException ? " code " + ((CommandException) error).code : "")
                + (error instanceof CommandException ? "" : ": " + error.getMessage()));
            throw error;
        }
    }

    private static Bson.Raw binary(String text) {
        byte[] bytes = text.getBytes(StandardCharsets.UTF_8);
        return new Bson.Raw(5, ByteBuffer.allocate(5 + bytes.length).order(ByteOrder.LITTLE_ENDIAN)
            .putInt(bytes.length).put((byte) 0).put(bytes).array());
    }

    private static String payload(Map<String, Object> reply) throws IOException {
        if (!(reply.get("payload") instanceof Bson.Raw)) throw new IOException("Missing MongoDB authentication payload");
        Bson.Raw raw = (Bson.Raw) reply.get("payload");
        if (raw.type != 5 || raw.bytes.length < 5 || raw.bytes[4] != 0)
            throw new IOException("Invalid MongoDB authentication payload");
        return new String(Arrays.copyOfRange(raw.bytes, 5, raw.bytes.length), StandardCharsets.UTF_8);
    }

    private static Map<String, String> attributes(String message) throws IOException {
        Map<String, String> values = new HashMap<>();
        for (String item : message.split(",")) {
            if (item.length() < 2 || item.charAt(1) != '=' || values.put(item.substring(0, 1), item.substring(2)) != null)
                throw new IOException("Invalid MongoDB authentication response");
        }
        return values;
    }

    private static byte[] hmac(byte[] key, String message) throws GeneralSecurityException {
        Mac mac = Mac.getInstance("HmacSHA256");
        mac.init(new SecretKeySpec(key, "HmacSHA256"));
        return mac.doFinal(message.getBytes(StandardCharsets.UTF_8));
    }

    @Override
    public void close() {
        LogDetail.event("mongo", "closing connection to " + server + " after " + commands + " command(s), "
            + (LogDetail.now() - openedAt) + " ms open");
        try {
            socket.close();
        } catch (IOException ignored) {
            // Nothing left to release.
        }
    }

    /** One OP_MSG request with a single body section; returns the reply body, or throws when ok is not 1. */
    Map<String, Object> command(Map<String, Object> body) throws IOException {
        if (body.containsKey("update") || body.containsKey("delete"))
            body.put("writeConcern", Bson.doc("w", 1, "j", true));
        body.put("$db", database);
        String described = describe(body);
        int id = requestId;
        long started = LogDetail.now();
        commands++;
        try {
            byte[] payload = Bson.encode(body);
            ByteBuffer request = ByteBuffer.allocate(16 + 4 + 1 + payload.length).order(ByteOrder.LITTLE_ENDIAN);
            request.putInt(request.capacity()).putInt(requestId++).putInt(0).putInt(OP_MSG).putInt(0).put((byte) 0).put(payload);
            out.write(request.array());
            out.flush();
            Map<String, Object> reply = checked(readReply());
            LogDetail.event("mongo", "#" + id + " " + described + " (" + payload.length + " bytes) -> ok in " + (LogDetail.now() - started)
                + " ms" + summary(reply));
            return reply;
        } catch (CommandException error) {
            LogDetail.event("mongo", "#" + id + " " + described + " -> error code " + error.code + " after " + (LogDetail.now() - started) + " ms");
            throw error;
        } catch (IOException | RuntimeException error) {
            LogDetail.event("mongo", "#" + id + " " + described + " -> failed after " + (LogDetail.now() - started) + " ms: "
                + error.getClass().getName() + (error.getMessage() == null ? "" : ": " + error.getMessage()));
            throw error;
        }
    }

    /** The command's name, its collection and the field names it filters, sorts and projects on: never a value. */
    static String describe(Map<String, Object> body) {
        if (body.isEmpty()) return "(empty command)";
        String name = body.keySet().iterator().next();
        StringBuilder text = new StringBuilder(name);
        Object target = body.get(name);
        if (name.equals("getMore")) target = body.get("collection");
        if (target instanceof String && !name.startsWith("sasl")) text.append(' ').append(target);
        appendFields(text, "filter", body.get("filter"));
        appendFields(text, "sort", body.get("sort"));
        appendFields(text, "projection", body.get("projection"));
        for (String batch : new String[] {"updates", "deletes"}) {
            Object items = body.get(batch);
            if (!(items instanceof List)) continue;
            text.append(' ').append(((List<?>) items).size()).append(' ').append(batch);
            for (Object item : (List<?>) items) {
                if (!(item instanceof Map)) continue;
                Map<?, ?> entry = (Map<?, ?>) item;
                appendFields(text, "q", entry.get("q"));
                appendFields(text, "u", entry.get("u"));
                for (String flag : new String[] {"multi", "upsert", "limit"}) if (entry.containsKey(flag)) text.append(' ').append(flag).append('=').append(entry.get(flag));
            }
        }
        return text.toString();
    }

    private static void appendFields(StringBuilder text, String label, Object document) {
        if (!(document instanceof Map)) return;
        text.append(' ').append(label).append('{');
        boolean first = true;
        for (Map.Entry<?, ?> field : ((Map<?, ?>) document).entrySet()) {
            if (!first) text.append(',');
            first = false;
            text.append(field.getKey());
            // Operators such as $set or $pull name the fields they change; their values stay out of the log.
            if (String.valueOf(field.getKey()).startsWith("$") && field.getValue() instanceof Map) {
                text.append('(').append(String.join(",", keys((Map<?, ?>) field.getValue()))).append(')');
            }
        }
        text.append('}');
    }

    private static List<String> keys(Map<?, ?> document) {
        List<String> names = new ArrayList<>();
        for (Object key : document.keySet()) names.add(String.valueOf(key));
        return names;
    }

    private static String summary(Map<String, Object> reply) {
        StringBuilder text = new StringBuilder();
        if (reply.containsKey("n")) text.append(", n=").append(Bson.asLong(reply.get("n")));
        if (reply.containsKey("nModified")) text.append(", modified=").append(Bson.asLong(reply.get("nModified")));
        Object cursor = reply.get("cursor");
        if (cursor instanceof Map) {
            for (String batch : new String[] {"firstBatch", "nextBatch"}) {
                Object rows = ((Map<?, ?>) cursor).get(batch);
                if (rows instanceof List) text.append(", ").append(((List<?>) rows).size()).append(" document(s)");
            }
            Long more = Bson.asLong(((Map<?, ?>) cursor).get("id"));
            if (more != null && more != 0) text.append(", more to fetch");
        }
        if (reply.containsKey("done")) text.append(", done=").append(reply.get("done"));
        return text.toString();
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

}
