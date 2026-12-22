package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

import org.junit.Test;

public final class ExportViewTest {
    @Test
    public void notStartedOffersWrite() {
        ExportView view = ExportView.of(0, 0, false, 0);
        assertEquals(ExportView.Status.READY, view.status);
        assertEquals(StatusTone.NEUTRAL, view.tone);
        assertEquals(ExportView.Primary.WRITE, view.primary);
        assertFalse(view.steps);
    }

    @Test
    public void aRunningExportListsItsStepsWithNothingToPress() {
        ExportView view = ExportView.of(1, 0, false, 0);
        assertEquals(ExportView.Status.COLLECTING, view.status);
        assertEquals(StatusTone.WORKING, view.tone);
        assertEquals(ExportView.Primary.NONE, view.primary);
        assertTrue(view.steps);
        assertEquals(ExportView.Status.WRITING, ExportView.of(1, 3, false, 0).status);
    }

    @Test
    public void aFailedExportRetries() {
        ExportView view = ExportView.of(3, 2, false, 0);
        assertEquals(ExportView.Status.FAILED, view.status);
        assertEquals(StatusTone.BAD, view.tone);
        assertEquals(ExportView.Primary.RETRY, view.primary);
        assertTrue(view.steps);
    }

    @Test
    public void aWrittenZipIsShared() {
        ExportView view = ExportView.of(2, 5, true, 0);
        assertEquals(ExportView.Status.DONE, view.status);
        assertEquals(StatusTone.GOOD, view.tone);
        assertEquals(ExportView.Primary.SHARE, view.primary);
        view = ExportView.of(2, 5, true, 2);
        assertEquals(ExportView.Status.PARTIAL, view.status);
        assertEquals(StatusTone.ATTENTION, view.tone);
        assertEquals(ExportView.Primary.SHARE, view.primary);
        // A finished phase whose zip is not known (restored without it) starts over.
        assertEquals(ExportView.Status.READY, ExportView.of(2, 5, false, 0).status);
    }
}
