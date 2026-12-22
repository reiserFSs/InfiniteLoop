package jp.cradle.link;

import static org.junit.Assert.assertArrayEquals;
import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

import java.io.ByteArrayOutputStream;
import java.io.File;
import java.io.FileOutputStream;
import java.io.InputStream;
import java.io.RandomAccessFile;
import java.nio.charset.StandardCharsets;
import java.util.Arrays;
import java.util.Collections;
import java.util.List;
import java.util.zip.ZipEntry;
import java.util.zip.ZipFile;
import java.util.zip.ZipOutputStream;
import org.junit.Rule;
import org.junit.Test;
import org.junit.rules.TemporaryFolder;

public final class RedTidePatcherTest {
    @Rule
    public final TemporaryFolder tmp = new TemporaryFolder();

    private static byte[] fakeCleanElf(String tag) {
        byte[] out = new byte[128];
        out[0] = 0x7f;
        out[1] = 'E';
        out[2] = 'L';
        out[3] = 'F';
        byte[] t = tag.getBytes(StandardCharsets.US_ASCII);
        System.arraycopy(t, 0, out, 16, Math.min(t.length, 64));
        return out;
    }

    @Test
    public void rewritesSdkLoginHostsOnly() {
        String jp = "{\"KR_HOST\":\"https://sdkapi.kurogame-service.com\",\"KR_HOST_STANDBY\":\"https://sdkapi.kurogame-service.xyz\",\"KR_PRIVACY_HOST\":\"https://sdk-prod-cdn-aws.kurogame-service.com/pro\",\"KR_DATA_HOST\":\"https://mp-gb-sdklog.kurogames.net\",\"KR_GAME_ID\":\"G282\"}";
        String out = RedTidePatcher.rewriteSdkConfigJson(jp, "http://127.0.0.1:8080/");
        assertTrue(out.contains("\"KR_HOST\":\"http://127.0.0.1:8080\""));
        assertTrue(out.contains("\"KR_HOST_STANDBY\":\"http://127.0.0.1:8080\""));
        assertTrue(out.contains("\"KR_PRIVACY_HOST\":\"https://sdk-prod-cdn-aws.kurogame-service.com/pro\""));
        assertTrue(out.contains("\"KR_DATA_HOST\":\"https://mp-gb-sdklog.kurogames.net\""));
        assertTrue(out.contains("\"KR_GAME_ID\":\"G282\""));
    }

