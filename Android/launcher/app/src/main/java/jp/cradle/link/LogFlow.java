package jp.cradle.link;

import java.util.Collections;
import java.util.LinkedHashMap;
import java.util.Map;
import java.util.concurrent.atomic.AtomicLong;
import java.util.function.BiConsumer;
import java.util.function.LongSupplier;

/**
 * Correlation ids for the launcher log: every line of one user action (a play attempt, a runtime install, an export) carries
 * the same id, such as "play#12", so that the whole flow can be found with one search and {@link LogDigest} can list flows
 * that started and never ended. Lines are written under the tag "flow":
 * <pre>
 * flow play#12 start: region=global
 * flow play#12 step +830 ms: relay connected
 * flow play#12 end after 5210 ms: game launched
 * </pre>
 * The number counts up within one process; the digest tells processes apart by their pid. Never throws.
 */
final class LogFlow {
    static final String TAG = "flow";
    private static final int OPEN_LIMIT = 256;
    private static final AtomicLong sequence = new AtomicLong();
    private static final Map<String, Long> open = Collections.synchronizedMap(new LinkedHashMap<String, Long>() {
        @Override
        protected boolean removeEldestEntry(Map.Entry<String, Long> eldest) {
            return size() > OPEN_LIMIT;
        }
    });
    /** Where lines go and which clock measures them; replaced only by tests. */
    static volatile BiConsumer<String, String> sink = LogDetail::event;
    static volatile LongSupplier clock = LogDetail::now;

    private LogFlow() { }

    /** Starts a flow of {@code kind} (letters, digits, '-' and '_'; anything else becomes '-') and returns its id. */
    static String start(String kind, String details) {
        String id = kind(kind) + "#" + sequence.incrementAndGet();
        open.put(id, clock.getAsLong());
        write("flow " + id + " start" + (details == null || details.isEmpty() ? "" : ": " + details));
        return id;
    }

    /** One step of a flow, with the time since it started. Nothing for a null id. */
    static void step(String id, String message) {
        if (id == null) return;
        Long began = open.get(id);
        write("flow " + id + " step " + (began == null ? "(start not seen in this process)" : "+" + (clock.getAsLong() - began) + " ms")
            + ": " + message);
    }

    /**
     * Ends a flow with its outcome and duration. Returns null, so that a field can be ended and cleared in one statement
     * ({@code playFlow = LogFlow.end(playFlow, "launched")}). Nothing for a null id.
     */
    static String end(String id, String outcome) {
        if (id == null) return null;
        Long began = open.remove(id);
        write("flow " + id + " end " + (began == null ? "(start not seen in this process, or ended already)"
            : "after " + (clock.getAsLong() - began) + " ms") + ": " + outcome);
        return null;
    }

    /** Ends {@code previous} as replaced (when it is still open) and starts a new flow of {@code kind}. */
    static String restart(String previous, String kind, String details) {
        if (previous != null && isOpen(previous)) end(previous, "superseded by a new " + kind(kind) + " flow");
        return start(kind, details);
    }

    static boolean isOpen(String id) {
        return id != null && open.containsKey(id);
    }

    static String kind(String kind) {
        if (kind == null || kind.isEmpty()) return "flow";
        StringBuilder text = new StringBuilder(Math.min(kind.length(), 32));
        for (int index = 0; index < kind.length() && index < 32; index++) {
            char c = kind.charAt(index);
            text.append((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-' || c == '_' ? c : '-');
        }
        return text.toString();
    }

    private static void write(String line) {
        try {
            sink.accept(TAG, line);
        } catch (RuntimeException | LinkageError ignored) {
            // A log line must not break the flow it describes.
        }
    }
}
