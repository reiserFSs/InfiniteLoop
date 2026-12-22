package jp.cradle.link;

import java.net.URI;
import java.net.URISyntaxException;
import java.util.Arrays;
import java.util.HashSet;
import java.util.List;
import java.util.Locale;
import java.util.Set;
import java.util.regex.Matcher;
import java.util.regex.Pattern;

/**
 * Release selection and trust rules for the in-app updater, kept free of Android types so they are unit-testable.
 * A release counts only when its tag is {@code android-v<version>} and it carries {@link #APK} and {@link #SUMS}
 * at exactly the URLs GitHub serves them from, so the repository setting is the only thing that decides who can
 * ship an update. The APK is additionally pinned by Android to the installed app's signing key.
 */
final class UpdateChecker {
    static final String TAG_PREFIX = "android-v";
    static final String SERVER_TAG = "android-server-latest";
    static final String APK = "Infinite-Loop.apk";
    static final String SUMS = "SHA256SUMS";

    private static final Pattern REPOSITORY = Pattern.compile("[A-Za-z0-9._-]+/[A-Za-z0-9._-]+");
    private static final Pattern VERSION = Pattern.compile("([A-Za-z]{1,16})?(\\d{1,6}(?:\\.\\d{1,6}){0,3})(?:-(\\d{1,6})|-([A-Za-z]{1,16})(?:[.-]?(\\d{1,6}))?)?");
    private static final Pattern SUM_LINE = Pattern.compile("([0-9a-fA-F]{64}) {2}(\\S.*)");
    private static final Set<String> HOSTS = new HashSet<>(Arrays.asList(
        "api.github.com", "github.com", "objects.githubusercontent.com", "release-assets.githubusercontent.com"));

    private UpdateChecker() { }

    static final class ServerBuild {
        final String commit;
        final String sha256;

        private ServerBuild(String commit, String sha256) {
            this.commit = commit;
            this.sha256 = sha256;
        }

        static ServerBuild from(String commit, String sha256) {
            if (commit == null || !commit.matches("[0-9a-f]{40}") || sha256 == null || !sha256.matches("[0-9a-f]{64}")) return null;
            return new ServerBuild(commit, sha256);
        }
    }

    static final class Asset {
        final String name;
        final String url;

        Asset(String name, String url) {
            this.name = name;
            this.url = url;
        }
    }

    static final class ReleaseInfo {
        final String tag;
        final boolean draft;
        final boolean prerelease;
        final List<Asset> assets;

        ReleaseInfo(String tag, boolean draft, boolean prerelease, List<Asset> assets) {
            this.tag = tag;
            this.draft = draft;
            this.prerelease = prerelease;
            this.assets = assets;
        }
    }

    /** {@code owner/name} with no path tricks. */
    static boolean validRepository(String repository) {
        if (repository == null || !REPOSITORY.matcher(repository).matches()) return false;
        for (String part : repository.split("/")) {
            if (part.equals(".") || part.equals("..")) return false;
        }
        return true;
    }

    /** The version in an {@code android-v<version>} tag, or null for any other tag. */
    static String versionOfTag(String tag) {
        if (tag == null || !tag.startsWith(TAG_PREFIX)) return null;
        String version = tag.substring(TAG_PREFIX.length());
        return VERSION.matcher(version).matches() ? version : null;
    }

    /** True when the parsed version carries a prerelease label (prefix like dev1.0 or suffix like -beta.1). */
    static boolean isPrereleaseVersion(String version) {
        if (version == null) return false;
        Matcher m = VERSION.matcher(version);
        return m.matches() && (m.group(1) != null || m.group(4) != null);
    }

