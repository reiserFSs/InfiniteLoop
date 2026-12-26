package jp.cradle.link;

/** Maps an internal error code (and the tool's last output line) to the string that tells the user what to do. */
final class ErrorHints {
    private ErrorHints() { }

    /**
     * The resource id of what the user reads for an error. The code and detail themselves never reach the screen: they
     * go to the launcher log and the copied report. A code with no hint of its own gets the generic message.
     */
    static int messageFor(String code, String detail) {
        String text = detail == null ? "" : detail;
        // A lock another task still holds: waiting fixes it, so neither "check your connection" nor "send the logs".
        if (BUSY_CODES.contains(code) && busy(text)) return R.string.err_busy_retry;
        switch (code) {
            case "SERVER_START_TIMEOUT": case "SERVER_STOP_TIMEOUT": return R.string.err_server_timeout;
            case "SERVER_START_FAILED": return serverStart(text);
            case "TERMUX_MISSING": return R.string.err_termux_missing;
            case "TERMUX_DISABLED": return R.string.err_termux_disabled;
            case "TERMUX_PERMISSION":
                // The user just said no in Android's dialog: say once why the app needs it.
                return text.contains(TERMUX_PERMISSION_DENIED) ? R.string.err_termux_permission_denied : R.string.err_termux_permission;
            case "TERMUX_UNSUPPORTED": return R.string.err_termux_unsupported;
            case "TERMUX_SERVICE": case "TERMUX_START_BLOCKED": return R.string.err_termux_blocked;
            case "MOD_SERVER": return R.string.err_mod_server;
            case "MOD_CLIENT": return R.string.err_mod_client;
            case "MOD_STALE": return R.string.err_mod_stale;
            case "MOD_UNFINISHED": return R.string.err_mod_unfinished;
            // The MOD list could not be read: an older server does not know the command, anything else may pass.
            case "MOD_LIST": return ModCatalog.olderRuntime(text) ? R.string.err_mod_needs_update : R.string.err_mod_list;
            // Termux was closed under a MOD change (ModLiveness): "Try again" is the one action, no logs to send.
            case "MOD_INTERRUPTED": return R.string.err_mod_interrupted;
            case "TERMUX_NO_ANSWER": return R.string.err_termux_no_answer;
            case "UPDATE_FAILED": return updateFailed(text);
            case "SERVER_INSTALL_FAILED": {
                // The first install: "the server update failed" would name something the player never started.
                int hint = updateFailed(text);
                return hint == R.string.err_update_failed ? R.string.err_install_failed : hint;
            }
            case "APP_UPDATE": case "DEPENDENCY": return download(text);
            case "RELAY": case "RELAY_DISPATCH":
                if (text.contains("RELAY_REVOKED")) return R.string.err_vpn_revoked;
                // VpnService.Builder.establish() returns null only when this app's VPN consent is gone.
                if (text.contains("RELAY_ESTABLISH")) return R.string.err_vpn_denied;
                return R.string.err_relay;
            case "VPN_DENIED": return R.string.err_vpn_denied;
            case "ACCOUNT_SELECT": return R.string.err_account;
            case "ACCOUNT_ADD": return R.string.err_account_add;
            case "ACCOUNT_DELETE": return R.string.err_account_delete;
            case "ACCOUNT_SYNC": return R.string.err_account_sync;
            case "LAUNCH": return R.string.err_launch;
            case "MOD_APPLY": return modApply(text);
            case "SERVER_DROPPED": return R.string.err_server_dropped;
            case "PUBLIC_ADDRESS": return R.string.public_address_invalid;
            case "INSTALL_FAILED": return InstallFailure.messageFor(InstallFailure.status(text));
            default: return R.string.err_generic;
        }
    }

    /** The one action that fixes an error the user can fix themselves, shown as a button beside the message. */
    enum Fix { NONE, ALLOW_TERMUX, TERMUX_SETTINGS, OPEN_TERMUX, UPGRADE_TERMUX, OPEN_SHIZUKU, STORAGE, VPN_SETTINGS, SETUP, EXPORT_LOGS, TERMUX_BATTERY,
        RESTART_SERVER, MODS, SERVER_ADDRESS, START_SERVER, REPLACE_TERMUX, REPLACE_SHIZUKU, INSTALL_AGAIN, GET_GAME, UPDATE_SERVER }

