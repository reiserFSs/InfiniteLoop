package jp.cradle.link;

import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.Collections;
import java.util.IdentityHashMap;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.TreeSet;

/**
 * Plain-Java helpers behind the system diagnostics ({@link SystemSnapshot}, {@link SystemEvents}, {@link ExitHistory},
 * {@link CrashLog}): Android's numeric codes as names, and the bounding of long texts. No Android classes, so the JVM tests
 * cover them; the numbers are the platform's public constant values.
 */
final class SystemNames {
    private SystemNames() { }

    /** ApplicationExitInfo.REASON_*. */
    static String exitReason(int reason) {
        switch (reason) {
            case 0: return "UNKNOWN";
            case 1: return "EXIT_SELF";
            case 2: return "SIGNALED";
            case 3: return "LOW_MEMORY";
            case 4: return "CRASH";
            case 5: return "CRASH_NATIVE";
            case 6: return "ANR";
            case 7: return "INITIALIZATION_FAILURE";
            case 8: return "PERMISSION_CHANGE";
            case 9: return "EXCESSIVE_RESOURCE_USAGE";
            case 10: return "USER_REQUESTED";
            case 11: return "USER_STOPPED";
            case 12: return "DEPENDENCY_DIED";
            case 13: return "OTHER";
            case 14: return "FREEZER";
            case 15: return "PACKAGE_STATE_CHANGE";
            case 16: return "PACKAGE_UPDATED";
            default: return "REASON_" + reason;
        }
    }

    /** What an exit reason most likely means for a player's report, in a few words. */
    static String exitHint(int reason, int status) {
        switch (reason) {
            case 1: return status == 0 ? "the app closed itself" : "the app exited with status " + status;
            case 2: return status == 9 ? "killed by the system (SIGKILL), usually to free memory or by a vendor task killer"
                : "ended by signal " + status;
            case 3: return "killed by the low-memory killer";
            case 4: return "Java crash";
            case 5: return "native crash";
            case 6: return "not responding (ANR)";
            case 7: return "failed to start";
            case 8: return "a permission was revoked";
            case 9: return "used too much CPU or memory in the background";
            case 10: return "user force-stopped or cleared it from settings";
            case 11: return "user stopped it (task manager or multi-user stop)";
            case 12: return "a process it depends on died";
            case 14: return "frozen by the system and then killed";
            case 15: return "the package was disabled or changed";
            case 16: return "the app was updated";
            default: return "";
        }
    }

    /** ActivityManager.RunningAppProcessInfo.IMPORTANCE_*. */
    static String importance(int importance) {
        switch (importance) {
            case 100: return "FOREGROUND";
            case 125: return "FOREGROUND_SERVICE";
            case 130: return "PERCEPTIBLE_PRE_26";
            case 150: return "TOP_SLEEPING_PRE_28";
            case 170: return "CANT_SAVE_STATE_PRE_26";
            case 200: return "VISIBLE";
            case 230: return "PERCEPTIBLE";
            case 300: return "SERVICE";
            case 325: return "TOP_SLEEPING";
            case 350: return "CANT_SAVE_STATE";
            case 400: return "CACHED";
            case 500: return "EMPTY";
            case 1000: return "GONE";
            default: return "IMPORTANCE_" + importance;
        }
    }

    /** ComponentCallbacks2.TRIM_MEMORY_*. */
    static String trimLevel(int level) {
        switch (level) {
            case 5: return "RUNNING_MODERATE";
            case 10: return "RUNNING_LOW";
            case 15: return "RUNNING_CRITICAL";
            case 20: return "UI_HIDDEN";
            case 40: return "BACKGROUND";
            case 60: return "MODERATE";
            case 80: return "COMPLETE";
            default: return "LEVEL_" + level;
        }
    }

    /** PowerManager.THERMAL_STATUS_*. */
    static String thermalStatus(int status) {
        switch (status) {
            case 0: return "NONE";
            case 1: return "LIGHT";
            case 2: return "MODERATE";
            case 3: return "SEVERE";
            case 4: return "CRITICAL";
            case 5: return "EMERGENCY";
            case 6: return "SHUTDOWN";
            default: return "STATUS_" + status;
        }
    }

