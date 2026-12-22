package jp.cradle.link;

import java.util.regex.Matcher;
import java.util.regex.Pattern;

/**
 * What the online play screen says (see OnlinePlayTest): the switch is only a choice until the server starts with it, and
 * what the server's online program answers is the only proof that this phone is online. Also reads friend codes and that
 * program's answers (AscNet.P2P/src/protocol.rs).
 */
final class OnlinePlay {
    enum Status {
        OFF,
        /** Another server is in use: online play belongs to the server on this phone. */
        CUSTOM_SERVER,
        /** On, but the server is not running with it yet. */
        NEXT_PLAY,
        /** The program runs and has not reached the network yet. */
        CONNECTING,
        ONLINE,
        /** The server was started with it, but the program does not answer. The game itself is not affected. */
        MISSING,
        /** Off, but the program still answers. */
        ENDING
    }

    /** One answer of the program to "status". */
    static final class Snapshot {
        final String code;
        final boolean network;
        /** Players met since the program started. */
        final int players;

        Snapshot(String code, boolean network, int players) {
            this.code = code;
            this.network = network;
            this.players = players;
        }

        String describe() {
            return "network " + network + ", players met " + players;
        }
    }

    /** What adding a friend came to. */
    static final class Added {
        /** The number the game's friend search takes, or 0 when the friend could not be added. */
        final long uid;
        /** The friend answered just now. */
        final boolean answered;

        Added(long uid, boolean answered) {
            this.uid = uid;
            this.answered = answered;
        }
    }

    private static final Pattern CODE = Pattern.compile("(?<![0-9a-zA-Z])[0-9a-fA-F]{64}(?![0-9a-zA-Z])");
    private static final Pattern NODE = Pattern.compile("^\\{\"event\":\"(?:ready|status)\",\"node_id\":\"([0-9a-f]{64})\"");
    // The peers' own texts are JSON strings: a quote inside them is escaped, so they cannot match these.
    private static final Pattern NETWORK = Pattern.compile("(?<!\\\\)\"network\":true");
    private static final Pattern MET = Pattern.compile("(?<!\\\\)\"uid\":[0-9]{1,10},\"online\":true");

    final Status status;
    final StatusTone tone;

    private OnlinePlay(Status status, StatusTone tone) {
        this.status = status;
        this.tone = tone;
    }

    /**
     * @param wanted the switch
     * @param applied the running server was started with it on
     * @param serverUp the server on this phone is running
     * @param snapshot the program's last answer, or null
     * @param asked the program has been asked since the screen opened, so a missing answer means something
     */
    static OnlinePlay of(boolean wanted, boolean applied, boolean customServer, boolean serverUp, Snapshot snapshot, boolean asked) {
        if (!wanted) return snapshot == null ? new OnlinePlay(Status.OFF, StatusTone.NEUTRAL) : new OnlinePlay(Status.ENDING, StatusTone.WORKING);
        if (customServer) return new OnlinePlay(Status.CUSTOM_SERVER, StatusTone.NEUTRAL);
        if (!serverUp || !applied) return new OnlinePlay(Status.NEXT_PLAY, StatusTone.NEUTRAL);
        if (snapshot == null) return asked ? new OnlinePlay(Status.MISSING, StatusTone.ATTENTION) : new OnlinePlay(Status.CONNECTING, StatusTone.WORKING);
        return snapshot.network ? new OnlinePlay(Status.ONLINE, StatusTone.GOOD) : new OnlinePlay(Status.CONNECTING, StatusTone.WORKING);
    }

    /** The one friend code in {@code text}, which may be the whole message it was sent in, or null. */
    static String friendCode(String text) {
        Matcher matcher = CODE.matcher(text);
        if (!matcher.find()) return null;
        String code = matcher.group().toLowerCase(java.util.Locale.ROOT);
        while (matcher.find()) if (!matcher.group().equalsIgnoreCase(code)) return null;
        return code;
    }

    /** The program's "status" line, or null when {@code line} is something else. */
    static Snapshot snapshot(String line) {
        if (!line.startsWith("{\"event\":\"status\",")) return null;
        Matcher node = NODE.matcher(line);
        if (!node.find()) return null;
        int players = 0;
        Matcher met = MET.matcher(line);
        while (met.find()) players++;
        // Before the list of players: nothing in it can speak for this phone's own connection.
        int peers = line.indexOf("\"peers\":");
        return new Snapshot(node.group(1), NETWORK.matcher(peers < 0 ? line : line.substring(0, peers)).find(), players);
    }

    /** {@code code} in a "status" line that answers adding it, or null when the line does not list it. */
    static Added added(String line, String code) {
        if (snapshot(line) == null) return null;
        Matcher peer = Pattern.compile("(?<!\\\\)\\{\"peer_id\":\"" + code + "\",\"uid\":([0-9]{1,10}),\"online\":(true|false)").matcher(line);
        return peer.find() ? new Added(Long.parseLong(peer.group(1)), "true".equals(peer.group(2))) : null;
    }
}
