package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

import java.util.Arrays;
import java.util.Collections;
import java.util.List;
import org.junit.Test;

/** Asset names and the checksum file are copied from the real termux/termux-app v0.118.3 and RikkaApps/Shizuku v13.6.0 releases. */
public final class DependenciesTest {
    private static final String TERMUX_BASE = "https://github.com/termux/termux-app/releases/download/v0.118.3/";
    private static final String TERMUX_ARM64 = "termux-app_v0.118.3+github-debug_arm64-v8a.apk";
    private static final String TERMUX_SUMS = "termux-app_v0.118.3+github-debug_sha256sums";
    private static final String REAL_SUMS =
        "7600078440c3c34ef050bc009b00fc3215cb87ec4a449e01a696f74cf4249db2  termux-app_v0.118.3+github-debug_universal.apk\n"
        + "72fdb596045116bf5ba1b5bdf5b26fddb9acc0bd074ad9f2da9eb0ae85e83a4e  termux-app_v0.118.3+github-debug_arm64-v8a.apk\n"
        + "89416397b70f9ff67a0044e8abe6ef82487cd48fcf543e2d23e02688cc541cf0  termux-app_v0.118.3+github-debug_armeabi-v7a.apk\n"
        + "3550e61f4d9eb49b712fd1bd9519dc37085a4d8eb597c57a340f0a64859b7144  termux-app_v0.118.3+github-debug_x86_64.apk\n"
        + "b6a980ac2fbda1c61edc7be389ce69da9a90af8444d27164b5e20b7a22442570  termux-app_v0.118.3+github-debug_x86.apk\n";

    private static UpdateChecker.Asset asset(String name, String base) {
        return new UpdateChecker.Asset(name, base + name.replace("+", "%2B"));
    }

    private static UpdateChecker.ReleaseInfo release(String tag, boolean prerelease, UpdateChecker.Asset... assets) {
        return new UpdateChecker.ReleaseInfo(tag, false, prerelease, Arrays.asList(assets));
    }

    private static UpdateChecker.ReleaseInfo stableTermux() {
        return release("v0.118.3", false,
            asset("termux-app_v0.118.3+github-debug_universal.apk", TERMUX_BASE),
            asset("termux-app_v0.118.3+github-debug_armeabi-v7a.apk", TERMUX_BASE),
            asset(TERMUX_ARM64, TERMUX_BASE),
            asset(TERMUX_SUMS, TERMUX_BASE));
    }

    @Test
    public void termuxRequirementsAreCheckedBeforeDownload() {
        assertTrue(Dependencies.deviceIssue(new String[] {"x86_64"}, 1L << 30, Dependencies.Kind.TERMUX).contains("arm64-v8a"));
        assertTrue(Dependencies.deviceIssue(new String[] {"arm64-v8a"}, 511L << 20, Dependencies.Kind.TERMUX).contains("512 MB"));
        assertNull(Dependencies.deviceIssue(new String[] {"arm64-v8a"}, 512L << 20, Dependencies.Kind.TERMUX));
    }

    @Test
    public void termuxPicksTheArm64BuildAndItsChecksumFile() {
        Dependencies.Download pick = Dependencies.pick(Dependencies.Kind.TERMUX, Collections.singletonList(stableTermux()));
        assertEquals(TERMUX_ARM64, pick.apk.name);
        assertEquals(TERMUX_SUMS, pick.checksum.name);
    }

    @Test
    public void theRealTermuxChecksumFileYieldsTheArm64Hash() {
        assertEquals("72fdb596045116bf5ba1b5bdf5b26fddb9acc0bd074ad9f2da9eb0ae85e83a4e", UpdateChecker.expectedHash(REAL_SUMS, TERMUX_ARM64));
        assertNull(UpdateChecker.expectedHash(REAL_SUMS, "termux-app_v0.118.3+github-debug_arm64-v8a.apk.exe"));
    }

    @Test
    public void betaReleasesAreSkippedAndAndroid5BuildsNeverPicked() {
        String five = "termux-app_v0.119.0-beta.3+apt-android-5-github-debug_arm64-v8a.apk";
        String seven = "termux-app_v0.119.0-beta.3+apt-android-7-github-debug_arm64-v8a.apk";
        String base = "https://github.com/termux/termux-app/releases/download/v0.119.0-beta.3/";
        UpdateChecker.ReleaseInfo beta = release("v0.119.0-beta.3", true, asset(five, base), asset(seven, base));
        assertEquals(TERMUX_ARM64, Dependencies.pick(Dependencies.Kind.TERMUX, Arrays.asList(beta, stableTermux())).apk.name);
        // Even a stable release must not offer the Android 5/6 build.
        UpdateChecker.ReleaseInfo stable = release("v0.119.0", false, asset(five, base),
            asset("termux-app_v0.119.0+apt-android-7-github-debug_sha256sums", base));
        assertNull(Dependencies.pick(Dependencies.Kind.TERMUX, Collections.singletonList(stable)));
    }

