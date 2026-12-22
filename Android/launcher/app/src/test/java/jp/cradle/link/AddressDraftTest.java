package jp.cradle.link;

import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

import org.junit.Test;

public final class AddressDraftTest {
    @Test
    public void anInvalidTypedAddressIsReportedAsNotSaved() {
        assertTrue(AddressDraft.dropped("http://host", "https://old.example:443", false, false));
        assertTrue(AddressDraft.dropped("nonsense", "", false, true));
        // Emptied while the custom server is on: the old address stays.
        assertTrue(AddressDraft.dropped("  ", "https://old.example:443", false, true));
    }

    @Test
    public void savedOrUntouchedAddressesSayNothing() {
        assertFalse(AddressDraft.dropped(null, "https://old.example:443", false, true));
        assertFalse(AddressDraft.dropped("https://new.example:443", "", true, true));
        assertFalse(AddressDraft.dropped("", "https://old.example:443", false, false));
        // The saved address itself, even if no longer usable, was not lost.
        assertFalse(AddressDraft.dropped(" broken ", "broken", false, true));
    }
}