    @Test
    public void patchesSplitApksIdempotentlyAndRestoresCleanState() throws Exception {
        File inDir = tmp.newFolder("in");
        File backupDir = tmp.newFolder("backup");
        File outDir = tmp.newFolder("out");
        File outDir2 = tmp.newFolder("out2");
        File restoreDir = tmp.newFolder("restore");
        File baseApk = new File(inDir, "base.apk");
        File armApk = new File(inDir, "split_config.arm64_v8a.apk");

        byte[] origSdk = "{\"KR_HOST\":\"https://sdkapi.kurogame-service.com\"}".getBytes(StandardCharsets.UTF_8);
        byte[] origNsc = "cn_nsc_orig".getBytes(StandardCharsets.UTF_8);
        byte[] origMain = fakeCleanElf("ORIG_MAIN");
        byte[] origAnogs = fakeCleanElf("ORIG_ANOGS");

        try (ZipOutputStream z = new ZipOutputStream(new FileOutputStream(baseApk))) {
            put(z, "META-INF/CERT.RSA", "oldsig".getBytes(StandardCharsets.UTF_8));
            put(z, RedTidePatcher.SDK_CONFIG, origSdk);
            put(z, RedTidePatcher.NET_SEC_CONFIG, origNsc);
        }
        try (ZipOutputStream z = new ZipOutputStream(new FileOutputStream(armApk))) {
            put(z, "META-INF/MANIFEST.MF", "old".getBytes(StandardCharsets.UTF_8));
            put(z, RedTidePatcher.LIB_MAIN, origMain);
            put(z, RedTidePatcher.LIB_ANOGS, origAnogs);
        }

        RedTidePatcher.BackupResult bak = RedTidePatcher.backupCleanApks(Arrays.asList(baseApk, armApk), backupDir);
        assertEquals(2, bak.cleanApks.size());
        assertTrue(RedTidePatcher.verifyBackup(backupDir));
        assertArrayEquals(origMain, RedTidePatcher.extractCleanLibMain(armApk));

        byte[] redTide1 = "RED_TIDE_V1".getBytes(StandardCharsets.UTF_8);
        byte[] redTide2 = "RED_TIDE_V2".getBytes(StandardCharsets.UTF_8);
        byte[] shield1 = "SHIELD_V1".getBytes(StandardCharsets.UTF_8);
        RedTideSigner.KeyMaterial keys = RedTideSigner.loadOrCreate(
            new File(tmp.getRoot(), "k.der"),
            new File(tmp.getRoot(), "c.der")
        );

        RedTidePatcher.PatchResult r1 = RedTidePatcher.patchApks(
            Arrays.asList(baseApk, armApk), outDir, redTide1, shield1, "http://127.0.0.1:8080", keys
        );
        assertTrue(r1.patchedNative);
        assertTrue(r1.patchedSdkConfig);
        assertTrue(r1.patchedNetSec);
        assertTrue(RedTidePatcher.isPatchedApk(r1.signedApks.get(0)));
        assertTrue(RedTidePatcher.isPatchedApk(r1.signedApks.get(1)));

        RedTidePatcher.PatchResult r2 = RedTidePatcher.patchApks(
            Collections.singletonList(r1.signedApks.get(1)), outDir2, redTide2, shield1, "http://127.0.0.1:8080", keys
        );
        assertTrue(r2.patchedNative);
        assertFalse(r2.patchedSdkConfig);
        try (ZipFile z = new ZipFile(r2.signedApks.get(0))) {
            assertArrayEquals(origMain, read(z, RedTidePatcher.LIB_MAIN_ORIG));
            assertArrayEquals(redTide2, read(z, RedTidePatcher.LIB_MAIN));
            assertArrayEquals(origAnogs, read(z, RedTidePatcher.LIB_ANOGS_ORIG));
            assertArrayEquals(shield1, read(z, RedTidePatcher.LIB_ANOGS));
            assertNotNull(z.getEntry(RedTidePatcher.LIB_MAIN));
        }

        List<File> restored = RedTidePatcher.unpatchApks(r1.signedApks, restoreDir, null, keys);
        assertEquals(2, restored.size());
        assertFalse(RedTidePatcher.isPatchedApk(restored.get(0)));
        assertFalse(RedTidePatcher.isPatchedApk(restored.get(1)));
        try (ZipFile z = new ZipFile(restored.get(0))) {
            assertArrayEquals(origSdk, read(z, RedTidePatcher.SDK_CONFIG));
            assertArrayEquals(origNsc, read(z, RedTidePatcher.NET_SEC_CONFIG));
            assertNull(z.getEntry(RedTidePatcher.SDK_CONFIG_ORIG));
            assertNull(z.getEntry(RedTidePatcher.NET_SEC_CONFIG_ORIG));
        }
        try (ZipFile z = new ZipFile(restored.get(1))) {
            assertArrayEquals(origMain, read(z, RedTidePatcher.LIB_MAIN));
            assertArrayEquals(origAnogs, read(z, RedTidePatcher.LIB_ANOGS));
            assertNull(z.getEntry(RedTidePatcher.LIB_MAIN_ORIG));
            assertNull(z.getEntry(RedTidePatcher.LIB_ANOGS_ORIG));
        }
    }

