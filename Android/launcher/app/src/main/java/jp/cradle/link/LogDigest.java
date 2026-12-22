package jp.cradle.link;

import java.util.ArrayDeque;
import java.util.ArrayList;
import java.util.Collections;
import java.util.Comparator;
import java.util.HashMap;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.PriorityQueue;
import java.util.regex.Matcher;
import java.util.regex.Pattern;

/**
 * A short reading guide put at the top of every log export, so that a problem on a phone can be found without reading
 * megabytes of log: what the launcher log covers, each process run and how it ended, the gaps, which tags failed how often,
 * the last failure lines, the state and screen timeline, flows, Termux commands that never got an answer or were slow, and
 * for each runtime log (setup.sh and update-runtime.sh traces) the last phase, its failure report and how long each step took.
 *
 * <p>Pure Java, one pass over each text and bounded memory: a 4 MiB log is digested in well under a second on a phone. The
 * result never exceeds {@link #MAX_CHARS}. Launcher log lines are quoted as they are (they were redacted when written);
 * runtime log lines are redacted one by one before they are quoted.
 */
final class LogDigest {
    static final int MAX_CHARS = 64 * 1024;
    static final long GAP_MS = 2 * 60_000L;
    static final int TAGS_SHOWN = 30;
    static final int FAILURES_SHOWN = 80;
    static final int STATES_SHOWN = 60;
    static final int SLOWEST_SHOWN = 15;
    static final int RUNS_SHOWN = 40;
    static final int GAPS_SHOWN = 30;
    static final int UNANSWERED_SHOWN = 40;
    static final int FLOWS_SHOWN = 30;
    static final int CLIP = 360;
    private static final int TRACKED_LIMIT = 4000;
    private static final int CONTINUATIONS_CHECKED = 40;
    static final List<String> STATE_TAGS = List.of("state", "screen", "nav", "wizard");

    // "2026-12-17 22:40:01.123+0900 +5ms pid=1 [main] #7 tag: message", see LauncherLog.line.
    private static final Pattern HEADER = Pattern.compile(
        "^(\\d{4})-(\\d{2})-(\\d{2}) (\\d{2}):(\\d{2}):(\\d{2})\\.(\\d{3})([+-])(\\d{2})(\\d{2}) \\+(-?\\d+)ms pid=(-?\\d+) \\[(.*?)\\] #(\\d+) ([^:\\s]+): ?(.*)$");
    private static final Pattern FAILURE = Pattern.compile(
        "(?i)\\b(?:fail|error|refused|timeout|time out|timed out|crash|denied|killed|lost|not sent|anr\\b)|exception");
    /** Wording that only says that nothing failed; removed before {@link #FAILURE} is looked for. */
    private static final Pattern BENIGN = Pattern.compile(
        "(?i)\\b(?:0|no|zero|without) (?:failures?|errors?|crash(?:es)?|timeouts?)\\b|\\b(?:failures?|failed|errors?|crash(?:es)?|timeouts?)[=:] ?0\\b|focus lost");
    private static final Pattern DISPATCH = Pattern.compile("^#(\\d+) (sent|NOT SENT) (.*)$");
    private static final Pattern ANSWER = Pattern.compile("^#(\\d+|\\?) (\\S+) answered(?: in (\\d+) ms)?(.*)$");
    private static final Pattern REPLACED = Pattern.compile("^#(\\d+) (\\S+) replaced by #(\\d+) before it answered");
    private static final Pattern FLOW = Pattern.compile("^flow (\\S+#\\d+) (start|step|end)\\b(.*)$");
    private static final Pattern FLOW_DURATION = Pattern.compile("^ after (\\d+) ms:? ?(.*)$");
    private static final Pattern EXIT_RECORD = Pattern.compile("^process \\S+ pid=(\\d+) ended .*?(reason=.*)$");
    // Runtime traces: "2026-12-17T22:40:01.123+0900 [termux/topic] message", see setup.sh trace().
    private static final Pattern TRACE = Pattern.compile(
        "^(\\d{4})-(\\d{2})-(\\d{2})T(\\d{2}):(\\d{2}):(\\d{2})\\.(\\d{3})([+-])(\\d{2})(\\d{2}) \\[([^\\]/\\s]+)/([^\\]\\s]+)\\] (.*)$");
    private static final Pattern PHASE = Pattern.compile("^phase=(.*?) status=(\\S+)(.*)$");
    private static final Pattern STEP = Pattern.compile("^begins: (.*) \\(([^()]*)\\); '(.*)' took (-?\\d+) ms; (-?\\d+) ms since the command started");
    private static final Pattern TIMED_END = Pattern.compile("^(.*?): (exit -?\\d+.*) after (-?\\d+) ms$");
    private static final Pattern TIMED_START = Pattern.compile("^(.*?): started: (.*)$");

    private LogDigest() { }

    /** Whether a file of the log folder is written by setup.sh or update-runtime.sh with trace lines. */
    static boolean isRuntimeLog(String name) {
        if (name == null) return false;
        String base = name.endsWith(".tmp") ? name.substring(0, name.length() - 4) : name;
        if (!base.endsWith(".log")) return false;
        return base.equals("install.log") || base.equals("start-cradle.log") || base.equals("relay-only.log")
            || base.equals("maintenance.log") || base.equals("client-log.log") || base.startsWith("update-")
            || base.startsWith("mod-") || base.startsWith("cdn-");
    }