    /** UsageStatsManager.STANDBY_BUCKET_*; RESTRICTED (45) is where Android stops background work for the app. */
    static String standbyBucket(int bucket) {
        switch (bucket) {
            case 5: return "EXEMPTED";
            case 10: return "ACTIVE";
            case 20: return "WORKING_SET";
            case 30: return "FREQUENT";
            case 40: return "RARE";
            case 45: return "RESTRICTED";
            case 50: return "NEVER";
            default: return "BUCKET_" + bucket;
        }
    }

    /** ConnectivityManager.RESTRICT_BACKGROUND_STATUS_*: Data Saver. */
    static String dataSaver(int status) {
        switch (status) {
            case 1: return "off";
            case 2: return "on, app allowed";
            case 3: return "on, app restricted";
            default: return "status " + status;
        }
    }

    /** PackageManager.COMPONENT_ENABLED_STATE_*. */
    static String enabledSetting(int state) {
        switch (state) {
            case 0: return "default";
            case 1: return "enabled";
            case 2: return "disabled";
            case 3: return "disabled by user";
            case 4: return "disabled until used";
            default: return "state " + state;
        }
    }

    /** BatteryManager.BATTERY_STATUS_*. */
    static String batteryStatus(int status) {
        switch (status) {
            case 1: return "unknown";
            case 2: return "charging";
            case 3: return "discharging";
            case 4: return "not charging";
            case 5: return "full";
            default: return "status " + status;
        }
    }

    /** BatteryManager.BATTERY_PLUGGED_* bits; 0 is on battery. */
    static String plugged(int plugged) {
        if (plugged == 0) return "unplugged";
        List<String> parts = new ArrayList<>();
        if ((plugged & 1) != 0) parts.add("AC");
        if ((plugged & 2) != 0) parts.add("USB");
        if ((plugged & 4) != 0) parts.add("wireless");
        if ((plugged & 8) != 0) parts.add("dock");
        int rest = plugged & ~15;
        if (rest != 0) parts.add("0x" + Integer.toHexString(rest));
        return String.join("+", parts);
    }

    /** BatteryManager.BATTERY_HEALTH_*. */
    static String batteryHealth(int health) {
        switch (health) {
            case 1: return "unknown";
            case 2: return "good";
            case 3: return "overheat";
            case 4: return "dead";
            case 5: return "over voltage";
            case 6: return "failure";
            case 7: return "cold";
            default: return "health " + health;
        }
    }

    /** NetworkCapabilities.TRANSPORT_*. */
    static String transport(int transport) {
        switch (transport) {
            case 0: return "cellular";
            case 1: return "wifi";
            case 2: return "bluetooth";
            case 3: return "ethernet";
            case 4: return "vpn";
            case 5: return "wifi-aware";
            case 6: return "lowpan";
            case 7: return "test";
            case 8: return "usb";
            case 9: return "thread";
            case 10: return "satellite";
            default: return "transport" + transport;
        }
    }

    /** Configuration.UI_MODE_NIGHT_* within uiMode. */
    static String nightMode(int uiMode) {
        switch (uiMode & 0x30) {
            case 0x10: return "light";
            case 0x20: return "dark";
            default: return "undefined";
        }
    }

    /** Configuration.ORIENTATION_*. */
    static String orientation(int orientation) {
        switch (orientation) {
            case 1: return "portrait";
            case 2: return "landscape";
            default: return "undefined";
        }
    }

    /** The changed keys of two snapshots, "key old->new" joined with ", "; empty when nothing changed. */
    static String diff(Map<String, String> before, Map<String, String> after) {
        Set<String> keys = new TreeSet<>(before.keySet());
        keys.addAll(after.keySet());
        StringBuilder text = new StringBuilder();
        for (String key : keys) {
            String old = before.get(key);
            String now = after.get(key);
            if (old == null ? now == null : old.equals(now)) continue;
            if (text.length() > 0) text.append(", ");
            text.append(key).append(' ').append(old).append("->").append(now);
        }
        return text.toString();
    }

