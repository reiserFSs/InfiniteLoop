package jp.cradle.link;

import android.content.ContentResolver;
import android.content.ContentValues;
import android.database.Cursor;
import android.net.Uri;
import android.os.Environment;
import android.provider.MediaStore;

import java.io.IOException;
import java.io.OutputStream;
import java.nio.charset.StandardCharsets;
import java.text.SimpleDateFormat;
import java.util.Date;
import java.util.Locale;
import java.util.Map;
import java.util.TreeMap;
import java.util.zip.ZipEntry;
import java.util.zip.ZipOutputStream;

final class LogZip {
    static final int GROUP_SERVER = 0;
    static final int GROUP_INSTALL = 1;
    static final int GROUP_APP = 2;

    interface Progress {
        void done(int group);
    }

    static final class Result {
        final Uri uri;
        final String name;
        final long size;

        Result(Uri uri, String name, long size) {
            this.uri = uri;
            this.name = name;
            this.size = size;
        }
    }

    private LogZip() { }

    static boolean isInstallLog(String name) {
        return name.startsWith("install") || name.startsWith("update") || name.startsWith("mod-");
    }

    static boolean isLogFile(String name) {
        return name.endsWith(".log") || name.endsWith(".tmp") || name.endsWith(".txt");
    }

    static String fileName(Date now) {
        return "InfiniteLoop-logs-" + new SimpleDateFormat("yyyyMMdd-HHmm", Locale.US).format(now) + ".zip";
    }

    static void compose(OutputStream target, Map<String, byte[]> entries) throws IOException {
        try (ZipOutputStream zip = new ZipOutputStream(target, StandardCharsets.UTF_8)) {
            for (Map.Entry<String, byte[]> entry : entries.entrySet()) {
                zip.putNextEntry(new ZipEntry(entry.getKey()));
                zip.write(entry.getValue());
                zip.closeEntry();
            }
        }
    }

    static Map<String, byte[]> collect(ContentResolver resolver, Uri folder, String appText, byte[] clientLog, Progress progress) {
        Map<String, byte[]> entries = new TreeMap<>();
        Map<String, LogExport.Document> documents = new TreeMap<>();
        StringBuilder errors = new StringBuilder();
        if (folder != null) {
            try {
                documents.putAll(LogExport.documents(resolver, folder));
            } catch (Exception error) {
                errors.append("folder: ").append(error).append('\n');
            }
        }
        for (int group = GROUP_SERVER; group <= GROUP_INSTALL; group++) {
            for (Map.Entry<String, LogExport.Document> entry : documents.entrySet()) {
                String name = entry.getKey();
                if (entry.getValue().directory || !isLogFile(name) || isInstallLog(name) != (group == GROUP_INSTALL)) continue;
                String path = (group == GROUP_INSTALL ? "install/" : "server/") + name;
                try {
                    entries.put(path, LogExport.read(resolver, folder, entry.getValue(), LogExport.MAX_BYTES));
                } catch (Exception error) {
                    errors.append(path).append(": ").append(error).append('\n');
                }
            }
            if (progress != null) progress.done(group);
        }
        entries.put("app.txt", appText.getBytes(StandardCharsets.UTF_8));
        if (progress != null) progress.done(GROUP_APP);
        if (clientLog != null) entries.put("client.log", clientLog);
        if (errors.length() > 0) entries.put("collect-errors.txt", errors.toString().getBytes(StandardCharsets.UTF_8));
        return entries;
    }

    static Result save(ContentResolver resolver, Map<String, byte[]> entries, Date now) throws IOException {
        String name = fileName(now);
        ContentValues values = new ContentValues();
        values.put(MediaStore.MediaColumns.DISPLAY_NAME, name);
        values.put(MediaStore.MediaColumns.MIME_TYPE, "application/zip");
        values.put(MediaStore.MediaColumns.RELATIVE_PATH, Environment.DIRECTORY_DOWNLOADS + "/InfiniteLoop");
        values.put(MediaStore.MediaColumns.IS_PENDING, 1);
        Uri uri = resolver.insert(MediaStore.Downloads.EXTERNAL_CONTENT_URI, values);
        if (uri == null) throw new IOException("Could not create the file");
        try (OutputStream out = resolver.openOutputStream(uri, "wt")) {
            if (out == null) throw new IOException("Could not open the file");
            compose(out, entries);
        } catch (IOException | RuntimeException error) {
            resolver.delete(uri, null, null);
            throw error;
        }
        values.clear();
        values.put(MediaStore.MediaColumns.IS_PENDING, 0);
        resolver.update(uri, values, null, null);
        long size = 0;
        try (Cursor cursor = resolver.query(uri, new String[] {MediaStore.MediaColumns.SIZE, MediaStore.MediaColumns.DISPLAY_NAME}, null, null, null)) {
            if (cursor != null && cursor.moveToFirst()) {
                size = cursor.getLong(0);
                name = cursor.getString(1);
            }
        }
        return new Result(uri, name, size);
    }

    static String size(long bytes) {
        if (bytes >= 1 << 20) return String.format(Locale.US, "%.1f MB", bytes / 1048576.0);
        return Math.max(1, bytes >> 10) + " KB";
    }
}
