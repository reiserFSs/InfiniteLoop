package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

import java.time.LocalDate;
import java.util.Date;
import java.util.LinkedHashMap;
import java.util.Locale;
import java.util.Map;

import org.junit.Test;

public class LogDigestTest {
    /** 2026-12-17 10:00:00.000 +0900. */
    private static final long BASE = (LocalDate.of(2026, 12, 17).toEpochDay() * 86400L + 10 * 3600L - 9 * 3600L) * 1000L;

    /** A launcher log line as LauncherLog.line writes it, in +0900, without its redaction (for speed). */
    private static String line(long offsetMs, long boot, int pid, String tag, String message) {
        long at = BASE + offsetMs + 9 * 3600_000L;
        long day = Math.floorDiv(at, 86400_000L);
        long ms = Math.floorMod(at, 86400_000L);
        LocalDate date = LocalDate.ofEpochDay(day);
        return String.format(Locale.ROOT, "%04d-%02d-%02d %02d:%02d:%02d.%03d+0900 +%dms pid=%d [main] #%d %s: %s\n",
            date.getYear(), date.getMonthValue(), date.getDayOfMonth(), ms / 3600_000, ms / 60_000 % 60, ms / 1000 % 60, ms % 1000,
            boot, pid, offsetMs, tag, message.replace("\n", "\n    "));
    }

    private static String trace(int second, String side, String topic, String message) {
        return String.format(Locale.ROOT, "2026-12-17T10:%02d:%02d.000+0900 [%s/%s] %s\n", second / 60, second % 60, side, topic, message);
    }

    private static String digest(String launcher) {
        return LogDigest.build(launcher, null);
    }

    @Test
    public void linesWrittenByTheLauncherLogAreParsed() {
        String text = LauncherLog.line(new Date(BASE), 1234, 77, "main", "termux", "first\nsecond")
            + LauncherLog.line(new Date(BASE + 1000), 2234, 77, "main", "net", "connect failed");
        String digest = digest(text);
        assertTrue(digest, digest.contains("Launcher log: 2 entries in 3 lines"));
        assertTrue(digest, digest.contains("process runs: 1"));
        assertTrue(digest, digest.contains("net: 1 of 1"));
    }

    @Test
    public void processRunsSayHowEachEnded() {
        String log = line(0, 5000, 100, "process", "=== process start === launcher 1.6.0")
            + line(1000, 6000, 100, "life", "onCreate fresh")
            + line(2000, 7000, 100, "life", "onDestroy finishing=true changingConfigurations=false")
            + line(10_000, 15_000, 200, "process", "=== process start === launcher 1.6.0")
            + line(11_000, 16_000, 200, "life", "onStop screen=HOME finishing=false")
            + line(20_000, 25_000, 300, "process", "=== process start === launcher 1.6.0")
            + line(20_500, 25_500, 300, "exit", "process jp.cradle.link pid=200 ended 2026-12-17 10:00:12 (8s ago) reason=LOW_MEMORY status=0 importance=CACHED -> Android ended it for memory")
            + line(21_000, 26_000, 300, "crash", "uncaught exception in thread \"main\" (main, priority 5)\njava.lang.IllegalStateException: boom")
            + line(40_000, 900, 400, "process", "=== process start === launcher 1.6.0")
            + line(41_000, 1900, 400, "app", "ready");
        String digest = digest(log);
        assertTrue(digest, digest.contains("process runs: 4"));
        assertTrue(digest, digest.contains("run 1 pid=100"));
        assertTrue(digest, digest.contains("closed by the user"));
        assertTrue(digest, digest.contains("run 2 pid=200"));
        assertTrue(digest, digest.contains("ended without a goodbye (last activity event: onStop screen=HOME finishing=false)"));
        assertTrue(digest, digest.contains("Android's exit record: reason=LOW_MEMORY status=0"));
        assertTrue(digest, digest.contains("CRASHED at 10:00:21.000"));
        assertTrue(digest, digest.contains("[first after a reboot: time since boot went back]"));
        assertTrue(digest, digest.contains("last run in the log"));
    }