    /** The digest, never null and never longer than {@link #MAX_CHARS}; a failure while digesting is described instead. */
    static String build(String launcherText, Map<String, String> runtimeLogs) {
        long started = System.nanoTime();
        try {
            Launcher launcher = new Launcher();
            launcher.scan(launcherText == null ? "" : launcherText);
            List<Runtime> runtimes = new ArrayList<>();
            if (runtimeLogs != null) {
                for (Map.Entry<String, String> entry : runtimeLogs.entrySet()) {
                    if (entry.getValue() == null) continue;
                    Runtime runtime = new Runtime(entry.getKey());
                    runtime.scan(entry.getValue());
                    runtimes.add(runtime);
                }
            }
            Out out = new Out(MAX_CHARS);
            launcher.write(out, runtimes, (System.nanoTime() - started) / 1_000_000L);
            return out.text();
        } catch (RuntimeException | StackOverflowError | OutOfMemoryError error) {
            return "Digest unavailable: " + error.getClass().getName() + (error.getMessage() == null ? "" : ": "
                + clip(error.getMessage(), 200)) + "\n";
        }
    }

    // ---------------------------------------------------------------------------------------------------------------- //

    static boolean looksFailed(String text) {
        if (text == null || text.isEmpty()) return false;
        Matcher failure = FAILURE.matcher(text);
        if (!failure.find()) return false;
        if (!BENIGN.matcher(text).find()) return true;
        return FAILURE.matcher(BENIGN.matcher(text).replaceAll(" ")).find();
    }

    /** Milliseconds since the epoch of a local time with its zone offset; matcher groups 1-10 as in HEADER and TRACE. */
    private static long epoch(Matcher m) {
        int year = Integer.parseInt(m.group(1));
        int month = Integer.parseInt(m.group(2));
        int day = Integer.parseInt(m.group(3));
        long seconds = days(year, month, day) * 86400L + Integer.parseInt(m.group(4)) * 3600L
            + Integer.parseInt(m.group(5)) * 60L + Integer.parseInt(m.group(6));
        int offset = (Integer.parseInt(m.group(9)) * 60 + Integer.parseInt(m.group(10))) * 60;
        if (m.group(8).equals("-")) offset = -offset;
        return (seconds - offset) * 1000L + Integer.parseInt(m.group(7));
    }

    /** Days since 1970-01-01 of a proleptic Gregorian date. */
    static long days(int year, int month, int day) {
        int y = month <= 2 ? year - 1 : year;
        int era = Math.floorDiv(y, 400);
        int yoe = y - era * 400;
        int doy = (153 * (month + (month > 2 ? -3 : 9)) + 2) / 5 + day - 1;
        int doe = yoe * 365 + yoe / 4 - yoe / 100 + doy;
        return era * 146097L + doe - 719468L;
    }

    static String duration(long millis) {
        if (millis < 0) return "-" + duration(-millis);
        if (millis < 1000) return millis + " ms";
        if (millis < 60_000) return String.format(Locale.ROOT, "%.1f s", millis / 1000.0);
        if (millis < 3_600_000) return (millis / 60_000) + " min " + (millis / 1000 % 60) + " s";
        if (millis < 86_400_000L) return (millis / 3_600_000) + " h " + (millis / 60_000 % 60) + " min";
        return (millis / 86_400_000L) + " d " + (millis / 3_600_000 % 24) + " h";
    }

    static String clip(String text, int max) {
        if (text == null) return "";
        return text.length() <= max ? text : text.substring(0, max) + "...(" + text.length() + " chars)";
    }

    /** "22:40:01.123" from "2026-12-17 22:40:01.123+0900", for lists inside one day; the full stamp elsewhere. */
    private static String clock(String stamp) {
        return stamp != null && stamp.length() >= 23 ? stamp.substring(11, 23) : String.valueOf(stamp);
    }

    // ---------------------------------------------------------------------------------------------------------------- //

    /** One process of the launcher: consecutive lines of one pid, or the lines after a process start banner. */
    private static final class Run {
        final int number;
        final String pid;
        final String firstStamp;
        final long firstEpoch;
        final long firstBoot;
        String lastStamp;
        long lastEpoch;
        long lastBoot;
        int entries;
        boolean banner;
        boolean afterReboot;
        String crash;
        String lastLife;
        String exitRecord;

        Run(int number, String pid, String stamp, long epoch, long boot) {
            this.number = number;
            this.pid = pid;
            this.firstStamp = stamp;
            this.firstEpoch = epoch;
            this.firstBoot = boot;
            this.lastStamp = stamp;
            this.lastEpoch = epoch;
            this.lastBoot = boot;
        }

        boolean closedByUser() {
            return lastLife != null && lastLife.startsWith("onDestroy finishing=true");
        }
    }

    private static final class Dispatch {
        final Run run;
        final String id;
        final String what;
        final String action;
        final String stamp;
        final long epoch;
        final long order;

        Dispatch(Run run, String id, String what, String action, String stamp, long epoch, long order) {
            this.run = run;
            this.id = id;
            this.what = what;
            this.action = action;
            this.stamp = stamp;
            this.epoch = epoch;
            this.order = order;
        }
    }

