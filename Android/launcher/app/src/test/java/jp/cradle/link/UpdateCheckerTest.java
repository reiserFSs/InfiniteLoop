package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

import java.util.ArrayList;
import java.util.Arrays;
import java.util.Collections;
import java.util.List;
import org.junit.Test;

public final class UpdateCheckerTest {
    private static final String REPO = "owner/repo";

    private static UpdateChecker.ReleaseInfo release(String tag, boolean draft, boolean prerelease, String... assetNames) {
        List<UpdateChecker.Asset> assets = new ArrayList<>();
        for (String name : assetNames) assets.add(new UpdateChecker.Asset(name, UpdateChecker.assetUrl(REPO, tag, name)));
        return new UpdateChecker.ReleaseInfo(tag, draft, prerelease, assets);
    }

    private static UpdateChecker.ReleaseInfo good(String tag) {
        return release(tag, false, false, UpdateChecker.APK, UpdateChecker.SUMS);
    }

    @Test
    public void rollingServerIsPinnedIndependentlyOfTheLauncherTag() {
        String commit = "0123456789abcdef0123456789abcdef01234567";
        String digest = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        UpdateChecker.ServerBuild build = UpdateChecker.ServerBuild.from(commit, digest);
        assertEquals(commit, build.commit);
        assertEquals(digest, build.sha256);
        assertNull(UpdateChecker.ServerBuild.from("../" + commit, digest));
        assertNull(UpdateChecker.ServerBuild.from(commit, digest.substring(1)));
        assertNull(UpdateChecker.versionOfTag(UpdateChecker.SERVER_TAG));
        org.junit.Assert.assertArrayEquals(new String[]{"-c", "script", "update-runtime", REPO, "android-v1.5.0", "id", commit, digest},
            RuntimeUpdate.installArguments("script", REPO, "android-v1.5.0", "id", build));
        org.junit.Assert.assertArrayEquals(new String[]{"-c", "script", "update-runtime", REPO, "android-v1.5.0", "id"},
            RuntimeUpdate.installArguments("script", REPO, "android-v1.5.0", "id", null));
    }

    @Test
    public void versionsCompareNumerically() {
        assertTrue(UpdateChecker.compare("0.10.0", "0.9.0") > 0);
        assertTrue(UpdateChecker.compare("0.2.1", "0.2.0") > 0);
        assertEquals(0, UpdateChecker.compare("0.2", "0.2.0"));
        assertTrue(UpdateChecker.compare("0.2.0", "1") < 0);
        assertTrue(UpdateChecker.compare("1.1.0-1", "1.1.0") > 0);
        assertEquals(0, UpdateChecker.compare("1.1.0-1", "1.1.0.1"));
        assertTrue(UpdateChecker.compare("1.1.1", "1.1.0-1") > 0);
        assertTrue(UpdateChecker.compare("1.1.1.1", "1.1.1") > 0);
        assertTrue(UpdateChecker.compare("dev1.1.1", "1.1.1") < 0);
        assertTrue(UpdateChecker.compare("1.12.0-dev.7", "1.12.0-dev.6") > 0);
        assertTrue(UpdateChecker.compare("1.12.0-dev.7", "1.12.0") < 0);
        assertTrue(UpdateChecker.compare("1.12.0-beta.2", "1.12.0-beta.1") > 0);
        assertTrue(UpdateChecker.compare("1.12.0-rc10", "1.12.0-rc2") > 0);
    }

    @Test
    public void onlyAndroidTagsCarryAVersion() {
        assertEquals("0.3.0", UpdateChecker.versionOfTag("android-v0.3.0"));
        assertEquals("1.1.0-1", UpdateChecker.versionOfTag("android-v1.1.0-1"));
        assertEquals("dev1.1.1", UpdateChecker.versionOfTag("android-vdev1.1.1"));
        assertEquals("1.12.0-dev.7", UpdateChecker.versionOfTag("android-v1.12.0-dev.7"));
        assertNull(UpdateChecker.versionOfTag("4.9.1"));
        assertNull(UpdateChecker.versionOfTag("android-v"));
        assertEquals("0.3.0-rc1", UpdateChecker.versionOfTag("android-v0.3.0-rc1"));
        assertNull(UpdateChecker.versionOfTag("android-v0.3.0/../x"));
        assertNull(UpdateChecker.versionOfTag(null));
    }

    @Test
    public void newestPublishedReleaseWins() {
        List<UpdateChecker.ReleaseInfo> releases = Arrays.asList(good("android-v0.2.1"), good("android-v0.4.0"), good("android-v0.3.0"));
        assertEquals("android-v0.4.0", UpdateChecker.newest(REPO, "0.2.0", releases));
    }

    @Test
    public void installedBaseVersionCanReceiveNumericFix() {
        assertEquals("android-v1.1.1.1", UpdateChecker.newest(REPO, "1.1.1",
            Collections.singletonList(good("android-v1.1.1.1"))));
    }

    @Test
    public void nothingIsOfferedWhenNotNewer() {
        assertNull(UpdateChecker.newest(REPO, "0.2.0", Collections.singletonList(good("android-v0.2.0"))));
        assertNull(UpdateChecker.newest(REPO, "0.3.0", Collections.singletonList(good("android-v0.2.9"))));
        assertNull(UpdateChecker.newest(REPO, "0.2.0", Collections.<UpdateChecker.ReleaseInfo>emptyList()));
    }

