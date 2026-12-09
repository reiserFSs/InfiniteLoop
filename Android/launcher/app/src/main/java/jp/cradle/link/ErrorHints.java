package jp.cradle.link;

/** Maps an internal error code (and the tool's last output line) to the string that tells the user what to do. */
final class ErrorHints {
    private ErrorHints() { }

    /** The resource id of the explanation, or 0 when the error is only shown as code and detail. */
    static int messageFor(String code, String detail) {
        String text = detail == null ? "" : detail;
        switch (code) {
            case "SERVER_START_TIMEOUT": case "SERVER_STOP_TIMEOUT": return R.string.err_server_timeout;
            case "TERMUX_MISSING": return R.string.err_termux_missing;
            case "TERMUX_DISABLED": return R.string.err_termux_disabled;
            case "TERMUX_PERMISSION": return R.string.err_termux_permission;
            case "TERMUX_SERVICE": case "TERMUX_START_BLOCKED": return R.string.err_termux_blocked;
            case "MOD_SERVER": return R.string.err_mod_server;
            case "MOD_CLIENT": return R.string.err_mod_client;
            case "UPDATE_FAILED": return updateFailed(text);
            case "APP_UPDATE": case "DEPENDENCY": return R.string.err_download;
            case "RELAY": case "RELAY_DISPATCH": return R.string.err_relay;
            case "ACCOUNT_SELECT": return R.string.err_account;
            case "ACCOUNT_ADD": return R.string.err_account_add;
            case "ACCOUNT_DELETE": return R.string.err_account_delete;
            case "ACCOUNT_SYNC": return R.string.err_account_sync;
            case "LAUNCH": return R.string.err_launch;
            case "MOD_APPLY": return modApply(text);
            default: return 0;
        }
    }

    private static int updateFailed(String detail) {
        String lower = detail.toLowerCase(java.util.Locale.ROOT);
        if (lower.contains("cannot link executable") || lower.contains("curl does not work")) return R.string.err_termux_packages;
        if (lower.contains("error: 404")) return R.string.err_update_missing;
        if (lower.contains("checksum") || lower.contains("incomplete") || lower.contains("unexpected end")) return R.string.err_update_corrupt;
        if (lower.contains("no space left") || lower.contains("disk quota")) return R.string.err_no_space;
        if (lower.contains("network check failed") || lower.contains("curl:") || lower.contains("could not resolve") || lower.contains("failed to connect")
            || lower.contains("failed to fetch")) return R.string.err_update_network;
        if (lower.contains("package unavailable") || lower.contains("package missing") || lower.contains("unable to locate package")
            || lower.contains("dpkg") || lower.contains("apt-get") || lower.contains("offline package set")
            || lower.contains("bundled python packages") || lower.contains("package is missing from the release")) return R.string.err_update_packages;
        if (lower.contains("run install first")) return R.string.err_run_install;
        return R.string.err_update_failed;
    }

    private static int modApply(String detail) {
        if (detail.contains("Close PGR")) return R.string.err_mod_running;
        if (detail.contains("Run install first")) return R.string.err_run_install;
        if (detail.contains("Termux is not allowed in Shizuku")) return R.string.err_mod_shizuku_auth;
        if (detail.contains("Server is not running") || detail.contains("Shizuku")) return R.string.err_mod_shizuku;
        if (detail.contains("Start Infinite Loop Server and VPN") || detail.contains("Start the server once")) return R.string.err_mod_server;
        if (!phase(detail).isEmpty()) return R.string.err_mod_phase;
        return R.string.err_mod_generic;
    }

    /**
     * What to show beside the explanation. A failed setup.sh always ends with a "phase=... status=failed" line, which says
     * where it stopped but not why; the reason is the last line before it (or the "error" of a JSON line modctl printed).
     */
    static String display(String code, String detail) {
        if (detail == null || !"MOD_APPLY".equals(code)) return detail;
        String cause = "";
        for (String line : detail.split("\\r?\\n")) {
            String text = line.trim();
            if (text.isEmpty() || text.startsWith("phase=")) continue;
            java.util.regex.Matcher json = ERROR_FIELD.matcher(text);
            cause = json.find() ? json.group(1).replace("\\\"", "\"") : text;
        }
        if (cause.isEmpty()) return detail;
        String phase = phase(detail);
        return phase.isEmpty() ? cause : cause + " (" + phase + ")";
    }

    private static final java.util.regex.Pattern ERROR_FIELD =
        java.util.regex.Pattern.compile("^\\{.*\"error\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");

    /** The phase named in the last "phase=... status=failed ..." line of the output, or empty. */
    static String phase(String detail) {
        if (detail == null) return "";
        String[] lines = detail.split("\\r?\\n");
        for (int index = lines.length - 1; index >= 0; index--) {
            String line = lines[index].trim();
            int end = line.indexOf(" status=failed");
            if (line.startsWith("phase=") && end > 0) return line.substring("phase=".length(), end);
        }
        return "";
    }
}
