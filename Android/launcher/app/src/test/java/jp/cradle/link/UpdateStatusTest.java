package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

import java.util.Arrays;
import org.junit.Test;

public class UpdateStatusTest {
    @Test
    public void onlyTheRunningUpdatesOwnAnswerCounts() {
        assertTrue(UpdateStatus.belongsTo("b2c1-new", "b2c1-new"));
        // A late answer of the update that ended before "Try again" started this one.
        assertFalse(UpdateStatus.belongsTo("b2c1-new", "a9f0-old"));
        // An answer without an operation (sent by an older launcher) or with no update running.
        assertFalse(UpdateStatus.belongsTo("b2c1-new", null));
        assertFalse(UpdateStatus.belongsTo("", ""));
        assertFalse(UpdateStatus.belongsTo("", "a9f0-old"));
        assertFalse(UpdateStatus.belongsTo(null, null));
    }

    @Test
    public void anEndedUpdateGivesItsResultAndNoProgress() {
        assertEquals("0", UpdateStatus.parse("0").result);
        assertEquals("3", UpdateStatus.parse("3").result);
        assertEquals("interrupted", UpdateStatus.parse("interrupted\n").result);
        assertTrue(UpdateStatus.parse("0").phases.isEmpty());
        assertNull(UpdateStatus.parse("0").step);
    }

    @Test
    public void aRunningUpdateGivesItsStepAndPhasesButNoResult() {
        UpdateStatus status = UpdateStatus.parse("step=Installing\r\nphase=prepare status=ok\nphase=ubuntu status=running\n");
        assertNull(status.result);
        assertEquals("Installing", status.step);
        assertEquals(Arrays.asList("phase=prepare status=ok", "phase=ubuntu status=running"), status.phases);
        assertEquals("Downloading Infinite-Loop-Server.zip 40%", UpdateStatus.parse("step=Downloading Infinite-Loop-Server.zip 40%").step);
    }

    @Test
    public void aFailedUpdateCarriesTheReasonItGaveAndWaitsForTermuxsResult() {
        UpdateStatus failed = UpdateStatus.parse("1\nreason=No space left on device: 900 MB free, 1536 MB needed.");
        assertEquals("1", failed.result);
        assertEquals("No space left on device: 900 MB free, 1536 MB needed.", failed.reason);
        assertTrue(failed.awaitsTermuxResult());
        assertEquals("Runtime update exit 1: No space left on device: 900 MB free, 1536 MB needed.", failed.failureDetail());
        // An older script's journal has no reason: the exit code alone, as before.
        UpdateStatus bare = UpdateStatus.parse("143");
        assertNull(bare.reason);
        assertTrue(bare.awaitsTermuxResult());
        assertEquals("Runtime update exit 143", bare.failureDetail());
        // Success and an abandoned update need no output from Termux.
        assertFalse(UpdateStatus.parse("0").awaitsTermuxResult());
        assertFalse(UpdateStatus.parse("interrupted").awaitsTermuxResult());
        assertEquals("Runtime update interrupted", UpdateStatus.parse("interrupted").failureDetail());
        assertFalse(UpdateStatus.parse("step=Installing").awaitsTermuxResult());
        assertNull(UpdateStatus.parse("1\nreason=").reason);
    }

    @Test
    public void nothingPrintedMeansStillRunningWithNothingNewToShow() {
        UpdateStatus status = UpdateStatus.parse("");
        assertNull(status.result);
        assertNull(status.step);
        assertTrue(status.phases.isEmpty());
        assertNull(UpdateStatus.parse(null).result);
        assertNull(UpdateStatus.parse("step=\n").step);
    }

    @Test
    public void anUpdateThatNeverStartedIsToldApartFromOneStillRunning() {
        UpdateStatus missing = UpdateStatus.parse("missing\n");
        assertTrue(missing.journalMissing);
        assertNull(missing.result);
        assertFalse(missing.awaitsTermuxResult());
        assertFalse(UpdateStatus.parse("").journalMissing);
        assertFalse(UpdateStatus.parse("step=Installing").journalMissing);
        assertFalse(UpdateStatus.parse("interrupted").journalMissing);
        // Termux died in the first seconds, or never ran the command: the wait ends after two such answers, not 50 minutes.
        assertFalse(UpdateStatus.neverStarted(1, 120_000));
        assertFalse(UpdateStatus.neverStarted(2, UpdateStatus.NEVER_STARTED_MS - 1));
        assertTrue(UpdateStatus.neverStarted(2, UpdateStatus.NEVER_STARTED_MS));
        assertTrue(UpdateStatus.neverStarted(5, 600_000));
    }
}
