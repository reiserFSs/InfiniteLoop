package jp.cradle.link;

import java.util.ArrayList;
import java.util.Collections;
import java.util.List;

/**
 * What the runtime update's status command printed: its result once it has ended, or, while it runs, the step it is on
 * and the install phases reached so far. Termux reads both from its own files, so progress shows without the user
 * granting the launcher a shared folder.
 */
final class UpdateStatus {
    /** The exit code or "interrupted" once the update has ended; null while it is still running. */
    final String result;
    /** The last line of update-progress.txt, or null. */
    final String step;
    /** The install log's "phase=..." lines, oldest first. */
    final List<String> phases;
    /** The one-line reason a failed update gave for stopping (update-runtime.sh's die message), or null. */
    final String reason;
    /**
     * The update has written no journal and no process of it runs (Termux was closed in its first seconds, or never ran the
     * command): it will never answer, so the launcher stops waiting for it (see {@link #neverStarted}).
     */
    final boolean journalMissing;

    /**
     * How long a failed result read from the journal waits for Termux's own result, which carries the update's whole
     * output: the script writes "finished" before its cleanup ends, so a status probe can read it first.
     */
    static final long RESULT_GRACE_MS = 6_000;

    /** What the status command prints for an update with no journal and no process (RuntimeUpdate.statusCommand). */
    static final String MISSING = "missing";
    /** The failure detail of an update that never started in Termux. */
    static final String NEVER_STARTED = "Runtime update never started in Termux";
    /**
     * How long after the update was sent a missing journal ends the wait. The script writes its journal within a second of
     * starting, and while it installs a missing tool first its process is seen, so this is a wide margin.
     */
    static final long NEVER_STARTED_MS = 30_000;
    /** Missing answers in a row needed, so one probe that raced the script's first second cannot end it. */
    static final int NEVER_STARTED_ANSWERS = 2;

    private UpdateStatus(String result, String step, List<String> phases, String reason, boolean journalMissing) {
        this.result = result;
        this.step = step;
        this.phases = Collections.unmodifiableList(phases);
        this.reason = reason;
        this.journalMissing = journalMissing;
    }

    /** Whether {@code missingAnswers} missing answers in a row, {@code sinceSent} ms after the update was sent, end the wait. */
    static boolean neverStarted(int missingAnswers, long sinceSent) {
        return missingAnswers >= NEVER_STARTED_ANSWERS && sinceSent >= NEVER_STARTED_MS;
    }

    /** Whether the update ended with a failure whose full output Termux's result is still about to bring. */
    boolean awaitsTermuxResult() {
        return result != null && !"0".equals(result) && !"interrupted".equals(result);
    }

    /**
     * Whether an answer tagged with update operation {@code reported} belongs to the update now running ({@code current},
     * empty when none): a late answer from an earlier update must not end the one started after it.
     */
    static boolean belongsTo(String current, String reported) {
        return current != null && !current.isEmpty() && current.equals(reported);
    }

    /** The failure detail for ErrorHints when only this status is known: the exit code and, if given, the reason. */
    String failureDetail() {
        if ("interrupted".equals(result)) return "Runtime update interrupted";
        return "Runtime update exit " + result + (reason == null ? "" : ": " + reason);
    }

    static UpdateStatus parse(String output) {
        String result = null;
        String step = null;
        String reason = null;
        boolean missing = false;
        List<String> phases = new ArrayList<>();
        for (String raw : (output == null ? "" : output).split("\\r?\\n")) {
            String line = raw.trim();
            if (line.isEmpty()) continue;
            if (line.startsWith("step=")) {
                String text = line.substring("step=".length()).trim();
                if (!text.isEmpty()) step = text;
            } else if (line.startsWith("phase=")) {
                phases.add(line);
            } else if (line.startsWith("reason=")) {
                String text = line.substring("reason=".length()).trim();
                if (!text.isEmpty()) reason = text.length() > 300 ? text.substring(0, 300) : text;
            } else if (MISSING.equals(line) && result == null) {
                missing = true;
            } else if (result == null) {
                result = line;
            }
        }
        String last = phases.isEmpty() ? "none" : phases.get(phases.size() - 1);
        String summary = "result " + (result == null ? (missing ? "no journal and no update process" : "running") : result) + (reason == null ? "" : " (" + reason + ")") + ", step " + step + ", "
            + phases.size() + " phase line(s), last " + last;
        LogDetail.changed("state", "runtime-update-status", summary, "runtime update status: " + summary);
        return new UpdateStatus(result, step, phases, reason, missing);
    }
}
