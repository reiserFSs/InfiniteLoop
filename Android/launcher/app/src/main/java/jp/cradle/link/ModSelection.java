package jp.cradle.link;

import java.util.ArrayList;
import java.util.Collection;
import java.util.Collections;
import java.util.HashSet;
import java.util.List;
import java.util.TreeSet;

final class ModSelection {
    /** The MODs to apply, by id, sorted; none restores the original game. Core is always built in and never named. */
    final List<String> mods;

    ModSelection(Collection<String> mods) {
        this.mods = Collections.unmodifiableList(new ArrayList<>(new TreeSet<>(mods)));
    }

    boolean restoring() { return mods.isEmpty(); }

    /**
     * The state saved per game once a MOD command succeeded ("mod state", kept under the older "gate-mod-state" name so
     * existing records stay readable). The builder writes no game server connection code any more, so every apply and
     * restore leaves the game's login as shipped: "off|", the value older versions saved for "no server connection MOD".
     */
    static final String CLEAN = "off|";

    String appliedState() { return CLEAN; }

    /**
     * The MODs of this selection, saved beside the MOD state once a MOD command succeeded ({@link ModChoice#record}). A
     * missing record means unknown (applied by a version that did not save it).
     */
    String modsState() { return ModChoice.record(mods); }

    /** The same as an earlier version saves it ("gm", "lua", "gm,lua", ""), kept beside it for a launcher put back. */
    String legacyModsState() { return ModChoice.legacyRecord(mods); }

    /**
     * A MOD state an older version saved after applying its game server connection MOD ("local|..." or "remote|..."):
     * the game's Lua may still send its login straight to that address, past the relay. That MOD no longer exists; the
     * next apply or restore rebuilds the game's files without it.
     */
    static boolean leftoverConnection(String state) {
        return state != null && (state.startsWith("local|") || state.startsWith("remote|"));
    }

    /** What is applied to the client, as far as the launcher's own records show; the switches alone prove nothing. */
    static final class Applied {
        /** The MODs the game's files hold per the records, sorted (none when unknown). */
        final List<String> mods;
        /** The switches differ from what was applied, or the last MOD command did not finish. */
        final boolean notApplied;
        /**
         * The record says which MODs the game's files hold: saved with the MOD list, never saved (nothing was applied), or
         * replaced since by an update or reinstall. False for a record of an older version that saved only the state, or
         * one of its Lua switch while the MOD list is not known.
         */
        final boolean known;

        Applied(List<String> mods, boolean notApplied) {
            this(mods, notApplied, true);
        }

        Applied(List<String> mods, boolean notApplied, boolean known) {
            this.mods = Collections.unmodifiableList(new ArrayList<>(new TreeSet<>(mods)));
            this.notApplied = notApplied;
            this.known = known;
        }
    }

    /**
     * The applied MODs against the switches.
     *
     * @param appliedState the saved MOD state ({@link #CLEAN}, an older version's server connection, {@link #PENDING},
     *                     or null when none was saved)
     * @param appliedMods  the MODs the records name ({@link ModChoice#applied}), or null when unknown
     * @param buildChanged the game was installed again or updated since the record was saved (its files were replaced)
     * @param selected     the MODs switched on that the game can take
     */
    static Applied applied(String appliedState, List<String> appliedMods, boolean buildChanged, List<String> selected) {
        if (PENDING.equals(appliedState)) return new Applied(Collections.emptyList(), true, false);
        List<String> modsNow = buildChanged ? Collections.emptyList() : appliedMods;
        boolean modsDiffer = modsNow == null ? !selected.isEmpty() : !new HashSet<>(modsNow).equals(new HashSet<>(selected));
        // An older server connection MOD still in the game's files: applying again (or restoring) takes it out.
        boolean leftover = !buildChanged && leftoverConnection(appliedState);
        return new Applied(modsNow == null ? Collections.emptyList() : modsNow, modsDiffer || leftover,
            buildChanged || modsNow != null || appliedState == null);
    }

    /** Saved as the MOD state while a MOD command runs; it stays only when that command failed or never answered. */
    static final String PENDING = "pending";

