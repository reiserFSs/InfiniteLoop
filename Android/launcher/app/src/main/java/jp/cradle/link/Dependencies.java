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
    }

    private Dependencies() { }

    /**
     * After a repeated download failure, the direct link to the one APK the launcher would have installed, offered for the
     * browser beside the retry; null otherwise. Never the release page: it lists builds for every kind of phone. Null too
     * when the phone is full (the browser would fail the same way) or no APK was ever picked (the release list never
     * loaded, so there is no link to give).
     */
    static String manualDownload(Kind kind, int failures, boolean noSpace, String pickedUrl) {
        if (failures < 2 || noSpace || pickedUrl == null) return null;
        String prefix = "https://github.com/" + kind.repository + "/releases/download/";
        if (!pickedUrl.startsWith(prefix) || !UpdateChecker.isTrustedUrl(pickedUrl)) return null;
        String name = pickedUrl.substring(pickedUrl.lastIndexOf('/') + 1);
        return kind.asset.matcher(name).matches() ? pickedUrl : null;
    }

    static String deviceIssue(String[] supportedAbis, long availableBytes, Kind kind) {
        String issue = null;
        if (kind == Kind.TERMUX && !arm64(supportedAbis))
            issue = "Termux requires an ARM64 (arm64-v8a) device. This phone's supported ABIs: " + String.join(", ", supportedAbis);
        else if (availableBytes < MINIMUM_FREE_BYTES) {
            issue = String.format(Locale.ROOT, "At least 512 MB of free storage is required before downloading %s; available: %d MB.",
                kind.title, availableBytes / (1 << 20));
        }
        LogDetail.event("net", "dependency preflight: " + kind.title + ", ABIs " + String.join(",", supportedAbis) + ", available "
            + LogDetail.bytes(availableBytes) + " (minimum " + LogDetail.bytes(MINIMUM_FREE_BYTES) + ") -> " + (issue == null ? "ok" : issue));
        return issue;
    }

    /**
     * The server runs only on 64-bit ARM. A Termux the user installed by hand can still be there on another phone, and
     * the server install would download first and only then fail; this is known before anything is downloaded.
     */
    static String serverIssue(String[] supportedAbis) {
        String issue = arm64(supportedAbis) ? null
            : "Install requires an ARM64 (arm64-v8a) device. This phone's supported ABIs: " + String.join(", ", supportedAbis);
        LogDetail.changed("state", "server-abi", String.join(",", supportedAbis),
            "server preflight: ABIs " + String.join(",", supportedAbis) + " -> " + (issue == null ? "ok" : "unsupported"));
        return issue;
    }

    private static boolean arm64(String[] supportedAbis) {
        for (String abi : supportedAbis) if ("arm64-v8a".equalsIgnoreCase(abi)) return true;
        return false;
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
        int unpublished = 0, withoutApk = 0, withoutChecksum = 0;
        for (UpdateChecker.ReleaseInfo release : releases) {
            if (release.draft || release.prerelease) {
                unpublished++;
                continue;
            }
            UpdateChecker.Asset apk = find(release, kind.asset, prefix);
            if (apk == null) {
                withoutApk++;
                continue;
            }
            if (kind.checksum == null) return picked(kind, release, apk, null, unpublished, withoutApk, withoutChecksum);
            UpdateChecker.Asset checksum = find(release, kind.checksum, prefix);
            if (checksum != null) return picked(kind, release, apk, checksum, unpublished, withoutApk, withoutChecksum);
            withoutChecksum++;
        }
        return null;
    }

    private static Download picked(Kind kind, UpdateChecker.ReleaseInfo release, UpdateChecker.Asset apk, UpdateChecker.Asset checksum,
                                   int unpublished, int withoutApk, int withoutChecksum) {
        LogDetail.event("net", "dependency release: " + kind.title + " " + release.tag + " (" + release.assets.size() + " assets) -> "
            + apk.name + (checksum == null ? "" : " + " + checksum.name) + "; skipped " + unpublished + " draft/prerelease, "
            + withoutApk + " without a matching APK, " + withoutChecksum + " without a checksum file");
        return new Download(apk, checksum);
    }

    private static UpdateChecker.Asset find(UpdateChecker.ReleaseInfo release, Pattern name, String prefix) {
        for (UpdateChecker.Asset asset : release.assets) {
            if (name.matcher(asset.name).matches() && asset.url.startsWith(prefix) && UpdateChecker.isTrustedUrl(asset.url)) return asset;
        }
        return null;
    }
}