    /**
     * The battery state that is worth a log line: the level in 5% steps, the plug, charging state, health and the
     * temperature in 5 °C steps. The battery broadcast fires every few seconds; a line is written only when this changes.
     */
    static String batteryKey(int levelPercent, int plugged, int status, int health, int tenthsCelsius) {
        return batteryKeyInBand(levelPercent, plugged, status, health, Math.floorDiv(tenthsCelsius, 50));
    }

    /** {@link #batteryKey} with the temperature already in its 5 °C step (see {@link #temperatureBand}). */
    static String batteryKeyInBand(int levelPercent, int plugged, int status, int health, int temperatureBand) {
        return (levelPercent < 0 ? -1 : levelPercent / 5) + "|" + plugged + "|" + status + "|" + health + "|" + temperatureBand;
    }

    /** No temperature step known yet. */
    static final int NO_BAND = Integer.MIN_VALUE;

    /**
     * The temperature's 5 °C step, kept at {@code previousBand} until the temperature is 1 °C past that step's edges: a phone
     * resting at 29.9-30.0 °C would otherwise write a battery line at every broadcast, all day long.
     */
    static int temperatureBand(int previousBand, int tenthsCelsius) {
        int band = Math.floorDiv(tenthsCelsius, 50);
        if (previousBand == NO_BAND || band == previousBand) return band;
        long low = (long) previousBand * 50 - 10;
        long high = (long) (previousBand + 1) * 50 + 10;
        return tenthsCelsius >= low && tenthsCelsius < high ? previousBand : band;
    }

    /** Percent from BatteryManager's level and scale, -1 when unknown. */
    static int percent(int level, int scale) {
        if (level < 0 || scale <= 0) return -1;
        return (int) Math.round(level * 100.0 / scale);
    }

    /**
     * An exception with its cause chain and suppressed exceptions, like printStackTrace but with at most maxFrames frames in
     * total, so a deep recursion cannot fill the log.
     */
    static String throwable(Throwable error, int maxFrames) {
        StringBuilder text = new StringBuilder();
        int[] budget = {maxFrames};
        Set<Throwable> seen = Collections.newSetFromMap(new IdentityHashMap<>());
        appendThrowable(text, error, "", "", null, budget, seen);
        return text.toString();
    }

    private static void appendThrowable(StringBuilder text, Throwable error, String prefix, String caption,
                                        StackTraceElement[] enclosing, int[] budget, Set<Throwable> seen) {
        if (error == null) return;
        if (!seen.add(error)) {
            text.append(prefix).append(caption).append("[circular reference: ").append(error).append("]\n");
            return;
        }
        text.append(prefix).append(caption).append(error).append('\n');
        StackTraceElement[] frames = error.getStackTrace();
        if (frames == null) frames = new StackTraceElement[0];
        int unique = frames.length;
        if (enclosing != null) {
            int other = enclosing.length - 1;
            while (unique > 0 && other >= 0 && frames[unique - 1].equals(enclosing[other])) {
                unique--;
                other--;
            }
        }
        int shown = Math.min(unique, Math.max(0, budget[0]));
        for (int index = 0; index < shown; index++) text.append(prefix).append("\tat ").append(frames[index]).append('\n');
        budget[0] -= shown;
        if (shown < unique) text.append(prefix).append("\t... ").append(unique - shown).append(" frames not logged\n");
        if (unique < frames.length) text.append(prefix).append("\t... ").append(frames.length - unique).append(" more\n");
        for (Throwable suppressed : error.getSuppressed())
            appendThrowable(text, suppressed, prefix + "\t", "Suppressed: ", frames, budget, seen);
        appendThrowable(text, error.getCause(), prefix, "Caused by: ", frames, budget, seen);
    }

