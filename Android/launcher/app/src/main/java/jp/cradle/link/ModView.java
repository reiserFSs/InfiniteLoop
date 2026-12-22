package jp.cradle.link;

import java.util.ArrayList;
import java.util.Collections;
import java.util.List;

/**
 * What the MOD screen's status card says: one status with its tone, and which MODs its "on" line names (see
 * ModViewTest). The main button is still chosen by the MOD screen's own steps; this only decides the words above it, so
 * the card never says "ready" while the button asks for Termux or Shizuku.
 */
final class ModView {
    /** The first thing missing before MODs can be applied, in the order of the card's chain. */
    enum Need { NONE, TERMUX, SETUP, SHIZUKU }

    enum Status {
        APPLYING,
        RESTORING,
        /** The last MOD command or a check failed: its message is the status, with its fix. */
        PROBLEM,
        /** Termux is missing, disabled or not allowed to run commands. */
        NEEDS_TERMUX,
        /** Termux is ready but the server (which builds the MODs) is not installed yet. */
        NEEDS_SETUP,
        /** Shizuku is missing, stopped, not allowed or did not answer. */
        NEEDS_SHIZUKU,
        /** The MOD list is being read from the server's files (none was read before). */
        READING_LIST,
        /** The switches differ from what the game's files hold, or the last command did not finish. */
        NOT_APPLIED,
        /** What the switches say is what the game's files hold, and at least one MOD is on. */
        APPLIED,
        /** As APPLIED, but the MOD files are newer than what was built into the game (a server update, an edited MOD). */
        OUTDATED,
        /** Every switch is off and the game's files hold no MOD. */
        NOTHING_ON
    }

    final Status status;
    final StatusTone tone;
    /** For APPLIED: the MODs the "on" line names, in the order of the switches. */
    final List<String> on;

    private ModView(Status status, StatusTone tone, List<String> on) {
        this.status = status;
        this.tone = tone;
        this.on = on;
    }

    private static ModView of(Status status, StatusTone tone) {
        return new ModView(status, tone, Collections.emptyList());
    }

    /**
     * @param busy a MOD apply or restore runs ({@code restoring} says which)
     * @param error an error is shown on the MOD screen
     * @param selected the MODs switched on, in the order of the switches (null while the MOD list is being read)
     * @param applied what the launcher's records say the game's files hold, against the switches (null: not known)
     */
    static ModView of(boolean busy, boolean restoring, Need need, boolean error, List<String> selected,
                      ModSelection.Applied applied) {
        return of(busy, restoring, need, error, selected, applied, false);
    }

    /** @param outdated {@link ModRefresh#showUpdate}: the applied MODs are older than the MOD files now */
    static ModView of(boolean busy, boolean restoring, Need need, boolean error, List<String> selected,
                      ModSelection.Applied applied, boolean outdated) {
        if (busy) return of(restoring ? Status.RESTORING : Status.APPLYING, StatusTone.WORKING);
        if (error) return of(Status.PROBLEM, StatusTone.BAD);
        if (need == Need.TERMUX) return of(Status.NEEDS_TERMUX, StatusTone.ATTENTION);
        if (need == Need.SETUP) return of(Status.NEEDS_SETUP, StatusTone.ATTENTION);
        if (need == Need.SHIZUKU) return of(Status.NEEDS_SHIZUKU, StatusTone.ATTENTION);
        if (selected == null) return of(Status.READING_LIST, StatusTone.WORKING);
        if (applied == null || applied.notApplied) return of(Status.NOT_APPLIED, StatusTone.ATTENTION);
        // Nothing differs: what is on is what is applied.
        if (selected.isEmpty()) return of(Status.NOTHING_ON, StatusTone.NEUTRAL);
        List<String> on = Collections.unmodifiableList(new ArrayList<>(selected));
        return outdated ? new ModView(Status.OUTDATED, StatusTone.ATTENTION, on) : new ModView(Status.APPLIED, StatusTone.GOOD, on);
    }
}
