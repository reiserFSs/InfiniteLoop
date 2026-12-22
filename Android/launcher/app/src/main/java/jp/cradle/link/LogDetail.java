package jp.cradle.link;

import java.net.URI;
import java.util.Collections;
import java.util.HashMap;
import java.util.IdentityHashMap;
import java.util.Locale;
import java.util.Map;
import java.util.Set;
import java.util.regex.Pattern;

/**
 * Small helpers that make {@link LauncherLog} lines detailed without leaking anything: addresses without their query,
 * exceptions with their cause chain and a few frames, sizes and rates, progress milestones and summaries of errors that
 * repeat. {@link #event} never throws, so a class that is also run in plain JVM tests (where Android's clock and process
 * calls are stubs that throw) can log freely.
 */
final class LogDetail {
    private static final int FRAMES = 8;
    private static final int CAUSES = 6;
    private static final int MESSAGE_LIMIT = 600;
    /** How long identical errors are only counted before the count is written. */
    static final long REPEAT_WINDOW_MS = 5 * 60_000L;
    private static final Pattern QUERY = Pattern.compile("(\\b[a-zA-Z][a-zA-Z0-9+.-]*://[^\\s?#\"'<>]*)[?#][^\\s\"'<>]*");
    private static final Pattern IPV4_LITERAL = Pattern.compile("(?<![0-9.])((?:[0-9]{1,3}\\.){3}[0-9]{1,3})(?![0-9.])");
    private static final Pattern IPV6_LITERAL = Pattern.compile(
        "(?<![0-9A-Za-z:])((?:[0-9a-fA-F]{1,4}:){7}[0-9a-fA-F]{1,4}|(?:[0-9a-fA-F]{1,4}:){0,6}[0-9a-fA-F]{0,4}::(?:[0-9a-fA-F]{1,4}:){0,6}[0-9a-fA-F]{0,4})(?:%[A-Za-z0-9_.]+)?(?![0-9A-Za-z:])");
    private static final Map<String, String> lastValues = new HashMap<>();
    private static final Map<String, Repeat> repeats = new HashMap<>();

    private LogDetail() { }

    /** {@link LauncherLog#event}, but never fails: a log line must not break what it describes. */
    static void event(String tag, String message) {
        try {
            LauncherLog.event(tag, message);
        } catch (RuntimeException | LinkageError unavailable) {
            // Plain JVM tests have no Android clock; the launcher on a phone always does.
        }
    }

    /** Logs {@code message} only when the value under {@code key} differs from the last one logged for it. */
    static void changed(String tag, String key, String value, String message) {
        synchronized (lastValues) {
            if (lastValues.containsKey(key) && java.util.Objects.equals(lastValues.get(key), value)) return;
            lastValues.put(key, value);
        }
        event(tag, message);
    }

    /**
     * Logs an error that may happen again and again (a poll that keeps failing) once, then only counts identical ones:
     * the count is written when a different error comes, or with the next identical one after {@link #REPEAT_WINDOW_MS}.
     */
    static void repeated(String tag, String channel, String key, String message) {
        repeated(tag, channel, key, message, System.currentTimeMillis());
    }

    /** {@code channel} keeps unrelated errors of one tag (two files polled in turn) from interrupting each other's count. */
    static void repeated(String tag, String channel, String key, String message, long now) {
        String flushed = null;
        String line = null;
        synchronized (repeats) {
            Repeat state = repeats.get(tag + "|" + channel);
            if (state != null && state.key.equals(key)) {
                state.count++;
                if (now - state.since < REPEAT_WINDOW_MS) return;
                line = message + " (repeated " + state.count + " times in " + (now - state.since) / 1000 + " s)";
                state.count = 0;
                state.since = now;
            } else {
                if (state != null && state.count > 0) {
                    flushed = "previous error repeated " + state.count + " more times: " + state.message;
                }
                repeats.put(tag + "|" + channel, new Repeat(key, message, now));
                line = message;
            }
        }
        if (flushed != null) event(tag, flushed);
        event(tag, line);
    }

