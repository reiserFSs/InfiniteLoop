package jp.cradle.link;

import android.content.Context;
import android.content.pm.PackageInfo;
import android.content.pm.PackageInstaller;
import android.content.pm.PackageManager;
import java.io.ByteArrayOutputStream;
import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.HttpURLConnection;
import java.net.URL;
import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.security.NoSuchAlgorithmException;
import java.util.ArrayList;
import java.util.List;
import java.util.Locale;
import java.util.function.IntConsumer;
import org.json.JSONArray;
import org.json.JSONException;
import org.json.JSONObject;

/**
 * Checks GitHub Releases for a newer launcher APK, downloads it, verifies it, and hands it to the system installer.
 * All selection and trust rules live in {@link UpdateChecker}; this class only does I/O. Nothing is installed without
 * the system confirmation dialog, and Android refuses an APK signed with a different key than the installed app.
 */
final class AppUpdater {
    private static final int MAX_LIST_BYTES = 1 << 20;
    private static final int RELEASES_PER_PAGE = 30;
    private static final int MAX_RELEASE_PAGES = 5;
    private static final int MAX_SUMS_BYTES = 1 << 16;
    private static final long MAX_APK_BYTES = 64L << 20;
    private static final int MAX_REDIRECTS = 5;
    private static final long MAX_DEPENDENCY_BYTES = 256L << 20;

    private AppUpdater() { }

    /** The tag of a newer release of {@code repository}, or null when the installed version is current. */
    static String check(String repository, String currentVersion) throws IOException, JSONException {
        if (!UpdateChecker.validRepository(repository)) throw new IOException("Invalid update repository");
        List<UpdateChecker.ReleaseInfo> releases = new ArrayList<>();
        for (int page = 1; page <= MAX_RELEASE_PAGES; page++) {
            String url = "https://api.github.com/repos/" + repository + "/releases?per_page=" + RELEASES_PER_PAGE + "&page=" + page;
            List<UpdateChecker.ReleaseInfo> found = parse(new String(read(url, MAX_LIST_BYTES), StandardCharsets.UTF_8));
            releases.addAll(found);
            if (found.size() < RELEASES_PER_PAGE) break;
        }
        return UpdateChecker.newest(repository, currentVersion, releases);
    }

    static UpdateChecker.ServerBuild checkServer(String repository) throws IOException, JSONException {
        if (!UpdateChecker.validRepository(repository)) throw new IOException("Invalid update repository");
        String url = UpdateChecker.assetUrl(repository, UpdateChecker.SERVER_TAG, "android-server.json");
        byte[] data;
        try {
            data = read(url, 4096);
        } catch (Retry.HttpStatus error) {
            if (error.code == HttpURLConnection.HTTP_NOT_FOUND) return null;
            throw error;
        }
        JSONObject manifest = new JSONObject(new String(data, StandardCharsets.UTF_8));
        UpdateChecker.ServerBuild build = UpdateChecker.ServerBuild.from(manifest.getString("commit"), manifest.getString("sha256"));
        if (build == null) throw new IOException("Invalid Android server manifest");
        return build;
    }

    private static List<UpdateChecker.ReleaseInfo> parse(String json) throws JSONException {
        JSONArray array = new JSONArray(json);
        List<UpdateChecker.ReleaseInfo> releases = new ArrayList<>();
        for (int index = 0; index < array.length(); index++) {
            JSONObject release = array.getJSONObject(index);
            List<UpdateChecker.Asset> assets = new ArrayList<>();
            JSONArray listed = release.optJSONArray("assets");
            for (int asset = 0; listed != null && asset < listed.length(); asset++) {
                JSONObject entry = listed.getJSONObject(asset);
                assets.add(new UpdateChecker.Asset(entry.getString("name"), entry.getString("browser_download_url")));
            }
            releases.add(new UpdateChecker.ReleaseInfo(release.getString("tag_name"),
                release.optBoolean("draft"), release.optBoolean("prerelease"), assets));
        }
        return releases;
    }

    /** Downloads the APK of {@code tag} into the app's cache and verifies its hash, package id and version. */
    interface Progress {
        void update(long done, long total);
    }

