package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;
import static org.junit.Assert.fail;

import java.io.IOException;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.HashMap;
import java.util.List;
import java.util.Map;
import java.util.UUID;

import org.junit.Test;

public class PlayerAccountsTest {
    @Test
    public void editingCredentialsKeepsUidAndSelectedAccount() throws Exception {
        FakeDb db = new FakeDb();
        db.add("accounts", Bson.doc("username", "foki", "uid", 10003234L, "password", "old", "token", "existing"));
        db.add("android_settings", Bson.doc("_id", "selected_account", "uid", 10003234L, "revision", "existing"));
        db.add("players", Bson.doc("player_data", Bson.doc("_id", 10003234L)));
        PlayerAccounts.editCredentials(db, 10003234L, "foki", "foki-new", "simple-test-password".toCharArray());
        Map<String, Object> account = db.of("accounts").get(0);
        assertEquals("foki-new", account.get("username"));
        assertEquals(10003234L, account.get("uid"));
        String[] hash = ((String) account.get("password")).split("\\$", -1);
        assertEquals("pbkdf2-sha256", hash[0]);
        assertEquals("100000", hash[1]);
        var decoder = java.util.Base64.getDecoder();
        var key = new javax.crypto.spec.PBEKeySpec("simple-test-password".toCharArray(), decoder.decode(hash[2]), 100000, 256);
        try {
            byte[] expected = javax.crypto.SecretKeyFactory.getInstance("PBKDF2WithHmacSHA256").generateSecret(key).getEncoded();
            assertTrue(Arrays.equals(expected, decoder.decode(hash[3])));
        } finally {
            key.clearPassword();
        }
        assertEquals(10003234L, db.of("android_settings").get(0).get("uid"));
        assertEquals(1, db.of("players").size());
        assertEquals(List.of("update accounts [$set]"), db.log);
    }

    @Test
    public void editingOnlyLoginIdKeepsExistingPassword() throws Exception {
        FakeDb db = new FakeDb();
        db.add("accounts", Bson.doc("username", "foki", "uid", 4L, "password", "existing"));
        PlayerAccounts.editCredentials(db, 4L, "foki", "next", new char[0]);
        assertEquals("existing", db.of("accounts").get(0).get("password"));
        assertEquals("next", db.of("accounts").get(0).get("username"));
    }

    @Test
    public void doesNotEditDuplicateOrStaleAccount() throws Exception {
        FakeDb db = new FakeDb();
        db.add("accounts", Bson.doc("username", "foki", "uid", 4L, "password", "existing"));
        db.add("accounts", Bson.doc("username", "taken", "uid", 5L));
        try {
            PlayerAccounts.editCredentials(db, 4L, "foki", "taken", new char[0]);
            fail("Duplicate login ID was accepted");
        } catch (PlayerAccounts.Refused error) {
            assertEquals(PlayerAccounts.Refused.NAME_IN_USE, error.reason);
        }
        try {
            PlayerAccounts.editCredentials(db, 5L, "foki", "next", new char[0]);
            fail("Stale UID was accepted");
        } catch (PlayerAccounts.Refused error) {
            assertEquals(PlayerAccounts.Refused.MISSING, error.reason);
        }
        assertTrue(db.log.isEmpty());
    }

    /** A database in memory: documents per collection, equality / $in / $exists filters, and a log of every write. */
    private static class FakeDb implements PlayerAccounts.Db {
        final Map<String, List<Map<String, Object>>> data = new HashMap<>();
        final List<String> log = new ArrayList<>();
        final List<Map<String, Object>> pulls = new ArrayList<>();

        List<Map<String, Object>> of(String collection) {
            return data.computeIfAbsent(collection, key -> new ArrayList<>());
        }

        void add(String collection, Map<String, Object> document) {
            of(collection).add(document);
        }

