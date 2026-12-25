package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertThrows;

import java.io.File;
import java.io.IOException;
import java.util.List;
import java.util.Set;
import org.junit.Test;

public final class OfficialApkInstallerTest {
    private static final String JP = "com.herogame.gplay.punishing.grayraven.jp";

    private static OfficialApkInstaller.Part part(String split, long version, Set<String> provides,
                                                   Set<String> requires, Set<String> parents) {
        return new OfficialApkInstaller.Part(new File("fixture.apk"), JP, split, version, false,
            provides, requires, parents);
    }

    @Test
    public void acceptsEverySupportedRegionAndRejectsUnrelatedPackage() throws IOException {
        String[] packages = {
            "com.herogame.gplay.punishing.grayraven.jp",
            "com.kurogame.punishing.grayraven.en",
            "com.kurogame.punishing.grayraven.kr",
            "com.kurogame.punishing.grayraven.tw"
        };
        for (String name : packages) {
            var base = new OfficialApkInstaller.Part(new File("fixture.apk"), name, "", 1, false,
                Set.of(), Set.of(), Set.of());
            assertEquals(base, OfficialApkInstaller.verifySet(List.of(base), name));
        }
        String unrelated = "com.example.unrelated";
        var bad = new OfficialApkInstaller.Part(new File("fixture.apk"), unrelated, "", 1, false,
            Set.of(), Set.of(), Set.of());
        assertThrows(IOException.class, () -> OfficialApkInstaller.verifySet(List.of(bad), unrelated));
        String cn = "com.kurogame.haru.kuro";
        var unsupported = new OfficialApkInstaller.Part(new File("fixture.apk"), cn, "", 1, false,
            Set.of(), Set.of(), Set.of());
        assertThrows(IOException.class, () -> OfficialApkInstaller.verifySet(List.of(unsupported), cn));
    }

    @Test
    public void acceptsCompleteSignedPackageComposition() throws IOException {
        var base = part("", 7, Set.of(), Set.of("base__abi"), Set.of());
        var abi = part("config.arm64_v8a", 7, Set.of("base__abi"), Set.of(), Set.of());
        assertEquals(base, OfficialApkInstaller.verifySet(List.of(abi, base), JP));
    }

    @Test
    public void rejectsIncompleteAndInconsistentPackageBeforeUninstall() {
        var base = part("", 7, Set.of(), Set.of("base__abi"), Set.of());
        var abi = part("config.arm64_v8a", 7, Set.of("base__abi"), Set.of(), Set.of());
        var olderAbi = part("config.arm64_v8a", 6, Set.of("base__abi"), Set.of(), Set.of());
        var orphan = part("feature.config", 7, Set.of(), Set.of(), Set.of("missing"));
        assertThrows(IOException.class, () -> OfficialApkInstaller.verifySet(List.of(base), JP));
        assertThrows(IOException.class, () -> OfficialApkInstaller.verifySet(List.of(base, abi, abi), JP));
        assertThrows(IOException.class, () -> OfficialApkInstaller.verifySet(List.of(base, olderAbi), JP));
        assertThrows(IOException.class, () -> OfficialApkInstaller.verifySet(List.of(base, abi, orphan), JP));
        assertThrows(IOException.class, () -> OfficialApkInstaller.verifySet(List.of(base, abi), "other.package"));
    }

    private static File zip(String... names) throws IOException {
        File file = File.createTempFile("bundle-", ".zip");
        file.deleteOnExit();
        try (var out = new java.util.zip.ZipOutputStream(new java.io.FileOutputStream(file))) {
            for (String name : names) {
                out.putNextEntry(new java.util.zip.ZipEntry(name));
                out.write(name.getBytes(java.nio.charset.StandardCharsets.UTF_8));
                out.closeEntry();
            }
        }
        return file;
    }

    @Test
    public void anXapkBundleYieldsItsTopLevelSplitApksOnly() throws IOException {
        File bundle = zip(JP + ".apk", "config.arm64_v8a.apk", "AssetPack.apk", "manifest.json", "icon.png",
            "Android/obb/x/main.obb", "nested/evil.apk", "../escape.apk");
        assertEquals(List.of(JP + ".apk", "config.arm64_v8a.apk", "AssetPack.apk"), OfficialApkInstaller.bundleEntries(bundle));
        File part = File.createTempFile("part-", ".apk");
        part.deleteOnExit();
        OfficialApkInstaller.extractEntry(bundle, "AssetPack.apk", part);
        assertEquals("AssetPack.apk", new String(java.nio.file.Files.readAllBytes(part.toPath()), java.nio.charset.StandardCharsets.UTF_8));
    }

    @Test
    public void aPlainApkIsNotABundleAndJunkIsRefused() throws IOException {
        assertEquals(List.of(), OfficialApkInstaller.bundleEntries(zip("AndroidManifest.xml", "classes.dex", "lib.apk")));
        assertThrows(IOException.class, () -> OfficialApkInstaller.bundleEntries(zip("readme.txt")));
        File text = File.createTempFile("not-zip-", ".apk");
        text.deleteOnExit();
        java.nio.file.Files.write(text.toPath(), new byte[] {1, 2, 3});
        assertThrows(IOException.class, () -> OfficialApkInstaller.bundleEntries(text));
    }

    @Test
    public void aSetWithOnlyA32BitAbiSplitIsNamedAsSuch() {
        assertEquals("config.armeabi_v7a", OfficialApkInstaller.otherAbiSplit(Set.of("", "AssetPack", "config.armeabi_v7a")));
        assertEquals(null, OfficialApkInstaller.otherAbiSplit(Set.of("", "config.armeabi_v7a", "config.arm64_v8a")));
        assertEquals(null, OfficialApkInstaller.otherAbiSplit(Set.of("", "config.en")));
        assertEquals(R.string.official_apk_err_abi,
            ErrorHints.officialApk("IOException: Not the ARM64 build: only config.armeabi_v7a was selected"));
    }
}
