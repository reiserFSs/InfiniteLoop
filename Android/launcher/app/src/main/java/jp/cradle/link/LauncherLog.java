package jp.cradle.link;

import android.content.Context;

import java.io.File;
import java.io.FileOutputStream;
import java.io.IOException;
import java.io.RandomAccessFile;
import java.nio.charset.StandardCharsets;
import java.text.SimpleDateFormat;
import java.util.ArrayDeque;
import java.util.Date;
import java.util.Locale;
import java.util.concurrent.ConcurrentLinkedQueue;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicBoolean;
import java.util.concurrent.atomic.AtomicInteger;
import java.util.concurrent.atomic.AtomicLong;

/**
 * The launcher's own log, kept on disk so that it survives the process: before it, everything the launcher noted lived in
 * memory and was gone after Android killed the app, which is exactly when a log is needed. Every line is redacted before it is
 * written, and the files rotate, so the log never holds more than {@link #FILES} times {@link #FILE_LIMIT} bytes.
 *
 * <p>{@link #event} never waits for the disk, and does not build the line either: it hands what was noted to a lock-free
 * queue, and the one background thread that writes it out redacts and formats it (about 0.2 ms of regular expressions per
 * line, which used to run on the caller's thread, mostly the UI's).
 * Only that thread and {@link #read} take the file lock. Lines noted before {@link #init} wait in memory (at most
 * {@link #EARLY_LIMIT}) and are written once the folder is known. When the disk falls far behind, the oldest waiting lines
 * are dropped and the log says how many.
 */
final class LauncherLog {
    static final long FILE_LIMIT = 1 << 20;
    static final int FILES = 4;
    static final String NAME = "launcher.log";
    static final int PENDING_LIMIT = 5000;
    private static final int EARLY_LIMIT = 500;
    private static final int BATCH_CHARS = 64 * 1024;
    /** Held only while the early buffer is used or handed over; never during I/O. */
    private static final Object EARLY_LOCK = new Object();
    /** Held by the writer thread and by readers of the files; never by {@link #event}. */
    private static final Object FILE_LOCK = new Object();
    private static final ArrayDeque<Object> early = new ArrayDeque<>();
    /** One date format per thread (SimpleDateFormat is not thread-safe); in practice only the writer's is used. */
    private static final ThreadLocal<SimpleDateFormat> DATE = ThreadLocal.withInitial(
        () -> new SimpleDateFormat("yyyy-MM-dd HH:mm:ss.SSSZ", Locale.ROOT));
    private static final LineQueue pending = new LineQueue(PENDING_LIMIT);
    private static final AtomicBoolean drainScheduled = new AtomicBoolean();
    private static final AtomicLong sequence = new AtomicLong();
    private static final ExecutorService writer = Executors.newSingleThreadExecutor(task -> {
        Thread thread = new Thread(task, "launcher-log");
        thread.setDaemon(true);
        return thread;
    });
    private static volatile File folder;

    private LauncherLog() { }

    static void init(Context context) {
        init(new File(context.getApplicationContext().getFilesDir(), "logs"));
    }

    static void init(File logs) {
        synchronized (EARLY_LOCK) {
            if (folder != null) return;
            while (!early.isEmpty()) pending.offer(early.removeFirst());
            folder = logs;
        }
        scheduleDrain();
    }

    /** Notes one event. tag says where it comes from (app, termux, vpn, net...), message what happened. */
    static void event(String tag, String message) {
        Entry line = new Entry(System.currentTimeMillis(), android.os.SystemClock.elapsedRealtime(), android.os.Process.myPid(),
            Thread.currentThread().getName(), sequence.incrementAndGet(), tag, message);
        if (folder == null) {
            synchronized (EARLY_LOCK) {
                if (folder == null) {
                    if (early.size() >= EARLY_LIMIT) early.removeFirst();
                    early.addLast(line);
                    return;
                }
            }
        }
        pending.offer(line);
        scheduleDrain();
    }

    /** Builds one log line: local time with milliseconds and zone, time since boot, process, thread, sequence and tag. */
    static String line(Date now, long sinceBoot, int pid, String thread, String tag, String message) {
        return format(now, sinceBoot, pid, thread, sequence.incrementAndGet(), tag, message);
    }

    private static String format(Date now, long sinceBoot, int pid, String thread, long number, String tag, String message) {
        String text = LogRedaction.text(message == null ? "null" : message);
        // A message of several lines stays one entry: the continuation lines are indented under it.
        text = text.replace("\r\n", "\n").replace("\r", "\n").replace("\n", "\n    ");
        return DATE.get().format(now)
            + " +" + sinceBoot + "ms pid=" + pid + " [" + thread + "] #" + number + " " + tag + ": " + text + "\n";
    }

    /**
     * One event as it was noted, with its time, process, thread and number taken at once: its line (see {@link #line}) is
     * built by {@link #toString}, which the writer thread calls when it takes the entry from the queue.
     */
    static final class Entry {
        private final long wallMillis;
        private final long sinceBoot;
        private final int pid;
        private final String thread;
        private final long number;
        private final String tag;
        private final String message;

        Entry(long wallMillis, long sinceBoot, int pid, String thread, long number, String tag, String message) {
            this.wallMillis = wallMillis;
            this.sinceBoot = sinceBoot;
            this.pid = pid;
            this.thread = thread;
            this.number = number;
            this.tag = tag;
            this.message = message;
        }

        @Override public String toString() {
            try {
                return format(new Date(wallMillis), sinceBoot, pid, thread, number, tag, message);
            } catch (RuntimeException | StackOverflowError failed) {
                // The message is left out: it could not be redacted. The writer must go on with the next lines.
                return format(new Date(wallMillis), sinceBoot, pid, thread, number, tag,
                    "[line left out: it could not be redacted (" + failed.getClass().getSimpleName() + ")]");
            }
        }
    }