    static Fix fixFor(String code, String detail) {
        if (code == null) return Fix.NONE;
        if ("INSTALL_FAILED".equals(code)) return InstallFailure.fixFor(detail);
        int hint = messageFor(code, detail);
        if (hint == R.string.err_termux_permission || hint == R.string.err_termux_permission_denied) return Fix.ALLOW_TERMUX;
        if (hint == R.string.err_termux_unsupported) return Fix.REPLACE_TERMUX;
        if (hint == R.string.err_mod_server) return Fix.START_SERVER;
        // The database answers only while the server runs; a restart brings it back, and the list reloads by itself.
        if (hint == R.string.err_account || hint == R.string.err_account_add || hint == R.string.err_account_delete
            || hint == R.string.err_account_sync) return Fix.RESTART_SERVER;
        if (hint == R.string.err_mod_stale || hint == R.string.err_mod_unfinished) return Fix.MODS;
        if (hint == R.string.public_address_invalid) return Fix.SERVER_ADDRESS;
        if (hint == R.string.err_server_dropped) return Fix.TERMUX_BATTERY;
        if (hint == R.string.err_termux_disabled) return Fix.TERMUX_SETTINGS;
        if (hint == R.string.err_termux_blocked) return Fix.OPEN_TERMUX;
        if (hint == R.string.err_termux_packages) return Fix.UPGRADE_TERMUX;
        if (hint == R.string.err_mod_shizuku || hint == R.string.err_mod_shizuku_auth || hint == R.string.err_mod_no_access) return Fix.OPEN_SHIZUKU;
        // Applying again goes on with the check (on the MOD screen its own button does that).
        if (hint == R.string.err_mod_scan_continue) return Fix.MODS;
        if (hint == R.string.err_no_space) return Fix.STORAGE;
        if (hint == R.string.err_termux_missing || hint == R.string.err_run_install) return Fix.SETUP;
        if (hint == R.string.err_vpn_denied || hint == R.string.err_vpn_revoked) return Fix.VPN_SETTINGS;
        if (hint == R.string.err_relay) return Fix.RESTART_SERVER;
        if (hint == R.string.err_mod_client) return Fix.GET_GAME;
        // Installing the server again puts the missing files (or the proxy helper of a newer server) back.
        if (hint == R.string.err_server_files || hint == R.string.err_proxy_needs_update || hint == R.string.err_mod_needs_update)
            return Fix.UPDATE_SERVER;
        if (hint == R.string.err_server_timeout || hint == R.string.err_termux_no_answer || hint == R.string.err_server_start || hint == R.string.err_mod_phase || hint == R.string.err_mod_generic
            || hint == R.string.err_mod_lua_in_package || hint == R.string.err_mod_index_unknown
            || hint == R.string.err_mod_original_id || hint == R.string.err_mod_original_hash
            || hint == R.string.err_update_packages || hint == R.string.err_update_failed || hint == R.string.err_install_failed
            || hint == R.string.err_generic) return Fix.EXPORT_LOGS;
        return Fix.NONE;
    }

    /**
     * The text a long press on an error copies, to paste into a support message: what failed, the whole untruncated
     * cause, and the versions, with credentials redacted. Never more than the error itself.
     */
    static String report(String code, String detail, String appVersion, int api) {
        String cause = display(code, detail);
        StringBuilder text = new StringBuilder("Infinite Loop ").append(appVersion).append(" · Android API ").append(api)
            .append('\n').append(code);
        String phase = phase(detail);
        if (!phase.isEmpty()) text.append(" · phase: ").append(phase);
        if (cause != null && !cause.trim().isEmpty()) text.append('\n').append(cause.trim());
        return LogRedaction.text(text.toString());
    }

    /** What a tap on "Allow" for Termux's command permission does. */
    enum PermissionStep { REQUEST, OPEN_SETTINGS, UNSUPPORTED_TERMUX }

    /**
     * An installed Termux that does not define the permission (an old store build) can never grant it: Android would
     * refuse at once with nothing on screen, and the app's own settings have no such switch. Once Android stops showing
     * its dialog ("Don't ask again"), the tap opens the app's permission settings instead.
     */
    static PermissionStep termuxPermissionStep(boolean termuxInstalled, boolean permissionDefined, boolean askedBefore,
                                               boolean mayAskAgain) {
        if (termuxInstalled && !permissionDefined) return PermissionStep.UNSUPPORTED_TERMUX;
        if (askedBefore && !mayAskAgain) return PermissionStep.OPEN_SETTINGS;
        return PermissionStep.REQUEST;
    }

    /** The detail of a Termux permission the user refused in Android's dialog. */
    static final String TERMUX_PERMISSION_DENIED = "Permission denied in the dialog";