    @Test
    public void gapsOverTwoMinutesAreListed() {
        String log = line(0, 1, 1, "app", "a") + line(60_000, 2, 1, "app", "b") + line(240_000, 3, 1, "app", "c");
        String digest = digest(log);
        assertTrue(digest, digest.contains("gaps over 2 min: 1"));
        assertTrue(digest, digest.contains("10:01:00.000+0900 -> 10:04:00.000 (3 min 0 s, run 1)"));
    }

    @Test
    public void failuresAreCountedPerTagWithoutBenignWording() {
        String log = line(0, 1, 1, "export", "zip export: 0 failures, no errors")
            + line(1, 1, 1, "life", "window focus lost screen=HOME")
            + line(2, 1, 1, "net", "probe timed out after 5000 ms")
            + line(3, 1, 1, "termux", "#3 NOT SENT setup.sh start -> RUN_RESULT (Termux disabled) [screen=HOME phase=0 play=0]")
            + line(4, 1, 1, "vpn", "stopped\nCaused by: java.io.IOException: broken pipe")
            + line(5, 1, 1, "app", "permission denied by the user")
            + line(6, 1, 1, "app", "all good");
        String digest = digest(log);
        assertTrue(digest, digest.contains("Failure-looking entries: 4;"));
        assertTrue(digest, digest.contains("app: 1 of 2"));
        assertTrue(digest, digest.contains("vpn: 1 of 1"));
        assertFalse(digest, digest.contains("export: 1"));
        assertFalse(digest, digest.contains("life: 1"));
        assertTrue(digest, digest.contains("> Caused by: java.io.IOException: broken pipe"));
        assertTrue(LogDigest.looksFailed("ANR in jp.cradle.link"));
        assertTrue(LogDigest.looksFailed("java.net.SocketTimeoutException"));
        assertTrue(LogDigest.looksFailed("connection refused"));
        assertTrue(LogDigest.looksFailed("process killed"));
        assertFalse(LogDigest.looksFailed("stderr=0 chars exit=0 err=OK errmsg="));
        assertFalse(LogDigest.looksFailed("relay connected"));
    }

    @Test
    public void onlyTheLastEightyFailuresAreQuoted() {
        StringBuilder log = new StringBuilder();
        for (int index = 0; index < 100; index++) log.append(line(index, index, 1, "net", "attempt " + index + " failed"));
        String digest = digest(log.toString());
        assertTrue(digest, digest.contains("Last 80 failure-looking entries (of 100)"));
        assertTrue(digest, digest.contains("attempt 99 failed"));
        assertTrue(digest, digest.contains("attempt 20 failed"));
        assertFalse(digest, digest.contains("attempt 19 failed"));
    }

    @Test
    public void theStateTimelineCondensesRepeatsAndKeepsTheLastSixty() {
        StringBuilder log = new StringBuilder();
        for (int index = 0; index < 3; index++) log.append(line(index, 1, 1, "screen", "screen off"));
        for (int index = 0; index < 70; index++) log.append(line(100 + index, 1, 1, "nav", "HOME -> S" + index));
        log.append(line(500, 1, 1, "state", "mode STOPPED -> LOCAL [screen=HOME]"));
        log.append(line(501, 1, 1, "app", "not a state line"));
        String digest = digest(log.toString());
        assertTrue(digest, digest.contains("last 60 changes of 74 entries"));
        assertTrue(digest, digest.contains("state: mode STOPPED -> LOCAL [screen=HOME]"));
        assertTrue(digest, digest.contains("nav: HOME -> S69"));
        assertFalse(digest, digest.contains("nav: HOME -> S10\n"));
        String repeats = digest(line(0, 1, 1, "screen", "screen off") + line(1, 1, 1, "screen", "screen off")
            + line(2, 1, 1, "screen", "screen off"));
        assertTrue(repeats, repeats.contains("screen: screen off (x3)"));
    }

