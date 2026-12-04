package jp.cradle.link;

import java.io.ByteArrayOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.InetSocketAddress;
import java.net.Socket;
import java.net.URLEncoder;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.List;

/** Which account in the server's database the game signs in as; talks to the server on this phone. */
final class PlayerAccounts {
    private static final int PORT = 8080;
    private static final int TIMEOUT_MS = 4000;

    private PlayerAccounts() { }

    static final class Listing {
        /** The account in use; empty when the server has none chosen. */
        final String current;
        final List<String> users;
        /** The UID of each account in {@link #users}, in the same order; -1 when the server did not say. */
        final List<Long> uids;
        /** The in-game player name of each account in {@link #users}; empty when it has none yet. */
        final List<String> names;

        Listing(String current, List<String> users, List<Long> uids, List<String> names) {
            this.current = current;
            this.users = users;
            this.uids = uids;
            this.names = names;
        }
    }

    /** The server's answer: the account in use on the first line, then every account as "username", or "username<TAB>uid<TAB>player name". */
    static Listing parse(String body) {
        String[] lines = body.replace("\r", "").split("\n", -1);
        List<String> users = new ArrayList<>();
        List<Long> uids = new ArrayList<>();
        List<String> names = new ArrayList<>();
        for (int index = 1; index < lines.length; index++) {
            if (lines[index].isEmpty()) continue;
            String[] parts = lines[index].split("\t", -1);
            long uid = -1;
            if (parts.length > 1) {
                try {
                    uid = Long.parseLong(parts[1].trim());
                } catch (NumberFormatException ignored) {
                    // Not a UID: leave it unknown.
                }
            }
            if (!parts[0].isEmpty() && !users.contains(parts[0])) {
                users.add(parts[0]);
                uids.add(uid);
                names.add(parts.length > 2 ? parts[2].trim() : "");
            }
        }
        return new Listing(lines[0], users, uids, names);
    }

    /** What the account list shows: the player name (or the username before the player has one), the UID, and a mark on the account in use. */
    static String label(Listing listing, int index, String plain, String marked) {
        String name = listing.names.get(index).isEmpty() ? listing.users.get(index) : listing.names.get(index);
        long uid = listing.uids.get(index);
        if (uid < 0) return name;
        return String.format(java.util.Locale.ROOT, listing.users.get(index).equals(listing.current) ? marked : plain, name, uid);
    }

    static Listing list() throws IOException {
        return parse(send("GET /api/AscNet/android/players"));
    }

    static void select(String username) throws IOException {
        send("POST /api/AscNet/android/player?username=" + URLEncoder.encode(username, "UTF-8"));
    }

    /** One HTTP/1.0 request over a plain socket, which Android's cleartext policy does not apply to. */
    private static String send(String requestLine) throws IOException {
        try (Socket socket = new Socket()) {
            socket.connect(new InetSocketAddress("127.0.0.1", PORT), TIMEOUT_MS);
            socket.setSoTimeout(TIMEOUT_MS);
            OutputStream out = socket.getOutputStream();
            String request = requestLine + " HTTP/1.0\r\nHost: 127.0.0.1:" + PORT + "\r\nContent-Length: 0\r\n\r\n";
            out.write(request.getBytes(StandardCharsets.US_ASCII));
            out.flush();
            ByteArrayOutputStream response = new ByteArrayOutputStream();
            InputStream in = socket.getInputStream();
            byte[] chunk = new byte[4096];
            int count;
            while ((count = in.read(chunk)) != -1) response.write(chunk, 0, count);
            return body(new String(response.toByteArray(), StandardCharsets.UTF_8));
        }
    }

    /** The body of a response, or an IOException unless the status is 200. */
    static String body(String response) throws IOException {
        int lineEnd = response.indexOf("\r\n");
        String[] status = (lineEnd < 0 ? response : response.substring(0, lineEnd)).split(" ");
        if (status.length < 2 || !status[1].equals("200")) {
            throw new IOException("Server answered " + (status.length < 2 ? "nothing" : status[1]));
        }
        int split = response.indexOf("\r\n\r\n");
        return split < 0 ? "" : response.substring(split + 4);
    }
}
