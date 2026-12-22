package jp.cradle.link;

import static org.junit.Assert.assertArrayEquals;
import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotEquals;
import static org.junit.Assert.assertTrue;

import java.nio.charset.StandardCharsets;
import java.util.LinkedHashMap;
import java.util.Map;

import org.junit.Test;

public class SystemNamesTest {
    @Test
    public void exitReasonsHaveNamesAndHints() {
        assertEquals("SIGNALED", SystemNames.exitReason(2));
        assertEquals("ANR", SystemNames.exitReason(6));
        assertEquals("PACKAGE_UPDATED", SystemNames.exitReason(16));
        assertEquals("REASON_99", SystemNames.exitReason(99));
        assertTrue(SystemNames.exitHint(2, 9).contains("SIGKILL"));
        assertEquals("ended by signal 15", SystemNames.exitHint(2, 15));
        assertEquals("the app exited with status 3", SystemNames.exitHint(1, 3));
        assertEquals("", SystemNames.exitHint(13, 0));
    }

    @Test
    public void systemCodesHaveNames() {
        assertEquals("CACHED", SystemNames.importance(400));
        assertEquals("FOREGROUND_SERVICE", SystemNames.importance(125));
        assertEquals("IMPORTANCE_7", SystemNames.importance(7));
        assertEquals("RUNNING_CRITICAL", SystemNames.trimLevel(15));
        assertEquals("COMPLETE", SystemNames.trimLevel(80));
        assertEquals("LEVEL_1", SystemNames.trimLevel(1));
        assertEquals("SEVERE", SystemNames.thermalStatus(3));
        assertEquals("RESTRICTED", SystemNames.standbyBucket(45));
        assertEquals("on, app restricted", SystemNames.dataSaver(3));
        assertEquals("disabled by user", SystemNames.enabledSetting(3));
        assertEquals("full", SystemNames.batteryStatus(5));
        assertEquals("overheat", SystemNames.batteryHealth(3));
        assertEquals("wifi", SystemNames.transport(1));
        assertEquals("vpn", SystemNames.transport(4));
        assertEquals("dark", SystemNames.nightMode(0x21));
        assertEquals("light", SystemNames.nightMode(0x11));
        assertEquals("landscape", SystemNames.orientation(2));
    }

    @Test
    public void plugBitsAreNamed() {
        assertEquals("unplugged", SystemNames.plugged(0));
        assertEquals("AC", SystemNames.plugged(1));
        assertEquals("USB+wireless", SystemNames.plugged(6));
        assertEquals("dock+0x10", SystemNames.plugged(8 | 16));
    }

    @Test
    public void aDiffListsOnlyWhatChanged() {
        Map<String, String> before = new LinkedHashMap<>();
        before.put("orientation", "portrait");
        before.put("fontScale", "1.0");
        before.put("night", "light");
        Map<String, String> after = new LinkedHashMap<>(before);
        assertEquals("", SystemNames.diff(before, after));
        after.put("orientation", "landscape");
        after.put("fontScale", "1.3");
        after.remove("night");
        after.put("locales", "ja-JP");
        assertEquals("fontScale 1.0->1.3, locales null->ja-JP, night light->null, orientation portrait->landscape",
            SystemNames.diff(before, after));
    }

    @Test
    public void theBatteryIsLoggedInSteps() {
        String base = SystemNames.batteryKey(52, 0, 3, 2, 301);
        assertEquals(base, SystemNames.batteryKey(54, 0, 3, 2, 349));
        assertNotEquals(base, SystemNames.batteryKey(49, 0, 3, 2, 301));
        assertNotEquals(base, SystemNames.batteryKey(52, 2, 3, 2, 301));
        assertNotEquals(base, SystemNames.batteryKey(52, 0, 2, 2, 301));
        assertNotEquals(base, SystemNames.batteryKey(52, 0, 3, 3, 301));
        assertNotEquals(base, SystemNames.batteryKey(52, 0, 3, 2, 351));
        assertEquals(SystemNames.batteryKey(-1, 0, 1, 1, -10), SystemNames.batteryKey(-1, 0, 1, 1, -1));
        assertEquals(50, SystemNames.percent(50, 100));
        assertEquals(50, SystemNames.percent(1, 2));
        assertEquals(-1, SystemNames.percent(-1, 100));
        assertEquals(-1, SystemNames.percent(10, 0));
    }

