package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertNull;

import org.junit.Test;

public final class ClientFilesJobTest {
    private static final String JOB = "0123456789abcdef0123456789abcdef";
    private static final long NOW = 5_000_000;
    private static final long LATER = NOW + 60_000;

    @Test
    public void aJobStillAwaitedAfterTheLauncherWasSwipedAwayIsShownAgain() {
        ClientFilesJob job = ClientFilesJob.restore(false, true, JOB, "JP", "quick", LATER, NOW);
        assertNotNull(job);
        assertEquals(JOB, job.job);
        assertEquals("JP", job.region);
        assertEquals("quick", job.operation);
    }

    @Test
    public void anUpdateIsKeptAsAnEmptyKind() {
        assertEquals("", ClientFilesJob.stored(null));
        assertEquals("repair", ClientFilesJob.stored("repair"));
        ClientFilesJob job = ClientFilesJob.restore(false, true, JOB, "EN", ClientFilesJob.stored(null), LATER, NOW);
        assertNotNull(job);
        assertNull(job.operation);
    }

    @Test
    public void nothingIsRestoredOverAKnownJobOrWithoutAnAwaitedAnswer() {
        assertNull(ClientFilesJob.restore(true, true, JOB, "JP", "check", LATER, NOW));
        // Its answer came (or was cleared): the job is over.
        assertNull(ClientFilesJob.restore(false, false, JOB, "JP", "check", LATER, NOW));
    }

    @Test
    public void aPassedDeadlineFreesTheButtonsInstead() {
        assertNull(ClientFilesJob.restore(false, true, JOB, "JP", "check", NOW, NOW));
        assertNull(ClientFilesJob.restore(false, true, JOB, "JP", "check", 0, NOW));
        // A deadline from before a reboot is further ahead than its whole timeout.
        assertNull(ClientFilesJob.restore(false, true, JOB, "JP", "check", NOW + BusyDeadline.CLIENT_FILES_MS + 1, NOW));
    }

    @Test
    public void malformedKeptValuesAreIgnored() {
        assertNull(ClientFilesJob.restore(false, true, null, "JP", "check", LATER, NOW));
        assertNull(ClientFilesJob.restore(false, true, "../../x", "JP", "check", LATER, NOW));
        assertNull(ClientFilesJob.restore(false, true, JOB, null, "check", LATER, NOW));
        assertNull(ClientFilesJob.restore(false, true, JOB, "jp; rm", "check", LATER, NOW));
        assertNull(ClientFilesJob.restore(false, true, JOB, "JP", "wipe", LATER, NOW));
    }
}