    /**
     * Which error a Termux command that could not be sent is, from what the launcher can see: each has its own fix
     * (install, enable, allow, open Termux). Never a database or server error: nothing reached the server.
     */
    static String termuxSendFailure(boolean installed, boolean disabled, boolean granted) {
        if (!installed) return "TERMUX_MISSING";
        if (disabled) return "TERMUX_DISABLED";
        if (!granted) return "TERMUX_PERMISSION";
        return "TERMUX_SERVICE";
    }

    /** Something the launcher observed that proves an earlier failure is over. */
    enum Recovery { ACCOUNTS_LISTED, SERVICES_READY, SHIZUKU_RUNNING }

    /**
     * Whether the error shown for {@code code} no longer applies once {@code recovery} has happened, so it is taken
     * off the screen instead of staying until the next tap. Only failures the observation actually disproves.
     */
    /**
     * Like {@link #clearedBy(String, Recovery)}, also for a MOD apply that failed only because the server never ran or
     * because Shizuku was stopped or did not allow Termux.
     */
    static boolean clearedBy(String code, String detail, Recovery recovery) {
        if (clearedBy(code, recovery)) return true;
        if (code == null) return false;
        int hint = messageFor(code, detail);
        // Shizuku answered "running" (to Termux, so Termux is allowed in it too): the MOD step it stopped is free again.
        if (recovery == Recovery.SHIZUKU_RUNNING) return hint == R.string.err_mod_shizuku || hint == R.string.err_mod_shizuku_auth;
        return recovery == Recovery.SERVICES_READY && hint == R.string.err_mod_server;
    }

    static boolean clearedBy(String code, Recovery recovery) {
        if (code == null || recovery == null) return false;
        switch (recovery) {
            case ACCOUNTS_LISTED:
                return "ACCOUNT_SYNC".equals(code);
            case SERVICES_READY:
                // Ports that answer do not prove Termux takes commands, nor that a dropped server will not drop again.
                switch (code) {
                    case "SERVER_START_TIMEOUT": case "SERVER_START_FAILED": case "MOD_SERVER":
                        return true;
                    default:
                        return false;
                }
            default:
                return false;
        }
    }

    /**
     * The step a failed MOD apply stopped at, in words the user reads (setup.sh prints English phase names), or 0 for a
     * phase that has no translation: the message then leaves the phase out, and the copied report still names it.
     */
    static int modPhase(String phase) {
        if (phase == null) return 0;
        switch (phase) {
            case "Detecting client Lua bundle": return R.string.mod_phase_detect;
            case "Staging original Lua bundle": return R.string.mod_phase_stage;
            case "Building selected MODs": return R.string.mod_phase_build;
            case "Installing selected MODs": return R.string.mod_phase_install;
            case "Checking Lua original": return R.string.mod_phase_original_check;
            case "Checking saved Lua originals": return R.string.mod_phase_original_cache;
            case "Resolving official CDN for Lua repair": return R.string.mod_phase_cdn_resolve;
            case "Downloading original Lua bundle": return R.string.mod_phase_original_download;
            case "Verifying recovered Lua original": return R.string.mod_phase_original_verify;
            case "Restoring verified Lua original": return R.string.mod_phase_original_restore;
            case "Rechecking repaired Lua bundle": return R.string.mod_phase_original_recheck;
            case "Restoring original Lua bundle": return R.string.mod_phase_restore;
            default: return 0;
        }
    }

    /** The resource id of the text that fills the message's placeholder, or 0 when the message has none. */
    static int messageArgument(String code, String detail) {
        return messageFor(code, detail) == R.string.err_mod_phase ? modPhase(phase(detail)) : 0;
    }

    /** The command that brings Termux's own packages back in step; copied for the user, never typed by them. */
    static final String TERMUX_UPGRADE_COMMAND = "apt update && apt full-upgrade -y";

    /** An app or dependency download: the exception (class and message) decides what the user can do about it. */
    private static int download(String detail) {
        String lower = detail.toLowerCase(java.util.Locale.ROOT);
        if (lower.contains("no space left") || lower.contains("enospc") || lower.contains("free storage is required")) return R.string.err_no_space;
        if (lower.contains("requires an arm64")) return R.string.err_device_abi;
        if (lower.contains("checksum mismatch") || lower.contains("download is not") || lower.contains("unexpected end")
            || lower.contains("eofexception")) return R.string.err_download_corrupt;
        return R.string.err_download;
    }

