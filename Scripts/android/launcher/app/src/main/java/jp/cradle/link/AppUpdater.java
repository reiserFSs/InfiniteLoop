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
    private static final int MAX_SUMS_BYTES = 1 << 16;
    private static final long MAX_APK_BYTES = 64L << 20;
    private static final int MAX_REDIRECTS = 5;

    private AppUpdater() { }

    /** The tag of a newer release of {@code repository}, or null when the installed version is current. */
    static String check(String repository, String currentVersion) throws IOException, JSONException {
        if (!UpdateChecker.validRepository(repository)) throw new IOException("Invalid update repository");
        String body = new String(read("https://api.github.com/repos/" + repository + "/releases?per_page=30", MAX_LIST_BYTES), StandardCharsets.UTF_8);
        return UpdateChecker.newest(repository, currentVersion, parse(body));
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
    static File download(Context context, String repository, String tag) throws IOException {
        if (!UpdateChecker.validRepository(repository) || UpdateChecker.versionOfTag(tag) == null) throw new IOException("Invalid update release");
        String sums = new String(read(UpdateChecker.assetUrl(repository, tag, UpdateChecker.SUMS), MAX_SUMS_BYTES), StandardCharsets.UTF_8);
        String expected = UpdateChecker.expectedHash(sums, UpdateChecker.APK);
        if (expected == null) throw new IOException("Release has no checksum for " + UpdateChecker.APK);

        File directory = new File(context.getCacheDir(), "update");
        if (!directory.isDirectory() && !directory.mkdirs()) throw new IOException("Cannot create update folder");
        File apk = new File(directory, UpdateChecker.APK);
        try {
            MessageDigest digest = MessageDigest.getInstance("SHA-256");
            HttpURLConnection connection = open(UpdateChecker.assetUrl(repository, tag, UpdateChecker.APK));
            try (InputStream in = connection.getInputStream(); OutputStream out = new FileOutputStream(apk)) {
                byte[] buffer = new byte[16 * 1024];
                long total = 0;
                for (int count; (count = in.read(buffer)) > 0; ) {
                    total += count;
                    if (total > MAX_APK_BYTES) throw new IOException("Update is too large");
                    digest.update(buffer, 0, count);
                    out.write(buffer, 0, count);
                }
            } finally {
                connection.disconnect();
            }
            if (!hex(digest.digest()).equals(expected)) throw new IOException("Checksum mismatch");
            verifyPackage(context, apk);
            return apk;
        } catch (NoSuchAlgorithmException exception) {
            throw new IOException(exception);
        } catch (IOException | RuntimeException exception) {
            apk.delete();
            throw exception;
        }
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
        PackageInstaller installer = context.getPackageManager().getPackageInstaller();
        PackageInstaller.SessionParams params = new PackageInstaller.SessionParams(PackageInstaller.SessionParams.MODE_FULL_INSTALL);
        params.setAppPackageName(context.getPackageName());
        int id = installer.createSession(params);
        try (PackageInstaller.Session session = installer.openSession(id)) {
            try (InputStream in = new FileInputStream(apk); OutputStream out = session.openWrite("base.apk", 0, apk.length())) {
                byte[] buffer = new byte[16 * 1024];
                for (int count; (count = in.read(buffer)) > 0; ) out.write(buffer, 0, count);
                session.fsync(out);
            }
            session.commit(result.getIntentSender());
        } catch (IOException | RuntimeException exception) {
            installer.abandonSession(id);
            throw exception;
        }
    }

    private static byte[] read(String url, int limit) throws IOException {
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
            throw new IOException("HTTP " + code);
        }
        throw new IOException("Too many redirects");
    }

    private static String hex(byte[] bytes) {
        StringBuilder text = new StringBuilder(bytes.length * 2);
        for (byte value : bytes) text.append(String.format(Locale.ROOT, "%02x", value));
        return text.toString();
    }
}
