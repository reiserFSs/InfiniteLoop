package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

import java.util.Arrays;
import java.util.Collections;
import java.util.List;
import org.junit.Test;

public final class ModViewTest {
    private static final List<String> NONE = Collections.emptyList();
    private static final List<String> GM = Collections.singletonList("gm-menu");
    private static final ModSelection.Applied MATCHES = new ModSelection.Applied(GM, false);
    private static final ModSelection.Applied DIFFERS = new ModSelection.Applied(NONE, true);
    private static final ModSelection.Applied NOTHING = new ModSelection.Applied(NONE, false);

    @Test
    public void aRunningCommandIsTheStatusWhateverElseIsShown() {
        ModView applying = ModView.of(true, false, ModView.Need.SHIZUKU, true, Arrays.asList("gm-menu", "arena-forge"), DIFFERS);
        assertEquals(ModView.Status.APPLYING, applying.status);
        assertEquals(StatusTone.WORKING, applying.tone);
        assertEquals(ModView.Status.RESTORING, ModView.of(true, true, ModView.Need.NONE, false, NONE, NOTHING).status);
    }

    @Test
    public void anErrorComesBeforeTheMissingStep() {
        ModView view = ModView.of(false, false, ModView.Need.SHIZUKU, true, GM, MATCHES);
        assertEquals(ModView.Status.PROBLEM, view.status);
        assertEquals(StatusTone.BAD, view.tone);
    }

    @Test
    public void aMissingStepIsNeverReportedAsApplied() {
        assertEquals(ModView.Status.NEEDS_TERMUX, ModView.of(false, false, ModView.Need.TERMUX, false, GM, MATCHES).status);
        assertEquals(ModView.Status.NEEDS_SETUP, ModView.of(false, false, ModView.Need.SETUP, false, GM, MATCHES).status);
        ModView shizuku = ModView.of(false, false, ModView.Need.SHIZUKU, false, GM, MATCHES);
        assertEquals(ModView.Status.NEEDS_SHIZUKU, shizuku.status);
        assertEquals(StatusTone.ATTENTION, shizuku.tone);
    }

    @Test
    public void switchesThatDifferFromTheFilesAreNotApplied() {
        ModView view = ModView.of(false, false, ModView.Need.NONE, false, Collections.singletonList("arena-forge"), DIFFERS);
        assertEquals(ModView.Status.NOT_APPLIED, view.status);
        assertEquals(StatusTone.ATTENTION, view.tone);
        // An unknown record is not proof of anything applied.
        assertEquals(ModView.Status.NOT_APPLIED, ModView.of(false, false, ModView.Need.NONE, false, GM, null).status);
    }

    @Test
    public void appliedNamesTheMods() {
        ModView view = ModView.of(false, false, ModView.Need.NONE, false, GM, MATCHES);
        assertEquals(ModView.Status.APPLIED, view.status);
        assertEquals(StatusTone.GOOD, view.tone);
        assertEquals(GM, view.on);
    }

    @Test
    public void aListNotReadYetIsReadingNotApplied() {
        ModView view = ModView.of(false, false, ModView.Need.NONE, false, null, MATCHES);
        assertEquals(ModView.Status.READING_LIST, view.status);
        assertEquals(StatusTone.WORKING, view.tone);
        // Termux, setup and Shizuku come first, as the main button asks for them first.
        assertEquals(ModView.Status.NEEDS_SHIZUKU, ModView.of(false, false, ModView.Need.SHIZUKU, false, null, MATCHES).status);
    }

    @Test
    public void everySwitchOffWithNothingDifferentSaysSo() {
        ModView view = ModView.of(false, false, ModView.Need.NONE, false, NONE, NOTHING);
        assertEquals(ModView.Status.NOTHING_ON, view.status);
        assertEquals(StatusTone.NEUTRAL, view.tone);
    }

    @Test
    public void appliedModsOlderThanTheirFilesAskForAnUpdate() {
        ModView view = ModView.of(false, false, ModView.Need.NONE, false, GM, MATCHES, true);
        assertEquals(ModView.Status.OUTDATED, view.status);
        assertEquals(StatusTone.ATTENTION, view.tone);
        assertEquals(GM, view.on);
        // A running command, an error, a missing step or switches not applied yet say that first.
        assertEquals(ModView.Status.APPLYING, ModView.of(true, false, ModView.Need.NONE, false, GM, MATCHES, true).status);
        assertEquals(ModView.Status.PROBLEM, ModView.of(false, false, ModView.Need.NONE, true, GM, MATCHES, true).status);
        assertEquals(ModView.Status.NEEDS_SHIZUKU, ModView.of(false, false, ModView.Need.SHIZUKU, false, GM, MATCHES, true).status);
        assertEquals(ModView.Status.NOT_APPLIED, ModView.of(false, false, ModView.Need.NONE, false, GM, DIFFERS, true).status);
        assertEquals(ModView.Status.APPLIED, ModView.of(false, false, ModView.Need.NONE, false, GM, MATCHES, false).status);
    }
}