        private static Object path(Map<String, Object> document, String field) {
            Object value = document;
            for (String part : field.split("\\.")) {
                if (!(value instanceof Map)) return null;
                value = ((Map<?, ?>) value).get(part);
            }
            return value;
        }

        @SuppressWarnings("unchecked")
        private static boolean matches(Map<String, Object> document, Map<String, Object> filter) {
            for (Map.Entry<String, Object> condition : filter.entrySet()) {
                Object actual = path(document, condition.getKey());
                Object wanted = condition.getValue();
                if (wanted instanceof Map && ((Map<String, Object>) wanted).containsKey("$in")) {
                    boolean found = false;
                    for (Object option : (List<Object>) ((Map<String, Object>) wanted).get("$in"))
                        found |= Bson.asLong(option) != null ? Bson.asLong(option).equals(Bson.asLong(actual)) : option.equals(actual);
                    if (!found) return false;
                } else if (wanted instanceof Map && ((Map<String, Object>) wanted).containsKey("$exists")) {
                    if ((actual != null) != (Boolean) ((Map<String, Object>) wanted).get("$exists")) return false;
                } else if (Bson.asLong(wanted) != null) {
                    if (!Bson.asLong(wanted).equals(Bson.asLong(actual))) return false;
                } else if (!wanted.equals(actual)) {
                    return false;
                }
            }
            return true;
        }

        @Override
        public List<Map<String, Object>> find(String collection, Map<String, Object> filter, Map<String, Object> sort, Map<String, Object> projection) {
            List<Map<String, Object>> rows = new ArrayList<>();
            for (Map<String, Object> row : of(collection)) if (matches(row, filter)) rows.add(row);
            if (sort != null) {
                rows.sort((a, b) -> {
                    for (Map.Entry<String, Object> key : sort.entrySet()) {
                        long left = Bson.asLong(a.get(key.getKey())) == null ? 0 : Bson.asLong(a.get(key.getKey()));
                        long right = Bson.asLong(b.get(key.getKey())) == null ? 0 : Bson.asLong(b.get(key.getKey()));
                        int order = Long.compare(left, right) * (Bson.asLong(key.getValue()) < 0 ? -1 : 1);
                        if (order != 0) return order;
                    }
                    return 0;
                });
            }
            return rows;
        }

        @Override
        @SuppressWarnings("unchecked")
        public long update(String collection, Map<String, Object> filter, Map<String, Object> update, boolean multi) {
            long matched = 0;
            for (Map<String, Object> row : of(collection)) {
                if (!matches(row, filter)) continue;
                matched++;
                Object set = update.get("$set");
                if (set instanceof Map) row.putAll((Map<String, Object>) set);
                if (!multi) break;
            }
            if (update.get("$pull") instanceof Map) pulls.add((Map<String, Object>) update.get("$pull"));
            log.add("update " + collection + " " + update.keySet());
            return matched;
        }

        @Override
        @SuppressWarnings("unchecked")
        public void upsert(String collection, Map<String, Object> filter, Map<String, Object> update) {
            if (update(collection, filter, update, false) != 0) return;
            Map<String, Object> document = new HashMap<>(filter);
            document.putAll((Map<String, Object>) update.get("$set"));
            add(collection, document);
        }

        @Override
        public long delete(String collection, Map<String, Object> filter, boolean multi) {
            long removed = 0;
            List<Map<String, Object>> rows = of(collection);
            for (int index = 0; index < rows.size(); ) {
                if (matches(rows.get(index), filter) && (multi || removed == 0)) {
                    rows.remove(index);
                    removed++;
                } else {
                    index++;
                }
            }
            log.add("delete " + collection);
            return removed;
        }

        @Override
        public boolean replace(String collection, Map<String, Object> filter, Map<String, Object> document) {
            List<Map<String, Object>> rows = of(collection);
            for (int index = 0; index < rows.size(); index++) {
                if (matches(rows.get(index), filter)) {
                    rows.set(index, document);
                    log.add("replace " + collection);
                    return true;
                }
            }
            return false;
        }

    }

