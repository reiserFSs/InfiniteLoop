package jp.cradle.link;

import java.io.BufferedReader;
import java.io.IOException;
import java.io.InputStreamReader;
import java.net.InetSocketAddress;
import java.net.Socket;
import java.nio.charset.StandardCharsets;
import java.util.function.Function;

/** Asks the online program of the running server (AscNet.P2P, one JSON message per line on this phone only). Off the UI thread. */
final class OnlineLink {
    static final int PORT = 2336;
    /** Longer than this is not the program's answer (4096 players at most, each a short line's worth). */
    private static final int MAX_LINE = 8 << 20;

    private OnlineLink() { }

    /** What the program says now, or null when it does not answer. */
    static OnlinePlay.Snapshot read(int port) {
        try {
            return ask(port, "{\"op\":\"status\"}", 3_000, OnlinePlay::snapshot);
        } catch (IOException error) {
            LogDetail.repeated("online", "read", error.getClass().getName(), "online play does not answer: " + LogDetail.brief(error));
            return null;
        }
    }

    /** Saves the friend and looks for them once, which takes up to about a minute when they are not online. */
    static OnlinePlay.Added add(int port, String code) {
        try {
            OnlinePlay.Added added = ask(port, "{\"op\":\"add_peer\",\"peer_id\":\"" + code + "\"}", 75_000, line -> OnlinePlay.added(line, code));
            LogDetail.event("online", "friend added: " + (added != null) + (added == null ? "" : ", answered " + added.answered));
            return added;
        } catch (IOException error) {
            LogDetail.event("online", "adding a friend failed: " + LogDetail.brief(error));
            return null;
        }
    }

    private static <T> T ask(int port, String command, int timeout, Function<String, T> answer) throws IOException {
        long deadline = System.nanoTime() + timeout * 1_000_000L;
        try (Socket socket = new Socket()) {
            socket.connect(new InetSocketAddress("127.0.0.1", port), 1_500);
            socket.setSoTimeout(timeout);
            BufferedReader lines = new BufferedReader(new InputStreamReader(socket.getInputStream(), StandardCharsets.UTF_8));
            socket.getOutputStream().write((command + "\n").getBytes(StandardCharsets.UTF_8));
            // Chat and other players' moves arrive on the same connection: only the wanted line counts.
            for (String line = line(lines); line != null; line = line(lines)) {
                T found = answer.apply(line);
                if (found != null) return found;
                long left = (deadline - System.nanoTime()) / 1_000_000L;
                if (left <= 0) throw new java.net.SocketTimeoutException("no answer in time");
                socket.setSoTimeout((int) left);
            }
            throw new IOException("closed without an answer");
        }
    }

    private static String line(BufferedReader lines) throws IOException {
        StringBuilder text = new StringBuilder();
        for (int next = lines.read(); next != '\n'; next = lines.read()) {
            if (next < 0) return null;
            if (text.length() >= MAX_LINE) throw new IOException("answer too long");
            text.append((char) next);
        }
        return text.toString();
    }
}
