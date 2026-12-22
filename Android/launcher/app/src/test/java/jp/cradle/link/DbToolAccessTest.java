package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.fail;

import java.io.IOException;
import java.util.ArrayList;
import java.util.List;
import java.util.Map;

import org.junit.Test;

public class DbToolAccessTest {
    private static final String TOKEN = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";

    @Test
    public void theRunningServersTokenIsRead() throws Exception {
        RecordDb db = new RecordDb(Bson.doc("_id", "server", "token", TOKEN, "pid", 4242, "http_port", 8080));
        assertEquals(TOKEN, DbToolAccess.token(db));
        assertEquals("dbtool_access", db.collection);
        assertEquals("server", db.filter.get("_id"));
    }

    @Test
    public void noRecordMeansTheToolIsNotAvailable() throws Exception {
        assertNull(DbToolAccess.token(new RecordDb()));
    }

    @Test
    public void aRecordThatCannotOpenTheToolIsIgnored() throws Exception {
        assertNull(DbToolAccess.token(new RecordDb(Bson.doc("_id", "server", "token", TOKEN, "http_port", 5000))));
        assertNull(DbToolAccess.token(new RecordDb(Bson.doc("_id", "server", "http_port", 8080))));
        assertNull(DbToolAccess.token(new RecordDb(Bson.doc("_id", "server", "token", "short"))));
        assertNull(DbToolAccess.token(new RecordDb(Bson.doc("_id", "server", "token", TOKEN.toUpperCase()))));
        assertNull(DbToolAccess.token(new RecordDb(Bson.doc("_id", "server", "token", 12345L))));
        // An older server that wrote no port still serves the tool on the Android port.
        assertEquals(TOKEN, DbToolAccess.token(new RecordDb(Bson.doc("_id", "server", "token", TOKEN))));
    }

    @Test
    public void aMissingCredentialIsRefusedWithoutConnecting() {
        for (String password : new String[] {null, "", "not-hex", "ABCDEF"}) {
            try {
                DbToolAccess.read(password);
                fail("accepted " + password);
            } catch (IOException expected) {
                assertEquals("Android database credential is unavailable", expected.getMessage());
            }
        }
    }

    private static final class RecordDb implements PlayerAccounts.Db {
        final List<Map<String, Object>> records = new ArrayList<>();
        String collection;
        Map<String, Object> filter;

        @SafeVarargs
        RecordDb(Map<String, Object>... records) {
            for (Map<String, Object> record : records) this.records.add(record);
        }

        @Override
        public List<Map<String, Object>> find(String collection, Map<String, Object> filter, Map<String, Object> sort,
                                              Map<String, Object> projection) {
            this.collection = collection;
            this.filter = filter;
            return records;
        }

        @Override
        public long update(String collection, Map<String, Object> filter, Map<String, Object> update, boolean multi) {
            throw new AssertionError("the token is only read");
        }

        @Override
        public void upsert(String collection, Map<String, Object> filter, Map<String, Object> update) {
            throw new AssertionError("the token is only read");
        }

        @Override
        public long delete(String collection, Map<String, Object> filter, boolean multi) {
            throw new AssertionError("the token is only read");
        }

        @Override
        public boolean replace(String collection, Map<String, Object> filter, Map<String, Object> document) {
            throw new AssertionError("the token is only read");
        }
    }
}