    private static Map<String, Object> account(String name, long uid, long used) {
        Map<String, Object> out = Bson.doc("username", name, "uid", uid, "password", "p", "token", "t");
        if (used > 0) out.put("androidLastUsed", used);
        return out;
    }

    private static Map<String, Object> player(long uid, String name) {
        return Bson.doc("player_data", Bson.doc("id", (int) uid, "name", name), "social", Bson.doc());
    }

    private static FakeDb threeAccounts() {
        FakeDb db = new FakeDb();
        db.add("accounts", account("test", 10003232, 0));
        db.add("accounts", account("second", 10003233, 100));
        db.add("accounts", account("third", 10003234, 500));
        db.add("android_settings", Bson.doc("_id", "selected_account", "uid", 10003234L));
        db.add("players", player(10003233, "Commandant"));
        db.add("players", player(10003234, "オラクル"));
        return db;
    }

    @Test
    public void theSelectedUidDeterminesCurrentWithItsPlayerName() throws IOException {
        PlayerAccounts.Listing listing = PlayerAccounts.list(threeAccounts());
        assertEquals("third", listing.current);
        assertEquals(Arrays.asList("third", "second", "test"), listing.users);
        assertEquals(Arrays.asList(10003234L, 10003233L, 10003232L), listing.uids);
        assertEquals(Arrays.asList("オラクル", "Commandant", ""), listing.names);
        assertEquals("オラクル · UID 10003234 · 最後に使用",
            PlayerAccounts.label(listing, 0, "%1$s · UID %2$d", "%1$s · UID %2$d · 最後に使用"));
        assertEquals("test · UID 10003232", PlayerAccounts.label(listing, 2, "%1$s · UID %2$d", "%1$s · UID %2$d · 最後に使用"));
    }

    @Test
    public void noAccountIsCurrentWithoutASelectedUid() throws IOException {
        FakeDb db = new FakeDb();
        db.add("accounts", account("only", 10000001, Long.MAX_VALUE));
        assertEquals("", PlayerAccounts.list(db).current);
        assertEquals("", PlayerAccounts.list(new FakeDb()).current);
    }

    @Test
    public void selectingWritesTheUidAndRefusesUnknownOnes() throws IOException {
        FakeDb db = threeAccounts();
        PlayerAccounts.select(db, "test");
        assertEquals("test", PlayerAccounts.list(db).current);
        try {
            PlayerAccounts.select(db, "missing");
            fail("Selected an account that does not exist");
        } catch (PlayerAccounts.Refused refused) {
            assertEquals(PlayerAccounts.Refused.MISSING, refused.reason);
        }
        assertEquals("test", PlayerAccounts.list(db).current);
    }

    @Test
    public void eachSelectionReplacesTheRevisionIncludingReturningToAnAccount() throws IOException {
        FakeDb db = threeAccounts();
        Map<String, Object> selected = db.of("android_settings").get(0);
        assertFalse(selected.containsKey("revision"));
        PlayerAccounts.select(db, "test");
        String first = (String) selected.get("revision");
        assertEquals(first, UUID.fromString(first).toString());
        assertEquals(10003232L, selected.get("uid"));
        PlayerAccounts.select(db, "second");
        String second = (String) selected.get("revision");
        assertFalse(first.equals(second));
        assertEquals(10003233L, selected.get("uid"));
        PlayerAccounts.select(db, "test");
        String third = (String) selected.get("revision");
        assertFalse(first.equals(third));
        assertFalse(second.equals(third));
        assertEquals(10003232L, selected.get("uid"));
        PlayerAccounts.select(db, "test");
        assertFalse(third.equals(selected.get("revision")));
        try {
            PlayerAccounts.select(db, "missing");
            fail("Selected an account that does not exist");
        } catch (PlayerAccounts.Refused expected) {
            assertEquals(PlayerAccounts.Refused.MISSING, expected.reason);
        }
        assertEquals("test", PlayerAccounts.list(db).current);
    }

