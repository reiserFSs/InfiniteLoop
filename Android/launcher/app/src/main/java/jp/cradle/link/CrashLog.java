package jp.cradle.link;

import android.os.Looper;
import android.os.SystemClock;

import java.util.concurrent.atomic.AtomicBoolean;

/**
 * Writes an uncaught exception, with its causes and the app's state, to the launcher log before Android ends the process,
 * then hands it to the handler that was there before (which shows the system's crash dialog and kills the process).
 */
final class CrashLog implements Thread.UncaughtExceptionHandler {
    private static final int MAX_FRAMES = 200;
    private final Thread.UncaughtExceptionHandler previous;
    private final AtomicBoolean handling = new AtomicBoolean();

    private CrashLog(Thread.UncaughtExceptionHandler previous) {
        this.previous = previous;
    }

    static void install() {
        Thread.UncaughtExceptionHandler current = Thread.getDefaultUncaughtExceptionHandler();
        if (current instanceof CrashLog) return;
        Thread.setDefaultUncaughtExceptionHandler(new CrashLog(current));
    }

    @Override
    public void uncaughtException(Thread thread, Throwable error) {
        try {
            // A second crash while this one is being written (from another thread, or from the logging itself) is only passed on.
            if (handling.compareAndSet(false, true)) {
                boolean main = thread == Looper.getMainLooper().getThread();
                LauncherLog.event("crash", "uncaught exception in thread \"" + thread.getName() + "\" (" + (main ? "main" : "background")
                    + ", priority " + thread.getPriority() + (thread.isDaemon() ? ", daemon" : "") + ")\n"
                    + SystemNames.throwable(error, MAX_FRAMES));
                LauncherLog.event("crash", state());
                SystemEvents.summary("crash " + error.getClass().getSimpleName() + " in " + thread.getName());
                LauncherLog.flush(1500);
            }
        } catch (Throwable ignored) {
            // The previous handler must still run.
        } finally {
            if (previous != null) {
                previous.uncaughtException(thread, error);
            } else {
                android.os.Process.killProcess(android.os.Process.myPid());
                System.exit(10);
            }
        }
    }

    private static String state() {
        Runtime runtime = Runtime.getRuntime();
        return "state at crash: process age " + (SystemClock.elapsedRealtime() - android.os.Process.getStartElapsedRealtime())
            + "ms, " + SystemEvents.describeState()
            + ", heap " + SystemNames.bytes(runtime.totalMemory() - runtime.freeMemory()) + "/" + SystemNames.bytes(runtime.maxMemory())
            + ", threads " + Thread.activeCount();
    }
}
