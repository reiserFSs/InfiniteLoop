package jp.cradle.link;

import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.content.BroadcastReceiver;
import android.content.Context;
import android.content.Intent;
import android.content.SharedPreferences;
import android.content.pm.PackageInstaller;
import android.os.SystemClock;
import android.widget.Toast;

public final class InstallResultReceiver extends BroadcastReceiver {
    private static final String CHANNEL = "install";
    private static final int NOTIFICATION_ID = NotificationIds.INSTALL_CONFIRM;
    /**
     * The last refused install ({@link InstallFailure#detail}), kept until the launcher shows it in its error area: a
     * toast vanishes, and the launcher may be closed when the installer answers. A new install session clears it.
     */
    static final String FAILURE_KEY = "failure";
    /** {@code elapsedRealtime} when the session was recorded, and when the installer asked for the confirmation. */
    private static final String COMMITTED_KEY = "committed";
    private static final String ASKED_KEY = "asked";
    private static final String REOPENED_KEY = "reopened";

    private static void clearNotification(Context context) {
        NotificationManager manager = context.getSystemService(NotificationManager.class);
        if (manager != null) manager.cancel(NOTIFICATION_ID);
    }

    private static SharedPreferences state(Context context) {
        return context.getSharedPreferences("install-session", Context.MODE_PRIVATE);
    }

    static synchronized boolean recordSession(Context context, int id) {
        boolean saved = state(context).edit().clear().putInt("id", id).putLong(COMMITTED_KEY, SystemClock.elapsedRealtime()).commit();
        LogDetail.event("install", "install session " + id + " recorded as the launcher's pending installation" + (saved ? "" : " (SAVE FAILED)"));
        return saved;
    }

    static synchronized void recordPreparedFailure(Context context, String packageName, String detail) {
        if (!pending(context)) state(context).edit().putString(FAILURE_KEY,
            InstallFailure.detail(InstallFailure.FAILURE, packageName, detail)).apply();
    }

    static boolean clearSession(Context context, int id) {
        return finishSession(context, id, null);
    }

    private static boolean finishSession(Context context, int id, String failure) {
        synchronized (InstallResultReceiver.class) {
            SharedPreferences preferences = state(context);
            int recorded = preferences.getInt("id", -1);
            if (recorded != id) {
                LogDetail.event("install", "install session " + id + " not cleared: the recorded session is " + recorded);
                return false;
            }
            SharedPreferences.Editor edit = preferences.edit().remove("id").remove("waiting").remove("confirmation")
                .remove(COMMITTED_KEY).remove(ASKED_KEY).remove(REOPENED_KEY);
            if (failure != null) edit.putString(FAILURE_KEY, failure);
            edit.apply();
        }
        // No installer/notification IPC while holding the session journal lock.
        if (!pending(context)) clearNotification(context);
        LogDetail.event("install", "install session " + id + " cleared");
        return true;
    }

    static int recordedId(Context context) {
        return state(context).getInt("id", -1);
    }

    /** UI and tap guards read only the journal. An unknown or not-yet-sealed session is still reserved. */
    static boolean pending(Context context) {
        return recordedId(context) >= 0;
    }

    private static synchronized boolean recordConfirmation(Context context, int id, Intent confirmation) {
        SharedPreferences preferences = state(context);
        int recorded = preferences.getInt("id", -1);
        if (recorded != id) {
            LogDetail.event("install", "install session " + id + ": confirmation ignored, the recorded session is " + recorded + " (stale result)");
            return false;
        }
        boolean saved = preferences.edit().putBoolean("waiting", true)
            .putString("confirmation", confirmation.toUri(Intent.URI_INTENT_SCHEME))
            .putLong(ASKED_KEY, SystemClock.elapsedRealtime()).putInt(REOPENED_KEY, 0).commit();
        LogDetail.event("install", "install session " + id + ": confirmation intent saved" + (saved ? "" : " (SAVE FAILED)"));
        return true;
    }