    /** Why staging the game's own APK files failed, in words the user can act on (OfficialApkInstaller's messages). */
    static int officialApk(String detail) {
        String text = detail == null ? "" : detail;
        String lower = text.toLowerCase(java.util.Locale.ROOT);
        if (lower.contains("no space left") || lower.contains("enospc") || lower.contains("free storage is required"))
            return R.string.err_no_space;
        if (text.contains("official signing certificate") || text.contains("Certificate does not match")) return R.string.official_apk_err_signer;
        if (text.contains("Not an APK")) return R.string.official_apk_err_not_apk;
        if (text.contains("Not the ARM64 build")) return R.string.official_apk_err_abi;
        if (text.contains("Incomplete APK set") || text.contains("split APKs are missing") || text.contains("ARM64 game loader"))
            return R.string.official_apk_err_incomplete;
        if (text.contains("versions do not match")) return R.string.official_apk_err_mixed;
        if (text.contains("Package or split mismatch") || text.contains("Unsupported game package")) return R.string.official_apk_err_package;
        if (text.contains("older than the current")) return R.string.official_apk_err_older;
        if (text.contains("installation is pending")) return R.string.official_apk_err_pending;
        if (text.contains("already patched for local play")) return R.string.local_apk_already;
        return R.string.official_apk_prepare_failed;
    }

    /** "SocketTimeoutException: timeout ← UnknownHostException: github.com": class and message of an exception and its causes. */
    static String describe(Throwable error) {
        StringBuilder text = new StringBuilder();
        java.util.Set<Throwable> seen = java.util.Collections.newSetFromMap(new java.util.IdentityHashMap<>());
        for (Throwable current = error; current != null && seen.add(current) && seen.size() <= 4; current = current.getCause()) {
            if (text.length() > 0) text.append(" ← ");
            text.append(current.getClass().getSimpleName());
            String message = current.getMessage();
            if (message != null && !message.isEmpty() && (current.getCause() == null || !message.equals(current.getCause().toString())))
                text.append(": ").append(message);
        }
        return LogRedaction.text(text.toString());
    }

    /** Why the server stopped while starting, from the last lines setup.sh printed before it ended. */
    private static int serverStart(String detail) {
        String lower = detail.toLowerCase(java.util.Locale.ROOT);
        if (lower.contains("is already in use")) return R.string.err_port_busy;
        if (lower.contains("no space left") || lower.contains("disk quota")) return R.string.err_no_space;
        if (lower.contains("run install first")) return R.string.err_run_install;
        // A retry cannot fix these: the server files are incomplete, or too old for the outbound proxy now saved.
        if (lower.contains("server runtime is incomplete")) return R.string.err_server_files;
        if (lower.contains("update the server before enabling the outbound proxy")) return R.string.err_proxy_needs_update;
        if (lower.contains("invalid public server address")) return R.string.public_address_invalid;
        return R.string.err_server_start;
    }

    /** The codes whose detail is what setup.sh or update-runtime.sh printed, where a held lock means "wait, then retry". */
    private static final java.util.Set<String> BUSY_CODES = new java.util.HashSet<>(java.util.Arrays.asList(
        "UPDATE_FAILED", "SERVER_INSTALL_FAILED", "SERVER_START_FAILED", "MOD_APPLY"));

    /** What the scripts print when another update, start, install or MOD change still holds the lock this one needs. */
    private static final String[] BUSY_MESSAGES = {
        "another runtime update is still active", "another runtime operation is active", "another mod operation is active",
        "another operation is using the runtime files", "the server is running or being installed", "already running."};

    static boolean busy(String detail) {
        if (detail == null) return false;
        String lower = detail.toLowerCase(java.util.Locale.ROOT);
        for (String message : BUSY_MESSAGES) {
            if (lower.contains(message)) return true;
        }
        return false;
    }

    /** The detail of an update that cannot start because the published server build could not be looked up. */
    static final String UPDATE_INFO_UNAVAILABLE = "Server update information unavailable";

