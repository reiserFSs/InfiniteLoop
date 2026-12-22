package jp.cradle.link;

import java.io.IOException;
import java.net.BindException;
import java.net.ConnectException;
import java.net.InetSocketAddress;
import java.net.ServerSocket;
import java.net.Socket;
import java.security.GeneralSecurityException;
import java.security.SecureRandom;
import java.util.Base64;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.UUID;
import java.util.function.Consumer;
import java.util.function.Predicate;
import javax.crypto.SecretKeyFactory;
import javax.crypto.spec.PBEKeySpec;

/**
 * The accounts in the game server's database, read and written directly: which one the game signs in as, adding one,
 * and deleting one with everything that refers to it. The server only needs MongoDB to be up.
 */
final class PlayerAccounts {
    private static final String HOST = "127.0.0.1";
    private static final int PORT = 27017;
    private static final int ACCOUNT_MAINTENANCE_PORT = 18085;
    private static final String DATABASE = "asc_net";
    private static final String SETTINGS = "android_settings";
    private static final String SELECTED_ACCOUNT = "selected_account";
    private static final int TIMEOUT_MS = 4000;
    private static final int DELETE_TIMEOUT_MS = 60000;

    private PlayerAccounts() { }

    /** What the account code needs from the database; {@link MongoClient} is the real one and a test replaces it. */
    interface Db {
        /** The matching documents; {@code sort} and {@code projection} may be null. */
        List<Map<String, Object>> find(String collection, Map<String, Object> filter, Map<String, Object> sort,
                                       Map<String, Object> projection) throws IOException;

        /** Applies {@code update} to every match, or to one; returns how many matched. */
        long update(String collection, Map<String, Object> filter, Map<String, Object> update, boolean multi) throws IOException;

        void upsert(String collection, Map<String, Object> filter, Map<String, Object> update) throws IOException;

        long delete(String collection, Map<String, Object> filter, boolean multi) throws IOException;

        /** Replaces the document matching {@code filter}; returns whether one matched. */
        boolean replace(String collection, Map<String, Object> filter, Map<String, Object> document) throws IOException;

    }

    static final class Listing {
        /** The account in use; empty when none has been chosen. */
        final String current;
        final List<String> users;
        /** The UID of each account in {@link #users}, in the same order. */
        final List<Long> uids;
        /** The in-game player name of each account in {@link #users}; empty when it has none yet. */
        final List<String> names;

        Listing(String current, List<String> users, List<Long> uids, List<String> names) {
            this.current = current;
            this.users = users;
            this.uids = uids;
            this.names = names;
        }
    }

    /** Why the database was left alone. */
    static final class Refused extends IOException {
        static final int MISSING = 2;
        static final int CURRENT = 3;
        static final int PENDING = 4;
        static final int SERVER_RUNNING = 5;
        static final int NAME_IN_USE = 6;
        final int reason;

        Refused(int reason) {
            super("Refused " + reason);
            this.reason = reason;
            LogDetail.event("accounts", "operation refused: " + reasonName(reason));
        }

        static String reasonName(int reason) {
            switch (reason) {
                case MISSING: return "MISSING (account not found or changed meanwhile)";
                case CURRENT: return "CURRENT (account is the one in use)";
                case PENDING: return "PENDING (a guild operation or deletion is pending)";
                case SERVER_RUNNING: return "SERVER_RUNNING (the game server is running)";
                case NAME_IN_USE: return "NAME_IN_USE (another account has that login id)";
                default: return "reason " + reason;
            }
        }
    }

    /** What the account list shows: the player name (or the username before the player has one), the UID, and a mark on the account in use. */
    static String label(Listing listing, int index, String plain, String marked) {
        String name = listing.names.get(index).isEmpty() ? listing.users.get(index) : listing.names.get(index);
        return String.format(Locale.ROOT, listing.users.get(index).equals(listing.current) ? marked : plain, name, listing.uids.get(index));
    }

    /** Whether a name can be used: not blank, and no control characters. */
    static boolean validName(String username) {
        if (username.trim().isEmpty()) return false;
        for (int index = 0; index < username.length(); index++) {
            if (Character.isISOControl(username.charAt(index))) return false;
        }
        return true;
    }