    /** Forgets a repeating error of {@code tag} and {@code channel} (it stopped), writing how often it was only counted. */
    static void recovered(String tag, String channel, String message) {
        Repeat state;
        synchronized (repeats) {
            state = repeats.remove(tag + "|" + channel);
        }
        if (state == null) return;
        event(tag, message + (state.count > 0 ? " (last error repeated " + state.count + " more times: " + state.message + ")" : ""));
    }

    private static final class Repeat {
        final String key;
        final String message;
        long since;
        int count;

        Repeat(String key, String message, long since) {
            this.key = key;
            this.message = message;
            this.since = since;
        }
    }

    /**
     * Termux answers the launcher asks for every few seconds (runtime state, update status, client download progress): their
     * sending, delivery and outcome are logged through {@link #polled} so that only changes reach the log.
     */
    static final Set<String> POLLED_ACTIONS = Set.of("jp.cradle.link.RUNTIME_STATE", "jp.cradle.link.UPDATE_STATUS",
        "jp.cradle.link.CLIENT_CDN_PROGRESS_RESULT");
    /**
     * How long a polled result that stays the same is only counted before a summary line says so. The launcher's own
     * heartbeat already counts the polls every five minutes, so an idle home screen needs this line rarely.
     */
    static final long UNCHANGED_SUMMARY_MS = 15 * 60_000L;
    private static final Map<String, Poll> polls = new HashMap<>();

    static boolean isPolled(String action) {
        return action != null && POLLED_ACTIONS.contains(action);
    }

    /** {@link #polled(String, String, String, String, long)} on the monotonic clock. */
    static boolean polled(String tag, String channel, String key, String message) {
        return polled(tag, channel, key, message, now());
    }

    /**
     * Logs {@code message} when {@code key} (the summarized result) differs from the last one of {@code channel}; an
     * unchanged result is only counted, and the count is written at most once per {@link #UNCHANGED_SUMMARY_MS}.
     * Returns whether a line was written.
     */
    static boolean polled(String tag, String channel, String key, String message, long now) {
        String line;
        synchronized (polls) {
            Poll state = polls.get(tag + "|" + channel);
            if (state != null && state.key.equals(key)) {
                state.unchanged++;
                if (now - state.writtenAt < UNCHANGED_SUMMARY_MS) return false;
                line = channel + ": unchanged x" + state.unchanged + " in the last " + (now - state.writtenAt) / 1000 + " s";
                state.unchanged = 0;
                state.writtenAt = now;
            } else {
                int before = state == null ? 0 : state.unchanged;
                polls.put(tag + "|" + channel, new Poll(key, now));
                line = before > 0 ? message + " (previous result unchanged x" + before + ")" : message;
            }
        }
        event(tag, line);
        return true;
    }

    private static final class Poll {
        final String key;
        long writtenAt;
        int unchanged;

        Poll(String key, long writtenAt) {
            this.key = key;
            this.writtenAt = writtenAt;
        }
    }

    /**
     * What a proxy, server or socket address is, without the address itself: the scheme, whether the host is loopback,
     * private (LAN, link-local, carrier NAT), any (unspecified), public or a host name, and the port.
     * "http://192.168.1.20:8080/x" reads "http://private:8080". Only for the log: it never changes what is connected to.
     */
    static String address(String value) {
        if (value == null) return "null";
        String text = value.trim();
        if (text.isEmpty()) return "none";
        String scheme = null;
        int separator = text.indexOf("://");
        if (separator > 0) {
            scheme = text.substring(0, separator).toLowerCase(Locale.ROOT);
            if (!scheme.matches("[a-z][a-z0-9+.-]{0,15}")) scheme = "?";
            text = text.substring(separator + 3);
        }
        for (char end : new char[] {'/', '?', '#'}) {
            int index = text.indexOf(end);
            if (index >= 0) text = text.substring(0, index);
        }
        int at = text.lastIndexOf('@');
        if (at >= 0) text = text.substring(at + 1);
        String host;
        String port = null;
        if (text.startsWith("[")) {
            int close = text.indexOf(']');
            if (close < 0) return "(unparsed address, " + value.length() + " chars)";
            host = text.substring(1, close);
            String rest = text.substring(close + 1);
            if (rest.startsWith(":")) port = rest.substring(1);
            else if (!rest.isEmpty()) return "(unparsed address, " + value.length() + " chars)";
        } else {
            int colon = text.indexOf(':');
            if (colon >= 0 && colon == text.lastIndexOf(':')) {
                host = text.substring(0, colon);
                port = text.substring(colon + 1);
            } else {
                host = text;
            }
        }
        if (port != null && !port.matches("[0-9]{1,5}")) port = "?";
        if (port == null && scheme != null) {
            if (scheme.equals("http") || scheme.equals("ws")) port = "80";
            else if (scheme.equals("https") || scheme.equals("wss")) port = "443";
        }
        return (scheme == null ? "" : scheme + "://") + hostKind(host) + (port == null ? "" : ":" + port);
    }