    @Test
    public void termuxCommandsAreMatchedToTheirAnswersWithinOneProcess() {
        String context = " [screen=HOME phase=0 play=0]";
        String log = line(0, 1, 10, "termux", "#1 sent setup.sh status -> STATUS" + context)
            + line(900, 1, 10, "termux", "#1 STATUS answered in 900 ms: exit=0 err=OK stdout=12 chars stderr=0 chars for setup.sh status")
            + line(1000, 1, 10, "termux", "#2 sent setup.sh start -> RUN_RESULT" + context)
            + line(1100, 1, 10, "termux", "#3 NOT SENT setup.sh stop -> STOP_RESULT (Termux disabled)" + context)
            + line(1200, 1, 10, "termux", "#4 sent setup.sh install -> INSTALL_RESULT" + context)
            + line(1300, 1, 10, "termux", "#4 INSTALL_RESULT replaced by #5 before it answered (100 ms); its answer will be dropped")
            + line(1300, 1, 10, "termux", "#5 sent setup.sh install -> INSTALL_RESULT" + context)
            + line(61_300, 1, 10, "termux", "#5 INSTALL_RESULT answered in 60000 ms: exit=1 err=OK stdout=0 chars stderr=10 chars")
            + line(70_000, 1, 10, "termux", "#6 sent setup.sh account-list -> ACCOUNT_LIST" + context)
            + line(80_000, 1, 20, "process", "=== process start ===")
            + line(81_000, 1, 20, "termux", "#? ACCOUNT_LIST answered (no command known in this process: sent before a restart or a repeat): exit=0 err=OK")
            + line(82_000, 1, 20, "termux", "#2 sent setup.sh state -> RUNTIME_STATE" + context)
            + line(90_000, 1, 20, "app", "end");
        String digest = digest(log);
        assertTrue(digest, digest.contains("Termux commands: 6 sent, 1 NOT SENT, 3 answers (1 for a command of an earlier process or a repeat), 1 replaced"));
        assertTrue(digest, digest.contains("Sent without any answer: 3"));
        assertTrue(digest, digest.contains("[run 1] #2 RUN_RESULT sent 10:00:01.000, 1 min 29 s before the log ends; its process (run 1) ended 1 min 9 s later: setup.sh start"));
        assertTrue(digest, digest.contains("[run 1] #6 ACCOUNT_LIST"));
        assertTrue(digest, digest.contains("[run 2] #2 RUNTIME_STATE sent 10:01:22.000, 8.0 s before the log ends; its process still ran"));
        assertFalse(digest, digest.contains("#4 INSTALL_RESULT sent"));
        int slow = digest.indexOf("1 min 0 s [run 1] #5 INSTALL_RESULT answered 10:01:01.300: exit=1 err=OK for setup.sh install");
        int fast = digest.indexOf("900 ms [run 1] #1 STATUS answered");
        assertTrue(digest, slow > 0 && fast > slow);
        assertTrue(digest, digest.contains("INSTALL_RESULT: 2 / 1 / 0 / 1 min 0 s, 1 min 0 s"));
        assertTrue(digest, digest.contains("STOP_RESULT: 0 / 0 / 1"));
    }

    @Test
    public void runtimeTracesGiveThePhaseStepsTimedCommandsAndFailures() {
        String install = "phase=Preparing Termux status=running\n"
            + trace(0, "termux", "start", "setup.sh install")
            + trace(1, "termux", "step", "begins: Preparing Termux (running); 'start' took 1000 ms; 1000 ms since the command started")
            + trace(3, "termux", "run", "pkg: started: pkg install -y proot-distro")
            + trace(9, "termux", "run", "pkg: exit 0 after 6000 ms")
            + trace(10, "guest", "step", "begins: Installing system packages (running); 'Preparing Termux' took 9000 ms; 10000 ms since the command started")
            + trace(11, "guest", "run", "apt: started: apt-get install -y mongodb")
            + "Downloading 10%\rDownloading 50%\rE: Failed to fetch some archives\n"
            + trace(70, "guest", "fail", "exit 137 (SIGKILL: often Android killing it) at line 900 during step 'Installing system packages', 60000 ms into the command: apt-get password=hunter2")
            + "phase=Installing system packages status=failed exit=137 line=900 command=apt-get\n"
            + trace(71, "termux", "end", "setup.sh install ended: exit 137 after 71000 ms");
        Map<String, String> runtime = new LinkedHashMap<>();
        runtime.put("install.log", install);
        String digest = LogDigest.build("", runtime);
        assertTrue(digest, digest.contains("Runtime log install.log: 11 lines, 8 trace lines"));
        assertTrue(digest, digest.contains("last phase line: Installing system packages (failed) exit=137 line=900 command=apt-get"));
        assertTrue(digest, digest.contains("last step begun: Installing system packages (running) at 10:00:10.000, 1 min 1 s before the last trace line"));
        assertTrue(digest, digest.contains("  start: 1.0 s [termux]"));
        assertTrue(digest, digest.contains("  Preparing Termux: 9.0 s [guest]"));
        assertTrue(digest, digest.contains("  pkg: exit 0 after 6.0 s [termux]"));
        assertTrue(digest, digest.contains("timed commands started without an end"));
        assertTrue(digest, digest.contains("apt: 10:00:11.000 apt-get install -y mongodb"));
        assertTrue(digest, digest.contains("failure report lines: 2"));
        assertTrue(digest, digest.contains("exit 137 (SIGKILL"));
        assertFalse(digest, digest.contains("hunter2"));
        assertTrue(digest, digest.contains("end: 2026-12-17T10:01:11.000+0900 [termux/end] setup.sh install ended: exit 137"));
        assertTrue(digest, digest.contains("E: Failed to fetch some archives"));
        assertFalse(digest, digest.contains("Downloading 10%"));
    }