    @Test
    public void anExceptionKeepsItsCausesWithinTheFrameBudget() {
        IllegalStateException cause = new IllegalStateException("inner");
        RuntimeException outer = new RuntimeException("outer", cause);
        outer.addSuppressed(new IllegalArgumentException("suppressed"));
        String text = SystemNames.throwable(outer, 500);
        assertTrue(text, text.startsWith("java.lang.RuntimeException: outer\n"));
        assertTrue(text, text.contains("\tSuppressed: java.lang.IllegalArgumentException: suppressed\n"));
        assertTrue(text, text.contains("Caused by: java.lang.IllegalStateException: inner\n"));
        assertTrue(text, text.contains("\tat jp.cradle.link.SystemNamesTest.anExceptionKeepsItsCausesWithinTheFrameBudget"));

        String bounded = SystemNames.throwable(deep(300), 50);
        int frames = bounded.split("\tat ", -1).length - 1;
        assertEquals(50, frames);
        assertTrue(bounded, bounded.contains("frames not logged"));
    }

    @Test
    public void aCircularCauseDoesNotLoop() {
        RuntimeException first = new RuntimeException("first");
        RuntimeException second = new RuntimeException("second", first);
        first.initCause(second);
        String text = SystemNames.throwable(second, 100);
        assertTrue(text, text.contains("[circular reference: java.lang.RuntimeException: second]"));
    }

    private static RuntimeException deep(int depth) {
        if (depth == 0) return new RuntimeException("deep");
        return deep(depth - 1);
    }

    @Test
    public void anAnrExcerptLeadsWithTheMainThreadAndDropsTheFingerprint() {
        StringBuilder other = new StringBuilder("\"worker\" prio=5 tid=9 Waiting\n");
        for (int index = 0; index < 2000; index++) other.append("  at worker.frame").append(index).append('\n');
        String trace = "----- pid 123 at 2026-12-17 -----\nCmd line: jp.cradle.link\nBuild fingerprint: 'brand/device/x:15/ID/1:user/release-keys'\nABI: 'arm64'\n\n"
            + other + "\n\"main\" prio=5 tid=1 Blocked\n  at jp.cradle.link.MainActivity.render(MainActivity.java:1)\n\n";
        String excerpt = SystemNames.anrExcerpt(trace, 8192, 4096);
        assertFalse(excerpt, excerpt.contains("fingerprint"));
        assertTrue(excerpt, excerpt.contains("Cmd line: jp.cradle.link"));
        assertTrue(excerpt, excerpt.contains("\"main\" prio=5 tid=1 Blocked\n  at jp.cradle.link.MainActivity.render"));
        assertTrue(excerpt, excerpt.indexOf("\"main\"") < excerpt.indexOf("\"worker\""));
        assertTrue(excerpt.length() + " chars", excerpt.length() <= 4096);
        assertTrue(excerpt, excerpt.contains("chars cut]"));
    }

    @Test
    public void binaryTombstonesYieldTheirReadableParts() {
        byte[] text = "plain text trace\n".getBytes(StandardCharsets.UTF_8);
        assertFalse(SystemNames.looksBinary(text, text.length));
        byte[] binary = {0x0a, 0x07, 'S', 'I', 'G', 'S', 'E', 'G', 'V', 0x12, 0x00, 0x01, 'l', 'i', 'b', 'c', '.', 's', 'o',
            0x02, 'x', 0x03, 'S', 'I', 'G', 'S', 'E', 'G', 'V'};
        assertTrue(SystemNames.looksBinary(binary, binary.length));
        assertEquals("SIGSEGV\nlibc.so\n", SystemNames.printableStrings(binary, binary.length, 6, 100));
        assertEquals("SIGSEGV\n[...]", SystemNames.printableStrings(binary, binary.length, 6, 12));
        assertFalse(SystemNames.looksBinary(new byte[0], 0));
    }

    @Test
    public void meminfoFieldsArePicked() {
        String meminfo = "MemTotal:        7654321 kB\nMemAvailable:    1234567 kB\nSwapTotal:       4194300 kB\nSwapFree:         100000 kB\n";
        assertEquals("MemAvailable=1234567kB, SwapFree=100000kB", SystemNames.meminfo(meminfo, "MemAvailable", "Missing", "SwapFree"));
        assertEquals("", SystemNames.meminfo("", "SwapTotal"));
    }