    @Test
    public void sdkOnlyPatchPreservesNativeAndNetworkSecurityEntries() throws Exception {
        File source = new File(tmp.newFolder("sdk-only-source"), "base.apk");
        File output = new File(tmp.newFolder("sdk-only-output"), "base.apk");
        byte[] nativeLibrary = {1, 2, 3};
        byte[] appNetworkPolicy = {4, 5};
        String config = "{\"KR_HOST\":\"https://sdkapi.kurogame-service.com\"}";
        try (ZipOutputStream zip = new ZipOutputStream(new FileOutputStream(source))) {
            put(zip, RedTidePatcher.SDK_CONFIG, config.getBytes(StandardCharsets.UTF_8));
            put(zip, RedTidePatcher.LIB_MAIN, nativeLibrary);
            put(zip, RedTidePatcher.NET_SEC_CONFIG, appNetworkPolicy);
        }
        RedTideSigner.KeyMaterial keys = RedTideSigner.loadOrCreate(
            new File(tmp.getRoot(), "sdk-key.der"), new File(tmp.getRoot(), "sdk-cert.der")
        );
        RedTidePatcher.patchSdkApk(source, output, "http://127.0.0.1:8080", keys);
        try (ZipFile zip = new ZipFile(output)) {
            assertArrayEquals(nativeLibrary, read(zip, RedTidePatcher.LIB_MAIN));
            assertArrayEquals(appNetworkPolicy, read(zip, RedTidePatcher.NET_SEC_CONFIG));
            assertNull(zip.getEntry(RedTidePatcher.LIB_MAIN_ORIG));
            assertNull(zip.getEntry(RedTidePatcher.NET_SEC_CONFIG_ORIG));
            assertTrue(new String(read(zip, RedTidePatcher.SDK_CONFIG), StandardCharsets.UTF_8)
                .contains("http://127.0.0.1:8080"));
        }
    }

    @Test
    public void removesOldSignatureMetadataFromOtherwiseUnchangedSplit() throws Exception {
        File source = new File(tmp.newFolder("old-split"), "split_AssetPack.apk");
        byte[] payload = {1, 2, 3};
        try (ZipOutputStream zip = new ZipOutputStream(new FileOutputStream(source))) {
            put(zip, "META-INF/BNDLTOOL.SF", new byte[]{4});
            put(zip, "META-INF/BNDLTOOL.RSA", new byte[]{5});
            put(zip, "META-INF/MANIFEST.MF", new byte[]{6});
            put(zip, "stamp-cert-sha256", new byte[]{7});
            put(zip, "assets/sample", payload);
        }
        RedTideSigner.KeyMaterial keys = RedTideSigner.loadOrCreate(
            new File(tmp.getRoot(), "split-key.der"), new File(tmp.getRoot(), "split-cert.der")
        );
        var patched = RedTidePatcher.patchApks(
            Collections.singletonList(source), tmp.newFolder("resigned-split"), new byte[]{1},
            "http://127.0.0.1:8080", keys
        );
        try (ZipFile zip = new ZipFile(patched.signedApks.get(0))) {
            assertNull(zip.getEntry("META-INF/BNDLTOOL.SF"));
            assertNull(zip.getEntry("META-INF/BNDLTOOL.RSA"));
            assertNull(zip.getEntry("META-INF/MANIFEST.MF"));
            assertNull(zip.getEntry("stamp-cert-sha256"));
            assertArrayEquals(payload, read(zip, "assets/sample"));
        }
    }

    @Test
    public void storesRawResourcesInBaseAndResourceOnlySplit() throws Exception {
        File input = tmp.newFolder("raw-input");
        File baseApk = new File(input, "base.apk");
        File resourceApk = new File(input, "split_config.ja.apk");
        String baseAudio = "res/raw/video_g.wav";
        String splitAudio = "res/raw-ja/video_b.wav";
        String unrelated = "assets/compressed.txt";
        byte[] audio = new byte[4096];
        audio[1] = 42;

        try (ZipOutputStream z = new ZipOutputStream(new FileOutputStream(baseApk))) {
            put(z, baseAudio, audio);
            put(z, RedTidePatcher.SDK_CONFIG, "{\"KR_HOST\":\"https://sdkapi.kurogame-service.com\"}".getBytes(StandardCharsets.UTF_8));
        }
        try (ZipOutputStream z = new ZipOutputStream(new FileOutputStream(resourceApk))) {
            put(z, splitAudio, audio);
            put(z, unrelated, audio);
        }

        RedTideSigner.KeyMaterial keys = RedTideSigner.loadOrCreate(
            new File(input, "key.der"), new File(input, "cert.der")
        );
        byte[] nativePayload = new byte[]{1};
        String origin = "http://127.0.0.1:8080";
        List<File> inputs = Arrays.asList(baseApk, resourceApk);
        List<File> patched = RedTidePatcher.patchApks(inputs, tmp.newFolder("raw-patched"), nativePayload, origin, keys).signedApks;
        List<File> repatched = RedTidePatcher.patchApks(patched, tmp.newFolder("raw-repatched"), nativePayload, origin, keys).signedApks;
        List<File> restored = RedTidePatcher.unpatchApks(patched, tmp.newFolder("raw-restored"), null, keys);
        for (List<File> pair : Arrays.asList(patched, repatched, restored)) {
            assertStoredResource(pair.get(0), baseAudio, audio);
            assertStoredResource(pair.get(1), splitAudio, audio);
            try (ZipFile zip = new ZipFile(pair.get(1))) {
                assertEquals(ZipEntry.DEFLATED, zip.getEntry(unrelated).getMethod());
                assertArrayEquals(audio, read(zip, unrelated));
            }
        }
    }

