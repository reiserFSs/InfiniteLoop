package jp.cradle.link;

import org.junit.Test;
import static org.junit.Assert.assertEquals;

public final class RelayWatchTest {
    @Test public void warnsOnceAfterThreeMissesAndClearsOnTheNextAnswer() {
        RelayWatch watch = new RelayWatch();
        assertEquals(RelayWatch.Change.NONE, watch.onCheck(true));
        assertEquals(RelayWatch.Change.NONE, watch.onCheck(false));
        assertEquals(RelayWatch.Change.NONE, watch.onCheck(false));
        assertEquals(RelayWatch.Change.DOWN, watch.onCheck(false));
        assertEquals(RelayWatch.Change.NONE, watch.onCheck(false));
        assertEquals(RelayWatch.Change.UP, watch.onCheck(true));
        assertEquals(RelayWatch.Change.NONE, watch.onCheck(true));
    }

    @Test public void aRestartedRelayInBetweenDoesNotWarn() {
        RelayWatch watch = new RelayWatch();
        watch.onCheck(false);
        watch.onCheck(false);
        assertEquals(RelayWatch.Change.NONE, watch.onCheck(true));
        assertEquals(RelayWatch.Change.NONE, watch.onCheck(false));
        assertEquals(RelayWatch.Change.NONE, watch.onCheck(false));
        assertEquals(RelayWatch.Change.DOWN, watch.onCheck(false));
    }
}
