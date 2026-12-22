package jp.cradle.link;

import android.app.Activity;
import android.content.Intent;

import java.io.IOException;
import java.util.List;
import java.util.Map;
import java.util.concurrent.atomic.AtomicBoolean;

/**
 * Opens the database tool for the player. The server writes a fresh token into its own database at each start
 * ({@code dbtool_access}, record {@code server}); the launcher already signs in to that database with the local
 * credential, so it reads the token there and hands it to {@link DbToolActivity}. The token never goes to a log.
 */
final class DbToolAccess {
    static final String COLLECTION = "dbtool_access";
    static final String RECORD = "server";
    /** The port the Android server serves HTTP on; a record for another port is from some other server. */
    static final int HTTP_PORT = 8080;
    private static final String HOST = "127.0.0.1";
    private static final int PORT = 27017;
    private static final String DATABASE = "asc_net";
    private static final int TIMEOUT_MS = 4000;
    private static final AtomicBoolean opening = new AtomicBoolean();

    private DbToolAccess() { }

    /** The token of the running server, or null when there is none (an older server, or one still starting). */
    static String token(PlayerAccounts.Db db) throws IOException {
        List<Map<String, Object>> found = db.find(COLLECTION, Bson.doc("_id", RECORD), null, Bson.doc("token", 1, "http_port", 1));
        if (found.isEmpty()) {
            LogDetail.event("dbtool", "no access record: the server has not published a token");
            return null;
        }
        Map<String, Object> record = found.get(0);
        Object port = record.get("http_port");
        if (port instanceof Number && ((Number) port).intValue() != HTTP_PORT) {
            LogDetail.event("dbtool", "access record is for HTTP port " + ((Number) port).intValue() + ", not " + HTTP_PORT);
            return null;
        }
        Object token = record.get("token");
        if (!(token instanceof String) || !DbToolLink.validToken((String) token)) {
            LogDetail.event("dbtool", "access record token is " + (token == null ? "missing" : "malformed"));
            return null;
        }
        return (String) token;
    }

    /** Signs in to the local database and reads the token; blocking, so never on the UI thread. */
    static String read(String password) throws IOException {
        if (password == null || !password.matches("[0-9a-f]{64}")) throw new IOException("Android database credential is unavailable");
        try (MongoClient client = new MongoClient(HOST, PORT, DATABASE, TIMEOUT_MS)) {
            client.authenticateLocal(password);
            return token(client);
        }
    }

    /**
     * Reads the token in the background, then opens the tool for a result ({@link DbToolActivity#EXTRA_RESTART}).
     * A second tap while the first read runs does nothing. {@code unavailable} runs on the UI thread when no token
     * could be read, so the caller can show its one next step.
     */
    static void open(Activity activity, String password, int requestCode, Runnable unavailable) {
        if (!opening.compareAndSet(false, true)) {
            LogDetail.event("dbtool", "open ignored: already opening");
            return;
        }
        long started = LogDetail.now();
        Thread reader = new Thread(() -> {
            String token = null;
            try {
                token = read(password);
            } catch (IOException | RuntimeException error) {
                LogDetail.event("dbtool", "token read failed: " + LogDetail.brief(error));
            }
            String found = token;
            activity.runOnUiThread(() -> {
                opening.set(false);
                LogDetail.event("dbtool", "token " + (found != null ? "read" : "unavailable") + " in " + (LogDetail.now() - started) + " ms");
                if (activity.isFinishing() || activity.isDestroyed()) return;
                if (found == null) {
                    unavailable.run();
                    return;
                }
                activity.startActivityForResult(new Intent(activity, DbToolActivity.class).putExtra(DbToolActivity.EXTRA_TOKEN, found),
                    requestCode);
            });
        }, "dbtool-open");
        reader.setDaemon(true);
        reader.start();
    }
}
