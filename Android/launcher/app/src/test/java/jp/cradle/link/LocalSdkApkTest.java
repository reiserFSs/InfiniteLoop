package jp.cradle.link;

import static org.junit.Assert.assertArrayEquals;
import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertThrows;

import java.io.ByteArrayInputStream;
import java.io.File;
import java.io.IOException;
import java.nio.file.Files;
import java.util.zip.ZipEntry;
import java.util.zip.ZipFile;
import java.util.zip.ZipOutputStream;

import org.junit.Rule;
import org.junit.Test;
import org.junit.rules.TemporaryFolder;

public final class LocalSdkApkTest {
    @Rule public final TemporaryFolder files = new TemporaryFolder();

    @Test
    public void replacesOnlySdkConfigAndKeepsRawMediaUncompressed() throws Exception {
        File original = files.newFile("original.apk");
        File result = files.newFile("local.apk");
        byte[] media = {1, 8, 3, 2};
        byte[] nativeCode = {4, 2, 7};
        byte[] manifest = {5, 6};
        byte[] changed = {9, 10, 29};
        try (ZipOutputStream zip = new ZipOutputStream(Files.newOutputStream(original.toPath()))) {
            entry(zip, LocalSdkApk.SDK_CONFIG, new byte[]{1});
            entry(zip, "AndroidManifest.xml", manifest);
            entry(zip, "lib/arm64-v8a/libmain.so", nativeCode);
            entry(zip, "res/raw/video_g.wav", media);
        }
        try (ZipFile source = new ZipFile(original)) {
            LocalSdkApk.rewriteBase(source, result, changed);
        }
        try (ZipFile patched = new ZipFile(result)) {
            assertArrayEquals(changed, read(patched, LocalSdkApk.SDK_CONFIG));
            assertArrayEquals(manifest, read(patched, "AndroidManifest.xml"));
            assertArrayEquals(nativeCode, read(patched, "lib/arm64-v8a/libmain.so"));
            assertArrayEquals(media, read(patched, "res/raw/video_g.wav"));
            assertEquals(ZipEntry.STORED, patched.getEntry("res/raw/video_g.wav").getMethod());
        }
    }

    @Test
    public void rejectsBaseWithoutSdkConfig() throws Exception {
        File original = files.newFile("missing.apk");
        try (ZipOutputStream zip = new ZipOutputStream(Files.newOutputStream(original.toPath()))) {
            entry(zip, "AndroidManifest.xml", new byte[]{1, 2, 3});
        }
        try (ZipFile source = new ZipFile(original)) {
            assertThrows(IOException.class,
                () -> LocalSdkApk.rewriteBase(source, files.newFile("out.apk"), new byte[]{9}));
        }
    }

    @Test
    public void replacesArm64LoaderAndKeepsOriginalInNativeSplit() throws Exception {
        File original = files.newFile("arm64.apk");
        File result = files.newFile("patched-arm64.apk");
        byte[] oldLoader = {3, 4, 5};
        byte[] newLoader = {8, 9};
        byte[] unity = {2, 14};
        try (ZipOutputStream zip = new ZipOutputStream(Files.newOutputStream(original.toPath()))) {
            entry(zip, LocalSdkApk.NATIVE_MAIN, oldLoader);
            entry(zip, "lib/arm64-v8a/libunity.so", unity);
        }
        LocalSdkApk.patch(original, result, false, newLoader);
        try (ZipFile patched = new ZipFile(result)) {
            assertArrayEquals(oldLoader, read(patched, LocalSdkApk.ORIGINAL_MAIN));
            assertArrayEquals(newLoader, read(patched, LocalSdkApk.NATIVE_MAIN));
            assertArrayEquals(unity, read(patched, "lib/arm64-v8a/libunity.so"));
            assertEquals(ZipEntry.STORED, patched.getEntry(LocalSdkApk.ORIGINAL_MAIN).getMethod());
            assertEquals(ZipEntry.STORED, patched.getEntry(LocalSdkApk.NATIVE_MAIN).getMethod());
        }
        assertThrows(IOException.class, () -> LocalSdkApk.patch(result, original, false, newLoader));
    }

    @Test
    public void replacesShieldLibrariesAndKeepsTheirOriginals() throws Exception {
        File original = files.newFile("shield.apk");
        File result = files.newFile("shield-patched.apk");
        byte[] anogs = {1, 2, 3};
        byte[] tersafe = {4, 5, 6};
        byte[] shield = {7, 8, 9};
        try (ZipOutputStream zip = new ZipOutputStream(Files.newOutputStream(original.toPath()))) {
            entry(zip, RedTidePatcher.LIB_ANOGS, anogs);
            entry(zip, RedTidePatcher.LIB_TERSAFE, tersafe);
        }
        LocalSdkApk.patch(original, result, false, null, shield);
        try (ZipFile patched = new ZipFile(result)) {
            assertArrayEquals(anogs, read(patched, RedTidePatcher.LIB_ANOGS_ORIG));
            assertArrayEquals(tersafe, read(patched, RedTidePatcher.LIB_TERSAFE_ORIG));
            assertArrayEquals(shield, read(patched, RedTidePatcher.LIB_ANOGS));
            assertArrayEquals(shield, read(patched, RedTidePatcher.LIB_TERSAFE));
        }
    }

