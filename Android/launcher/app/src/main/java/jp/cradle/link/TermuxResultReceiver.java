package jp.cradle.link;

import android.app.PendingIntent;
import android.content.BroadcastReceiver;
import android.content.Context;
import android.content.Intent;
import android.content.SharedPreferences;
import android.os.Parcel;
import android.util.Base64;
import java.util.UUID;

public final class TermuxResultReceiver extends BroadcastReceiver {
    private static MainActivity activity;

    static PendingIntent pending(Context context, Intent result) {
        String action = result.getAction();
        String id = UUID.randomUUID().toString();
        SharedPreferences preferences = context.getSharedPreferences("termux-operations", Context.MODE_PRIVATE);
        String replaced = preferences.getString(action, null);
        boolean hadResult = preferences.contains(action + ".result");
        boolean saved = preferences.edit().putString(action, id).remove(action + ".result").commit();
        result.setClass(context, TermuxResultReceiver.class);
        result.setData(android.net.Uri.parse("cradle-result://operation/" + id));
        note(action, "channel", (replaced != null) + "|" + hadResult + "|" + saved, "result channel for " + shortAction(action)
            + " opened as " + id.substring(0, 8)
            + (replaced == null ? "" : ", replacing unanswered " + shortId(replaced)) + (hadResult ? ", dropping an undelivered result" : "")
            + (saved ? "" : " (SAVE FAILED)"));
        return PendingIntent.getBroadcast(context, 0, result, PendingIntent.FLAG_ONE_SHOT | PendingIntent.FLAG_MUTABLE);
    }

    static void clear(Context context, String action) {
        SharedPreferences preferences = context.getSharedPreferences("termux-operations", Context.MODE_PRIVATE);
        String open = preferences.getString(action, null);
        boolean stored = preferences.contains(action + ".result");
        preferences.edit().remove(action).remove(action + ".result").commit();
        if (open != null || stored) {
            LogDetail.event("termux", "result channel for " + shortAction(action) + " cleared (" + (open == null ? "none open" : "was " + shortId(open))
                + (stored ? ", undelivered result dropped" : "") + ")");
        }
    }

    static void attach(MainActivity current) {
        activity = current;
        SharedPreferences preferences = current.getSharedPreferences("termux-operations", Context.MODE_PRIVATE);
        int stored = 0;
        int failed = 0;
        for (String key : preferences.getAll().keySet()) {
            if (!key.endsWith(".result")) continue;
            String encoded = preferences.getString(key, null);
            if (encoded == null) continue;
            stored++;
            Parcel parcel = Parcel.obtain();
            try {
                byte[] bytes = Base64.decode(encoded, Base64.DEFAULT);
                parcel.unmarshall(bytes, 0, bytes.length);
                parcel.setDataPosition(0);
                Intent result = Intent.CREATOR.createFromParcel(parcel);
                LogDetail.event("termux", "delivering a result stored while no screen was open: " + shortAction(key) + " (" + bytes.length + " bytes)");
                deliver(current, result);
            } catch (RuntimeException ignored) {
                failed++;
                LogDetail.event("termux", "stored result " + shortAction(key) + " could not be restored and is dropped: " + LogDetail.brief(ignored));
                preferences.edit().remove(key).apply();
            } finally {
                parcel.recycle();
            }
        }
        if (stored > 0) LogDetail.event("termux", "screen attached: " + stored + " stored result(s), " + failed + " unreadable");
    }

    static void detach(MainActivity current) {
        if (activity == current) activity = null;
    }

    private static void deliver(MainActivity current, Intent intent) {
        String action = intent.getAction();
        SharedPreferences preferences = current.getSharedPreferences("termux-operations", Context.MODE_PRIVATE);
        String id = intent.getData() == null ? null : intent.getData().getLastPathSegment();
        String expected = preferences.getString(action, null);
        if (id == null || !id.equals(expected)) {
            note(action, "stale", "dropped", "stale result for " + shortAction(action) + " dropped: id " + shortId(id)
                + ", expected " + shortId(expected));
            return;
        }
        preferences.edit().remove(action).remove(action + ".result").commit();
        String delivered = summary(intent);
        note(action, "delivery", shape(delivered), "result " + shortAction(action) + " " + shortId(id) + " delivered: " + delivered);
        current.handleTermuxResult(intent);
    }

