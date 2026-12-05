package jp.cradle.link;

import static org.junit.Assert.assertArrayEquals;
import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertTrue;

import java.io.ByteArrayInputStream;
import java.nio.charset.StandardCharsets;
import java.util.Arrays;

import org.junit.Test;

public final class LogExportTest {
    private static byte[] bytes(String text) {
        return text.getBytes(StandardCharsets.UTF_8);
    }

    @Test
    public void tailKeepsTheLastBytesOfALongStream() throws Exception {
        byte[] data = new byte[100_000];
        for (int index = 0; index < data.length; index++) data[index] = (byte) (index % 251);
        byte[] tail = LogExport.tail(new ByteArrayInputStream(data), 30_000);
        assertArrayEquals(Arrays.copyOfRange(data, 70_000, 100_000), tail);
    }

    @Test
    public void tailReturnsAShortStreamUnchanged() throws Exception {
        assertArrayEquals(bytes("short"), LogExport.tail(new ByteArrayInputStream(bytes("short")), 1000));
        assertEquals(0, LogExport.tail(new ByteArrayInputStream(new byte[0]), 1000).length);
    }

    @Test
    public void composeWritesEverySectionAndMarksMissingOnes() {
        String text = new String(LogExport.compose("event one", Arrays.asList(
            new LogExport.Section("Server log", bytes("line a")),
            new LogExport.Section("Relay log", null),
            new LogExport.Section("MongoDB log", bytes("line b\n")))), StandardCharsets.UTF_8);
        assertTrue(text.startsWith("Infinite Loop diagnostics\n\nApp events\nevent one\n"));
        assertTrue(text.contains("\nServer log\nline a\n"));
        assertTrue(text.contains("\nRelay log\nUnavailable.\n"));
        assertTrue(text.endsWith("\nMongoDB log\nline b\n"));
    }

    @Test
    public void filterLogcatKeepsOnlyTheGameProcess() {
        String dump = "12-04 12:00:00.000 1 1 I other: noise\n12-04 12:00:01.000 2 2 I Unity   : loaded\n"
            + "12-04 12:00:02.000 3 3 W com.game: ready\n12-04 12:00:03.000 4 4 E AndroidRuntime: boom\n";
        String text = new String(LogExport.filterLogcat(dump, "3"), StandardCharsets.UTF_8);
        assertTrue(text.contains("ready") && !text.contains("loaded") && !text.contains("boom"));
        assertTrue(!text.contains("noise"));
    }

    @Test
    public void lastLineFindsTheLastMatchingLine() {
        String text = "phase=A status=running\nphase=B status=ok\n\nnoise\n";
        assertEquals("phase=B status=ok", LogExport.lastLine(text, "phase="));
        assertEquals("noise", LogExport.lastLine(text, ""));
        assertEquals(null, LogExport.lastLine("nothing", "phase="));
        assertEquals("phase=C status=running", LogExport.lastLine("phase=B status=ok\n##### 40%\r##### 100%\rphase=C status=running\nmore", "phase="));
        assertEquals(java.util.Arrays.asList("phase=A status=ok", "phase=B status=ok"),
                LogExport.matchingLines("phase=A status=ok\nnoise\n  phase=B status=ok  \n", "phase="));
    }
}
