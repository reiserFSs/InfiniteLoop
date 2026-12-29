package jp.cradle.link;

import java.io.ByteArrayOutputStream;
import java.io.File;
import java.io.IOException;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.util.zip.ZipEntry;
import java.util.zip.ZipFile;
import java.util.zip.ZipOutputStream;
import org.junit.Rule;
import org.junit.Test;
import org.junit.rules.TemporaryFolder;

import static org.junit.Assert.assertArrayEquals;
import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

public final class RedTideOfflinePatchTest {
    @Rule
    public final TemporaryFolder temp = new TemporaryFolder();

    @Test
    public void isDexEntryMatchesOnlyRootDexFiles() {
        assertTrue(RedTideOfflinePatch.isDexEntry("classes.dex"));
        assertTrue(RedTideOfflinePatch.isDexEntry("classes2.dex"));
        assertTrue(RedTideOfflinePatch.isDexEntry("classes12.dex"));
        assertFalse(RedTideOfflinePatch.isDexEntry("assets/classes.dex"));
        assertFalse(RedTideOfflinePatch.isDexEntry("classes_extra.dex"));
    }

    @Test
    public void decodeHandlesModifiedUnchangedAndErrorTags() throws IOException {
        assertArrayEquals("ok".getBytes(StandardCharsets.UTF_8),
            RedTideOfflinePatch.decodeRequired(new byte[]{1, 'o', 'k'}, "test"));
        assertNull(RedTideOfflinePatch.decodeOptional(new byte[]{0}, "test"));
        try {
            RedTideOfflinePatch.decodeOptional(new byte[]{2, 'b', 'a', 'd'}, "x");
            throw new AssertionError("Expected IOException");
        } catch (IOException expected) {
            assertTrue(expected.getMessage().contains("bad"));
        }
    }

    @Test
    public void patchApkRewritesXUrlSdkAndModifiedDex() throws IOException {
        File src = temp.newFile("in.apk");
        File dst = temp.newFile("out.apk");
        try (ZipOutputStream out = new ZipOutputStream(Files.newOutputStream(src.toPath()))) {
            writeEntry(out, RedTideOfflinePatch.XURL_ASSET, "orig-xurl");
            writeEntry(out, RedTideOfflinePatch.SDK_CONFIG, "orig-sdk");
            writeEntry(out, "classes.dex", "dex1");
            writeEntry(out, "classes2.dex", "dex2");
            writeEntry(out, "assets/keep.txt", "keep");
        }

        RedTideOfflinePatch.Engine stub = new RedTideOfflinePatch.Engine() {
            @Override
            public byte[] patchXUrlConfig(byte[] input, String origin) {
                return ("xurl:" + origin).getBytes(StandardCharsets.UTF_8);
            }

            @Override
            public byte[] patchSdkConfig(byte[] input, String origin) {
                return ("sdk:" + origin).getBytes(StandardCharsets.UTF_8);
            }

            @Override
            public byte[] patchDexOfflineChecks(byte[] dexBytes, String dexName) {
                return "classes2.dex".equals(dexName) ? "dex2-patched".getBytes(StandardCharsets.UTF_8) : null;
            }
        };

        RedTideOfflinePatch.Report report = RedTideOfflinePatch.patchApk(src, dst, "http://127.0.0.1:8080/", stub);
        assertTrue(report.modified);
        assertTrue(report.patchedXUrl);
        assertTrue(report.patchedSdk);
        assertEquals(1, report.patchedDexCount);

        try (ZipFile z = new ZipFile(dst)) {
            assertEquals("xurl:http://127.0.0.1:8080", readString(z, RedTideOfflinePatch.XURL_ASSET));
            assertEquals("sdk:http://127.0.0.1:8080", readString(z, RedTideOfflinePatch.SDK_CONFIG));
            assertEquals("dex1", readString(z, "classes.dex"));
            assertEquals("dex2-patched", readString(z, "classes2.dex"));
            assertEquals("keep", readString(z, "assets/keep.txt"));
        }
    }

    private static void writeEntry(ZipOutputStream out, String name, String content) throws IOException {
        out.putNextEntry(new ZipEntry(name));
        out.write(content.getBytes(StandardCharsets.UTF_8));
        out.closeEntry();
    }

    private static String readString(ZipFile z, String name) throws IOException {
        try (var in = z.getInputStream(z.getEntry(name))) {
            ByteArrayOutputStream buf = new ByteArrayOutputStream();
            byte[] b = new byte[1024];
            for (int n; (n = in.read(b)) != -1; ) buf.write(b, 0, n);
            return buf.toString(StandardCharsets.UTF_8);
        }
    }
}
