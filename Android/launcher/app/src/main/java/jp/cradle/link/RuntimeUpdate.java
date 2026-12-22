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
        String previous = operation();
        if (!state.edit().putString("operation", id).putString("serverRevision", server == null ? "" : server.commit)
                .putLong("expires", System.currentTimeMillis() + TIMEOUT_MS).commit()) {
            LogDetail.event("state", "runtime update: state could not be saved");
            throw new IOException("Cannot save update state");
        }
        LogDetail.event("state", "runtime update prepared: operation " + id.substring(0, 8) + (previous.isEmpty() ? "" : " (replaces "
            + previous.substring(0, Math.min(8, previous.length())) + ")") + ", " + repository + " " + tag + ", server build "
            + (server == null ? "not published (full archive)" : LogDetail.prefix(server.commit)) + ", script " + text.size()
            + " bytes, expires in " + TIMEOUT_MS / 60_000 + " min");
        return installArguments(new String(text.toByteArray(), StandardCharsets.UTF_8), repository, tag, id, server);
    }

    static String[] installArguments(String script, String repository, String tag, String id, UpdateChecker.ServerBuild server) {
        if (server == null) return new String[] {"-c", script, "update-runtime", repository, tag, id};
        return new String[] {"-c", script, "update-runtime", repository, tag, id, server.commit, server.sha256};
    }

    String[] statusCommand() {
        // A failed update's journal has a second line, the reason it stopped: printed as "reason=..." after the code.
        // While the update runs it also prints the step it is on and the install phases (UpdateStatus), read by Termux
        // from its own files, so progress shows without the launcher being granted the shared Download folder. Phases
        // count only when the install log is newer than the step, so a failed earlier install's log is not shown.
        String script = "cache=\"$HOME/.cache\"; state=\"$cache/infinite-loop-updates/$1\"; "
            + "[ -r \"$state\" ] || exit 0; reason=; "
            + "{ read -r status tick code && { IFS= read -r reason || :; }; } < \"$state\" || exit 0; "
            + "if [ \"$status\" = finished ]; then printf '%s' \"$code\"; [ -z \"$reason\" ] || printf '\\nreason=%s' \"$reason\"; exit 0; fi; "
            + "if flock -n \"$cache/infinite-loop-update-serial.lock\" true && flock -n \"$cache/infinite-loop-runtime.lock\" true && "
            + "[ $(( $(date +%s) - tick )) -gt 10 ]; then printf interrupted; exit 0; fi; "
            + "p=/sdcard/Download/InfiniteLoop/update-progress.txt; l=\"$cache/infinite-loop-logs/install.log\"; "
            + "[ -r \"$p\" ] && printf 'step=%s\\n' \"$(tail -n 1 \"$p\")\"; "
            + "[ -r \"$l\" ] && [ \"$l\" -nt \"$p\" ] && grep -a '^phase=' \"$l\" | tail -n 40; exit 0";
        return new String[] {"-c", script, "update-status", operation()};
    }

    void finish() {
        String id = operation();
        long expires = expires();
        state.edit().remove("expires").remove("operation").remove("serverRevision").commit();
        if (!id.isEmpty()) {
            LogDetail.event("state", "runtime update operation " + id.substring(0, Math.min(8, id.length())) + " finished"
                + (expires != 0 && System.currentTimeMillis() > expires ? " (after its deadline)" : ""));
        }
    }
}
