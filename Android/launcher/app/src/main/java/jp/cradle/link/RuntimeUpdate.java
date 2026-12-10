package jp.cradle.link;

import android.content.Context;
import android.content.SharedPreferences;

import java.io.ByteArrayOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.nio.charset.StandardCharsets;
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

    String serverRevision() {
        return state.getString("serverRevision", "");
    }

    String[] prepare(InputStream script, String repository, String tag, UpdateChecker.ServerBuild server) throws IOException {
        if (!UpdateChecker.validRepository(repository) || UpdateChecker.versionOfTag(tag) == null)
            throw new IOException("Invalid update source");
        ByteArrayOutputStream text = new ByteArrayOutputStream();
        byte[] buffer = new byte[4096];
        for (int count; (count = script.read(buffer)) > 0; ) text.write(buffer, 0, count);
        String id = UUID.randomUUID().toString();
        if (!state.edit().putString("operation", id).putString("serverRevision", server == null ? "" : server.commit)
                .putLong("expires", System.currentTimeMillis() + TIMEOUT_MS).commit()) throw new IOException("Cannot save update state");
        return installArguments(new String(text.toByteArray(), StandardCharsets.UTF_8), repository, tag, id, server);
    }

    static String[] installArguments(String script, String repository, String tag, String id, UpdateChecker.ServerBuild server) {
        if (server == null) return new String[] {"-c", script, "update-runtime", repository, tag, id};
        return new String[] {"-c", script, "update-runtime", repository, tag, id, server.commit, server.sha256};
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
        state.edit().remove("expires").remove("operation").remove("serverRevision").commit();
    }
}