    /** What Termux reported, without the output itself: exit code, error, and how much stdout and stderr there was. */
    static String summary(Intent intent) {
        android.os.Bundle result = intent.getBundleExtra("result");
        if (result == null) return "no result bundle (extras " + (intent.getExtras() == null ? "none" : intent.getExtras().keySet()) + ")";
        String stdout = result.getString("stdout", "");
        String stderr = result.getString("stderr", "");
        String errmsg = result.getString("errmsg", null);
        if (errmsg != null && errmsg.length() > 300) errmsg = errmsg.substring(0, 300) + "...(" + errmsg.length() + " chars)";
        return "exitCode " + (result.containsKey("exitCode") ? String.valueOf(result.getInt("exitCode", -1)) : "missing")
            + ", err " + (result.containsKey("err") ? String.valueOf(result.getInt("err", 0)) : "missing")
            + (errmsg == null || errmsg.isEmpty() ? "" : ", errmsg " + errmsg)
            + ", stdout " + (stdout == null ? 0 : stdout.length()) + " chars"
            + (result.containsKey("stdout_original_length") ? " (original " + result.getString("stdout_original_length", "?") + ")" : "")
            + ", stderr " + (stderr == null ? 0 : stderr.length()) + " chars"
            + (result.containsKey("stderr_original_length") ? " (original " + result.getString("stderr_original_length", "?") + ")" : "");
    }

    /**
     * Results polled every few seconds (runtime state, update status, download progress) are noted only when their summary
     * changes, with a count of unchanged ones at most every LogDetail.UNCHANGED_SUMMARY_MS; every other result is noted each time.
     */
    private static void note(String action, String stage, String key, String message) {
        if (LogDetail.isPolled(action)) LogDetail.polled("termux", stage + " " + shortAction(action), key, message);
        else LogDetail.event("termux", message);
    }

    /** A summary with its numbers (sizes, ids) blanked, so that only a change in kind counts as a change. */
    private static String shape(String summary) {
        return summary == null ? "null" : summary.replaceAll("[0-9]+", "#");
    }

    private static String shortAction(String action) {
        if (action == null) return "null";
        String name = action.endsWith(".result") ? action.substring(0, action.length() - ".result".length()) : action;
        int dot = name.lastIndexOf('.');
        return dot >= 0 ? name.substring(dot + 1) : name;
    }

    private static String shortId(String id) {
        return id == null ? "none" : id.length() <= 8 ? id : id.substring(0, 8);
    }

    @Override public void onReceive(Context context, Intent intent) {
        LauncherLog.init(context);
        String action = intent.getAction();
        if (action == null || intent.getData() == null) {
            LogDetail.event("termux", "result without " + (action == null ? "action" : "operation id") + " ignored");
            return;
        }
        SharedPreferences preferences = context.getSharedPreferences("termux-operations", Context.MODE_PRIVATE);
        String id = intent.getData().getLastPathSegment();
        String expected = preferences.getString(action, null);
        if (id == null || !id.equals(expected)) {
            String stale = summary(intent);
            note(action, "stale", "ignored " + shape(stale), "stale result for " + shortAction(action) + " ignored: id " + shortId(id)
                + ", expected " + shortId(expected) + "; " + stale);
            return;
        }
        if (activity != null) {
            deliver(activity, intent);
        } else {
            Parcel parcel = Parcel.obtain();
            try {
                intent.writeToParcel(parcel, 0);
                byte[] marshalled = parcel.marshall();
                boolean saved = preferences.edit().putString(action + ".result", Base64.encodeToString(marshalled, Base64.NO_WRAP)).commit();
                String stored = summary(intent);
                note(action, "stored", saved + " " + shape(stored), "result " + shortAction(action) + " " + shortId(id)
                    + " stored for later (no screen open, " + marshalled.length + " bytes" + (saved ? "" : ", SAVE FAILED") + "): " + stored);
            } finally {
                parcel.recycle();
            }
        }
    }
}
