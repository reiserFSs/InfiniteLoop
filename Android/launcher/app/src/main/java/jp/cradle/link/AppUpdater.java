package jp.cradle.link;

import android.content.Context;
import android.content.SharedPreferences;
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
import java.util.concurrent.ExecutionException;
import java.util.concurrent.FutureTask;
import java.util.concurrent.atomic.AtomicInteger;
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
    private static final int MAX_LIST_BYTES = 4 << 20;
    private static final int RELEASES_PER_PAGE = 30;
    /** GitHub's largest page: the launcher's own release list fits in one request instead of two or more. */
    private static final int APP_RELEASES_PER_PAGE = 100;
    private static final int MAX_RELEASE_PAGES = 5;
    private static final int MAX_SUMS_BYTES = 1 << 16;
    private static final long MAX_APK_BYTES = 64L << 20;
    private static final int MAX_REDIRECTS = 5;
    private static final long MAX_DEPENDENCY_BYTES = 256L << 20;

    private static final AtomicInteger liveGameSession = new AtomicInteger(-1);
    /** Files a download is writing in this process; a second download of the same file must not delete it. */
    private static final java.util.Set<String> writing = java.util.concurrent.ConcurrentHashMap.newKeySet();

    private AppUpdater() { }

    /** The tag of a newer release of {@code repository}, or null when the installed version is current. */
    static String check(String repository, String currentVersion, boolean includePrereleases) throws IOException, JSONException {
        if (!UpdateChecker.validRepository(repository)) {
            LogDetail.event("net", "app update check: invalid repository setting (" + (repository == null ? "null" : repository.length() + " chars") + ")");
            throw new IOException("Invalid update repository");
        }
        long started = LogDetail.now();
        LogDetail.event("net", "app update check: repository " + repository + ", installed version " + currentVersion);
        List<UpdateChecker.ReleaseInfo> releases = new ArrayList<>();
        int pages = 0;
        for (int page = 1; page <= MAX_RELEASE_PAGES; page++) {
            String url = "https://api.github.com/repos/" + repository + "/releases?per_page=" + APP_RELEASES_PER_PAGE + "&page=" + page;
            List<UpdateChecker.ReleaseInfo> found = parse(new String(read(url, MAX_LIST_BYTES), StandardCharsets.UTF_8));
            pages = page;
            releases.addAll(found);
            if (found.size() < APP_RELEASES_PER_PAGE) break;
        }
        String newest = UpdateChecker.newest(repository, currentVersion, releases, includePrereleases);
        LogDetail.event("net", "app update check: " + releases.size() + " releases on " + pages + " page(s) in "
            + (LogDetail.now() - started) + " ms -> " + (newest == null ? "no newer release" : "newer release " + newest));
        return newest;
    }

    static UpdateChecker.ServerBuild checkServer(String repository) throws IOException, JSONException {
        if (!UpdateChecker.validRepository(repository)) throw new IOException("Invalid update repository");
        String url = UpdateChecker.assetUrl(repository, UpdateChecker.SERVER_TAG, "android-server.json");
        byte[] data;
        try {
            data = read(url, 4096);
        } catch (Retry.HttpStatus error) {
            if (error.code == HttpURLConnection.HTTP_NOT_FOUND) {
                LogDetail.event("net", "server build check: " + repository + " publishes no android-server.json (404)");
                return null;
            }
            throw error;
        }
        JSONObject manifest = new JSONObject(new String(data, StandardCharsets.UTF_8));
        UpdateChecker.ServerBuild build = UpdateChecker.ServerBuild.from(manifest.getString("commit"), manifest.getString("sha256"));
        if (build == null) {
            LogDetail.event("net", "server build check: manifest of " + data.length + " bytes has a malformed commit or sha256");
            throw new IOException("Invalid Android server manifest");
        }
        LogDetail.event("net", "server build check: published commit " + LogDetail.prefix(build.commit) + ", archive sha256 " + LogDetail.prefix(build.sha256));
        return build;
    }

    static String fetchReleaseNotes(String repository, String version) throws IOException, JSONException {
        if (!UpdateChecker.validRepository(repository)
                || UpdateChecker.versionOfTag(UpdateChecker.TAG_PREFIX + version) == null) return null;
        String url = "https://api.github.com/repos/" + repository + "/releases/tags/" + UpdateChecker.TAG_PREFIX + version;
        byte[] data;
        try {
            data = read(url, MAX_SUMS_BYTES);
        } catch (Retry.HttpStatus error) {
            if (error.code == HttpURLConnection.HTTP_NOT_FOUND) return null;
            throw error;
        }
        JSONObject release = new JSONObject(new String(data, StandardCharsets.UTF_8));
        return WhatsNew.formatNotes(release.optString("body", ""), version);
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
        if (!UpdateChecker.validRepository(repository) || UpdateChecker.versionOfTag(tag) == null) {
            LogDetail.event("net", "app update download refused: invalid repository or tag " + tag);
            throw new IOException("Invalid update release");
        }
        long started = LogDetail.now();
        File directory = new File(context.getCacheDir(), "update");
        if (!directory.isDirectory() && !directory.mkdirs()) {
            LogDetail.event("net", "app update download: cannot create " + directory);
            throw new IOException("Cannot create update folder");
        }
        File apk = new File(directory, UpdateChecker.APK);
        LogDetail.event("net", "app update download: " + repository + " " + tag + " into " + apk + " (cached file "
            + (apk.exists() ? LogDetail.bytes(apk.length()) : "absent") + ", folder usable " + LogDetail.bytes(directory.getUsableSpace()) + ")");
        try {
            claim(apk);
        } catch (IOException busy) {
            LogDetail.event("net", "app update download refused: " + apk.getName() + " is already being written in this process");
            throw busy;
        }
        try {
            // The checksum list downloads beside the APK; nothing is trusted until the two are compared below.
            String sumsUrl = UpdateChecker.assetUrl(repository, tag, UpdateChecker.SUMS);
            FutureTask<byte[]> sums = new FutureTask<>(() -> read(sumsUrl, MAX_SUMS_BYTES));
            new Thread(sums, "update-checksums").start();
            boolean transferred = false;
            boolean checksumRead = false;
            String url = UpdateChecker.assetUrl(repository, tag, UpdateChecker.APK);
            try {
                String actual = downloadTo(url, apk, MAX_APK_BYTES, "Update is too large", 64 << 10, progress);
                transferred = true;
                byte[] list = await(sums);
                checksumRead = true;
                String expected = UpdateChecker.expectedHash(new String(list, StandardCharsets.UTF_8), UpdateChecker.APK);
                LogDetail.event("net", "app update checksum: " + UpdateChecker.APK + " size " + LogDetail.bytes(apk.length())
                    + ", expected " + (expected == null ? "none listed" : LogDetail.prefix(expected)) + ", actual " + LogDetail.prefix(actual)
                    + " -> " + (expected == null ? "NO CHECKSUM" : actual.equals(expected) ? "match" : "MISMATCH"));
                if (expected == null) throw new IOException("Release has no checksum for " + UpdateChecker.APK);
                if (!actual.equals(expected)) throw new IOException("Checksum mismatch");
                verifyPackage(context, apk);
                DownloadResume.clear(apk);
                LogDetail.event("net", "app update download: " + tag + " ready, " + LogDetail.bytes(apk.length()) + " in "
                    + (LogDetail.now() - started) + " ms");
                return apk;
            } catch (IOException | RuntimeException exception) {
                sums.cancel(true);
                // A cut-off transfer keeps its bytes for the next tap, and so does a whole file whose checksum list did not
                // arrive (it is checked on that tap); a file that failed its checks starts over.
                boolean kept = (DownloadResume.keepPartial(transferred, exception)
                    || DownloadResume.keepFinished(transferred, checksumRead, exception) && keepFinished(apk, url)) && apk.exists();
                boolean deleted = !kept && DownloadResume.discard(apk);
                LogDetail.event("net", "app update download failed after " + (LogDetail.now() - started) + " ms (partial file "
                    + DownloadResume.describe(kept, deleted) + "): " + LogDetail.throwable(exception));
                throw exception;
            }
        } finally {
            release(apk);
        }
    }

    private static byte[] await(FutureTask<byte[]> task) throws IOException {
        try {
            return task.get();
        } catch (InterruptedException exception) {
            Thread.currentThread().interrupt();
            throw new java.io.InterruptedIOException("Interrupted");
        } catch (ExecutionException exception) {
            Throwable cause = exception.getCause();
            if (cause instanceof IOException) throw (IOException) cause;
            if (cause instanceof RuntimeException) throw (RuntimeException) cause;
            throw new IOException(cause);
        }
    }

    /**
     * Downloads the latest published APK of a dependency (Termux, Shizuku) from its own GitHub repository.
     * Guards: fixed repository and asset name, trusted hosts only, the release's published SHA-256 when it has one
     * (Termux does, Shizuku does not), the APK's package id, and the system installer's confirmation.
     */
    /** Preferences holding, per dependency kind, the URL of the APK last picked from its releases. */
    static final String DEPENDENCY_PICKS = "dependency-picks";

    static File downloadDependency(Context context, Dependencies.Kind kind, Progress progress) throws IOException {
        long started = LogDetail.now();
        LogDetail.event("net", "dependency download: " + kind.title + " (" + kind.packageName + ") from " + kind.repository);
        List<UpdateChecker.ReleaseInfo> releases;
        int pages = 0;
        try {
            releases = new ArrayList<>();
            for (int page = 1; page <= MAX_RELEASE_PAGES; page++) {
                String url = "https://api.github.com/repos/" + kind.repository + "/releases?per_page=" + RELEASES_PER_PAGE + "&page=" + page;
                List<UpdateChecker.ReleaseInfo> found = parse(new String(read(url, MAX_LIST_BYTES), StandardCharsets.UTF_8));
                pages = page;
                releases.addAll(found);
                if (found.size() < RELEASES_PER_PAGE) break;
                if (Dependencies.pick(kind, releases) != null) break;
            }
        } catch (JSONException exception) {
            LogDetail.event("net", "dependency download: " + kind.title + " release list is not valid JSON: " + LogDetail.brief(exception));
            throw new IOException(exception);
        }
        Dependencies.Download choice = Dependencies.pick(kind, releases);
        LogDetail.event("net", "dependency download: " + kind.title + " scanned " + releases.size() + " releases on " + pages
            + " page(s) -> " + (choice == null ? "no usable APK" : choice.apk.name + ", checksum file "
                + (choice.checksum == null ? "none published" : choice.checksum.name)));
        if (choice == null) throw new IOException("No download found for " + kind.title);
        UpdateChecker.Asset asset = choice.apk;
        // Kept for the browser link a repeated failure offers (Dependencies.manualDownload).
        context.getSharedPreferences(DEPENDENCY_PICKS, Context.MODE_PRIVATE).edit().putString(kind.name(), asset.url).apply();
        // A published checksum list downloads beside the APK and is compared before the APK is used.
        FutureTask<byte[]> sums = null;
        if (choice.checksum != null) {
            String sumsUrl = choice.checksum.url;
            sums = new FutureTask<>(() -> read(sumsUrl, MAX_SUMS_BYTES));
            new Thread(sums, "dependency-checksums").start();
        }

        File directory = new File(context.getCacheDir(), "update");
        if (!directory.isDirectory() && !directory.mkdirs()) throw new IOException("Cannot create update folder");
        File apk = new File(directory, kind.name().toLowerCase(Locale.ROOT) + ".apk");
        LogDetail.event("net", "dependency download: " + kind.title + " into " + apk + " (cached file "
            + (apk.exists() ? LogDetail.bytes(apk.length()) : "absent") + ", folder usable " + LogDetail.bytes(directory.getUsableSpace()) + ")");
        try {
            claim(apk);
        } catch (IOException busy) {
            LogDetail.event("net", "dependency download refused: " + apk.getName() + " is already being written in this process");
            throw busy;
        }
        try {
            String actual;
            String expected = null;
            boolean transferred = false;
            boolean checksumRead = false;
            try {
                actual = downloadTo(asset.url, apk, MAX_DEPENDENCY_BYTES, "Download is too large", 128 << 10, progress);
                transferred = true;
                if (sums != null) {
                    byte[] list = await(sums);
                    checksumRead = true;
                    expected = UpdateChecker.expectedHash(new String(list, StandardCharsets.UTF_8), asset.name);
                    if (expected == null) {
                        LogDetail.event("net", "dependency checksum: " + asset.name + " is not listed in " + choice.checksum.name);
                        throw new IOException(kind.title + " release has no checksum for its APK");
                    }
                }
            } catch (IOException | RuntimeException exception) {
                if (sums != null) sums.cancel(true);
                boolean kept = (DownloadResume.keepPartial(transferred, exception)
                    || DownloadResume.keepFinished(transferred, checksumRead, exception) && keepFinished(apk, asset.url)) && apk.exists();
                boolean deleted = !kept && DownloadResume.discard(apk);
                LogDetail.event("net", "dependency download of " + kind.title + " failed after " + (LogDetail.now() - started)
                    + " ms (partial file " + DownloadResume.describe(kept, deleted) + "): " + LogDetail.throwable(exception));
                throw exception;
            }
            LogDetail.event("net", "dependency checksum: " + asset.name + " size " + LogDetail.bytes(apk.length()) + ", expected "
                + (expected == null ? "none (release publishes no checksums)" : LogDetail.prefix(expected)) + ", actual "
                + LogDetail.prefix(actual) + " -> " + (expected == null ? "not checked" : actual.equals(expected) ? "match" : "MISMATCH"));
            if (expected != null && !actual.equals(expected)) {
                DownloadResume.discard(apk);
                throw new IOException("Checksum mismatch");
            }
            PackageInfo archive = context.getPackageManager().getPackageArchiveInfo(apk.getPath(), 0);
            LogDetail.event("net", "dependency package check: archive "
                + (archive == null ? "unreadable" : archive.packageName + " version " + archive.versionName + " (" + archive.getLongVersionCode() + ")")
                + ", expected " + kind.packageName);
            if (archive == null || !kind.packageName.equals(archive.packageName)) {
                DownloadResume.discard(apk);
                throw new IOException("Download is not " + kind.title);
            }
            DownloadResume.clear(apk);
            LogDetail.event("net", "dependency download: " + kind.title + " ready, " + LogDetail.bytes(apk.length()) + " in "
                + (LogDetail.now() - started) + " ms");
            return apk;
        } finally {
            release(apk);
        }
    }

    /** The APK must be this app, and newer than what is installed. */
    private static void verifyPackage(Context context, File apk) throws IOException {
        PackageManager packages = context.getPackageManager();
        PackageInfo archive = packages.getPackageArchiveInfo(apk.getPath(), 0);
        if (archive == null || !context.getPackageName().equals(archive.packageName)) {
            LogDetail.event("net", "app update package check: archive " + (archive == null ? "unreadable" : "is " + archive.packageName)
                + ", expected " + context.getPackageName());
            throw new IOException("Update is not this app");
        }
        try {
            long installed = packages.getPackageInfo(context.getPackageName(), 0).getLongVersionCode();
            LogDetail.event("net", "app update package check: archive version " + archive.versionName + " (" + archive.getLongVersionCode()
                + "), installed version code " + installed + " -> " + (archive.getLongVersionCode() > installed ? "newer" : "NOT NEWER"));
            if (archive.getLongVersionCode() <= installed) {
                throw new IOException("Update is not newer");
            }
        } catch (PackageManager.NameNotFoundException exception) {
            LogDetail.event("net", "app update package check: installed package not found: " + LogDetail.brief(exception));
            throw new IOException(exception);
        }
    }

    /** Streams the APK into a package-installer session; the system then asks the user to confirm. */
    static void install(Context context, File apk, android.app.PendingIntent result) throws IOException {
        install(context, apk, context.getPackageName(), result);
    }

    static void releaseGameSession(int id) {
        boolean released = liveGameSession.compareAndSet(id, -1);
        LogDetail.event("install", "game install session " + id + (released ? " released" : " not released (live session is " + liveGameSession.get() + ")"));
    }

    private static final java.util.concurrent.atomic.AtomicBoolean sessionsSwept = new java.util.concurrent.atomic.AtomicBoolean();

    /**
     * Once per process, gives back the space of install sessions an earlier process left half written or prepared but never
     * offered (the launcher was closed or killed meanwhile). A game APK copy is gigabytes, and Android only drops such
     * sessions itself after days. Kept: a session sent to the installer, one an APK replacement holds across the uninstall
     * of the old game, and one still being written in this process.
     */
    static synchronized void sweepOrphanSessions(Context context) {
        if (!sessionsSwept.compareAndSet(false, true)) return;
        try {
            PackageInstaller installer = context.getPackageManager().getPackageInstaller();
            SharedPreferences official = context.getSharedPreferences("official-apk", Context.MODE_PRIVATE);
            int saved = official.getInt("session", -1);
            List<PackageInstaller.SessionInfo> sessions = installer.getMySessions();
            int abandoned = 0;
            int kept = 0;
            for (PackageInstaller.SessionInfo info : sessions) {
                boolean orphan = orphanSession(info.getSessionId(), info.isSealed(), liveGameSession.get(), saved);
                String described = "install session sweep: session " + info.getSessionId() + " package " + info.getAppPackageName()
                    + " sealed=" + info.isSealed() + " active=" + info.isActive() + " progress=" + Math.round(info.getProgress() * 100) + "%"
                    + " size=" + LogDetail.bytes(info.getSize());
                if (!orphan) {
                    kept++;
                    LogDetail.event("install", described + " kept (" + (info.isSealed() ? "sent to the installer"
                        : info.getSessionId() == saved ? "held by the game APK replacement" : "written in this process") + ")");
                    continue;
                }
                try {
                    installer.abandonSession(info.getSessionId());
                    abandoned++;
                    LogDetail.event("install", described + " abandoned (orphan)");
                } catch (SecurityException | IllegalStateException ignored) {
                    LogDetail.event("install", described + " could not be abandoned: " + LogDetail.brief(ignored));
                }
            }
            LogDetail.event("install", "install session sweep: " + sessions.size() + " session(s), " + abandoned + " abandoned, " + kept
                + " kept (live game session " + liveGameSession.get() + ", saved game session " + saved + ")");
            official.edit().remove("staged").apply();
        } catch (RuntimeException error) {
            android.util.Log.w("CradleApkSwap", "Cannot check leftover install sessions", error);
            LogDetail.event("install", "install session sweep failed: " + LogDetail.throwable(error));
        }
    }

    static boolean orphanSession(int id, boolean sealed, int live, int saved) {
        return !sealed && id != live && id != saved;
    }

    static void recoverInstallSession(int id, boolean sealed, int live, int saved, IntConsumer abandon) throws IOException {
        if (sealed || id == live || id == saved) {
            LogDetail.event("install", "install session " + id + " blocks a new installation (sealed=" + sealed + ", live game session "
                + live + ", saved game session " + saved + ")");
            throw new IOException("An installation is already pending");
        }
        LogDetail.event("install", "abandoning leftover install session " + id + " before a new one");
        abandon.accept(id);
    }

    static synchronized int createInstallSession(Context context, String packageName, boolean game) throws IOException {
        PackageInstaller installer = context.getPackageManager().getPackageInstaller();
        int saved = context.getSharedPreferences("official-apk", Context.MODE_PRIVATE).getInt("session", -1);
        for (PackageInstaller.SessionInfo previous : installer.getMySessions()) {
            recoverInstallSession(previous.getSessionId(), previous.isSealed(), liveGameSession.get(), saved,
                installer::abandonSession);
        }
        PackageInstaller.SessionParams params = new PackageInstaller.SessionParams(PackageInstaller.SessionParams.MODE_FULL_INSTALL);
        params.setAppPackageName(packageName);
        int id = installer.createSession(params);
        if (game) liveGameSession.set(id);
        LogDetail.event("install", "install session " + id + " created for " + packageName + (game ? " (game)" : "")
            + ", mode full install");
        return id;
    }

    static synchronized void install(Context context, File apk, String packageName, android.app.PendingIntent result) throws IOException {
        PackageInstaller installer = context.getPackageManager().getPackageInstaller();
        long started = LogDetail.now();
        LogDetail.event("install", "installing " + apk.getName() + " (" + LogDetail.bytes(apk.length()) + ") as " + packageName);
        int id = createInstallSession(context, packageName, false);
        long written = 0;
        try (PackageInstaller.Session session = installer.openSession(id)) {
            try (InputStream in = new FileInputStream(apk); OutputStream out = session.openWrite("base.apk", 0, apk.length())) {
                byte[] buffer = new byte[16 * 1024];
                for (int count; (count = in.read(buffer)) > 0; ) {
                    out.write(buffer, 0, count);
                    written += count;
                }
                session.fsync(out);
            }
            LogDetail.event("install", "install session " + id + ": wrote " + LogDetail.bytes(written) + " in " + (LogDetail.now() - started)
                + " ms (" + LogDetail.rate(written, LogDetail.now() - started) + ")");
            if (!InstallResultReceiver.recordSession(context, id)) {
                LogDetail.event("install", "install session " + id + ": state could not be saved");
                throw new IOException("Cannot save installation state");
            }
            session.commit(result.getIntentSender());
            LogDetail.event("install", "install session " + id + " committed; waiting for the installer's result");
        } catch (IOException | RuntimeException exception) {
            LogDetail.event("install", "install session " + id + " failed after " + LogDetail.bytes(written) + ", abandoning: "
                + LogDetail.throwable(exception));
            installer.abandonSession(id);
            InstallResultReceiver.clearSession(context, id);
            throw exception;
        }
    }

    /**
     * Downloads {@code url} into {@code target} and returns the SHA-256 of the whole file. A partial file an earlier tap
     * left (see {@link DownloadResume}) is continued with {@code Range} and {@code If-Range} when it is of the same address
     * and the server gave a validator; otherwise it is deleted and the download starts from nothing. A retry after a dropped
     * connection asks for the rest of the file too. The bytes already on disk are hashed, so the returned hash always covers
     * every byte of {@code target}, and the caller still compares it with the release's.
     */
    private static String downloadTo(String url, File target, long limit, String tooLarge, int step, Progress progress) throws IOException {
        long onDisk = target.exists() ? target.length() : 0;
        DownloadResume.Plan plan = DownloadResume.plan(DownloadResume.load(target), url, onDisk);
        if (plan.finished && onDisk <= limit) {
            // The note stays until the caller has checked the file; a failed check deletes both.
            LogDetail.event("net", "download: " + target.getName() + ": " + plan.reason + "; hashing it instead of downloading again");
            MessageDigest digest;
            try {
                digest = MessageDigest.getInstance("SHA-256");
            } catch (NoSuchAlgorithmException exception) {
                throw new IOException(exception);
            }
            try {
                hashPrefix(target, onDisk, digest);
            } catch (IOException unreadable) {
                // A file that cannot be read back is not kept for yet another try: the caller deletes it and its note.
                LogDetail.event("net", "download: the finished " + target.getName() + " cannot be read: " + LogDetail.brief(unreadable));
                throw new DownloadResume.Unusable("Cannot read the finished download");
            }
            progress.update(onDisk, onDisk);
            return hex(digest.digest());
        }
        if (plan.from > 0 && plan.from < limit && !plan.finished) {
            LogDetail.event("net", "download: " + target.getName() + " has " + LogDetail.bytes(onDisk) + " from an earlier try: " + plan.reason);
        } else {
            if (target.exists()) {
                if (!target.delete()) {
                    LogDetail.event("net", "download: cannot delete leftover " + target + " (" + LogDetail.bytes(onDisk) + ")");
                    throw new IOException("Cannot replace " + target.getName());
                }
                LogDetail.event("net", "download: deleted leftover " + target.getName() + " (" + LogDetail.bytes(onDisk) + ") before starting: "
                    + plan.reason);
            }
            DownloadResume.clear(target);
        }
        String[] validator = {plan.from > 0 && plan.from < limit ? plan.validator : null};
        boolean[] started = {validator[0] != null};
        String hash = Retry.run(4, 2_000, true, "download " + LogDetail.url(url), () -> {
            long resumeFrom = started[0] ? target.length() : 0;
            if (started[0]) LogDetail.event("net", "download: continuing " + target.getName() + " with " + LogDetail.bytes(resumeFrom) + " already on disk"
                + (validator[0] == null ? "" : " (If-Range)"));
            started[0] = true;
            return fetch(url, target, resumeFrom, validator, limit, tooLarge, step, progress);
        });
        DownloadResume.clear(target);
        return hash;
    }

    /** Notes that {@code apk} is the whole of {@code url}, so the next tap only checks it; false when the note cannot be written. */
    private static boolean keepFinished(File apk, String url) {
        if (!apk.isFile()) return false;
        try {
            DownloadResume.saveFinished(apk, url, apk.length());
            LogDetail.event("net", "download: " + apk.getName() + " finished but its checksum list did not arrive; kept whole ("
                + LogDetail.bytes(apk.length()) + ") for the next tap, which checks it before use");
            return true;
        } catch (IOException | RuntimeException error) {
            LogDetail.event("net", "download: note for the finished " + apk.getName() + " not saved: " + LogDetail.brief(error));
            return false;
        }
    }

    /** Claims {@code file} for one download in this process; a second claim fails before anything touches the file. */
    private static void claim(File file) throws IOException {
        if (!writing.add(file.getAbsolutePath())) throw new IOException("Download already running");
    }

    private static void release(File file) {
        writing.remove(file.getAbsolutePath());
    }

    /** {@code validator[0]}: the If-Range value for a resumed request, updated from each response for the next try. */
    private static String fetch(String url, File target, long resumeFrom, String[] validator, long limit, String tooLarge, int step,
                                Progress progress) throws IOException {
        MessageDigest digest;
        try {
            digest = MessageDigest.getInstance("SHA-256");
        } catch (NoSuchAlgorithmException exception) {
            throw new IOException(exception);
        }
        long offset = 0;
        HttpURLConnection connection = null;
        String where = LogDetail.url(url);
        if (resumeFrom > 0 && resumeFrom < limit) {
            try {
                connection = open(url, resumeFrom, validator[0]);
            } catch (Retry.HttpStatus status) {
                if (status.code != 416) throw status;
                LogDetail.event("net", "download: restarting " + target.getName() + " from 0: the server cannot serve byte " + resumeFrom + " (416)");
            }
            int code = connection == null ? -1 : connection.getResponseCode();
            if (code == HttpURLConnection.HTTP_PARTIAL) {
                String range = connection.getHeaderField("Content-Range");
                if (partialStart(range) == resumeFrom) {
                    offset = resumeFrom;
                    LogDetail.event("net", "download: resuming " + target.getName() + " from " + LogDetail.bytes(resumeFrom)
                        + " (Content-Range " + range + ")");
                } else {
                    LogDetail.event("net", "download: restarting " + target.getName() + " from 0: asked for byte " + resumeFrom
                        + " but the server answered Content-Range " + range);
                    connection.disconnect();
                    connection = null;
                }
            } else if (connection != null) {
                LogDetail.event("net", "download: restarting " + target.getName() + " from 0: range request answered " + code
                    + " instead of 206 (" + (validator[0] == null ? "the server ignores ranges" : "the file changed on the server or it ignores ranges")
                    + "); the full body follows");
            }
        } else if (resumeFrom > 0) {
            LogDetail.event("net", "download: restarting " + target.getName() + " from 0: " + LogDetail.bytes(resumeFrom)
                + " on disk is not below the limit " + LogDetail.bytes(limit));
        }
        if (connection == null) connection = open(url, 0, null);
        if (offset > 0) {
            long hashStarted = LogDetail.now();
            hashPrefix(target, offset, digest);
            LogDetail.event("net", "download: hashed the " + LogDetail.bytes(offset) + " already on disk in " + (LogDetail.now() - hashStarted) + " ms");
        }
        long started = LogDetail.now();
        long total = offset;
        long length = -1;
        try (InputStream in = connection.getInputStream(); OutputStream out = new FileOutputStream(target, offset > 0)) {
            byte[] buffer = new byte[64 * 1024];
            long reported = offset;
            long body = connection.getContentLengthLong();
            length = body < 0 ? -1 : offset + body;
            remember(url, target, connection, length, validator);
            File folder = target.getAbsoluteFile().getParentFile();
            LogDetail.event("net", "download: " + target.getName() + " body " + LogDetail.bytes(body) + " from offset " + offset
                + ", total " + LogDetail.bytes(length) + ", limit " + LogDetail.bytes(limit) + ", free-space check on " + folder);
            FreeSpace.require(body, folder == null ? -1 : folder.getUsableSpace());
            LogDetail.Milestones milestones = new LogDetail.Milestones();
            for (int count; (count = in.read(buffer)) > 0; ) {
                if (Thread.currentThread().isInterrupted()) throw new java.io.InterruptedIOException("Interrupted");
                total += count;
                if (total > limit) throw new DownloadResume.Unusable(tooLarge);
                digest.update(buffer, 0, count);
                out.write(buffer, 0, count);
                if (total - reported >= step) {
                    reported = total;
                    progress.update(total, length);
                }
                long elapsed = LogDetail.now() - started;
                if (milestones.due(total, length, elapsed)) {
                    LogDetail.event("net", "download: " + target.getName() + " " + LogDetail.percent(total, length) + " "
                        + LogDetail.bytes(total) + " of " + LogDetail.bytes(length) + " after " + elapsed + " ms ("
                        + LogDetail.rate(total - offset, elapsed) + ")");
                }
            }
            // A connection closed early can end the body without an error; resume it rather than hash a short file.
            if (length >= 0 && total < length) throw new java.io.EOFException("Download ended at " + total + " of " + length + " bytes");
        } catch (IOException | RuntimeException failure) {
            long elapsed = LogDetail.now() - started;
            LogDetail.event("net", "download: " + where + " stopped at " + LogDetail.bytes(total) + " of " + LogDetail.bytes(length)
                + " after " + elapsed + " ms (" + LogDetail.rate(total - offset, elapsed) + "): " + LogDetail.brief(failure));
            throw failure;
        } finally {
            connection.disconnect();
        }
        String hash = hex(digest.digest());
        long elapsed = LogDetail.now() - started;
        LogDetail.event("net", "download: " + where + " complete, " + LogDetail.bytes(total) + " (" + LogDetail.bytes(total - offset)
            + " this attempt) in " + elapsed + " ms (" + LogDetail.rate(total - offset, elapsed) + "), sha256 " + LogDetail.prefix(hash));
        return hash;
    }

    /** Notes the server's validator beside {@code target}, so a later tap can continue this file if the transfer drops. */
    private static void remember(String url, File target, HttpURLConnection connection, long length, String[] validator) {
        String fresh = DownloadResume.validator(connection.getHeaderField("ETag"), connection.getHeaderField("Last-Modified"));
        // A 206 may leave the validator out; the one the request was made with still names this file.
        if (fresh != null || connection.getHeaderField("Content-Range") == null) validator[0] = fresh;
        try {
            DownloadResume.save(target, url, validator[0], length);
            LogDetail.event("net", "download: " + target.getName() + (validator[0] == null
                ? " cannot be continued on a later tap (no ETag or Last-Modified)" : " can be continued on a later tap if it drops"));
        } catch (IOException | RuntimeException error) {
            LogDetail.event("net", "download: resume note for " + target.getName() + " not saved: " + LogDetail.brief(error));
        }
    }

    /** The first byte of a {@code bytes first-last/total} range, or -1 when the header is missing or malformed. */
    static long partialStart(String contentRange) {
        if (contentRange == null) return -1;
        java.util.regex.Matcher match = java.util.regex.Pattern.compile("^bytes (\\d+)-(\\d+)/(\\d+|\\*)$")
            .matcher(contentRange.trim());
        if (!match.matches()) return -1;
        try {
            long first = Long.parseLong(match.group(1));
            return first <= Long.parseLong(match.group(2)) ? first : -1;
        } catch (NumberFormatException exception) {
            return -1;
        }
    }

    private static void hashPrefix(File file, long length, MessageDigest digest) throws IOException {
        try (InputStream in = new FileInputStream(file)) {
            byte[] buffer = new byte[64 * 1024];
            long left = length;
            while (left > 0) {
                int count = in.read(buffer, 0, (int) Math.min(buffer.length, left));
                if (count < 0) throw new IOException("Partial download changed");
                digest.update(buffer, 0, count);
                left -= count;
            }
        }
    }

    private static byte[] read(String url, int limit) throws IOException {
        return Retry.run(3, 1_500, "GET " + LogDetail.url(url), () -> readOnce(url, limit));
    }

    private static byte[] readOnce(String url, int limit) throws IOException {
        long started = LogDetail.now();
        HttpURLConnection connection = open(url);
        ByteArrayOutputStream out = new ByteArrayOutputStream();
        try (InputStream in = connection.getInputStream()) {
            byte[] buffer = new byte[8 * 1024];
            for (int count; (count = in.read(buffer)) > 0; ) {
                if (Thread.currentThread().isInterrupted()) throw new java.io.InterruptedIOException("Interrupted");
                if (out.size() + count > limit) throw new IOException("Response is too large");
                out.write(buffer, 0, count);
            }
            long elapsed = LogDetail.now() - started;
            LogDetail.event("net", "read " + LogDetail.url(url) + ": " + LogDetail.bytes(out.size()) + " in " + elapsed + " ms ("
                + LogDetail.rate(out.size(), elapsed) + ")");
            return out.toByteArray();
        } catch (IOException | RuntimeException failure) {
            LogDetail.event("net", "read " + LogDetail.url(url) + " failed after " + LogDetail.bytes(out.size()) + " (limit "
                + LogDetail.bytes(limit) + ") in " + (LogDetail.now() - started) + " ms: " + LogDetail.brief(failure));
            throw failure;
        } finally {
            connection.disconnect();
        }
    }

    /** GET with redirects followed by hand, so every hop is checked against the trusted GitHub hosts. */
    private static HttpURLConnection open(String url) throws IOException {
        return open(url, 0, null);
    }

    /**
     * As {@link #open(String)}; with {@code rangeStart > 0} it asks for the file from that byte and also accepts 206. With
     * {@code ifRange} the server sends only the rest while the file is unchanged, and the whole file (200) otherwise.
     */
    private static HttpURLConnection open(String url, long rangeStart, String ifRange) throws IOException {
        for (int hop = 0; hop <= MAX_REDIRECTS; hop++) {
            if (!UpdateChecker.isTrustedUrl(url)) {
                LogDetail.event("net", "GET refused: " + LogDetail.url(url) + " is not a trusted update host (hop " + hop + ")");
                throw new IOException("Untrusted update URL");
            }
            HttpURLConnection connection = (HttpURLConnection) new URL(url).openConnection();
            connection.setInstanceFollowRedirects(false);
            connection.setConnectTimeout(8_000);
            connection.setReadTimeout(15_000);
            connection.setRequestProperty("Accept", "application/vnd.github+json, application/octet-stream");
            connection.setRequestProperty("User-Agent", "InfiniteLoopLauncher");
            if (rangeStart > 0) {
                connection.setRequestProperty("Range", "bytes=" + rangeStart + "-");
                connection.setRequestProperty("Accept-Encoding", "identity");
                if (ifRange != null) connection.setRequestProperty("If-Range", ifRange);
            }
            String request = "GET " + LogDetail.url(url) + (hop > 0 ? " (redirect hop " + hop + ")" : "")
                + (rangeStart > 0 ? " Range: bytes=" + rangeStart + "-" + (ifRange == null ? "" : " If-Range") : "");
            long started = LogDetail.now();
            int code;
            try {
                code = connection.getResponseCode();
            } catch (IOException | RuntimeException failure) {
                LogDetail.event("net", request + " -> no response after " + (LogDetail.now() - started)
                    + " ms (connect timeout 8000 ms, read timeout 15000 ms): " + LogDetail.brief(failure));
                throw failure;
            }
            String headers = " in " + (LogDetail.now() - started) + " ms; type " + connection.getHeaderField("Content-Type")
                + ", length " + connection.getHeaderField("Content-Length")
                + (connection.getHeaderField("Content-Range") == null ? "" : ", range " + connection.getHeaderField("Content-Range"))
                + ", etag " + (connection.getHeaderField("ETag") == null ? "no" : "yes")
                + ", last-modified " + (connection.getHeaderField("Last-Modified") == null ? "no" : "yes");
            if (code == HttpURLConnection.HTTP_OK || rangeStart > 0 && code == HttpURLConnection.HTTP_PARTIAL) {
                LogDetail.event("net", request + " -> " + code + headers);
                return connection;
            }
            String location = connection.getHeaderField("Location");
            connection.disconnect();
            if (code >= 301 && code <= 308 && code != 304 && location != null) {
                url = new URL(new URL(url), location).toString();
                LogDetail.event("net", request + " -> " + code + " redirect to " + LogDetail.url(url) + headers);
                continue;
            }
            LogDetail.event("net", request + " -> HTTP " + code + (code >= 300 && code < 400 && location == null ? " (redirect without Location)" : "") + headers);
            throw new Retry.HttpStatus(code);
        }
        LogDetail.event("net", "GET gave up: more than " + MAX_REDIRECTS + " redirects, last " + LogDetail.url(url));
        throw new IOException("Too many redirects");
    }

    private static String hex(byte[] bytes) {
        StringBuilder text = new StringBuilder(bytes.length * 2);
        for (byte value : bytes) text.append(String.format(Locale.ROOT, "%02x", value));
        return text.toString();
    }
}