    private static void scheduleDrain() {
        if (!drainScheduled.compareAndSet(false, true)) return;
        try {
            writer.execute(LauncherLog::drain);
        } catch (RuntimeException rejected) {
            drainScheduled.set(false);
            drain();
        }
    }

    /** Runs on the writer thread: writes every waiting line, in batches, oldest first. */
    private static void drain() {
        // Cleared before taking lines, so that a line queued after the last poll schedules another drain.
        drainScheduled.set(false);
        File logs = folder;
        if (logs == null) return;
        StringBuilder batch = new StringBuilder();
        while (true) {
            batch.setLength(0);
            int dropped = pending.drainTo(batch, BATCH_CHARS);
            if (dropped > 0) batch.insert(0, droppedLine(dropped));
            if (batch.length() == 0) return;
            append(logs, batch.toString());
        }
    }

    private static String droppedLine(int dropped) {
        long sinceBoot;
        int pid;
        try {
            sinceBoot = android.os.SystemClock.elapsedRealtime();
            pid = android.os.Process.myPid();
        } catch (RuntimeException | LinkageError unavailable) {
            sinceBoot = -1;
            pid = -1;
        }
        return line(new Date(), sinceBoot, pid, Thread.currentThread().getName(), "log",
            "dropped " + dropped + " lines: more than " + PENDING_LIMIT + " were waiting for the disk");
    }

    /** Waits briefly for lines still being written: for a crash, which ends the process right after its last line. */
    static void flush(long millis) {
        java.util.concurrent.CountDownLatch done = new java.util.concurrent.CountDownLatch(1);
        try {
            writer.execute(done::countDown);
            done.await(millis, TimeUnit.MILLISECONDS);
        } catch (RuntimeException | InterruptedException ignored) { }
    }

    static void append(File logs, String text) {
        byte[] data = text.getBytes(StandardCharsets.UTF_8);
        synchronized (FILE_LOCK) {
            try {
                if (!logs.isDirectory() && !logs.mkdirs()) return;
                File current = new File(logs, NAME);
                if (current.length() + data.length > FILE_LIMIT) rotate(logs);
                try (FileOutputStream out = new FileOutputStream(current, true)) {
                    out.write(data);
                }
            } catch (IOException ignored) {
                // A full disk must not stop the launcher; the export says how much of the log it found.
            }
        }
    }

    private static void rotate(File logs) {
        new File(logs, NAME + "." + (FILES - 1)).delete();
        for (int index = FILES - 2; index >= 1; index--) {
            File from = new File(logs, NAME + "." + index);
            if (from.exists()) from.renameTo(new File(logs, NAME + "." + (index + 1)));
        }
        new File(logs, NAME).renameTo(new File(logs, NAME + ".1"));
    }

    /** The whole log, oldest line first, at most maxBytes of its newest part. Not for the UI thread: it reads the disk. */
    static String read(int maxBytes) {
        File logs = folder;
        if (logs == null) return "";
        flush(2000);
        return read(logs, maxBytes);
    }

    static String read(File logs, int maxBytes) {
        synchronized (FILE_LOCK) {
            StringBuilder text = new StringBuilder();
            long total = 0;
            java.util.List<File> files = new java.util.ArrayList<>();
            for (int index = FILES - 1; index >= 1; index--) files.add(new File(logs, NAME + "." + index));
            files.add(new File(logs, NAME));
            for (File file : files) total += file.isFile() ? file.length() : 0;
            long skip = Math.max(0, total - maxBytes);
            for (File file : files) {
                if (!file.isFile()) continue;
                long length = file.length();
                if (skip >= length) {
                    skip -= length;
                    continue;
                }
                try (RandomAccessFile in = new RandomAccessFile(file, "r")) {
                    in.seek(skip);
                    byte[] data = new byte[(int) Math.min(Integer.MAX_VALUE, length - skip)];
                    in.readFully(data);
                    text.append(new String(data, StandardCharsets.UTF_8));
                } catch (IOException error) {
                    text.append("[could not read ").append(file.getName()).append(": ").append(error).append("]\n");
                }
                skip = 0;
            }
            return text.toString();
        }
    }

    /**
     * Lines waiting for the writer: any thread offers without blocking, the writer takes them in order. Past {@code limit}
     * waiting lines the oldest are dropped and counted, so a stalled disk cannot grow memory without bound.
     */
    static final class LineQueue {
        private final int limit;
        /** Built lines, or {@link Entry}s whose line is built only when drained. */
        private final ConcurrentLinkedQueue<Object> lines = new ConcurrentLinkedQueue<>();
        private final AtomicInteger size = new AtomicInteger();
        private final AtomicInteger dropped = new AtomicInteger();

        LineQueue(int limit) {
            this.limit = limit;
        }

        void offer(Object line) {
            lines.add(line);
            if (size.incrementAndGet() <= limit) return;
            while (size.get() > limit && lines.poll() != null) {
                size.decrementAndGet();
                dropped.incrementAndGet();
            }
        }

        /** Moves waiting lines into {@code into} until about {@code maxChars}; returns how many were dropped since the last call. */
        int drainTo(StringBuilder into, int maxChars) {
            Object line;
            while (into.length() < maxChars && (line = lines.poll()) != null) {
                size.decrementAndGet();
                into.append(line);
            }
            return dropped.getAndSet(0);
        }

        int size() {
            return Math.max(0, size.get());
        }
    }
}
