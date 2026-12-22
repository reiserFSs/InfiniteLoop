package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

import org.junit.Test;

public final class MeteredDownloadTest {
    private static final long MB = 1L << 20;

    @Test public void onlyALargeOrUnknownDownloadOnMobileDataIsAsked() {
        assertTrue(MeteredDownload.needsQuestion(50 * MB, true));
        assertTrue(MeteredDownload.needsQuestion(2_000 * MB, true));
        assertTrue(MeteredDownload.needsQuestion(-1, true));
        assertFalse(MeteredDownload.needsQuestion(50 * MB - 1, true));
        assertFalse(MeteredDownload.needsQuestion(0, true));
        assertFalse(MeteredDownload.needsQuestion(2_000 * MB, false));
        assertFalse(MeteredDownload.needsQuestion(-1, false));
    }

    @Test public void theSizeShownIsRoundedUp() {
        assertEquals(50, MeteredDownload.megabytes(50 * MB));
        assertEquals(51, MeteredDownload.megabytes(50 * MB + 1));
        assertEquals(1, MeteredDownload.megabytes(1));
        assertEquals(0, MeteredDownload.megabytes(-1));
    }

    @Test public void aConfirmedJobGoesThroughEveryCheckUntilItStarts() {
        MeteredDownload guard = new MeteredDownload();
        assertEquals(MeteredDownload.Decision.ASK, guard.check("server files", -1, true, false, 1_000));
        assertEquals(MeteredDownload.Decision.WAIT, guard.check("server files", -1, true, true, 1_001));
        guard.confirm("server files", 2_000);
        // The permission prompt or the close-the-game question on the way runs the same check again.
        assertEquals(MeteredDownload.Decision.PROCEED, guard.check("server files", -1, true, false, 3_000));
        assertEquals(MeteredDownload.Decision.PROCEED, guard.check("server files", -1, true, true, 4_000));
        // Another job is still asked.
        assertEquals(MeteredDownload.Decision.ASK, guard.check("game files repair", 80 * MB, true, false, 4_000));
        guard.finished("server files");
        assertEquals(MeteredDownload.Decision.ASK, guard.check("server files", -1, true, false, 5_000));
    }

    @Test public void anOldAnswerDoesNotCoverALaterTap() {
        MeteredDownload guard = new MeteredDownload();
        guard.confirm("game files update", 0);
        assertEquals(MeteredDownload.Decision.PROCEED, guard.check("game files update", -1, true, false, MeteredDownload.CONFIRMATION_MS - 1));
        assertEquals(MeteredDownload.Decision.ASK, guard.check("game files update", -1, true, false, MeteredDownload.CONFIRMATION_MS));
        assertEquals(MeteredDownload.Decision.ASK, guard.check("game files update", -1, true, false, MeteredDownload.CONFIRMATION_MS - 1));
    }

    @Test public void wifiAndSmallDownloadsNeverAsk() {
        MeteredDownload guard = new MeteredDownload();
        assertEquals(MeteredDownload.Decision.PROCEED, guard.check("server files", -1, false, false, 0));
        assertEquals(MeteredDownload.Decision.PROCEED, guard.check("game files repair", 12 * MB, true, false, 0));
    }
}
