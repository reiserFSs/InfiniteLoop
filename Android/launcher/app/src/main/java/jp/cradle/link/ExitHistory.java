package jp.cradle.link;

import android.app.ActivityManager;
import android.app.ApplicationExitInfo;
import android.content.Context;
import android.content.SharedPreferences;
import android.os.Build;

import java.io.InputStream;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.List;

/**
 * Why the launcher's earlier processes ended, as Android recorded it (Android 11+): killed for memory, swiped away, force
 * stopped, crashed, not responding. A process killed by the system writes no log line of its own, so this is the only
 * evidence of it. Each exit is logged once; the newest logged time is kept in preferences.
 */
final class ExitHistory {
    static final String PREFERENCES = "launcher_log";
    private static final String SEEN = "exitSeen";
    private static final int TRACE_BUDGET = 32 * 1024;
    private static final int TRACE_READ = 512 * 1024;

    private ExitHistory() { }

    static void logNew(Context app) {
        if (Build.VERSION.SDK_INT < 30) {
            LauncherLog.event("exit", "earlier exits: Android records them only from Android 11 on");
            return;
        }
        List<ApplicationExitInfo> exits;
        try {
            exits = app.getSystemService(ActivityManager.class).getHistoricalProcessExitReasons(app.getPackageName(), 0, 10);
        } catch (RuntimeException error) {
            LauncherLog.event("exit", "earlier exits unavailable: " + error);
            return;
        }
        SharedPreferences preferences = app.getSharedPreferences(PREFERENCES, Context.MODE_PRIVATE);
        long seen = preferences.getLong(SEEN, 0);
        List<ApplicationExitInfo> fresh = new ArrayList<>();
        long newest = seen;
        for (ApplicationExitInfo exit : exits) {
            if (exit.getTimestamp() <= seen) continue;
            fresh.add(0, exit);
            newest = Math.max(newest, exit.getTimestamp());
        }
        String reports = String.valueOf(ActivityManager.isLowMemoryKillReportSupported());
        if (fresh.isEmpty()) {
            LauncherLog.event("exit", "no new exit since the last start (" + exits.size() + " on record, lmk reports "
                + reports + ")");
            return;
        }
        LauncherLog.event("exit", fresh.size() + " exit(s) since the last start, oldest first (lmk reports " + reports + ")");
        int[] budget = {TRACE_BUDGET};
        for (ApplicationExitInfo exit : fresh) {
            try {
                LauncherLog.event("exit", describe(exit, budget));
            } catch (RuntimeException error) {
                LauncherLog.event("exit", "could not describe an exit: " + error);
            }
        }
        preferences.edit().putLong(SEEN, newest).apply();
    }

    @android.annotation.TargetApi(30)
    private static String describe(ApplicationExitInfo exit, int[] budget) {
        int reason = exit.getReason();
        long ago = System.currentTimeMillis() - exit.getTimestamp();
        StringBuilder text = new StringBuilder();
        text.append("process ").append(exit.getProcessName()).append(" pid=").append(exit.getPid())
            .append(" ended ").append(SystemSnapshot.time(exit.getTimestamp()))
            .append(" (").append(ago / 1000).append("s ago)")
            .append(" reason=").append(SystemNames.exitReason(reason))
            .append(" status=").append(exit.getStatus())
            .append(" importance=").append(SystemNames.importance(exit.getImportance()))
            .append(" pss=").append(SystemNames.bytes(exit.getPss() * 1024))
            .append(" rss=").append(SystemNames.bytes(exit.getRss() * 1024));
        String hint = SystemNames.exitHint(reason, exit.getStatus());
        if (!hint.isEmpty()) text.append(" -> ").append(hint);
        if (exit.getDescription() != null) text.append("\ndescription: ").append(SystemNames.withoutBlobs(SystemNames.clip(exit.getDescription(), 1024)));
        byte[] summary = exit.getProcessStateSummary();
        if (summary != null && summary.length > 0) {
            text.append("\nlast state: ").append(new String(summary, StandardCharsets.UTF_8));
        }
        if (reason == ApplicationExitInfo.REASON_ANR || reason == ApplicationExitInfo.REASON_CRASH
            || reason == ApplicationExitInfo.REASON_CRASH_NATIVE) {
            text.append('\n').append(trace(exit, reason, budget));
        }
        return text.toString();
    }

    @android.annotation.TargetApi(30)
    private static String trace(ApplicationExitInfo exit, int reason, int[] budget) {
        if (budget[0] <= 256) return "trace: skipped, the trace budget for this start is used up";
        byte[] data = new byte[TRACE_READ];
        int length = 0;
        try (InputStream in = exit.getTraceInputStream()) {
            if (in == null) return "trace: none recorded";
            int read;
            while (length < data.length && (read = in.read(data, length, data.length - length)) > 0) length += read;
        } catch (Exception error) {
            return "trace: unreadable (" + error.getClass().getSimpleName() + ")";
        }
        // Only crash facts are kept: a native record also holds memory contents, registers and log lines, any of which can
        // carry a password or token, and every kept string loses long hex and base64 runs.
        String excerpt;
        int room = Math.min(budget[0], 12 * 1024);
        if (SystemNames.looksBinary(data, length)) {
            excerpt = "trace (" + length + " bytes, binary tombstone; crash facts only):\n" + SystemNames.tombstone(data, length, room);
        } else {
            String trace = new String(data, 0, length, StandardCharsets.UTF_8);
            String head = "trace (" + length + " bytes" + (length == data.length ? ", cut" : "") + "):\n";
            if (reason == ApplicationExitInfo.REASON_ANR) {
                excerpt = head + SystemNames.withoutBlobs(SystemNames.anrExcerpt(trace, 8 * 1024, Math.min(budget[0], 16 * 1024)));
            } else if (reason == ApplicationExitInfo.REASON_CRASH_NATIVE) {
                excerpt = head + SystemNames.nativeTraceLines(trace, room);
            } else {
                excerpt = head + SystemNames.withoutBlobs(SystemNames.clip(trace, room));
            }
        }
        budget[0] -= excerpt.length();
        return excerpt;
    }
}
