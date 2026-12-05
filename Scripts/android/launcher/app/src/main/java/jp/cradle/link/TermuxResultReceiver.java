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
        context.getSharedPreferences("termux-operations", Context.MODE_PRIVATE).edit().putString(action, id).remove(action + ".result").commit();
        result.setClass(context, TermuxResultReceiver.class);
        result.setData(android.net.Uri.parse("cradle-result://operation/" + id));
        return PendingIntent.getBroadcast(context, 0, result, PendingIntent.FLAG_ONE_SHOT | PendingIntent.FLAG_MUTABLE);
    }

    static void clear(Context context, String action) {
        context.getSharedPreferences("termux-operations", Context.MODE_PRIVATE).edit()
            .remove(action).remove(action + ".result").commit();
    }

    static void attach(MainActivity current) {
        activity = current;
        SharedPreferences preferences = current.getSharedPreferences("termux-operations", Context.MODE_PRIVATE);
        for (String key : preferences.getAll().keySet()) {
            if (!key.endsWith(".result")) continue;
            String encoded = preferences.getString(key, null);
            if (encoded == null) continue;
            Parcel parcel = Parcel.obtain();
            try {
                byte[] bytes = Base64.decode(encoded, Base64.DEFAULT);
                parcel.unmarshall(bytes, 0, bytes.length);
                parcel.setDataPosition(0);
                Intent result = Intent.CREATOR.createFromParcel(parcel);
                deliver(current, result);
            } catch (RuntimeException ignored) {
                preferences.edit().remove(key).apply();
            } finally {
                parcel.recycle();
            }
        }
    }

    static void detach(MainActivity current) {
        if (activity == current) activity = null;
    }

    private static void deliver(MainActivity current, Intent intent) {
        String action = intent.getAction();
        SharedPreferences preferences = current.getSharedPreferences("termux-operations", Context.MODE_PRIVATE);
        String id = intent.getData() == null ? null : intent.getData().getLastPathSegment();
        if (id == null || !id.equals(preferences.getString(action, null))) return;
        preferences.edit().remove(action).remove(action + ".result").commit();
        current.handleTermuxResult(intent);
    }

    @Override public void onReceive(Context context, Intent intent) {
        String action = intent.getAction();
        if (action == null || intent.getData() == null) return;
        SharedPreferences preferences = context.getSharedPreferences("termux-operations", Context.MODE_PRIVATE);
        String id = intent.getData().getLastPathSegment();
        if (id == null || !id.equals(preferences.getString(action, null))) return;
        if (activity != null) {
            deliver(activity, intent);
        } else {
            Parcel parcel = Parcel.obtain();
            try {
                intent.writeToParcel(parcel, 0);
                preferences.edit().putString(action + ".result", Base64.encodeToString(parcel.marshall(), Base64.NO_WRAP)).commit();
            } finally {
                parcel.recycle();
            }
        }
    }
}
