package jp.cradle.link;

import android.content.Context;
import android.content.Intent;
import android.content.pm.PackageManager;

final class TermuxCommands {
    static final String PACKAGE = "com.termux";
    static final String PERMISSION = "com.termux.permission.RUN_COMMAND";

    private TermuxCommands() { }

    static String[] status() {
        String status = "root=\"$HOME/.local/share/infinite-loop\"; "
            + "if [ -f \"$root/current/setup.sh\" ]; then "
            + "active=$(realpath \"$root/current\") || exit 1; info=$(bash \"$active/setup.sh\" status --json) || exit 1; "
            + "revision=; if [ -r \"$active/server/server-revision\" ]; then read -r revision < \"$active/server/server-revision\"; fi; "
            + "if [[ $info == '{\"installed\":true,'*'}' && $revision =~ ^[0-9a-f]{40}$ ]]; then "
            + "printf '%s,\"serverRevision\":\"%s\"}\\n' \"${info%\\}}\" \"$revision\"; else printf '%s\\n' \"$info\"; fi; "
            + "elif [ -f \"$root/setup.sh\" ] && command -v proot-distro >/dev/null && "
            + "timeout -k 5 20 proot-distro login infinite-loop -- /bin/bash -c "
            + "'root=$HOME/.local/share/infinite-loop/server; test -s \"$root/AscNet.dll\" && "
            + "test -f \"$root/relay.py\" && test -x \"$root/mongo/usr/bin/mongod\" && "
            + "\"$root/.venv/bin/python\" -c \"import Crypto, UnityPy, mitmproxy\" && "
            + "dotnet --list-runtimes | grep -q Microsoft.AspNetCore.App'; "
            + "then printf '%s' '{\"installed\":true,\"version\":\"legacy\"}'; "
            + "else printf '%s' '{\"installed\":false}'; fi";
        return new String[] {"-c", status};
    }

    static String[] state() {
        return new String[] {"-c", "root=\"$HOME/.local/share/infinite-loop\"; "
            + "if [ -f \"$root/current/setup.sh\" ]; then bash \"$root/current/setup.sh\" runtime-state; "
            + "else printf stopped; fi"};
    }

    static String[] setup(String... args) {
        return command("", args);
    }

    // 前回のオンライン設定を引き継がないよう、オフ時も明示する。
    static String[] start(boolean online, String... args) {
        return start(online, false, false, args);
    }

    static String[] start(boolean online, boolean relayTrace, boolean relayHttps, String... args) {
        StringBuilder env = new StringBuilder();
        env.append("export INFINITE_LOOP_ONLINE=").append(online ? "1; " : "0; ");
        if (relayTrace) env.append("export CRADLE_RELAY_TRACE=1; ");
        if (relayHttps) env.append("export CRADLE_RELAY_HTTPS=1; ");
        return command(env.toString(), args);
    }

    private static String[] command(String before, String... args) {
        String[] command = new String[args.length + 3];
        command[0] = "-c";
        command[1] = before + "root=\"$HOME/.local/share/infinite-loop\"; if [ -f \"$root/current/setup.sh\" ]; "
            + "then exec bash \"$root/current/setup.sh\" \"$@\"; else exec bash \"$root/setup.sh\" \"$@\"; fi";
        command[2] = "infinite-loop";
        System.arraycopy(args, 0, command, 3, args.length);
        return command;
    }

    static boolean run(Context context, String[] args, Intent result) {
        String what = describe(args);
        String action = result == null ? null : result.getAction();
        boolean polled = LogDetail.isPolled(action);
        if (context.checkSelfPermission(PERMISSION) != PackageManager.PERMISSION_GRANTED) {
            note(polled, action, "not granted", "command " + what + " not sent: " + PERMISSION + " is not granted");
            return false;
        }
        Intent command = new Intent("com.termux.RUN_COMMAND");
        command.setClassName(PACKAGE, "com.termux.app.RunCommandService");
        command.putExtra("com.termux.RUN_COMMAND_PATH", "/data/data/com.termux/files/usr/bin/bash");
        command.putExtra("com.termux.RUN_COMMAND_ARGUMENTS", args);
        command.putExtra("com.termux.RUN_COMMAND_BACKGROUND", true);
        if (result != null) command.putExtra("com.termux.RUN_COMMAND_PENDING_INTENT", TermuxResultReceiver.pending(context, result));
        try {
            boolean started = context.startForegroundService(command) != null;
            note(polled, action, started ? "sent" : "no service", "command " + what
                + (result == null ? " (no result wanted)" : " (result to " + action + ")")
                + (started ? " sent to Termux" : " NOT sent: Termux's command service was not found"));
            return started;
        } catch (SecurityException | IllegalStateException error) {
            note(polled, action, "refused " + error.getClass().getName(), "command " + what + " refused by Android: " + LogDetail.brief(error));
            return false;
        }
    }

    /** A command polled every few seconds is noted only when how its sending went changes; any other, every time. */
    private static void note(boolean polled, String action, String outcome, String message) {
        if (polled) LogDetail.polled("termux", "send " + action, outcome, message);
        else LogDetail.event("termux", message);
    }

    /**
     * The command's name for the log, never its values: a setup verb ("setup start, 2 more arguments"), the named script
     * ("update-status") or the length of an inline script.
     */
    static String describe(String[] args) {
        if (args == null || args.length == 0) return "(empty)";
        if (args.length >= 3 && "-c".equals(args[0])) {
            if ("infinite-loop".equals(args[2])) {
                return args.length > 3 ? "setup " + args[3] + (args.length > 4 ? ", " + (args.length - 4) + " more argument(s)" : "") : "setup (no verb)";
            }
            return args[2] + " (script " + args[1].length() + " chars, " + (args.length - 3) + " argument(s))";
        }
        if (args.length >= 2 && args[0].endsWith("setup.sh")) {
            return "setup " + args[1] + (args.length > 2 ? ", " + (args.length - 2) + " more argument(s)" : "");
        }
        if ("-c".equals(args[0]) && args.length > 1) return "inline script (" + args[1].length() + " chars)";
        return "bash with " + args.length + " argument(s)";
    }
}