    static Listing list(String password, boolean maintenance) throws IOException {
        long started = LogDetail.now();
        LogDetail.event("accounts", "listing accounts" + (maintenance ? " (maintenance: finishing pending deletions first)" : ""));
        try (MongoClient client = open(password, maintenance ? DELETE_TIMEOUT_MS : TIMEOUT_MS)) {
            if (maintenance) recover(client);
            Listing listing = list(client);
            LogDetail.event("accounts", "listed " + listing.users.size() + " account(s) in " + (LogDetail.now() - started) + " ms");
            return listing;
        } catch (IOException | RuntimeException failure) {
            LogDetail.event("accounts", "listing accounts failed after " + (LogDetail.now() - started) + " ms: " + failure.getClass().getName());
            throw failure;
        }
    }

    static void select(String username, String password) throws IOException {
        long started = LogDetail.now();
        try (MongoClient client = open(password, TIMEOUT_MS)) {
            select(client, username);
            LogDetail.event("accounts", "account selected in " + (LogDetail.now() - started) + " ms");
        } catch (IOException | RuntimeException failure) {
            LogDetail.event("accounts", "selecting an account failed after " + (LogDetail.now() - started) + " ms: " + failure.getClass().getName());
            throw failure;
        }
    }

    static boolean validLoginId(String username) {
        return username.length() <= 128 && validName(username);
    }

    static boolean validLoginPassword(char[] password) {
        if (password.length == 0) return true;
        if (password.length > 30) return false;
        for (char c : password) {
            if (Character.isISOControl(c)) return false;
        }
        return true;
    }

    static void editCredentials(String databasePassword, long uid, String oldLoginId,
                                String loginId, char[] password) throws IOException {
        long started = LogDetail.now();
        try (MongoClient client = open(databasePassword, TIMEOUT_MS)) {
            editCredentials(client, uid, oldLoginId, loginId, password);
            LogDetail.event("accounts", "login details saved in " + (LogDetail.now() - started) + " ms");
        } catch (IOException | RuntimeException failure) {
            LogDetail.event("accounts", "saving login details failed after " + (LogDetail.now() - started) + " ms: " + failure.getClass().getName());
            throw failure;
        }
    }

    static void editCredentials(Db db, long uid, String oldLoginId, String loginId, char[] password) throws IOException {
        String name = loginId.trim();
        if (!validLoginId(name) || !validLoginPassword(password)) {
            LogDetail.event("accounts", "login details rejected before any change: login id " + (validLoginId(name) ? "valid" : "invalid")
                + ", new secret " + (validLoginPassword(password) ? "valid" : "invalid"));
            throw new IllegalArgumentException("Invalid credentials");
        }
        Map<String, Object> identity = Bson.doc("uid", uid, "username", oldLoginId);
        var accounts = db.find("accounts", identity, null, Bson.doc("deletion_pending", 1, "password", 1));
        if (accounts.size() != 1) throw new Refused(Refused.MISSING);
        var account = accounts.get(0);
        if (Boolean.TRUE.equals(account.get("deletion_pending"))) throw new Refused(Refused.PENDING);
        var changes = Bson.doc();
        if (!oldLoginId.equals(name)) {
            if (!db.find("accounts", Bson.doc("username", name), null, Bson.doc("_id", 1)).isEmpty()) {
                throw new Refused(Refused.NAME_IN_USE);
            }
            changes.put("username", name);
        }
        if (password.length != 0) {
            changes.put("password", passwordHash(password));
            identity.put("password", account.containsKey("password") ? account.get("password") : Bson.doc("$exists", false));
        }
        LogDetail.event("accounts", "login details: changing " + (changes.isEmpty() ? "nothing" : String.join(" and ", changes.keySet())));
        if (changes.isEmpty()) return;
        identity.put("deletion_pending", account.containsKey("deletion_pending") ? account.get("deletion_pending") : Bson.doc("$exists", false));
        if (db.update("accounts", identity, Bson.doc("$set", changes), false) != 1) {
            throw new Refused(Refused.MISSING);
        }
    }

    private static String passwordHash(char[] password) throws IOException {
        byte[] salt = new byte[16];
        new SecureRandom().nextBytes(salt);
        int iterations = 100_000;
        PBEKeySpec key = new PBEKeySpec(password, salt, iterations, 256);
        try {
            byte[] hash = SecretKeyFactory.getInstance("PBKDF2WithHmacSHA256").generateSecret(key).getEncoded();
            var encoder = Base64.getEncoder();
            return "pbkdf2-sha256$" + iterations + "$" + encoder.encodeToString(salt) + "$" + encoder.encodeToString(hash);
        } catch (GeneralSecurityException error) {
            throw new IOException("Password hash unavailable", error);
        } finally {
            key.clearPassword();
        }
    }

