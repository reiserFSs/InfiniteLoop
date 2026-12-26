package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

import java.io.File;
import java.nio.file.Files;
import java.util.Date;

import org.junit.Test;

public class LauncherLogTest {
    @Test
    public void aLineCarriesTimeProcessThreadAndTagAndHidesSecrets() {
        String line = LauncherLog.line(new Date(0), 1234, 42, "main", "termux", "exit 1\nsecond line");
        assertTrue(line, line.contains(" +1234ms pid=42 [main] #"));
        assertTrue(line, line.contains(" termux: exit 1\n    second line\n"));
        String secret = LauncherLog.line(new Date(0), 1, 1, "main", "app", "password=hunter2");
        assertFalse(secret, secret.contains("hunter2"));
    }

    @Test
    public void aQueuedEntryIsRedactedAndFormattedOnlyWhenTheWriterTakesIt() {
        LauncherLog.Entry entry = new LauncherLog.Entry(0, 1234, 42, "main", 7, "termux", "password=hunter2\nsecond line");
        LauncherLog.LineQueue queue = new LauncherLog.LineQueue(5);
        queue.offer(entry);
        StringBuilder out = new StringBuilder();
        queue.drainTo(out, 1 << 16);
        String line = out.toString();
        // The number is the one taken when the event was noted, not when it was written.
        assertTrue(line, line.contains(" +1234ms pid=42 [main] #7 termux: "));
        assertTrue(line, line.endsWith("\n    [redacted sensitive line]\n"));
        assertFalse(line, line.contains("hunter2"));
        String direct = LauncherLog.line(new Date(0), 1234, 42, "main", "termux", "password=hunter2\nsecond line");
        assertEquals(direct.replaceFirst(" #\\d+ ", " #7 "), line);
    }

    @Test
    public void aHugeQueuedEntryStillHidesItsSecret() {
        StringBuilder huge = new StringBuilder();
        for (int index = 0; index < 200_000; index++) huge.append("\\u0041");
        LauncherLog.Entry entry = new LauncherLog.Entry(0, 1, 1, "main", 1, "app", "token=" + huge);
        String line = entry.toString();
        assertTrue(line, line.contains(" #1 app: "));
        assertFalse(line, line.contains("token=AAAA"));
    }

    @Test
    public void theLogRotatesAndNeverHoldsMoreThanItsFiles() throws Exception {
        File logs = Files.createTempDirectory("launcher-log").toFile();
        try {
            char[] filler = new char[1000];
            java.util.Arrays.fill(filler, 'x');
            String block = new String(filler) + "\n";
            int blocks = (int) (LauncherLog.FILES * LauncherLog.FILE_LIMIT / block.length()) + 2000;
            for (int index = 0; index < blocks; index++) LauncherLog.append(logs, index + " " + block);
            long total = 0;
            for (File file : logs.listFiles()) total += file.length();
            assertTrue("total " + total, total <= LauncherLog.FILES * LauncherLog.FILE_LIMIT);
            String text = LauncherLog.read(logs, Integer.MAX_VALUE);
            assertTrue(text.endsWith((blocks - 1) + " " + block));
            assertFalse(text.startsWith("0 "));
            String tail = LauncherLog.read(logs, 5000);
            assertTrue(tail.length() <= 5000);
            assertTrue(tail.endsWith((blocks - 1) + " " + block));
        } finally {
            for (File file : logs.listFiles()) file.delete();
            logs.delete();
        }
    }

    @Test
    public void anEmptyFolderReadsAsNothing() throws Exception {
        File logs = Files.createTempDirectory("launcher-log").toFile();
        assertEquals("", LauncherLog.read(logs, 1000));
        logs.delete();
    }

    @Test
    public void waitingLinesKeepTheirOrderAndTheOldestAreDroppedPastTheLimit() {
        LauncherLog.LineQueue queue = new LauncherLog.LineQueue(5);
        for (int index = 0; index < 3; index++) queue.offer(index + "\n");
        StringBuilder out = new StringBuilder();
        assertEquals(0, queue.drainTo(out, 1 << 16));
        assertEquals("0\n1\n2\n", out.toString());
        assertEquals(0, queue.size());

        for (int index = 0; index < 12; index++) queue.offer(index + "\n");
        assertEquals(5, queue.size());
        out.setLength(0);
        assertEquals(7, queue.drainTo(out, 1 << 16));
        assertEquals("7\n8\n9\n10\n11\n", out.toString());
        assertEquals(0, queue.drainTo(new StringBuilder(), 1 << 16));
    }

    @Test
    public void aBatchStopsNearItsSize() {
        LauncherLog.LineQueue queue = new LauncherLog.LineQueue(100);
        for (int index = 0; index < 10; index++) queue.offer("0123456789\n");
        StringBuilder out = new StringBuilder();
        queue.drainTo(out, 30);
        assertEquals(33, out.length());
        assertEquals(7, queue.size());
    }

    @Test
    public void manyThreadsCanOfferWhileTheWriterDrains() throws Exception {
        LauncherLog.LineQueue queue = new LauncherLog.LineQueue(LauncherLog.PENDING_LIMIT);
        Thread[] threads = new Thread[4];
        for (int number = 0; number < threads.length; number++) {
            threads[number] = new Thread(() -> {
                for (int index = 0; index < 1000; index++) queue.offer("x\n");
            });
            threads[number].start();
        }
        StringBuilder out = new StringBuilder();
        int dropped = 0;
        for (Thread thread : threads) thread.join();
        dropped += queue.drainTo(out, Integer.MAX_VALUE);
        assertEquals(4000, out.length() / 2 + dropped);
    }
}