    /** A socket address as /proc/net/tcp and tcp6 print it (little-endian hex words, hex port), described like {@link #address}. */
    static String procNetAddress(String hexAddress, String hexPort) {
        int port;
        try {
            port = Integer.parseInt(hexPort, 16);
        } catch (NumberFormatException invalid) {
            return "(unparsed socket address)";
        }
        if (hexAddress == null || (hexAddress.length() != 8 && hexAddress.length() != 32)) return "(unparsed socket address)";
        byte[] bytes = new byte[hexAddress.length() / 2];
        try {
            for (int word = 0; word < bytes.length / 4; word++) {
                for (int index = 0; index < 4; index++) {
                    // Each 32-bit word is printed in the kernel's byte order (little-endian on every Android ABI).
                    int at = word * 8 + (3 - index) * 2;
                    bytes[word * 4 + index] = (byte) Integer.parseInt(hexAddress.substring(at, at + 2), 16);
                }
            }
        } catch (NumberFormatException invalid) {
            return "(unparsed socket address)";
        }
        return kind(bytes) + ":" + port;
    }

    private static String hostKind(String host) {
        if (host == null || host.isEmpty()) return "no-host";
        String lower = host.toLowerCase(Locale.ROOT);
        if (lower.equals("localhost") || lower.endsWith(".localhost")) return "loopback";
        byte[] v4 = ipv4(lower);
        if (v4 != null) return kind(v4);
        if (lower.contains(":")) {
            byte[] v6 = ipv6(lower);
            return v6 == null ? "(unparsed address)" : kind(v6);
        }
        return lower.matches("[a-z0-9.-]+") ? "hostname" : "(unparsed host)";
    }

    private static byte[] ipv4(String text) {
        String[] parts = text.split("\\.", -1);
        if (parts.length != 4) return null;
        byte[] bytes = new byte[4];
        for (int index = 0; index < 4; index++) {
            if (!parts[index].matches("[0-9]{1,3}")) return null;
            int value = Integer.parseInt(parts[index]);
            if (value > 255) return null;
            bytes[index] = (byte) value;
        }
        return bytes;
    }

    private static byte[] ipv6(String text) {
        int zone = text.indexOf('%');
        if (zone >= 0) text = text.substring(0, zone);
        byte[] tail = null;
        int lastColon = text.lastIndexOf(':');
        if (text.indexOf('.', lastColon) > 0) {
            tail = ipv4(text.substring(lastColon + 1));
            if (tail == null) return null;
            text = text.substring(0, lastColon + 1) + "0:0";
        }
        String[] halves = text.split("::", -1);
        if (halves.length > 2) return null;
        String[] head = halves[0].isEmpty() ? new String[0] : halves[0].split(":", -1);
        String[] rest = halves.length < 2 || halves[1].isEmpty() ? new String[0] : halves[1].split(":", -1);
        if (halves.length == 1 && head.length != 8) return null;
        if (head.length + rest.length > 8) return null;
        int[] groups = new int[8];
        try {
            for (int index = 0; index < head.length; index++) groups[index] = group(head[index]);
            for (int index = 0; index < rest.length; index++) groups[8 - rest.length + index] = group(rest[index]);
        } catch (NumberFormatException invalid) {
            return null;
        }
        byte[] bytes = new byte[16];
        for (int index = 0; index < 8; index++) {
            bytes[index * 2] = (byte) (groups[index] >> 8);
            bytes[index * 2 + 1] = (byte) groups[index];
        }
        if (tail != null) System.arraycopy(tail, 0, bytes, 12, 4);
        return bytes;
    }

