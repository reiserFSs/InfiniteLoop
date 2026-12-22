package jp.cradle.link;

import static org.junit.Assert.assertTrue;

import java.util.HashSet;
import java.util.Set;
import org.junit.Test;

public final class NotificationIdsTest {
    @Test
    public void everyNotificationHasItsOwnId() {
        Set<Integer> seen = new HashSet<>();
        for (int id : NotificationIds.all()) {
            assertTrue("id " + id + " is used twice", seen.add(id));
            // 0 is refused by startForeground.
            assertTrue("id " + id + " must be positive", id > 0);
        }
        assertTrue(seen.contains(NotificationIds.RELAY_ACTIVE));
        assertTrue(seen.contains(NotificationIds.SERVER_STOPPED));
        assertTrue(seen.contains(NotificationIds.INSTALL_CONFIRM));
        assertTrue(seen.contains(NotificationIds.RELAY_REVOKED));
        assertTrue(seen.contains(NotificationIds.APP_UPDATED));
    }
}