    static void delete(String username, String password) throws IOException {
        // Deleting touches every player document, which takes a while on a phone.
        long started = LogDetail.now();
        LogDetail.event("accounts", "deleting an account: checking that the game server is stopped");
        try (ServerSocket guard = new ServerSocket()) {
            try {
                guard.bind(new InetSocketAddress(HOST, ACCOUNT_MAINTENANCE_PORT));
            } catch (BindException error) {
                LogDetail.event("accounts", "maintenance port " + ACCOUNT_MAINTENANCE_PORT + " is taken (" + error.getMessage() + ")");
                throw new Refused(Refused.SERVER_RUNNING);
            }
            for (int port : new int[] {8080, 2335}) {
                try (Socket probe = new Socket()) {
                    probe.connect(new InetSocketAddress(HOST, port), TIMEOUT_MS);
                    LogDetail.event("accounts", "port " + port + " answers: the game server is running");
                    throw new Refused(Refused.SERVER_RUNNING);
                } catch (ConnectException stopped) {
                    LogDetail.event("accounts", "port " + port + " is closed (" + stopped.getMessage() + ")");
                }
            }
            try (MongoClient client = open(password, DELETE_TIMEOUT_MS)) {
                delete(client, username);
            }
            LogDetail.event("accounts", "account deleted in " + (LogDetail.now() - started) + " ms");
        } catch (IOException | RuntimeException failure) {
            LogDetail.event("accounts", "deleting an account failed after " + (LogDetail.now() - started) + " ms: " + failure.getClass().getName()
                + (failure instanceof Refused ? " " + Refused.reasonName(((Refused) failure).reason) : ""));
            throw failure;
        }
    }

    private static MongoClient open(String password, int timeout) throws IOException {
        if (password == null || !password.matches("[0-9a-f]{64}")) {
            LogDetail.event("accounts", "database credential is " + (password == null ? "missing" : "malformed (" + password.length() + " chars)"));
            throw new IOException("Android database credential is unavailable");
        }
        MongoClient client = new MongoClient(HOST, PORT, DATABASE, timeout);
        try {
            client.authenticateLocal(password);
            return client;
        } catch (IOException error) {
            client.close();
            throw error;
        }
    }

    // ---- operations on a database -------------------------------------------------------------------------------

    private static List<Map<String, Object>> accounts(Db db) throws IOException {
        return db.find("accounts", Bson.doc(), Bson.doc("uid", -1), Bson.doc("username", 1, "uid", 1, "deletion_pending", 1));
    }

    private static Long selectedUid(Db db) throws IOException {
        List<Map<String, Object>> rows = db.find(SETTINGS, Bson.doc("_id", SELECTED_ACCOUNT), null, Bson.doc("uid", 1));
        return rows.isEmpty() ? null : Bson.asLong(rows.get(0).get("uid"));
    }

    private static void setSelectedUid(Db db, long uid) throws IOException {
        db.upsert(SETTINGS, Bson.doc("_id", SELECTED_ACCOUNT),
            Bson.doc("$set", Bson.doc("uid", uid, "revision", UUID.randomUUID().toString())));
    }

    static Listing list(Db db) throws IOException {
        List<Map<String, Object>> rows = accounts(db);
        Long selected = selectedUid(db);
        List<String> users = new ArrayList<>();
        List<Long> uids = new ArrayList<>();
        List<Object> ids = new ArrayList<>();
        String current = "";
        for (Map<String, Object> row : rows) {
            Object name = row.get("username");
            Long uid = Bson.asLong(row.get("uid"));
            if (!(name instanceof String) || uid == null || Boolean.TRUE.equals(row.get("deletion_pending"))) continue;
            if (uid.equals(selected)) current = (String) name;
            users.add((String) name);
            uids.add(uid);
            ids.add(uid);
        }
        int skipped = rows.size() - users.size();
        List<String> names = new ArrayList<>();
        Map<Long, Integer> positions = new HashMap<>();
        for (int index = 0; index < uids.size(); index++) {
            names.add("");
            positions.putIfAbsent(uids.get(index), index);
        }
        if (!ids.isEmpty()) {
            for (Map<String, Object> player : db.find("players", Bson.doc("player_data.id", Bson.doc("$in", ids)), null,
                Bson.doc("_id", 0, "player_data.id", 1, "player_data.name", 1))) {
                Object data = player.get("player_data");
                if (!(data instanceof Map)) continue;
                Long id = Bson.asLong(((Map<?, ?>) data).get("id"));
                Object name = ((Map<?, ?>) data).get("name");
                Integer at = positions.get(id);
                if (at != null && name instanceof String) names.set(at, ((String) name).trim());
            }
        }
        int named = 0;
        for (String name : names) if (!name.isEmpty()) named++;
        LogDetail.event("accounts", "account list: " + rows.size() + " row(s), " + users.size() + " usable, " + skipped
            + " skipped (pending deletion or malformed), " + named + " with a player name, selected account "
            + (selected == null ? "not set" : current.isEmpty() ? "set but not among them" : "found"));
        return new Listing(current, users, uids, names);
    }