    static File download(Context context, String repository, String tag, Progress progress) throws IOException {
        if (!UpdateChecker.validRepository(repository) || UpdateChecker.versionOfTag(tag) == null) throw new IOException("Invalid update release");
        String sums = new String(read(UpdateChecker.assetUrl(repository, tag, UpdateChecker.SUMS), MAX_SUMS_BYTES), StandardCharsets.UTF_8);
        String expected = UpdateChecker.expectedHash(sums, UpdateChecker.APK);
        if (expected == null) throw new IOException("Release has no checksum for " + UpdateChecker.APK);

        File directory = new File(context.getCacheDir(), "update");
        if (!directory.isDirectory() && !directory.mkdirs()) throw new IOException("Cannot create update folder");
        File apk = new File(directory, UpdateChecker.APK);
        try {
            String url = UpdateChecker.assetUrl(repository, tag, UpdateChecker.APK);
            String actual = Retry.run(3, 2_000, () -> fetch(url, apk, MAX_APK_BYTES, "Update is too large", 64 << 10, progress));
            if (!actual.equals(expected)) throw new IOException("Checksum mismatch");
            verifyPackage(context, apk);
            return apk;
        } catch (IOException | RuntimeException exception) {
            apk.delete();
            throw exception;
        }
    }

    /**
     * Downloads the latest published APK of a dependency (Termux, Shizuku) from its own GitHub repository.
     * Guards: fixed repository and asset name, trusted hosts only, the release's published SHA-256 when it has one
     * (Termux does, Shizuku does not), the APK's package id, and the system installer's confirmation.
     */
    static File downloadDependency(Context context, Dependencies.Kind kind, Progress progress) throws IOException {
        List<UpdateChecker.ReleaseInfo> releases;
        try {
            releases = new ArrayList<>();
            for (int page = 1; page <= MAX_RELEASE_PAGES; page++) {
                String url = "https://api.github.com/repos/" + kind.repository + "/releases?per_page=" + RELEASES_PER_PAGE + "&page=" + page;
                List<UpdateChecker.ReleaseInfo> found = parse(new String(read(url, MAX_LIST_BYTES), StandardCharsets.UTF_8));
                releases.addAll(found);
                if (found.size() < RELEASES_PER_PAGE) break;
                if (Dependencies.pick(kind, releases) != null) break;
            }
        } catch (JSONException exception) {
            throw new IOException(exception);
        }
        Dependencies.Download choice = Dependencies.pick(kind, releases);
        if (choice == null) throw new IOException("No download found for " + kind.title);
        UpdateChecker.Asset asset = choice.apk;
        String expected = null;
        if (choice.checksum != null) {
            String sums = new String(read(choice.checksum.url, MAX_SUMS_BYTES), StandardCharsets.UTF_8);
            expected = UpdateChecker.expectedHash(sums, asset.name);
            if (expected == null) throw new IOException(kind.title + " release has no checksum for its APK");
        }

        File directory = new File(context.getCacheDir(), "update");
        if (!directory.isDirectory() && !directory.mkdirs()) throw new IOException("Cannot create update folder");
        File apk = new File(directory, kind.name().toLowerCase(Locale.ROOT) + ".apk");
        String actual;
        try {
            actual = Retry.run(3, 2_000, () -> fetch(asset.url, apk, MAX_DEPENDENCY_BYTES, "Download is too large", 128 << 10, progress));
        } catch (IOException | RuntimeException exception) {
            apk.delete();
            throw exception;
        }
        if (expected != null && !actual.equals(expected)) {
            apk.delete();
            throw new IOException("Checksum mismatch");
        }
        PackageInfo archive = context.getPackageManager().getPackageArchiveInfo(apk.getPath(), 0);
        if (archive == null || !kind.packageName.equals(archive.packageName)) {
            apk.delete();
            throw new IOException("Download is not " + kind.title);
        }
        return apk;
    }

    /** The APK must be this app, and newer than what is installed. */
    private static void verifyPackage(Context context, File apk) throws IOException {
        PackageManager packages = context.getPackageManager();
        PackageInfo archive = packages.getPackageArchiveInfo(apk.getPath(), 0);
        if (archive == null || !context.getPackageName().equals(archive.packageName)) throw new IOException("Update is not this app");
        try {
            if (archive.getLongVersionCode() <= packages.getPackageInfo(context.getPackageName(), 0).getLongVersionCode()) {
                throw new IOException("Update is not newer");
            }
        } catch (PackageManager.NameNotFoundException exception) {
            throw new IOException(exception);
        }
    }

    /** Streams the APK into a package-installer session; the system then asks the user to confirm. */
    static void install(Context context, File apk, android.app.PendingIntent result) throws IOException {
        install(context, apk, context.getPackageName(), result);
    }

    static void recoverInstallSession(int id, boolean sealed, IntConsumer abandon) throws IOException {
        if (sealed) throw new IOException("An installation is already pending");
        abandon.accept(id);
    }

