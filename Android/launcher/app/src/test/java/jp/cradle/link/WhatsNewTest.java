package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

import org.junit.Test;

public final class WhatsNewTest {
    @Test
    public void freshInstallDoesNotShow() {
        assertFalse(WhatsNew.shouldShow(null, "1.9.4", false));
        assertFalse(WhatsNew.shouldShow("", "1.9.4", false));
    }

    @Test
    public void upgradeFromPreTrackingVersionShows() {
        assertTrue(WhatsNew.shouldShow("", "1.9.4", true));
        assertTrue(WhatsNew.shouldShow(null, "1.9.4", true));
    }

    @Test
    public void sameVersionAndDowngradeDoNotShow() {
        assertFalse(WhatsNew.shouldShow("1.9.4", "1.9.4", true));
        assertFalse(WhatsNew.shouldShow("1.9.4", "1.9.3", true));
        assertFalse(WhatsNew.shouldShow("invalid", "1.9.4", true));
    }

    @Test
    public void newerVersionShows() {
        assertTrue(WhatsNew.shouldShow("1.9.3", "1.9.4", false));
        assertTrue(WhatsNew.shouldShow("1.1.1", "1.1.1.2", true));
    }

    @Test
    public void formatNotesCleansMarkdownAndDropsBoilerplate() {
        String raw = "## What's Changed\r\n- **Fix** `foo` bar\r\n* Add baz\r\n\r\n**Full Changelog**: https://example.com";
        assertEquals("What's Changed\n• Fix foo bar\n• Add baz", WhatsNew.formatNotes(raw, "1.9.4"));
    }

    @Test
    public void formatNotesReturnsNullForEmptyOrPlaceholder() {
        assertNull(WhatsNew.formatNotes(null, "1.9.4"));
        assertNull(WhatsNew.formatNotes("   ", "1.9.4"));
        assertNull(WhatsNew.formatNotes("Infinite Loop for Android 1.9.4", "1.9.4"));
    }
}
