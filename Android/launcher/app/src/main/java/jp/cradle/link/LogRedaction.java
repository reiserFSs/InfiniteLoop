package jp.cradle.link;

import java.nio.charset.StandardCharsets;
import java.util.regex.Pattern;
import java.util.regex.Matcher;

final class LogRedaction {
    private static final String REDACTED = "[redacted]";
    private static final Pattern AUTH_HEADER = Pattern.compile(
        "(?im)(\\b(?:authorization|proxy-authorization|cookie|set-cookie)\\b[\"']?[ \\t]*:[ \\t]*)[^\\r\\n]+");
    private static final Pattern URL_CREDENTIAL = Pattern.compile("(?i)(\\b[a-z][a-z0-9+.-]*://)[^\\s/@]+:[^\\s/@]+@");
    private static final Pattern SECRET_FIELD = Pattern.compile(
        "(?i)(\\b(?:[A-Za-z0-9_.-]*token[A-Za-z0-9_.-]*|[A-Za-z0-9_.-]*password[A-Za-z0-9_.-]*|[A-Za-z0-9_.-]*credential[A-Za-z0-9_.-]*|[A-Za-z0-9_.-]*secret[A-Za-z0-9_.-]*|(?:verification|verify|sms|otp|one[-_]?time|auth|authorization|phone|email|security|challenge)[-_]?code|otp|pin(?:[-_]?code)?|tk|jwt|geetestCaptchaOutput|session[-_]?id|api[-_]?key|pwd|user[-_]?id|sdkuser[-_]?id|player[-_]?id|cuid|uid|username|login[-_]?name|player[-_]?name|e-?mail|phone|idcard|realname|device[-_]?(?:id|num)|dev[-_]?id|android[-_]?id|kuroDataDeviceId|jyDid|ssDid|did|uuid|guid|oaid|adid|gaid|idfa|imei|imsi|mac|mac[-_]?address|serial)\\b[\"']?[ \\t]*[:=][ \\t]*)(?:\"[^\"\\r\\n]*\"|'[^'\\r\\n]*'|[^\\s&,;#}\\]]+)");
    private static final Pattern AUTH_CODE = Pattern.compile(
        "(?i)(\\bcode\\b[\"']?[ \\t]*[:=][ \\t]*)(?:\"[^\"\\r\\n]*\"|'[^'\\r\\n]*'|[^\\s&,;#}\\]]+)");
    private static final Pattern BEARER = Pattern.compile("(?i)(\\bbearer[ \\t]+)[^\\r\\n]+");
    private static final Pattern BARE_TOKEN = Pattern.compile("(?i)(\\b(?:[A-Za-z0-9_.-]*token[A-Za-z0-9_.-]*|jwt)\\b[ \\t]+)[^\\r\\n]+");
    private static final Pattern COMPOUND_SECRET = Pattern.compile("(?i)\\b(?:[A-Za-z0-9_.-]*token[A-Za-z0-9_.-]*|[A-Za-z0-9_.-]*password[A-Za-z0-9_.-]*|[A-Za-z0-9_.-]*credential[A-Za-z0-9_.-]*|[A-Za-z0-9_.-]*secret[A-Za-z0-9_.-]*|(?:verification|verify|sms|otp|one[-_]?time|auth|authorization|phone|email|security|challenge)[-_]?code|otp|pin(?:[-_]?code)?|jwt|code)\\b[\"']?[ \\t]*[:=][ \\t]*[\\[{]");
    private static final Pattern XML_SECRET = Pattern.compile("(?i)<(?:[A-Za-z0-9_.:-]*(?:token|password|credential|secret|jwt|otp|pin)[A-Za-z0-9_.:-]*|(?:[A-Za-z0-9_.-]+:)?(?:code|(?:verification|verify|sms|one[-_]?time|auth|authorization|phone|email|security|challenge)[-_]?code))(?:[ \\t][^>]*)?>");
    private static final Pattern LOGCAT_HEADER = Pattern.compile("^\\s*\\d{2}-\\d{2} \\d{2}:\\d{2}:\\d{2}\\.\\d+\\s+(\\d+\\s+\\d+\\s+[VDIWEF]\\s+[^:\\r\\n]+:)");
    private static final Pattern UNICODE_ESCAPE = Pattern.compile("\\\\+u([0-9a-fA-F]{4})");
    private static final Pattern LOG_BOUNDARY = Pattern.compile("^\\s*(?:\\d{2}-\\d{2} \\d{2}:\\d{2}:\\d{2}\\.\\d+\\s+\\d+\\s+\\d+\\s+[VDIWEF]\\s+[^:\\r\\n]+:|\\[\\d{2}:\\d{2}:\\d{2}(?:\\.\\d+)?\\]\\[(?:DEBUG|INFO|WARN|ERROR|TRACE|FATAL)\\])");
    // Launcher log ("2026-12-17 23:34:45.123+0900 +5ms pid=1 [main] #7 tag: ...") and runtime trace
    // ("2026-12-17T23:34:45.123+0900 [guest/topic] ...") records each start a new line of their own.
    private static final Pattern TRACE_RECORD = Pattern.compile(
        "^(?:\\d{4}-\\d{2}-\\d{2} \\d{2}:\\d{2}:\\d{2}\\.\\d{3}[+-]\\d{4} \\+\\d+ms pid=\\d+ \\[|\\d{4}-\\d{2}-\\d{2}T\\d{2}:\\d{2}:\\d{2}\\.\\d{3}[+-]\\d{4} \\[[^\\]/\\s]+/[^\\]\\s]+\\] )");
    static final String LAUNCHER_LOG_MARKER = "\n=== launcher log (newest last) ===\n";
    private static final Pattern MONGO_RECORD = Pattern.compile("^\\s*\\{\\s*\"t\"\\s*:\\s*\\{\\s*\"\\$date\"\\s*:\\s*\"[^\"\\r\\n]+\"\\s*\\}\\s*,\\s*\"s\"\\s*:\\s*\"[A-Z]\"\\s*,.*\\}\\s*$");
    private static final Pattern SETUP_RECORD = Pattern.compile("^(?:phase=(?:Checking network|Installing Ubuntu|Installing system packages|System packages already installed|Reusing Python runtime|Installing Python packages|Dependencies installed|Runtime verified|Starting MongoDB|MongoDB online|Relay online|Starting relay|Starting AscNet|AscNet online|Detecting client Lua bundle|Staging original Lua bundle|Building selected MODs|Installing selected MODs|Runtime rolled back|Preparing Termux|Setup complete) status=(?:running|ok)|Repairing Termux packages|Checking release|Downloading [0-9]+(?:%| MB)|Verifying|Unpacking|Installing)\\s*$");
    private static final Pattern ONLINE_RECORD = Pattern.compile("^\\d{4}-\\d{2}-\\d{2}T\\d{2}:\\d{2}:\\d{2}\\.\\d+Z\\s+(?:TRACE|DEBUG|INFO|WARN|ERROR) ");
    private static final Pattern EMAIL = Pattern.compile("\\b[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\\.[A-Za-z]{2,}\\b");
    private static final Pattern DISPLAY_UID = Pattern.compile("(?i)(\\bUID[ \\t]+)\\d+\\b");
    private static final Pattern PROC_NET_SOCKET = Pattern.compile("\\b(tcp6?) ([0-9A-Fa-f]{32}|[0-9A-Fa-f]{8}):([0-9A-Fa-f]{4})\\b");
    // The online play log is about other people too: who they are and where they connect from stay on this phone.
    private static final Pattern PLAYER_CODE = Pattern.compile("\\b([0-9a-z]{6})[0-9a-z]{45,58}\\b");
    private static final Pattern PLAYER_NAME = Pattern.compile("(\\bname=)\"(?:[^\"\\\\]|\\\\.)*\"");
    private static final Pattern IPV4 = Pattern.compile("(?<![0-9.])(?!127\\.0\\.0\\.1(?![0-9.]))[0-9]{1,3}(?:\\.[0-9]{1,3}){3}(?![0-9.]*[0-9])");
    private static final Pattern IPV6 = Pattern.compile("(?i)(?<![\\w:])(?:(?:[0-9a-f]{1,4}:){7}[0-9a-f]{1,4}|(?:[0-9a-f]{1,4}:){1,7}(?::[0-9a-f]{1,4}){1,7}|(?:[0-9a-f]{1,4}:){1,7}:)(?![\\w:])");
    private static final Pattern ACCOUNT_EVENT = Pattern.compile("(?im)(\\bAccount(?: added| deleted)?:[ \\t]*)[^\\r\\n]+");