    @Test
    public void flowsAreListedOpenAndEnded() {
        String log = line(0, 1, 1, "flow", "flow play#1 start: region=global")
            + line(500, 1, 1, "flow", "flow play#1 step +500 ms: relay connected")
            + line(5000, 1, 1, "flow", "flow play#1 end after 5000 ms: game launched")
            + line(6000, 1, 1, "flow", "flow install#2 start")
            + line(7000, 1, 1, "flow", "flow install#2 step +1000 ms: Installing Ubuntu")
            + line(8000, 1, 1, "flow", "flow export#3 start")
            + line(9000, 1, 1, "flow", "flow export#3 end after 1000 ms: failed: IOException");
        String digest = digest(log);
        assertTrue(digest, digest.contains("export: 1 started, 1 ended (1 failing); install: 1 started, 0 ended; play: 1 started, 1 ended"));
        assertTrue(digest, digest.contains("[run 1] install#2 started 10:00:06.000; last step 10:00:07.000 +1000 ms: Installing Ubuntu"));
        assertTrue(digest, digest.contains("[run 1] play#1 10:00:00.000 -> 10:00:05.000 (5.0 s): game launched [1 step]"));
    }

    @Test
    public void theDiagnosticsBeforeTheMarkerAreNotTheLauncherLog() {
        String text = "Diagnostics: error budget 5, failed nothing\n" + LogRedaction.LAUNCHER_LOG_MARKER + line(0, 1, 1, "app", "fine");
        String digest = digest(text);
        assertTrue(digest, digest.contains("Launcher log: 1 entries"));
        assertTrue(digest, digest.contains("Failure-looking entries: 0;"));
    }

    @Test
    public void theDigestNeverExceedsItsLimit() {
        StringBuilder log = new StringBuilder();
        String noise = "x".repeat(2000);
        for (int index = 0; index < 3000; index++) {
            log.append(line(index * 200_000L, index, index / 10, "tag" + (index % 50), "failed " + noise));
            log.append(line(index * 200_000L + 1, index, index / 10, "termux", "#" + index + " sent setup.sh " + noise + " -> RESULT" + index + " [screen=HOME]"));
            log.append(line(index * 200_000L + 2, index, index / 10, "flow", "flow k" + index + "#" + index + " start: " + noise));
            log.append(line(index * 200_000L + 3, index, index / 10, "nav", "screen " + index + noise));
        }
        Map<String, String> runtime = new LinkedHashMap<>();
        for (int file = 0; file < 12; file++) {
            StringBuilder text = new StringBuilder();
            for (int index = 0; index < 500; index++) text.append(trace(index % 3600, "guest", "fail", "boom " + noise));
            runtime.put("mod-" + file + ".log", text.toString());
        }
        String digest = LogDigest.build(log.toString(), runtime);
        assertTrue(digest.length() + " chars", digest.length() <= LogDigest.MAX_CHARS);
        assertTrue(digest, digest.contains("--- Process runs"));
        assertTrue(digest, digest.contains("--- Last 80 failure-looking entries"));
        assertTrue(digest, digest.contains("section cut"));
    }

