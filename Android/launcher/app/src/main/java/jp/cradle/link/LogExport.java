package jp.cradle.link;

import android.content.ContentResolver;
import android.content.res.AssetFileDescriptor;
import android.database.Cursor;
import android.net.Uri;
import android.provider.DocumentsContract;

import java.io.ByteArrayOutputStream;
import java.io.InputStream;
import java.io.FileInputStream;
import java.io.OutputStream;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.List;
import java.util.Map;

final class LogExport {
    static final int MAX_BYTES = 4 << 20;

    /** Heading, then the file names to look for; when several exist the most recently modified one is used. */
    private static final String[][] SOURCES = {
        {"Server log", "start-cradle.log", "start-cradle.log.tmp"},
        {"Relay log", "relay.log"},
        {"Outbound proxy log", "outbound-proxy.log"},
        {"Online play log", "p2p.log"},
        {"MongoDB log", "mongodb.log"},
        {"Client log (logcat)", "client.log"},
        {"Client log command output", "client-log.log"},
        {"Server install log", "install.log", "install.log.tmp"},
        {"MOD apply log", "mod-apply.log"},
        {"CDN apply log", "cdn-apply.log"},
        {"Game file check log", "cdn-audit.log"},
    };

    private LogExport() { }

    static final class Section {
        final String title;
        /** Null when the log does not exist. */
        final byte[] body;
        /** The file it was read from, or null; runtime logs among them go into the digest. */
        final String name;

        Section(String title, byte[] body) {
            this(title, body, null);
        }

        Section(String title, byte[] body, String name) {
            this.title = title;
            this.body = body;
            this.name = name;
        }
    }

    static byte[] filterLogcat(String dump, String pid) {
        StringBuilder kept = new StringBuilder();
        for (String line : dump.split("\n")) {
            String[] fields = line.trim().split("\\s+", 6);
            if (fields.length >= 6 && fields[2].equals(pid)) kept.append(line).append('\n');
        }
        return kept.toString().getBytes(StandardCharsets.UTF_8);
    }

    /** The last non-empty line of a small file in the log folder (or its InfiniteLoop subfolder), or null. */
    static String lastLine(ContentResolver resolver, Uri folder, String name, String prefix) {
        return lastLine(resolver, folder, name, prefix, 16384);
    }

    /** Like the above, looking back {@code tailBytes} from the end of the file: package output can bury a marker line. */
    static String lastLine(ContentResolver resolver, Uri folder, String name, String prefix, int tailBytes) {
        String text = tailText(resolver, folder, name, tailBytes);
        return text == null ? null : lastLine(text, prefix);
    }

    static List<String> lines(ContentResolver resolver, Uri folder, String name, String prefix, int tailBytes) {
        String text = tailText(resolver, folder, name, tailBytes);
        return text == null ? new ArrayList<>() : matchingLines(text, prefix);
    }

    private static String tailText(ContentResolver resolver, Uri folder, String name, int tailBytes) {
        if (folder == null) return null;
        try {
            Map<String, Document> documents = list(resolver, folder);
            Document nested = documents.get("InfiniteLoop");
            if (!documents.containsKey(name) && nested != null && nested.directory) documents = list(resolver, folder, nested.id);
            Document document = documents.get(name);
            if (document == null) {
                LogDetail.repeated("export", "read:" + name, "missing", "log folder has no " + name + " (" + documents.size() + " entries)");
                return null;
            }
            String text = new String(readProgress(resolver, folder, document, tailBytes), StandardCharsets.UTF_8);
            LogDetail.recovered("export", "read:" + name, "reading " + name + " from the log folder works again");
            return text;
        } catch (Exception ignored) {
            LogDetail.repeated("export", "read:" + name, ignored.getClass().getName(),
                "reading " + name + " from the log folder failed: " + LogDetail.brief(ignored));
            return null;
        }
    }

    /** The last line of {@code text} that starts with {@code prefix} (any non-empty line when the prefix is empty). */
    static String lastLine(String text, String prefix) {
        List<String> found = matchingLines(text, prefix);
        return found.isEmpty() ? null : found.get(found.size() - 1);
    }

    static List<String> matchingLines(String text, String prefix) {
        // A bare CR ends a line too: curl and apt redraw their progress with it, and the next line is glued behind it.
        List<String> found = new ArrayList<>();
        for (String raw : text.split("\r\n|\n|\r")) {
            String line = raw.trim();
            if (!line.isEmpty() && line.startsWith(prefix)) found.add(line);
        }
        return found;
    }

    static String write(ContentResolver resolver, Uri destination, Uri folder, String appEvents) {
        return write(resolver, destination, folder, appEvents, null);
    }

