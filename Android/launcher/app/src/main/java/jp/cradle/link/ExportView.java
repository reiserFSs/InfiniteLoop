package jp.cradle.link;

/**
 * What the log export screen shows for its phase (see ExportViewTest): one status with its tone, the one main button,
 * and whether the steps of a running or failed export are listed. MainActivity keeps the phase as a number: 0 not
 * started, 1 running, 2 written, 3 failed.
 */
final class ExportView {
    enum Status {
        /** Nothing written yet: what goes into the zip, and the button that writes it. */
        READY,
        /** The game's own log is being collected (the first step). */
        COLLECTING,
        /** The other logs are being written into the zip. */
        WRITING,
        FAILED,
        /** The zip is written; some logs could not be collected. */
        PARTIAL,
        DONE
    }

    enum Primary { WRITE, RETRY, SHARE, NONE }

    final Status status;
    final StatusTone tone;
    final Primary primary;
    /** The export's steps with their marks (running or failed). */
    final boolean steps;

    private ExportView(Status status, StatusTone tone, Primary primary, boolean steps) {
        this.status = status;
        this.tone = tone;
        this.primary = primary;
        this.steps = steps;
    }

    /**
     * @param step the running step: 0 the game's log, then one per log group, then the zip
     * @param written the finished zip is known (its name and size)
     * @param failures logs that could not be collected into the written zip
     */
    static ExportView of(int phase, int step, boolean written, int failures) {
        if (phase == 2 && written) {
            return failures > 0 ? new ExportView(Status.PARTIAL, StatusTone.ATTENTION, Primary.SHARE, false)
                : new ExportView(Status.DONE, StatusTone.GOOD, Primary.SHARE, false);
        }
        if (phase == 1) return new ExportView(step <= 0 ? Status.COLLECTING : Status.WRITING, StatusTone.WORKING, Primary.NONE, true);
        if (phase == 3) return new ExportView(Status.FAILED, StatusTone.BAD, Primary.RETRY, true);
        return new ExportView(Status.READY, StatusTone.NEUTRAL, Primary.WRITE, false);
    }
}