    @Test
    public void unusableReleasesAreSkipped() {
        List<UpdateChecker.ReleaseInfo> releases = Arrays.asList(
            release("android-v9.0.0", true, false, UpdateChecker.APK, UpdateChecker.SUMS),
            release("android-v8.0.0", false, true, UpdateChecker.APK, UpdateChecker.SUMS),
            release("android-v7.0.0", false, false, UpdateChecker.APK),
            release("android-v6.0.0", false, false, UpdateChecker.SUMS),
            release("5.0.0", false, false, UpdateChecker.APK, UpdateChecker.SUMS),
            good("android-v0.3.0"));
        assertEquals("android-v0.3.0", UpdateChecker.newest(REPO, "0.2.0", releases));
    }

    @Test
    public void prereleasesRequireOptInAndDraftsRemainExcluded() {
        List<UpdateChecker.ReleaseInfo> releases = Arrays.asList(
            good("android-v1.9.0"),
            release("android-vdev2.0.0", false, false, UpdateChecker.APK, UpdateChecker.SUMS),
            release("android-v2.0.0-beta.2", false, true, UpdateChecker.APK, UpdateChecker.SUMS),
            release("android-v2.0.0-rc1", false, false, UpdateChecker.APK, UpdateChecker.SUMS),
            release("launcher-media-2", false, true, UpdateChecker.APK, UpdateChecker.SUMS),
            release("android-server-latest", false, true, UpdateChecker.APK, UpdateChecker.SUMS),
            release("android-v3.0.0", true, false, UpdateChecker.APK, UpdateChecker.SUMS));
        assertEquals("android-v1.9.0", UpdateChecker.newest(REPO, "1.8.3", releases));
        assertEquals("android-v1.9.0", UpdateChecker.newest(REPO, "1.8.3", releases, false));
        assertEquals("android-v2.0.0-rc1", UpdateChecker.newest(REPO, "1.8.3", releases, true));
        assertNull(UpdateChecker.newest(REPO, "2.0.0", releases, true));
        assertNull(UpdateChecker.newest(REPO, "1.8.3", Collections.singletonList(
            release("android-v2.0.0-beta.2", false, true, UpdateChecker.APK)), true));
        assertFalse(UpdateChecker.isPrereleaseVersion(null));
        assertFalse(UpdateChecker.isPrereleaseVersion("1.1.0.1"));
        assertFalse(UpdateChecker.isPrereleaseVersion("1.1.0-1"));
        assertTrue(UpdateChecker.isPrereleaseVersion("dev2.0.0"));
        assertTrue(UpdateChecker.isPrereleaseVersion("2.0.0-beta.2"));
        assertTrue(UpdateChecker.isPrereleaseVersion("2.0.0-rc1"));
    }

    @Test
    public void assetsMustBeServedFromTheConfiguredRepository() {
        List<UpdateChecker.Asset> assets = Arrays.asList(
            new UpdateChecker.Asset(UpdateChecker.APK, "https://github.com/evil/repo/releases/download/android-v0.3.0/Infinite-Loop.apk"),
            new UpdateChecker.Asset(UpdateChecker.SUMS, UpdateChecker.assetUrl(REPO, "android-v0.3.0", UpdateChecker.SUMS)));
        UpdateChecker.ReleaseInfo forged = new UpdateChecker.ReleaseInfo("android-v0.3.0", false, false, assets);
        assertNull(UpdateChecker.newest(REPO, "0.2.0", Collections.singletonList(forged)));
    }

    @Test
    public void repositorySettingIsValidated() {
        assertTrue(UpdateChecker.validRepository("reiserFSs/InfiniteLoop"));
        assertTrue(UpdateChecker.validRepository("Fokiiiiiii/Cradle"));
        for (String bad : new String[] {null, "", "owner", "owner/", "/repo", "a/b/c", "../x", "owner/..", "owner/re po", "owner/repo?x=1"}) {
            assertFalse(bad, UpdateChecker.validRepository(bad));
        }
        assertNull(UpdateChecker.newest("../x", "0.2.0", Collections.singletonList(good("android-v0.3.0"))));
    }

    @Test
    public void hashIsReadFromTheManifestByExactName() {
        String hash = "0123456789abcdef0123456789abcdef0123456789ABCDEF0123456789abcdef";
        String sums = "ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff  Infinite-Loop-Android.zip\r\n"
            + hash + "  Infinite-Loop.apk\n"
            + "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa  runtime/Infinite-Loop.apk\n";
        assertEquals(hash.toLowerCase(), UpdateChecker.expectedHash(sums, "Infinite-Loop.apk"));
        assertNull(UpdateChecker.expectedHash(sums, "missing.apk"));
        assertNull(UpdateChecker.expectedHash("not-a-hash  Infinite-Loop.apk\n", "Infinite-Loop.apk"));
        assertNull(UpdateChecker.expectedHash("", "Infinite-Loop.apk"));
    }

    @Test
    public void onlyGithubHttpsUrlsAreTrusted() {
        assertTrue(UpdateChecker.isTrustedUrl("https://github.com/o/r/releases/download/t/a"));
        assertTrue(UpdateChecker.isTrustedUrl("https://release-assets.githubusercontent.com/x?y=1"));
        assertTrue(UpdateChecker.isTrustedUrl("https://api.github.com/repos/o/r/releases"));
        assertFalse(UpdateChecker.isTrustedUrl("http://github.com/o/r"));
        assertFalse(UpdateChecker.isTrustedUrl("https://github.com.evil.example/o/r"));
        assertFalse(UpdateChecker.isTrustedUrl("https://evil.example/github.com"));
        assertFalse(UpdateChecker.isTrustedUrl("https://user@github.com/o/r"));
        assertFalse(UpdateChecker.isTrustedUrl("https://github.com:8443/o/r"));
        assertFalse(UpdateChecker.isTrustedUrl("file:///sdcard/x"));
        assertFalse(UpdateChecker.isTrustedUrl("not a url"));
    }
}