    @Test
    public void sizesAndClipping() {
        assertEquals("512 B", SystemNames.bytes(512));
        assertEquals("1.5 KB", SystemNames.bytes(1536));
        assertEquals("3.0 GB", SystemNames.bytes(3L << 30));
        assertEquals("unknown", SystemNames.bytes(-1));
        assertEquals("short", SystemNames.clip("short", 10));
        String clipped = SystemNames.clip("x".repeat(1000), 100);
        assertTrue(clipped, clipped.length() <= 100);
        assertTrue(clipped, clipped.endsWith("chars cut]\n"));
        assertEquals("", SystemNames.clip(null, 5));
    }

    @Test
    public void theStateSummaryNeverSplitsACharacter() {
        assertArrayEquals("abc".getBytes(StandardCharsets.UTF_8), SystemNames.utf8Within("abc", 128));
        byte[] cut = SystemNames.utf8Within("ああああ", 7);
        assertEquals(6, cut.length);
        assertEquals("ああ", new String(cut, StandardCharsets.UTF_8));
    }

    private static final String HEX_SECRET = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    @Test
    public void aProtobufTombstoneKeepsOnlyCrashFacts() throws Exception {
        byte[] frame = message(varint(1, 0x4f0c8), string(4, "abort"), varint(5, 164),
            string(6, "/apex/com.android.runtime/lib64/bionic/libc.so"), string(8, "aabbccddeeff00112233445566778899aabbccdd"));
        byte[] register = message(string(1, "x0"), varint(2, 0x7fdeadbeefL));
        byte[] memory = message(string(1, "[stack]"), varint(2, 0x7fff0000L),
            bytes(3, ("password=hunter2 " + HEX_SECRET + " SuperSecretToken123ABCxyz7890").getBytes(StandardCharsets.UTF_8)));
        byte[] main = message(varint(1, 1234), string(2, "main"), bytes(3, register), bytes(4, frame), bytes(4, frame),
            bytes(5, memory));
        byte[] render = message(varint(1, 1240), string(2, "RenderThread"));
        byte[] signal = message(varint(1, 6), string(2, "SIGABRT"), varint(3, -1L), string(4, "SI_TKILL"));
        byte[] tombstone = message(varint(1, 3), string(2, "brand/device/x:15/ID/1:user/release-keys"), varint(5, 1234),
            varint(6, 1234), string(9, "jp.cradle.link"), bytes(10, signal),
            string(14, "Check failed: key " + HEX_SECRET),
            bytes(15, message(string(1, "null pointer dereference"))),
            bytes(16, message(varint(1, 1240), bytes(2, render))),
            bytes(16, message(varint(1, 1234), bytes(2, main))),
            bytes(18, message(string(1, "main"), bytes(2, message(string(7, "token=SuperSecretToken123ABCxyz7890"))))),
            bytes(19, message(varint(1, 3), string(2, "/data/user/0/jp.cradle.link/files/db.key"))));

        String text = SystemNames.tombstone(tombstone, tombstone.length, 12 * 1024);
        assertTrue(text, text.startsWith("signal 6 (SIGABRT), code -1 (SI_TKILL)\n"));
        assertTrue(text, text.contains("Abort message: 'Check failed: key [blob]'\n"));
        assertTrue(text, text.contains("Cause: null pointer dereference\n"));
        assertTrue(text, text.contains("thread 1234 \"main\" (crashing)\n"
            + "  #00 pc 000000000004f0c8  /apex/com.android.runtime/lib64/bionic/libc.so (abort+164)\n"
            + "  #01 pc "));
        assertTrue(text, text.indexOf("\"main\"") < text.indexOf("\"RenderThread\""));
        for (String leak : new String[] {"hunter2", HEX_SECRET, "SuperSecret", "db.key", "brand/device", "[stack]", "aabbccdd",
                "jp.cradle.link"}) {
            assertFalse(leak + " in " + text, text.contains(leak));
        }
    }

    @Test
    public void aRecordThatIsNoTombstoneYieldsOnlyCrashFactStrings() {
        byte[] data = ("\u0001\u0002SIGSEGV\u0000password=hunter2abc\u0000/system/lib64/libc.so\u0000"
            + "SuperSecretToken123ABCxyz7890\u0000plain words here\u0000").getBytes(StandardCharsets.ISO_8859_1);
        String text = SystemNames.tombstone(data, data.length, 4096);
        assertTrue(text, text.contains("SIGSEGV\n/system/lib64/libc.so\n"));
        assertFalse(text, text.contains("hunter2"));
        assertFalse(text, text.contains("SuperSecret"));
        assertFalse(text, text.contains("plain words"));
    }

