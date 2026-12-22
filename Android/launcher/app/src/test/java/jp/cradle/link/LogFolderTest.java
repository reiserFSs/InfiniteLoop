package jp.cradle.link;

import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

import org.junit.Test;

public final class LogFolderTest {
    private static final String STORAGE = LogFolder.AUTHORITY;

    @Test
    public void onlyDownloadOrItsInfiniteLoopFolderIsKept() {
        assertTrue(LogFolder.accepted(STORAGE, "primary:Download/InfiniteLoop"));
        assertTrue(LogFolder.accepted(STORAGE, "primary:Download"));
        assertTrue(LogFolder.accepted(STORAGE, "primary:Download/InfiniteLoop/"));
        assertTrue(LogFolder.accepted(STORAGE, "primary:download/infiniteloop"));
    }

    @Test
    public void anyOtherFolderIsAskedForAgain() {
        assertFalse(LogFolder.accepted(STORAGE, "primary:"));
        assertFalse(LogFolder.accepted(STORAGE, "primary:Documents"));
        assertFalse(LogFolder.accepted(STORAGE, "primary:Download/InfiniteLoop/mod-staging"));
        assertFalse(LogFolder.accepted(STORAGE, "primary:Download/Other"));
        assertFalse(LogFolder.accepted(STORAGE, "1234-5678:Download/InfiniteLoop"));
        assertFalse(LogFolder.accepted(STORAGE, null));
        assertFalse(LogFolder.accepted("com.android.providers.downloads.documents", "primary:Download/InfiniteLoop"));
        assertFalse(LogFolder.accepted(null, "primary:Download"));
    }

    @Test
    public void anUnreadableFolderHandsTheProgressBackToTermuxStatus() {
        assertTrue(LogFolder.progressFromStatus(false, false));
        assertTrue(LogFolder.progressFromStatus(false, true));
        assertTrue(LogFolder.progressFromStatus(true, false));
        assertFalse(LogFolder.progressFromStatus(true, true));
    }
}
