package jp.cradle.link;

import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

import org.junit.Test;

public final class ScreenErrorsTest {
    @Test
    public void screensWithoutTheirOwnErrorShowItUnderTheTopBar() {
        // A failed server or app update, a Termux problem on the game files screen: never an invisible error.
        for (String screen : new String[] {"SETTINGS", "ACCOUNT", "REGION", "CLIENT_CDN", "CLIENT_CHECK", "DISPLAY", "LANGUAGE",
                "DIAG", "EXPORT", "UPDATES"}) {
            assertTrue(screen, ScreenErrors.shared(screen, false));
        }
    }

    @Test
    public void screensThatDrawTheErrorThemselvesDoNotShowItTwice() {
        for (String screen : ScreenErrors.OWN) {
            assertFalse(screen, ScreenErrors.shared(screen, false));
            assertFalse(screen, ScreenErrors.shared(screen, true));
        }
        assertFalse(ScreenErrors.shared("MAIN", false));
        assertFalse(ScreenErrors.shared(null, false));
    }

    @Test
    public void anInvalidAddressShowsOnlyUnderTheAddressField() {
        assertFalse(ScreenErrors.shared("REGION", true));
        // Elsewhere it is an ordinary error with its button to the connection screen.
        assertTrue(ScreenErrors.shared("SETTINGS", true));
    }
}
