package jp.cradle.link;

import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

import org.junit.Test;

public class RelayStartTest {
    /** Stands in for android.app.ForegroundServiceStartNotAllowedException, matched by its name. */
    static class ForegroundServiceStartNotAllowedException extends IllegalStateException {
        ForegroundServiceStartNotAllowedException(String message) { super(message); }
    }

    static final class SubclassOfRefusal extends ForegroundServiceStartNotAllowedException {
        SubclassOfRefusal() { super("x"); }
    }

    @Test
    public void androidTwelveRefusalIsABackgroundRefusal() {
        assertTrue(RelayStart.refusedInBackground(new ForegroundServiceStartNotAllowedException(
            "startForegroundService() not allowed due to mAllowStartForeground false: service jp.cradle.link/.GameProxyVpnService")));
        assertTrue(RelayStart.refusedInBackground(new SubclassOfRefusal()));
    }

    @Test
    public void backgroundWordingWithoutTheClassCounts() {
        assertTrue(RelayStart.refusedInBackground(new IllegalStateException(
            "Not allowed to start service Intent { cmp=jp.cradle.link/.GameProxyVpnService }: app is in background uid 10234")));
        assertTrue(RelayStart.refusedInBackground(new RuntimeException("wrapped",
            new IllegalStateException("startForegroundService() not allowed due to mAllowStartForeground false"))));
    }

    @Test
    public void otherFailuresAreNotBackgroundRefusals() {
        assertFalse(RelayStart.refusedInBackground(null));
        assertFalse(RelayStart.refusedInBackground(new IllegalStateException("VPN service unavailable")));
        assertFalse(RelayStart.refusedInBackground(new IllegalStateException((String) null)));
        assertFalse(RelayStart.refusedInBackground(new SecurityException("app is in background")));
        assertFalse(RelayStart.refusedInBackground(new RuntimeException("boom")));
    }

    @Test
    public void onlyWaitsWhilePlayWaitsForTheRelay() {
        Throwable refusal = new ForegroundServiceStartNotAllowedException("mAllowStartForeground false");
        assertTrue(RelayStart.waitForReturn(refusal, 2));
        assertFalse(RelayStart.waitForReturn(refusal, 0));
        assertFalse(RelayStart.waitForReturn(refusal, 1));
        assertFalse(RelayStart.waitForReturn(new IllegalStateException("VPN service unavailable"), 2));
    }

    @Test
    public void retriesOnceOnReturnOnlyWhenStillWanted() {
        assertTrue(RelayStart.retryOnReturn(true, 2, false, false));
        assertFalse(RelayStart.retryOnReturn(false, 2, false, false));
        assertFalse(RelayStart.retryOnReturn(true, 0, false, false));
        assertFalse(RelayStart.retryOnReturn(true, 2, true, false));
        assertFalse(RelayStart.retryOnReturn(true, 2, false, true));
    }

    @Test
    public void anAlwaysOnStartByAndroidNamesNoGameAndIsNotAFailure() {
        // Android starts the service of the always-on VPN app at boot with only the VpnService action and no extras.
        assertTrue(RelayStart.startedBySystem("android.net.VpnService", null));
        assertTrue(RelayStart.startedBySystem("android.net.VpnService", ""));
        // PLAY always names the game; any other start without one is still a real failure.
        assertFalse(RelayStart.startedBySystem("android.net.VpnService", "com.kurogame.haru.hero"));
        assertFalse(RelayStart.startedBySystem(null, "com.kurogame.haru.hero"));
        assertFalse(RelayStart.startedBySystem(null, null));
        assertFalse(RelayStart.startedBySystem("jp.cradle.link.STOP_RELAY", null));
    }
}
