package jp.cradle.link;

import java.io.IOException;
import java.security.SecureRandom;
import java.util.ArrayList;
import java.util.List;
import java.util.Locale;
import java.util.Map;

/**
 * The accounts in the game server's database, read and written directly: which one the game signs in as, adding one,
 * and deleting one with everything that refers to it. The server only needs MongoDB to be up.
 */
final class PlayerAccounts {
    private static final String HOST = "127.0.0.1";
    private static final int PORT = 27017;
    private static final String DATABASE = "asc_net";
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
        try (MongoClient client = new MongoClient(HOST, PORT, DATABASE, DELETE_TIMEOUT_MS)) {
            delete(client, username);
        }
    }

    private static MongoClient open() throws IOException {
        return new MongoClient(HOST, PORT, DATABASE, TIMEOUT_MS);
    }

    // ---- operations on a database -------------------------------------------------------------------------------

    private static List<Map<String, Object>> accounts(Db db) throws IOException {
        return db.find("accounts", Bson.doc(), Bson.doc("androidLastUsed", -1, "uid", -1),
            Bson.doc("username", 1, "uid", 1, "androidLastUsed", 1));
    }

    private static long used(Map<String, Object> account) {
        Long value = Bson.asLong(account.get("androidLastUsed"));
        return value == null ? 0 : value;
    }

    static Listing list(Db db) throws IOException {
        List<Map<String, Object>> rows = accounts(db);
        List<String> users = new ArrayList<>();
        List<Long> uids = new ArrayList<>();
        List<Object> ids = new ArrayList<>();
        String current = "";
        for (Map<String, Object> row : rows) {
            Object name = row.get("username");
            Long uid = Bson.asLong(row.get("uid"));
            if (!(name instanceof String) || uid == null) continue;
            if (users.isEmpty() && used(row) > 0) current = (String) name;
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
        if (db.update("accounts", Bson.doc("username", username), Bson.doc("$set", Bson.doc("androidLastUsed", now())), false) < 1)
            throw new Refused(Refused.MISSING);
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
            db.insert("accounts", Bson.doc("uid", uid, "username", name, "password", randomHex(), "token", randomHex(),
                "androidLastUsed", now()));
        } catch (MongoClient.CommandException duplicate) {
            // The unique index on the username is the only one a name can break; a UID clash is a database problem.
            if (duplicate.code == 11000 && String.valueOf(duplicate.getMessage()).contains("username")) throw new Refused(Refused.TAKEN);
            throw duplicate;
        }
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
        if (list(db).current.equals(username)) throw new Refused(Refused.CURRENT);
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
            for (int attempt = 1; mentions(guild, uid); attempt++) {
                Long previous = Bson.asLong(guild.get("version"));
                Map<String, Object> filter = Bson.doc("_id", id,
                    "version", previous == null ? Bson.doc("$exists", false) : (Object) previous);
                Map<String, Object> scrubbed = scrubGuild(guild, uid);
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

    /** Whether the player appears anywhere in the guild document. */
    static boolean mentions(Map<String, Object> guild, long uid) {
        Long leader = Bson.asLong(guild.get("leader_id"));
        return (leader != null && leader == uid) || !equal(scrubFields(guild, uid, false), guild);
    }

    private static boolean equal(Object a, Object b) {
        if (a == b) return true;
        if (a == null || b == null) return false;
        if (a instanceof Map && b instanceof Map) {
            Map<?, ?> left = (Map<?, ?>) a;
            Map<?, ?> right = (Map<?, ?>) b;
            if (left.size() != right.size()) return false;
            for (Map.Entry<?, ?> entry : left.entrySet())
                if (!right.containsKey(entry.getKey()) || !equal(entry.getValue(), right.get(entry.getKey()))) return false;
            return true;
        }
        if (a instanceof List && b instanceof List) {
            List<?> left = (List<?>) a;
            List<?> right = (List<?>) b;
            if (left.size() != right.size()) return false;
            for (int index = 0; index < left.size(); index++) if (!equal(left.get(index), right.get(index))) return false;
            return true;
        }
        if (a instanceof Bson.Raw && b instanceof Bson.Raw) {
            return ((Bson.Raw) a).type == ((Bson.Raw) b).type && java.util.Arrays.equals(((Bson.Raw) a).bytes, ((Bson.Raw) b).bytes);
        }
        return a.equals(b);
    }

    /**
     * The guild without the player: dropped from member lists, applications, per-player dictionaries and records;
     * leadership goes to the longest-standing member left. Null when nobody else is left, so the guild goes too.
     */
    static Map<String, Object> scrubGuild(Map<String, Object> guild, long uid) {
        List<Long> before = longs(guild.get("member_ids"));
        long leader = Bson.asLong(guild.get("leader_id")) == null ? -1 : Bson.asLong(guild.get("leader_id"));
        Map<String, Object> result = scrubFields(guild, uid, false);
        List<Long> remaining = longs(result.get("member_ids"));
        if (before.contains(uid) && remaining.isEmpty()) return null;
        if (leader == uid) {
            long next = oldest(result, remaining);
            if (next < 0) return null;
            result.put("leader_id", next);
            promote(result.get("members"), next);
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

    @SuppressWarnings("unchecked")
    private static void promote(Object members, long uid) {
        if (!(members instanceof List)) return;
        for (Object pair : (List<Object>) members) {
            if (!(pair instanceof Map) || !Long.valueOf(uid).equals(Bson.asLong(((Map<String, Object>) pair).get("k")))) continue;
            Object state = ((Map<String, Object>) pair).get("v");
            if (state instanceof Map && ((Map<String, Object>) state).containsKey("Rank")) ((Map<String, Object>) state).put("Rank", 1);
        }
    }

    private static final Object REMOVE = new Object();

    /**
     * The value without the player, or {@link #REMOVE} when the value is itself only about the player. Bare numbers in
     * lists and {@code {k, v}} dictionary entries only count as the player inside fields that are about players
     * ({@code inPlayers}), so an item id or a count that happens to equal the UID is left alone.
     */
    @SuppressWarnings("unchecked")
    private static Object scrub(Object value, long uid, boolean inPlayers) {
        if (value instanceof List) {
            List<Object> kept = new ArrayList<>();
            for (Object item : (List<Object>) value) {
                Long number = Bson.asLong(item);
                if (inPlayers && number != null && number == uid) continue;
                Object cleaned = scrub(item, uid, inPlayers);
                if (cleaned == REMOVE) continue;
                kept.add(cleaned);
            }
            return kept;
        }
        if (value instanceof Map) {
            Map<String, Object> document = (Map<String, Object>) value;
            // A dictionary entry {k: player, v: ...} or a record naming the player (player_id, PlayerId, Uid, SenderId) is only about them.
            Long key = Bson.asLong(document.get("k"));
            if (inPlayers && key != null && key == uid && document.containsKey("v")) return REMOVE;
            for (Map.Entry<String, Object> entry : document.entrySet()) {
                Long number = Bson.asLong(entry.getValue());
                if (number != null && number == uid && namesPlayer(entry.getKey()) && !entry.getKey().equals("leader_id")) return REMOVE;
            }
            return scrubFields(document, uid, inPlayers);
        }
        return value;
    }

    private static Map<String, Object> scrubFields(Map<String, Object> document, long uid, boolean inPlayers) {
        Map<String, Object> out = new java.util.LinkedHashMap<>();
        for (Map.Entry<String, Object> entry : document.entrySet()) {
            boolean about = inPlayers || aboutPlayers(entry.getKey());
            // Dictionaries stored with the player id as a field name.
            if (about && entry.getKey().equals(Long.toString(uid))) continue;
            Object cleaned = scrub(entry.getValue(), uid, about);
            if (cleaned != REMOVE) out.put(entry.getKey(), cleaned);
        }
        return out;
    }

    /** Whether a field holds players: member and player lists, applications, invitations, petitions, tourists. */
    private static boolean aboutPlayers(String field) {
        String name = field.toLowerCase(Locale.ROOT);
        for (String word : new String[] {"member", "player", "uid", "tourist", "petitioner", "invite", "applicant", "sender"})
            if (name.contains(word)) return true;
        return false;
    }

    private static boolean namesPlayer(String field) {
        String name = field.toLowerCase(Locale.ROOT).replace("_", "");
        return name.equals("uid") || name.equals("senderid") || name.endsWith("playerid") || name.equals("memberid");
    }

    // ---- helpers ------------------------------------------------------------------------------------------------

    private static long now() {
        return System.currentTimeMillis();
    }

    private static String randomHex() {
        byte[] bytes = new byte[32];
        RANDOM.nextBytes(bytes);
        StringBuilder out = new StringBuilder();
        for (byte b : bytes) out.append(String.format(Locale.ROOT, "%02x", b & 0xFF));
        return out.toString();
    }
}
