package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

import org.junit.Test;

import java.io.ByteArrayInputStream;
import java.io.ByteArrayOutputStream;
import java.nio.charset.StandardCharsets;
import java.util.Date;
import java.util.Map;
import java.util.TreeMap;
import java.util.zip.ZipEntry;
import java.util.zip.ZipInputStream;
import java.util.zip.ZipOutputStream;

public class LogZipTest {
    @Test
    public void installAndUpdateLogsAreGroupedApartFromServerLogs() {
        assertTrue(LogZip.isInstallLog("install.log"));
        assertTrue(LogZip.isInstallLog("install.log.tmp"));
        assertTrue(LogZip.isInstallLog("update-progress.txt"));
        assertTrue(LogZip.isInstallLog("mod-apply.log"));
        assertTrue(LogZip.isInstallLog("cdn-apply.log"));
        assertTrue(LogZip.isInstallLog("cdn-audit.log.tmp"));
        assertFalse(LogZip.isInstallLog("start-cradle.log"));
        assertFalse(LogZip.isInstallLog("relay.log"));
    }

    @Test
    public void onlyLogLikeFilesAreCollected() {
        assertTrue(LogZip.isLogFile("relay.log"));
        assertTrue(LogZip.isLogFile("outbound-proxy.log"));
        assertTrue(LogZip.isLogFile("install.log.tmp"));
        assertTrue(LogZip.isLogFile("update-progress.txt"));
        assertTrue(LogZip.isLogFile("relay-only.log"));
        assertTrue(LogZip.isLogFile("maintenance.log.tmp"));
        assertTrue(LogZip.isLogFile("update-runtime.log"));
        assertFalse(LogZip.isLogFile("mod-staging"));
        assertFalse(LogZip.isLogFile("bundle.bin"));
        assertFalse(LogZip.isLogFile("personal.txt"));
        assertFalse(LogZip.isLogFile("another-app.log"));
    }

    @Test
    public void allKnownLogsFitAlongsideFreshCapture() {
        String[] names = {"start-cradle.log", "start-cradle.log.tmp", "relay.log", "outbound-proxy.log", "mongodb.log",
            "client.log", "client-log.log", "client-log.log.tmp", "install.log", "install.log.tmp", "update-progress.txt",
            "mod-apply.log", "mod-apply.log.tmp", "mod-install.log", "cdn-apply.log", "cdn-apply.log.tmp",
            "cdn-audit.log", "cdn-audit.log.tmp", "mod-remove.log", "mod-remove.log.tmp", "mod-install.log.tmp",
            "mod-probe.log", "mod-probe.log.tmp", "relay-only.log", "relay-only.log.tmp", "maintenance.log", "maintenance.log.tmp",
            "update-runtime.log"};
        assertTrue(names.length > 24);
        for (String name : names) assertTrue(name, LogZip.isLogFile(name));
        assertTrue((long) (names.length + 1) * LogExport.MAX_BYTES < LogZip.MAX_TOTAL);
    }

    @Test
    public void onlyTheMatchingSuccessfulCaptureIsSelected() {
        String current = "client-" + "a".repeat(32) + ".log";
        String old = "client-" + "b".repeat(32) + ".log";
        assertTrue(LogZip.isCaptureFile(current, current, true));
        assertFalse(LogZip.isCaptureFile(old, current, true));
        assertFalse(LogZip.isCaptureFile(current, current, false));
        assertFalse(LogZip.isCaptureFile("../client.log", "../client.log", true));
    }

    @Test
    public void composeWritesEveryEntryUnderItsName() throws Exception {
        Map<String, byte[]> entries = new TreeMap<>();
        entries.put("server/relay.log", "relay".getBytes(StandardCharsets.UTF_8));
        entries.put("app.txt", "app".getBytes(StandardCharsets.UTF_8));
        ByteArrayOutputStream out = new ByteArrayOutputStream();
        LogZip.compose(out, entries);
        Map<String, String> read = new TreeMap<>();
        try (ZipInputStream zip = new ZipInputStream(new ByteArrayInputStream(out.toByteArray()))) {
            for (ZipEntry entry; (entry = zip.getNextEntry()) != null; ) {
                ByteArrayOutputStream body = new ByteArrayOutputStream();
                byte[] buffer = new byte[64];
                for (int count; (count = zip.read(buffer)) > 0; ) body.write(buffer, 0, count);
                read.put(entry.getName(), body.toString("UTF-8"));
            }
        }
        assertEquals(2, read.size());
        assertEquals("relay", read.get("server/relay.log"));
        assertEquals("app", read.get("app.txt"));
    }

