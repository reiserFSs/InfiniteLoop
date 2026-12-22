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
    static final int MAX_TOTAL = 160 << 20;
    static final String DIGEST = "digest.txt";
    static final int DIGEST_RUNTIME_BYTES = 512 << 10;
    static final int DIGEST_RUNTIME_TOTAL = 3 << 20;

    interface Progress {
        void done(int group);
    }

    static final class Result {
        final Uri uri;
        final String name;
        final long size;
        final int failures;

        Result(Uri uri, String name, long size, int failures) {
            this.uri = uri;
            this.name = name;
            this.size = size;
            this.failures = failures;
        }
    }

    private LogZip() { }

    static boolean isInstallLog(String name) {
        return name.startsWith("install") || name.startsWith("update") || name.startsWith("mod-") || name.startsWith("cdn-");
    }

    static boolean isLogFile(String name) {
        return java.util.Arrays.asList("start-cradle.log", "start-cradle.log.tmp", "relay.log", "outbound-proxy.log", "p2p.log", "mongodb.log",
            "client.log", "client-log.log", "client-log.log.tmp", "install.log", "install.log.tmp",
            "update-progress.txt", "mod-apply.log", "mod-apply.log.tmp", "mod-install.log", "cdn-apply.log", "cdn-apply.log.tmp",
            "cdn-audit.log", "cdn-audit.log.tmp",
            "mod-remove.log", "mod-remove.log.tmp", "mod-install.log.tmp", "mod-probe.log", "mod-probe.log.tmp",
            "relay-only.log", "relay-only.log.tmp", "maintenance.log", "maintenance.log.tmp",
            "update-runtime.log").contains(name);
    }

    static boolean isCaptureFile(String name, String captureName, boolean fresh) {
        return fresh && captureName != null && captureName.matches("client-[0-9a-f]{32}\\.log") && captureName.equals(name);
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

    static long[] sizes(ContentResolver resolver, Uri folder, String appText) {
        long[] sizes = new long[3];
        sizes[2] = appText.getBytes(StandardCharsets.UTF_8).length;
        try {
            for (Map.Entry<String, LogExport.Document> entry : LogExport.documents(resolver, folder).entrySet()) {
                if (isLogFile(entry.getKey()) && !entry.getValue().directory) {
                    sizes[isInstallLog(entry.getKey()) ? 1 : 0] += Math.min(LogExport.MAX_BYTES, Math.max(0, entry.getValue().size));
                }
            }
        } catch (Exception ignored) { }
        return sizes;
    }

    static int collect(ZipOutputStream zip, ContentResolver resolver, Uri folder, String appText, byte[] clientLog, boolean freshClientLog, Progress progress) throws IOException {
        return collect(zip, resolver, folder, appText, clientLog, freshClientLog, null, progress);
    }

    static int collect(ZipOutputStream zip, ContentResolver resolver, Uri folder, String appText, byte[] clientLog, boolean freshClientLog, String captureName, Progress progress) throws IOException {
        long started = LogDetail.now();
        Map<String, LogExport.Document> documents = new TreeMap<>();
        StringBuilder manifest = new StringBuilder();
        int failures = 0;
        int total = 0;
        boolean captured = false;
        LogDetail.event("export", "zip export: collecting; folder " + (folder == null ? "not selected" : "selected") + ", app text "
            + appText.length() + " chars, client log " + (clientLog == null ? "none" : LogDetail.bytes(clientLog.length))
            + ", fresh client log " + freshClientLog + ", capture " + (captureName == null ? "none" : captureName));
        if (folder != null) {
            try {
                documents.putAll(LogExport.documents(resolver, folder));
                boolean found = false;
                for (String name : documents.keySet()) found |= (isLogFile(name) || isCaptureFile(name, captureName, freshClientLog)) && !documents.get(name).directory;
                if (!found) throw new IOException("No known logs in selected folder");
            } catch (Exception error) {
                manifest.append("folder: failed ( ").append(error.getClass().getSimpleName()).append(" )\n");
                failures++;
                LogDetail.event("export", "zip export: log folder: " + LogDetail.brief(error) + " (" + documents.size() + " entries listed)");
            }
        } else {
            manifest.append("folder: not selected\n");
            failures++;
        }
        total += writeDigest(zip, resolver, folder, documents, appText, manifest);
        for (int group = GROUP_SERVER; group <= GROUP_INSTALL; group++) {
            for (Map.Entry<String, LogExport.Document> entry : documents.entrySet()) {
                String name = entry.getKey();
                boolean currentCapture = isCaptureFile(name, captureName, freshClientLog);
                if (entry.getValue().directory || (!isLogFile(name) && !currentCapture) || isInstallLog(name) != (group == GROUP_INSTALL)) continue;
                String path = (group == GROUP_INSTALL ? "install/" : "server/") + name;
                if (total >= MAX_TOTAL) {
                    manifest.append(path).append(": skipped (limit)\n");
                    failures++;
                    continue;
                }
                byte[] data;
                try {
                    data = LogExport.read(resolver, folder, entry.getValue(), Math.min(LogExport.MAX_BYTES, MAX_TOTAL - total), name);
                } catch (Exception error) {
                    manifest.append(path).append(": failed ( ").append(error.getClass().getSimpleName()).append(" )\n");
                    failures++;
                    LogDetail.event("export", "zip export: reading " + path + " (" + LogDetail.bytes(entry.getValue().size) + ") failed: "
                        + LogDetail.brief(error));
                    continue;
                }
                if (data.length == 0 && entry.getValue().size > LogExport.MAX_BYTES) {
                    manifest.append(path).append(": unavailable (no complete log record after truncation)\n");
                    failures++;
                    continue;
                }
                data = LogRedaction.bytes(data, name);
                int length = Math.min(data.length, MAX_TOTAL - total);
                zip.putNextEntry(new ZipEntry(path));
                zip.write(data, 0, length);
                zip.closeEntry();
                total += length;
                if (length > 0 && (currentCapture || (captureName == null && name.equals("client.log") && freshClientLog))) captured = true;
                manifest.append(path).append(": collected ").append(length).append(" bytes");
                if (name.equals("client.log") && (!freshClientLog || captureName != null)) manifest.append(" (previous capture)");
                if (entry.getValue().size > length) manifest.append(" (tail)");
                manifest.append('\n');
            }
            if (progress != null) progress.done(group);
        }
        byte[] app = LogRedaction.appText(appText).getBytes(StandardCharsets.UTF_8);
        int appSize = Math.min(app.length, Math.max(0, MAX_TOTAL - total));
        zip.putNextEntry(new ZipEntry("app.txt"));
        zip.write(app, 0, appSize);
        zip.closeEntry();
        total += appSize;
        manifest.append("app.txt: collected ").append(appSize).append(" bytes");
        if (appSize < app.length) manifest.append(" (truncated)");
        manifest.append('\n');
        if (appSize < app.length) failures++;
        if (progress != null) progress.done(GROUP_APP);
        if (clientLog != null) {
            clientLog = LogRedaction.bytes(clientLog);
            int length = Math.min(clientLog.length, Math.max(0, MAX_TOTAL - total));
            zip.putNextEntry(new ZipEntry("client.log"));
            zip.write(clientLog, 0, length);
            zip.closeEntry();
            manifest.append("client.log: collected ").append(length).append(" bytes");
            if (length < clientLog.length) manifest.append(" (truncated)");
            manifest.append('\n');
            if (length < clientLog.length) failures++;
        } else if (!captured) {
            manifest.append("client.log: unavailable\n");
            failures++;
        }
        zip.putNextEntry(new ZipEntry("collect-errors.txt"));
        zip.write(manifest.toString().getBytes(StandardCharsets.UTF_8));
        zip.closeEntry();
        LogDetail.event("export", "zip export: " + LogDetail.bytes(total) + " collected (limit " + LogDetail.bytes(MAX_TOTAL) + "), "
            + failures + " problem(s), " + documents.size() + " file(s) in the folder, in " + (LogDetail.now() - started) + " ms:\n"
            + manifest.toString().trim());
        return failures;
    }

    /**
     * Writes digest.txt, the first entry of the zip: {@link LogDigest} of the launcher log and of the end of each runtime
     * log ({@link #DIGEST_RUNTIME_BYTES} each, {@link #DIGEST_RUNTIME_TOTAL} in all). Returns the bytes written.
     */
    static int writeDigest(ZipOutputStream zip, ContentResolver resolver, Uri folder, Map<String, LogExport.Document> documents,
        String appText, StringBuilder manifest) throws IOException {
        long started = LogDetail.now();
        Map<String, String> runtime = new java.util.LinkedHashMap<>();
        int budget = DIGEST_RUNTIME_TOTAL;
        int unread = 0;
        java.util.List<Map.Entry<String, LogExport.Document>> candidates = new java.util.ArrayList<>(documents.entrySet());
        // The server, install and update logs first: the budget must not go to MOD or CDN logs before them.
        candidates.sort(java.util.Comparator.comparingInt((Map.Entry<String, LogExport.Document> entry) -> digestPriority(entry.getKey()))
            .thenComparing(Map.Entry::getKey));
        for (Map.Entry<String, LogExport.Document> entry : candidates) {
            String name = entry.getKey();
            if (entry.getValue().directory || !isLogFile(name) || !LogDigest.isRuntimeLog(name) || budget <= 0) continue;
            try {
                byte[] data = LogExport.read(resolver, folder, entry.getValue(), Math.min(DIGEST_RUNTIME_BYTES, budget), name);
                budget -= data.length;
                runtime.put(name, new String(data, StandardCharsets.UTF_8));
            } catch (Exception error) {
                unread++;
                LogDetail.event("export", "zip export: digest could not read " + name + ": " + LogDetail.brief(error));
            }
        }
        String digest;
        try {
            digest = LogDigest.build(appText, runtime);
        } catch (RuntimeException | StackOverflowError error) {
            digest = "Digest unavailable: " + error.getClass().getName() + "\n";
        }
        byte[] data = digest.getBytes(StandardCharsets.UTF_8);
        zip.putNextEntry(new ZipEntry(DIGEST));
        zip.write(data);
        zip.closeEntry();
        long took = LogDetail.now() - started;
        manifest.append(DIGEST).append(": collected ").append(data.length).append(" bytes (launcher log and ").append(runtime.size())
            .append(" runtime log(s)").append(unread > 0 ? ", " + unread + " unreadable" : "").append(", ").append(took).append(" ms)\n");
        LogDetail.event("export", "zip export: digest " + LogDetail.bytes(data.length) + " from " + runtime.size() + " runtime log(s) in "
            + took + " ms");
        return data.length;
    }

    static int digestPriority(String name) {
        if (name.startsWith("start-cradle")) return 0;
        if (name.startsWith("install")) return 1;
        if (name.startsWith("update-")) return 2;
        if (name.startsWith("maintenance") || name.startsWith("relay-only")) return 3;
        return 4;
    }

    static Result save(ContentResolver resolver, Uri folder, String appText, byte[] clientLog, boolean freshClientLog, String captureName, Progress progress, Date now) throws IOException {
        String name = fileName(now);
        ContentValues values = new ContentValues();
        values.put(MediaStore.MediaColumns.DISPLAY_NAME, name);
        values.put(MediaStore.MediaColumns.MIME_TYPE, "application/zip");
        values.put(MediaStore.MediaColumns.RELATIVE_PATH, Environment.DIRECTORY_DOWNLOADS + "/InfiniteLoop");
        values.put(MediaStore.MediaColumns.IS_PENDING, 1);
        long started = LogDetail.now();
        Uri uri = resolver.insert(MediaStore.Downloads.EXTERNAL_CONTENT_URI, values);
        if (uri == null) {
            LogDetail.event("export", "zip export: Downloads/InfiniteLoop/" + name + " could not be created");
            throw new IOException("Could not create the file");
        }
        int failures;
        try (OutputStream out = resolver.openOutputStream(uri, "wt")) {
            if (out == null) throw new IOException("Could not open the file");
            try (ZipOutputStream zip = new ZipOutputStream(out, StandardCharsets.UTF_8)) {
                failures = collect(zip, resolver, folder, appText, clientLog, freshClientLog, captureName, progress);
            }
        } catch (IOException | RuntimeException error) {
            int deleted = resolver.delete(uri, null, null);
            LogDetail.event("export", "zip export failed after " + (LogDetail.now() - started) + " ms (partial file "
                + (deleted > 0 ? "deleted" : "not deleted") + "): " + LogDetail.throwable(error));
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
        LogDetail.event("export", "zip export saved as Downloads/InfiniteLoop/" + name + ", " + LogDetail.bytes(size) + ", " + failures
            + " problem(s), in " + (LogDetail.now() - started) + " ms");
        return new Result(uri, name, size, failures);
    }

    static String size(long bytes) {
        if (bytes >= 1 << 20) return String.format(Locale.US, "%.1f MB", bytes / 1048576.0);
        return Math.max(1, bytes >> 10) + " KB";
    }
}