    @Test
    public void aFourMebibyteLogIsDigestedQuickly() {
        StringBuilder log = new StringBuilder(4 << 20);
        String[] tags = {"net", "termux", "life", "state", "vpn", "export", "flow", "accounts"};
        int index = 0;
        while (log.length() < (4 << 20)) {
            String tag = tags[index % tags.length];
            String message;
            switch (tag) {
                case "termux": message = index % 16 == 1 ? "#" + index + " sent setup.sh status -> STATUS [screen=HOME phase=0 play=0]"
                    : "#" + (index - 8) + " STATUS answered in " + (index % 997) + " ms: exit=0 err=OK stdout=3 chars stderr=0 chars"; break;
                case "flow": message = index % 16 == 6 ? "flow play#" + index + " start: region=global" : "flow play#" + (index - 8) + " end after 1200 ms: launched"; break;
                case "net": message = index % 5 == 0 ? "probe failed: timeout after 5000 ms" : "network available wifi validated"; break;
                default: message = "event " + index + " with some ordinary detail to make the line about as long as a real one";
            }
            log.append(line(index * 50L, index, 1000 + index / 20000, tag, index % 40 == 0 ? message + "\ncontinuation line one\ncontinuation two" : message));
            index++;
        }
        Map<String, String> runtime = new LinkedHashMap<>();
        StringBuilder trace = new StringBuilder();
        for (int line = 0; trace.length() < (512 << 10); line++) trace.append(trace(line % 3600, "guest", line % 7 == 0 ? "step" : "svc",
            line % 7 == 0 ? "begins: Step " + line + " (running); 'Step " + (line - 7) + "' took 70 ms; 9 ms since the command started" : "health ok"));
        runtime.put("start-cradle.log", trace.toString());
        LogDigest.build(log.toString(), runtime);
        long started = System.nanoTime();
        String digest = LogDigest.build(log.toString(), runtime);
        long took = (System.nanoTime() - started) / 1_000_000L;
        assertTrue("took " + took + " ms", took < 2000);
        assertTrue(digest, digest.contains("Launcher log: " + index + " entries"));
        assertTrue(digest, digest.length() <= LogDigest.MAX_CHARS);
    }

    @Test
    public void runtimeLogNamesAreRecognised() {
        for (String name : new String[] {"install.log", "install.log.tmp", "start-cradle.log", "start-cradle.log.tmp", "maintenance.log",
            "relay-only.log", "update-runtime.log", "mod-apply.log", "cdn-audit.log.tmp", "client-log.log"}) {
            assertTrue(name, LogDigest.isRuntimeLog(name));
        }
        for (String name : new String[] {"relay.log", "mongodb.log", "client.log", "update-progress.txt", "outbound-proxy.log", null}) {
            assertFalse(String.valueOf(name), LogDigest.isRuntimeLog(name));
        }
    }

    @Test
    public void civilDaysMatchJavaTime() {
        for (LocalDate date : new LocalDate[] {LocalDate.of(1970, 1, 1), LocalDate.of(2000, 2, 29), LocalDate.of(2026, 12, 17),
            LocalDate.of(2026, 3, 1), LocalDate.of(1969, 12, 31), LocalDate.of(2100, 12, 31)}) {
            assertEquals(date.toString(), date.toEpochDay(), LogDigest.days(date.getYear(), date.getMonthValue(), date.getDayOfMonth()));
        }
    }

    @Test
    public void emptyAndMissingInputGiveAShortDigest() {
        String digest = LogDigest.build(null, null);
        assertTrue(digest, digest.startsWith("=== Digest"));
        assertTrue(digest, digest.contains("no entries found"));
        assertTrue(digest, digest.contains("--- Runtime logs\nnone provided"));
        assertTrue(LogDigest.build("garbage\nmore garbage", new LinkedHashMap<>()).contains("2 not in the log format"));
    }

    @Test
    public void durationsReadNaturally() {
        assertEquals("950 ms", LogDigest.duration(950));
        assertEquals("1.5 s", LogDigest.duration(1500));
        assertEquals("2 min 5 s", LogDigest.duration(125_000));
        assertEquals("3 h 20 min", LogDigest.duration(12_000_000));
        assertEquals("2 d 1 h", LogDigest.duration(2 * 86_400_000L + 3_600_000));
    }
}