    private static final class Answer {
        final int run;
        final String id;
        final String action;
        final long took;
        final String stamp;
        final String what;
        final String outcome;

        Answer(int run, String id, String action, long took, String stamp, String what, String outcome) {
            this.run = run;
            this.id = id;
            this.action = action;
            this.took = took;
            this.stamp = stamp;
            this.what = what;
            this.outcome = outcome;
        }
    }

    private static final class Flow {
        final int run;
        final String id;
        final String stamp;
        final String details;
        final long order;
        String lastStep;
        int steps;

        Flow(int run, String id, String stamp, String details, long order) {
            this.run = run;
            this.id = id;
            this.stamp = stamp;
            this.details = details;
            this.order = order;
        }
    }

    private static final class Launcher {
        int physicalLines;
        int entries;
        int unparsed;
        int dropped;
        long chars;
        String firstStamp;
        String lastStamp;
        long firstEpoch = Long.MIN_VALUE;
        long lastEpoch = Long.MIN_VALUE;
        final List<Run> runs = new ArrayList<>();
        int runCount;
        final Map<String, Run> runByPid = new HashMap<>();
        Run run;
        final Map<String, int[]> tags = new HashMap<>();
        final ArrayDeque<String> failures = new ArrayDeque<>();
        int failureCount;
        final ArrayDeque<String[]> states = new ArrayDeque<>();
        final int[] stateRepeat = new int[1];
        int stateCount;
        final ArrayDeque<String> gaps = new ArrayDeque<>();
        int gapCount;
        int clockBack;
        // Termux accounting.
        final LinkedHashMap<String, Dispatch> pending = new LinkedHashMap<>();
        final Map<String, long[]> actions = new HashMap<>();
        final PriorityQueue<Answer> slowest = new PriorityQueue<>(Comparator.comparingLong(answer -> answer.took));
        int dispatched;
        int notSent;
        int answered;
        int unknownAnswers;
        int replaced;
        int forgotten;
        long order;
        // Flows.
        final LinkedHashMap<String, Flow> openFlows = new LinkedHashMap<>();
        final ArrayDeque<String> endedFlows = new ArrayDeque<>();
        final PriorityQueue<long[]> slowFlows = new PriorityQueue<>(Comparator.comparingLong(entry -> entry[0]));
        final List<String> slowFlowText = new ArrayList<>();
        final Map<String, int[]> flowKinds = new HashMap<>();
        // The entry being read, kept until its continuation lines are seen.
        String entryHeader;
        String entryTag;
        int entryRun;
        boolean entryFailed;
        String entryFailedLine;
        int entryContinuations;

        void scan(String text) {
            int start = 0;
            int marker = text.lastIndexOf(LogRedaction.LAUNCHER_LOG_MARKER);
            if (marker >= 0) start = marker + LogRedaction.LAUNCHER_LOG_MARKER.length();
            chars = text.length() - start;
            Matcher header = HEADER.matcher("");
            int length = text.length();
            while (start < length) {
                int end = text.indexOf('\n', start);
                if (end < 0) end = length;
                int stop = end > start && text.charAt(end - 1) == '\r' ? end - 1 : end;
                String line = text.substring(start, stop);
                start = end + 1;
                physicalLines++;
                if (line.startsWith("    ") && entryHeader != null) {
                    continuation(line);
                    continue;
                }
                if (line.trim().isEmpty()) continue;
                header.reset(line);
                if (!header.matches()) {
                    unparsed++;
                    continue;
                }
                finishEntry();
                entry(line, header);
            }
            finishEntry();
        }

        private void continuation(String line) {
            entryContinuations++;
            if (entryFailed || entryContinuations > CONTINUATIONS_CHECKED) return;
            if (looksFailed(line)) {
                entryFailed = true;
                entryFailedLine = line.trim();
            }
        }

        private void finishEntry() {
            if (entryHeader == null) return;
            if (entryFailed) {
                failureCount++;
                tags.get(entryTag)[1]++;
                String text = "[run " + entryRun + "] " + clip(entryHeader, CLIP);
                if (entryFailedLine != null) text += "\n      > " + clip(entryFailedLine, 200);
                if (entryContinuations > 0) text += "\n      (+" + entryContinuations + " continuation line"
                    + (entryContinuations == 1 ? "" : "s") + ")";
                failures.addLast(text);
                if (failures.size() > FAILURES_SHOWN) failures.removeFirst();
            }
            entryHeader = null;
        }

