package jp.cradle.link;

import org.junit.Test;
import static org.junit.Assert.*;

public final class AppUpdaterRangeTest {
    @Test public void resumedDownloadsStartOnlyWhereTheServerSaysTheyDo() {
        assertEquals(1024, AppUpdater.partialStart("bytes 1024-3375039/3375040"));
        assertEquals(1024, AppUpdater.partialStart(" bytes 1024-1024/* "));
        assertEquals(-1, AppUpdater.partialStart(null));
        assertEquals(-1, AppUpdater.partialStart("bytes */3375040"));
        assertEquals(-1, AppUpdater.partialStart("bytes 2048-1024/3375040"));
        assertEquals(-1, AppUpdater.partialStart("items 1024-2048/3375040"));
        assertEquals(-1, AppUpdater.partialStart("bytes 99999999999999999999-1/2"));
    }
}
