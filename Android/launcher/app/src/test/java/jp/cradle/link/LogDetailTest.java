package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

import java.io.IOException;
import java.net.UnknownHostException;

import org.junit.Test;

public class LogDetailTest {
    @Test
    public void addressesKeepSchemeHostAndPathOnly() {
        assertEquals("https://objects.githubusercontent.com/a/b.apk",
            LogDetail.url("https://user:pw@objects.githubusercontent.com/a/b.apk?X-Amz-Signature=abc#part"));
        assertEquals("http://127.0.0.1:8080/", LogDetail.url("http://127.0.0.1:8080/?token=1"));
        assertTrue(LogDetail.url("not an address").startsWith("("));
    }

    @Test
    public void exceptionsNameTheirCausesWithoutQueries() {
        IOException error = new IOException("GET https://h.example/p?token=secret failed", new UnknownHostException("github.com"));
        String brief = LogDetail.brief(error);
        assertTrue(brief, brief.contains("java.io.IOException: GET https://h.example/p?[query omitted] failed"));
        assertTrue(brief, brief.contains("java.net.UnknownHostException: github.com"));
        assertFalse(brief, brief.contains("secret"));
        String full = LogDetail.throwable(error);
        assertTrue(full, full.contains("\n  at "));
        assertTrue(full, full.contains("Caused by: java.net.UnknownHostException"));
    }

    @Test
    public void progressIsWorthALineOncePerTenPercent() {
        LogDetail.Milestones milestones = new LogDetail.Milestones();
        int lines = 0;
        for (long done = 0; done <= 1000; done += 7) if (milestones.due(done, 1000, 0)) lines++;
        assertTrue("lines " + lines, lines <= 11);
        LogDetail.Milestones unknown = new LogDetail.Milestones();
        assertTrue(unknown.due(1, -1, 0));
        assertFalse(unknown.due(2, -1, 4_999));
        assertTrue(unknown.due(3, -1, 5_000));
    }

    @Test
    public void sizesAndRatesReadPlainly() {
        assertEquals("512 B", LogDetail.bytes(512));
        assertEquals("1048576 B (1.0 MB)", LogDetail.bytes(1 << 20));
        assertEquals("unknown", LogDetail.bytes(-1));
        assertEquals("1.00 MB/s", LogDetail.rate(1 << 20, 1000));
        assertEquals("012345678901...", LogDetail.prefix("0123456789012345678901234567890123456789"));
    }

    @Test
    public void loggingNeverThrowsWithoutAndroid() {
        LogDetail.event("test", "a line");
        LogDetail.changed("test", "key", "v", "changed");
        LogDetail.repeated("test", "channel", "same", "error", 0);
        LogDetail.repeated("test", "channel", "same", "error", 1);
        LogDetail.recovered("test", "channel", "recovered");
    }

    @Test
    public void addressesAreDescribedNotWritten() {
        assertEquals("http://private:8080", LogDetail.address("http://192.168.1.20:8080/path?token=1"));
        assertEquals("socks5://loopback:1080", LogDetail.address("socks5://127.0.0.1:1080"));
        assertEquals("http://hostname:3128", LogDetail.address("http://user:pw@proxy.example.com:3128"));
        assertEquals("https://public:443", LogDetail.address("https://8.8.8.8"));
        assertEquals("http://loopback:80", LogDetail.address("http://localhost"));
        assertEquals("loopback:18084", LogDetail.address("127.0.0.1:18084"));
        assertEquals("private:22", LogDetail.address("10.0.0.5:22"));
        assertEquals("private:9", LogDetail.address("172.20.1.1:9"));
        assertEquals("public:9", LogDetail.address("172.32.1.1:9"));
        assertEquals("private:9", LogDetail.address("100.64.0.1:9"));
        assertEquals("any:8080", LogDetail.address("0.0.0.0:8080"));
        assertEquals("http://loopback:8080", LogDetail.address("http://[::1]:8080"));
        assertEquals("http://private:8080", LogDetail.address("http://[fe80::1%wlan0]:8080"));
        assertEquals("http://private:8080", LogDetail.address("http://[fd00::12]:8080"));
        assertEquals("http://public:8080", LogDetail.address("http://[2001:db8::1]:8080"));
        assertEquals("http://private:1", LogDetail.address("http://[::ffff:192.168.0.1]:1"));
        assertEquals("loopback", LogDetail.address("::1"));
        assertEquals("hostname:443", LogDetail.address("game.example.org:443"));
        assertEquals("none", LogDetail.address(" "));
        assertEquals("null", LogDetail.address(null));
        for (String raw : new String[] {"http://192.168.1.20:8080", "http://proxy.example.com:3128", "https://8.8.8.8"}) {
            String described = LogDetail.address(raw);
            assertFalse(described, described.contains("192.168") || described.contains("example") || described.contains("8.8.8.8"));
        }
    }