        private void entry(String line, Matcher header) {
            entries++;
            long epoch = epoch(header);
            String stamp = line.substring(0, 28);
            long boot = Long.parseLong(header.group(11));
            String pid = header.group(12);
            String tag = header.group(15);
            String message = header.group(16);
            if (firstStamp == null) {
                firstStamp = stamp;
                firstEpoch = epoch;
            } else {
                long delta = epoch - lastEpoch;
                if (delta > GAP_MS) {
                    gapCount++;
                    gaps.addLast(lastStamp + " -> " + clock(stamp) + " (" + duration(delta) + ", run " + run.number
                        + (run.pid.equals(pid) ? "" : " -> next run") + ")");
                    if (gaps.size() > GAPS_SHOWN) gaps.removeFirst();
                } else if (delta < -1000) {
                    clockBack++;
                }
            }
            lastStamp = stamp;
            lastEpoch = epoch;
            boolean banner = tag.equals("process") && message.startsWith("=== process start ===");
            if (run == null || !run.pid.equals(pid) || (banner && run.entries > 0 && run.banner)) {
                Run previous = run;
                run = new Run(++runCount, pid, stamp, epoch, boot);
                run.afterReboot = previous != null && boot >= 0 && previous.lastBoot >= 0 && boot < previous.lastBoot;
                runs.add(run);
                if (runs.size() > RUNS_SHOWN * 4) runs.remove(0);
                if (runByPid.size() >= TRACKED_LIMIT) runByPid.clear();
                runByPid.put(pid, run);
            }
            run.banner |= banner;
            run.entries++;
            run.lastStamp = stamp;
            run.lastEpoch = epoch;
            run.lastBoot = boot;
            String counted = tags.containsKey(tag) || tags.size() < TRACKED_LIMIT ? tag : "(other tags)";
            tags.computeIfAbsent(counted, unused -> new int[2])[0]++;
            entryHeader = line;
            entryTag = counted;
            entryRun = run.number;
            entryContinuations = 0;
            entryFailedLine = null;
            entryFailed = looksFailed(message);
            switch (tag) {
                case "log":
                    if (message.startsWith("dropped ")) dropped++;
                    break;
                case "crash":
                    if (run.crash == null) run.crash = clock(stamp) + " " + clip(message, 160);
                    break;
                case "life":
                    run.lastLife = message;
                    break;
                case "exit":
                    exitRecord(message);
                    break;
                case "termux":
                    termux(message, stamp, epoch);
                    break;
                case "flow":
                    flow(message, stamp);
                    break;
                default:
                    break;
            }
            if (STATE_TAGS.contains(tag)) state(tag, message, stamp);
        }

        private void exitRecord(String message) {
            Matcher exit = EXIT_RECORD.matcher(message);
            if (!exit.find()) return;
            Run ended = runByPid.get(exit.group(1));
            if (ended != null && ended != run && ended.exitRecord == null) ended.exitRecord = clip(exit.group(2), 220);
        }

        private void state(String tag, String message, String stamp) {
            stateCount++;
            String[] last = states.peekLast();
            if (last != null && last[1].equals(tag) && last[2].equals(message) && last[4].equals(String.valueOf(run.number))) {
                last[3] = String.valueOf(Integer.parseInt(last[3]) + 1);
                return;
            }
            states.addLast(new String[] {stamp, tag, message, "1", String.valueOf(run.number)});
            if (states.size() > STATES_SHOWN) states.removeFirst();
        }

        private void termux(String message, String stamp, long epoch) {
            Matcher dispatch = DISPATCH.matcher(message);
            if (dispatch.matches()) {
                String rest = dispatch.group(3);
                int context = rest.lastIndexOf(" [screen=");
                int arrow = rest.lastIndexOf(" -> ", context < 0 ? rest.length() : context);
                String what = arrow < 0 ? rest : rest.substring(0, arrow);
                String action = "?";
                if (arrow >= 0) {
                    String tail = rest.substring(arrow + 4, context < 0 ? rest.length() : context);
                    int space = tail.indexOf(' ');
                    action = space < 0 ? tail : tail.substring(0, space);
                }
                long[] stats = action(action);
                if (dispatch.group(2).equals("sent")) {
                    dispatched++;
                    stats[0]++;
                    String key = run.number + "#" + dispatch.group(1);
                    pending.put(key, new Dispatch(run, dispatch.group(1), what, action, stamp, epoch, order++));
                    if (pending.size() > TRACKED_LIMIT) {
                        String oldest = pending.keySet().iterator().next();
                        pending.remove(oldest);
                        forgotten++;
                    }
                } else {
                    notSent++;
                    stats[2]++;
                }
                return;
            }
            Matcher answer = ANSWER.matcher(message);
            if (answer.find()) {
                answered++;
                String action = answer.group(2);
                long[] stats = action(action);
                stats[1]++;
                Dispatch sent = answer.group(1).equals("?") ? null : pending.remove(run.number + "#" + answer.group(1));
                if (answer.group(1).equals("?")) unknownAnswers++;
                if (answer.group(3) != null) {
                    long took = Long.parseLong(answer.group(3));
                    stats[3] += took;
                    stats[4] = Math.max(stats[4], took);
                    stats[5]++;
                    String outcome = answer.group(4);
                    if (outcome.startsWith(": ")) outcome = outcome.substring(2);
                    int cut = outcome.indexOf(" stdout=");
                    if (cut >= 0) outcome = outcome.substring(0, cut);
                    slowest.add(new Answer(run.number, answer.group(1), action, took, stamp, sent == null ? null : sent.what,
                        clip(outcome, 120)));
                    if (slowest.size() > SLOWEST_SHOWN) slowest.poll();
                }
                return;
            }
            Matcher replacedBy = REPLACED.matcher(message);
            if (replacedBy.find()) {
                replaced++;
                pending.remove(run.number + "#" + replacedBy.group(1));
            }
        }

