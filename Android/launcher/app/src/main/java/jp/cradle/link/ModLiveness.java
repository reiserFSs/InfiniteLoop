package jp.cradle.link;

/**
 * Noticing, within a minute or two, a MOD apply or restore whose answer will never come. When Termux is force-stopped or
 * killed while it builds, the result it would send is lost and the launcher would show "Building…" until
 * {@link BusyDeadline#MOD_MS}. So while the screen shows, the launcher asks {@code setup.sh mod-alive} every
 * {@link #INTERVAL_MS} (the first time {@link #FIRST_PROBE_MS} after the command was sent; asking also starts a Termux that
 * was stopped, which can then answer). Two answers in a row that say the run is over, with no MOD result received meanwhile,
 * end the wait as interrupted; a run that has just finished delivers its own result between them. Probes that get no answer
 * at all keep the wait and only add a hint that Termux may be closed.
 *
 * <p>The state is kept as a short string (see {@link #save()}) in the same preferences as the MOD deadline, so a recreated
 * screen or a new process carries on where the old one was. Times are {@code elapsedRealtime} values.
 */
final class ModLiveness {
    /** The first question, after the command was sent: a MOD run records itself in the lock within seconds of starting. */
    static final long FIRST_PROBE_MS = 60_000L;
    /** Between two questions; also the least time between the two "over" answers that end the wait. */
    static final long INTERVAL_MS = 45_000L;
    /** A question with no answer after this counts as unanswered (a running Termux answers in well under a second). */
    static final long ANSWER_MS = 30_000L;
    /** "Over" answers in a row that end the wait as interrupted. */
    static final int ENDED_ANSWERS = 2;
    /** Unanswered questions in a row after which the screen says Termux may be closed. */
    static final int SILENT_PROBES = 2;

    /** What one answer says about the MOD run the launcher waits for. */
    enum Run {
        /** The run recorded in the MOD lock is a mod-apply that is still alive: its answer may still come. */
        RUNNING,
        /** No such run is alive (or none was ever recorded): the answer the launcher waits for will never come. */
        ENDED,
        /** Not a usable answer (an older setup.sh without mod-alive, an error): it neither ends the wait nor counts as silence. */
        UNKNOWN
    }

    /** One parsed answer of {@code setup.sh mod-alive}. */
    static final class Answer {
        final Run run;
        /** For the log only: the command the record names, the last step its log names, the age of that log in seconds. */
        final String command;
        final String phase;
        final String logAge;

        Answer(Run run, String command, String phase, String logAge) {
            this.run = run;
            this.command = command;
            this.phase = phase;
            this.logAge = logAge;
        }

        /** A short line for the launcher log; holds nothing private (a command name, a step name and a number). */
        String describe() {
            return run + (command == null ? "" : ", command " + command) + (phase == null ? "" : ", last step '" + phase + "'")
                + (logAge == null ? "" : ", log written " + logAge + " s ago");
        }
    }

    static Answer parse(boolean succeeded, String stdout) {
        String state = null;
        String command = null;
        String phase = null;
        String age = null;
        if (stdout != null) {
            for (String line : stdout.split("\n")) {
                String trimmed = line.trim();
                int equals = trimmed.indexOf('=');
                if (equals <= 0) continue;
                String key = trimmed.substring(0, equals);
                String value = clip(trimmed.substring(equals + 1));
                switch (key) {
                    case "mod-run": if (state == null) state = value; break;
                    case "command": if (command == null) command = value; break;
                    case "phase": if (phase == null) phase = value; break;
                    case "log-age": if (age == null && value.matches("-?[0-9]{1,12}")) age = value; break;
                    default: break;
                }
            }
        }
        Run run = !succeeded || state == null ? Run.UNKNOWN
            : state.equals("running") ? Run.RUNNING : state.equals("ended") || state.equals("none") ? Run.ENDED : Run.UNKNOWN;
        return new Answer(run, command, phase, age);
    }

    private static String clip(String value) {
        return value.length() <= 80 ? value : value.substring(0, 80);
    }

    static final ModLiveness NONE = new ModLiveness(0, 0, 0);

    /** "Over" answers in a row. */
    final int ended;
    /** Unanswered questions in a row. */
    final int silent;
    /** When the last question was sent; 0 before the first. */
    final long lastProbeAt;

    private ModLiveness(int ended, int silent, long lastProbeAt) {
        this.ended = Math.max(0, ended);
        this.silent = Math.max(0, silent);
        this.lastProbeAt = Math.max(0, lastProbeAt);
    }

    /**
     * The saved state, or a fresh one when there is none, it cannot be read, or it was saved before a reboot (its time is
     * further ahead than any question could have been sent: that clock started again).
     */
    static ModLiveness restore(String saved, long now) {
        if (saved == null) return NONE;
        String[] parts = saved.split("\\|");
        if (parts.length != 3) return NONE;
        try {
            ModLiveness state = new ModLiveness(Integer.parseInt(parts[0]), Integer.parseInt(parts[1]), Long.parseLong(parts[2]));
            return state.lastProbeAt > now ? NONE : state;
        } catch (NumberFormatException unreadable) {
            return NONE;
        }
    }

    String save() {
        return ended + "|" + silent + "|" + lastProbeAt;
    }

    ModLiveness probeSent(long now) {
        return new ModLiveness(ended, silent, now);
    }

    /** An answer came: it ends a run of silence, and only "over" answers in a row count toward the end. */
    ModLiveness answered(Run run) {
        switch (run) {
            case RUNNING: return new ModLiveness(0, 0, lastProbeAt);
            case ENDED: return new ModLiveness(ended + 1, 0, lastProbeAt);
            default: return new ModLiveness(0, 0, lastProbeAt);
        }
    }

    /** The last question got no answer in time (Termux did not run it). The "over" answers before it still count. */
    ModLiveness unanswered() {
        return new ModLiveness(ended, silent + 1, lastProbeAt);
    }

    /** The wait ends: the run is over and its answer will never come. */
    boolean interrupted() {
        return ended >= ENDED_ANSWERS;
    }

    /** Termux ran none of the last questions: the screen keeps waiting and offers to open Termux. */
    boolean termuxSilent() {
        return silent >= SILENT_PROBES;
    }

    /** When the next question is due. */
    long dueAt(long sentAt) {
        return lastProbeAt == 0 ? sentAt + FIRST_PROBE_MS : lastProbeAt + INTERVAL_MS;
    }

    /** The last question is still unanswered and its time is up. */
    boolean probeOverdue(long now, boolean outstanding) {
        return outstanding && lastProbeAt > 0 && now - lastProbeAt >= ANSWER_MS;
    }

    /** A new question may be sent: none is outstanding and the next one is due. */
    boolean probeDue(long sentAt, long now, boolean outstanding) {
        return !(outstanding && lastProbeAt > 0) && now >= dueAt(sentAt);
    }

    /** When to look again: when the outstanding question's time is up, or when the next one is due. */
    long nextCheckAt(long sentAt, boolean outstanding) {
        return outstanding && lastProbeAt > 0 ? lastProbeAt + ANSWER_MS : dueAt(sentAt);
    }

    @Override public String toString() {
        return "ended " + ended + "/" + ENDED_ANSWERS + ", unanswered " + silent + "/" + SILENT_PROBES
            + (lastProbeAt == 0 ? ", not asked yet" : "");
    }
}