    private static int group(String text) {
        if (!text.matches("[0-9a-f]{1,4}")) throw new NumberFormatException(text);
        return Integer.parseInt(text, 16);
    }

    private static String kind(byte[] address) {
        if (address.length == 16) {
            boolean zeroHead = true;
            for (int index = 0; index < 10; index++) zeroHead &= address[index] == 0;
            if (zeroHead && (address[10] & 0xff) == 0xff && (address[11] & 0xff) == 0xff) {
                return kind(java.util.Arrays.copyOfRange(address, 12, 16));
            }
            boolean zero = true;
            for (int index = 0; index < 15; index++) zero &= address[index] == 0;
            if (zero && address[15] == 0) return "any";
            if (zero && address[15] == 1) return "loopback";
            int first = address[0] & 0xff;
            int second = address[1] & 0xff;
            if ((first & 0xfe) == 0xfc || (first == 0xfe && (second & 0xc0) == 0x80)) return "private";
            return "public";
        }
        int first = address[0] & 0xff;
        int second = address[1] & 0xff;
        if (first == 127) return "loopback";
        if (first == 0) return "any";
        if (first == 10 || (first == 172 && second >= 16 && second <= 31) || (first == 192 && second == 168)
            || (first == 169 && second == 254) || (first == 100 && second >= 64 && second <= 127)) return "private";
        return "public";
    }

    /** One line: class and message of an exception and of each cause, with queries removed from any address. */
    static String brief(Throwable error) {
        if (error == null) return "null";
        StringBuilder text = new StringBuilder();
        Set<Throwable> seen = Collections.newSetFromMap(new IdentityHashMap<>());
        for (Throwable current = error; current != null && seen.add(current) && seen.size() <= CAUSES; current = current.getCause()) {
            if (text.length() > 0) text.append(" <- ");
            text.append(current.getClass().getName());
            String message = message(current);
            if (message != null) text.append(": ").append(message);
        }
        return text.toString();
    }

    /** The exception, each cause and each suppressed exception, with up to {@link #FRAMES} frames apiece. */
    static String throwable(Throwable error) {
        if (error == null) return "null";
        StringBuilder text = new StringBuilder();
        Set<Throwable> seen = Collections.newSetFromMap(new IdentityHashMap<>());
        append(text, error, "", seen);
        return text.toString();
    }

    private static void append(StringBuilder text, Throwable error, String prefix, Set<Throwable> seen) {
        Throwable current = error;
        String label = prefix;
        while (current != null && seen.add(current) && seen.size() <= CAUSES * 2) {
            if (text.length() > 0) text.append('\n');
            text.append(label).append(current.getClass().getName());
            String message = message(current);
            if (message != null) text.append(": ").append(message);
            StackTraceElement[] frames = current.getStackTrace();
            for (int index = 0; index < Math.min(FRAMES, frames.length); index++) text.append("\n  at ").append(frames[index]);
            if (frames.length > FRAMES) text.append("\n  ... ").append(frames.length - FRAMES).append(" more frames");
            for (Throwable suppressed : current.getSuppressed()) append(text, suppressed, "Suppressed: ", seen);
            current = current.getCause();
            label = "Caused by: ";
        }
    }

    private static String message(Throwable error) {
        String message = error.getMessage();
        if (message == null || message.isEmpty()) return null;
        if (error.getCause() != null && message.equals(error.getCause().toString())) return null;
        message = withoutAddresses(withoutQueries(message));
        return message.length() > MESSAGE_LIMIT ? message.substring(0, MESSAGE_LIMIT) + "...(" + message.length() + " chars)" : message;
    }

