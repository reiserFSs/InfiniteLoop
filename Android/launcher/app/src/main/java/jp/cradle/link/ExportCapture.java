package jp.cradle.link;

import java.io.ByteArrayOutputStream;
import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.IOException;
import java.util.UUID;

final class ExportCapture {
    private static final int MAX_BYTES = 24 * 1024 * 1024;

    private ExportCapture() { }

    static String save(File directory, byte[] data) throws IOException {
        if (data == null) return null;
        String name = "export-capture-" + UUID.randomUUID().toString().replace("-", "") + ".log";
        byte[] safe = LogRedaction.bytes(data);
        if (safe.length > MAX_BYTES) throw new IOException("Capture too large");
        File file = new File(directory, name);
        try (FileOutputStream out = new FileOutputStream(file)) {
            out.write(safe);
        } catch (IOException error) {
            file.delete();
            throw error;
        }
        return name;
    }

    static byte[] load(File directory, String name) throws IOException {
        if (name == null || !name.matches("export-capture-[0-9a-f]{32}\\.log")) return null;
        File file = new File(directory, name);
        if (file.length() > MAX_BYTES) throw new IOException("Capture too large");
        try (FileInputStream in = new FileInputStream(file); ByteArrayOutputStream out = new ByteArrayOutputStream()) {
            byte[] buffer = new byte[8192];
            int count;
            while ((count = in.read(buffer)) != -1) {
                if (out.size() + count > MAX_BYTES) throw new IOException("Capture too large");
                out.write(buffer, 0, count);
            }
            return out.toByteArray();
        }
    }

    static void delete(File directory, String name) {
        if (name != null && name.matches("export-capture-[0-9a-f]{32}\\.log")) new File(directory, name).delete();
    }
}
