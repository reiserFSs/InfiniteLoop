package jp.cradle.link;

import android.content.BroadcastReceiver;
import android.content.Context;
import android.content.Intent;
import android.content.pm.PackageInstaller;
import android.widget.Toast;

/**
 * Receives the package installer's result for an app update. Not exported: only the PendingIntent that
 * {@link AppUpdater} hands the installer can reach it, so no other app can make the launcher start an activity.
 */
public final class InstallResultReceiver extends BroadcastReceiver {
    @Override
    @SuppressWarnings("deprecation")
    public void onReceive(Context context, Intent intent) {
        int status = intent.getIntExtra(PackageInstaller.EXTRA_STATUS, PackageInstaller.STATUS_FAILURE);
        if (status == PackageInstaller.STATUS_PENDING_USER_ACTION) {
            Intent confirm = intent.getParcelableExtra(Intent.EXTRA_INTENT);
            if (confirm != null) {
                confirm.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK);
                context.startActivity(confirm);
            }
        } else if (status == PackageInstaller.STATUS_FAILURE_INCOMPATIBLE) {
            Toast.makeText(context, "Update refused: it is signed with a different key than the installed app. "
                + "Uninstall Infinite Loop and install the new APK.", Toast.LENGTH_LONG).show();
        } else if (status != PackageInstaller.STATUS_SUCCESS && status != PackageInstaller.STATUS_FAILURE_ABORTED) {
            String detail = intent.getStringExtra(PackageInstaller.EXTRA_STATUS_MESSAGE);
            Toast.makeText(context, "Update failed" + (detail == null ? "" : ": " + detail), Toast.LENGTH_LONG).show();
        }
    }
}
