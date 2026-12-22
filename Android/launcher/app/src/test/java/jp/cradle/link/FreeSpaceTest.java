package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.fail;

import java.io.IOException;
import org.junit.Test;

public class FreeSpaceTest {
    @Test
    public void aDownloadThatFitsWithTheMarginPasses() throws IOException {
        FreeSpace.require(40L << 20, (40L << 20) + FreeSpace.MARGIN);
        FreeSpace.require(-1, 0);
        FreeSpace.require(40L << 20, -1);
    }

    @Test
    public void aDownloadThatWouldFillTheDiskStopsBeforeWritingAndSaysHowMuchIsMissing() {
        try {
            FreeSpace.require(40L << 20, 50L << 20);
            fail();
        } catch (IOException expected) {
            assertEquals("54 MB more free storage is required", expected.getMessage());
        }
    }
}
