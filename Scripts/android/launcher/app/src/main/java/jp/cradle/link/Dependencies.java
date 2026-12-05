package jp.cradle.link;

import java.util.List;
import java.util.Locale;
import java.util.regex.Pattern;

/**
 * The other apps the launcher needs, and how to pick their APK from a GitHub release. Repositories and asset
 * names are fixed here (not a setting) so a release can only offer the app it is meant for; the package id of
 * whatever is downloaded is checked again before installing.
 */
final class Dependencies {
    private static final long MINIMUM_FREE_BYTES = 512L << 20;
    enum Kind {
        /** Runs the server. Only the arm64 GitHub build: the launcher itself needs an ARM64 phone. */
        // The stable release publishes "<sha256>  <apk name>" lines in termux-app_<tag>+github-debug_sha256sums. Pre-releases
        // add apt-android-5 (Android 5/6) and apt-android-7 variants; this launcher needs Android 10+, so never apt-android-5.
        TERMUX("Termux", "com.termux", "termux/termux-app",
            Pattern.compile("(?!.*apt-android-5)termux-app_v[0-9A-Za-z._+-]+github-debug_arm64-v8a\\.apk"),
            Pattern.compile("termux-app_v[0-9A-Za-z._+-]+github-debug_sha256sums")),
        /** Lets Mod commands run with shell rights; only needed for client mods. */
        // Its releases publish no checksum file, so the APK is only checked for its package id.
        SHIZUKU("Shizuku", "moe.shizuku.privileged.api", "RikkaApps/Shizuku",
            Pattern.compile("shizuku-v[0-9A-Za-z._-]+-release\\.apk"), null);

        final String title;
        final String packageName;
        final String repository;
        final Pattern asset;
        /** Name of the release's checksum file, or null when it publishes none. */
        final Pattern checksum;

        Kind(String title, String packageName, String repository, Pattern asset, Pattern checksum) {
            this.title = title;
            this.packageName = packageName;
            this.repository = repository;
            this.asset = asset;
            this.checksum = checksum;
        }

        /** The page to fall back to when an automatic download is not possible. */
        String releasesPage() {
            return "https://github.com/" + repository + "/releases/latest";
        }
    }

    private Dependencies() { }

    static String deviceIssue(String[] supportedAbis, long availableBytes, Kind kind) {
        if (kind == Kind.TERMUX) {
            boolean arm64 = false;
            for (String abi : supportedAbis) if ("arm64-v8a".equalsIgnoreCase(abi)) arm64 = true;
            if (!arm64) return "Termux requires an ARM64 (arm64-v8a) device. This phone's supported ABIs: " + String.join(", ", supportedAbis);
        }
        if (availableBytes < MINIMUM_FREE_BYTES) {
            return String.format(Locale.ROOT, "At least 512 MB of free storage is required before downloading %s; available: %d MB.",
                kind.title, availableBytes / (1 << 20));
        }
        return null;
    }

    static final class Download {
        final UpdateChecker.Asset apk;
        /** From the same release as {@link #apk}; null only for a kind that publishes no checksums. */
        final UpdateChecker.Asset checksum;

        Download(UpdateChecker.Asset apk, UpdateChecker.Asset checksum) {
            this.apk = apk;
            this.checksum = checksum;
        }
    }

    /**
     * The first published release that has the dependency's APK (and its checksum file, when the kind has one), both
     * served from the dependency's own repository; null if none.
     */
    static Download pick(Kind kind, List<UpdateChecker.ReleaseInfo> releases) {
        String prefix = "https://github.com/" + kind.repository + "/releases/download/";
        for (UpdateChecker.ReleaseInfo release : releases) {
            if (release.draft || release.prerelease) continue;
            UpdateChecker.Asset apk = find(release, kind.asset, prefix);
            if (apk == null) continue;
            if (kind.checksum == null) return new Download(apk, null);
            UpdateChecker.Asset checksum = find(release, kind.checksum, prefix);
            if (checksum != null) return new Download(apk, checksum);
        }
        return null;
    }

    private static UpdateChecker.Asset find(UpdateChecker.ReleaseInfo release, Pattern name, String prefix) {
        for (UpdateChecker.Asset asset : release.assets) {
            if (name.matcher(asset.name).matches() && asset.url.startsWith(prefix) && UpdateChecker.isTrustedUrl(asset.url)) return asset;
        }
        return null;
    }
}