    /**
     * The useful part of an ANR trace within totalMax characters: its header (without the build fingerprint), the main
     * thread (at most mainMax characters) and then as many other threads as still fit.
     */
    static String anrExcerpt(String trace, int mainMax, int totalMax) {
        String[] lines = trace.replace("\r\n", "\n").split("\n", -1);
        StringBuilder header = new StringBuilder();
        StringBuilder main = new StringBuilder();
        StringBuilder rest = new StringBuilder();
        StringBuilder target = header;
        for (String line : lines) {
            if (line.startsWith("Build fingerprint")) continue;
            if (line.startsWith("\"")) target = line.startsWith("\"main\"") ? main : rest;
            target.append(line).append('\n');
        }
        StringBuilder text = new StringBuilder(clip(header.toString(), Math.min(2048, totalMax)));
        text.append(clip(main.toString(), Math.max(0, Math.min(mainMax, totalMax - text.length()))));
        text.append(clip(rest.toString(), Math.max(0, totalMax - text.length())));
        return text.toString();
    }

    /** True when the bytes are not text, as a native crash's tombstone (a protobuf since Android 12) is not. */
    static boolean looksBinary(byte[] data, int length) {
        int control = 0;
        int checked = Math.min(length, 4096);
        for (int index = 0; index < checked; index++) {
            int value = data[index] & 0xff;
            if (value == 0) return true;
            if (value < 0x09 || (value > 0x0d && value < 0x20)) control++;
        }
        return checked > 0 && control * 20 > checked;
    }

    private static final java.util.regex.Pattern HEX_BLOB = java.util.regex.Pattern.compile("[0-9A-Fa-f]{32,}");
    private static final java.util.regex.Pattern BASE64_RUN = java.util.regex.Pattern.compile("[A-Za-z0-9+/_-]{24,}={0,2}");
    private static final java.util.regex.Pattern SIGNAL_NAME =
        java.util.regex.Pattern.compile("SIG[A-Z0-9]{2,8}|(?:SEGV|BUS|ILL|FPE|TRAP|SI|SYS|CLD|POLL)_[A-Z0-9_]{2,24}");
    private static final java.util.regex.Pattern FRAME_LINE = java.util.regex.Pattern.compile("#[0-9]{1,4} pc [0-9a-fA-F]{4,16}\\s.*");
    private static final java.util.regex.Pattern LIBRARY = java.util.regex.Pattern.compile(
        "(?:/[A-Za-z0-9._@~+-]+)*/?[A-Za-z0-9._@~+-]+\\.(?:so|oat|odex|vdex|art|apk|jar|dex)(?:![A-Za-z0-9._/-]*)?");
    private static final java.util.regex.Pattern MANGLED = java.util.regex.Pattern.compile("_Z[A-Za-z0-9_.$]{1,400}");

    /**
     * The readable runs of a binary record (like the strings tool) that can only be crash facts: signal and cause names,
     * abort messages, library paths and symbols. Anything else (memory near registers, log buffers, open files) may hold
     * secrets and is left out. Each run is at least minRun characters, all of them at most max.
     */
    static String printableStrings(byte[] data, int length, int minRun, int max) {
        StringBuilder text = new StringBuilder();
        Set<String> runs = new LinkedHashSet<>();
        StringBuilder run = new StringBuilder();
        for (int index = 0; index <= length; index++) {
            int value = index < length ? data[index] & 0xff : 0;
            if (value >= 0x20 && value < 0x7f) {
                run.append((char) value);
                continue;
            }
            if (run.length() >= minRun && isCrashFact(run.toString().trim())) runs.add(withoutBlobs(run.toString().trim()));
            run.setLength(0);
        }
        for (String part : runs) {
            if (text.length() + part.length() + 1 > max) {
                text.append("[...]");
                break;
            }
            text.append(part).append('\n');
        }
        return text.toString();
    }

    private static boolean isCrashFact(String run) {
        return SIGNAL_NAME.matcher(run).matches() || run.startsWith("Abort message") || run.startsWith("Cause: ")
            || run.matches("signal [0-9]{1,2} \\(SIG.*") || FRAME_LINE.matcher(run).matches()
            || LIBRARY.matcher(run).matches() || MANGLED.matcher(run).matches();
    }

