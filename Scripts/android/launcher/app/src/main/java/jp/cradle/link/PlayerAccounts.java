package jp.cradle.link;

import java.io.IOException;
import java.net.BindException;
import java.net.ConnectException;
import java.net.InetSocketAddress;
import java.net.ServerSocket;
import java.net.Socket;
import java.security.SecureRandom;
import java.util.ArrayList;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.function.Consumer;
import java.util.function.Predicate;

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
    private static final SecureRandom RANDOM = new SecureRandom();

    private PlayerAccounts() { }

    /** What the account code needs from the database; {@link MongoClient} is the real one and a test replaces it. */
    interface Db {
        /** The matching documents; {@code sort} and {@code projection} may be null. */
        List<Map<String, Object>> find(String collection, Map<String, Object> filter, Map<String, Object> sort,
                                       Map<String, Object> projection) throws IOException;

        void insert(String collection, Map<String, Object> document) throws IOException;

        /** Applies {@code update} to every match, or to one; returns how many matched. */
        long update(String collection, Map<String, Object> filter, Map<String, Object> update, boolean multi) throws IOException;

        void upsert(String collection, Map<String, Object> filter, Map<String, Object> update) throws IOException;

        long delete(String collection, Map<String, Object> filter, boolean multi) throws IOException;

        /** Replaces the document matching {@code filter}; returns whether one matched. */
        boolean replace(String collection, Map<String, Object> filter, Map<String, Object> document) throws IOException;

        /** Adds one to {@code field} of the counter {@code id}, starting it at {@code floor} when missing; returns the new value. */
        long nextValue(String collection, Object id, String field, long floor) throws IOException;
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
        static final int TAKEN = 1;
        static final int MISSING = 2;
        static final int CURRENT = 3;
        static final int PENDING = 4;
        static final int SERVER_RUNNING = 5;
        final int reason;

        Refused(int reason) {
            super("Refused " + reason);
            this.reason = reason;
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

    static Listing list() throws IOException {
        try (MongoClient client = open()) {
            return list(client);
        }
    }

    static void select(String username) throws IOException {
        try (MongoClient client = open()) {
            select(client, username);
        }
    }

    static void create(String username) throws IOException {
        try (MongoClient client = open()) {
            create(client, username);
        }
    }

    static void delete(String username) throws IOException {
        // Deleting touches every player document, which takes a while on a phone.
        try (ServerSocket guard = new ServerSocket()) {
            try {
                guard.bind(new InetSocketAddress(HOST, ACCOUNT_MAINTENANCE_PORT));
            } catch (BindException error) {
                throw new Refused(Refused.SERVER_RUNNING);
            }
            for (int port : new int[] {8080, 2335}) {
                try (Socket probe = new Socket()) {
                    probe.connect(new InetSocketAddress(HOST, port), TIMEOUT_MS);
                    throw new Refused(Refused.SERVER_RUNNING);
                } catch (ConnectException stopped) {
                }
            }
            try (MongoClient client = new MongoClient(HOST, PORT, DATABASE, DELETE_TIMEOUT_MS)) {
                delete(client, username);
            }
        }
    }

    private static MongoClient open() throws IOException {
        return new MongoClient(HOST, PORT, DATABASE, TIMEOUT_MS);
    }

    // ---- operations on a database -------------------------------------------------------------------------------

    private static List<Map<String, Object>> accounts(Db db) throws IOException {
        return db.find("accounts", Bson.doc(), Bson.doc("uid", -1), Bson.doc("username", 1, "uid", 1));
    }

    private static Long selectedUid(Db db) throws IOException {
        List<Map<String, Object>> rows = db.find(SETTINGS, Bson.doc("_id", SELECTED_ACCOUNT), null, Bson.doc("uid", 1));
        return rows.isEmpty() ? null : Bson.asLong(rows.get(0).get("uid"));
    }

    private static void setSelectedUid(Db db, long uid) throws IOException {
        db.upsert(SETTINGS, Bson.doc("_id", SELECTED_ACCOUNT), Bson.doc("$set", Bson.doc("uid", uid)));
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
            if (!(name instanceof String) || uid == null) continue;
            if (uid.equals(selected)) current = (String) name;
            users.add((String) name);
            uids.add(uid);
            ids.add(uid);
        }
        List<String> names = new ArrayList<>();
        for (int index = 0; index < users.size(); index++) names.add("");
        if (!ids.isEmpty()) {
            for (Map<String, Object> player : db.find("players", Bson.doc("player_data.id", Bson.doc("$in", ids)), null,
                Bson.doc("_id", 0, "player_data.id", 1, "player_data.name", 1))) {
                Object data = player.get("player_data");
                if (!(data instanceof Map)) continue;
                Long id = Bson.asLong(((Map<?, ?>) data).get("id"));
                Object name = ((Map<?, ?>) data).get("name");
                int at = id == null ? -1 : uids.indexOf(id);
                if (at >= 0 && name instanceof String) names.set(at, ((String) name).trim());
            }
        }
        return new Listing(current, users, uids, names);
    }

    /** Makes the account the one the game signs in as. */
    static void select(Db db, String username) throws IOException {
        List<Map<String, Object>> rows = db.find("accounts", Bson.doc("username", username), null, Bson.doc("uid", 1));
        Long uid = rows.isEmpty() ? null : Bson.asLong(rows.get(0).get("uid"));
        if (uid == null) throw new Refused(Refused.MISSING);
        setSelectedUid(db, uid);
    }

    /** Adds an account with a random password and token, and makes it the one in use. */
    static void create(Db db, String username) throws IOException {
        String name = username.trim();
        if (!validName(name)) throw new IllegalArgumentException("Invalid name");
        long floor = 0;
        for (Map<String, Object> row : accounts(db)) {
            if (name.equals(row.get("username"))) throw new Refused(Refused.TAKEN);
            Long uid = Bson.asLong(row.get("uid"));
            if (uid != null) floor = Math.max(floor, uid);
        }
        long uid = db.nextValue("account_counters", "account_uid", "sequence", floor);
        try {
            db.insert("accounts", Bson.doc("uid", uid, "username", name, "password", randomHex(), "token", randomHex()));
        } catch (MongoClient.CommandException duplicate) {
            // The unique index on the username is the only one a name can break; a UID clash is a database problem.
            if (duplicate.code == 11000 && String.valueOf(duplicate.getMessage()).contains("username")) throw new Refused(Refused.TAKEN);
            throw duplicate;
        }
        setSelectedUid(db, uid);
    }

    /**
     * Deletes the account and everything that refers to it. The account itself goes last, so a failure part way leaves
     * it listed and the deletion can simply be run again.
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

        removeFromGuilds(db, uid);
        // Other players keep friend lists, gift records and dorm visits that name this player.
        Map<String, Object> pull = Bson.doc();
        for (String field : new String[] {"Friends", "Applications", "Remarks", "Blocked", "Refused", "Deleted"})
            pull.put("social." + field, Bson.doc("k", uid));
        pull.put("chat_social.GiftSentDays", Bson.doc("k", uid));
        pull.put("chat_social.Gifts", Bson.doc("SenderId", uid));
        pull.put("dorm.visits", Bson.doc("player_id", uid));
        db.update("players", Bson.doc(), Bson.doc("$pull", pull), true);
        for (String ranking : new String[] {"boss_inshot_rank_entries", "transfinite_tower_rank_entries", "same_color_game_rank_entries"})
            db.delete(ranking, Bson.doc("player_id", uid), true);
        for (String owned : new String[] {"characters", "inventory", "stages"})
            db.delete(owned, Bson.doc("uid", uid), true);
        db.delete("players", Bson.doc("player_data.id", uid), true);
        db.delete("accounts", Bson.doc("username", username), true);
    }

    // ---- guilds -------------------------------------------------------------------------------------------------

    private static final int GUILD_ATTEMPTS = 5;

    /**
     * Takes the player out of every guild. The server saves guilds with a version check, so this does too: a guild
     * that changed since it was read is read again, and the deletion stops if it keeps changing.
     */
    private static void removeFromGuilds(Db db, long uid) throws IOException {
        for (Map<String, Object> listed : db.find("guilds", Bson.doc(), null, null)) {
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
                if (done) break;
                if (attempt >= GUILD_ATTEMPTS) throw new IOException("A guild kept changing while it was being updated");
                List<Map<String, Object>> again = db.find("guilds", Bson.doc("_id", id), null, null);
                if (again.isEmpty()) break;
                guild = again.get(0);
            }
        }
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

    // ---- helpers ------------------------------------------------------------------------------------------------

    private static String randomHex() {
        byte[] bytes = new byte[32];
        RANDOM.nextBytes(bytes);
        StringBuilder out = new StringBuilder();
        for (byte b : bytes) out.append(String.format(Locale.ROOT, "%02x", b & 0xFF));
        return out.toString();
    }
}