    @Test
    public void procNetSocketsAreDescribed() {
        assertEquals("loopback:8080", LogDetail.procNetAddress("0100007F", "1F90"));
        assertEquals("private:27017", LogDetail.procNetAddress("0201A8C0", "6989"));
        assertEquals("any:2335", LogDetail.procNetAddress("00000000", "091F"));
        assertEquals("loopback:8080", LogDetail.procNetAddress("0000000000000000FFFF00000100007F", "1F90"));
        assertEquals("loopback:8080", LogDetail.procNetAddress("00000000000000000000000001000000", "1F90"));
        assertEquals("any:8080", LogDetail.procNetAddress("00000000000000000000000000000000", "1F90"));
        assertTrue(LogDetail.procNetAddress("XYZ", "1F90").startsWith("("));
        assertEquals("tcp loopback:8080 state 0A; tcp6 any:2335 state 0A",
            LogRedaction.text("tcp 0100007F:1F90 state 0A; tcp6 00000000000000000000000000000000:091F state 0A"));
    }

    @Test
    public void polledResultsAreLoggedOnlyWhenTheyChange() {
        long minute = 60_000L;
        assertTrue(LogDetail.polled("test", "poll-a", "mode=running", "first", 0));
        assertFalse(LogDetail.polled("test", "poll-a", "mode=running", "same", minute));
        assertFalse(LogDetail.polled("test", "poll-a", "mode=running", "same", 14 * minute));
        assertTrue(LogDetail.polled("test", "poll-a", "mode=running", "same", 15 * minute));
        assertFalse(LogDetail.polled("test", "poll-a", "mode=running", "same", 16 * minute));
        assertTrue(LogDetail.polled("test", "poll-a", "mode=stopped", "changed", 16 * minute + 1));
        assertTrue(LogDetail.polled("test", "poll-b", "mode=stopped", "other channel", 16 * minute + 2));
        assertTrue(LogDetail.isPolled("jp.cradle.link.RUNTIME_STATE"));
        assertFalse(LogDetail.isPolled("jp.cradle.link.STACK_START_RESULT"));
        assertFalse(LogDetail.isPolled(null));
    }

    @Test
    public void addressLiteralsInMessagesAreDescribed() {
        assertEquals("failed to connect to /loopback (port 18084) from /private (port 40000) after 2000ms",
            LogDetail.withoutAddresses("failed to connect to /127.0.0.1 (port 18084) from /192.168.1.5 (port 40000) after 2000ms"));
        assertEquals("from private and loopback, at 23:34:45.123",
            LogDetail.withoutAddresses("from fe80::1%wlan0 and ::1, at 23:34:45.123"));
        assertEquals("version 1.5.8 of AscNet", LogDetail.withoutAddresses("version 1.5.8 of AscNet"));
        String brief = LogDetail.brief(new java.net.ConnectException("failed to connect to github.com/140.82.112.3 (port 443) from /10.0.0.7"));
        assertTrue(brief, brief.contains("github.com/public (port 443) from /private"));
    }
}