    /**
     * text with every run that may be a key, password or token replaced by "[blob]": 32 or more hex digits, or 24 or more
     * base64 characters mixing digits, capitals and small letters. C++ symbol names ("_ZN3art...") keep their letters.
     */
    static String withoutBlobs(String text) {
        if (text == null) return "";
        String hexless = HEX_BLOB.matcher(text).replaceAll("[blob]");
        java.util.regex.Matcher run = BASE64_RUN.matcher(hexless);
        StringBuilder out = new StringBuilder();
        int last = 0;
        while (run.find()) {
            String part = run.group();
            if (part.startsWith("_Z") || !mixed(part)) continue;
            out.append(hexless, last, run.start()).append("[blob]");
            last = run.end();
        }
        return last == 0 ? hexless : out.append(hexless, last, hexless.length()).toString();
    }

    private static boolean mixed(String part) {
        boolean digit = false;
        boolean upper = false;
        boolean lower = false;
        for (int index = 0; index < part.length(); index++) {
            char value = part.charAt(index);
            digit |= value >= '0' && value <= '9';
            upper |= value >= 'A' && value <= 'Z';
            lower |= value >= 'a' && value <= 'z';
        }
        return digit && upper && lower;
    }

    /**
     * The lines of a text tombstone (a native crash before Android 12) that say what crashed and where: the signal and cause,
     * the abort message, each thread's "pid: .., tid: .., name: .." line and backtrace frames. Register and memory dumps,
     * memory maps, open files and log lines are dropped, as they may hold secrets. At most max characters.
     */
    static String nativeTraceLines(String trace, int max) {
        StringBuilder kept = new StringBuilder();
        int dropped = 0;
        for (String line : trace.replace("\r\n", "\n").split("\n", -1)) {
            String trimmed = line.trim();
            if (trimmed.isEmpty()) continue;
            if (trimmed.startsWith("signal ") || trimmed.startsWith("Cause: ") || trimmed.startsWith("Abort message")
                || trimmed.matches("pid: [0-9]+, tid: [0-9]+, name: .*") || FRAME_LINE.matcher(trimmed).matches()) {
                kept.append(trimmed.startsWith("#") ? "  " : "").append(withoutBlobs(trimmed)).append('\n');
            } else {
                dropped++;
            }
        }
        if (dropped > 0) kept.append("[").append(dropped).append(" other lines not logged: registers, memory, maps, files, logs]\n");
        return clip(kept.toString(), max);
    }

    /**
     * A protobuf tombstone (a native crash since Android 12) as text: signal, abort message, causes, thread names and their
     * backtraces, read field by field from the record's schema, so register values, memory dumps, memory maps, open files and
     * log buffers are never read out. A record that does not parse as a tombstone falls back to {@link #printableStrings}.
     */
    static String tombstone(byte[] data, int length, int max) {
        Tombstone tomb;
        try {
            tomb = Tombstone.parse(data, length);
        } catch (IllegalArgumentException | ArrayIndexOutOfBoundsException malformed) {
            tomb = null;
        }
        if (tomb == null || (tomb.signal == null && tomb.threads.isEmpty())) {
            return "(not a readable tombstone; crash facts among its strings:)\n" + printableStrings(data, length, 6, max);
        }
        StringBuilder text = new StringBuilder();
        if (tomb.signal != null) text.append(tomb.signal).append('\n');
        if (tomb.abort != null) text.append("Abort message: '").append(printable(tomb.abort, 1024)).append("'\n");
        for (String cause : tomb.causes) text.append("Cause: ").append(printable(cause, 512)).append('\n');
        List<TombstoneThread> threads = new ArrayList<>(tomb.threads);
        long crashed = tomb.tid;
        threads.sort((left, right) -> Boolean.compare(right.id == crashed, left.id == crashed));
        for (TombstoneThread thread : threads) {
            boolean crashing = thread.id == crashed;
            text.append("thread ").append(thread.id).append(" \"").append(printable(thread.name, 64)).append('"')
                .append(crashing ? " (crashing)" : "").append('\n');
            int frames = crashing ? thread.frames.size() : Math.min(8, thread.frames.size());
            for (int index = 0; index < frames; index++) text.append("  ").append(thread.frames.get(index)).append('\n');
            if (frames < thread.frames.size()) text.append("  [").append(thread.frames.size() - frames).append(" more frames]\n");
            if (text.length() > max) break;
        }
        return clip(text.toString(), max);
    }

