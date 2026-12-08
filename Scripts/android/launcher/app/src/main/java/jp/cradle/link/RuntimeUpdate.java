package jp.cradle.link;

import android.content.Context;
import android.content.SharedPreferences;

import java.io.ByteArrayOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.nio.charset.StandardCharsets;
import java.util.Arrays;
import java.util.UUID;

final class RuntimeUpdate {
    enum Phase { IDLE, CHECKING_SERVICES, STOPPING, INSTALLING }

    static final long TIMEOUT_MS = 50 * 60_000L;
    private final SharedPreferences state;

    RuntimeUpdate(Context context) {
        state = context.getSharedPreferences("runtime-update", Context.MODE_PRIVATE);
    }

    long expires() {
        return state.getLong("expires", 0);
    }

    String operation() {
        return state.getString("operation", "");
    }

    String[] prepare(InputStream script, String repository, String tag) throws IOException {
        if (!UpdateChecker.validRepository(repository) || UpdateChecker.versionOfTag(tag) == null)
            throw new IOException("Invalid update source");
        ByteArrayOutputStream text = new ByteArrayOutputStream();
        byte[] buffer = new byte[4096];
        for (int count; (count = script.read(buffer)) > 0; ) text.write(buffer, 0, count);
        String[] args = ModSelection.runtimeUpdateArguments(new String(text.toByteArray(), StandardCharsets.UTF_8), repository, tag);
        String id = UUID.randomUUID().toString();
        args = Arrays.copyOf(args, args.length + 1);
        args[args.length - 1] = id;
        state.edit().putString("operation", id).putLong("expires", System.currentTimeMillis() + TIMEOUT_MS).commit();
        return args;
    }

    String[] statusCommand() {
        String script = "cache=\"$HOME/.cache\"; state=\"$cache/infinite-loop-updates/$1\"; "
            + "[ -r \"$state\" ] || exit 0; read -r status tick code < \"$state\" || exit 0; "
            + "if [ \"$status\" = finished ]; then printf '%s' \"$code\"; "
            + "elif flock -n \"$cache/infinite-loop-update-serial.lock\" true && flock -n \"$cache/infinite-loop-runtime.lock\" true && "
            + "[ $(( $(date +%s) - tick )) -gt 10 ]; then printf interrupted; fi";
        return new String[] {"-c", script, "update-status", operation()};
    }

    void finish() {
        state.edit().remove("expires").remove("operation").commit();
    }
}