        private long[] action(String action) {
            long[] stats = actions.get(action);
            if (stats == null) {
                if (actions.size() >= TRACKED_LIMIT) action = "(other actions)";
                // sent, answered, not sent, total ms, max ms, timed answers
                stats = actions.computeIfAbsent(action, unused -> new long[6]);
            }
            return stats;
        }

        private void flow(String message, String stamp) {
            Matcher flow = FLOW.matcher(message);
            if (!flow.matches()) return;
            String id = flow.group(1);
            String key = run.number + "|" + id;
            String rest = flow.group(3).trim();
            String kind = id.substring(0, id.lastIndexOf('#'));
            int[] counts = flowKinds.get(kind);
            if (counts == null) {
                if (flowKinds.size() >= 200) kind = "(other flows)";
                // started, ended, ended with a failure
                counts = flowKinds.computeIfAbsent(kind, unused -> new int[3]);
            }
            switch (flow.group(2)) {
                case "start":
                    counts[0]++;
                    openFlows.put(key, new Flow(run.number, id, stamp, clip(rest.startsWith(":") ? rest.substring(1).trim() : rest, 160), order++));
                    if (openFlows.size() > TRACKED_LIMIT) openFlows.remove(openFlows.keySet().iterator().next());
                    break;
                case "step": {
                    Flow open = openFlows.get(key);
                    if (open != null) {
                        open.steps++;
                        open.lastStep = clock(stamp) + " " + clip(rest, 160);
                    }
                    break;
                }
                default: {
                    counts[1]++;
                    Flow open = openFlows.remove(key);
                    Matcher timed = FLOW_DURATION.matcher(flow.group(3));
                    long took = timed.matches() ? Long.parseLong(timed.group(1)) : -1;
                    String outcome = timed.matches() ? timed.group(2) : rest;
                    if (looksFailed(outcome)) counts[2]++;
                    String text = "[run " + run.number + "] " + id + " " + (open == null ? "?" : clock(open.stamp)) + " -> "
                        + clock(stamp) + (took < 0 ? "" : " (" + duration(took) + ")") + ": " + clip(outcome, 160)
                        + (open == null || open.steps == 0 ? "" : " [" + open.steps + " step" + (open.steps == 1 ? "" : "s") + "]");
                    endedFlows.addLast(text);
                    if (endedFlows.size() > FLOWS_SHOWN) endedFlows.removeFirst();
                    if (took >= 0) {
                        slowFlowText.add(text);
                        slowFlows.add(new long[] {took, slowFlowText.size() - 1});
                        if (slowFlows.size() > 10) slowFlows.poll();
                        if (slowFlowText.size() > TRACKED_LIMIT) compactSlowFlows();
                    }
                    break;
                }
            }
        }

        private void compactSlowFlows() {
            List<long[]> kept = new ArrayList<>(slowFlows);
            List<String> texts = new ArrayList<>();
            slowFlows.clear();
            for (long[] entry : kept) {
                texts.add(slowFlowText.get((int) entry[1]));
                slowFlows.add(new long[] {entry[0], texts.size() - 1});
            }
            slowFlowText.clear();
            slowFlowText.addAll(texts);
        }

