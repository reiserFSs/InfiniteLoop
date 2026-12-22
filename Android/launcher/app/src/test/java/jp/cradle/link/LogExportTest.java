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
    public void truncatedLogsDropThePartialFirstLine() throws Exception {
        String record = "12-07 03:22:00.000 7 7 I Unity: safe\n";
        String input = "token=abcdef0123456789\ncontinuation-secret\nmore-secret\n" + record;
        assertEquals(record, new String(LogExport.tailCompleteLines(
            new ByteArrayInputStream(bytes(input)), bytes("ret\nmore-secret\n" + record).length), StandardCharsets.UTF_8));
        assertEquals(record, new String(LogExport.tailCompleteLines(
            new ByteArrayInputStream(bytes("old\n" + record)), bytes(record).length), StandardCharsets.UTF_8));
        assertEquals(0, LogExport.tailCompleteLines(new ByteArrayInputStream(bytes("token=longsecret")), 4).length);
        assertEquals(0, LogExport.tailCompleteLines(new ByteArrayInputStream(bytes("token=longsecret\ncontinuation-secret\n")), 25).length);
        assertEquals("short\n", new String(LogExport.tailCompleteLines(
            new ByteArrayInputStream(bytes("short\n")), 10), StandardCharsets.UTF_8));
    }

    @Test
    public void truncatedMongoRecordsResumeAtCompleteRecord() throws Exception {
        String record = "{\"t\":{\"$date\":\"2026-12-10T12:00:00Z\"},\"s\":\"I\",\"c\":\"NETWORK\",\"id\":1,\"ctx\":\"initandlisten\",\"msg\":\"ready\"}\n";
        String input = "token=long-value\ncontinuation-value\n" + record;
        byte[] result = LogExport.tailCompleteLines(new ByteArrayInputStream(bytes(input)), bytes("value\n" + record).length, "mongodb.log");
        assertEquals(record, new String(result, StandardCharsets.UTF_8));
        assertTrue(!new String(result, StandardCharsets.UTF_8).contains("continuation-value"));
        assertTrue(!LogRedaction.isRecordBoundary("{\"t\":{\"$date\":\"partial", "mongodb.log"));
    }

    @Test
    public void truncatedSetupResumesAtKnownPhaseAndRedactsContinuations() throws Exception {
        String record = "phase=Installing Ubuntu status=running\n";
        String input = "token=long-value\ncontinuation-value\n" + record + "token=abc\ncontinued-value\n";
        byte[] result = LogExport.tailCompleteLines(new ByteArrayInputStream(bytes(input)), bytes("value\n" + record + "token=abc\ncontinued-value\n").length, "install.log");
        String safe = LogRedaction.text(new String(result, StandardCharsets.UTF_8), "install.log");
        assertTrue(safe.contains(record));
        assertTrue(!safe.contains("continuation-value"));
        assertTrue(!safe.contains("continued-value"));
        assertTrue(!LogRedaction.isRecordBoundary("phase=arbitrary status=running"));
    }

    @Test
    public void clientLogDoesNotTreatSetupMarkersAsBoundaries() throws Exception {
        String input = "token=abc\nInstalling\ncontinuation-value\n";
        assertTrue(!LogRedaction.text(input).contains("continuation-value"));
        assertEquals(0, LogExport.tailCompleteLines(new ByteArrayInputStream(bytes(input)), bytes("abc\nInstalling\ncontinuation-value\n").length, "client.log").length);
    }

    @Test
    public void progressTailKeepsCompleteMarkersAfterTruncation() throws Exception {
        String input = "discard-partial\nphase=Installing Ubuntu status=running\nphase=Setup complete status=ok\n";
        byte[] result = LogExport.progressTail(new ByteArrayInputStream(bytes(input)), bytes("partial\nphase=Installing Ubuntu status=running\nphase=Setup complete status=ok\n").length);
        assertEquals("phase=Setup complete status=ok", LogExport.lastLine(new String(result, StandardCharsets.UTF_8), "phase="));
    }

    @Test
    public void composeWritesEverySectionAndMarksMissingOnes() {
        String text = new String(LogExport.compose("event one", Arrays.asList(
            new LogExport.Section("Server log", bytes("line a")),
            new LogExport.Section("Relay log", null),
            new LogExport.Section("MongoDB log", bytes("line b\n")))), StandardCharsets.UTF_8);
        assertTrue(text, text.startsWith("Infinite Loop diagnostics\n\nDigest\n=== Digest"));
        assertTrue(text, text.contains("=== End of digest ===\n\nApp events\nevent one\n"));
        assertTrue(text.contains("\nServer log\nline a\n"));
        assertTrue(text.contains("\nRelay log\nUnavailable.\n"));
        assertTrue(text.endsWith("\nMongoDB log\nline b\n"));
    }

    @Test
    public void theDigestReadsTheLauncherLogAndTheRuntimeSections() {
        String launcher = "diagnostics" + LogRedaction.LAUNCHER_LOG_MARKER
            + "2026-12-17 10:00:00.000+0900 +5ms pid=7 [main] #1 net: probe failed: connection refused\n";
        String install = "2026-12-17T10:00:01.000+0900 [termux/step] begins: Installing Ubuntu (running); 'start' took 1000 ms;"
            + " 1000 ms since the command started\n2026-12-17T10:00:09.000+0900 [guest/fail] exit 1 at line 9\n";
        String text = new String(LogExport.compose(launcher, Arrays.asList(
            new LogExport.Section("Server install log", bytes(install), "install.log"),
            new LogExport.Section("Relay log", bytes("relay failed\n"), "relay.log"))), StandardCharsets.UTF_8);
        int digest = text.indexOf("\nDigest\n");
        int events = text.indexOf("\nApp events\n");
        assertTrue(text, digest > 0 && events > digest);
        String head = text.substring(digest, events);
        assertTrue(head, head.contains("net: 1 of 1"));
        assertTrue(head, head.contains("--- Runtime log install.log"));
        assertTrue(head, head.contains("last step begun: Installing Ubuntu (running)"));
        assertTrue(head, !head.contains("Runtime log relay.log"));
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
    public void redactSdkCredentialsFromClientLogs() {
        String redacted = LogRedaction.text("autoToken=abc temp_token=def client_secret=ghi sdkuserid=123 cuid=456 loginName=alice code=abcdef0123456789abcdef code=123456 status=71001");
        for (String secret : Arrays.asList("abc", "def", "ghi", "123", "456", "alice")) {
            assertTrue(!redacted.contains(secret));
        }
        assertTrue(!redacted.contains("code=123456"));
        assertTrue(redacted.contains("status=71001"));
    }

    @Test
    public void redactEscapedJsonAndDeviceIdentifiers() {
        String boundary = "12-07 03:22:00.000 7 7 I Unity: ";
        String raw = boundary + "{\"message\":\"{\\\"token\\\":\\\"nested-secret\\\"}\"}\n"
            + boundary + "{\"password\":\"first\\\"second-secret\"}\n"
            + boundary + "krToken=third-secret deviceNum=device-secret androidId=id-secret devId=dev-secret jyDid=jy-secret kuroDataDeviceId=kuro-secret code=12345678901234567890 code=abc123\n"
            + boundary + "token=\nnext-line-secret\n" + boundary.replace("Unity:", "Other:") + "status=71001\n";
        String safe = LogRedaction.text(raw);
        for (String secret : Arrays.asList("nested-secret", "first", "second-secret", "third-secret",
            "device-secret", "id-secret", "dev-secret", "jy-secret", "kuro-secret", "12345678901234567890", "abc123", "next-line-secret")) {
            assertTrue(!safe.contains(secret));
        }
        assertTrue(safe.contains("status=71001"));
    }

    @Test
    public void redactMultilineAndUnknownTokenNotations() {
        String boundary = "12-07 03:22:00.000 7 7 I Unity: ";
        String[] samples = {
            "{\"token\"\n : \"part-one\"\npart-two\npart-three\n",
            "token=\npart-one\npart-two\npart-three\n",
            "m_accessToken=part-one\n part-two\n part-three\n",
            "customAuthToken=part-one\npart-two\npart-three\n",
            "oauth_token_secret=part-one\npart-two\npart-three\n",
            "Authorization: Bearer\n part-one\n part-two\npart-three\n",
            "\"token\": {\n  \"value\": \"part-one\"\n  \"extra\": \"part-two\"\n}\n",
            "<customToken>part-one\npart-two\npart-three</customToken>\n",
            "token part-one\npart-two\npart-three\n"
        };
        for (String sample : samples) {
            String safe = LogRedaction.text(boundary + sample + boundary.replace("Unity:", "Other:") + "resumed status=71001\n");
            for (String secret : Arrays.asList("part-one", "part-two", "part-three")) assertTrue(!safe.contains(secret));
            assertTrue(safe.contains("resumed status=71001"));
        }
        String crOnly = LogRedaction.text("token=\rfirst-secret\rsecond-secret\rthird-secret\r");
        for (String secret : Arrays.asList("first-secret", "second-secret", "third-secret")) assertTrue(!crOnly.contains(secret));
    }

    @Test
    public void unicodeKeysAndPrefixedContinuationsAreMasked() {
        String header = "12-07 03:22:00.000 7 7 I Unity: ";
        String raw = header + "{\"\\u0074oken\":\"unicode-secret\"}\n"
            + header.replace("00.000", "00.001") + "continuation-secret\n" + header.replace("00.000", "00.002") + "another-secret\n"
            + header.replace("Unity:", "Other:") + "normal status=71001\n";
        String safe = LogRedaction.text(raw);
        for (String value : Arrays.asList("unicode-secret", "continuation-secret", "another-secret")) assertTrue(!safe.contains(value));
        assertTrue(safe.contains("normal status=71001"));
        assertTrue(LogRedaction.text(header + "ordinary log\n").contains("ordinary log"));
    }

    @Test
    public void otpCodesAreMaskedWhileStatusIsRetained() {
        String safe = LogRedaction.text("verificationCode=123456 smsCode=234567 verify_code=345678 otp=456789 oneTimeCode=567890 phoneCode=678901 status=71001");
        for (String secret : Arrays.asList("123456", "234567", "345678", "456789", "567890", "678901")) assertTrue(!safe.contains(secret));
        assertTrue(safe.contains("status=71001"));
        assertTrue(LogRedaction.text("<httpStatusCode>71001</httpStatusCode>").contains("<httpStatusCode>71001</httpStatusCode>"));
        assertTrue(!LogRedaction.text("<verificationCode>123456</verificationCode>").contains("123456"));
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

    @Test
    public void launcherAndRuntimeTraceRecordsEndAFollowOnRedaction() {
        String input = "password:\n    hunter2-continued\n"
            + "2026-12-17 23:34:45.123+0900 +12ms pid=42 [main] #7 nav: Opened play screen\n"
            + "token=abc\n"
            + "2026-12-17T23:34:46.007+0900 [guest/relay] started pid 99\n";
        String safe = LogRedaction.text(input, "start-cradle.log");
        assertTrue(!safe.contains("hunter2-continued"));
        assertTrue(safe.contains("nav: Opened play screen"));
        assertTrue(safe.contains("[guest/relay] started pid 99"));
        assertTrue(!safe.contains("abc"));
    }

    @Test
    public void appTextLeavesTheAlreadyRedactedLauncherLogAlone() {
        String launcher = "2026-12-17 23:34:45.123+0900 +12ms pid=42 [main] #7 accounts: Account edit failed\n"
            + "2026-12-17 23:34:45.200+0900 +89ms pid=42 [main] #8 state: runtime ready mongo=locked\n";
        String safe = LogRedaction.appText("Device: test\npassword: hunter2\n" + LogRedaction.LAUNCHER_LOG_MARKER + launcher);
        assertTrue(!safe.contains("hunter2"));
        assertTrue(safe.endsWith(LogRedaction.LAUNCHER_LOG_MARKER + launcher));
    }
}
