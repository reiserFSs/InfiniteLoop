package jp.cradle.link;

import java.net.URI;
import java.net.URISyntaxException;

final class RuntimeState {
    enum Mode { STOPPED, LOCAL, REMOTE, MAINTENANCE, RECOVERY }

    final Mode mode;
    final String address;
    final String databasePassword;

    private RuntimeState(Mode mode, String address, String databasePassword) {
        this.mode = mode;
        this.address = address;
        this.databasePassword = databasePassword;
    }

    static RuntimeState read(String output) {
        String[] lines = output.trim().split("\\R");
        RuntimeState state;
        switch (lines[0]) {
            case "local": state = new RuntimeState(Mode.LOCAL, null, credential(lines, 1)); break;
            case "recovery": state = new RuntimeState(Mode.RECOVERY, null, credential(lines, 1)); break;
            case "maintenance": state = new RuntimeState(Mode.MAINTENANCE, null, credential(lines, 1)); break;
            case "remote": state = new RuntimeState(Mode.REMOTE, lines.length >= 2 ? origin(lines[1]) : null, null); break;
            default: state = new RuntimeState(Mode.STOPPED, null, null); break;
        }
        String first = lines[0].matches("[a-z-]{0,20}") ? lines[0] : "(" + lines[0].length() + " chars)";
        String database = state.mode == Mode.LOCAL || state.mode == Mode.RECOVERY || state.mode == Mode.MAINTENANCE
            ? ", database credential " + (state.databasePassword != null ? "present" : lines.length > 1 ? "malformed" : "missing") : "";
        // The raw address only tells changes apart; the line names its kind.
        String summary = state.mode + (state.address == null ? "" : " " + LogDetail.address(state.address)) + database;
        LogDetail.changed("state", "runtime-state", state.mode + "|" + state.address + database, "runtime state: " + summary
            + " (reported \"" + first + "\", " + lines.length + " line(s)"
            + (state.mode == Mode.REMOTE && state.address == null && lines.length >= 2 ? ", remote origin rejected" : "") + ")");
        return state;
    }

    private static String credential(String[] lines, int at) {
        return lines.length > at && lines[at].matches("db-credential=[0-9a-f]{64}") ? lines[at].substring("db-credential=".length()) : null;
    }

    boolean matches(boolean remote, String target) {
        return remote ? mode == Mode.REMOTE && target != null && target.equals(address) : mode == Mode.LOCAL;
    }

    boolean stopComplete(boolean remote, boolean relayUp, int online) {
        return remote ? mode == Mode.STOPPED && !relayUp : online == 0;
    }

    boolean canStop(boolean busy, boolean playActive, int online) {
        return !busy && !playActive && (mode != Mode.STOPPED || online > 0);
    }

    static boolean startEndedDuringStartup(boolean waiting, boolean stopping) {
        return waiting && !stopping;
    }

    /**
     * A start that is still bringing services up is slow, not stuck: each service that comes online gives it the whole window
     * again. A start that brings nothing new up for a window has stopped making progress.
     */
    static long startDeadline(long deadline, long now, int seenOnline, int online, long window) {
        return deadline != 0 && online > seenOnline ? Math.max(deadline, now + window) : deadline;
    }

    /** How long every port must have answered the same way before the state is asked less often (see stateInterval). */
    static final long STEADY_AFTER_MS = 60_000;
    /** How often the state is asked while the ports are steady: each ask runs setup.sh in Termux. */
    static final long STEADY_INTERVAL_MS = 60_000;

    /**
     * How often the runtime state is asked from Termux. {@code interval} while anything is under way ({@code busy}), while
     * the last state and the ports do not agree on a settled server (every port down and stopped, or every port up and
     * local; a start, a recovery, maintenance and the remote relay are none of these), or for {@link #STEADY_AFTER_MS}
     * after the ports last changed. Once settled, the state can only change with the ports, so it is asked every
     * {@link #STEADY_INTERVAL_MS}. {@code portsSince} is when the ports were last seen to change (0: not since the screen
     * showed), on the same clock as {@code now}.
     */
    static long stateInterval(long interval, boolean busy, Mode mode, int online, int ports, long now, long portsSince) {
        boolean settled = online == 0 && mode == Mode.STOPPED || online >= ports && mode == Mode.LOCAL;
        if (busy || !settled || portsSince <= 0 || now < portsSince || now - portsSince < STEADY_AFTER_MS) return interval;
        return Math.max(interval, STEADY_INTERVAL_MS);
    }

    static boolean probeDue(long now, long lastAttempt, boolean pending, long interval) {
        return lastAttempt < 0 || now < lastAttempt || now - lastAttempt >= (pending ? 60_000L : interval);
    }

    /**
     * During a start, the probe that first finds every port answering leaves the runtime state as the one thing to confirm:
     * it is asked for at once, instead of at the next probe half a second or more later. Not while an earlier question waits.
     */
    static boolean confirmAtOnce(boolean starting, int before, int online, int ports, boolean matches, boolean pending) {
        return starting && before < ports && online == ports && !matches && !pending;
    }

    static int playStepAfterVpnFailure(int step) {
        return step == 2 ? 0 : step;
    }

    /**
     * Play step 1 waits for the server start it asked for. When that request never reached Termux (Termux missing,
     * disabled or refusing, or its permission denied) nothing will move it on, so it ends instead of showing "Cancel"
     * for good. A permission dialog still open is not a failure: its answer decides.
     */
    static int playStepAfterStartRequest(int step, boolean sent, boolean awaitingPermission) {
        return step == 1 && !sent && !awaitingPermission ? 0 : step;
    }

    static String origin(String text) {
        try {
            URI uri = new URI(text).parseServerAuthority();
            String host = uri.getHost();
            String path = uri.getRawPath();
            if (!("http".equals(uri.getScheme()) || "https".equals(uri.getScheme()))
                || host == null || uri.getRawUserInfo() != null || !(path.isEmpty() || path.equals("/"))
                || uri.getRawQuery() != null || uri.getRawFragment() != null) return null;
            int port = uri.getPort();
            if (port == 0 || port > 65535 || host.contains("%")) return null;
            if (!uri.getRawAuthority().matches("(?:[A-Za-z0-9.-]+|\\[[0-9A-Fa-f:.]+\\])(?::[0-9]{1,5})?")) return null;
            String origin = uri.toASCIIString();
            return path.equals("/") ? origin.substring(0, origin.length() - 1) : origin;
        } catch (URISyntaxException error) {
            return null;
        }
    }
}