    @Test
    public void termuxWithoutAChecksumFileIsNotOffered() {
        UpdateChecker.ReleaseInfo noSums = release("v0.118.3", false, asset(TERMUX_ARM64, TERMUX_BASE));
        assertNull(Dependencies.pick(Dependencies.Kind.TERMUX, Collections.singletonList(noSums)));
        assertNotNull(Dependencies.pick(Dependencies.Kind.TERMUX, Collections.singletonList(stableTermux())));
    }

    @Test
    public void shizukuPicksTheRealReleaseApkWithoutAChecksum() {
        String name = "shizuku-v13.6.0.r1086.2650830c-release.apk";
        String base = "https://github.com/RikkaApps/Shizuku/releases/download/v13.6.0/";
        Dependencies.Download pick = Dependencies.pick(Dependencies.Kind.SHIZUKU, Collections.singletonList(release("v13.6.0", false, asset(name, base))));
        assertEquals(name, pick.apk.name);
        assertNull(pick.checksum);
    }

    @Test
    public void assetsFromAnotherRepositoryOrHostAreRejected() {
        for (String url : new String[] {
            "https://github.com/evil/termux-app/releases/download/v1/" + TERMUX_ARM64,
            "https://evil.example/termux/termux-app/releases/download/v1/" + TERMUX_ARM64,
            "http://github.com/termux/termux-app/releases/download/v1/" + TERMUX_ARM64}) {
            UpdateChecker.ReleaseInfo forged = release("v1", false, new UpdateChecker.Asset(TERMUX_ARM64, url),
                new UpdateChecker.Asset(TERMUX_SUMS, TERMUX_BASE + TERMUX_SUMS));
            assertNull(url, Dependencies.pick(Dependencies.Kind.TERMUX, Collections.singletonList(forged)));
        }
    }

    @Test
    public void lookalikeAssetNamesAreRejected() {
        UpdateChecker.ReleaseInfo fake = release("v1", false,
            asset("evil-termux-app_v1+github-debug_arm64-v8a.apk", TERMUX_BASE),
            asset("termux-app_v1+github-debug_arm64-v8a.apk.exe", TERMUX_BASE),
            asset(TERMUX_SUMS, TERMUX_BASE));
        assertNull(Dependencies.pick(Dependencies.Kind.TERMUX, Collections.singletonList(fake)));
    }

    @Test
    public void aRepeatedFailureOffersOnlyTheDirectArm64LinkNeverTheReleasePage() {
        String direct = TERMUX_BASE + TERMUX_ARM64;
        // The first failure only retries.
        assertNull(Dependencies.manualDownload(Dependencies.Kind.TERMUX, 1, false, direct));
        assertEquals(direct, Dependencies.manualDownload(Dependencies.Kind.TERMUX, 2, false, direct));
        assertEquals(direct, Dependencies.manualDownload(Dependencies.Kind.TERMUX, 5, false, direct));
        // A full phone would fail in the browser too; no release list ever loaded means no link to give.
        assertNull(Dependencies.manualDownload(Dependencies.Kind.TERMUX, 2, true, direct));
        assertNull(Dependencies.manualDownload(Dependencies.Kind.TERMUX, 2, false, null));
        assertNull(Dependencies.manualDownload(Dependencies.Kind.TERMUX, 2, false,
            "https://github.com/termux/termux-app/releases/latest"));
        assertNull(Dependencies.manualDownload(Dependencies.Kind.TERMUX, 2, false,
            TERMUX_BASE + "termux-app_v0.118.3+github-debug_armeabi-v7a.apk"));
        assertNull(Dependencies.manualDownload(Dependencies.Kind.TERMUX, 2, false,
            "https://example.com/termux/termux-app/releases/download/v0.118.3/" + TERMUX_ARM64));
        assertNull(Dependencies.manualDownload(Dependencies.Kind.SHIZUKU, 2, false, direct));
        String shizuku = "https://github.com/RikkaApps/Shizuku/releases/download/v13.6.0/shizuku-v13.6.0.r1086.2650830c-release.apk";
        assertEquals(shizuku, Dependencies.manualDownload(Dependencies.Kind.SHIZUKU, 2, false, shizuku));
    }
}
