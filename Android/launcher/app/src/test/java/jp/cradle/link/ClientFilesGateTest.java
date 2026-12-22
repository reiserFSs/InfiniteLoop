package jp.cradle.link;

import static org.junit.Assert.assertEquals;

import org.junit.Test;

public final class ClientFilesGateTest {
    private static ClientFilesGate.Reason gate(boolean running, boolean other, boolean termux, boolean disabled, boolean runtime) {
        return ClientFilesGate.check(running, other, termux, disabled, runtime);
    }

    @Test
    public void readyOnlyWithTermuxAndTheRuntimeAndNothingElseRunning() {
        assertEquals(ClientFilesGate.Reason.READY, gate(false, false, true, false, true));
    }

    @Test
    public void skippedSetupGuidesToSetupInsteadOfAFailedCheck() {
        assertEquals(ClientFilesGate.Reason.NO_RUNTIME, gate(false, false, true, false, false));
        assertEquals(ClientFilesGate.Reason.TERMUX_MISSING, gate(false, false, false, false, false));
        assertEquals(ClientFilesGate.Reason.TERMUX_DISABLED, gate(false, false, true, true, true));
    }

    @Test
    public void otherWorkHoldsTheButtonsWithAReason() {
        assertEquals(ClientFilesGate.Reason.BUSY, gate(false, true, true, false, true));
        // Something to set up comes first: waiting would not help.
        assertEquals(ClientFilesGate.Reason.NO_RUNTIME, gate(false, true, true, false, false));
    }

    @Test
    public void aRunningJobShowsItsProgressRatherThanAReason() {
        assertEquals(ClientFilesGate.Reason.RUNNING, gate(true, true, false, true, false));
        assertEquals(ClientFilesGate.Reason.RUNNING, gate(true, false, true, false, true));
    }
}
