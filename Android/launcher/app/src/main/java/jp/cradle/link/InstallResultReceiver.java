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

public final class InstallResultReceiver extends BroadcastReceiver {
    private static final String CHANNEL = "install";
    static void resumePending(Context context) {
        android.content.SharedPreferences preferences = context.getSharedPreferences("install-session", Context.MODE_PRIVATE);
        int id = preferences.getInt("id", -1);
        if (!preferences.getBoolean("waiting", false) || id < 0) return;
        if (context.getPackageManager().getPackageInstaller().getSessionInfo(id) == null) {
            preferences.edit().clear().apply();
            return;
        }
        String uri = preferences.getString("confirmation", null);
        if (uri == null) return;
        try {
            Intent confirmation = Intent.parseUri(uri, Intent.URI_INTENT_SCHEME);
            PendingIntent pending = PendingIntent.getActivity(context, id, confirmation, PendingIntent.FLAG_NO_CREATE | PendingIntent.FLAG_IMMUTABLE);
            if (pending != null) pending.send();
        } catch (java.net.URISyntaxException | PendingIntent.CanceledException ignored) {
        }
    }

    @Override
    @SuppressWarnings("deprecation")
    public void onReceive(Context context, Intent intent) {
        int status = intent.getIntExtra(PackageInstaller.EXTRA_STATUS, PackageInstaller.STATUS_FAILURE);
        int id = intent.getIntExtra(PackageInstaller.EXTRA_SESSION_ID, -1);
        android.content.SharedPreferences preferences = context.getSharedPreferences("install-session", Context.MODE_PRIVATE);
        if (id < 0 || preferences.getInt("id", -1) != id) return;
        if (status == PackageInstaller.STATUS_PENDING_USER_ACTION) {
            Intent confirm = intent.getParcelableExtra(Intent.EXTRA_INTENT);
            if (confirm == null) return;
            confirm.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK);
            PendingIntent confirmation = PendingIntent.getActivity(context, id, confirm, PendingIntent.FLAG_UPDATE_CURRENT | PendingIntent.FLAG_IMMUTABLE);
            preferences.edit().putBoolean("waiting", true).putString("confirmation", confirm.toUri(Intent.URI_INTENT_SCHEME)).commit();
            if (MainActivity.foreground) {
                context.startActivity(confirm);
            } else {
                notifyUser(context, confirmation);
            }
        } else {
            preferences.edit().clear().apply();
            if (status == PackageInstaller.STATUS_FAILURE_CONFLICT || status == PackageInstaller.STATUS_FAILURE_INCOMPATIBLE) {
                int message = status == PackageInstaller.STATUS_FAILURE_CONFLICT ? R.string.install_conflict : R.string.install_incompatible;
                Toast.makeText(context, message, Toast.LENGTH_LONG).show();
            } else if (status != PackageInstaller.STATUS_SUCCESS && status != PackageInstaller.STATUS_FAILURE_ABORTED) {
                String detail = intent.getStringExtra(PackageInstaller.EXTRA_STATUS_MESSAGE);
                Toast.makeText(context, detail == null ? context.getString(R.string.install_failed) : context.getString(R.string.install_failed_detail, detail), Toast.LENGTH_LONG).show();
            }
        }
    }

    private static void notifyUser(Context context, PendingIntent confirmation) {
        NotificationManager manager = context.getSystemService(NotificationManager.class);
        if (manager == null) return;
        manager.createNotificationChannel(new NotificationChannel(CHANNEL, "Installs", NotificationManager.IMPORTANCE_DEFAULT));
        manager.notify(2, new Notification.Builder(context, CHANNEL)
            .setSmallIcon(android.R.drawable.stat_sys_download_done)
            .setContentTitle("Infinite Loop")
            .setContentText("Tap to finish installing")
            .setContentIntent(confirmation)
            .setAutoCancel(true)
            .build());
    }
}