    private static void assertStoredResource(File apk, String name, byte[] expected) throws Exception {
        try (ZipFile zip = new ZipFile(apk)) {
            assertEquals(name, zip.entries().nextElement().getName());
            assertEquals(ZipEntry.STORED, zip.getEntry(name).getMethod());
            assertArrayEquals(expected, read(zip, name));
        }
        try (RandomAccessFile file = new RandomAccessFile(apk, "r")) {
            file.seek(26);
            int nameLength = Short.toUnsignedInt(Short.reverseBytes(file.readShort()));
            int extraLength = Short.toUnsignedInt(Short.reverseBytes(file.readShort()));
            assertEquals(0, (30 + nameLength + extraLength) % 4);
        }
    }

    @Test
    public void extractsCleanSoFromNestedXapkAndRestoresWithOverride() throws Exception {
        File xapk = new File(tmp.getRoot(), "official.xapk");
        byte[] cleanMain = fakeCleanElf("OFFICIAL_CDN_SO");
        ByteArrayOutputStream innerBuf = new ByteArrayOutputStream();
        try (ZipOutputStream iz = new ZipOutputStream(innerBuf)) {
            put(iz, RedTidePatcher.LIB_MAIN, cleanMain);
        }
        try (ZipOutputStream xz = new ZipOutputStream(new FileOutputStream(xapk))) {
            put(xz, "config.arm64_v8a.apk", innerBuf.toByteArray());
        }
        byte[] extracted = RedTidePatcher.extractCleanLibMain(xapk);
        assertArrayEquals(cleanMain, extracted);

        File patchedArm = new File(tmp.getRoot(), "patched.apk");
        try (ZipOutputStream pz = new ZipOutputStream(new FileOutputStream(patchedArm))) {
            put(pz, RedTidePatcher.LIB_MAIN, "RED_TIDE_BIN".getBytes(StandardCharsets.UTF_8));
        }
        RedTideSigner.KeyMaterial keys = RedTideSigner.loadOrCreate(
            new File(tmp.getRoot(), "k2.der"),
            new File(tmp.getRoot(), "c2.der")
        );
        List<File> restored = RedTidePatcher.unpatchApks(
            Collections.singletonList(patchedArm), tmp.newFolder("override_out"), extracted, keys
        );
        try (ZipFile z = new ZipFile(restored.get(0))) {
            assertArrayEquals(cleanMain, read(z, RedTidePatcher.LIB_MAIN));
            assertNull(z.getEntry(RedTidePatcher.LIB_MAIN_ORIG));
        }
    }

    private static void put(ZipOutputStream z, String name, byte[] data) throws Exception {
        z.putNextEntry(new ZipEntry(name));
        z.write(data);
        z.closeEntry();
    }

    private static byte[] read(ZipFile z, String name) throws Exception {
        try (InputStream in = z.getInputStream(z.getEntry(name))) {
            ByteArrayOutputStream out = new ByteArrayOutputStream();
            byte[] buf = new byte[1024];
            int n;
            while ((n = in.read(buf)) > 0) {
                out.write(buf, 0, n);
            }
            return out.toByteArray();
        }
    }
}