    /** Numeric components followed by development status and sequence. */
    static int compare(String left, String right) {
        Matcher lm = VERSION.matcher(left), rm = VERSION.matcher(right);
        if (!lm.matches() || !rm.matches()) throw new IllegalArgumentException("Invalid version");
        String[] a = (lm.group(2) + (lm.group(3) == null ? "" : "." + lm.group(3))).split("\\.");
        String[] b = (rm.group(2) + (rm.group(3) == null ? "" : "." + rm.group(3))).split("\\.");
        for (int index = 0; index < Math.max(a.length, b.length); index++) {
            int x = index < a.length ? Integer.parseInt(a[index]) : 0;
            int y = index < b.length ? Integer.parseInt(b[index]) : 0;
            if (x != y) return Integer.compare(x, y);
        }
        String aLabel = lm.group(4) != null ? lm.group(4) : lm.group(1);
        String bLabel = rm.group(4) != null ? rm.group(4) : rm.group(1);
        if ((aLabel == null) != (bLabel == null)) return aLabel == null ? 1 : -1;
        if (aLabel != null) {
            int label = aLabel.compareToIgnoreCase(bLabel);
            if (label != 0) return label;
        }
        int aSeq = lm.group(5) == null ? 0 : Integer.parseInt(lm.group(5));
        int bSeq = rm.group(5) == null ? 0 : Integer.parseInt(rm.group(5));
        return Integer.compare(aSeq, bSeq);
    }

    static String assetUrl(String repository, String tag, String name) {
        return "https://github.com/" + repository + "/releases/download/" + tag + "/" + name;
    }

    /** The tag of the newest published release that is newer than {@code current}, or null. */
    static String newest(String repository, String current, List<ReleaseInfo> releases) {
        return newest(repository, current, releases, false);
    }

    static String newest(String repository, String current, List<ReleaseInfo> releases, boolean includePrereleases) {
        if (!validRepository(repository) || !VERSION.matcher(current).matches()) {
            LogDetail.event("net", "release selection: skipped, invalid repository or installed version " + current);
            return null;
        }
        String bestVersion = current;
        String bestTag = null;
        int unpublished = 0, otherTags = 0, notNewer = 0, missingApk = 0, missingSums = 0;
        for (ReleaseInfo release : releases) {
            if (release.draft || (release.prerelease && !includePrereleases)) {
                unpublished++;
                continue;
            }
            String version = versionOfTag(release.tag);
            if (version == null) {
                otherTags++;
                continue;
            }
            if (isPrereleaseVersion(version) && !includePrereleases) {
                unpublished++;
                continue;
            }
            if (compare(version, bestVersion) <= 0) {
                notNewer++;
                continue;
            }
            if (!hasAsset(release, APK, assetUrl(repository, release.tag, APK))) {
                missingApk++;
                LogDetail.event("net", "release selection: " + release.tag + " is newer but has no " + APK + " at its expected address");
                continue;
            }
            if (!hasAsset(release, SUMS, assetUrl(repository, release.tag, SUMS))) {
                missingSums++;
                LogDetail.event("net", "release selection: " + release.tag + " is newer but has no " + SUMS + " at its expected address");
                continue;
            }
            bestVersion = version;
            bestTag = release.tag;
        }
        LogDetail.event("net", "release selection: " + releases.size() + " releases, installed " + current + "; skipped " + unpublished
            + " draft/prerelease, " + otherTags + " other tags, " + notNewer + " not newer, " + missingApk + " without APK, "
            + missingSums + " without checksums -> " + (bestTag == null ? "none" : bestTag));
        return bestTag;
    }

    private static boolean hasAsset(ReleaseInfo release, String name, String expectedUrl) {
        for (Asset asset : release.assets) {
            if (asset.name.equals(name) && asset.url.equals(expectedUrl)) return true;
        }
        return false;
    }

    /** The lower-case SHA-256 listed for {@code name} in a {@code sha256sum}-style manifest, or null. */
    static String expectedHash(String sums, String name) {
        for (String line : sums.split("\\r?\\n")) {
            Matcher match = SUM_LINE.matcher(line);
            if (match.matches() && match.group(2).equals(name)) return match.group(1).toLowerCase(Locale.ROOT);
        }
        return null;
    }

    /** https on a GitHub API/release host only; every redirect hop is checked against this. */
    static boolean isTrustedUrl(String url) {
        try {
            URI uri = new URI(url);
            String host = uri.getHost();
            return "https".equals(uri.getScheme()) && uri.getUserInfo() == null
                && (uri.getPort() == -1 || uri.getPort() == 443)
                && host != null && HOSTS.contains(host.toLowerCase(Locale.ROOT));
        } catch (URISyntaxException exception) {
            return false;
        }
    }
}
