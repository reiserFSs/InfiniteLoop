package jp.cradle.link;

import android.os.Handler;
import android.os.Looper;
import android.os.SystemClock;

import java.util.concurrent.atomic.AtomicLong;

/**
 * Notices when the screen freezes: while the launcher is in the foreground it asks the main thread for a reply every second,
 * and when none comes within {@link #STALL_MS} it logs what the main thread is doing, then how long the freeze lasted. A
 * freeze of five seconds or more is what Android reports as "not responding".
 */
final class MainThreadWatch implements Runnable {
    static final long STALL_MS = 2500;
    private static final long PERIOD_MS = 1000;
    private static final int MAX_REPORTS = 30;
    private static final int MAX_FRAMES = 60;
    private final Handler main = new Handler(Looper.getMainLooper());
    private volatile Thread watcher;
    private int reports;

    synchronized void start() {
        if (watcher != null) return;
        Thread thread = new Thread(this, "main-watch");
        thread.setDaemon(true);
        thread.setPriority(Thread.MIN_PRIORITY);
        watcher = thread;
        thread.start();
    }

    synchronized void stop() {
        Thread thread = watcher;
        watcher = null;
        if (thread != null) thread.interrupt();
    }

    @Override
    public void run() {
        Thread self = Thread.currentThread();
        try {
            while (watcher == self) {
                AtomicLong answered = new AtomicLong();
                long asked = SystemClock.uptimeMillis();
                main.post(() -> answered.set(SystemClock.uptimeMillis()));
                if (!waitFor(answered, asked + STALL_MS)) {
                    reportStall(answered, asked);
                }
                Thread.sleep(PERIOD_MS);
            }
        } catch (InterruptedException stopped) {
            // Stopped when the launcher went to the background.
        } catch (RuntimeException error) {
            LauncherLog.event("watch", "main thread watch stopped: " + error);
        }
    }

    private static boolean waitFor(AtomicLong answered, long until) throws InterruptedException {
        while (answered.get() == 0) {
            if (SystemClock.uptimeMillis() >= until) return false;
            Thread.sleep(100);
        }
        return true;
    }

    private void reportStall(AtomicLong answered, long asked) throws InterruptedException {
        reports++;
        if (reports <= MAX_REPORTS) {
            StackTraceElement[] frames = Looper.getMainLooper().getThread().getStackTrace();
            StringBuilder text = new StringBuilder("main thread has not answered for ").append(STALL_MS)
                .append("ms; ").append(SystemEvents.describeState()).append("; it is at:");
            for (int index = 0; index < Math.min(frames.length, MAX_FRAMES); index++) text.append("\n\tat ").append(frames[index]);
            if (frames.length > MAX_FRAMES) text.append("\n\t... ").append(frames.length - MAX_FRAMES).append(" more");
            LauncherLog.event("watch", text.toString());
        } else if (reports == MAX_REPORTS + 1) {
            LauncherLog.event("watch", "main thread freezes: further reports in this process are only counted");
        }
        // Wait for the end of the freeze, at most a minute, to log how long it lasted.
        boolean ended = waitFor(answered, asked + 60_000);
        if (reports <= MAX_REPORTS) {
            LauncherLog.event("watch", ended ? "main thread answered after " + (answered.get() - asked) + "ms"
                : "main thread still frozen after 60000ms");
        }
    }
}
