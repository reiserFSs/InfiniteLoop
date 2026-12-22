package jp.cradle.link;

import java.net.URI;
import java.net.URISyntaxException;
import java.net.URLEncoder;
import java.text.SimpleDateFormat;
import java.util.Date;
import java.util.Locale;
import java.util.TimeZone;
import java.util.regex.Matcher;
import java.util.regex.Pattern;

/**
 * The rules of the database tool screen that need no Android: which addresses the page may open, the name of a saved
 * file, what a reply from the server means, and the scripts that hand a result to the page. The server serves the tool
 * only on this phone at {@link #ORIGIN}, and only with the token it writes at start-up.
 */
final class DbToolLink {
    static final String ORIGIN = "http://127.0.0.1:8080";
    static final String PAGE = ORIGIN + "/dbtool/";
    static final String EXPORT = PAGE + "api/export";
    static final String IMPORT = PAGE + "api/import";
    /** The server refuses a larger archive; checked here first so a huge wrong file is never sent. */
    static final long MAX_IMPORT_BYTES = 4L << 30;

    static final String PLAYER_EXPORT = PAGE + "api/player/export";
    static final String PLAYER_IMPORT = PAGE + "api/player/import";

    private static final Pattern TOKEN = Pattern.compile("[0-9a-f]{64}");
    private static final Pattern UID = Pattern.compile("[1-9][0-9]{0,17}");
    private static final Pattern ERROR = Pattern.compile("\"error\"\\s*:\\s*\"([A-Za-z0-9-]{1,40})\"");
    private static final Pattern OK = Pattern.compile("\"ok\"\\s*:\\s*true");
    private static final Pattern RESTART = Pattern.compile("\"restartRequired\"\\s*:\\s*true");

    private DbToolLink() { }

    /** What to do with an address the page wants to open. */
    enum Navigation { ALLOW, EXTERNAL, BLOCK }

    /** Why a transfer did not finish; each has one message that says what to do. */
    enum Failure {
        /** The game is connected and would overwrite the change. */
        GAME_ONLINE,
        /** An earlier import is waiting for the server to restart. */
        RESTART_FIRST,
        /** The file is not a database archive. */
        BAD_FILE,
        /** The file is larger than the server takes in one import. */
        TOO_LARGE,
        /** The token no longer matches: the server restarted since the screen opened. */
        REOPEN,
        /** The server has no tool to offer (an older server, or not ready). */
        UNAVAILABLE,
        /** Nothing answered on the port. */
        OFFLINE,
        /** The chosen file could not be read or written. */
        FILE,
        /** Anything else. */
        FAILED,
    }

    static boolean validToken(String token) {
        return token != null && TOKEN.matcher(token).matches();
    }

    /** The page with the token in the fragment, which the browser never sends; the page moves it out of the address at once. */
    static String pageUrl(String token) {
        if (!validToken(token)) throw new IllegalArgumentException("malformed database tool token");
        return PAGE + "#t=" + token;
    }

    /** The page in the launcher's own theme ({@code dark}, {@code light} or {@code asc}), so it looks like the rest of the app. */
    static String pageUrl(String token, String theme) {
        String page = pageUrl(token);
        return "dark".equals(theme) || "light".equals(theme) || "asc".equals(theme) ? page + "&theme=" + theme : page;
    }

    /** Whether {@code url} is part of the tool: plain http to this phone's server, under {@code /dbtool/}, nothing else. */
    static boolean inside(String url) {
        URI uri = parse(url);
        return uri != null && inside(uri);
    }

    static Navigation navigation(String url) {
        URI uri = parse(url);
        if (uri == null) return Navigation.BLOCK;
        if (inside(uri)) return Navigation.ALLOW;
        // A help link may open in the phone's browser; nothing else leaves this screen, and nothing else loads in it.
        if ("https".equalsIgnoreCase(uri.getScheme()) && publicName(uri.getHost()) && uri.getRawUserInfo() == null) {
            return Navigation.EXTERNAL;
        }
        return Navigation.BLOCK;
    }

    /** A site name, not this phone or an address on the local network. */
    private static boolean publicName(String host) {
        if (host == null || host.isEmpty() || host.indexOf('.') < 0) return false;
        String lower = host.toLowerCase(Locale.ROOT);
        if (lower.equals("localhost") || lower.endsWith(".localhost") || lower.endsWith(".local")) return false;
        // An IP address (v4 digits or a bracketed v6) is somebody's machine, not a help page.
        return !lower.matches("[0-9.]+") && !lower.startsWith("[");
    }

    private static URI parse(String url) {
        if (url == null || url.isEmpty() || url.length() > 4096) return null;
        try {
            return new URI(url);
        } catch (URISyntaxException error) {
            return null;
        }
    }

    private static boolean inside(URI uri) {
        if (!"http".equalsIgnoreCase(uri.getScheme()) || uri.getRawUserInfo() != null) return false;
        if (!"127.0.0.1".equals(uri.getHost()) || uri.getPort() != 8080) return false;
        String path = uri.getRawPath();
        if (path == null || !path.startsWith("/dbtool/")) return false;
        String lower = path.toLowerCase(Locale.ROOT);
        return !path.contains("..") && !path.contains("\\") && !lower.contains("%2e") && !lower.contains("%2f") && !lower.contains("%5c");
    }

