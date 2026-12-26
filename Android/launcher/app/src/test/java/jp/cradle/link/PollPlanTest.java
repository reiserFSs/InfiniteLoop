package jp.cradle.link;

import org.junit.Test;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

/** The pace of the launcher's polls and the repeats its log leaves out (PollPlan and the helpers it works with). */
public final class PollPlanTest {
    @Test public void theRelayIsCheckedFastOnlyWhilePlayOrARelayStartWaits() {
        assertEquals(PollPlan.VPN_IDLE_MS, PollPlan.vpnRefreshMs(0, 0));
        assertEquals(PollPlan.VPN_ACTIVE_MS, PollPlan.vpnRefreshMs(1, 0));
        assertEquals(PollPlan.VPN_ACTIVE_MS, PollPlan.vpnRefreshMs(2, 0));
        assertEquals(PollPlan.VPN_ACTIVE_MS, PollPlan.vpnRefreshMs(0, 123_456));
        assertTrue(PollPlan.VPN_ACTIVE_MS < PollPlan.VPN_IDLE_MS);
    }

    @Test public void theServerBuildIsAskedAgainOnlyWhenTheLastAnswerIsOld() {
        long fresh = PollPlan.SERVER_CHECK_FRESH_MS;
        assertTrue("never answered", PollPlan.serverCheckDue(false, 50_000, 0));
        assertFalse("just answered", PollPlan.serverCheckDue(false, 50_000, 40_000));
        assertFalse(PollPlan.serverCheckDue(false, 40_000 + fresh - 1, 40_000));
        assertTrue(PollPlan.serverCheckDue(false, 40_000 + fresh, 40_000));
        assertTrue("the button always asks", PollPlan.serverCheckDue(true, 50_000, 40_000));
        assertTrue("a clock that went back asks", PollPlan.serverCheckDue(false, 30_000, 40_000));
    }

    @Test public void comingBackAsksForTheStatusOnlyWhenTheLastAnswerIsOldOrSetupIsNotDone() {
        long fresh = PollPlan.STATUS_FRESH_MS;
        assertFalse("just answered", PollPlan.statusCheckDue(true, true, false, true, 50_000, 40_000));
        assertFalse(PollPlan.statusCheckDue(true, true, false, true, 40_000 + fresh - 1, 40_000));
        assertTrue(PollPlan.statusCheckDue(true, true, false, true, 40_000 + fresh, 40_000));
        assertTrue("not answered in this screen, or only assumed", PollPlan.statusCheckDue(false, true, false, true, 50_000, 40_000));
        assertTrue("no server installed yet", PollPlan.statusCheckDue(true, false, false, true, 50_000, 40_000));
        assertTrue("setup, install or update under way", PollPlan.statusCheckDue(true, true, true, true, 50_000, 40_000));
        assertTrue("another copy of Termux", PollPlan.statusCheckDue(true, true, false, false, 50_000, 40_000));
        assertTrue("never answered", PollPlan.statusCheckDue(true, true, false, true, 50_000, 0));
        assertTrue("a clock that went back", PollPlan.statusCheckDue(true, true, false, true, 30_000, 40_000));
    }

    @Test public void returnsEveryHalfMinuteRunTheServerCheckAboutOnceInFiveMinutes() {
        // Before: every return to the launcher (from the game, Termux, a dialog) ran setup.sh status --json.
        int asked = 0;
        long answeredAt = 0;
        for (long now = 1_000; now <= 30 * 60_000L; now += 30_000) {
            if (PollPlan.statusCheckDue(answeredAt > 0, true, false, true, now, answeredAt)) {
                asked++;
                answeredAt = now + 5_000;
            }
        }
        assertEquals(6, asked);
    }

    @Test public void aFolderReadStartsOnlyWhenNoneRunsAndItsIntervalPassed() {
        assertTrue(PollPlan.readMayStart(false, 10_000, 0, 2_000));
        assertFalse("one at a time", PollPlan.readMayStart(true, 10_000, 0, 2_000));
        assertFalse(PollPlan.readMayStart(false, 11_000, 10_000, 2_000));
        assertTrue(PollPlan.readMayStart(false, 12_000, 10_000, 2_000));
        assertFalse("a slow read is not overtaken", PollPlan.readMayStart(true, 60_000, 10_000, 2_000));
        assertTrue(PollPlan.readMayStart(false, 5_000, 10_000, 2_000));
    }