    @Test
    public void selectionWritesUidAndRevisionInOneUpdate() throws IOException {
        FakeDb db = new FakeDb() {
            @Override
            public void upsert(String collection, Map<String, Object> filter, Map<String, Object> update) {
                assertEquals("android_settings", collection);
                assertEquals(Bson.doc("_id", "selected_account"), filter);
                assertEquals(1, update.size());
                Map<?, ?> values = (Map<?, ?>) update.get("$set");
                assertEquals(2, values.size());
                assertEquals(123L, values.get("uid"));
                assertNotNull(UUID.fromString((String) values.get("revision")));
                super.upsert(collection, filter, update);
            }
        };
        db.add("accounts", account("a", 123L, 0));
        PlayerAccounts.select(db, "a");
        assertEquals("a", PlayerAccounts.list(db).current);
    }

    @Test
    public void validNamesAreNonBlankWithoutControlCharacters() {
        assertTrue(PlayerAccounts.validName("オラクル"));
        assertTrue(PlayerAccounts.validName("a b"));
        assertFalse(PlayerAccounts.validName(" "));
        assertFalse(PlayerAccounts.validName("a\nb"));
    }

    @Test
    public void theAccountInUseCannotBeDeleted() throws IOException {
        FakeDb db = threeAccounts();
        try {
            PlayerAccounts.delete(db, "third");
            fail("Deleted the current account");
        } catch (PlayerAccounts.Refused refused) {
            assertEquals(PlayerAccounts.Refused.CURRENT, refused.reason);
        }
        try {
            PlayerAccounts.delete(db, "missing");
            fail("Deleted an account that does not exist");
        } catch (PlayerAccounts.Refused refused) {
            assertEquals(PlayerAccounts.Refused.MISSING, refused.reason);
        }
        assertEquals(3, db.of("accounts").size());
        assertTrue(db.log.isEmpty());
    }

    @Test
    public void deletingRemovesTheAccountItsDataItsRankingsAndEveryReference() throws IOException {
        FakeDb db = threeAccounts();
        db.add("characters", Bson.doc("uid", 10003233L));
        db.add("characters", Bson.doc("uid", 10003234L));
        db.add("inventory", Bson.doc("uid", 10003233L));
        db.add("stages", Bson.doc("uid", 10003233L));
        db.add("boss_inshot_rank_entries", Bson.doc("player_id", 10003233L));
        db.add("transfinite_tower_rank_entries", Bson.doc("player_id", 10003233L));
        db.add("same_color_game_rank_entries", Bson.doc("player_id", 10003234L));
        PlayerAccounts.delete(db, "second");

        assertEquals(Arrays.asList("third", "test"), PlayerAccounts.list(db).users);
        assertEquals(1, db.of("players").size());
        assertEquals(1, db.of("characters").size());
        assertEquals(0, db.of("inventory").size());
        assertEquals(0, db.of("stages").size());
        assertEquals(0, db.of("boss_inshot_rank_entries").size());
        assertEquals(0, db.of("transfinite_tower_rank_entries").size());
        assertEquals(1, db.of("same_color_game_rank_entries").size());
        // The marked account row goes last so recovery can replay the earlier work.
        assertEquals("delete accounts", db.log.get(db.log.size() - 1));
        assertTrue(db.log.contains("update players [$pull]"));
    }

    @Test
    public void otherPlayersForgetTheDeletedOneInTheirSocialRecords() throws IOException {
        FakeDb db = threeAccounts();
        PlayerAccounts.delete(db, "second");
        assertEquals(1, db.pulls.size());
        Map<String, Object> pull = db.pulls.get(0);
        for (String field : new String[] {"social.Friends", "social.Applications", "social.Remarks", "social.Blocked",
            "social.Refused", "social.Deleted", "chat_social.GiftSentDays"})
            assertEquals(field, Bson.doc("k", 10003233L), pull.get(field));
        assertEquals(Bson.doc("SenderId", 10003233L), pull.get("chat_social.Gifts"));
        assertEquals(Bson.doc("player_id", 10003233L), pull.get("dorm.visits"));
    }