    @Test
    public void aTextTombstoneKeepsSignalAbortThreadsAndFrames() {
        String trace = "*** *** *** *** *** *** *** *** *** *** *** *** *** *** *** ***\n"
            + "Build fingerprint: 'brand/device/x:11/ID/1:user/release-keys'\n"
            + "pid: 4321, tid: 4330, name: launcher-log  >>> jp.cradle.link <<<\n"
            + "signal 6 (SIGABRT), code -1 (SI_TKILL), fault addr --------\n"
            + "Abort message: 'mongo key " + HEX_SECRET + "'\n"
            + "    x0  0000000000000000  x1  00000000000010e2  x2  0000000000000006\n"
            + "backtrace:\n"
            + "      #00 pc 000000000004f0c8  /apex/com.android.runtime/lib64/bionic/libc.so (abort+164) (BuildId: aabbccddeeff00112233445566778899aabbccdd)\n"
            + "memory near x1:\n"
            + "    0000007fdeadbe00 64726f7773736170 327265746e75683d  password=hunter2\n"
            + "open files:\n"
            + "    fd 3: /data/user/0/jp.cradle.link/files/db.key\n";
        String text = SystemNames.nativeTraceLines(trace, 8192);
        assertTrue(text, text.contains("pid: 4321, tid: 4330, name: launcher-log  >>> jp.cradle.link <<<\n"));
        assertTrue(text, text.contains("signal 6 (SIGABRT), code -1 (SI_TKILL), fault addr --------\n"));
        assertTrue(text, text.contains("Abort message: 'mongo key [blob]'\n"));
        assertTrue(text, text.contains("  #00 pc 000000000004f0c8  /apex/com.android.runtime/lib64/bionic/libc.so (abort+164) (BuildId: [blob])\n"));
        for (String leak : new String[] {"hunter2", HEX_SECRET, "db.key", "brand/device", "deadbe", "x0  "}) {
            assertFalse(leak + " in " + text, text.contains(leak));
        }
        assertTrue(text, text.contains("other lines not logged"));
    }

    @Test
    public void blobsAreStrippedButNamesAndPathsStay() {
        assertEquals("key [blob] end", SystemNames.withoutBlobs("key " + HEX_SECRET + " end"));
        assertEquals("token [blob]", SystemNames.withoutBlobs("token dGhpc0lzQVNlY3JldFRva2VuMTIzNDU2"));
        assertEquals("t=[blob];", SystemNames.withoutBlobs("t=eyJhbGciOiJIUzI1NiJ9-abc_DEF123;"));
        String symbol = "(_ZN3art9ArtMethod6InvokeEPNS_6ThreadEPjjPNS_6JValueEPKc+200)";
        assertEquals(symbol, SystemNames.withoutBlobs(symbol));
        String path = "/apex/com.android.runtime/lib64/bionic/libc.so";
        assertEquals(path, SystemNames.withoutBlobs(path));
        String java = "at jp.cradle.link.MainActivity.render(MainActivity.java:1) Landroid/app/ActivityThread$H";
        assertEquals(java, SystemNames.withoutBlobs(java));
        assertEquals("", SystemNames.withoutBlobs(null));
    }

    private static byte[] message(byte[]... fields) throws java.io.IOException {
        java.io.ByteArrayOutputStream out = new java.io.ByteArrayOutputStream();
        for (byte[] field : fields) out.write(field);
        return out.toByteArray();
    }

    private static byte[] varint(int field, long value) {
        java.io.ByteArrayOutputStream out = new java.io.ByteArrayOutputStream();
        writeVarint(out, (long) field << 3);
        writeVarint(out, value);
        return out.toByteArray();
    }

    private static byte[] string(int field, String value) {
        return bytes(field, value.getBytes(StandardCharsets.UTF_8));
    }

    private static byte[] bytes(int field, byte[] value) {
        java.io.ByteArrayOutputStream out = new java.io.ByteArrayOutputStream();
        writeVarint(out, ((long) field << 3) | 2);
        writeVarint(out, value.length);
        out.write(value, 0, value.length);
        return out.toByteArray();
    }

    private static void writeVarint(java.io.ByteArrayOutputStream out, long value) {
        while ((value & ~0x7fL) != 0) {
            out.write((int) ((value & 0x7f) | 0x80));
            value >>>= 7;
        }
        out.write((int) value);
    }
}
