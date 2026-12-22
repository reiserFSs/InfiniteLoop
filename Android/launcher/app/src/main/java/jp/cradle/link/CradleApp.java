package jp.cradle.link;

import android.app.Application;
import android.content.pm.ApplicationInfo;
import android.content.pm.PackageInfo;
import android.os.Build;
import android.os.Handler;
import android.os.HandlerThread;
import android.os.SystemClock;

/**
 * Starts the launcher log before anything else runs in the process, so that a crash during start-up, a process started only
 * for a Termux result or the VPN, and every activity are all in the log. Logs a short banner at once, then (off the main
 * thread) why the previous process ended and the full {@link SystemSnapshot}.
 */
public final class CradleApp extends Application {
    @Override
    public void onCreate() {
        super.onCreate();
        LauncherLog.init(this);
        CrashLog.install();
        LauncherLog.event("process", banner());
        HandlerThread thread = new HandlerThread("system-events", android.os.Process.THREAD_PRIORITY_BACKGROUND);
        thread.start();
        Handler handler = new Handler(thread.getLooper());
        try {
            SystemEvents.register(this, handler);
        } catch (RuntimeException error) {
            LauncherLog.event("process", "system events not registered: " + error);
        }
        handler.post(() -> {
            try {
                ExitHistory.logNew(this);
            } catch (RuntimeException error) {
                LauncherLog.event("exit", "earlier exits unavailable: " + error);
            }
            LauncherLog.event("process", SystemSnapshot.text(this));
        });
    }

    private String banner() {
        StringBuilder text = new StringBuilder("=== process start ===");
        text.append(" launcher ").append(SystemSnapshot.safe(() -> {
            PackageInfo info = getPackageManager().getPackageInfo(getPackageName(), 0);
            return info.versionName + " (" + info.getLongVersionCode() + ")";
        }));
        boolean debuggable = (getApplicationInfo().flags & ApplicationInfo.FLAG_DEBUGGABLE) != 0;
        text.append(debuggable ? " debug" : " release")
            .append(", process ").append(SystemSnapshot.safe(Application::getProcessName))
            .append(" pid ").append(android.os.Process.myPid())
            .append(", Android ").append(Build.VERSION.RELEASE).append(" (API ").append(Build.VERSION.SDK_INT).append(")")
            .append(", ").append(Build.MANUFACTURER).append(" ").append(Build.MODEL)
            .append(", started ").append(SystemClock.elapsedRealtime() - android.os.Process.getStartElapsedRealtime())
            .append("ms ago");
        return text.toString();
    }
}
