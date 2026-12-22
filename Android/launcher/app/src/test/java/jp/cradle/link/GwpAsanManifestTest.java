package jp.cradle.link;

import static org.junit.Assert.assertArrayEquals;
import static org.junit.Assert.assertEquals;
import java.io.File;
import java.nio.file.Files;
import java.util.zip.ZipEntry;
import java.util.zip.ZipFile;
import java.util.zip.ZipOutputStream;
import org.junit.Rule;
import org.junit.rules.TemporaryFolder;
import static org.junit.Assert.assertThrows;

import java.io.IOException;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import org.junit.Test;

public final class GwpAsanManifestTest {
    @Rule public final TemporaryFolder files = new TemporaryFolder();
    @Test public void replacesOnlyTheApplicationAttribute() throws Exception {
        byte[] source = manifest();
        byte[] changed = GwpAsanManifest.enable(source);
        ByteBuffer xml = ByteBuffer.wrap(changed).order(ByteOrder.LITTLE_ENDIAN);
        assertEquals(0x0101000f, xml.getInt(128 + 8 + 4));
        assertEquals(1, xml.getInt(184 + 4));
        assertEquals(2, xml.getInt(204 + 4));
        assertEquals(0x12, changed[184 + 15] & 0xff);
        assertEquals(-1, xml.getInt(184 + 16));
        assertEquals("debuggable", string(changed, 48 + 26));
        assertEquals("allowBackup", string(source, 48 + 26));
        assertEquals(0x010103af, xml.getInt(128 + 8 + 8));
    }

    @Test public void acceptsAlreadyEnabledManifest() throws Exception {
        byte[] once = GwpAsanManifest.enable(manifest());
        assertArrayEquals(once, GwpAsanManifest.enable(once));
    }

    @Test public void disableClearsTheDebuggableValue() throws Exception {
        byte[] enabled = GwpAsanManifest.enable(manifest());
        byte[] disabled = GwpAsanManifest.disable(enabled);
        ByteBuffer xml = ByteBuffer.wrap(disabled).order(ByteOrder.LITTLE_ENDIAN);
        assertEquals("debuggable", string(disabled, 48 + 26));
        assertEquals(0, xml.getInt(184 + 16));
    }

    @Test public void disableIsANoOpWhenNeverEnabled() throws Exception {
        byte[] source = manifest();
        assertArrayEquals(source, GwpAsanManifest.disable(source));
    }

    @Test public void enableDisableRoundTripRestoresTrue() throws Exception {
        byte[] toggled = GwpAsanManifest.enable(GwpAsanManifest.disable(GwpAsanManifest.enable(manifest())));
        ByteBuffer xml = ByteBuffer.wrap(toggled).order(ByteOrder.LITTLE_ENDIAN);
        assertEquals(-1, xml.getInt(184 + 16));
    }

    @Test public void upgradesAlreadyGwpEnabledManifest() throws Exception {
        byte[] source = manifest();
        ByteBuffer xml = ByteBuffer.wrap(source).order(ByteOrder.LITTLE_ENDIAN);
        putString(xml, 74, "gwpAsanMode");
        xml.putInt(140, 0x01010616);
        byte[] backup = source.clone();
        System.arraycopy(backup, 204, source, 184, 20);
        System.arraycopy(backup, 184, source, 204, 20);
        source[204 + 15] = 0x10;
        xml.putInt(204 + 16, 1);
        assertArrayEquals(GwpAsanManifest.enable(manifest()), GwpAsanManifest.enable(source));
    }

    @Test public void rewritesOnlyTheManifestZipEntry() throws Exception {
        File source = files.newFile("game.apk");
        File target = files.newFile("diagnostic.apk");
        byte[] unchanged = {3, 1, 4};
        try (ZipOutputStream out = new ZipOutputStream(Files.newOutputStream(source.toPath()))) {
            out.putNextEntry(new ZipEntry("AndroidManifest.xml"));
            out.write(manifest());
            out.closeEntry();
            out.putNextEntry(new ZipEntry("res/raw/data.bin"));
            out.write(unchanged);
            out.closeEntry();
        }
        LocalSdkApk.setDebugMode(source, target, true);
        try (ZipFile zip = new ZipFile(target)) {
            try (var input = zip.getInputStream(zip.getEntry("AndroidManifest.xml"))) {
                assertEquals("debuggable", string(input.readAllBytes(), 48 + 26));
            }
            try (var input = zip.getInputStream(zip.getEntry("res/raw/data.bin"))) {
                assertArrayEquals(unchanged, input.readAllBytes());
            }
        }
    }

    @Test public void rejectsAnUnexpectedSourceWithoutChangingIt() {
        byte[] source = manifest();
        ByteBuffer.wrap(source).order(ByteOrder.LITTLE_ENDIAN).putInt(184 + 16, 0);
        byte[] original = source.clone();
        assertThrows(IOException.class, () -> GwpAsanManifest.enable(source));
        assertArrayEquals(original, source);
    }

    private static String string(byte[] xml, int offset) {
        ByteBuffer data = ByteBuffer.wrap(xml).order(ByteOrder.LITTLE_ENDIAN);
        int length = data.getShort(offset) & 0xffff;
        StringBuilder result = new StringBuilder();
        for (int i = 0; i < length; i++) result.append(data.getChar(offset + 2 + 2 * i));
        return result.toString();
    }

    private static byte[] manifest() {
        ByteBuffer data = ByteBuffer.allocate(224).order(ByteOrder.LITTLE_ENDIAN);
        data.putShort(0, (short) 3).putShort(2, (short) 8).putInt(4, 224);
        data.putShort(8, (short) 1).putShort(10, (short) 28).putInt(12, 120);
        data.putInt(16, 3).putInt(20, 0).putInt(24, 0).putInt(28, 40).putInt(32, 0);
        data.putInt(36, 0).putInt(40, 26).putInt(44, 52);
        putString(data, 48, "application");
        putString(data, 74, "allowBackup");
        putString(data, 100, "supportsRtl");
        data.putShort(128, (short) 0x180).putShort(130, (short) 8).putInt(132, 20);
        data.putInt(136, 0).putInt(140, 0x01010280).putInt(144, 0x010103af);
        data.putShort(148, (short) 0x102).putShort(150, (short) 16).putInt(152, 76);
        data.putInt(156, 0).putInt(160, -1).putInt(164, -1).putInt(168, 0);
        data.putShort(172, (short) 20).putShort(174, (short) 20).putShort(176, (short) 2);
        data.putShort(178, (short) 0).putShort(180, (short) 0).putShort(182, (short) 0);
        putAttribute(data, 184, 1);
        putAttribute(data, 204, 2);
        return data.array();
    }

    private static void putString(ByteBuffer data, int offset, String text) {
        data.putShort(offset, (short) text.length());
        for (int i = 0; i < text.length(); i++) data.putChar(offset + 2 + 2 * i, text.charAt(i));
    }

    private static void putAttribute(ByteBuffer data, int offset, int nameIndex) {
        data.putInt(offset, -1).putInt(offset + 4, nameIndex).putInt(offset + 8, -1);
        data.putShort(offset + 12, (short) 8).put(offset + 14, (byte) 0);
        data.put(offset + 15, (byte) 0x12).putInt(offset + 16, -1);
    }
}
