package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

import java.util.ArrayList;
import java.util.Date;
import java.util.List;
import java.util.function.BiConsumer;
import java.util.function.LongSupplier;

import org.junit.After;
import org.junit.Before;
import org.junit.Test;

public class LogFlowTest {
    private final List<String> lines = new ArrayList<>();
    private final long[] now = {1000};
    private BiConsumer<String, String> sink;
    private LongSupplier clock;

    @Before
    public void capture() {
        sink = LogFlow.sink;
        clock = LogFlow.clock;
        LogFlow.sink = (tag, message) -> lines.add(tag + ": " + message);
        LogFlow.clock = () -> now[0];
    }

    @After
    public void restore() {
        LogFlow.sink = sink;
        LogFlow.clock = clock;
    }

    @Test
    public void aFlowLogsItsStartStepsAndEndWithDurations() {
        String id = LogFlow.start("play", "region=global");
        assertTrue(id, id.matches("play#\\d+"));
        assertTrue(LogFlow.isOpen(id));
        now[0] += 250;
        LogFlow.step(id, "relay connected");
        now[0] += 750;
        assertNull(LogFlow.end(id, "game launched"));
        assertFalse(LogFlow.isOpen(id));
        assertEquals("flow: flow " + id + " start: region=global", lines.get(0));
        assertEquals("flow: flow " + id + " step +250 ms: relay connected", lines.get(1));
        assertEquals("flow: flow " + id + " end after 1000 ms: game launched", lines.get(2));
    }

    @Test
    public void idsCountUpAndKindsAreSafeWords() {
        String first = LogFlow.start("export", null);
        String second = LogFlow.start("export", "");
        long a = Long.parseLong(first.substring(first.indexOf('#') + 1));
        long b = Long.parseLong(second.substring(second.indexOf('#') + 1));
        assertTrue(b > a);
        assertEquals("flow: flow " + first + " start", lines.get(0));
        assertEquals("apk-install", LogFlow.kind("apk install"));
        assertEquals("flow", LogFlow.kind(null));
        assertTrue(LogFlow.start("a b#c", null).startsWith("a-b-c#"));
    }

    @Test
    public void endingTwiceOrANullIdIsHarmless() {
        String id = LogFlow.start("update", null);
        LogFlow.end(id, "done");
        LogFlow.end(id, "done again");
        LogFlow.end(null, "nothing");
        LogFlow.step(null, "nothing");
        assertEquals(3, lines.size());
        assertTrue(lines.get(2), lines.get(2).contains(" end (start not seen in this process, or ended already): done again"));
    }

    @Test
    public void restartEndsTheOpenFlowFirst() {
        String first = LogFlow.start("play", null);
        String second = LogFlow.restart(first, "play", "again");
        assertFalse(LogFlow.isOpen(first));
        assertTrue(LogFlow.isOpen(second));
        assertTrue(lines.get(1), lines.get(1).contains(first + " end after 0 ms: superseded by a new play flow"));
        LogFlow.end(second, "ok");
    }

    @Test
    public void aFailingSinkDoesNotBreakTheFlow() {
        LogFlow.sink = (tag, message) -> { throw new IllegalStateException("no disk"); };
        String id = LogFlow.start("install", null);
        LogFlow.step(id, "x");
        assertNull(LogFlow.end(id, "y"));
    }

    @Test
    public void theDigestFollowsFlowsWrittenThroughTheLauncherLog() {
        StringBuilder log = new StringBuilder();
        long[] at = {0};
        LogFlow.sink = (tag, message) -> log.append(LauncherLog.line(new Date(1_800_000_000_000L + at[0]), at[0], 9, "main", tag, message));
        String play = LogFlow.start("play", "region=global");
        at[0] += 400;
        now[0] += 400;
        LogFlow.step(play, "server ready");
        at[0] += 600;
        now[0] += 600;
        LogFlow.end(play, "game launched");
        String install = LogFlow.start("install", null);
        String digest = LogDigest.build(log.toString(), null);
        assertTrue(digest, digest.contains("install: 1 started, 0 ended; play: 1 started, 1 ended"));
        assertTrue(digest, digest.contains(play + " ") && digest.contains("(1.0 s): game launched [1 step]"));
        assertTrue(digest, digest.contains("[run 1] " + install + " started"));
        LogFlow.end(install, "test over");
    }
}
