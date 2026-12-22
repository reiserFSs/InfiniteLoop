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
        long started = LogDetail.now();
        byte[] safe = LogRedaction.bytes(data);
        if (safe.length > MAX_BYTES) {
            LogDetail.event("export", "client capture not saved: " + LogDetail.bytes(safe.length) + " after redaction exceeds " + LogDetail.bytes(MAX_BYTES));
            throw new IOException("Capture too large");
        }
        File file = new File(directory, name);
        try (FileOutputStream out = new FileOutputStream(file)) {
            out.write(safe);
        } catch (IOException error) {
            file.delete();
            LogDetail.event("export", "client capture could not be written: " + LogDetail.brief(error));
            throw error;
        }
        LogDetail.event("export", "client capture saved as " + name + ": " + LogDetail.bytes(data.length) + " captured, "
            + LogDetail.bytes(safe.length) + " after redaction, in " + (LogDetail.now() - started) + " ms");
        return name;
    }

    static byte[] load(File directory, String name) throws IOException {
        if (name == null || !name.matches("export-capture-[0-9a-f]{32}\\.log")) {
            if (name != null) LogDetail.event("export", "client capture name rejected (" + name.length() + " chars)");
            return null;
        }
        File file = new File(directory, name);
        LogDetail.event("export", "client capture " + name + ": " + (file.isFile() ? LogDetail.bytes(file.length()) : "missing"));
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

    /**
     * The log export screen's phase (0 start, 1 running, 2 done, 3 failed) after the screen was recreated (theme, font
     * size, language, or the process restarted). A finished or failed export stays shown. A running one stopped with the
     * old screen, so it starts again from the start screen, unless the folder picker is open: its answer still arrives
     * and goes on with the export.
     */
    static int restoredPhase(int saved, boolean result, boolean pickerOpen) {
        switch (saved) {
            case 2: return result ? 2 : 0;
            case 3: return 3;
            case 1: return pickerOpen ? 1 : 0;
            default: return 0;
        }
    }

    static void delete(File directory, String name) {
        if (name != null && name.matches("export-capture-[0-9a-f]{32}\\.log")) {
            boolean deleted = new File(directory, name).delete();
            LogDetail.event("export", "client capture " + name + (deleted ? " deleted" : " not deleted (already gone?)"));
        }
    }
}