    private static Map<String, Object> guild(long leader, long... members) {
        List<Object> ids = new ArrayList<>();
        List<Object> pairs = new ArrayList<>();
        long joined = 100;
        for (long member : members) {
            ids.add(member);
            pairs.add(Bson.doc("k", member, "v", Bson.doc("Rank", member == leader ? 1 : 4, "JoinedAt", joined)));
            joined += 10;
        }
        return Bson.doc("_id", 7L, "name", "g", "leader_id", leader, "version", 3L, "member_ids", ids, "members", pairs,
            "pending_membership_changes", Bson.list(), "applications", Bson.list());
    }

    @Test
    @SuppressWarnings("unchecked")
    public void aMemberIsRemovedEverywhereInTheGuild() {
        Map<String, Object> source = guild(1, 1, 2, 3);
        source.put("applications", Bson.list(Bson.doc("player_id", 3L, "created_at", 1L), Bson.doc("player_id", 9L, "created_at", 2L)));
        source.put("pending_membership_changes", Bson.list(3L, 4L));
        source.put("TouristExpiresAt", Bson.list(Bson.doc("k", 3L, "v", 1L), Bson.doc("k", 8L, "v", 2L)));
        Map<String, Object> result = PlayerAccounts.scrubGuild(source, 3);
        assertNotNull(result);
        assertEquals(Arrays.asList(1L, 2L), result.get("member_ids"));
        assertEquals(2, ((List<Object>) result.get("members")).size());
        assertEquals(1, ((List<Object>) result.get("applications")).size());
        assertEquals(Arrays.asList(4L), result.get("pending_membership_changes"));
        assertEquals(1, ((List<Object>) result.get("TouristExpiresAt")).size());
        assertEquals(Long.valueOf(1), result.get("leader_id"));
        assertEquals("g", result.get("name"));
        assertTrue(PlayerAccounts.mentions(source, 3));
        assertFalse(PlayerAccounts.mentions(result, 3));
    }

    @Test
    @SuppressWarnings("unchecked")
    public void theLeaderHandsOverToTheOldestRemainingMember() {
        Map<String, Object> source = guild(1, 1, 2, 3);
        // Member 3 joined before member 2.
        ((Map<String, Object>) ((Map<String, Object>) ((List<Object>) source.get("members")).get(2)).get("v")).put("JoinedAt", 50L);
        Map<String, Object> result = PlayerAccounts.scrubGuild(source, 1);
        assertEquals(Long.valueOf(3), result.get("leader_id"));
        Map<String, Object> promoted = (Map<String, Object>) ((Map<String, Object>) ((List<Object>) result.get("members")).get(1)).get("v");
        assertEquals(3L, (long) Bson.asLong(((Map<String, Object>) ((List<Object>) result.get("members")).get(1)).get("k")));
        assertEquals(Integer.valueOf(1), promoted.get("Rank"));
    }

    @Test
    public void numbersThatOnlyEqualTheUidInUnrelatedFieldsAreKept() {
        Map<String, Object> source = guild(1, 1, 2);
        source.put("creation_costs", Bson.list(Bson.doc("k", 2L, "v", 50), Bson.doc("k", 3L, "v", 2)));
        source.put("icon_list", Bson.list(1, 2, 3));
        Map<String, Object> result = PlayerAccounts.scrubGuild(source, 2);
        assertEquals(source.get("creation_costs"), result.get("creation_costs"));
        assertEquals(source.get("icon_list"), result.get("icon_list"));
        assertEquals(Arrays.asList(1L), result.get("member_ids"));
    }

