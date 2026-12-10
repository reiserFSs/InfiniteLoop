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
}
