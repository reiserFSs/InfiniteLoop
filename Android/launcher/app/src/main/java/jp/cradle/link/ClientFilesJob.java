package jp.cradle.link;

/**
 * A game-files job (update, quick check, full check, repair) whose answer Termux still owes. Its id, region and kind
 * are kept with its deadline in preferences, so a launcher that was swiped away and opened again shows the job still
 * running, keeps its buttons disabled, and asks for its progress, instead of offering a second job over the first.
 */
final class ClientFilesJob {
    static final String JOB = ".job";
    static final String REGION = ".region";
    static final String OPERATION = ".operation";

    final String job;
    final String region;
    /** null for an update, else "quick", "check" or "repair". */
    final String operation;

    private ClientFilesJob(String job, String region, String operation) {
        this.job = job;
        this.region = region;
        this.operation = operation;
    }

    /** How the kind is kept: an update (null) as an empty string. */
    static String stored(String operation) {
        return operation == null ? "" : operation;
    }

    /**
     * The job to show as still running, or null. Only when no job is known on this screen, Termux's answer is still
     * awaited, the kept values are well formed and the deadline has not passed (a passed one frees the buttons as before).
     */
    static ClientFilesJob restore(boolean busyNow, boolean answerAwaited, String job, String region, String operation,
                                  long expires, long now) {
        if (busyNow || !answerAwaited) return null;
        if (job == null || !job.matches("[0-9a-f]{32}")) return null;
        if (region == null || !region.matches("[A-Z]{2}")) return null;
        String kind = operation == null || operation.isEmpty() ? null : operation;
        if (kind != null && !kind.equals("quick") && !kind.equals("check") && !kind.equals("repair")) return null;
        if (BusyDeadline.state(true, expires, now, BusyDeadline.CLIENT_FILES_MS) != BusyDeadline.State.WAITING) return null;
        return new ClientFilesJob(job, region, kind);
    }
}
