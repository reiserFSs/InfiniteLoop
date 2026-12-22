package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotEquals;
import static org.junit.Assert.assertTrue;

import java.util.Arrays;
import java.util.List;

import org.junit.Test;

public class ScreenRefreshTest {
    private static String signature(Object... values) {
        ScreenRefresh.Signature signature = new ScreenRefresh.Signature();
        for (Object value : values) signature.add(value);
        return signature.toString();
    }

    @Test
    public void signaturesTellNullEmptyAndTheWordNullApart() {
        assertNotEquals(signature((Object) null), signature(""));
        assertNotEquals(signature((Object) null), signature("null"));
        assertNotEquals(signature("a", "b"), signature("ab", ""));
        assertEquals(signature("MAIN", 3, true, new boolean[] {true, false}),
            signature("MAIN", 3, true, new boolean[] {true, false}));
        assertNotEquals(signature(new boolean[] {true, false}), signature(new boolean[] {false, true}));
    }

    @Test
    public void anUnchangedPeriodicRefreshKeepsTheScreen() {
        String state = signature("MAIN", 4);
        assertTrue(ScreenRefresh.skip(true, true, state, signature("MAIN", 4), 1_000, 16_000));
    }

    @Test
    public void anythingElseRebuilds() {
        String state = signature("MAIN", 4);
        // A user's action or a state change renders on its own: never skipped.
        assertFalse(ScreenRefresh.skip(false, true, state, state, 1_000, 2_000));
        // Another screen, a changed value, or no earlier render.
        assertFalse(ScreenRefresh.skip(true, false, state, state, 1_000, 2_000));
        assertFalse(ScreenRefresh.skip(true, true, state, signature("MAIN", 3), 1_000, 2_000));
        assertFalse(ScreenRefresh.skip(true, true, null, state, 1_000, 2_000));
        assertFalse(ScreenRefresh.skip(true, true, state, state, 0, 2_000));
    }

    @Test
    public void aLongUnchangedStretchStillRebuildsNowAndThen() {
        String state = signature("MAIN");
        assertTrue(ScreenRefresh.skip(true, true, state, state, 1_000, 1_000 + ScreenRefresh.MAX_UNCHANGED_MS - 1));
        assertFalse(ScreenRefresh.skip(true, true, state, state, 1_000, 1_000 + ScreenRefresh.MAX_UNCHANGED_MS));
        // A clock that went backwards rebuilds instead of skipping forever.
        assertFalse(ScreenRefresh.skip(true, true, state, state, 5_000, 4_000));
    }

    @Test
    public void focusReturnsToTheViewWithTheSameKey() {
        List<String> before = Arrays.asList("bar", "title", "row:Account", "row:Logs");
        List<String> after = Arrays.asList("bar", "title", "error", "row:Account", "row:Logs");
        assertEquals(4, ScreenRefresh.refocus(before, 3, after));
        assertEquals(3, ScreenRefresh.refocus(before, 2, after));
    }

    @Test
    public void repeatedKeysKeepTheirOccurrence() {
        List<String> before = Arrays.asList("divider", "row:A", "divider", "row:B", "divider");
        List<String> after = Arrays.asList("divider", "row:A", "divider", "row:B", "divider");
        assertEquals(2, ScreenRefresh.refocus(before, 2, after));
        assertEquals(4, ScreenRefresh.refocus(before, 4, after));
        // Fewer of them now: the last one that is left.
        assertEquals(2, ScreenRefresh.refocus(before, 4, Arrays.asList("divider", "row:A", "divider")));
    }

    @Test
    public void aChangedTextKeepsItsPlaceOnlyWhenTheScreenKeptItsShape() {
        List<String> before = Arrays.asList("title", "text:41%", "button:Stop");
        assertEquals(1, ScreenRefresh.refocus(before, 1, Arrays.asList("title", "text:42%", "button:Stop")));
        assertEquals(-1, ScreenRefresh.refocus(before, 1, Arrays.asList("title", "text:Done")));
        assertEquals(-1, ScreenRefresh.refocus(before, -1, before));
        assertEquals(-1, ScreenRefresh.refocus(before, 5, before));
    }

    @Test
    public void onlyAStatusChangeOnTheSameScreenIsAnnounced() {
        assertTrue(ScreenRefresh.announce(1, 2, true));
        assertFalse(ScreenRefresh.announce(2, 2, true));
        assertFalse(ScreenRefresh.announce(0, 2, true));
        assertFalse(ScreenRefresh.announce(1, 2, false));
    }

    @Test
    public void phaseLabelsWrapOnlyWhenOneDoesNotFit() {
        float slot = ScreenRefresh.slotWidth(400f, 4, 8f, 2f);
        assertEquals((400f - 24f - 4f) / 4f, slot, 0.001f);
        assertEquals(1, ScreenRefresh.labelLines(new float[] {50f, 90f, 93f}, slot, 2));
        assertEquals(2, ScreenRefresh.labelLines(new float[] {50f, 120f}, slot, 2));
        // Never more than the cap: the rest is cut with "…".
        assertEquals(2, ScreenRefresh.labelLines(new float[] {500f}, slot, 2));
        assertEquals(1, ScreenRefresh.labelLines(new float[] {500f}, slot, 1));
        assertEquals(0f, ScreenRefresh.slotWidth(400f, 0, 8f, 2f), 0f);
        assertEquals(0f, ScreenRefresh.slotWidth(10f, 4, 8f, 2f), 0f);
    }

    @Test
    public void dialogButtonsStackWhenTheyDoNotFitSideBySide() {
        assertFalse(ScreenRefresh.stackButtons(new int[] {120, 150}, 300));
        assertTrue(ScreenRefresh.stackButtons(new int[] {160, 150}, 300));
        assertFalse(ScreenRefresh.stackButtons(new int[] {400}, 0));
    }
}
