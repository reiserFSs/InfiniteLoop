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

        Listing(String current, List<String> users, List<Long> uids) {
            this.current = current;
            this.users = users;
            this.uids = uids;
        }

        /** The index of the account with the highest UID (the one created last), or -1 when no UIDs are known. */
        int latestIndex() {
            int best = -1;
            for (int index = 0; index < uids.size(); index++) {
                if (uids.get(index) >= 0 && (best < 0 || uids.get(index) > uids.get(best))) best = index;
            }
            return best;
        }
    }

    /** The server's answer: the current account on the first line, then every account as "username", or "username<TAB>uid". */
    static Listing parse(String body) {
        String[] lines = body.replace("\r", "").split("\n", -1);
        List<String> users = new ArrayList<>();
        List<Long> uids = new ArrayList<>();
        for (int index = 1; index < lines.length; index++) {
            if (lines[index].isEmpty()) continue;
            String name = lines[index];
            long uid = -1;
            int tab = name.lastIndexOf('\t');
            if (tab >= 0) {
                try {
                    uid = Long.parseLong(name.substring(tab + 1).trim());
                    name = name.substring(0, tab);
                } catch (NumberFormatException ignored) {
                    // Not a UID after all: the whole line is the name.
                }
            }
            if (!name.isEmpty() && !users.contains(name)) {
                users.add(name);
                uids.add(uid);
            }
        }
        return new Listing(lines[0], users, uids);
    }

    /** The account to switch to: the one chosen earlier, when it still exists and is not already in use; otherwise null. */
    static String pending(Listing listing, String saved) {
        if (saved == null || saved.isEmpty() || saved.equals(listing.current)) return null;
        return listing.users.contains(saved) ? saved : null;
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