    private LogRedaction() { }

    static boolean isRecordBoundary(String line) {
        return isRecordBoundary(line, "");
    }

    static boolean isRecordBoundary(String line, String source) {
        return LOG_BOUNDARY.matcher(line).find() || TRACE_RECORD.matcher(line).find()
            || (source.equals("mongodb.log") && MONGO_RECORD.matcher(line).matches())
            || (isOnlinePlay(source) && ONLINE_RECORD.matcher(line).find())
            || (isSetupSource(source) && SETUP_RECORD.matcher(line).matches());
    }

    private static boolean isOnlinePlay(String source) {
        return source.startsWith("p2p.log");
    }

    private static boolean isSetupSource(String source) {
        return source.equals("update-progress.txt") || source.startsWith("install.log") || source.startsWith("update-")
            || source.startsWith("mod-") || source.startsWith("start-cradle.log") || source.startsWith("maintenance.log");
    }

    /** Redacts the diagnostics part; the launcher log after the marker was redacted line by line when written. */
    static String appText(String input) {
        int marker = input.indexOf(LAUNCHER_LOG_MARKER);
        if (marker < 0) return text(input);
        return text(input.substring(0, marker)) + input.substring(marker);
    }

    static String text(String input) {
        return text(input, "");
    }

    /** Everything the online program says about players: code, name and address. Its timestamps are not addresses. */
    private static String players(String text) {
        String output = PLAYER_NAME.matcher(text).replaceAll("$1" + REDACTED);
        output = PLAYER_CODE.matcher(output).replaceAll("$1…");
        output = IPV4.matcher(output).replaceAll("[address]");
        return IPV6.matcher(output).replaceAll("[address]");
    }

