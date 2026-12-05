package jp.cradle.link;

import static org.junit.Assert.assertEquals;

import org.junit.Test;

public class ErrorHintsTest {
    @Test
    public void thePhaseIsTakenFromTheLastFailureLineOfSeveralLines() {
        String detail = "Building selected MODs\nsome output\nphase=Building selected MODs status=failed exit=1 line=300 command=proot-distro";
        assertEquals("Building selected MODs", ErrorHints.phase(detail));
        assertEquals(R.string.err_mod_phase, ErrorHints.messageFor("MOD_APPLY", detail));
    }

    @Test
    public void aRunningGameIsToldToClose() {
        assertEquals(R.string.err_mod_running, ErrorHints.messageFor("MOD_APPLY", "Close PGR before changing MODs."));
    }

    @Test
    public void accountFailuresHaveTheirOwnHints() {
        assertEquals(R.string.err_account, ErrorHints.messageFor("ACCOUNT_SELECT", "timed out"));
        assertEquals(R.string.err_account_add, ErrorHints.messageFor("ACCOUNT_ADD", "timed out"));
        assertEquals(R.string.err_account_delete, ErrorHints.messageFor("ACCOUNT_DELETE", "timed out"));
    }

    @Test
    public void aDisabledTermuxIsToldToBeEnabled() {
        assertEquals(R.string.err_termux_disabled, ErrorHints.messageFor("TERMUX_DISABLED", "Termux is disabled"));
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
    public void updateFailuresAreToldApartByTheirCause() {
        assertEquals(R.string.err_update_corrupt, ErrorHints.messageFor("UPDATE_FAILED", "Checksum mismatch; the update was not installed. - Export Logs"));
        assertEquals(R.string.err_update_missing, ErrorHints.messageFor("UPDATE_FAILED", "curl: (22) The requested URL returned error: 404"));
        assertEquals(R.string.err_termux_packages, ErrorHints.messageFor("UPDATE_FAILED", "CANNOT LINK EXECUTABLE \"curl\": cannot locate symbol \"SSL_set_quic_tls_early_data_enabled\""));
        assertEquals(R.string.err_update_network, ErrorHints.messageFor("UPDATE_FAILED", "curl: (6) Could not resolve host: github.com"));
        assertEquals(R.string.err_no_space, ErrorHints.messageFor("UPDATE_FAILED", "tar: write error: No space left on device"));
        assertEquals(R.string.err_update_failed, ErrorHints.messageFor("UPDATE_FAILED", "something else"));
        assertEquals(R.string.err_update_failed, ErrorHints.messageFor("UPDATE_FAILED", "Server stop timed out"));
        assertEquals(R.string.err_update_failed, ErrorHints.messageFor("UPDATE_FAILED", "Termux could not accept the command"));
    }

    @Test
    public void unknownCodesFallBackToNoMessage() {
        assertEquals(0, ErrorHints.messageFor("SOMETHING_NEW", "x"));
    }

    @Test
    public void aFailedNetworkCheckIsExplainedAsAConnectionProblem() {
        assertEquals(R.string.err_update_network, ErrorHints.messageFor("UPDATE_FAILED",
            "Network check failed: could not resolve host github.com (Ubuntu image). Connect to the internet and try again."));
        assertEquals(R.string.err_update_network, ErrorHints.messageFor("UPDATE_FAILED",
            "Network check failed: timed out connecting to packages.termux.dev (Termux packages)."));
    }

    @Test
    public void aMissingOrBrokenBundledPackageSetIsAComponentsFailure() {
        assertEquals(R.string.err_update_packages, ErrorHints.messageFor("UPDATE_FAILED", "The offline package set is missing from the release."));
        assertEquals(R.string.err_update_packages, ErrorHints.messageFor("UPDATE_FAILED", "Could not install the bundled Python packages."));
    }
}