    /** Makes the account the one the game signs in as. */
    static void select(Db db, String username) throws IOException {
        List<Map<String, Object>> rows = db.find("accounts", Bson.doc("username", username), null, Bson.doc("uid", 1, "deletion_pending", 1));
        Long uid = rows.isEmpty() || Boolean.TRUE.equals(rows.get(0).get("deletion_pending")) ? null : Bson.asLong(rows.get(0).get("uid"));
        if (uid == null) throw new Refused(Refused.MISSING);
        setSelectedUid(db, uid);
    }

    /**
     * Marks the account before deleting any owned data. Recovery can rerun the remaining work after interruption.
     */
    static void delete(Db db, String username) throws IOException {
        List<Map<String, Object>> rows = accounts(db);
        Long uid = null;
        for (Map<String, Object> row : rows) {
            if (username.equals(row.get("username"))) uid = Bson.asLong(row.get("uid"));
        }
        if (uid == null) throw new Refused(Refused.MISSING);
        if (uid.equals(selectedUid(db))) throw new Refused(Refused.CURRENT);
        if (!db.find("guilds", Bson.doc("pending_operation.ActorId", uid), null, Bson.doc("_id", 1)).isEmpty())
            throw new Refused(Refused.PENDING);
        LogDetail.event("accounts", "deletion: account found among " + rows.size() + ", marking it pending");

        Map<String, Object> identity = Bson.doc("username", username, "uid", uid);
        if (db.update("accounts", identity, Bson.doc("$set", Bson.doc("deletion_pending", true)), false) != 1)
            throw new Refused(Refused.MISSING);
        deletePending(db, username, uid);
    }

    static void recover(Db db) throws IOException {
        List<Map<String, Object>> pendingAccounts = db.find("accounts", Bson.doc("deletion_pending", true), null,
            Bson.doc("uid", 1, "username", 1));
        LogDetail.event("accounts", "recovery: " + pendingAccounts.size() + " interrupted deletion(s) to finish");
        for (Map<String, Object> pending : pendingAccounts) {
            Long uid = Bson.asLong(pending.get("uid"));
            Object username = pending.get("username");
            if (uid == null || !(username instanceof String)) {
                LogDetail.event("accounts", "recovery: a pending account has a malformed " + (uid == null ? "uid field" : "username field"));
                throw new IOException("Invalid pending account");
            }
            deletePending(db, (String) username, uid);
        }
    }

    private static void deletePending(Db db, String username, long uid) throws IOException {
        long started = LogDetail.now();
        removeFromGuilds(db, uid);
        // Other players keep friend lists, gift records and dorm visits that name this player.
        Map<String, Object> pull = Bson.doc();
        for (String field : new String[] {"Friends", "Applications", "Remarks", "Blocked", "Refused", "Deleted"})
            pull.put("social." + field, Bson.doc("k", uid));
        pull.put("chat_social.GiftSentDays", Bson.doc("k", uid));
        pull.put("chat_social.Gifts", Bson.doc("SenderId", uid));
        pull.put("dorm.visits", Bson.doc("player_id", uid));
        StringBuilder counts = new StringBuilder();
        counts.append("players scrubbed ").append(db.update("players", Bson.doc(), Bson.doc("$pull", pull), true));
        for (String ranking : new String[] {"boss_inshot_rank_entries", "transfinite_tower_rank_entries", "same_color_game_rank_entries"})
            counts.append(", ").append(ranking).append(' ').append(db.delete(ranking, Bson.doc("player_id", uid), true));
        for (String owned : new String[] {"characters", "inventory", "stages"})
            counts.append(", ").append(owned).append(' ').append(db.delete(owned, Bson.doc("uid", uid), true));
        counts.append(", players ").append(db.delete("players", Bson.doc("player_data.id", uid), true));
        counts.append(", accounts ").append(db.delete("accounts", Bson.doc("username", username, "uid", uid, "deletion_pending", true), false));
        LogDetail.event("accounts", "deletion finished in " + (LogDetail.now() - started) + " ms: " + counts);
    }

