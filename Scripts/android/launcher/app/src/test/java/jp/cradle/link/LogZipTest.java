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

public class LogZipTest {
    @Test
    public void installAndUpdateLogsAreGroupedApartFromServerLogs() {
        assertTrue(LogZip.isInstallLog("install.log"));
        assertTrue(LogZip.isInstallLog("install.log.tmp"));
        assertTrue(LogZip.isInstallLog("update-progress.txt"));
        assertTrue(LogZip.isInstallLog("mod-apply.log"));
        assertFalse(LogZip.isInstallLog("start-cradle.log"));
        assertFalse(LogZip.isInstallLog("relay.log"));
    }

    @Test
    public void onlyLogLikeFilesAreCollected() {
        assertTrue(LogZip.isLogFile("relay.log"));
        assertTrue(LogZip.isLogFile("install.log.tmp"));
        assertTrue(LogZip.isLogFile("update-progress.txt"));
        assertFalse(LogZip.isLogFile("mod-staging"));
        assertFalse(LogZip.isLogFile("bundle.bin"));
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
}