    /** At most max characters of a string from a crash record, without control characters or blobs. */
    private static String printable(String value, int max) {
        if (value == null) return "";
        StringBuilder text = new StringBuilder();
        for (int index = 0; index < value.length() && text.length() < max; index++) {
            char character = value.charAt(index);
            text.append(character < 0x20 || character == 0x7f ? '?' : character);
        }
        if (value.length() > max) text.append("...");
        return withoutBlobs(text.toString());
    }

    private static final class TombstoneThread {
        long id;
        String name = "";
        final List<String> frames = new ArrayList<>();
    }

    /**
     * The few fields of Android's tombstone.proto (system/core/debuggerd/proto) that say what crashed. Every other field,
     * memory dumps and log buffers among them, is skipped by its length without being decoded.
     */
    private static final class Tombstone {
        long tid = -1;
        String signal;
        String abort;
        final List<String> causes = new ArrayList<>();
        final List<TombstoneThread> threads = new ArrayList<>();

        static Tombstone parse(byte[] data, int length) {
            Tombstone tomb = new Tombstone();
            Proto top = new Proto(data, 0, length);
            while (top.more()) {
                int tag = top.tag();
                switch (tag) {
                    case (6 << 3): tomb.tid = top.varint(); break;
                    case (10 << 3) | 2: tomb.signal = signal(top.message()); break;
                    case (14 << 3) | 2: tomb.abort = top.string(); break;
                    case (15 << 3) | 2: {
                        Proto cause = top.message();
                        while (cause.more()) {
                            int field = cause.tag();
                            if (field == ((1 << 3) | 2)) tomb.causes.add(cause.string());
                            else cause.skip(field);
                        }
                        break;
                    }
                    case (16 << 3) | 2: {
                        Proto entry = top.message();
                        TombstoneThread thread = null;
                        while (entry.more()) {
                            int field = entry.tag();
                            if (field == ((2 << 3) | 2)) thread = thread(entry.message());
                            else entry.skip(field);
                        }
                        if (thread != null) tomb.threads.add(thread);
                        break;
                    }
                    default: top.skip(tag);
                }
            }
            return tomb;
        }

        private static String signal(Proto signal) {
            long number = -1;
            long code = 0;
            String name = "";
            String codeName = "";
            boolean hasFault = false;
            long fault = 0;
            while (signal.more()) {
                int tag = signal.tag();
                switch (tag) {
                    case (1 << 3): number = (int) signal.varint(); break;
                    case (2 << 3) | 2: name = signal.string(); break;
                    case (3 << 3): code = (int) signal.varint(); break;
                    case (4 << 3) | 2: codeName = signal.string(); break;
                    case (8 << 3): hasFault = signal.varint() != 0; break;
                    case (9 << 3): fault = signal.varint(); break;
                    default: signal.skip(tag);
                }
            }
            return "signal " + number + " (" + printable(name, 16) + "), code " + code + " (" + printable(codeName, 32) + ")"
                + (hasFault ? String.format(java.util.Locale.ROOT, ", fault addr 0x%016x", fault) : "");
        }

        private static TombstoneThread thread(Proto message) {
            TombstoneThread thread = new TombstoneThread();
            while (message.more()) {
                int tag = message.tag();
                switch (tag) {
                    case (1 << 3): thread.id = (int) message.varint(); break;
                    case (2 << 3) | 2: thread.name = message.string(); break;
                    case (4 << 3) | 2: thread.frames.add(frame(message.message(), thread.frames.size())); break;
                    default: message.skip(tag);
                }
            }
            return thread;
        }

