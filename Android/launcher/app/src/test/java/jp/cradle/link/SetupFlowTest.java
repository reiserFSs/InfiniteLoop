package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

import org.junit.Test;

public final class SetupFlowTest {
    private static SetupFlow.State ready() {
        SetupFlow.State state = new SetupFlow.State();
        state.termuxInstalled = true;
        state.termuxPermission = true;
        state.termuxReady = true;
        state.runtimeInstalled = true;
        state.clientInstalled = true;
        return state;
    }

    @Test
    public void freshPhoneIsWalkedThroughEveryStepInOrder() {
        SetupFlow.State state = new SetupFlow.State();
        assertEquals(SetupFlow.Step.TERMUX_MISSING, SetupFlow.next(state));
        state.termuxInstalled = true;
        assertEquals(SetupFlow.Step.TERMUX_PERMISSION, SetupFlow.next(state));
        state.termuxPermission = true;
        assertEquals(SetupFlow.Step.TERMUX_BOOTSTRAP, SetupFlow.next(state));
        state.bootstrapOpened = true;
        assertEquals(SetupFlow.Step.TERMUX_CONFIRM, SetupFlow.next(state));
        state.termuxReady = true;
        assertEquals(SetupFlow.Step.RUNTIME, SetupFlow.next(state));
        state.runtimeInstalled = true;
        assertEquals(SetupFlow.Step.NO_CLIENT, SetupFlow.next(state));
        state.clientInstalled = true;
        assertEquals(SetupFlow.Step.PLAY, SetupFlow.next(state));
    }

    @Test
    public void theFullScreenWizardShowsUntilTheServerIsInstalled() {
        SetupFlow.State state = new SetupFlow.State();
        assertTrue(SetupFlow.setupPending(state));
        state.termuxInstalled = true;
        state.termuxPermission = true;
        assertTrue(SetupFlow.setupPending(state));
        state.termuxReady = true;
        assertTrue(SetupFlow.setupPending(state));
        state.runtimeInstalled = true;
        assertFalse(SetupFlow.setupPending(state));
        state.clientInstalled = false;
        assertFalse(SetupFlow.setupPending(state));
    }

    @Test
    public void everythingSetUpGoesStraightToPlay() {
        assertEquals(SetupFlow.Step.PLAY, SetupFlow.next(ready()));
    }

    @Test
    public void busyAndPlayingOverrideTheOtherSteps() {
        SetupFlow.State state = ready();
        state.busy = true;
        assertEquals(SetupFlow.Step.BUSY, SetupFlow.next(state));
        state.playing = true;
        assertEquals(SetupFlow.Step.CANCEL, SetupFlow.next(state));
        assertTrue(SetupFlow.Step.CANCEL.enabled);
        assertFalse(SetupFlow.Step.BUSY.enabled);
        assertFalse(SetupFlow.Step.NO_CLIENT.enabled);
    }

    @Test
    public void aTermuxThatStoppedWorkingSendsTheUserBackToTheCommand() {
        SetupFlow.State state = ready();
        state.termuxReady = false;
        assertEquals(SetupFlow.Step.TERMUX_BOOTSTRAP, SetupFlow.next(state));
    }

    @Test
    public void bootstrapCommandIsOneHarmlessLine() {
        String command = SetupFlow.BOOTSTRAP_COMMAND;
        assertFalse(command.contains("\n"));
        assertTrue(command.contains("allow-external-apps=true"));
        assertTrue(command.contains("termux-reload-settings"));
        assertTrue(command.contains("termux-setup-storage"));
        for (String forbidden : new String[] {"curl", "wget", "sudo", "rm ", "|bash", "| bash", "sh -c"}) {
            assertFalse(forbidden, command.contains(forbidden));
        }
    }

    @Test
    public void everyStepHasShortText() {
        for (SetupFlow.Step step : SetupFlow.Step.values()) {
            assertTrue(step.name(), step.label.length() > 0 && step.label.length() <= 40);
            assertTrue(step.name(), step.hint.length() > 0 && step.hint.length() <= 80);
        }
    }
}
