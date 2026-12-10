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
        String[] command = new String[args.length + 3];
        command[0] = "-c";
        command[1] = "root=\"$HOME/.local/share/infinite-loop\"; if [ -f \"$root/current/setup.sh\" ]; "
            + "then exec bash \"$root/current/setup.sh\" \"$@\"; else exec bash \"$root/setup.sh\" \"$@\"; fi";
        command[2] = "infinite-loop";
        System.arraycopy(args, 0, command, 3, args.length);
        return command;
    }

    static boolean run(Context context, String[] args, Intent result) {
        if (context.checkSelfPermission(PERMISSION) != PackageManager.PERMISSION_GRANTED) return false;
        Intent command = new Intent("com.termux.RUN_COMMAND");
        command.setClassName(PACKAGE, "com.termux.app.RunCommandService");
        command.putExtra("com.termux.RUN_COMMAND_PATH", "/data/data/com.termux/files/usr/bin/bash");
        command.putExtra("com.termux.RUN_COMMAND_ARGUMENTS", args);
        command.putExtra("com.termux.RUN_COMMAND_BACKGROUND", true);
        if (result != null) command.putExtra("com.termux.RUN_COMMAND_PENDING_INTENT", TermuxResultReceiver.pending(context, result));
        try {
            return context.startForegroundService(command) != null;
        } catch (SecurityException | IllegalStateException error) {
            return false;
        }
    }
}