        void write(Out out, List<Runtime> runtimes, long scanMillis) {
            out.line("=== Digest (a summary of this export; the full logs follow) ===");
            if (entries == 0) {
                out.line("Launcher log: no entries found (" + physicalLines + " lines read" + (unparsed > 0 ? ", " + unparsed
                    + " not in the log format" : "") + ").");
            } else {
                out.line("Launcher log: " + entries + " entries in " + physicalLines + " lines (" + chars + " chars)"
                    + (unparsed > 0 ? ", " + unparsed + " lines not in the log format" : "")
                    + (dropped > 0 ? ", " + dropped + " 'dropped lines' notes (the disk fell behind)" : ""));
                out.line("Covers " + firstStamp + " .. " + lastStamp + " (" + duration(lastEpoch - firstEpoch) + ")"
                    + (clockBack > 0 ? "; the wall clock went back " + clockBack + " time(s)" : ""));
                out.line("Failure-looking entries: " + failureCount + "; process runs: " + runCount
                    + "; gaps over " + (GAP_MS / 60_000) + " min: " + gapCount + "; digest built in " + scanMillis + " ms");
            }
            out.section("Process runs (a new pid is a new process: Android killed or restarted the launcher)", 5000);
            int shown = 0;
            for (int index = Math.max(0, runs.size() - RUNS_SHOWN); index < runs.size(); index++) {
                Run current = runs.get(index);
                boolean last = index == runs.size() - 1;
                StringBuilder text = new StringBuilder("run ").append(current.number).append(" pid=").append(current.pid)
                    .append(": ").append(current.firstStamp).append(" .. ").append(clock(current.lastStamp))
                    .append(" (").append(duration(current.lastEpoch - current.firstEpoch)).append(", ")
                    .append(current.entries).append(" entries)");
                if (current.afterReboot) text.append(" [first after a reboot: time since boot went back]");
                if (!current.banner && current.number > 1) text.append(" [no process start banner seen]");
                text.append(" -> ");
                if (current.crash != null) text.append("CRASHED at ").append(current.crash);
                else if (last) text.append("last run in the log (the one that exported, if this is a fresh export)");
                else if (current.closedByUser()) text.append("closed by the user (its last activity event was onDestroy finishing=true)");
                else text.append("ended without a goodbye").append(current.lastLife == null ? ""
                    : " (last activity event: " + clip(current.lastLife, 100) + ")");
                if (current.exitRecord != null) text.append("\n      Android's exit record: ").append(current.exitRecord);
                out.line(text.toString());
                shown++;
            }
            if (runCount > shown) out.line("(" + (runCount - shown) + " earlier runs not listed)");
            if (gapCount > 0) {
                out.section("Gaps over " + (GAP_MS / 60_000) + " min between log entries (last " + gaps.size() + " of " + gapCount + ")", 2500);
                for (String gap : gaps) out.line(gap);
            }
            writeRuntimes(out, runtimes);
            writeTermux(out);
            writeFlows(out);
            out.section("Failure-looking entries per tag", 2000);
            List<Map.Entry<String, int[]>> byFailures = new ArrayList<>(tags.entrySet());
            byFailures.removeIf(entry -> entry.getValue()[1] == 0);
            byFailures.sort((a, b) -> b.getValue()[1] != a.getValue()[1] ? Integer.compare(b.getValue()[1], a.getValue()[1])
                : a.getKey().compareTo(b.getKey()));
            if (byFailures.isEmpty()) out.line("none");
            for (Map.Entry<String, int[]> entry : byFailures.subList(0, Math.min(TAGS_SHOWN, byFailures.size()))) {
                out.line(entry.getKey() + ": " + entry.getValue()[1] + " of " + entry.getValue()[0]);
            }
            out.section("Last " + failures.size() + " failure-looking entries (of " + failureCount + "), oldest first", 20000);
            if (failures.isEmpty()) out.line("none");
            for (String failure : failures) out.line(failure);
            out.section("State, screen, navigation and wizard timeline (last " + states.size() + " changes of " + stateCount + " entries)", 8000);
            if (states.isEmpty()) out.line("none");
            for (String[] state : states) {
                out.line("[run " + state[4] + "] " + clock(state[0]) + " " + state[1] + ": " + clip(state[2], 200)
                    + (state[3].equals("1") ? "" : " (x" + state[3] + ")"));
            }
            out.section("Entries per tag (top " + Math.min(TAGS_SHOWN, tags.size()) + " of " + tags.size() + ")", 2500);
            List<Map.Entry<String, int[]>> byCount = new ArrayList<>(tags.entrySet());
            byCount.sort((a, b) -> b.getValue()[0] != a.getValue()[0] ? Integer.compare(b.getValue()[0], a.getValue()[0])
                : a.getKey().compareTo(b.getKey()));
            StringBuilder line = new StringBuilder();
            for (Map.Entry<String, int[]> entry : byCount.subList(0, Math.min(TAGS_SHOWN, byCount.size()))) {
                if (line.length() > 0) line.append(", ");
                line.append(entry.getKey()).append(' ').append(entry.getValue()[0]);
                if (entry.getValue()[1] > 0) line.append(" (").append(entry.getValue()[1]).append(" failing)");
            }
            out.line(line.length() == 0 ? "none" : line.toString());
            out.line("=== End of digest ===");
        }

        private void writeTermux(Out out) {
            out.section("Termux commands: " + dispatched + " sent, " + notSent + " NOT SENT, " + answered + " answers ("
                + unknownAnswers + " for a command of an earlier process or a repeat), " + replaced + " replaced before answering", 6000);
            List<Dispatch> open = new ArrayList<>(pending.values());
            out.line("Sent without any answer: " + open.size() + (forgotten > 0 ? " (+" + forgotten + " too old to track)" : "")
                + (open.size() > UNANSWERED_SHOWN ? ", last " + UNANSWERED_SHOWN + " listed" : ""));
            for (Dispatch dispatch : open.subList(Math.max(0, open.size() - UNANSWERED_SHOWN), open.size())) {
                String ended = dispatch.run.number == runCount ? "its process still ran at the end of the log"
                    : "its process (run " + dispatch.run.number + ") ended " + duration(dispatch.run.lastEpoch - dispatch.epoch) + " later";
                out.line("  [run " + dispatch.run.number + "] #" + dispatch.id + " " + dispatch.action + " sent "
                    + clock(dispatch.stamp) + ", " + duration(lastEpoch - dispatch.epoch) + " before the log ends; "
                    + ended + ": " + clip(dispatch.what, 140));
            }
            List<Answer> slow = new ArrayList<>(slowest);
            slow.sort((a, b) -> Long.compare(b.took, a.took));
            out.line(slow.isEmpty() ? "Slowest answers: none with a time" : "Slowest " + slow.size() + " answers:");
            for (Answer answer : slow) {
                out.line("  " + duration(answer.took) + " [run " + answer.run + "] #" + answer.id + " " + answer.action
                    + " answered " + clock(answer.stamp) + (answer.outcome.isEmpty() ? "" : ": " + answer.outcome)
                    + (answer.what == null ? "" : " for " + clip(answer.what, 100)));
            }
            List<Map.Entry<String, long[]>> byAction = new ArrayList<>(actions.entrySet());
            byAction.sort((a, b) -> {
                long left = a.getValue()[0] + a.getValue()[1] + a.getValue()[2];
                long right = b.getValue()[0] + b.getValue()[1] + b.getValue()[2];
                return left != right ? Long.compare(right, left) : a.getKey().compareTo(b.getKey());
            });
            if (!byAction.isEmpty()) out.line("Per action (sent / answered / not sent / mean and max answer time):");
            for (Map.Entry<String, long[]> entry : byAction.subList(0, Math.min(TAGS_SHOWN, byAction.size()))) {
                long[] stats = entry.getValue();
                out.line("  " + entry.getKey() + ": " + stats[0] + " / " + stats[1] + " / " + stats[2]
                    + (stats[5] == 0 ? "" : " / " + duration(stats[3] / stats[5]) + ", " + duration(stats[4])));
            }
        }