    /** Whether PLAY may open the game as far as the applied MODs go. */
    enum Play {
        READY,
        /** The last MOD apply or restore failed or never answered: the game's files may be half changed. */
        UNFINISHED,
        /**
         * An older version's server connection MOD is still in the game's files and sends the login to another server than
         * the one PLAY uses now: the game would sign in elsewhere. Applying again rebuilds the files without it.
         */
        OTHER_SERVER
    }

    /**
     * The applied MOD state against what PLAY needs. The relay serves the local server, or the custom server when it is
     * on; an older server connection MOD that sends the login to that same address changes nothing and lets the game
     * open, and one the game's update or reinstall replaced is gone.
     */
    static Play play(String applied, boolean remote, String origin, long savedVersion, long currentVersion,
                     long savedInstall, long currentInstall) {
        if (PENDING.equals(applied)) {
            LogDetail.changed("state", "mods-play", PENDING,
                "MODs unfinished: the last MOD apply or restore failed or never answered");
            return Play.UNFINISHED;
        }
        if (!leftoverConnection(applied)) return Play.READY;
        // A record without the build cannot prove that the game replaced its files: the old connection may still be there.
        boolean replaced = savedVersion >= 0 && savedInstall >= 0
            && (savedVersion != currentVersion || savedInstall != currentInstall);
        String target = remote ? RuntimeState.origin(origin == null ? "" : origin) : LOCAL_ORIGIN;
        boolean same = target != null && applied.equals((remote ? "remote|" : "local|") + target);
        LogDetail.changed("state", "mods-play", applied + "|" + remote + "|" + origin + "|" + replaced,
            "older server connection MOD in the game's files (" + describe(applied) + "): "
            + (replaced ? "the game was updated or installed again since, so it is gone"
                : same ? "it points at the server PLAY uses now" : "it points at ANOTHER server than PLAY uses now ("
                    + (remote ? "remote " + LogDetail.address(target == null ? "" : target) : "local") + ")"));
        return replaced || same ? Play.READY : Play.OTHER_SERVER;
    }

    static final String LOCAL_ORIGIN = "http://127.0.0.1:8080";

    /** A saved MOD state for the log: the mode and only the kind of its address. */
    private static String describe(String applied) {
        if (applied == null) return "null";
        int bar = applied.indexOf('|');
        if (bar < 0) return applied.isEmpty() ? "(none)" : "(" + applied.length() + " chars)";
        String address = applied.substring(bar + 1);
        return applied.substring(0, bar) + (address.isEmpty() ? "" : "|" + LogDetail.address(address));
    }

    /** bash arguments that write the game's logcat to Download/InfiniteLoop/client.log. */
    static String[] clientLogArguments(String setup, String packageName) {
        return new String[] {setup, "client-log", packageName};
    }

    static String[] clientLogArguments(String setup, String packageName, String captureId) {
        LogDetail.event("state", "client log capture requested for " + packageName + " (capture " + captureId + ")");
        return new String[] {setup, "client-log", packageName, captureId};
    }

    static boolean restartAfterRuntimeUpdate(boolean success) {
        return success;
    }

    /** {@code setup.sh mod-apply <package> mods <id,id,...|->}; an older server refuses it with its usage line. */
    String[] setupArguments(String setup, String packageName) {
        return setupArguments(setup, packageName, false);
    }

    /**
     * With {@code keepGame} (the MOD update the launcher starts by itself after a server update), "keep-game" is added: the
     * command then stops, before any file changes, while the game runs, instead of closing it.
     */
    String[] setupArguments(String setup, String packageName, boolean keepGame) {
        LogDetail.event("state", "MOD selection for " + packageName + ": " + (restoring() ? "none (restoring the original client)"
            : String.join(", ", mods)) + (keepGame ? " (never closing the game)" : ""));
        String list = restoring() ? "-" : String.join(",", mods);
        return keepGame ? new String[] {setup, "mod-apply", packageName, "mods", list, "keep-game"}
            : new String[] {setup, "mod-apply", packageName, "mods", list};
    }
}
