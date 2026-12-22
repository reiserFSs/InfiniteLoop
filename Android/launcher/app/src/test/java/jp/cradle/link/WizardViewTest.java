package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

import org.junit.Test;

public final class WizardViewTest {
    private static WizardView.State on(SetupFlow.Step step) {
        WizardView.State state = new WizardView.State();
        state.base = step;
        state.step = step;
        state.canInstallApp = true;
        return state;
    }

    @Test
    public void eachSetupStepNamesItsPlaceInTheChain() {
        SetupFlow.Step[] steps = {SetupFlow.Step.TERMUX_MISSING, SetupFlow.Step.TERMUX_PERMISSION, SetupFlow.Step.TERMUX_BOOTSTRAP,
            SetupFlow.Step.TERMUX_CONFIRM, SetupFlow.Step.RUNTIME, SetupFlow.Step.NO_CLIENT};
        WizardView.Title[] titles = {WizardView.Title.TERMUX, WizardView.Title.ALLOW, WizardView.Title.PASTE,
            WizardView.Title.CONFIRM, WizardView.Title.SERVER, WizardView.Title.NO_CLIENT};
        int[] segments = {0, 1, 2, 2, 3, 4};
        int[] numbers = {1, 2, 3, 3, 4, 0};
        for (int index = 0; index < steps.length; index++) {
            WizardView view = WizardView.of(on(steps[index]));
            assertEquals(titles[index], view.title);
            assertEquals(segments[index], view.segment);
            assertEquals(numbers[index], view.stepNumber);
            assertEquals(StatusTone.ATTENTION, view.current);
            assertEquals(WizardView.Primary.STEP, view.primary);
            assertTrue(view.primaryEnabled);
            assertTrue(view.skip);
            assertFalse(view.exportButton);
            assertFalse(view.phases);
        }
    }

    @Test
    public void onlyThePasteStepsShowTheCommandAndCopyAgain() {
        assertTrue(WizardView.of(on(SetupFlow.Step.TERMUX_BOOTSTRAP)).command);
        assertFalse(WizardView.of(on(SetupFlow.Step.TERMUX_BOOTSTRAP)).recopy);
        assertTrue(WizardView.of(on(SetupFlow.Step.TERMUX_CONFIRM)).recopy);
        assertFalse(WizardView.of(on(SetupFlow.Step.TERMUX_CONFIRM)).command);
        assertFalse(WizardView.of(on(SetupFlow.Step.RUNTIME)).command);
    }

    @Test
    public void aCheckOrBusyStepTakesNoTap() {
        WizardView.State state = on(SetupFlow.Step.TERMUX_CONFIRM);
        state.step = SetupFlow.Step.CHECKING;
        assertFalse(WizardView.of(state).primaryEnabled);
        state.step = SetupFlow.Step.BUSY;
        assertFalse(WizardView.of(state).primaryEnabled);
        // Termux cannot download while another app download or install holds the installer.
        WizardView.State termux = on(SetupFlow.Step.TERMUX_MISSING);
        termux.canInstallApp = false;
        assertFalse(WizardView.of(termux).primaryEnabled);
        WizardView.State game = on(SetupFlow.Step.NO_CLIENT);
        game.distributionLoading = true;
        assertFalse(WizardView.of(game).primaryEnabled);
    }

    @Test
    public void aDownloadShowsItsBarInsteadOfSkipOrTheError() {
        WizardView.State state = on(SetupFlow.Step.TERMUX_MISSING);
        state.dependencyBusy = true;
        state.error = true;
        WizardView view = WizardView.of(state);
        assertFalse(view.primaryEnabled);
        assertTrue(view.dependencyBar);
        assertFalse(view.skip);
        assertFalse(view.stepError);
        state.dependencyBusy = false;
        view = WizardView.of(state);
        assertTrue(view.stepError);
        assertFalse(view.dependencyBar);
    }

    @Test
    public void aRunningInstallHasNothingToPressAndListsItsPhases() {
        WizardView.State state = on(SetupFlow.Step.RUNTIME);
        state.installing = true;
        state.error = true;
        WizardView view = WizardView.of(state);
        assertEquals(WizardView.Title.INSTALLING, view.title);
        assertEquals(3, view.segment);
        assertEquals(4, view.stepNumber);
        assertEquals(StatusTone.WORKING, view.current);
        assertEquals(WizardView.Primary.NONE, view.primary);
        assertTrue(view.phases);
        assertFalse(view.skip);
        assertFalse(view.stepError);
        assertFalse(view.exportButton);
    }

    @Test
    public void aFailedInstallRetriesUnlessThePhoneCannotRunTheServer() {
        WizardView.State state = on(SetupFlow.Step.RUNTIME);
        state.failed = true;
        state.error = true;
        WizardView view = WizardView.of(state);
        assertEquals(WizardView.Title.FAILED, view.title);
        assertEquals(StatusTone.BAD, view.current);
        assertEquals(WizardView.Primary.RETRY, view.primary);
        assertTrue(view.primaryEnabled);
        assertTrue(view.exportButton);
        assertFalse(view.skip);
        assertFalse(view.stepError);
        state.deviceUnsupported = true;
        view = WizardView.of(state);
        assertEquals(WizardView.Primary.NONE, view.primary);
        assertFalse(view.primaryEnabled);
        assertTrue(view.exportButton);
    }

    @Test
    public void aFinishedSetupOffersGetStarted() {
        WizardView.State state = on(SetupFlow.Step.NO_CLIENT);
        state.finished = true;
        state.failed = true;
        WizardView view = WizardView.of(state);
        assertEquals(WizardView.Title.READY, view.title);
        assertEquals(4, view.segment);
        assertEquals(0, view.stepNumber);
        assertEquals(StatusTone.GOOD, view.current);
        assertEquals(WizardView.Primary.GET_STARTED, view.primary);
        assertFalse(view.exportButton);
        // A server install that still runs keeps its phases; Get started waits for it.
        state.installing = true;
        view = WizardView.of(state);
        assertEquals(WizardView.Title.READY, view.title);
        assertEquals(WizardView.Primary.NONE, view.primary);
        assertTrue(view.phases);
    }
}
