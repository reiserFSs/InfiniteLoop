package jp.cradle.link;

import java.util.concurrent.Executor;
import java.util.concurrent.Executors;
import java.util.concurrent.atomic.AtomicBoolean;

/** A slow PackageInstaller Binder request must never hold the UI or queue another copy on every poll. */
final class InstallSessionWork {
    static final Executor THREAD = Executors.newSingleThreadExecutor(r -> new Thread(r, "package-installer"));
    private final Executor executor;
    private final AtomicBoolean running = new AtomicBoolean();

    InstallSessionWork(Executor executor) {
        this.executor = executor;
    }

    boolean start(Runnable work) {
        if (!running.compareAndSet(false, true)) return false;
        try {
            executor.execute(() -> {
                try {
                    work.run();
                } finally {
                    running.set(false);
                }
            });
        } catch (RuntimeException error) {
            running.set(false);
            throw error;
        }
        return true;
    }
}