    /**
     * {@code text} with each IP address literal replaced by its kind, as {@link #address} names it: a connect error's
     * "failed to connect to /127.0.0.1 (port 18084) from /192.168.1.5 (port 40000)" keeps neither address.
     */
    static String withoutAddresses(String text) {
        if (text == null) return null;
        java.util.regex.Matcher v4 = IPV4_LITERAL.matcher(text);
        StringBuffer out = new StringBuffer();
        while (v4.find()) {
            String kind = hostKind(v4.group(1));
            v4.appendReplacement(out, java.util.regex.Matcher.quoteReplacement(kind.startsWith("(") ? v4.group() : kind));
        }
        v4.appendTail(out);
        java.util.regex.Matcher v6 = IPV6_LITERAL.matcher(out.toString());
        StringBuffer done = new StringBuffer();
        while (v6.find()) {
            String kind = hostKind(v6.group());
            v6.appendReplacement(done, java.util.regex.Matcher.quoteReplacement(kind.startsWith("(") ? v6.group() : kind));
        }
        v6.appendTail(done);
        return done.toString();
    }

    /** {@code text} with the query and fragment of every address in it replaced by a marker. */
    static String withoutQueries(String text) {
        return text == null ? null : QUERY.matcher(text).replaceAll("$1?[query omitted]");
    }

    /** scheme://host[:port]/path of an address: no user, query or fragment. */
    static String url(String address) {
        if (address == null) return "null";
        try {
            URI uri = new URI(address);
            if (uri.getScheme() == null || uri.getHost() == null) return "(unparsed address, " + address.length() + " chars)";
            String path = uri.getRawPath() == null ? "" : uri.getRawPath();
            return uri.getScheme() + "://" + uri.getHost() + (uri.getPort() < 0 ? "" : ":" + uri.getPort()) + path;
        } catch (java.net.URISyntaxException | RuntimeException invalid) {
            return "(invalid address, " + address.length() + " chars)";
        }
    }

    /** "1234567 B (1.2 MB)"; "unknown" for a negative size. */
    static String bytes(long count) {
        if (count < 0) return "unknown";
        if (count < 1024) return count + " B";
        if (count < 1 << 20) return String.format(Locale.ROOT, "%d B (%.1f KB)", count, count / 1024.0);
        if (count < 1L << 30) return String.format(Locale.ROOT, "%d B (%.1f MB)", count, count / 1048576.0);
        return String.format(Locale.ROOT, "%d B (%.2f GB)", count, count / 1073741824.0);
    }

    /** Throughput of {@code count} bytes in {@code millis}: "3.2 MB/s". */
    static String rate(long count, long millis) {
        if (count <= 0) return "0 B/s";
        if (millis <= 0) return "instant";
        double perSecond = count * 1000.0 / millis;
        if (perSecond >= 1 << 20) return String.format(Locale.ROOT, "%.2f MB/s", perSecond / 1048576.0);
        if (perSecond >= 1024) return String.format(Locale.ROOT, "%.1f KB/s", perSecond / 1024.0);
        return String.format(Locale.ROOT, "%.0f B/s", perSecond);
    }

    /** The first 12 characters of a hash, enough to tell two apart in a log. */
    static String prefix(String hash) {
        if (hash == null) return "null";
        return hash.length() <= 12 ? hash : hash.substring(0, 12) + "...";
    }

    /** Monotonic milliseconds, for durations. */
    static long now() {
        return System.nanoTime() / 1_000_000L;
    }

    /** Whether a long operation's progress is worth a line: each new 10%, or every 5 seconds when the size is unknown. */
    static final class Milestones {
        static final long UNKNOWN_SIZE_INTERVAL_MS = 5_000;
        private int decile = -1;
        private long lastAt = Long.MIN_VALUE;

        synchronized boolean due(long done, long total, long nowMillis) {
            if (total > 0) {
                int current = (int) Math.min(10, Math.max(0, done * 10 / total));
                if (current <= decile) return false;
                decile = current;
                return true;
            }
            if (lastAt != Long.MIN_VALUE && nowMillis - lastAt < UNKNOWN_SIZE_INTERVAL_MS) return false;
            lastAt = nowMillis;
            return true;
        }
    }

    /** "45%" of a known size, or "?" when it is unknown. */
    static String percent(long done, long total) {
        return total > 0 ? Math.min(100, done * 100 / total) + "%" : "?";
    }
}