        private void writeFlows(Out out) {
            if (flowKinds.isEmpty()) return;
            out.section("Flows (one user action from start to end: grep the log for its id)", 5000);
            List<String> kinds = new ArrayList<>(flowKinds.keySet());
            Collections.sort(kinds);
            StringBuilder line = new StringBuilder();
            for (String kind : kinds) {
                int[] counts = flowKinds.get(kind);
                if (line.length() > 0) line.append("; ");
                line.append(kind).append(": ").append(counts[0]).append(" started, ").append(counts[1]).append(" ended");
                if (counts[2] > 0) line.append(" (").append(counts[2]).append(" failing)");
            }
            out.line(line.toString());
            List<Flow> open = new ArrayList<>(openFlows.values());
            out.line("Started and never ended: " + open.size() + (open.size() > 20 ? ", last 20 listed" : ""));
            for (Flow flow : open.subList(Math.max(0, open.size() - 20), open.size())) {
                out.line("  [run " + flow.run + "] " + flow.id + " started " + clock(flow.stamp)
                    + (flow.details.isEmpty() ? "" : " (" + flow.details + ")")
                    + (flow.lastStep == null ? ", no step logged" : "; last step " + flow.lastStep)
                    + (flow.run == runCount ? "" : "; its process ended"));
            }
            List<long[]> slow = new ArrayList<>(slowFlows);
            slow.sort((a, b) -> Long.compare(b[0], a[0]));
            if (!slow.isEmpty()) out.line("Slowest ended flows:");
            for (long[] entry : slow) out.line("  " + slowFlowText.get((int) entry[1]));
            out.line(endedFlows.isEmpty() ? "Ended flows: none" : "Last " + endedFlows.size() + " ended flows:");
            for (String text : endedFlows) out.line("  " + text);
        }

        private void writeRuntimes(Out out, List<Runtime> runtimes) {
            if (runtimes.isEmpty()) {
                out.section("Runtime logs", 200);
                out.line("none provided");
                return;
            }
            int budget = Math.max(800, 12000 / runtimes.size());
            for (Runtime runtime : runtimes) runtime.write(out, budget);
        }
    }

    // ---------------------------------------------------------------------------------------------------------------- //

    /** One log of setup.sh or update-runtime.sh: phases, steps, timed commands and failure reports. */
    private static final class Runtime {
        final String name;
        int lines;
        int traces;
        String firstStamp;
        String lastStamp;
        long firstEpoch = Long.MIN_VALUE;
        long lastEpoch = Long.MIN_VALUE;
        String lastPhase;
        String lastStepBegun;
        long lastStepBegunAt = Long.MIN_VALUE;
        String lastStepStamp;
        final ArrayDeque<String> steps = new ArrayDeque<>();
        int stepCount;
        final ArrayDeque<String> timed = new ArrayDeque<>();
        int timedCount;
        final LinkedHashMap<String, String> timedOpen = new LinkedHashMap<>();
        final ArrayDeque<String> failReports = new ArrayDeque<>();
        int failReportCount;
        final ArrayDeque<String> otherFailures = new ArrayDeque<>();
        int otherFailureCount;
        final ArrayDeque<String> ends = new ArrayDeque<>();
        final Map<String, Integer> sides = new LinkedHashMap<>();

        Runtime(String name) {
            this.name = name;
        }

        void scan(String text) {
            Matcher trace = TRACE.matcher("");
            Matcher phase = PHASE.matcher("");
            int start = 0;
            int length = text.length();
            while (start < length) {
                int end = text.indexOf('\n', start);
                if (end < 0) end = length;
                String line = text.substring(start, end);
                start = end + 1;
                // A bare CR ends a progress redraw: only what was drawn last counts.
                int cr = line.lastIndexOf('\r', line.length() - 2);
                if (cr >= 0) line = line.substring(cr + 1);
                line = line.trim();
                if (line.isEmpty()) continue;
                lines++;
                trace.reset(line);
                if (trace.matches()) {
                    traced(trace, line);
                    continue;
                }
                phase.reset(line);
                if (phase.matches()) {
                    lastPhase = phase.group(1) + " (" + phase.group(2) + ")" + (phase.group(2).equals("failed") ? clip(phase.group(3), 200) : "");
                    if (phase.group(2).equals("failed")) keep(failReports, "[status] " + line, 20);
                    if (phase.group(2).equals("failed")) failReportCount++;
                    continue;
                }
                if (looksFailed(line)) {
                    otherFailureCount++;
                    keep(otherFailures, line, 10);
                }
            }
        }

