package jp.cradle.link;

/**
 * Asks once before a large download on a metered connection (mobile data): the game files' update or repair and the
 * server's install or update. On Wi-Fi or another unmetered connection nothing is asked, and a small download of a known
 * size goes ahead too. A download whose size the launcher cannot know beforehand (it is worked out in Termux) is asked
 * about on mobile data without a number rather than with a guessed one.
 *
 * <p>The job asks from the place where it would start; on "Download" it runs again and {@link #check} lets that job through
 * (also across a permission prompt or the close-the-game question on the way) until {@link #finished} or a few minutes pass.
 */
final class MeteredDownload {
    /** A download of this size or more on mobile data is asked about first. */
    static final long THRESHOLD = 50L << 20;
    /** How long a "Download" answer holds for its job; a later tap asks again. */
    static final long CONFIRMATION_MS = 10 * 60_000L;

    enum Decision {
        /** Unmetered, small, or already confirmed: go ahead. */
        PROCEED,
        /** Show the question and wait for the answer. */
        ASK,
        /** The question is already on screen (a second tap): the open question answers both. */
        WAIT
    }

    private String confirmedJob;
    private long confirmedAt;

    /** Whether a download of {@code bytes} (negative: unknown) on this connection needs the question. */
    static boolean needsQuestion(long bytes, boolean metered) {
        return metered && (bytes < 0 || bytes >= THRESHOLD);
    }

    /** Whole megabytes for the question, rounded up so a 50.2 MB download never reads as 50 MB. */
    static long megabytes(long bytes) {
        return bytes <= 0 ? 0 : (bytes + (1L << 20) - 1) >> 20;
    }

    Decision check(String job, long bytes, boolean metered, boolean questionOpen, long nowMillis) {
        if (confirmed(job, nowMillis)) return Decision.PROCEED;
        if (!needsQuestion(bytes, metered)) return Decision.PROCEED;
        return questionOpen ? Decision.WAIT : Decision.ASK;
    }

    /** The user chose "Download" for {@code job}. */
    void confirm(String job, long nowMillis) {
        confirmedJob = job;
        confirmedAt = nowMillis;
    }

    /** {@code job} has started; its next run asks again. */
    void finished(String job) {
        if (job != null && job.equals(confirmedJob)) confirmedJob = null;
    }

    private boolean confirmed(String job, long nowMillis) {
        if (confirmedJob == null || !confirmedJob.equals(job)) return false;
        long age = nowMillis - confirmedAt;
        if (age >= 0 && age < CONFIRMATION_MS) return true;
        confirmedJob = null;
        return false;
    }
}