    static synchronized void install(Context context, File apk, String packageName, android.app.PendingIntent result) throws IOException {
        PackageInstaller installer = context.getPackageManager().getPackageInstaller();
        for (PackageInstaller.SessionInfo previous : installer.getMySessions()) {
            recoverInstallSession(previous.getSessionId(), previous.isSealed(), installer::abandonSession);
        }
        PackageInstaller.SessionParams params = new PackageInstaller.SessionParams(PackageInstaller.SessionParams.MODE_FULL_INSTALL);
        params.setAppPackageName(packageName);
        int id = installer.createSession(params);
        try (PackageInstaller.Session session = installer.openSession(id)) {
            try (InputStream in = new FileInputStream(apk); OutputStream out = session.openWrite("base.apk", 0, apk.length())) {
                byte[] buffer = new byte[16 * 1024];
                for (int count; (count = in.read(buffer)) > 0; ) out.write(buffer, 0, count);
                session.fsync(out);
            }
            if (!InstallResultReceiver.recordSession(context, id)) throw new IOException("Cannot save installation state");
            session.commit(result.getIntentSender());
        } catch (IOException | RuntimeException exception) {
            installer.abandonSession(id);
            InstallResultReceiver.clearSession(context, id);
            throw exception;
        }
    }

    /** Downloads {@code url} into {@code target} from the start and returns the SHA-256 of what was written. */
    private static String fetch(String url, File target, long limit, String tooLarge, int step, Progress progress) throws IOException {
        MessageDigest digest;
        try {
            digest = MessageDigest.getInstance("SHA-256");
        } catch (NoSuchAlgorithmException exception) {
            throw new IOException(exception);
        }
        HttpURLConnection connection = open(url);
        try (InputStream in = connection.getInputStream(); OutputStream out = new FileOutputStream(target)) {
            byte[] buffer = new byte[32 * 1024];
            long total = 0;
            long reported = 0;
            long length = connection.getContentLengthLong();
            for (int count; (count = in.read(buffer)) > 0; ) {
                total += count;
                if (total > limit) throw new IOException(tooLarge);
                digest.update(buffer, 0, count);
                out.write(buffer, 0, count);
                if (total - reported >= step) {
                    reported = total;
                    progress.update(total, length);
                }
            }
        } finally {
            connection.disconnect();
        }
        return hex(digest.digest());
    }

    private static byte[] read(String url, int limit) throws IOException {
        return Retry.run(3, 1_500, () -> readOnce(url, limit));
    }

    private static byte[] readOnce(String url, int limit) throws IOException {
        HttpURLConnection connection = open(url);
        try (InputStream in = connection.getInputStream()) {
            ByteArrayOutputStream out = new ByteArrayOutputStream();
            byte[] buffer = new byte[8 * 1024];
            for (int count; (count = in.read(buffer)) > 0; ) {
                if (out.size() + count > limit) throw new IOException("Response is too large");
                out.write(buffer, 0, count);
            }
            return out.toByteArray();
        } finally {
            connection.disconnect();
        }
    }

    /** GET with redirects followed by hand, so every hop is checked against the trusted GitHub hosts. */
    private static HttpURLConnection open(String url) throws IOException {
        for (int hop = 0; hop <= MAX_REDIRECTS; hop++) {
            if (!UpdateChecker.isTrustedUrl(url)) throw new IOException("Untrusted update URL");
            HttpURLConnection connection = (HttpURLConnection) new URL(url).openConnection();
            connection.setInstanceFollowRedirects(false);
            connection.setConnectTimeout(8_000);
            connection.setReadTimeout(15_000);
            connection.setRequestProperty("Accept", "application/vnd.github+json, application/octet-stream");
            connection.setRequestProperty("User-Agent", "InfiniteLoopLauncher");
            int code = connection.getResponseCode();
            if (code == HttpURLConnection.HTTP_OK) return connection;
            String location = connection.getHeaderField("Location");
            connection.disconnect();
            if (code >= 301 && code <= 308 && code != 304 && location != null) {
                url = new URL(new URL(url), location).toString();
                continue;
            }
            throw new Retry.HttpStatus(code);
        }
        throw new IOException("Too many redirects");
    }

    private static String hex(byte[] bytes) {
        StringBuilder text = new StringBuilder(bytes.length * 2);
        for (byte value : bytes) text.append(String.format(Locale.ROOT, "%02x", value));
        return text.toString();
    }
}