        private void traced(Matcher trace, String line) {
            traces++;
            long epoch = epoch(trace);
            String stamp = line.substring(0, 28);
            if (firstStamp == null) {
                firstStamp = stamp;
                firstEpoch = epoch;
            }
            lastStamp = stamp;
            lastEpoch = epoch;
            String side = trace.group(11);
            String topic = trace.group(12);
            String message = trace.group(13);
            sides.merge(side, 1, Integer::sum);
            switch (topic) {
                case "step": {
                    Matcher step = STEP.matcher(message);
                    if (step.find()) {
                        stepCount++;
                        keep(steps, clip(step.group(3), 80) + ": " + duration(Long.parseLong(step.group(4))) + " [" + side + "]", 40);
                        lastStepBegun = step.group(1) + " (" + step.group(2) + ")";
                        lastStepBegunAt = epoch;
                        lastStepStamp = stamp;
                    }
                    break;
                }
                case "run": {
                    Matcher finished = TIMED_END.matcher(message);
                    if (finished.matches()) {
                        timedCount++;
                        timedOpen.remove(finished.group(1));
                        keep(timed, clip(finished.group(1), 60) + ": " + finished.group(2) + " after "
                            + duration(Long.parseLong(finished.group(3))) + " [" + side + "]", 30);
                        break;
                    }
                    Matcher began = TIMED_START.matcher(message);
                    if (began.matches()) {
                        timedOpen.put(began.group(1), clock(stamp.replace('T', ' ')) + " " + clip(began.group(2), 120));
                        if (timedOpen.size() > 50) timedOpen.remove(timedOpen.keySet().iterator().next());
                    }
                    break;
                }
                case "fail":
                    failReportCount++;
                    keep(failReports, line, 20);
                    break;
                case "end":
                    keep(ends, line, 3);
                    break;
                default:
                    if (looksFailed(message)) {
                        otherFailureCount++;
                        keep(otherFailures, line, 10);
                    }
                    break;
            }
        }

        private static void keep(ArrayDeque<String> list, String line, int limit) {
            list.addLast(line);
            if (list.size() > limit) list.removeFirst();
        }

        void write(Out out, int budget) {
            out.section("Runtime log " + name + ": " + lines + " lines, " + traces + " trace lines"
                + (firstStamp == null ? "" : ", " + firstStamp + " .. " + clock(lastStamp.replace('T', ' '))
                    + " (" + duration(lastEpoch - firstEpoch) + ")"), budget);
            if (!sides.isEmpty()) out.line("sides: " + sides);
            out.line("last phase line: " + (lastPhase == null ? "none" : lastPhase));
            if (lastStepBegun != null) {
                out.line("last step begun: " + lastStepBegun + " at " + clock(lastStepStamp.replace('T', ' ')) + ", "
                    + duration(lastEpoch - lastStepBegunAt) + " before the last trace line");
            }
            for (String end : ends) out.line("end: " + redact(end));
            if (!steps.isEmpty()) {
                out.line("step durations, each step until the next began (" + stepCount + (stepCount > steps.size() ? ", last " + steps.size() : "") + "):");
                for (String step : steps) out.line("  " + redact(step));
            }
            if (!timedOpen.isEmpty()) {
                out.line("timed commands started without an end (killed, or still running):");
                for (Map.Entry<String, String> open : timedOpen.entrySet()) out.line("  " + redact(clip(open.getKey(), 60) + ": " + open.getValue()));
            }
            if (!timed.isEmpty()) {
                out.line("timed commands (" + timedCount + (timedCount > timed.size() ? ", last " + timed.size() : "") + "):");
                for (String command : timed) out.line("  " + redact(command));
            }
            out.line("failure report lines: " + failReportCount + (failReports.isEmpty() ? "" : ", last " + failReports.size() + ":"));
            for (String failure : failReports) out.line("  " + redact(clip(failure, CLIP)));
            if (!otherFailures.isEmpty()) {
                out.line("other failure-looking lines: " + otherFailureCount + ", last " + otherFailures.size() + ":");
                for (String failure : otherFailures) out.line("  " + redact(clip(failure, CLIP)));
            }
        }

        private static String redact(String line) {
            return LogRedaction.text(line);
        }
    }

    // ---------------------------------------------------------------------------------------------------------------- //

    /** The digest text: each section is cut at its own budget and the whole at the hard limit, saying so. */
    private static final class Out {
        private final StringBuilder text = new StringBuilder();
        private final int limit;
        private int sectionEnd = Integer.MAX_VALUE;
        private boolean sectionFull;
        private boolean full;

        Out(int limit) {
            this.limit = limit;
        }

        void section(String title, int budget) {
            if (full) return;
            sectionFull = false;
            sectionEnd = Integer.MAX_VALUE;
            line("");
            line("--- " + title);
            sectionEnd = text.length() + budget;
        }

        void line(String line) {
            if (full || sectionFull) return;
            String marker = "[cut: digest limit]\n";
            if (text.length() + line.length() + 1 > limit - marker.length()) {
                text.append(marker);
                full = true;
                return;
            }
            if (text.length() + line.length() + 1 > sectionEnd) {
                text.append("  [section cut to keep the digest short]\n");
                sectionFull = true;
                return;
            }
            text.append(line).append('\n');
        }

        String text() {
            return text.toString();
        }
    }
}