    /** The name offered for a saved database: {@code cradle-android-YYYYMMDD-HHmmss.ildb}, in the phone's time zone. */
    static String exportName(long millis, TimeZone zone) {
        SimpleDateFormat format = new SimpleDateFormat("yyyyMMdd-HHmmss", Locale.ROOT);
        format.setTimeZone(zone);
        return "cradle-android-" + format.format(new Date(millis)) + ".ildb";
    }

    /** The name offered for one player's saved data: {@code cradle-player-<uid>-YYYYMMDD-HHmmss.ilplayer}. */
    static String playerExportName(String uid, long millis, TimeZone zone) {
        SimpleDateFormat format = new SimpleDateFormat("yyyyMMdd-HHmmss", Locale.ROOT);
        format.setTimeZone(zone);
        return "cradle-player-" + (validUid(uid) ? uid : "data") + "-" + format.format(new Date(millis)) + ".ilplayer";
    }

    static boolean validUid(String uid) {
        return uid != null && UID.matcher(uid).matches();
    }

    /** Where one player's data is read from, or null when the page asked for something that is not a uid. */
    static String playerExportUrl(String uid) {
        return validUid(uid) ? PLAYER_EXPORT + "?uid=" + uid : null;
    }

    /**
     * Where a player file is sent: as a new player ({@code new}, with an optional user name of at most 32 characters) or over
     * an existing player ({@code replace}, with that player's uid). Null for anything else, so the page cannot make the
     * screen send a file elsewhere.
     */
    static String playerImportUrl(String mode, String target, String username) {
        StringBuilder url = new StringBuilder(PLAYER_IMPORT);
        if ("new".equals(mode)) {
            url.append("?mode=new");
            if (username != null && !username.isEmpty()) {
                if (username.length() > 32) return null;
                for (int index = 0; index < username.length(); index++) if (Character.isISOControl(username.charAt(index))) return null;
                try {
                    url.append("&username=").append(URLEncoder.encode(username, "UTF-8"));
                } catch (java.io.UnsupportedEncodingException error) {
                    return null;
                }
            }
            return url.toString();
        }
        if ("replace".equals(mode) && validUid(target)) return url.append("?mode=replace&target=").append(target).toString();
        return null;
    }

    static boolean tooLargeToImport(long size) {
        return size > MAX_IMPORT_BYTES;
    }

    /** The {@code error} code of a JSON reply, or null. */
    static String errorCode(String body) {
        if (body == null) return null;
        Matcher match = ERROR.matcher(body);
        return match.find() ? match.group(1) : null;
    }

    /** Whether an import reply says the data was replaced. */
    static boolean imported(int status, String body) {
        return status == 200 && body != null && OK.matcher(body).find();
    }

    /** Whether the server asks to be restarted before it uses the new data (an import always does). */
    static boolean restartRequired(String body) {
        return body == null || RESTART.matcher(body).find() || !body.contains("\"restartRequired\"");
    }

    /** What a reply other than success means. */
    static Failure failure(int status, String body) {
        String code = errorCode(body);
        if ("game-online".equals(code)) return Failure.GAME_ONLINE;
        if ("restart-required".equals(code)) return Failure.RESTART_FIRST;
        if ("too-large".equals(code) || status == 413) return Failure.TOO_LARGE;
        if ("invalid-archive".equals(code)) return Failure.BAD_FILE;
        if ("forbidden".equals(code) || status == 401 || status == 403) return Failure.REOPEN;
        if ("disabled".equals(code) || status == 404) return Failure.UNAVAILABLE;
        return Failure.FAILED;
    }

    /** A JavaScript string literal holding {@code text}, safe to put anywhere in a script. */
    static String jsString(String text) {
        StringBuilder out = new StringBuilder(text.length() + 16).append('"');
        for (int index = 0; index < text.length(); index++) {
            char c = text.charAt(index);
            switch (c) {
                case '"': out.append("\\\""); break;
                case '\\': out.append("\\\\"); break;
                case '\n': out.append("\\n"); break;
                case '\r': out.append("\\r"); break;
                case '\t': out.append("\\t"); break;
                default:
                    if (c < 0x20 || c == '<' || c == '>' || c == '&' || c == '\'' || c == 0x2028 || c == 0x2029) {
                        out.append(String.format(Locale.ROOT, "\\u%04x", (int) c));
                    } else {
                        out.append(c);
                    }
            }
        }
        return out.append('"').toString();
    }

    /** Hands the server's import reply to the page; evaluates to {@code 1} when the page took it. */
    static String importedScript(String body) {
        return call("cradleImported", body);
    }

    /** Hands the server's reply about one player (saved, brought in, or refused) to the page; evaluates to {@code 1} when taken. */
    static String playerResultScript(String body) {
        return call("cradlePlayerResult", body);
    }

    /** Shows {@code message} on the page; evaluates to {@code 1} when the page took it, so the screen shows it otherwise. */
    static String failedScript(String message) {
        return call("cradleFailed", message);
    }

    /** Whether the value an {@code importedScript}/{@code failedScript} evaluated to says the page handled it. */
    static boolean pageHandled(String value) {
        return "1".equals(value);
    }

    private static String call(String function, String argument) {
        return "(function(){var f=window." + function + ";if(typeof f!=='function')return 0;f(" + jsString(argument) + ");return 1;})()";
    }
}
