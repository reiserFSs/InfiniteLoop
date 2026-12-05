package jp.cradle.link;

import java.nio.charset.StandardCharsets;
import java.util.regex.Pattern;

final class LogRedaction {
    private static final String REDACTED = "[redacted]";
    private static final Pattern AUTH_HEADER = Pattern.compile(
        "(?im)(\\b(?:authorization|proxy-authorization|cookie|set-cookie)\\b[\"']?[ \\t]*:[ \\t]*)[^\\r\\n]+");
    private static final Pattern URL_CREDENTIAL = Pattern.compile("(?i)(\\b[a-z][a-z0-9+.-]*://)[^\\s/@]+:[^\\s/@]+@");
    private static final Pattern SECRET_FIELD = Pattern.compile(
        "(?i)(\\b(?:token|access[-_]?token|refresh[-_]?token|session[-_]?id|api[-_]?key|password|pwd|secret|db-credential|user[-_]?id|player[-_]?id|uid|username|player[-_]?name|e-?mail|device[-_]?id)\\b[\"']?[ \\t]*[:=][ \\t]*)(?:\"[^\"\\r\\n]*\"|'[^'\\r\\n]*'|[^\\s&,;#}\\]]+)");
    private static final Pattern EMAIL = Pattern.compile("\\b[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\\.[A-Za-z]{2,}\\b");
    private static final Pattern DISPLAY_UID = Pattern.compile("(?i)(\\bUID[ \\t]+)\\d+\\b");
    private static final Pattern ACCOUNT_EVENT = Pattern.compile("(?im)(\\bAccount(?: added| deleted)?:[ \\t]*)[^\\r\\n]+");

    private LogRedaction() { }

    static String text(String input) {
        String output = AUTH_HEADER.matcher(input).replaceAll("$1" + REDACTED);
        output = URL_CREDENTIAL.matcher(output).replaceAll("$1" + REDACTED + "@");
        output = SECRET_FIELD.matcher(output).replaceAll("$1" + REDACTED);
        output = DISPLAY_UID.matcher(output).replaceAll("$1" + REDACTED);
        output = ACCOUNT_EVENT.matcher(output).replaceAll("$1" + REDACTED);
        return EMAIL.matcher(output).replaceAll(REDACTED);
    }

    static byte[] bytes(byte[] input) {
        return text(new String(input, StandardCharsets.UTF_8)).getBytes(StandardCharsets.UTF_8);
    }
}
