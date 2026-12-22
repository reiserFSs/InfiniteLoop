package jp.cradle.link;

import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

import java.io.File;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import org.junit.Test;

public final class ExportCaptureTest {
    @Test
    public void restoresPrivateCaptureAndDeletesIt() throws Exception {
        File directory = Files.createTempDirectory("capture-test").toFile();
        try {
            String name = ExportCapture.save(directory, "token=confidential\n".getBytes(StandardCharsets.UTF_8));
            String restored = new String(ExportCapture.load(directory, name), StandardCharsets.UTF_8);
            assertFalse(restored.contains("confidential"));
            assertTrue(restored.contains("token="));
            assertNull(ExportCapture.load(directory, "../other"));
            ExportCapture.delete(directory, name);
            assertFalse(new File(directory, name).exists());
        } finally {
            for (File file : directory.listFiles()) file.delete();
            directory.delete();
        }
    }

    @Test
    public void aRecreatedExportScreenKeepsItsResult() {
        org.junit.Assert.assertEquals(2, ExportCapture.restoredPhase(2, true, false));
        org.junit.Assert.assertEquals("no zip to show", 0, ExportCapture.restoredPhase(2, false, false));
        org.junit.Assert.assertEquals(3, ExportCapture.restoredPhase(3, false, false));
        org.junit.Assert.assertEquals("stopped with the old screen", 0, ExportCapture.restoredPhase(1, false, false));
        org.junit.Assert.assertEquals("the folder picker still answers", 1, ExportCapture.restoredPhase(1, false, true));
        org.junit.Assert.assertEquals(0, ExportCapture.restoredPhase(0, true, false));
    }
}