    /** {@code clientLogcat}, when not null, is the client section: it was read just now, unlike a client.log left by Termux. */
    static String write(ContentResolver resolver, Uri destination, Uri folder, String appEvents, byte[] clientLogcat) {
        long started = LogDetail.now();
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
                LogDetail.event("export", "text export: log folder unreadable: " + LogDetail.throwable(error));
            }
        }
        LogDetail.event("export", "text export: " + folderNote + "; app events " + appEvents.length() + " chars"
            + (clientLogcat == null ? "" : ", fresh client logcat " + LogDetail.bytes(clientLogcat.length)));
        appEvents = appEvents + "\n" + folderNote;
        for (String[] source : SOURCES) {
            Document chosen = null;
            for (int index = 1; index < source.length; index++) {
                Document candidate = documents.get(source[index]);
                if (candidate != null && (chosen == null || candidate.modified > chosen.modified)) chosen = candidate;
            }
            byte[] body = null;
            if (chosen != null) {
                try {
                    body = read(resolver, folder, chosen, MAX_BYTES);
                } catch (Exception ignored) {
                    LogDetail.event("export", "text export: reading " + source[0] + " failed: " + LogDetail.brief(ignored));
                }
            }
            if (clientLogcat != null && source[0].startsWith("Client log (logcat)")) body = clientLogcat;
            LogDetail.event("export", "text export: " + source[0] + " -> " + (chosen == null && body == null ? "not found"
                : (body == null ? "unreadable" : LogDetail.bytes(body.length)) + (chosen == null ? "" : " of " + LogDetail.bytes(chosen.size)
                    + (chosen.size > MAX_BYTES ? " (tail kept)" : ""))));
            sections.add(new Section(source[0], body, chosen == null ? null : source[chosenIndex(source, chosen, documents)]));
        }

        try (OutputStream out = resolver.openOutputStream(destination, "wt")) {
            if (out == null) {
                LogDetail.event("export", "text export failed: the destination could not be opened");
                return "Log export failed";
            }
            byte[] composed = compose(appEvents, sections);
            out.write(composed);
            boolean any = false;
            for (Section section : sections) any |= section.body != null;
            LogDetail.event("export", "text export written: " + LogDetail.bytes(composed.length) + " in " + (LogDetail.now() - started) + " ms");
            return any ? "Logs exported" : "App log exported";
        } catch (Exception ignored) {
            LogDetail.event("export", "text export failed after " + (LogDetail.now() - started) + " ms: " + LogDetail.throwable(ignored));
            return "Log export failed";
        }
    }

    private static int chosenIndex(String[] source, Document chosen, Map<String, Document> documents) {
        for (int index = 1; index < source.length; index++) if (documents.get(source[index]) == chosen) return index;
        return 0;
    }

    private static boolean hasAny(Map<String, Document> documents) {
        for (String name : documents.keySet()) if (name.matches("client-[0-9a-f]{32}\\.log")) return true;
        for (String[] source : SOURCES) {
            for (int index = 1; index < source.length; index++) if (documents.containsKey(source[index])) return true;
        }
        return false;
    }

    /** The text export: the {@link LogDigest} first, then the app events and each log section. */
    static byte[] compose(String appEvents, List<Section> sections) {
        Map<String, String> runtime = new java.util.LinkedHashMap<>();
        for (Section section : sections) {
            if (section.body != null && LogDigest.isRuntimeLog(section.name)) {
                // The digest reads the end of each log, as the zip export does.
                int from = Math.max(0, section.body.length - LogZip.DIGEST_RUNTIME_BYTES);
                runtime.put(section.name, new String(section.body, from, section.body.length - from, StandardCharsets.UTF_8));
            }
        }
        ByteArrayOutputStream out = new ByteArrayOutputStream();
        write(out, "Infinite Loop diagnostics\n\nDigest\n" + LogDigest.build(appEvents, runtime) + "\nApp events\n"
            + LogRedaction.appText(appEvents) + "\n");
        for (Section section : sections) {
            write(out, "\n" + section.title + "\n");
            if (section.body == null) {
                write(out, "Unavailable.\n");
            } else {
                byte[] body = LogRedaction.bytes(section.body, section.name != null && section.name.startsWith("p2p.log") ? section.name : "");
                out.write(body, 0, body.length);
                if (section.body.length == 0 || section.body[section.body.length - 1] != '\n') write(out, "\n");
            }
        }
        return out.toByteArray();
    }

    /** The last {@code max} bytes of the stream. */
    static byte[] tail(InputStream in, int max) throws java.io.IOException {
        if (max <= 0) return new byte[0];
        byte[] buffer = new byte[max];
        int length = 0, position = 0;
        byte[] chunk = new byte[8192];
        int count;
        while ((count = in.read(chunk)) != -1) {
            for (int index = 0; index < count; index++) {
                buffer[position] = chunk[index];
                position = (position + 1) % max;
                if (length < max) length++;
            }
        }
        byte[] result = new byte[length];
        int start = length == max ? position : 0;
        int first = Math.min(length, max - start);
        System.arraycopy(buffer, start, result, 0, first);
        System.arraycopy(buffer, 0, result, first, length - first);
        return result;
    }

    static byte[] tailCompleteLines(InputStream in, int max) throws java.io.IOException {
        return tailCompleteLines(in, max, "");
    }

    static byte[] tailCompleteLines(InputStream in, int max, String source) throws java.io.IOException {
        if (max <= 0) return new byte[0];
        byte[] data = tail(in, max + 1);
        if (data.length <= max) return data;
        int start = 0;
        while (start < data.length && data[start] != '\n' && data[start] != '\r') start++;
        if (start >= data.length) return new byte[0];
        if (data[start++] == '\r' && start < data.length && data[start] == '\n') start++;
        while (start < data.length) {
            int end = start;
            while (end < data.length && data[end] != '\n' && data[end] != '\r') end++;
            if (LogRedaction.isRecordBoundary(new String(data, start, end - start, StandardCharsets.UTF_8), source))
                return java.util.Arrays.copyOfRange(data, start, data.length);
            if (end >= data.length) break;
            start = end + 1;
            if (data[end] == '\r' && start < data.length && data[start] == '\n') start++;
        }
        return new byte[0];
    }

    private static void write(ByteArrayOutputStream out, String text) {
        byte[] bytes = text.getBytes(StandardCharsets.UTF_8);
        out.write(bytes, 0, bytes.length);
    }

    static Map<String, Document> documents(ContentResolver resolver, Uri folder) {
        Map<String, Document> documents = list(resolver, folder);
        if (!hasAny(documents)) {
            Document nested = documents.get("InfiniteLoop");
            if (nested != null && nested.directory) documents = list(resolver, folder, nested.id);
        }
        return documents;
    }

    static byte[] progressTail(InputStream in, int max) throws java.io.IOException {
        byte[] data = tail(in, max + 1);
        if (data.length <= max) return data;
        int start = 0;
        while (start < data.length && data[start] != '\n' && data[start] != '\r') start++;
        if (start == data.length) return new byte[0];
        if (data[start++] == '\r' && start < data.length && data[start] == '\n') start++;
        return java.util.Arrays.copyOfRange(data, start, data.length);
    }

    private static byte[] readProgress(ContentResolver resolver, Uri folder, Document document, int max) throws java.io.IOException {
        Uri uri = DocumentsContract.buildDocumentUriUsingTree(folder, document.id);
        try (AssetFileDescriptor descriptor = resolver.openAssetFileDescriptor(uri, "r")) {
            if (descriptor == null) throw new java.io.IOException("Could not open the log");
            try (FileInputStream in = descriptor.createInputStream()) {
                try {
                    long size = in.getChannel().size();
                    in.getChannel().position(Math.max(0, size - (long) max - 1));
                } catch (java.io.IOException ignored) { }
                return progressTail(in, max);
            }
        } catch (UnsupportedOperationException error) { }
        try (InputStream in = resolver.openInputStream(uri)) {
            if (in == null) throw new java.io.IOException("Could not open the log");
            return progressTail(in, max);
        }
    }

    static byte[] read(ContentResolver resolver, Uri folder, Document document, int max) throws java.io.IOException {
        return read(resolver, folder, document, max, "");
    }

    static byte[] read(ContentResolver resolver, Uri folder, Document document, int max, String source) throws java.io.IOException {
        Uri uri = DocumentsContract.buildDocumentUriUsingTree(folder, document.id);
        try (AssetFileDescriptor descriptor = resolver.openAssetFileDescriptor(uri, "r")) {
            if (descriptor == null) throw new java.io.IOException("Could not open the log");
            try (FileInputStream in = descriptor.createInputStream()) {
                try {
                    long size = in.getChannel().size();
                    in.getChannel().position(Math.max(0, size - (long) max - 1));
                } catch (java.io.IOException ignored) { }
                return tailCompleteLines(in, max, source);
            }
        } catch (UnsupportedOperationException error) {
        }
        try (InputStream in = resolver.openInputStream(uri)) {
            if (in == null) throw new java.io.IOException("Could not open the log");
            return tailCompleteLines(in, max, source);
        }
    }

    static final class Document {
        final String id;
        final long modified;
        final boolean directory;
        final long size;

        Document(String id, long modified, boolean directory, long size) {
            this.id = id;
            this.modified = modified;
            this.directory = directory;
            this.size = size;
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
            DocumentsContract.Document.COLUMN_MIME_TYPE, DocumentsContract.Document.COLUMN_SIZE};
        try (Cursor cursor = resolver.query(children, columns, null, null, null)) {
            while (cursor != null && cursor.moveToNext()) {
                documents.put(cursor.getString(1), new Document(cursor.getString(0), cursor.getLong(2),
                    DocumentsContract.Document.MIME_TYPE_DIR.equals(cursor.getString(3)), cursor.getLong(4)));
            }
        }
        return documents;
    }
}
