package jp.cradle.link;

import static org.junit.Assert.assertEquals;

import org.junit.Test;

public class ErrorHintsTest {
    @Test
    public void aFailedTeeBeforeAnyPhaseMeansTheLogFolderCannotBeWritten() {
        String detail = "phase=initializing status=failed exit=1 line=274 command=tee \"$tmp\"";
        assertEquals(R.string.err_mod_storage, ErrorHints.messageFor("MOD_APPLY", detail));
    }

    @Test
    public void aRunningGameIsToldToClose() {
        assertEquals(R.string.err_mod_running, ErrorHints.messageFor("MOD_APPLY", "Close PGR before changing MODs."));
    }

    @Test
    public void shizukuNotRunningIsRecognised() {
        assertEquals(R.string.err_mod_shizuku, ErrorHints.messageFor("MOD_APPLY", "Server is not running"));
    }

    @Test
    public void otherFailedPhasesNameThePhase() {
        String detail = "phase=Building selected MODs status=failed exit=1 line=300 command=proot-distro";
        assertEquals(R.string.err_mod_phase, ErrorHints.messageFor("MOD_APPLY", detail));
        assertEquals("Building selected MODs", ErrorHints.phase(detail));
        assertEquals("", ErrorHints.phase("exit 1"));
    }

    @Test
    public void unknownCodesFallBackToNoMessage() {
        assertEquals(0, ErrorHints.messageFor("SOMETHING_NEW", "x"));
    }
}
