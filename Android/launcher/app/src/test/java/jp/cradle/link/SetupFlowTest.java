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
    }

    @Test
    public void aRunningCheckShowsCheckingAndTakesNoSecondTap() {
        SetupFlow.State state = new SetupFlow.State();
        state.termuxInstalled = true;
        state.termuxPermission = true;
        state.bootstrapOpened = true;
        assertEquals(SetupFlow.Step.TERMUX_CONFIRM, SetupFlow.next(state));
        // "I pasted it" waits for Termux's answer; then the server's release information loads.
        state.checking = true;
        assertEquals(SetupFlow.Step.CHECKING, SetupFlow.next(state));
        assertEquals(R.string.step_checking, SetupFlow.Step.CHECKING.labelRes);
        state.termuxReady = true;
        assertEquals(SetupFlow.Step.CHECKING, SetupFlow.next(state));
        state.checking = false;
        assertEquals(SetupFlow.Step.RUNTIME, SetupFlow.next(state));
        // The install itself and a running play show their own steps.
        state.checking = true;
        state.busy = true;
        assertEquals(SetupFlow.Step.BUSY, SetupFlow.next(state));
        state.playing = true;
        assertEquals(SetupFlow.Step.CANCEL, SetupFlow.next(state));
        // The server is not installed yet: the full-screen wizard stays.
        assertTrue(SetupFlow.setupPending(state));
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
    public void everySetupStepHasItsOwnLabel() {
        java.util.Set<Integer> setupLabels = new java.util.HashSet<>();
        for (SetupFlow.Step step : new SetupFlow.Step[] {SetupFlow.Step.TERMUX_MISSING, SetupFlow.Step.TERMUX_PERMISSION,
                SetupFlow.Step.TERMUX_BOOTSTRAP, SetupFlow.Step.TERMUX_CONFIRM, SetupFlow.Step.RUNTIME, SetupFlow.Step.NO_CLIENT,
                SetupFlow.Step.PLAY}) {
            assertTrue(step.name(), setupLabels.add(step.labelRes));
        }
        // The steps a player works through name what the button does, in order.
        assertEquals(R.string.step_termux_missing, SetupFlow.Step.TERMUX_MISSING.labelRes);
        assertEquals(R.string.step_termux_permission, SetupFlow.Step.TERMUX_PERMISSION.labelRes);
        assertEquals(R.string.step_termux_bootstrap, SetupFlow.Step.TERMUX_BOOTSTRAP.labelRes);
        assertEquals(R.string.step_termux_confirm, SetupFlow.Step.TERMUX_CONFIRM.labelRes);
        assertEquals(R.string.step_runtime, SetupFlow.Step.RUNTIME.labelRes);
        // Without the game the one thing to do is get it, not a step that can only fail.
        assertEquals(R.string.wiz_download_game, SetupFlow.Step.NO_CLIENT.labelRes);
        assertEquals(R.string.step_play, SetupFlow.Step.PLAY.labelRes);
        // A running start is cancelled with the same word the home screen uses.
        assertEquals(R.string.step_cancel, SetupFlow.Step.CANCEL.labelRes);
    }

    @Test
    public void thePermissionQuestionOpensByItselfRightAfterTheLaunchersTermuxInstall() {
        long started = 1_000_000L;
        long now = started + 90_000L;
        assertTrue(SetupFlow.askTermuxPermissionByItself(SetupFlow.Step.TERMUX_PERMISSION, true, true, false, started, now));
        // The last moment of the window still counts; a minute later it no longer does.
        assertTrue(SetupFlow.askTermuxPermissionByItself(SetupFlow.Step.TERMUX_PERMISSION, true, true, false, started,
            started + SetupFlow.AUTO_ALLOW_WINDOW_MS));
        assertFalse(SetupFlow.askTermuxPermissionByItself(SetupFlow.Step.TERMUX_PERMISSION, true, true, false, started,
            started + SetupFlow.AUTO_ALLOW_WINDOW_MS + 60_000L));
    }

    @Test
    public void thePermissionQuestionNeverOpensByItselfOutsideThatOneMoment() {
        long started = 1_000_000L;
        long now = started + 5_000L;
        // Termux not installed by the launcher (adb, a store, an earlier launcher): the button asks, as before.
        assertFalse(SetupFlow.askTermuxPermissionByItself(SetupFlow.Step.TERMUX_PERMISSION, true, true, false, 0, now));
        // Asked once already: a refusal is never asked again by itself.
        assertFalse(SetupFlow.askTermuxPermissionByItself(SetupFlow.Step.TERMUX_PERMISSION, true, true, true, started, now));
        // The launcher is behind another app or a dialog.
        assertFalse(SetupFlow.askTermuxPermissionByItself(SetupFlow.Step.TERMUX_PERMISSION, true, false, false, started, now));
        // Setup was skipped or another screen shows.
        assertFalse(SetupFlow.askTermuxPermissionByItself(SetupFlow.Step.TERMUX_PERMISSION, false, true, false, started, now));
        // Another step (still installing, a check or a download running, already allowed).
        for (SetupFlow.Step step : new SetupFlow.Step[] {SetupFlow.Step.TERMUX_MISSING, SetupFlow.Step.BUSY,
                SetupFlow.Step.CHECKING, SetupFlow.Step.TERMUX_BOOTSTRAP, SetupFlow.Step.PLAY}) {
            assertFalse(step.name(), SetupFlow.askTermuxPermissionByItself(step, true, true, false, started, now));
        }
        // A clock set back since the install started is not trusted.
        assertFalse(SetupFlow.askTermuxPermissionByItself(SetupFlow.Step.TERMUX_PERMISSION, true, true, false, started, started - 1));
    }

    @Test
    public void comingBackFromTermuxChecksOnlyWhenTheCommandWasCopiedAndTheCheckWentOut() {
        assertTrue(SetupFlow.checkPasteOnReturn(true, false, true));
        // Nothing copied yet, or Termux already answered once: nothing to wait for.
        assertFalse(SetupFlow.checkPasteOnReturn(false, false, true));
        assertFalse(SetupFlow.checkPasteOnReturn(true, true, true));
        // The question could not be sent (no permission, Termux disabled): never a "Checking…" that cannot end.
        assertFalse(SetupFlow.checkPasteOnReturn(true, false, false));
    }

    @Test
    public void batteryQuestionsAreOrderedAndOnlyAskedForLimitedAppsBeforeTheFirstInstall() {
        assertEquals(SetupFlow.BatteryTarget.TERMUX, SetupFlow.nextBatteryTarget(false, false, true, false, true));
        assertEquals(SetupFlow.BatteryTarget.LAUNCHER, SetupFlow.nextBatteryTarget(false, true, false, false, true));
        // A denial still moves on to the next app, or to the install, instead of repeating the question.
        assertEquals(SetupFlow.BatteryTarget.LAUNCHER, SetupFlow.nextBatteryTarget(false, true, true, false, true));
        assertEquals(SetupFlow.BatteryTarget.NONE, SetupFlow.nextBatteryTarget(false, true, true, true, true));
        assertEquals(SetupFlow.BatteryTarget.NONE, SetupFlow.nextBatteryTarget(false, false, false, false, false));
        assertEquals(SetupFlow.BatteryTarget.LAUNCHER, SetupFlow.nextBatteryTarget(false, false, false, false, true));
        assertEquals(SetupFlow.BatteryTarget.TERMUX, SetupFlow.nextBatteryTarget(false, false, true, false, false));
        assertEquals(SetupFlow.BatteryTarget.NONE, SetupFlow.nextBatteryTarget(true, false, true, false, true));
    }

    @Test
    public void aReturnCheckShowsCheckingInsteadOfTheQuestion() {
        SetupFlow.State state = new SetupFlow.State();
        state.termuxInstalled = true;
        state.termuxPermission = true;
        state.bootstrapOpened = true;
        assertEquals(SetupFlow.Step.TERMUX_CONFIRM, SetupFlow.next(state));
        state.checking = true;
        assertEquals(SetupFlow.Step.CHECKING, SetupFlow.next(state));
    }
}
