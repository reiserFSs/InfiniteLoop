package jp.cradle.link;

import android.content.ContentResolver;
import android.database.Cursor;
import android.net.Uri;
import android.provider.DocumentsContract;

import java.io.ByteArrayOutputStream;
import java.io.InputStream;
import java.io.OutputStream;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.List;
import java.util.Map;

final class LogExport {
    static final int MAX_BYTES = 1 << 20;

    /** Heading, then the file names to look for; when several exist the most recently modified one is used. */
    private static final String[][] SOURCES = {
        {"Server log", "start-cradle.log", "start-cradle.log.tmp"},
        {"Relay log", "relay.log"},
        {"MongoDB log", "mongodb.log"},
        {"Client log (logcat)", "client.log"},
        {"Client log command output", "client-log.log"},
    };

    private LogExport() { }

    static final class Section {
        final String title;
        /** Null when the log does not exist. */
        final byte[] body;

        Section(String title, byte[] body) {
            this.title = title;
            this.body = body;
        }
    }

    /** The lines of a logcat dump that belong to the game: its package, Unity, crashes. */
    static byte[] filterLogcat(String dump, String packageName) {
        StringBuilder kept = new StringBuilder();
        for (String line : dump.split("\n")) {
            if (line.contains(packageName) || line.contains(" Unity ") || line.contains("AndroidRuntime")
                || line.contains(" DEBUG ") || line.contains("libc ")) kept.append(line).append('\n');
        }
        return kept.toString().getBytes(StandardCharsets.UTF_8);
    }

    static String write(ContentResolver resolver, Uri destination, Uri folder, String appEvents) {
        return write(resolver, destination, folder, appEvents, null);
    }

    /** {@code clientLogcat}, when not null, is the client section: it was read just now, unlike a client.log left by Termux. */
    static String write(ContentResolver resolver, Uri destination, Uri folder, String appEvents, byte[] clientLogcat) {
        List<Section> sections = new ArrayList<>();
        Map<String, Document> documents = new HashMap<>();
        String folderNote = "Log folder: not selected";
        if (folder != null) {
            try {
                documents = list(resolver, folder);
                if (!hasAny(documents)) {
                    Document nested = documents.get("InfiniteLoop");
                    if (nested != null && nested.directory) documents = list(resolver, folder, nested.id);
                }
                folderNote = "Log folder: " + (documents.isEmpty() ? "empty" : String.join(", ", new java.util.TreeSet<>(documents.keySet())));
            } catch (Exception error) {
                folderNote = "Log folder: unreadable (" + error.getClass().getSimpleName() + ")";
            }
        }
        appEvents = appEvents + "\n" + folderNote;
        for (String[] source : SOURCES) {
            Document chosen = null;
            for (int index = 1; index < source.length; index++) {
                Document candidate = documents.get(source[index]);
                if (candidate != null && (chosen == null || candidate.modified > chosen.modified)) chosen = candidate;
            }
            byte[] body = null;
            if (chosen != null) {
                try (InputStream in = resolver.openInputStream(DocumentsContract.buildDocumentUriUsingTree(folder, chosen.id))) {
                    if (in != null) body = tail(in, MAX_BYTES);
                } catch (Exception ignored) { }
            }
            if (clientLogcat != null && source[0].startsWith("Client log (logcat)")) body = clientLogcat;
            sections.add(new Section(source[0], body));
        }

        try (OutputStream out = resolver.openOutputStream(destination, "wt")) {
            if (out == null) return "Log export failed";
            out.write(compose(appEvents, sections));
            boolean any = false;
            for (Section section : sections) any |= section.body != null;
            return any ? "Logs exported" : "App log exported";
        } catch (Exception ignored) {
            return "Log export failed";
        }
    }

    private static boolean hasAny(Map<String, Document> documents) {
        for (String[] source : SOURCES) {
            for (int index = 1; index < source.length; index++) if (documents.containsKey(source[index])) return true;
        }
        return false;
    }

    static byte[] compose(String appEvents, List<Section> sections) {
        ByteArrayOutputStream out = new ByteArrayOutputStream();
        write(out, "Infinite Loop diagnostics\n\nApp events\n" + appEvents + "\n");
        for (Section section : sections) {
            write(out, "\n" + section.title + "\n");
            if (section.body == null) {
                write(out, "Unavailable.\n");
            } else {
                out.write(section.body, 0, section.body.length);
                if (section.body.length == 0 || section.body[section.body.length - 1] != '\n') write(out, "\n");
            }
        }
        return out.toByteArray();
    }

    /** The last {@code max} bytes of the stream. */
    static byte[] tail(InputStream in, int max) throws java.io.IOException {
        byte[] buffer = new byte[max * 2];
        int length = 0;
        byte[] chunk = new byte[8192];
        int count;
        while ((count = in.read(chunk)) != -1) {
            if (length + count > buffer.length) {
                int keep = Math.min(length, max);
                System.arraycopy(buffer, length - keep, buffer, 0, keep);
                length = keep;
            }
            System.arraycopy(chunk, 0, buffer, length, count);
            length += count;
        }
        int size = Math.min(length, max);
        byte[] result = new byte[size];
        System.arraycopy(buffer, length - size, result, 0, size);
        return result;
    }

    private static void write(ByteArrayOutputStream out, String text) {
        byte[] bytes = text.getBytes(StandardCharsets.UTF_8);
        out.write(bytes, 0, bytes.length);
    }

    private static final class Document {
        final String id;
        final long modified;
        final boolean directory;

        Document(String id, long modified, boolean directory) {
            this.id = id;
            this.modified = modified;
            this.directory = directory;
        }
    }

    private static Map<String, Document> list(ContentResolver resolver, Uri folder) {
        return list(resolver, folder, DocumentsContract.getTreeDocumentId(folder));
    }

    private static Map<String, Document> list(ContentResolver resolver, Uri folder, String parentId) {
        Map<String, Document> documents = new HashMap<>();
        Uri children = DocumentsContract.buildChildDocumentsUriUsingTree(folder, parentId);
        String[] columns = {DocumentsContract.Document.COLUMN_DOCUMENT_ID,
            DocumentsContract.Document.COLUMN_DISPLAY_NAME,
            DocumentsContract.Document.COLUMN_LAST_MODIFIED,
            DocumentsContract.Document.COLUMN_MIME_TYPE};
        try (Cursor cursor = resolver.query(children, columns, null, null, null)) {
            while (cursor != null && cursor.moveToNext()) {
                documents.put(cursor.getString(1), new Document(cursor.getString(0), cursor.getLong(2),
                    DocumentsContract.Document.MIME_TYPE_DIR.equals(cursor.getString(3))));
            }
        }
        return documents;
    }
}