    /**
     * Looks at the recorded install session while the launcher is in front: shows a confirmation the user left without
     * answering again, and abandons a session nobody will finish so the install and update buttons work again (see
     * {@link InstallSessionCheck}). Returns how soon to look again, or -1 when nothing is pending.
     */
    static long resumePending(Context context, int id, PackageInstaller.SessionInfo session, boolean focused) {
        SharedPreferences preferences = state(context);
        // The asynchronous query can return after the installer answered or a newer session was recorded.
        if (preferences.getInt("id", -1) != id) return pending(context) ? InstallSessionCheck.POLL_MS : -1;
        long now = SystemClock.elapsedRealtime();
        boolean waiting = preferences.getBoolean("waiting", false);
        // Recorded by an older version without these times: the deadlines start now.
        if (preferences.getLong(COMMITTED_KEY, 0) <= 0 || (waiting && preferences.getLong(ASKED_KEY, 0) <= 0)) {
            SharedPreferences.Editor arm = preferences.edit();
            if (preferences.getLong(COMMITTED_KEY, 0) <= 0) arm.putLong(COMMITTED_KEY, now);
            if (waiting && preferences.getLong(ASKED_KEY, 0) <= 0) arm.putLong(ASKED_KEY, now);
            arm.apply();
        }
        Intent confirmation = null;
        String uri = preferences.getString("confirmation", null);
        if (uri != null) {
            try {
                confirmation = Intent.parseUri(uri, Intent.URI_INTENT_SCHEME);
            } catch (java.net.URISyntaxException error) {
                LogDetail.event("install", "resume: install session " + id + " saved confirmation cannot be read: " + LogDetail.brief(error));
            }
        }
        boolean sealed = session != null && session.isSealed();
        // The installer's own progress passes 0.8 once the copy is done and it installs (the user already confirmed).
        boolean installing = session != null && session.getProgress() > 0.81f;
        int reopened = preferences.getInt(REOPENED_KEY, 0);
        InstallSessionCheck.Action action = InstallSessionCheck.decide(true, session != null, sealed, installing, waiting,
            confirmation != null, reopened, focused, preferences.getLong(COMMITTED_KEY, now), preferences.getLong(ASKED_KEY, now), now);
        LogDetail.changed("install", "install-resume", id + ":" + action,
            "resume: install session " + id + " " + (session == null ? "gone" : sealed ? "sealed" : "open")
                + ", installing " + installing + ", waiting " + waiting + ", confirmation " + (confirmation != null ? "saved" : "none")
                + ", shown again " + reopened + "x, launcher focused " + focused + " -> " + action);
        switch (action) {
            case CLEAR:
                LogDetail.event("install", "resume: install session " + id + " no longer exists in the installer; clearing it");
                clearSession(context, id);
                return -1;
            case REOPEN:
                // The deadline restarts from this showing: it is the user's turn to answer now.
                preferences.edit().putInt(REOPENED_KEY, reopened + 1).putLong(ASKED_KEY, now).commit();
                try {
                    context.startActivity(confirmation);
                    clearNotification(context);
                    LogDetail.event("install", "resume: install session " + id + " confirmation shown again (" + (reopened + 1) + "x)");
                } catch (RuntimeException error) {
                    LogDetail.event("install", "resume: install session " + id + " confirmation could not be shown: " + LogDetail.brief(error));
                    abandonLater(context, id, session);
                    return InstallSessionCheck.POLL_MS;
                }
                break;
            case ABANDON:
                abandonLater(context, id, session);
                return InstallSessionCheck.POLL_MS;
            default:
                break;
        }
        return InstallSessionCheck.nextCheck(action);
    }

    /** Abandoning also uses Binder; keep the reservation until Android confirms the request. */
    private static void abandonLater(Context context, int id, PackageInstaller.SessionInfo session) {
        Context app = context.getApplicationContext();
        String packageName = session == null ? null : session.getAppPackageName();
        boolean wasInstalling = session != null && session.getProgress() > 0.81f;
        long asked = state(context).getLong(ASKED_KEY, 0);
        int reopened = state(context).getInt(REOPENED_KEY, 0);
        InstallSessionWork.THREAD.execute(() -> {
            if (recordedId(app) != id) return;
            try {
                PackageInstaller installer = app.getPackageManager().getPackageInstaller();
                PackageInstaller.SessionInfo current = installer.getSessionInfo(id);
                if (recordedId(app) != id || state(app).getLong(ASKED_KEY, 0) != asked ||
                        state(app).getInt(REOPENED_KEY, 0) != reopened) return;
                if (current == null) {
                    clearSession(app, id);
                    return;
                }
                // The installer may finally have started installing while the abandonment was queued.
                if (!current.isSealed() || !wasInstalling && current.getProgress() > 0.81f) return;
                installer.abandonSession(id);
            } catch (RuntimeException error) {
                LogDetail.event("install", "install session " + id + " could not be abandoned: " + LogDetail.brief(error));
                return; // A later successful query/result will reconcile the journal; never guess that it is gone.
            }
            if (finishSession(app, id, InstallFailure.detail(InstallFailure.TIMEOUT, packageName,
                    "no answer from the installer; abandoned by the launcher"))) {
                LogDetail.event("install", "install session " + id + " abandoned: no answer from the installer; the install buttons work again");
            }
        });
    }

    /** The name of a {@link PackageInstaller} status code, for the log. */
    static String statusName(int status) {
        switch (status) {
            case -1: return "STATUS_PENDING_USER_ACTION";
            case 0: return "STATUS_SUCCESS";
            case 1: return "STATUS_FAILURE";
            case 2: return "STATUS_FAILURE_BLOCKED";
            case 3: return "STATUS_FAILURE_ABORTED";
            case 4: return "STATUS_FAILURE_INVALID";
            case 5: return "STATUS_FAILURE_CONFLICT";
            case 6: return "STATUS_FAILURE_STORAGE";
            case 7: return "STATUS_FAILURE_INCOMPATIBLE";
            case 8: return "STATUS_FAILURE_TIMEOUT";
            default: return "STATUS_" + status;
        }
    }