    // ---- guilds -------------------------------------------------------------------------------------------------

    private static final int GUILD_ATTEMPTS = 5;

    /**
     * Takes the player out of every guild. The server saves guilds with a version check, so this does too: a guild
     * that changed since it was read is read again, and the deletion stops if it keeps changing.
     */
    private static void removeFromGuilds(Db db, long uid) throws IOException {
        List<Map<String, Object>> guilds = db.find("guilds", Bson.doc(), null, null);
        int changed = 0, removed = 0, retries = 0;
        for (Map<String, Object> listed : guilds) {
            Object id = listed.get("_id");
            Map<String, Object> guild = listed;
            for (int attempt = 1; ; attempt++) {
                Map<String, Object> scrubbed = scrubGuild(guild, uid);
                if (scrubbed == guild) break;
                Long previous = Bson.asLong(guild.get("version"));
                Map<String, Object> filter = Bson.doc("_id", id,
                    "version", previous == null ? Bson.doc("$exists", false) : (Object) previous);
                boolean done;
                if (scrubbed == null) {
                    done = db.delete("guilds", filter, false) == 1;
                } else {
                    scrubbed.put("version", (previous == null ? 0L : previous) + 1);
                    done = db.replace("guilds", filter, scrubbed);
                }
                if (done) {
                    if (scrubbed == null) removed++;
                    else changed++;
                    break;
                }
                retries++;
                LogDetail.event("accounts", "deletion: a guild changed while it was being updated (attempt " + attempt + "/" + GUILD_ATTEMPTS + ")");
                if (attempt >= GUILD_ATTEMPTS) throw new IOException("A guild kept changing while it was being updated");
                List<Map<String, Object>> again = db.find("guilds", Bson.doc("_id", id), null, null);
                if (again.isEmpty()) break;
                guild = again.get(0);
            }
        }
        LogDetail.event("accounts", "deletion: " + guilds.size() + " guild(s) checked, " + changed + " updated, " + removed
            + " removed (no member left), " + retries + " version conflict(s)");
    }

    static boolean mentions(Map<String, Object> guild, long uid) {
        return scrubGuild(guild, uid) != guild;
    }

    /**
     * The guild without the player: dropped from member lists, applications, per-player dictionaries and records;
     * leadership goes to the longest-standing member left. Null when nobody else is left, so the guild goes too.
     */
    static Map<String, Object> scrubGuild(Map<String, Object> guild, long uid) {
        Map<String, Object> result = Bson.doc();
        result.putAll(guild);
        new GuildScrub(uid).fields(result);
        boolean removeLeader = Long.valueOf(uid).equals(Bson.asLong(guild.get("leader_id")));
        if (!removeLeader && result.equals(guild)) return guild;
        List<Long> remaining = longs(result.get("member_ids"));
        if (remaining.isEmpty() && longs(guild.get("member_ids")).contains(uid)) return null;
        if (removeLeader) {
            long next = oldest(result, remaining);
            if (next < 0) return null;
            result.put("leader_id", next);
            editRecords(result, "members", pair -> {
                if (Long.valueOf(next).equals(Bson.asLong(pair.get("k"))))
                    editDocument(pair, "v", state -> {
                        if (state.containsKey("Rank")) state.put("Rank", 1);
                    });
            });
        }
        return result;
    }

    private static List<Long> longs(Object value) {
        List<Long> out = new ArrayList<>();
        if (value instanceof List) {
            for (Object item : (List<?>) value) {
                Long number = Bson.asLong(item);
                if (number != null) out.add(number);
            }
        }
        return out;
    }

    /** The member who joined first (earlier in the member list on a tie), or -1 when no member is left. */
    private static long oldest(Map<String, Object> guild, List<Long> remaining) {
        long best = -1;
        long bestJoined = Long.MAX_VALUE;
        Object members = guild.get("members");
        for (long member : remaining) {
            long joined = Long.MAX_VALUE;
            if (members instanceof List) {
                for (Object pair : (List<?>) members) {
                    if (!(pair instanceof Map) || !Long.valueOf(member).equals(Bson.asLong(((Map<?, ?>) pair).get("k")))) continue;
                    Object state = ((Map<?, ?>) pair).get("v");
                    if (state instanceof Map) {
                        Long at = Bson.asLong(((Map<?, ?>) state).get("JoinedAt"));
                        if (at != null) joined = at;
                    }
                }
            }
            if (best < 0 || joined < bestJoined) {
                best = member;
                bestJoined = joined;
            }
        }
        return best;
    }