    @Test public void aKeptRefreshIsNotedAgainOnlyAfterTheScreenChanged() {
        assertFalse("the rebuild of an unchanged screen", ScreenRefresh.shownChanged(true, "a", "a"));
        assertTrue("other values", ScreenRefresh.shownChanged(true, "a", "b"));
        assertTrue("another screen", ScreenRefresh.shownChanged(false, "a", "a"));
        assertTrue("first render", ScreenRefresh.shownChanged(true, null, "a"));
        assertTrue(ScreenRefresh.shownChanged(true, "a", null));
    }

    @Test public void onlyGamePackagesDropTheInstalledGames() {
        for (String build : ClientPackages.KNOWN_BUILDS) assertTrue(build, ClientPackages.isClient(build));
        assertTrue(ClientPackages.isClient("com.kurogame.gplay.punishing.grayraven.kr"));
        assertFalse(ClientPackages.isClient("com.termux"));
        assertFalse(ClientPackages.isClient("com.android.chrome"));
        assertFalse(ClientPackages.isClient("com.kurogame.punishing.grayraven.en.helper"));
        assertFalse(ClientPackages.isClient(null));
        assertFalse(ClientPackages.isClient(""));
    }

    @Test public void aTemperatureAtAStepEdgeDoesNotFlap() {
        int band = SystemNames.temperatureBand(SystemNames.NO_BAND, 300);
        assertEquals(6, band);
        assertEquals("29.9 °C stays in the 30 °C step", 6, SystemNames.temperatureBand(band, 299));
        assertEquals(6, SystemNames.temperatureBand(band, 290));
        assertEquals("1 °C below the edge moves", 5, SystemNames.temperatureBand(band, 289));
        assertEquals(6, SystemNames.temperatureBand(band, 359));
        assertEquals("1 °C above the edge moves", 7, SystemNames.temperatureBand(band, 360));
        assertEquals(9, SystemNames.temperatureBand(band, 480));
        assertEquals(-1, SystemNames.temperatureBand(SystemNames.NO_BAND, -10));
        assertEquals(-1, SystemNames.temperatureBand(-1, 5));
        assertEquals(0, SystemNames.temperatureBand(-1, 10));
        assertEquals(SystemNames.batteryKey(52, 0, 3, 2, 301), SystemNames.batteryKeyInBand(52, 0, 3, 2, 6));
    }

    @Test public void theRelayIsCheckedLessOftenOnceLongDown() {
        assertEquals(RelayWatch.INTERVAL_MS, RelayWatch.nextCheckMs(false, 0));
        assertEquals(RelayWatch.INTERVAL_MS, RelayWatch.nextCheckMs(true, RelayWatch.DOWN_SLOWDOWN_AFTER_MS - 1));
        assertEquals(RelayWatch.DOWN_INTERVAL_MS, RelayWatch.nextCheckMs(true, RelayWatch.DOWN_SLOWDOWN_AFTER_MS));
        assertEquals("an answer brings the pace back", RelayWatch.INTERVAL_MS, RelayWatch.nextCheckMs(false, 999_999));
    }

    @Test public void aRelaySummaryThatSaysTheSameIsLeftOutForAWhile() {
        String up = RelayWatch.summaryKind(30, 30, false, 4);
        assertEquals(up, RelayWatch.summaryKind(28, 28, false, 120));
        assertTrue(RelayWatch.summaryDue(up, null, 1_000, 0));
        assertFalse(RelayWatch.summaryDue(up, up, 300_000, 0));
        assertTrue(RelayWatch.summaryDue(up, up, RelayWatch.SUMMARY_REPEAT_MS, 0));
        assertTrue("a miss is news", RelayWatch.summaryDue(RelayWatch.summaryKind(30, 29, false, 4), up, 300_000, 0));
        assertTrue("a slow connect is news", RelayWatch.summaryDue(RelayWatch.summaryKind(30, 30, false, 800), up, 300_000, 0));
        String down = RelayWatch.summaryKind(10, 0, true, 2);
        assertTrue(RelayWatch.summaryDue(down, up, 300_000, 0));
        assertFalse(RelayWatch.summaryDue(down, down, 600_000, 300_000));
    }
}
