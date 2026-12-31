package jp.cradle.link;

import java.util.Locale;

final class WhatsNew {
    private static final int MAX_NOTES_LENGTH = 4000;

    private WhatsNew() { }

    static boolean shouldShow(String lastSeenVersion, String currentVersion, boolean packageUpdated) {
        if (currentVersion == null || currentVersion.isEmpty()) return false;
        if (lastSeenVersion == null || lastSeenVersion.isEmpty()) return packageUpdated;
        if (lastSeenVersion.equals(currentVersion)) return false;
        try {
            return UpdateChecker.compare(currentVersion, lastSeenVersion) > 0;
        } catch (IllegalArgumentException ignored) {
            return false;
        }
    }

    static String formatNotes(String rawBody, String version) {
        if (rawBody == null) return null;
        String normalized = rawBody.replace("\r\n", "\n").replace("\r", "\n").trim();
        if (normalized.isEmpty()) return null;
        String placeholder = version == null ? "" : ("Infinite Loop for Android " + version).toLowerCase(Locale.ROOT);
        StringBuilder out = new StringBuilder();
        boolean lastBlank = true;
        for (String rawLine : normalized.split("\n", -1)) {
            String line = rawLine.trim();
            if (line.isEmpty()) {
                if (!lastBlank && out.length() > 0) {
                    out.append("\n");
                    lastBlank = true;
                }
                continue;
            }
            String lower = line.toLowerCase(Locale.ROOT);
            if (lower.startsWith("**full changelog**:") || lower.startsWith("full changelog:")) continue;
            if (!placeholder.isEmpty() && lower.equals(placeholder)) continue;
            line = line.replaceFirst("^#{1,6}\s+", "");
            if (line.startsWith("- ") || line.startsWith("* ")) {
                line = "• " + line.substring(2).trim();
            }
            line = line.replace("**", "").replace("`", "").trim();
            if (line.isEmpty()) continue;
            if (out.length() > 0) out.append("\n");
            out.append(line);
            lastBlank = false;
        }
        String result = out.toString().trim();
        if (result.isEmpty()) return null;
        if (result.length() > MAX_NOTES_LENGTH) {
            return result.substring(0, MAX_NOTES_LENGTH - 1).trim() + "…";
        }
        return result;
    }
}