    private static List<?> records(Map<String, Object> document, String field) {
        Object value = document.get(field);
        return value instanceof List ? (List<?>) value : java.util.Collections.emptyList();
    }

    @SuppressWarnings("unchecked")
    private static Object editedDocument(Object value, Consumer<Map<String, Object>> edit) {
        if (!(value instanceof Map)) return value;
        Map<String, Object> copy = Bson.doc();
        copy.putAll((Map<String, Object>) value);
        edit.accept(copy);
        return copy.equals(value) ? value : copy;
    }

    private static void editDocument(Map<String, Object> document, String field, Consumer<Map<String, Object>> edit) {
        Object value = document.get(field);
        Object edited = editedDocument(value, edit);
        if (edited != value) document.put(field, edited);
    }

    private static void editRecords(Map<String, Object> document, String field, Consumer<Map<String, Object>> edit) {
        List<?> before = records(document, field);
        List<Object> after = new ArrayList<>();
        boolean changed = false;
        for (Object record : before) {
            Object edited = editedDocument(record, edit);
            after.add(edited);
            changed |= edited != record;
        }
        if (changed) document.put(field, after);
    }

    private static final class GuildScrub {
        private final Long uid;

        GuildScrub(long uid) {
            this.uid = uid;
        }

        private boolean player(Object value) {
            return uid.equals(Bson.asLong(value));
        }

        private void remove(Map<String, Object> document, String field, Predicate<Object> matches) {
            List<?> before = records(document, field);
            List<Object> after = new ArrayList<>();
            for (Object value : before) if (!matches.test(value)) after.add(value);
            if (after.size() != before.size()) document.put(field, after);
        }

        private void removeRecords(Map<String, Object> document, String field, String... keys) {
            remove(document, field, value -> {
                if (value instanceof Map)
                    for (String key : keys) if (player(((Map<?, ?>) value).get(key))) return true;
                return false;
            });
        }

        void fields(Map<String, Object> guild) {
            for (String field : new String[] {"member_ids", "pending_membership_changes", "ImpeachPetitioners"})
                remove(guild, field, this::player);
            for (String field : new String[] {"members", "TouristExpiresAt", "ContributionDays"})
                removeRecords(guild, field, "k");
            removeRecords(guild, "applications", "player_id");
            removeRecords(guild, "Invites", "PlayerId", "InviterId");
            removeRecords(guild, "MemberContributionDays", "PlayerId");
            removeRecords(guild, "Wishes", "PlayerId");
            editRecords(guild, "Wishes", wish -> remove(wish, "Donors", this::player));
            if (player(guild.get("ImpeachLeaderId"))) {
                guild.put("ImpeachLeaderId", 0L);
                guild.put("ImpeachStartedAt", 0L);
                guild.put("ImpeachEndAt", 0L);
                guild.put("ImpeachPetitioners", Bson.list());
            }
            editDocument(guild, "pending_operation", pending -> {
                if (player(pending.get("ActorId"))) pending.put("ActorId", 0L);
                removeRecords(pending, "Players", "Uid");
                removeRecords(pending, "Pushes", "Uid");
            });
            editDocument(guild, "Boss", boss -> {
                removeRecords(boss, "Participants", "PlayerId");
                removeRecords(boss, "Logs", "PlayerId");
                editRecords(boss, "Archives", archive -> {
                    removeRecords(archive, "Participants", "PlayerId");
                    remove(archive, "RewardedPlayerIds", this::player);
                });
            });
            editDocument(guild, "war", war -> editRecords(war, "Rounds", round -> {
                removeRecords(round, "PlayerNodes", "k");
                removeRecords(round, "DefenseDic", "k");
                removeRecords(round, "Stations", "PlayerId");
                remove(round, "RewardParticipants", this::player);
                editDocument(round, "Settlement", settlement -> remove(settlement, "CurMember", this::player));
                editRecords(round, "Reinforcements", reinforcement -> remove(reinforcement, "SupportedPlayerIds", this::player));
            }));
        }
    }

}