    @Test
    public void aGuildWithNobodyElseIsDeleted() {
        assertNull(PlayerAccounts.scrubGuild(guild(5, 5), 5));
        assertNotNull(PlayerAccounts.scrubGuild(guild(5, 5, 6), 6));
    }

    @Test
    public void guildsThatDoNotMentionThePlayerAreLeftAlone() throws IOException {
        FakeDb db = threeAccounts();
        db.add("guilds", guild(1, 1, 2));
        db.add("guilds", guild(10003233, 10003233, 4));
        db.of("guilds").get(1).put("_id", 8L);
        PlayerAccounts.delete(db, "second");
        assertEquals(2, db.of("guilds").size());
        assertTrue(db.log.contains("replace guilds"));
        assertEquals(1, db.log.stream().filter("replace guilds"::equals).count());
        Map<String, Object> changed = db.of("guilds").get(1);
        assertEquals(Long.valueOf(4), Bson.asLong(changed.get("leader_id")));
        assertEquals(Long.valueOf(4), Bson.asLong(changed.get("version")));
    }

    private static Map<String, Object> warRound(boolean includePlayer2) {
        List<Object> ids = includePlayer2 ? Bson.list(2L, 3L) : Bson.list(3L);
        List<Object> entries = includePlayer2 ? Bson.list(Bson.doc("k", 2L, "v", 2), Bson.doc("k", 3L, "v", 2))
            : Bson.list(Bson.doc("k", 3L, "v", 2));
        List<Object> stations = Bson.list(Bson.doc("PlayerId", 3L, "NodeId", 2));
        if (includePlayer2) stations.add(Bson.doc("PlayerId", 2L, "NodeId", 2));
        return Bson.doc("RoundId", 2, "Nodes", Bson.list(Bson.doc("Uid", 2, "CurMember", 2)),
            "Monsters", Bson.list(Bson.doc("Uid", 2, "MonsterId", 2)),
            "Reinforcements", Bson.list(Bson.doc("Uid", 2, "SupportedPlayerIds", ids)),
            "AttackPlan", Bson.list(2), "PlayerNodes", entries, "DefenseDic", entries,
            "Stations", stations, "RewardParticipants", ids, "Settlement", Bson.doc("CurMember", ids));
    }

    @Test
    public void deletingPlayer2DoesNotWriteAGuildWithOnlyMatchingEntityUids() throws IOException {
        FakeDb db = new FakeDb();
        db.add("accounts", account("player2", 2, 0));
        Map<String, Object> source = guild(1, 1, 3);
        source.put("war", Bson.doc("Rounds", Bson.list(warRound(false))));
        db.add("guilds", source);

        PlayerAccounts.delete(db, "player2");

        assertEquals(1, db.of("guilds").size());
        assertEquals(3L, db.of("guilds").get(0).get("version"));
        assertEquals(Bson.doc("Rounds", Bson.list(warRound(false))), db.of("guilds").get(0).get("war"));
        assertFalse(db.log.contains("replace guilds"));
        assertFalse(db.log.contains("delete guilds"));
        assertFalse(PlayerAccounts.mentions(source, 2));
    }