    @Test
    public void manifestReportsUnavailableSourcesAndBoundsContent() throws Exception {
        ByteArrayOutputStream out = new ByteArrayOutputStream();
        int failures;
        try (ZipOutputStream zip = new ZipOutputStream(out)) {
            failures = LogZip.collect(zip, null, null, "x".repeat(9 << 20), null, false, null);
        }
        assertTrue(failures >= 2);
        try (ZipInputStream zip = new ZipInputStream(new ByteArrayInputStream(out.toByteArray()))) {
            assertEquals("digest.txt", zip.getNextEntry().getName());
            assertTrue(zip.readAllBytes().length <= LogDigest.MAX_CHARS * 3);
            assertEquals("app.txt", zip.getNextEntry().getName());
            assertEquals(9 << 20, zip.readAllBytes().length);
            assertEquals("collect-errors.txt", zip.getNextEntry().getName());
            String manifest = new String(zip.readAllBytes(), StandardCharsets.UTF_8);
            assertTrue(manifest.contains("folder: not selected"));
            assertTrue(manifest.contains("client.log: unavailable"));
        }
    }

    @Test
    public void directLogcatIsKeptWhenShizukuCollectionFails() throws Exception {
        ByteArrayOutputStream out = new ByteArrayOutputStream();
        try (ZipOutputStream zip = new ZipOutputStream(out)) {
            LogZip.collect(zip, null, null, "app", "Unity: token=secret\n".getBytes(StandardCharsets.UTF_8), false, null);
        }
        Map<String, String> entries = new TreeMap<>();
        try (ZipInputStream zip = new ZipInputStream(new ByteArrayInputStream(out.toByteArray()))) {
            for (ZipEntry entry; (entry = zip.getNextEntry()) != null; ) {
                entries.put(entry.getName(), new String(zip.readAllBytes(), StandardCharsets.UTF_8));
            }
        }
        assertTrue(entries.get("client.log").contains("token=[redacted]"));
        assertFalse(entries.get("client.log").contains("secret"));
        assertTrue(entries.get("collect-errors.txt").contains("client.log: collected"));
        assertFalse(entries.get("collect-errors.txt").contains("client.log: unavailable"));
    }

    @Test
    public void fileNameCarriesTheDateAndMinute() {
        String name = LogZip.fileName(new Date(0));
        assertTrue(name.startsWith("InfiniteLoop-logs-"));
        assertTrue(name.endsWith(".zip"));
    }

    @Test
    public void sizeIsShownInKilobytesThenMegabytes() {
        assertEquals("1 KB", LogZip.size(10));
        assertEquals("2 KB", LogZip.size(2048));
        assertEquals("1.5 MB", LogZip.size(1572864));
    }

    @Test
    public void theDigestIsTheFirstEntryAndIsListedInTheManifest() throws Exception {
        String appText = "diagnostics" + LogRedaction.LAUNCHER_LOG_MARKER
            + "2026-12-17 10:00:00.000+0900 +5ms pid=7 [main] #1 termux: #1 sent setup.sh start -> RUN_RESULT [screen=HOME]\n";
        ByteArrayOutputStream out = new ByteArrayOutputStream();
        try (ZipOutputStream zip = new ZipOutputStream(out, StandardCharsets.UTF_8)) {
            LogZip.collect(zip, null, null, appText, null, false, null);
        }
        java.util.List<String> names = new java.util.ArrayList<>();
        Map<String, String> bodies = new TreeMap<>();
        try (ZipInputStream zip = new ZipInputStream(new ByteArrayInputStream(out.toByteArray()))) {
            for (ZipEntry entry; (entry = zip.getNextEntry()) != null; ) {
                names.add(entry.getName());
                bodies.put(entry.getName(), new String(zip.readAllBytes(), StandardCharsets.UTF_8));
            }
        }
        assertEquals("digest.txt", names.get(0));
        String digest = bodies.get("digest.txt");
        assertTrue(digest, digest.startsWith("=== Digest"));
        assertTrue(digest, digest.contains("Sent without any answer: 1"));
        assertTrue(digest, digest.contains("--- Runtime logs\nnone provided"));
        assertTrue(bodies.get("collect-errors.txt"), bodies.get("collect-errors.txt").contains("digest.txt: collected "
            + digest.getBytes(StandardCharsets.UTF_8).length + " bytes (launcher log and 0 runtime log(s)"));
        assertTrue(names.contains("app.txt"));
    }

    @Test
    public void serverAndInstallLogsComeFirstForTheDigest() {
        assertTrue(LogZip.digestPriority("start-cradle.log") < LogZip.digestPriority("install.log"));
        assertTrue(LogZip.digestPriority("install.log.tmp") < LogZip.digestPriority("update-runtime.log"));
        assertTrue(LogZip.digestPriority("maintenance.log") < LogZip.digestPriority("mod-apply.log"));
        assertTrue(LogZip.digestPriority("relay-only.log") < LogZip.digestPriority("cdn-audit.log"));
    }
}
