package jp.cradle.link;

import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.content.BroadcastReceiver;
import android.content.Context;
import android.content.Intent;

/**
 * The launcher was replaced by a newer version (its own update, or any other install over it). Android closes the
 * launcher for that and does not open it again, so without a word it just disappears: post one notification whose tap
 * opens the launcher, where PLAY carries on (and updates the server first when it was made for the old version).
 */
public final class AppReplacedReceiver extends BroadcastReceiver {
    /** The installs channel, shared with the "tap to finish installing" notification. */
    private static final String CHANNEL = "install";

    @Override
    public void onReceive(Context context, Intent intent) {
        if (intent == null || !Intent.ACTION_MY_PACKAGE_REPLACED.equals(intent.getAction())) return;
        NotificationManager manager = context.getSystemService(NotificationManager.class);
        if (manager == null) {
            LauncherLog.event("install", "launcher replaced; no notification service, so no \"updated\" notification");
            return;
        }
        Intent open = context.getPackageManager().getLaunchIntentForPackage(context.getPackageName());
        if (open == null) {
            LauncherLog.event("install", "launcher replaced; no launch intent, so no \"updated\" notification");
            return;
        }
        open.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK | Intent.FLAG_ACTIVITY_CLEAR_TOP | Intent.FLAG_ACTIVITY_SINGLE_TOP)
            .putExtra(NotificationIds.EXTRA_FROM_ALERT, true);
        PendingIntent tap = PendingIntent.getActivity(context, NotificationIds.APP_UPDATED, open,
            PendingIntent.FLAG_IMMUTABLE | PendingIntent.FLAG_UPDATE_CURRENT);
        try {
            manager.createNotificationChannel(new NotificationChannel(CHANNEL,
                context.getString(R.string.notify_channel_installs), NotificationManager.IMPORTANCE_DEFAULT));
            manager.notify(NotificationIds.APP_UPDATED, new Notification.Builder(context, CHANNEL)
                .setSmallIcon(android.R.drawable.stat_sys_download_done)
                .setContentTitle("Infinite Loop")
                .setContentText(context.getString(R.string.notify_app_updated))
                .setContentIntent(tap)
                .setAutoCancel(true)
                .build());
            LauncherLog.event("install", "launcher replaced; \"updated, tap to open\" notification posted (notifications "
                + (manager.areNotificationsEnabled() ? "enabled" : "DISABLED: the user will not see it") + ")");
        } catch (RuntimeException refused) {
            LauncherLog.event("install", "launcher replaced; \"updated\" notification refused: " + refused.getClass().getSimpleName());
        }
    }

    /** The launcher is open: the "updated, tap to open" notification has done its job. */
    static void clear(Context context) {
        NotificationManager manager = context.getSystemService(NotificationManager.class);
        if (manager != null) manager.cancel(NotificationIds.APP_UPDATED);
    }
}