    @Test
    public void deletingPlayer2RemovesOnlyConfirmedPlayerReferences() throws IOException {
        FakeDb db = new FakeDb();
        db.add("accounts", account("player2", 2, 0));
        Map<String, Object> source = guild(1, 1, 3);
        source.put("war", Bson.doc("Rounds", Bson.list(warRound(true), warRound(false))));
        source.put("ContributionDays", Bson.list(Bson.doc("k", 2L, "v", 6), Bson.doc("k", 3L, "v", 2)));
        source.put("MemberContributionDays", Bson.list(Bson.doc("PlayerId", 2L), Bson.doc("PlayerId", 3L)));
        source.put("Wishes", Bson.list(Bson.doc("PlayerId", 2L, "Donors", Bson.list(3L)),
            Bson.doc("PlayerId", 3L, "ItemId", 2, "Donors", Bson.list(2L, 1L))));
        source.put("Invites", Bson.list(Bson.doc("PlayerId", 2L, "InviterId", 1L),
            Bson.doc("PlayerId", 4L, "InviterId", 2L), Bson.doc("PlayerId", 5L, "InviterId", 3L)));
        source.put("FuturePlayerData", Bson.doc("PlayerId", 2L, "Uid", 2));
        db.add("guilds", source);

        assertTrue(PlayerAccounts.mentions(source, 2));
        PlayerAccounts.delete(db, "player2");

        Map<String, Object> result = db.of("guilds").get(0);
        assertEquals(4L, result.get("version"));
        assertEquals(Bson.doc("Rounds", Bson.list(warRound(false), warRound(false))), result.get("war"));
        assertEquals(Bson.list(Bson.doc("k", 3L, "v", 2)), result.get("ContributionDays"));
        assertEquals(Bson.list(Bson.doc("PlayerId", 3L)), result.get("MemberContributionDays"));
        assertEquals(Bson.list(Bson.doc("PlayerId", 3L, "ItemId", 2, "Donors", Bson.list(1L))), result.get("Wishes"));
        assertEquals(Bson.list(Bson.doc("PlayerId", 5L, "InviterId", 3L)), result.get("Invites"));
        assertEquals(source.get("FuturePlayerData"), result.get("FuturePlayerData"));
        assertFalse(PlayerAccounts.mentions(result, 2));
        assertEquals(1, db.log.stream().filter("replace guilds"::equals).count());
    }

    /** A database whose guilds change under the launcher a given number of times before it can write. */
    private static final class BusyDb extends FakeDb {
        int conflicts;

        @Override
        public boolean replace(String collection, Map<String, Object> filter, Map<String, Object> document) {
            if (conflicts > 0) {
                conflicts--;
                // The server saved the guild meanwhile: its version moved on.
                Map<String, Object> row = of(collection).get(0);
                row.put("version", Bson.asLong(row.get("version")) + 1);
                row.put("name", "changed by the server");
            }
            return super.replace(collection, filter, document);
        }
    }

    private static BusyDb twoAccountsAndAGuild() {
        BusyDb db = new BusyDb();
        db.add("accounts", account("a", 1, 5));
        db.add("accounts", account("b", 2, 0));
        db.add("guilds", guild(1, 1, 2));
        return db;
    }

    @Test
    public void aGuildThatChangedMeanwhileIsReadAgainAndTheServersChangeIsKept() throws IOException {
        BusyDb db = twoAccountsAndAGuild();
        db.conflicts = 1;
        PlayerAccounts.delete(db, "b");
        Map<String, Object> guild = db.of("guilds").get(0);
        assertEquals("changed by the server", guild.get("name"));
        assertEquals(Arrays.asList(1L), guild.get("member_ids"));
        assertEquals(Long.valueOf(5), Bson.asLong(guild.get("version")));
        assertEquals(1, db.of("accounts").size());
    }

    @Test
    public void aGuildThatKeepsChangingStopsTheDeletionBeforeTheAccountGoes() throws IOException {
        BusyDb db = twoAccountsAndAGuild();
        db.conflicts = 100;
        try {
            PlayerAccounts.delete(db, "b");
            fail("Went on after losing every update");
        } catch (IOException expected) {
            assertEquals(2, db.of("accounts").size());
            assertEquals(Boolean.TRUE, db.of("accounts").get(1).get("deletion_pending"));
            assertFalse(PlayerAccounts.list(db).users.contains("b"));
        }
        db.conflicts = 0;
        try {
            PlayerAccounts.recover(db);
            PlayerAccounts.recover(db);
        } catch (IOException error) {
            throw new AssertionError(error);
        }
        assertEquals(Arrays.asList("a"), db.of("accounts").stream().map(row -> row.get("username")).collect(java.util.stream.Collectors.toList()));
    }
}
