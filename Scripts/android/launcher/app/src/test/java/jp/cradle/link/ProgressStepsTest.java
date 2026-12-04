package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertNull;

import org.junit.Test;

public class ProgressStepsTest {
    @Test
    public void everyStepTheScriptsPrintHasATranslation() {
        assertEquals(R.string.progress_prepare, ProgressSteps.stringFor("Preparing Termux"));
        assertEquals(R.string.progress_network, ProgressSteps.stringFor("Checking network"));
        assertEquals(R.string.progress_ubuntu, ProgressSteps.stringFor("Installing Ubuntu"));
        assertEquals(R.string.progress_pkgs_install, ProgressSteps.stringFor("Installing system packages"));
        assertEquals(R.string.progress_pkgs_present, ProgressSteps.stringFor("System packages already installed"));
        assertEquals(R.string.progress_python_install, ProgressSteps.stringFor("Installing Python packages"));
        assertEquals(R.string.progress_python_reuse, ProgressSteps.stringFor("Reusing Python runtime"));
        assertEquals(R.string.progress_complete, ProgressSteps.stringFor("Setup complete"));
        assertEquals(R.string.progress_working, ProgressSteps.stringFor(null));
    }

    @Test
    public void unknownStepsAreShownAsTheyAre() {
        assertEquals(0, ProgressSteps.stringFor("Something new"));
    }

    @Test
    public void downloadStepsCarryTheirAmount() {
        assertEquals("42%", ProgressSteps.downloadAmount("Downloading 42%"));
        assertEquals("12 MB", ProgressSteps.downloadAmount("Downloading 12 MB"));
        assertNull(ProgressSteps.downloadAmount("Verifying"));
    }
}
