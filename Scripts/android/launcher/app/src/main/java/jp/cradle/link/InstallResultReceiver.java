package jp.cradle.link;

import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.content.BroadcastReceiver;
import android.content.Context;
import android.content.Intent;
import android.content.pm.PackageInstaller;
import android.widget.Toast;

/**
 * Receives the package installer's result for an app or dependency install. Not exported: only the PendingIntent
 * that {@link AppUpdater} hands the installer can reach it, so no other app can make the launcher start an activity.
 *
 * Android's docs say the confirmation screen may be opened at once only if the user is actively using the app;
 * otherwise guide them back with a notification. So: open it now when this app is on screen, else keep it and post a
 * notification whose tap (or simply reopening the app) shows it.
 */
public final class InstallResultReceiver extends BroadcastReceiver {
    private static final String CHANNEL = "install";
    private static volatile Intent pending;

    /** The confirmation screen that could not be opened while the app was in the background, if any. */
    static Intent takePending() {
        Intent waiting = pending;
        pending = null;
        return waiting;
    }

    @Override
    @SuppressWarnings("deprecation")
    public void onReceive(Context context, Intent intent) {
        int status = intent.getIntExtra(PackageInstaller.EXTRA_STATUS, PackageInstaller.STATUS_FAILURE);
        if (status == PackageInstaller.STATUS_PENDING_USER_ACTION) {
            Intent confirm = intent.getParcelableExtra(Intent.EXTRA_INTENT);
            if (confirm == null) return;
            confirm.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK);
            if (MainActivity.foreground) {
                context.startActivity(confirm);
            } else {
                pending = confirm;
                notifyUser(context);
            }
        } else if (status == PackageInstaller.STATUS_FAILURE_CONFLICT || status == PackageInstaller.STATUS_FAILURE_INCOMPATIBLE) {
            int message = status == PackageInstaller.STATUS_FAILURE_CONFLICT ? R.string.install_conflict : R.string.install_incompatible;
            Toast.makeText(context, message, Toast.LENGTH_LONG).show();
        } else if (status != PackageInstaller.STATUS_SUCCESS && status != PackageInstaller.STATUS_FAILURE_ABORTED) {
            String detail = intent.getStringExtra(PackageInstaller.EXTRA_STATUS_MESSAGE);
            Toast.makeText(context, detail == null ? context.getString(R.string.install_failed) : context.getString(R.string.install_failed_detail, detail), Toast.LENGTH_LONG).show();
        }
    }

    private static void notifyUser(Context context) {
        NotificationManager manager = context.getSystemService(NotificationManager.class);
        if (manager == null) return;
        manager.createNotificationChannel(new NotificationChannel(CHANNEL, "Installs", NotificationManager.IMPORTANCE_DEFAULT));
        Intent open = new Intent(context, MainActivity.class).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK | Intent.FLAG_ACTIVITY_SINGLE_TOP);
        PendingIntent tap = PendingIntent.getActivity(context, 1, open, PendingIntent.FLAG_UPDATE_CURRENT | PendingIntent.FLAG_IMMUTABLE);
        manager.notify(2, new Notification.Builder(context, CHANNEL)
            .setSmallIcon(android.R.drawable.stat_sys_download_done)
            .setContentTitle("Infinite Loop")
            .setContentText("Tap to finish installing")
            .setContentIntent(tap)
            .setAutoCancel(true)
            .build());
    }
}
