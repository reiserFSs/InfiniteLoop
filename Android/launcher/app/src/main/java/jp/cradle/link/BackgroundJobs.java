package jp.cradle.link;

import java.util.HashMap;
import java.util.Map;
import java.util.concurrent.Executor;

/**
 * Process-wide downloads that outlive the Activity that started them. Rotation, a theme or language switch and other
 * recreations build a new Activity while the old one's work is still running; the new one finds the job here, shows its
 * real progress and takes its result. One job runs per key at a time, so a second tap never starts the same download
 * over the file the first one is writing. Nothing here survives process death, and nothing then claims to be running.
 */
final class BackgroundJobs {
    interface Work {
        void run(Job job) throws Exception;
    }

    static final class Job {
        final String key;
        final String detail;
        private volatile long done;
        private volatile long total = -1;
        private volatile boolean finished;
        private volatile Throwable error;
        private final long startedAt = LogDetail.now();
        private final LogDetail.Milestones milestones = new LogDetail.Milestones();

        Job(String key, String detail) {
            this.key = key;
            this.detail = detail;
        }

        /** Bytes so far and the full size, -1 when unknown. */
        void progress(long done, long total) {
            this.done = done;
            this.total = total;
            long elapsed = LogDetail.now() - startedAt;
            if (milestones.due(done, total, elapsed)) {
                LogDetail.event("jobs", "job " + key + " (" + detail + ") " + LogDetail.percent(done, total) + ": " + LogDetail.bytes(done)
                    + " of " + LogDetail.bytes(total) + " after " + elapsed + " ms (" + LogDetail.rate(done, elapsed) + ")");
            }
            changed();
        }

        long done() { return done; }
        long total() { return total; }
        boolean finished() { return finished; }
        /** Why the work failed, or null when it succeeded or is still running. */
        Throwable error() { return error; }
    }

    /** Each job on its own thread, which no Activity shuts down. */
    static final Executor THREAD = work -> new Thread(work, "background-job").start();

    private static final Map<String, Job> jobs = new HashMap<>();
    private static volatile Runnable watcher;

    private BackgroundJobs() { }

    /**
     * Runs {@code work} on {@code executor} under {@code key}. Returns null, and runs nothing, while a job with that key
     * is still running. A finished job whose result nobody collected is replaced.
     */
    static Job start(String key, String detail, Work work, Executor executor) {
        Job job;
        synchronized (BackgroundJobs.class) {
            Job previous = jobs.get(key);
            if (previous != null && !previous.finished) {
                LogDetail.event("jobs", "job " + key + " (" + detail + ") refused: " + previous.detail + " is still running, "
                    + LogDetail.bytes(previous.done) + " of " + LogDetail.bytes(previous.total) + " after "
                    + (LogDetail.now() - previous.startedAt) + " ms");
                return null;
            }
            if (previous != null) {
                LogDetail.event("jobs", "job " + key + ": replacing an uncollected finished job (" + previous.detail + ", "
                    + (previous.error == null ? "succeeded" : "failed: " + LogDetail.brief(previous.error)) + ")");
            }
            job = new Job(key, detail);
            jobs.put(key, job);
        }
        LogDetail.event("jobs", "job " + key + " (" + detail + ") started");
        try {
            executor.execute(() -> {
                Throwable failure = null;
                try {
                    work.run(job);
                } catch (Throwable error) {
                    failure = error;
                }
                finish(job, failure);
            });
        } catch (RuntimeException rejected) {
            LogDetail.event("jobs", "job " + key + " could not be started: " + LogDetail.brief(rejected));
            finish(job, rejected);
        }
        return job;
    }

    private static void finish(Job job, Throwable failure) {
        synchronized (BackgroundJobs.class) {
            job.error = failure;
            job.finished = true;
        }
        long elapsed = LogDetail.now() - job.startedAt;
        if (failure == null) {
            LogDetail.event("jobs", "job " + job.key + " (" + job.detail + ") finished in " + elapsed + " ms, " + LogDetail.bytes(job.done)
                + (watcher == null ? "; no screen is watching, the result waits to be collected" : ""));
        } else {
            LogDetail.event("jobs", "job " + job.key + " (" + job.detail + ") failed after " + elapsed + " ms at " + LogDetail.bytes(job.done)
                + " of " + LogDetail.bytes(job.total) + ": " + LogDetail.throwable(failure));
        }
        changed();
    }

    /** The running job of {@code key}, or its finished job not yet collected; null when there is none. */
    static synchronized Job find(String key) {
        return jobs.get(key);
    }

    /** Hands out a finished job's result once: the job is removed, and a later call returns null. */
    static synchronized Job collect(String key) {
        Job job = jobs.get(key);
        if (job == null || !job.finished) return null;
        jobs.remove(key);
        LogDetail.event("jobs", "job " + key + " (" + job.detail + ") collected " + (LogDetail.now() - job.startedAt) + " ms after it started, "
            + (job.error == null ? "success" : "error " + job.error.getClass().getSimpleName()));
        return job;
    }

    /** {@code listener} runs on the worker thread after each progress step and once the job ends. */
    static synchronized void watch(Runnable listener) {
        if (watcher != null && watcher != listener) LogDetail.event("jobs", "job watcher replaced by a new screen");
        watcher = listener;
    }

    /** Stops notifying {@code listener}, unless a newer Activity already replaced it. */
    static synchronized void unwatch(Runnable listener) {
        if (watcher == listener) watcher = null;
    }

    private static void changed() {
        Runnable listener = watcher;
        if (listener != null) listener.run();
    }
}