    @Test
    public void patchesRouterAndShieldInTheSameApk() throws Exception {
        File original = files.newFile("router-and-shield.apk");
        File result = files.newFile("router-and-shield-patched.apk");
        byte[] originalLoader = {1, 2, 3};
        byte[] originalAnogs = {4, 5, 6};
        byte[] originalTersafe = {7, 8, 9};
        byte[] router = {10, 11};
        byte[] shield = {12, 13};
        byte[] resource = {14, 15, 16};
        try (ZipOutputStream zip = new ZipOutputStream(Files.newOutputStream(original.toPath()))) {
            entry(zip, LocalSdkApk.NATIVE_MAIN, originalLoader);
            entry(zip, RedTidePatcher.LIB_ANOGS, originalAnogs);
            entry(zip, RedTidePatcher.LIB_TERSAFE, originalTersafe);
            entry(zip, "res/raw/video_g.wav", resource);
        }
        LocalSdkApk.patch(original, result, false, router, shield);
        try (ZipFile patched = new ZipFile(result)) {
            assertArrayEquals(originalLoader, read(patched, LocalSdkApk.ORIGINAL_MAIN));
            assertArrayEquals(router, read(patched, LocalSdkApk.NATIVE_MAIN));
            assertArrayEquals(originalAnogs, read(patched, RedTidePatcher.LIB_ANOGS_ORIG));
            assertArrayEquals(originalTersafe, read(patched, RedTidePatcher.LIB_TERSAFE_ORIG));
            assertArrayEquals(shield, read(patched, RedTidePatcher.LIB_ANOGS));
            assertArrayEquals(shield, read(patched, RedTidePatcher.LIB_TERSAFE));
            assertArrayEquals(resource, read(patched, "res/raw/video_g.wav"));
            assertEquals(ZipEntry.STORED, patched.getEntry("res/raw/video_g.wav").getMethod());
        }
    }

    @Test
    public void refreshesInstalledPatchWithoutReplacingOriginalLibraries() throws Exception {
        File original = files.newFile("refresh-original.apk");
        File first = files.newFile("refresh-first.apk");
        File second = files.newFile("refresh-second.apk");
        byte[] loader = {1, 2, 3};
        byte[] originalShield = {4, 5, 6};
        byte[] updatedRouter = {7, 8};
        byte[] updatedShield = {9, 10};
        try (ZipOutputStream zip = new ZipOutputStream(Files.newOutputStream(original.toPath()))) {
            entry(zip, LocalSdkApk.NATIVE_MAIN, loader);
            entry(zip, RedTidePatcher.LIB_ANOGS, originalShield);
        }
        LocalSdkApk.patch(original, first, false, new byte[]{11}, new byte[]{12});
        LocalSdkApk.refresh(first, second, updatedRouter, updatedShield);
        try (ZipFile refreshed = new ZipFile(second)) {
            assertArrayEquals(loader, read(refreshed, LocalSdkApk.ORIGINAL_MAIN));
            assertArrayEquals(originalShield, read(refreshed, RedTidePatcher.LIB_ANOGS_ORIG));
            assertArrayEquals(updatedRouter, read(refreshed, LocalSdkApk.NATIVE_MAIN));
            assertArrayEquals(updatedShield, read(refreshed, RedTidePatcher.LIB_ANOGS));
            assertEquals(1, refreshed.stream().filter(e -> e.getName().equals(LocalSdkApk.ORIGINAL_MAIN)).count());
        }
        assertThrows(IOException.class, () -> LocalSdkApk.refresh(original, second, updatedRouter, updatedShield));
    }

    @Test
    public void addsAndRefreshesDiagnosticGadgetOnce() throws Exception {
        File original = files.newFile("gadget-original.apk");
        File first = files.newFile("gadget-first.apk");
        File second = files.newFile("gadget-second.apk");
        File third = files.newFile("gadget-third.apk");
        byte[] oldLoader = {1};
        byte[] oldShield = {2};
        byte[] gadget = {3, 4};
        byte[] updatedGadget = {5, 6};
        try (ZipOutputStream zip = new ZipOutputStream(Files.newOutputStream(original.toPath()))) {
            entry(zip, LocalSdkApk.NATIVE_MAIN, oldLoader);
            entry(zip, RedTidePatcher.LIB_ANOGS, oldShield);
        }
        LocalSdkApk.patch(original, first, false, new byte[]{7}, new byte[]{8}, gadget);
        LocalSdkApk.refresh(first, second, new byte[]{9}, new byte[]{10}, updatedGadget);
        LocalSdkApk.refresh(second, third, new byte[]{11}, new byte[]{12}, updatedGadget);
        try (ZipFile patched = new ZipFile(third)) {
            assertArrayEquals(oldLoader, read(patched, LocalSdkApk.ORIGINAL_MAIN));
            assertArrayEquals(oldShield, read(patched, RedTidePatcher.LIB_ANOGS_ORIG));
            assertArrayEquals(updatedGadget, read(patched, LocalSdkApk.GADGET_LIBRARY));
            assertEquals(1, patched.stream().filter(e -> e.getName().equals(LocalSdkApk.GADGET_LIBRARY)).count());
        }
    }

    @Test
    public void validatesExternalShieldBytesBeforeSigning() throws Exception {
        byte[] elf = new byte[64];
        elf[0] = 0x7f;
        elf[1] = 'E';
        elf[2] = 'L';
        elf[3] = 'F';
        elf[4] = 2;
        elf[5] = 1;
        elf[18] = (byte) 183;
        assertArrayEquals(elf, LocalSdkApk.readArm64(new ByteArrayInputStream(elf), "shield"));
        elf[18] = 0;
        assertThrows(IOException.class, () -> LocalSdkApk.readArm64(new ByteArrayInputStream(elf), "shield"));
    }

    private static void entry(ZipOutputStream zip, String name, byte[] content) throws IOException {
        zip.putNextEntry(new ZipEntry(name));
        zip.write(content);
        zip.closeEntry();
    }

    private static byte[] read(ZipFile zip, String name) throws IOException {
        try (var input = zip.getInputStream(zip.getEntry(name))) {
            return input.readAllBytes();
        }
    }
}
