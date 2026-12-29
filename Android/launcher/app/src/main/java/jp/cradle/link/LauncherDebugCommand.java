package jp.cradle.link;

import android.content.Intent;
import java.util.Locale;
import java.util.Set;

final class LauncherDebugCommand {
    static final String ACTION = "jp.cradle.link.DEBUG_ACTION";
    static final String EXTRA_CMD = "cmd";
    static final String EXTRA_SCREEN = "screen";
    static final String EXTRA_REGION = "region";
    static final String EXTRA_ORIGIN = "origin";
    static final String EXTRA_INPUT = "input";
    static final String EXTRA_OUTPUT = "output";
    static final String EXTRA_SIGN = "sign";
    static final String EXTRA_ENABLED = "enabled";
    static final String EXTRA_MODE = "mode";
    static final String EXTRA_REPO = "repo";
    static final String EXTRA_NAME = "name";
    static final String EXTRA_LINES = "lines";
    static final String EXTRA_INTERNAL_CMD = "jp.cradle.link.INTERNAL_DEBUG_CMD";

    static final String CMD_STATUS = "status";
    static final String CMD_HEALTH = "health";
    static final String CMD_OPEN = "open";
    static final String CMD_START_SERVER = "start_server";
    static final String CMD_STOP_SERVER = "stop_server";
    static final String CMD_PLAY = "play";
    static final String CMD_CHECK_UPDATES = "check_updates";
    static final String CMD_RELOAD_MODS = "reload_mods";
    static final String CMD_REFRESH_STATE = "refresh_state";
    static final String CMD_LOCAL_PATCH = "local_patch";
    static final String CMD_RESTORE_OFFICIAL = "restore_official";
    static final String CMD_PATCH_APK = "patch_apk";
    static final String CMD_INSPECT_APK = "inspect_apk";
    static final String CMD_EXPORT_GAME_APK = "export_game_apk";
    static final String CMD_LOCAL_SIGNER = "local_signer";
    static final String CMD_SET_ORIGIN = "set_origin";
    static final String CMD_SET_PATCH_MODE = "set_patch_mode";
    static final String CMD_SET_DEBUGGABLE = "set_debuggable";
    static final String CMD_SET_RELAY_TRACE = "set_relay_trace";
    static final String CMD_SET_RELAY_HTTPS = "set_relay_https";
    static final String CMD_SET_UPDATE_REPO = "set_update_repo";
    static final String CMD_TAIL_LOG = "tail_log";
    static final String CMD_DUMP_PREFS = "dump_prefs";
    static final String CMD_RESET_FLAGS = "reset_flags";
    static final String CMD_CLEAR_CACHE = "clear_cache";
    static final String CMD_ABANDON_INSTALL = "abandon_install";
    static final String CMD_DUMP_LOGS = "dump_logs";
    static final String CMD_DISABLE_DEBUG = "disable_debug";

    private static final Set<String> VALID_COMMANDS = Set.of(
        CMD_STATUS, CMD_HEALTH, CMD_OPEN, CMD_START_SERVER, CMD_STOP_SERVER, CMD_PLAY,
        CMD_CHECK_UPDATES, CMD_RELOAD_MODS, CMD_REFRESH_STATE,
        CMD_LOCAL_PATCH, CMD_RESTORE_OFFICIAL, CMD_PATCH_APK, CMD_INSPECT_APK,
        CMD_EXPORT_GAME_APK, CMD_LOCAL_SIGNER,
        CMD_SET_ORIGIN, CMD_SET_PATCH_MODE, CMD_SET_DEBUGGABLE,
        CMD_SET_RELAY_TRACE, CMD_SET_RELAY_HTTPS, CMD_SET_UPDATE_REPO,
        CMD_TAIL_LOG, CMD_DUMP_PREFS, CMD_RESET_FLAGS,
        CMD_CLEAR_CACHE, CMD_ABANDON_INSTALL, CMD_DUMP_LOGS, CMD_DISABLE_DEBUG
    );

    private static final Set<String> VALID_SCREENS = Set.of(
        "MAIN", "SETTINGS", "ACCOUNT", "REGION", "CLIENT_CDN", "CLIENT_CHECK",
        "DISPLAY", "LANGUAGE", "MOD", "DIAG", "EXPORT", "UNINSTALL",
        "UPDATES", "ONLINE", "DEVELOPER"
    );

    private LauncherDebugCommand() { }

    static String normalizeCommand(String raw) {
        if (raw == null) return null;
        String value = raw.trim().toLowerCase(Locale.ROOT);
        return VALID_COMMANDS.contains(value) ? value : null;
    }

    static String normalizeScreen(String raw) {
        if (raw == null) return null;
        String value = raw.trim().toUpperCase(Locale.ROOT);
        return VALID_SCREENS.contains(value) ? value : null;
    }

    static String normalizeRegion(String raw) {
        if (raw == null) return null;
        String value = raw.trim().toUpperCase(Locale.ROOT);
        return "JP".equals(value) || "EN".equals(value) || "KR".equals(value) || "TW".equals(value) || "CN".equals(value)
            ? value : null;
    }

    static String extractInternalCommand(Intent intent) {
        if (intent == null) return null;
        try {
            String cmd = normalizeCommand(intent.getStringExtra(EXTRA_INTERNAL_CMD));
            if (cmd != null) {
                intent.removeExtra(EXTRA_INTERNAL_CMD);
            }
            return cmd;
        } catch (RuntimeException unreadable) {
            return null;
        }
    }

    static String adbHelpText() {
        String base = "adb shell am broadcast -a " + ACTION + " -n jp.cradle.link/.LauncherDebugReceiver --es cmd ";
        return base + "status\n"
            + base + "health\n"
            + base + "open --es screen DEVELOPER\n"
            + base + "start_server\n"
            + base + "stop_server\n"
            + base + "play\n"
            + base + "set_patch_mode --es mode offline|native\n"
            + base + "set_origin --es origin http://127.0.0.1:8080\n"
            + base + "set_relay_trace --ez enabled true\n"
            + base + "set_relay_https --ez enabled true\n"
            + base + "set_update_repo --es repo owner/name\n"
            + base + "local_patch --es region JP\n"
            + base + "inspect_apk --es input /sdcard/game.apk\n"
            + base + "patch_apk --es input /sdcard/in.apk --es output /sdcard/out.apk --ez sign true\n"
            + base + "export_game_apk --es region JP\n"
            + base + "local_signer\n"
            + base + "tail_log --es name relay.log --ei lines 80\n"
            + base + "dump_prefs\n"
            + base + "reset_flags\n"
            + base + "clear_cache";
    }
}
