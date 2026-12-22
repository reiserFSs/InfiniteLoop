package jp.cradle.link;

/**
 * What the game management screen shows for the selected game's files: one status with its tone, the one main button
 * and whether it can be tapped, and why it waits when another game-files job holds it (see ClientFilesViewTest). The
 * screen draws this; it decides nothing itself, so every combination is covered by a JVM test.
 */
final class ClientFilesView {
    enum Status {
        /** The selected region's game is not on the phone: the one thing to do is get it. */
        NOT_INSTALLED,
        /** Installed, no answer kept for this build of the game. */
        NOT_CHECKED,
        CHECKING,
        REPAIRING,
        /** The last check found every required file. */
        COMPLETE,
        /** Files are missing: with a repair plan the main button downloads them, without one it checks again. */
        MISSING,
        /** The last repair restored files; a check confirms it. */
        REPAIRED,
        /** The last check or repair failed; its message and fix button show with it. */
        PROBLEM
    }

    enum Action { GET_GAME, CHECK, REPAIR, NONE }

    /** Why the main button waits when the gate says a game-files job runs, but not a check or repair of this game. */
    enum Wait { NONE, PRELOAD, OTHER_JOB }

    /** Operations as MainActivity names them: null when nothing runs, "update" for a pre-download. */
    static final String UPDATE = "update";
    static final String QUICK = "quick";
    static final String CHECK = "check";
    static final String REPAIR = "repair";

    final Status status;
    final StatusTone tone;
    final Action primary;
    final boolean primaryEnabled;
    /** The full (slower) check under the main button: shown while nothing of this game's files runs. */
    final boolean deepCheckShown;
    final boolean deepCheckEnabled;
    final Wait wait;

    private ClientFilesView(Status status, StatusTone tone, Action primary, boolean primaryEnabled, boolean deepCheckShown,
                            boolean deepCheckEnabled, Wait wait) {
        this.status = status;
        this.tone = tone;
        this.primary = primary;
        this.primaryEnabled = primaryEnabled;
        this.deepCheckShown = deepCheckShown;
        this.deepCheckEnabled = deepCheckEnabled;
        this.wait = wait;
    }

    /**
     * @param running the game-files job running for this game ("update", "quick", "check", "repair"), or null when none
     *     runs for it (one for another region still shows through {@code gate} RUNNING)
     * @param repairPlan a check of this game left a plan to download the missing files
     * @param problem the last check or repair of this game ended with an error message
     * @param last the last check's answer kept for the installed build, or null
     */
    static ClientFilesView of(boolean gameInstalled, ClientFilesGate.Reason gate, String running, boolean repairPlan,
                              boolean problem, LastCheck last) {
        if (!gameInstalled) return new ClientFilesView(Status.NOT_INSTALLED, StatusTone.ATTENTION, Action.GET_GAME, true, false, false, Wait.NONE);
        boolean ready = gate == ClientFilesGate.Reason.READY;
        if (QUICK.equals(running) || CHECK.equals(running)) {
            return new ClientFilesView(Status.CHECKING, StatusTone.WORKING, Action.NONE, false, false, false, Wait.NONE);
        }
        if (REPAIR.equals(running)) {
            return new ClientFilesView(Status.REPAIRING, StatusTone.WORKING, Action.NONE, false, false, false, Wait.NONE);
        }
        Wait wait = gate != ClientFilesGate.Reason.RUNNING ? Wait.NONE : UPDATE.equals(running) ? Wait.PRELOAD : Wait.OTHER_JOB;
        Action action = repairPlan ? Action.REPAIR : Action.CHECK;
        Status status;
        StatusTone tone;
        if (problem) {
            status = Status.PROBLEM;
            tone = StatusTone.BAD;
        } else if (repairPlan) {
            status = Status.MISSING;
            tone = StatusTone.ATTENTION;
        } else if (last != null) {
            status = last.result == LastCheck.Result.COMPLETE ? Status.COMPLETE
                : last.result == LastCheck.Result.REPAIRED ? Status.REPAIRED : Status.MISSING;
            tone = status == Status.MISSING ? StatusTone.ATTENTION : StatusTone.GOOD;
        } else {
            status = Status.NOT_CHECKED;
            tone = StatusTone.NEUTRAL;
        }
        return new ClientFilesView(status, tone, action, ready, true, ready, wait);
    }

    /** Done share of a job, 0..1, from bytes when it reports them, else from its file count; -1 when unknown. */
    static float fraction(int done, int total, long received, long bytes) {
        if (bytes > 0) return Math.max(0f, Math.min(1f, (float) ((double) Math.max(0, received) / bytes)));
        if (total > 0) return Math.max(0f, Math.min(1f, (float) Math.max(0, done) / total));
        return -1f;
    }

    /**
     * The percent shown beside a running job: rounded down, so "100%" only once every byte or file is in, and empty
     * when the share is unknown.
     */
    static String percent(float fraction) {
        if (fraction < 0 || Float.isNaN(fraction)) return "";
        return (int) Math.floor(Math.min(1f, fraction) * 100) + "%";
    }

    /**
     * The last answer of a check or repair, kept per region so the screen still says what was found and when after the
     * launcher was closed. It belongs to one build of the game: an update or reinstall since makes it unknown again.
     */
    static final class LastCheck {
        enum Result { COMPLETE, MISSING, REPAIRED }

        final Result result;
        /** Missing files for MISSING, restored files for REPAIRED, 0 for COMPLETE. */
        final int count;
        /** Wall-clock time of the answer, for "Checked ..." on the screen. */
        final long at;

        private LastCheck(Result result, int count, long at) {
            this.result = result;
            this.count = count;
            this.at = at;
        }

        /** How a result is kept: its name in lower case. */
        static String stored(Result result) {
            return result.name().toLowerCase(java.util.Locale.ROOT);
        }

        /**
         * The kept answer, or null when there is none, it is malformed, or it was made for another build of the game
         * ({@code keptFor} is the game's last-update time then, {@code gameUpdated} now).
         */
        static LastCheck restore(String result, int count, long at, long keptFor, long gameUpdated) {
            if (result == null || at <= 0 || count < 0 || keptFor <= 0 || keptFor != gameUpdated) return null;
            Result kind;
            try {
                kind = Result.valueOf(result.toUpperCase(java.util.Locale.ROOT));
            } catch (IllegalArgumentException unknown) {
                return null;
            }
            if (kind == Result.COMPLETE && count != 0) return null;
            if (kind != Result.COMPLETE && count == 0) return null;
            return new LastCheck(kind, count, at);
        }
    }
}
