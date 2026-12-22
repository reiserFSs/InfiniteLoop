package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertTrue;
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

    @Test
    public void fractionRisesThroughTheUpdate() {
        assertEquals(0.10f, ProgressSteps.fraction("Downloading 0%", -1), 0.001f);
        assertEquals(0.35f, ProgressSteps.fraction("Downloading 50%", -1), 0.001f);
        assertEquals(0.60f, ProgressSteps.fraction("Downloading 100%", -1), 0.001f);
        assertEquals(-1f, ProgressSteps.fraction("Downloading 12 MB", -1), 0.001f);
        assertEquals(-1f, ProgressSteps.fraction("", -1), 0.001f);
        assertTrue(ProgressSteps.fraction("Checking release", -1) < ProgressSteps.fraction("Verifying", -1));
        assertTrue(ProgressSteps.fraction("Unpacking", -1) < ProgressSteps.fraction("Installing", 0));
        assertTrue(ProgressSteps.fraction("Installing", 0) < ProgressSteps.fraction("Installing", 4));
        assertTrue(ProgressSteps.fraction("Installing", 4) < 1f);
    }

    @Test
    public void everyPhaseOfTheInstallBelongsToOneOfTheFiveRows() {
        assertEquals(0, ProgressSteps.installPhase("Preparing Termux"));
        assertEquals(1, ProgressSteps.installPhase("Installing Ubuntu"));
        assertEquals(2, ProgressSteps.installPhase("Installing system packages"));
        assertEquals(2, ProgressSteps.installPhase("System packages already installed"));
        assertEquals(3, ProgressSteps.installPhase("Installing Python packages"));
        assertEquals(3, ProgressSteps.installPhase("Reusing Python runtime"));
        assertEquals(4, ProgressSteps.installPhase("Setup complete"));
        // Printed again inside the Ubuntu download; it must not pull the list back to the first row.
        assertEquals(-1, ProgressSteps.installPhase("Checking network"));
        assertEquals(-1, ProgressSteps.installPhase("Starting MongoDB"));
    }

    @Test
    public void progressOnlyMovesForward() {
        assertEquals(2, ProgressSteps.advance(2, -1));
        assertEquals(2, ProgressSteps.advance(2, 1));
        assertEquals(3, ProgressSteps.advance(2, 3));
        assertEquals(0.8f, ProgressSteps.advance(0.8f, -1f), 0.0001f);
        assertEquals(0.8f, ProgressSteps.advance(0.8f, 0.72f), 0.0001f);
        assertEquals(0.9f, ProgressSteps.advance(0.8f, 0.9f), 0.0001f);
        assertEquals(0.1f, ProgressSteps.advance(-1f, 0.1f), 0.0001f);
    }

    @Test
    public void stepsMapToFourStages() {
        assertEquals(0, ProgressSteps.stage("Checking release"));
        assertEquals(1, ProgressSteps.stage("Downloading 5%"));
        assertEquals(1, ProgressSteps.stage("Downloading 7 MB"));
        assertEquals(2, ProgressSteps.stage("Unpacking"));
        assertEquals(3, ProgressSteps.stage("Installing"));
        assertEquals(-1, ProgressSteps.stage(""));
        assertEquals(0.25f, ProgressSteps.inStage("Downloading 25%", -1), 0.001f);
        assertEquals(-1f, ProgressSteps.inStage("Downloading 7 MB", -1), 0.001f);
        assertEquals(0.5f, ProgressSteps.inStage("Installing", 2), 0.001f);
    }

    @Test
    public void theFurthestPhaseSeenDecidesTheRow() {
        assertEquals("Installing Ubuntu", ProgressSteps.phaseName("phase=Installing Ubuntu status=running"));
        assertEquals("Setup complete", ProgressSteps.phaseName("phase=Setup complete status=ok"));
        assertEquals(1, ProgressSteps.furthestInstallPhase(java.util.Arrays.asList(
                "phase=Preparing Termux status=running",
                "phase=Checking network status=running",
                "phase=Installing Ubuntu status=running",
                "phase=Checking network status=running")));
        assertEquals(-1, ProgressSteps.furthestInstallPhase(java.util.Arrays.asList("phase=Checking network status=running")));
        assertEquals(-1, ProgressSteps.furthestInstallPhase(new java.util.ArrayList<>()));
    }

    @Test
    public void eachStepIsDescribedInWordsNotOnlyByColour() {
        // UiKit STATE_* values: 0 off, 1 up, 2 boot, 3 bad, 4 now.
        assertEquals(R.string.progress_waiting, ProgressSteps.stateWord(0));
        assertEquals(R.string.progress_done, ProgressSteps.stateWord(1));
        assertEquals(R.string.progress_active, ProgressSteps.stateWord(2));
        assertEquals(R.string.progress_failed, ProgressSteps.stateWord(3));
        assertEquals(R.string.progress_active, ProgressSteps.stateWord(4));
        assertEquals(R.string.progress_waiting, ProgressSteps.stateWord(99));
        assertEquals("Installing Ubuntu: In progress", ProgressSteps.describe("Installing Ubuntu", "In progress"));
    }
}
