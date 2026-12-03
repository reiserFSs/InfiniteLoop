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
}