        private static String frame(Proto frame, int number) {
            long relPc = 0;
            String function = "";
            long offset = 0;
            String file = "";
            while (frame.more()) {
                int tag = frame.tag();
                switch (tag) {
                    case (1 << 3): relPc = frame.varint(); break;
                    case (4 << 3) | 2: function = frame.string(); break;
                    case (5 << 3): offset = frame.varint(); break;
                    case (6 << 3) | 2: file = frame.string(); break;
                    default: frame.skip(tag);
                }
            }
            return String.format(java.util.Locale.ROOT, "#%02d pc %016x  %s", number, relPc, printable(file, 256))
                + (function.isEmpty() ? "" : " (" + printable(function, 256) + "+" + offset + ")");
        }
    }

    /** A protobuf reader over data[pos, end): throws IllegalArgumentException where the bytes are not well formed. */
    private static final class Proto {
        private final byte[] data;
        private int pos;
        private final int end;

        Proto(byte[] data, int start, int end) {
            if (start < 0 || end > data.length || start > end) throw new IllegalArgumentException("bounds");
            this.data = data;
            this.pos = start;
            this.end = end;
        }

        boolean more() {
            return pos < end;
        }

        int tag() {
            long tag = varint();
            if (tag >>> 3 == 0 || tag > Integer.MAX_VALUE) throw new IllegalArgumentException("tag");
            return (int) tag;
        }

        long varint() {
            long value = 0;
            for (int shift = 0; shift < 64; shift += 7) {
                if (pos >= end) throw new IllegalArgumentException("varint");
                int b = data[pos++] & 0xff;
                value |= (long) (b & 0x7f) << shift;
                if ((b & 0x80) == 0) return value;
            }
            throw new IllegalArgumentException("varint");
        }

        Proto message() {
            long size = varint();
            if (size < 0 || size > end - pos) throw new IllegalArgumentException("length");
            Proto inner = new Proto(data, pos, pos + (int) size);
            pos += (int) size;
            return inner;
        }

        String string() {
            Proto bytes = message();
            return new String(data, bytes.pos, bytes.end - bytes.pos, StandardCharsets.UTF_8);
        }

        void skip(int tag) {
            switch (tag & 7) {
                case 0: varint(); break;
                case 1: advance(8); break;
                case 2: message(); break;
                case 5: advance(4); break;
                default: throw new IllegalArgumentException("wire type " + (tag & 7));
            }
        }

        private void advance(int count) {
            if (count > end - pos) throw new IllegalArgumentException("length");
            pos += count;
        }
    }

    /** Selected fields of /proc/meminfo, "Key=value" joined with ", ". */
    static String meminfo(String procMeminfo, String... keys) {
        StringBuilder text = new StringBuilder();
        for (String key : keys) {
            for (String line : procMeminfo.split("\n")) {
                if (!line.startsWith(key + ":")) continue;
                if (text.length() > 0) text.append(", ");
                text.append(key).append('=').append(line.substring(key.length() + 1).trim().replace(" ", ""));
                break;
            }
        }
        return text.toString();
    }

    /** A byte count for people: "512 B", "3.4 MB", "11.9 GB". */
    static String bytes(long bytes) {
        if (bytes < 0) return "unknown";
        if (bytes < 1024) return bytes + " B";
        String[] units = {"KB", "MB", "GB", "TB"};
        double value = bytes;
        int unit = -1;
        while (value >= 1024 && unit < units.length - 1) {
            value /= 1024;
            unit++;
        }
        return String.format(java.util.Locale.ROOT, "%.1f %s", value, units[unit]);
    }

    /** At most max characters of text, marked when cut. */
    static String clip(String text, int max) {
        if (text == null) return "";
        if (text.length() <= max) return text;
        if (max <= 32) return text.substring(0, Math.max(0, max));
        int keep = max - 32;
        return text.substring(0, keep) + "\n[... " + (text.length() - keep) + " chars cut]\n";
    }

    /** UTF-8 bytes of text cut to at most max bytes without splitting a character: for setProcessStateSummary (128). */
    static byte[] utf8Within(String text, int max) {
        byte[] all = text.getBytes(StandardCharsets.UTF_8);
        if (all.length <= max) return all;
        int end = max;
        while (end > 0 && (all[end] & 0xc0) == 0x80) end--;
        byte[] cut = new byte[end];
        System.arraycopy(all, 0, cut, 0, end);
        return cut;
    }
}