    static String text(String input, String source) {
        if (isOnlinePlay(source)) input = players(input);
        StringBuilder safe = new StringBuilder();
        boolean redactNext = false;
        String sensitiveHeader = null;
        for (String line : input.split("(?<=\\n)|(?<=\\r)(?!\\n)", -1)) {
            String normalized = line.replaceAll("\\\\+([\"'])", "$1");
            Matcher escapes = UNICODE_ESCAPE.matcher(normalized);
            StringBuffer decoded = new StringBuffer();
            while (escapes.find()) escapes.appendReplacement(decoded, Matcher.quoteReplacement(String.valueOf((char) Integer.parseInt(escapes.group(1), 16))));
            escapes.appendTail(decoded);
            normalized = decoded.toString();
            Matcher header = LOGCAT_HEADER.matcher(normalized);
            String headerText = header.find() ? header.group(1) : null;
            if (redactNext && isRecordBoundary(normalized.replaceFirst("[\\r\\n]+$", ""), source) && (headerText == null || !headerText.equals(sensitiveHeader))) {
                redactNext = false;
                sensitiveHeader = null;
            }
            String withoutEnding = normalized.replaceFirst("[\\r\\n]+$", "");
            boolean unfinished = withoutEnding.matches("(?s).*[:=][ \\t]*[\"']?[ \\t]*$")
                && (SECRET_FIELD.matcher(withoutEnding + "sensitive").find()
                    || AUTH_CODE.matcher(withoutEnding + "sensitive_value_123456").find()
                    || AUTH_HEADER.matcher(withoutEnding + "sensitive").find());
            String keyOnly = normalized.replaceFirst("[\\r\\n \\t]+$", "") + ":sensitive";
            for (Pattern pattern : new Pattern[] { SECRET_FIELD, AUTH_CODE, AUTH_HEADER }) {
                Matcher keyMatch = pattern.matcher(keyOnly);
                while (keyMatch.find()) if (keyMatch.end(1) == keyOnly.length() - "sensitive".length()) unfinished = true;
            }
            boolean compound = COMPOUND_SECRET.matcher(normalized).find() || XML_SECRET.matcher(normalized).find();
            boolean sensitive = SECRET_FIELD.matcher(normalized).find() || AUTH_CODE.matcher(normalized).find()
                || AUTH_HEADER.matcher(normalized).find() || BEARER.matcher(normalized).find()
                || BARE_TOKEN.matcher(normalized).find() || URL_CREDENTIAL.matcher(normalized).find()
                || DISPLAY_UID.matcher(normalized).find() || ACCOUNT_EVENT.matcher(normalized).find()
                || EMAIL.matcher(normalized).find() || unfinished || compound;
            if (redactNext || unfinished || compound || (!normalized.equals(line) && sensitive)) {
                safe.append("[redacted sensitive line]");
                if (line.endsWith("\r\n")) safe.append("\r\n");
                else if (line.endsWith("\n")) safe.append('\n');
                else if (line.endsWith("\r")) safe.append('\r');
            } else safe.append(line);
            if (sensitive && headerText != null) sensitiveHeader = headerText;
            redactNext = redactNext || sensitive;
        }
        String output = AUTH_HEADER.matcher(safe.toString()).replaceAll("$1" + REDACTED);
        output = URL_CREDENTIAL.matcher(output).replaceAll("$1" + REDACTED + "@");
        output = SECRET_FIELD.matcher(output).replaceAll("$1" + REDACTED);
        output = AUTH_CODE.matcher(output).replaceAll("$1" + REDACTED);
        output = BEARER.matcher(output).replaceAll("$1" + REDACTED);
        output = BARE_TOKEN.matcher(output).replaceAll("$1" + REDACTED);
        output = DISPLAY_UID.matcher(output).replaceAll("$1" + REDACTED);
        output = ACCOUNT_EVENT.matcher(output).replaceAll("$1" + REDACTED);
        output = EMAIL.matcher(output).replaceAll(REDACTED);
        return socketAddresses(output);
    }

    /** /proc/net/tcp sockets that the runtime notes for a busy port ("tcp 0100007F:1F90"): only their kind and port stay. */
    private static String socketAddresses(String text) {
        Matcher socket = PROC_NET_SOCKET.matcher(text);
        if (!socket.find()) return text;
        StringBuffer described = new StringBuffer();
        do {
            socket.appendReplacement(described, Matcher.quoteReplacement(socket.group(1) + " "
                + LogDetail.procNetAddress(socket.group(2), socket.group(3))));
        } while (socket.find());
        socket.appendTail(described);
        return described.toString();
    }

    static byte[] bytes(byte[] input) {
        return bytes(input, "");
    }

    static byte[] bytes(byte[] input, String source) {
        return text(new String(input, StandardCharsets.UTF_8), source).getBytes(StandardCharsets.UTF_8);
    }
}
