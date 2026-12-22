package jp.cradle.link;

import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.security.NoSuchAlgorithmException;
import java.util.Collection;
import java.util.TreeSet;

/**
 * Keeping the MODs in the game as new as the MOD files the server has. A server update brings new bundled MODs, a new core
 * and a new builder, and the player can edit their own MODs; the game keeps what was built at the last apply until the
 * MODs are applied again. Each apply records a content fingerprint of what it was built from ({@link #fingerprint}); a
 * different fingerprint now means the MODs in the game are older ({@link #outdated}). After a server update the launcher
 * applies them again by itself when it safely can ({@link #decide}); when Shizuku is not running it says so once and
 * leaves it to the MOD screen's own "Update MODs".
 * Free of Android types.
 */
final class ModRefresh {
    private ModRefresh() { }

    /**
     * How long after a PLAY that waits for the MOD update the game still opens when that update ends. A MOD build takes
     * minutes on a slow phone; a much later end (the launcher was left alone) opens nothing by surprise.
     */
    static final long PLAY_WINDOW_MS = 20 * 60_000L;

    /**
     * What an apply of these MODs is built from: the core folder, the builder scripts and each MOD's folder, as the MOD list
     * reports them. Null when it cannot be told (no MOD, no list, or a runtime that prints no fingerprints): an apply then
     * records none, and is never called outdated because of it.
     */
    static String fingerprint(ModCatalog catalog, Collection<String> mods) {
        if (catalog == null || mods == null || mods.isEmpty()) return null;
        if (catalog.coreFingerprint == null || catalog.builderFingerprint == null) return null;
        StringBuilder text = new StringBuilder("cradle-mod-apply 1\n");
        text.append("core=").append(catalog.coreFingerprint).append('\n');
        text.append("builder=").append(catalog.builderFingerprint).append('\n');
        for (String id : new TreeSet<>(mods)) {
            String content = catalog.fingerprint(id);
            if (content == null) return null;
            text.append("mod:").append(id).append('=').append(content).append('\n');
        }
        try {
            byte[] digest = MessageDigest.getInstance("SHA-256").digest(text.toString().getBytes(StandardCharsets.UTF_8));
            StringBuilder hex = new StringBuilder();
            for (int i = 0; i < 16; i++) hex.append(String.format(java.util.Locale.ROOT, "%02x", digest[i] & 0xff));
            return hex.toString();
        } catch (NoSuchAlgorithmException missing) {
            return null;
        }
    }

    /**
     * Whether the MODs in the game are older than the files they would be built from now.
     *
     * @param recorded        the fingerprint saved with the applied record, or null when none was saved (applied by an
     *                        earlier version, or while the list was not read)
     * @param current         {@link #fingerprint} of the applied MODs now, or null when it cannot be told
     * @param recordedUpdates the server updates counted when that apply was recorded, or -1 when not saved
     * @param updatesNow      the server updates counted now
     */
    static boolean outdated(String recorded, String current, int recordedUpdates, int updatesNow) {
        if (current == null) return false;
        // No fingerprint on record: unknown. Only a server update since that apply (it replaced the bundled MODs, the core
        // and the builder) makes it worth one more apply; before that the record is taken as it is. A record from before
        // updates were counted (-1) counts as made at 0: the first update this launcher finishes is the one after it.
        if (recorded == null) return updatesNow > Math.max(recordedUpdates, 0);
        return !recorded.equals(current);
    }

    /**
     * The MOD screen says "Update" only for MODs that are applied as switched on: a switch changed
     * since, or an unfinished change, already reads "Not applied yet", and with no MOD on there is nothing to update.
     */
    static boolean showUpdate(ModSelection.Applied applied, boolean outdated) {
        return outdated && applied != null && applied.known && !applied.notApplied && !applied.mods.isEmpty();
    }

    /** What to do about the MOD update a server update left due. */
    enum Decision {
        /** Nothing to update (or nothing can be told): the due mark goes. */
        NONE,
        /** Not yet: the MOD list is read, or other work, a PLAY or the server start runs, or the launcher is not in front. */
        WAIT,
        /** Ask whether Shizuku runs (once) before deciding. */
        CHECK_SHIZUKU,
        /** Apply the MODs that are on again now, without closing the game. */
        APPLY,
        /** Shizuku is not running (not installed, stopped, refusing or not answering): one short warning, then nothing more. */
        WARN,
        /** The game is connected and is never closed for this: nothing more; the MOD screen's "Update MODs" stays. */
        SKIP
    }

    static final class State {
        /** A server update finished since the last decision (kept across launcher restarts). */
        boolean due;
        /** The launcher is in front: nothing starts while the player is elsewhere, maybe in the game. */
        boolean visible;
        boolean gameInstalled;
        /** The MOD list was read after the update (the new server's files). */
        boolean listRead;
        /** Reading it failed: what the new files hold is not known. */
        boolean listFailed;
        /** {@link #showUpdate}: the applied MODs are on, applied as switched and older than the files now. */
        boolean needsUpdate;
        /** A MOD change, server start or stop, update, uninstall, game files job or PLAY runs. */
        boolean otherWork;
        /** The game is connected (its VPN runs): it is never closed for this. */
        boolean gameRunning;
        ShizukuState shizuku = ShizukuState.UNKNOWN;
        /** Shizuku was asked about after the update (its answer, or that none came, is {@link #shizuku}). */
        boolean shizukuAsked;
    }

    static Decision decide(State state) {
        if (!state.due || !state.gameInstalled || state.listFailed) return Decision.NONE;
        if (!state.listRead) return Decision.WAIT;
        if (!state.needsUpdate) return Decision.NONE;
        if (!state.visible || state.otherWork) return Decision.WAIT;
        if (state.shizuku == ShizukuState.MISSING) return Decision.WARN;
        if (state.gameRunning) return Decision.SKIP;
        if (state.shizuku == ShizukuState.CHECKING) return Decision.WAIT;
        if (!state.shizukuAsked) return Decision.CHECK_SHIZUKU;
        return state.shizuku == ShizukuState.RUNNING ? Decision.APPLY : Decision.WARN;
    }

    /** Whether a PLAY that ended in a server update waits for this decision before the game opens. */
    static boolean holdsPlay(Decision decision) {
        return decision == Decision.WAIT || decision == Decision.CHECK_SHIZUKU || decision == Decision.APPLY;
    }

    /**
     * Whether the PLAY that waited for the MOD update opens the game now that it ended (applied, failed or not needed):
     * still asked for, the player is still in the launcher, no other PLAY runs, and it was asked for not too long ago.
     * A failure that left the game's files half changed is stopped by PLAY's own MOD check.
     */
    static boolean playAfter(boolean asked, boolean visible, boolean playing, long askedAt, long now) {
        if (!asked || !visible || playing || askedAt <= 0) return false;
        long waited = now - askedAt;
        return waited >= 0 && waited <= PLAY_WINDOW_MS;
    }
}