    @Override
    @SuppressWarnings("deprecation")
    public void onReceive(Context context, Intent intent) {
        LauncherLog.init(context);
        int status = intent.getIntExtra(PackageInstaller.EXTRA_STATUS, PackageInstaller.STATUS_FAILURE);
        int id = intent.getIntExtra(PackageInstaller.EXTRA_SESSION_ID, -1);
        LogDetail.event("install", "installer result: session " + id + " status " + status + " " + statusName(status)
            + (intent.hasExtra(PackageInstaller.EXTRA_STATUS) ? "" : " (no status extra)")
            + ", package " + intent.getStringExtra(PackageInstaller.EXTRA_PACKAGE_NAME)
            + ", legacy status " + (intent.hasExtra("android.content.pm.extra.LEGACY_STATUS")
                ? String.valueOf(intent.getIntExtra("android.content.pm.extra.LEGACY_STATUS", 0)) : "none")
            + (intent.hasExtra("android.content.pm.extra.OTHER_PACKAGE_NAME")
                ? ", conflicting package " + intent.getStringExtra("android.content.pm.extra.OTHER_PACKAGE_NAME") : "")
            + (intent.hasExtra(PackageInstaller.EXTRA_STORAGE_PATH) ? ", storage path " + intent.getStringExtra(PackageInstaller.EXTRA_STORAGE_PATH) : "")
            + ", message " + intent.getStringExtra(PackageInstaller.EXTRA_STATUS_MESSAGE)
            + ", user-action intent " + (intent.hasExtra(Intent.EXTRA_INTENT) ? "present" : "absent")
            + ", launcher in front " + MainActivity.foreground);
        if (id < 0) {
            LogDetail.event("install", "installer result ignored: no session id");
            return;
        }
        if (status == PackageInstaller.STATUS_PENDING_USER_ACTION) {
            Intent confirm = intent.getParcelableExtra(Intent.EXTRA_INTENT);
            if (confirm == null) {
                LogDetail.event("install", "install session " + id + " needs the user but carries no confirmation intent; nothing to show");
                return;
            }
            confirm.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK);
            PendingIntent confirmation = PendingIntent.getActivity(context, id, confirm, PendingIntent.FLAG_UPDATE_CURRENT | PendingIntent.FLAG_IMMUTABLE);
            if (!recordConfirmation(context, id, confirm)) return;
            if (MainActivity.foreground) {
                LogDetail.event("install", "install session " + id + ": showing the system confirmation now");
                try {
                    context.startActivity(confirm);
                } catch (RuntimeException refused) {
                    // A crash here ended the launcher mid-install (a vendor installer missing, or Android blocking the start
                    // as the launcher left the screen): the notification still takes the user to the same question.
                    LogDetail.event("install", "install session " + id + ": confirmation could not be shown (" + LogDetail.brief(refused)
                        + "); posting a notification instead");
                    notifyUser(context, confirmation);
                }
            } else {
                LogDetail.event("install", "install session " + id + ": launcher in background, posting a notification");
                notifyUser(context, confirmation);
            }
        } else {
            if (!clearSession(context, id)) {
                LogDetail.event("install", "installer result for session " + id + " ignored (stale: not the recorded session)");
                return;
            }
            boolean show = InstallFailure.worthShowing(status);
            LogDetail.event("install", "install session " + id + " ended: " + statusName(status)
                + (status == PackageInstaller.STATUS_SUCCESS ? "" : show ? " (failure kept for the launcher's error area)"
                    : " (the user cancelled or the installer stopped; no message shown)"));
            if (show) {
                String failure = InstallFailure.detail(status, intent.getStringExtra(PackageInstaller.EXTRA_PACKAGE_NAME),
                    intent.getStringExtra(PackageInstaller.EXTRA_STATUS_MESSAGE));
                state(context).edit().putString(FAILURE_KEY, failure).apply();
                // The launcher shows it with its fix button; only a launcher in the background needs a word now.
                if (!MainActivity.foreground) Toast.makeText(context, InstallFailure.messageFor(status), Toast.LENGTH_LONG).show();
            }
        }
    }

    private static void notifyUser(Context context, PendingIntent confirmation) {
        NotificationManager manager = context.getSystemService(NotificationManager.class);
        if (manager == null) {
            LogDetail.event("install", "no notification service: the confirmation waits until the launcher is opened");
            return;
        }
        LogDetail.event("install", "notifications " + (manager.areNotificationsEnabled() ? "enabled" : "DISABLED (the user will not see it)"));
        try {
            manager.createNotificationChannel(new NotificationChannel(CHANNEL, context.getString(R.string.notify_channel_installs), NotificationManager.IMPORTANCE_DEFAULT));
            manager.notify(NOTIFICATION_ID, new Notification.Builder(context, CHANNEL)
                .setSmallIcon(android.R.drawable.stat_sys_download_done)
                .setContentTitle("Infinite Loop")
                .setContentText(context.getString(R.string.notify_install_confirm))
                .setContentIntent(confirmation)
                .setAutoCancel(true)
                .build());
        } catch (RuntimeException refused) {
            // Some vendor builds refuse notifications with an exception instead of dropping them; the launcher shows the
            // confirmation again when it is opened (resume), so nothing is lost.
            LogDetail.event("install", "confirmation notification refused: " + LogDetail.brief(refused));
        }
    }
}
