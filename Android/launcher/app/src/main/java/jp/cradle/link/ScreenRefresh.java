package jp.cradle.link;

import java.util.List;

/**
 * Decisions that keep a rebuilt screen usable with TalkBack and at a large font, without Android types (see
 * ScreenRefreshTest): when a periodic refresh may leave the screen alone, where the reading position goes after a
 * rebuild, when a status change is spoken, and how the phase labels and dialog buttons fit.
 */
final class ScreenRefresh {
    /**
     * A periodic refresh that found nothing changed still rebuilds after this long: a value the signature misses can
     * never stay stale for longer than this.
     */
    static final long MAX_UNCHANGED_MS = 60_000;

    private ScreenRefresh() {}

    /** The values a screen shows, in one comparable string. Nulls, empty strings and "null" stay distinct. */
    static final class Signature {
        private final StringBuilder text = new StringBuilder();

        Signature add(Object value) {
            if (value == null) text.append('\u0000');
            else if (value instanceof boolean[]) text.append(java.util.Arrays.toString((boolean[]) value));
            else text.append('"').append(value);
            text.append('\u001f');
            return this;
        }

        @Override public String toString() {
            return text.toString();
        }
    }

    /**
     * Whether a rebuild shows something new: another screen, or other values on it. Only then is the next kept periodic
     * refresh noted in the log again; the rebuild every {@link #MAX_UNCHANGED_MS} of an unchanged screen is not news.
     */
    static boolean shownChanged(boolean sameScreen, String previous, String current) {
        return !sameScreen || previous == null || current == null || !previous.equals(current);
    }

    /**
     * Whether a periodic refresh (a service probe, not a user's action or a state change that renders on its own) may keep
     * the screen as it is: the same screen, nothing in its signature changed, and the last full rebuild was recent.
     */
    static boolean skip(boolean periodic, boolean sameScreen, String previous, String current, long renderedAt, long now) {
        if (!periodic || !sameScreen || previous == null || current == null || renderedAt <= 0) return false;
        if (now < renderedAt || now - renderedAt >= MAX_UNCHANGED_MS) return false;
        return previous.equals(current);
    }

    /**
     * Where the reading position goes after a rebuild. {@code before} and {@code after} hold one key per view, in the
     * same walk order; {@code focused} is the index of the view that had the accessibility focus. The view with the same
     * key wins (the same occurrence of it, when several share it); a view whose text changed, like a percentage, keeps its
     * place when the screen has the same number of views. -1: nothing to restore.
     */
    static int refocus(List<String> before, int focused, List<String> after) {
        if (before == null || after == null || focused < 0 || focused >= before.size()) return -1;
        String key = before.get(focused);
        if (key != null && !key.isEmpty()) {
            int occurrence = 0;
            for (int index = 0; index < focused; index++) {
                if (key.equals(before.get(index))) occurrence++;
            }
            int last = -1;
            int seen = 0;
            for (int index = 0; index < after.size(); index++) {
                if (!key.equals(after.get(index))) continue;
                if (seen++ == occurrence) return index;
                last = index;
            }
            if (last >= 0) return last;
        }
        return before.size() == after.size() ? focused : -1;
    }

    /**
     * Whether the status headline is spoken: only a change on the screen that stays in front. The first status after
     * opening the screen ({@code previous} 0) is read with the screen itself, not announced on top of it.
     */
    static boolean announce(int previous, int current, boolean sameScreen) {
        return sameScreen && previous != 0 && current != 0 && previous != current;
    }

    /** The width one phase of the bar has for its segment and label. */
    static float slotWidth(float viewWidth, int count, float gap, float lean) {
        if (count <= 0) return 0f;
        return Math.max(0f, (viewWidth - gap * (count - 1) - lean * 2) / count);
    }

    /**
     * How many lines the phase labels need: one when every label fits its slot, otherwise up to {@code maxLines} so a
     * large font or a long translation wraps instead of being cut to "…".
     */
    static int labelLines(float[] labelWidths, float slot, int maxLines) {
        if (labelWidths == null || maxLines <= 1) return 1;
        if (slot <= 0f) return labelWidths.length == 0 ? 1 : maxLines;
        int lines = 1;
        for (float width : labelWidths) {
            int needed = (int) Math.ceil(width / slot);
            lines = Math.max(lines, Math.min(maxLines, Math.max(1, needed)));
        }
        return lines;
    }

    /** Whether the dialog buttons go one above the other: their labels in one line do not fit side by side. */
    static boolean stackButtons(int[] buttonWidths, int available) {
        if (buttonWidths == null || available <= 0) return false;
        long total = 0;
        for (int width : buttonWidths) total += Math.max(0, width);
        return total > available;
    }
}