    private static int updateFailed(String detail) {
        String lower = detail.toLowerCase(java.util.Locale.ROOT);
        if (lower.contains(UPDATE_INFO_UNAVAILABLE.toLowerCase(java.util.Locale.ROOT))) return R.string.server_update_unavailable;
        if (lower.contains("requires an arm64")) return R.string.err_device_abi;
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
        String lower = detail.toLowerCase(java.util.Locale.ROOT);
        // Check recovery codes before the detector error that caused the recovery.
        if (detail.contains("MOD_CLIENT_VERSION:")) return R.string.err_mod_client_version;
        if (detail.contains("MOD_INDEX_INVALID:")) return R.string.err_mod_index_invalid;
        if (detail.contains("MOD_INDEX_CHANGED:")) return R.string.err_mod_index_changed;
        if (detail.contains("MOD_INDEX_UNADVERTISED:")) return R.string.err_mod_index_unadvertised;
        if (detail.contains("MOD_CDN_CONFIG:")) return R.string.err_mod_cdn_config;
        if (detail.contains("MOD_CDN_DOWNLOAD:")) return R.string.err_mod_cdn_download;
        if (detail.contains("MOD_ORIGINAL_HASH:")) return R.string.err_mod_original_hash;
        if (detail.contains("MOD_ORIGINAL_PUBLISH:")) return R.string.err_mod_original_publish;
        if (detail.contains("MOD_ORIGINAL_ID:")) return R.string.err_mod_original_id;

        // A MOD deleted from Termux's Mods folder after the list was read: the list is read again, so applying again works.
        if (detail.contains("A chosen MOD is no longer on the phone")) return R.string.err_mod_missing;
        // An older server knows only the GM and Lua switches: updating it brings MODs chosen one by one.
        if (detail.contains("Usage: bash setup.sh mod-apply")) return R.string.err_mod_needs_update;
        // The game data is in another copy of the game: another build of the region or an app clone in another Android user
        // (whose folder Shizuku's shell cannot see), or the game of another region.
        if (detail.contains("another copy of the game for this region has its game data")
            || detail.contains("installed in another user or app clone")) return R.string.err_mod_other_copy;
        if (detail.contains("the game of another region has its game data")) return R.string.err_mod_other_region;
        if (detail.contains("game resource index is missing")) return R.string.err_mod_resources_missing;
        // Shizuku's shell was refused the game's folder or files: not a missing download.
        if (detail.contains("cannot be read by Shizuku")) return R.string.err_mod_no_access;
        // The game's index decodes as no format the detector knows (a game update changed it): nothing a download fixes.
        if (detail.contains("format this MOD checker does not know")) return R.string.err_mod_index_unknown;
        // The scan stopped at its time limit (its progress kept) or outlasted the shell: applying again goes on.
        if (detail.contains("checking the game files takes long") || detail.contains("Checking the game files took longer"))
            return R.string.err_mod_scan_continue;
        // Termux in a work profile, second space or app clone: Shizuku's shell sees another shared storage.
        if (detail.contains("Termux runs in the phone's main user")) return R.string.err_mod_main_user;
        // The Lua bundle is only inside the game app (never copied to its data folder): finishing a download cannot help.
        if (detail.contains("Lua bundle is only inside the game app")) return R.string.err_mod_lua_in_package;
        // The game's Lua file is changed without a matching saved original, or several files claim it: the logs say which.
        if (detail.contains("game Lua bundle does not match the game index")
            || detail.contains("more than one game file is the Lua bundle")) return R.string.err_mod_generic;
        // The detector found no Lua bundle in the game folder: its data download is not finished (or still updating).
        if (detail.contains("valid Lua Matrix bundle, found 0") || detail.contains("not in the game index yet")
            || detail.contains("no Lua bundle in the game folder")) return R.string.err_mod_resources_missing;
        // An index still being written, or a game file the install expected and the download has not finished.
        if (detail.contains("finish its data download")) return R.string.err_mod_resources_missing;
        if (detail.contains("Close PGR")) return R.string.err_mod_running;
        // A step from an earlier attempt (one that outlasted its time limit) still runs on the phone: waiting is the fix.
        if (detail.contains("still running on the phone")) return R.string.err_mod_busy;
        if (detail.contains("Run install first") || detail.contains("setup.sh: No such file or directory")) return R.string.err_run_install;
        // The phone is full: staging, building or installing could not write. Freeing space fixes it, a retry does not.
        if (lower.contains("no space left") || lower.contains("enospc") || lower.contains("disk quota")) return R.string.err_no_space;
        // The server's own files are incomplete: its Python environment (made when the server is installed, so starting
        // the server cannot bring it back), the MOD detector or rish. Installing the server again puts them back.
        if (lower.contains("start the server once before applying mods") || lower.contains("server runtime is incomplete")
            || lower.contains("mod detector missing") || lower.contains("rish cannot run") || lower.contains("no module named")
            || lower.contains("modulenotfounderror")) return R.string.err_server_files;
        if (lower.contains("cannot link executable")) return R.string.err_termux_packages;
        if (detail.contains("Termux is not allowed in Shizuku")) return R.string.err_mod_shizuku_auth;
        // rish stops answering when Shizuku stops or hangs under it.
        if (detail.contains("Server is not running") || detail.contains("Shizuku") || lower.contains("rish timed out"))
            return R.string.err_mod_shizuku;
        if (detail.contains("Start Infinite Loop Server and VPN")) return R.string.err_mod_server;
        if (modPhase(phase(detail)) != 0) return R.string.err_mod_phase;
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
