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
        switch (lines[0]) {
            case "local": return new RuntimeState(Mode.LOCAL, null, credential(lines, 1));
            case "recovery": return new RuntimeState(Mode.RECOVERY, null, credential(lines, 1));
            case "maintenance": return new RuntimeState(Mode.MAINTENANCE, null, credential(lines, 1));
            case "remote": return new RuntimeState(Mode.REMOTE, lines.length >= 2 ? origin(lines[1]) : null, null);
            default: return new RuntimeState(Mode.STOPPED, null, null);
        }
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

    static boolean startEndedDuringStartup(boolean waiting, boolean stopping) {
        return waiting && !stopping;
    }

    static boolean probeDue(long now, long lastAttempt, boolean pending, long interval) {
        return lastAttempt < 0 || now < lastAttempt || now - lastAttempt >= (pending ? 60_000L : interval);
    }

    static int playStepAfterVpnFailure(int step) {
        return step == 2 ? 0 : step;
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
