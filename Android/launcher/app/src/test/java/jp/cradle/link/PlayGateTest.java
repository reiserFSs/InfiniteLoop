package jp.cradle.link;

import static org.junit.Assert.assertEquals;

import org.junit.Test;

public final class PlayGateTest {
    @Test
    public void theFirstPlayAsksForNotificationsThenForTheVpnThenStarts() {
        assertEquals(PlayGate.Step.ASK_NOTIFICATIONS, PlayGate.next(true, false, true, true, false));
        // Any answer to the notification question goes on, a refusal included: it is marked asked.
        assertEquals(PlayGate.Step.ASK_VPN, PlayGate.next(true, true, true, true, false));
        assertEquals(PlayGate.Step.START, PlayGate.next(true, true, true, false, false));
    }

    @Test
    public void aRefusedNotificationPermissionNeverBlocksPlay() {
        assertEquals(PlayGate.Step.START, PlayGate.next(true, true, true, false, false));
    }

    @Test
    public void theVpnConsentIsAskedBeforeTheServerStarts() {
        assertEquals(PlayGate.Step.ASK_VPN, PlayGate.next(false, false, true, true, false));
        assertEquals(PlayGate.Step.START, PlayGate.next(false, false, true, false, false));
    }

    @Test
    public void withoutTheGameTheUsualPathSpeaksFirst() {
        assertEquals(PlayGate.Step.START, PlayGate.next(false, false, false, true, false));
    }

    @Test
    public void aSecondTapWhileAQuestionIsOpenDoesNothing() {
        assertEquals(PlayGate.Step.WAIT, PlayGate.next(true, false, true, true, true));
        assertEquals(PlayGate.Step.WAIT, PlayGate.next(false, false, true, false, true));
    }
}
