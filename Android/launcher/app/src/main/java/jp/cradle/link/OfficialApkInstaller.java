package jp.cradle.link;

import android.app.PendingIntent;
import android.content.Context;
import android.content.Intent;
import android.content.pm.PackageInfo;
import android.content.pm.PackageInstaller;
import android.content.pm.PackageManager;
import android.net.Uri;
import android.os.Build;

import com.android.apksig.ApkVerifier;
import com.android.apksig.internal.apk.AndroidBinXmlParser;

import java.io.DataInputStream;
import java.io.File;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.nio.ByteBuffer;
import java.nio.file.Files;
import java.security.GeneralSecurityException;
import java.security.MessageDigest;
import java.util.ArrayList;
import java.util.HashSet;
import java.util.List;
import java.util.Locale;
import java.util.Set;
import java.util.zip.ZipFile;

final class OfficialApkInstaller {
    private static final String ANDROID_NS = "http://schemas.android.com/apk/res/android";
    private static final String JAPAN_PLAY_SIGNER =
        "b0ab2c770bd46d316d5c022bf18ae4584d747baa4a0b2b3d132419d8fc74ec00";

    record Part(File file, String packageName, String split, long version, boolean splitRequired,
                Set<String> provides, Set<String> requires, Set<String> dependencies, String versionName) {
        Part(File file, String packageName, String split, long version, boolean splitRequired,
             Set<String> provides, Set<String> requires, Set<String> dependencies) {
            this(file, packageName, split, version, splitRequired, provides, requires, dependencies, "");
        }
    }

    record Plan(int sessionId, String packageName, long installedAt, long updatedAt,
                boolean needsUninstall, boolean localPatch) {
        boolean matches(PackageInfo installed) {
            return installed == null ? installedAt == 0
                : installedAt == installed.firstInstallTime && updatedAt == installed.lastUpdateTime;
        }
    }

    private OfficialApkInstaller() { }

    static boolean matchesLocalSigner(String signer) {
        if (signer == null || !signer.matches("[a-fA-F0-9]{64}")) return false;
        try {
            return signer.equalsIgnoreCase(hexDigest(LocalSdkApk.certificate(LocalSdkApk.key()).getEncoded()));
        } catch (IOException | GeneralSecurityException error) {
            return false;
        }
    }

    static String knownSigner(String packageName) {
        return "com.herogame.gplay.punishing.grayraven.jp".equals(packageName) ? JAPAN_PLAY_SIGNER : "";
    }

    /**
     * The certificate of the build Google Play installed, or "" when the game is missing, came from elsewhere or has
     * more than one signer. Play installs only the publisher's build, so APKs from that publisher must match it.
     */
    static String storeSigner(Context context, String packageName) {
        PackageInfo info = installed(context, packageName);
        if (info == null || info.signingInfo == null || info.signingInfo.hasMultipleSigners()
                || info.signingInfo.getApkContentsSigners().length != 1) return "";
        try {
            PackageManager manager = context.getPackageManager();
            String installer = Build.VERSION.SDK_INT >= Build.VERSION_CODES.R
                ? manager.getInstallSourceInfo(packageName).getInstallingPackageName()
                : manager.getInstallerPackageName(packageName);
            if (!"com.android.vending".equals(installer)) return "";
            return hexDigest(info.signingInfo.getApkContentsSigners()[0].toByteArray());
        } catch (PackageManager.NameNotFoundException | GeneralSecurityException | RuntimeException unknown) {
            return "";
        }
    }

    /** The certificate of the installed game, whatever installed it, or "" when it is missing or has several signers. */
    static String installedSigner(Context context, String packageName) {
        PackageInfo info = installed(context, packageName);
        if (info == null || info.signingInfo == null || info.signingInfo.hasMultipleSigners()
                || info.signingInfo.getApkContentsSigners().length != 1) return "";
        try {
            return hexDigest(info.signingInfo.getApkContentsSigners()[0].toByteArray());
        } catch (GeneralSecurityException error) {
            return "";
        }
    }

    static PackageInfo installed(Context context, String name) {
        try {
            return context.getPackageManager().getPackageInfo(name, PackageManager.GET_SIGNING_CERTIFICATES);
        } catch (PackageManager.NameNotFoundException missing) {
            return null;
        }
    }

    static Plan stage(Context context, String packageName, List<Uri> inputs, String expectedSigner,
                      boolean localPatch) throws IOException {
        if (inputs.isEmpty() || inputs.size() > 64 || !expectedSigner.matches("[a-fA-F0-9]{64}")) {
            throw new IOException("Invalid APK selection or certificate fingerprint");
        }
        String trust = knownSigner(packageName);
        PackageInstaller installer = context.getPackageManager().getPackageInstaller();

        int sessionId = -1;
        try {
            var localKey = localPatch ? LocalSdkApk.key() : null;
            byte[] shield = localPatch ? LocalSdkApk.shield(context) : null;
            boolean nativeMode = localPatch && LauncherDebug.PATCH_MODE_NATIVE.equals(LauncherDebug.patchMode(context));
            byte[] router = nativeMode ? LocalSdkApk.router(context) : null;
            String patchOrigin = localPatch ? LauncherDebug.patchOrigin(context) : null;
            boolean debugMode = localPatch && LocalSdkApk.debugModeEnabled(context);
            boolean redTidePatched = false;
            boolean nativePatched = false;
            String installSigner = localKey == null ? expectedSigner : hexDigest(LocalSdkApk.certificate(localKey).getEncoded());
            boolean refresh = localKey != null && installSigner.equalsIgnoreCase(expectedSigner);
            if (!trust.isEmpty() && !trust.equalsIgnoreCase(expectedSigner) && !refresh) {
                throw new IOException("Certificate does not match the official package");
            }
            PackageInfo current = installed(context, packageName);
            List<Part> parts = new ArrayList<>();
            Set<String> seenSplits = new HashSet<>();
            sessionId = AppUpdater.createInstallSession(context, packageName, true);
            try (PackageInstaller.Session session = installer.openSession(sessionId)) {
                for (Uri uri : inputs) {
                    boolean borrowed = "file".equals(uri.getScheme()) && uri.getPath() != null;
                    File selected = borrowed ? new File(uri.getPath()) : null;
                    try {
                        if (!borrowed) {
                            FreeSpace.require(declaredLength(context, uri), context.getCacheDir().getUsableSpace());
                            selected = File.createTempFile("official-", ".apk", context.getCacheDir());
                            try (InputStream input = context.getContentResolver().openInputStream(uri)) {
                                if (input == null) throw new IOException("Cannot open APK");
                                try (OutputStream output = Files.newOutputStream(selected.toPath())) {
                                    copy(input, output);
                                }
                            }
                        }
                        List<String> bundled = bundleEntries(selected);
                        if (seenSplits.size() + Math.max(1, bundled.size()) > 64) throw new IOException("Too many APK files");
                        for (int index = 0; index < Math.max(1, bundled.size()); index++) {
                            File source;
                            if (bundled.isEmpty()) {
                                source = selected;
                            } else {
                                source = File.createTempFile("official-part-", ".apk", context.getCacheDir());
                                extractEntry(selected, bundled.get(index), source);
                            }
                            File signed = null;
                            File patchedBase = null;
                            try {
                                Part part = inspect(source, expectedSigner, Build.VERSION.SDK_INT);
                                String actual = parts.isEmpty() ? null : parts.get(0).packageName();
                                boolean packageOk = actual == null
                                    ? java.util.Objects.equals(ClientPackages.region(packageName), ClientPackages.region(part.packageName()))
                                    : actual.equals(part.packageName());
                                if (!packageOk || !seenSplits.add(part.split())) {
                                    throw new IOException("Package or split mismatch");
                                }
                                parts.add(part);
                                if (localKey == null) {
                                    writePart(session, part);
                                    continue;
                                }
                                File input = source;
                                boolean nativeMain = nativeMode && LocalSdkApk.hasNativeMain(source);
                                if (nativeMode) {
                                    if (nativeMain && nativePatched) throw new IOException("Multiple ARM64 game loaders found");
                                    nativePatched |= nativeMain;
                                    if (part.split().isEmpty() || nativeMain) {
                                        FreeSpace.require(source.length(), context.getCacheDir().getUsableSpace());
                                        patchedBase = File.createTempFile("local-patched-", ".apk", context.getCacheDir());
                                        if (nativeMain) {
                                            if (refresh) {
                                                LocalSdkApk.refresh(source, patchedBase, router, shield, null);
                                            } else {
                                                LocalSdkApk.patch(source, patchedBase, false, router, shield, null);
                                            }
                                        } else if (refresh) {
                                            LocalSdkApk.setDebugMode(source, patchedBase, debugMode);
                                        } else {
                                            File prePatched = File.createTempFile("local-prepatch-", ".apk", context.getCacheDir());
                                            try {
                                                LocalSdkApk.patch(source, prePatched, true, null, null, null);
                                                LocalSdkApk.setDebugMode(prePatched, patchedBase, debugMode);
                                            } finally {
                                                deleteWorkFile(prePatched);
                                            }
                                        }
                                        if (!(borrowed && source == selected)) deleteWorkFile(source);
                                        input = patchedBase;
                                    }
                                } else {
                                    boolean patchable = RedTideOfflinePatch.hasPatchableEntries(source);
                                    if (patchable || (part.split().isEmpty() && debugMode)) {
                                        FreeSpace.require(source.length(), context.getCacheDir().getUsableSpace());
                                        File stageTarget = File.createTempFile("local-patched-", ".apk", context.getCacheDir());
                                        patchedBase = stageTarget;
                                        File currentInput = source;
                                        File prePatched = null;
                                        try {
                                            if (patchable) {
                                                File patchOut = part.split().isEmpty() && debugMode
                                                    ? File.createTempFile("local-prepatch-", ".apk", context.getCacheDir())
                                                    : stageTarget;
                                                if (patchOut != stageTarget) prePatched = patchOut;
                                                RedTideOfflinePatch.Report report = RedTideOfflinePatch.patchApk(currentInput, patchOut, patchOrigin);
                                                if (report.modified) {
                                                    redTidePatched = true;
                                                    currentInput = patchOut;
                                                }
                                            }
                                            if (part.split().isEmpty() && debugMode) {
                                                LocalSdkApk.setDebugMode(currentInput, stageTarget, true);
                                                currentInput = stageTarget;
                                            }
                                        } finally {
                                            if (prePatched != null) deleteWorkFile(prePatched);
                                        }
                                        if (currentInput == stageTarget) {
                                            if (!(borrowed && source == selected)) deleteWorkFile(source);
                                            input = stageTarget;
                                        } else {
                                            deleteWorkFile(stageTarget);
                                            patchedBase = null;
                                        }
                                    }
                                }
                                FreeSpace.require(input.length(), context.getCacheDir().getUsableSpace());
                                signed = File.createTempFile("local-signed-", ".apk", context.getCacheDir());
                                LocalSdkApk.sign(input, signed, localKey);
                                if (!(borrowed && input == selected)) deleteWorkFile(input);
                                Part verified = inspect(signed, installSigner, Build.VERSION.SDK_INT);
                                if (!part.packageName().equals(verified.packageName()) ||
                                        !part.split().equals(verified.split()) || part.version() != verified.version()) {
                                    throw new IOException("APK identity changed during local signing");
                                }
                                writePart(session, verified);
                            } finally {
                                if (!(borrowed && source == selected)) source.delete();
                                if (patchedBase != null) patchedBase.delete();
                                if (signed != null) signed.delete();
                            }
                        }
                    } finally {
                        if (!borrowed && selected != null) selected.delete();
                    }
                }
            }

            Part base = verifySet(parts, parts.isEmpty() ? packageName : parts.get(0).packageName());
            if (localPatch && nativeMode && !nativePatched) {
                String other = otherAbiSplit(seenSplits);
                if (other != null) throw new IOException("Not the ARM64 build: only " + other + " was selected");
                throw new IOException("Include the APK containing the ARM64 game loader");
            }
            if (localPatch && !nativeMode && !redTidePatched) {
                throw new IOException("No patchable RedTide targets found in selected APK");
            }
            if (current != null && base.version() == current.getLongVersionCode() && current.splitNames != null &&
                    !seenSplits.containsAll(java.util.Arrays.asList(current.splitNames))) {
                throw new IOException("Some installed split APKs are missing");
            }
            boolean uninstall = current != null && !hasSigner(current, installSigner);
            if (current != null && !uninstall && base.version() < current.getLongVersionCode()) {
                throw new IOException("APK is older than the current installation");
            }
            return new Plan(sessionId, base.packageName(), current == null ? 0 : current.firstInstallTime,
                current == null ? 0 : current.lastUpdateTime, uninstall, localPatch);
        } catch (GeneralSecurityException error) {
            abandon(context, sessionId);
            throw new IOException("Local APK signing failed", error);
        } catch (IOException | RuntimeException error) {
            abandon(context, sessionId);
            throw error;
        }
    }

    /**
     * The top-level split APK names of an .xapk/.apks bundle, or empty for anything else (a plain APK has its own
     * AndroidManifest.xml at the root). Nested paths and other files (icons, manifest.json, OBB folders) are ignored.
     */
    static List<String> bundleEntries(File file) throws IOException {
        List<String> names = new ArrayList<>();
        try (ZipFile zip = new ZipFile(file)) {
            if (zip.getEntry("AndroidManifest.xml") != null) return names;
            var entries = zip.entries();
            while (entries.hasMoreElements()) {
                var entry = entries.nextElement();
                String name = entry.getName();
                if (entry.isDirectory() || name.contains("/") || name.contains("\\") || name.startsWith(".")
                    || !name.toLowerCase(Locale.ROOT).endsWith(".apk")) continue;
                if (names.size() >= 64) throw new IOException("Too many APK files in the bundle");
                names.add(name);
            }
        } catch (java.util.zip.ZipException notZip) {
            throw new IOException("Not an APK or APK bundle", notZip);
        }
        if (names.isEmpty()) throw new IOException("Not an APK or APK bundle");
        return names;
    }

    /** The ABI split of a set that has no arm64 one (e.g. "config.armeabi_v7a"), or null. */
    static String otherAbiSplit(Set<String> splits) {
        String other = null;
        for (String split : splits) {
            if (split.equals("config.arm64_v8a")) return null;
            if (split.startsWith("config.armeabi") || split.startsWith("config.x86")) other = split;
        }
        return other;
    }

    static void extractEntry(File bundle, String name, File target) throws IOException {
        try (ZipFile zip = new ZipFile(bundle)) {
            var entry = zip.getEntry(name);
            if (entry == null) throw new IOException("Bundle entry missing: " + name);
            FreeSpace.require(Math.max(0, entry.getSize()), target.getAbsoluteFile().getParentFile().getUsableSpace());
            try (InputStream input = zip.getInputStream(entry); OutputStream output = Files.newOutputStream(target.toPath())) {
                copy(input, output);
            }
        }
    }

    /** The picked file's size if the provider says it, else 0 (the copy then finds out the hard way). */
    static long declaredLength(Context context, Uri uri) {
        try (var descriptor = context.getContentResolver().openAssetFileDescriptor(uri, "r")) {
            return descriptor == null ? 0 : Math.max(0, descriptor.getLength());
        } catch (IOException | RuntimeException unknown) {
            return 0;
        }
    }

    private static void deleteWorkFile(File file) throws IOException {
        if (!file.delete()) throw new IOException("Could not remove APK work file");
    }

    private static void writePart(PackageInstaller.Session session, Part part) throws IOException {
        String name = part.split().isEmpty() ? "base.apk" : "split_" + part.split() + ".apk";
        try (InputStream input = Files.newInputStream(part.file().toPath());
             OutputStream output = session.openWrite(name, 0, part.file().length())) {
            copy(input, output);
            session.fsync(output);
        }
    }

    private static void copy(InputStream input, OutputStream output) throws IOException {
        byte[] buffer = new byte[64 * 1024];
        for (int count; (count = input.read(buffer)) != -1; ) {
            if (Thread.currentThread().isInterrupted()) throw new java.io.InterruptedIOException();
            output.write(buffer, 0, count);
        }
    }

    static Part verifySet(List<Part> parts, String packageName) throws IOException {
        if (ClientPackages.region(packageName) == null) throw new IOException("Unsupported game package");
        Part base = null;
        Set<String> splits = new HashSet<>();
        Set<String> provides = new HashSet<>();
        Set<String> requires = new HashSet<>();
        Set<String> dependencies = new HashSet<>();
        for (Part part : parts) {
            if (!packageName.equals(part.packageName()) || !splits.add(part.split())) {
                throw new IOException("Package or split mismatch");
            }
            if (part.split().isEmpty()) base = part;
            provides.addAll(part.provides());
            requires.addAll(part.requires());
            dependencies.addAll(part.dependencies());
        }
        if (base == null || !provides.containsAll(requires) || !splits.containsAll(dependencies) ||
            (base.splitRequired() && parts.size() < 2)) throw new IOException("Incomplete APK set");
        for (Part part : parts) {
            if (part.version() != base.version()) throw new IOException("APK versions do not match");
        }
        return base;
    }

    static Part inspect(File file, String expectedSigner, int sdk) throws IOException {
        try {
            ApkVerifier.Result result = new ApkVerifier.Builder(file)
                .setMinCheckedPlatformVersion(sdk).setMaxCheckedPlatformVersion(sdk).build().verify();
            if (!result.isVerified() || result.getSignerCertificates().size() != 1 ||
                !hexDigest(result.getSignerCertificates().get(0).getEncoded()).equalsIgnoreCase(expectedSigner)) {
                throw new IOException("APK does not match the official signing certificate");
            }
            try (ZipFile zip = new ZipFile(file)) {
                var entry = zip.getEntry("AndroidManifest.xml");
                if (entry == null || entry.getSize() <= 0 || entry.getSize() > 1_048_576) {
                    throw new IOException("Invalid APK manifest");
                }
                byte[] manifest = new byte[(int) entry.getSize()];
                try (DataInputStream input = new DataInputStream(zip.getInputStream(entry))) {
                    input.readFully(manifest);
                }
                return parseManifest(file, manifest);
            }
        } catch (GeneralSecurityException | com.android.apksig.apk.ApkFormatException |
                 AndroidBinXmlParser.XmlParserException error) {
            throw new IOException("Invalid signed APK", error);
        }
    }

    private static Part parseManifest(File file, byte[] bytes) throws AndroidBinXmlParser.XmlParserException, IOException {
        AndroidBinXmlParser xml = new AndroidBinXmlParser(ByteBuffer.wrap(bytes));
        String packageName = null;
        String split = "";
        long version = 0;
        long major = 0;
        String versionName = "";
        boolean splitRequired = false;
        Set<String> provides = new HashSet<>();
        Set<String> requires = new HashSet<>();
        Set<String> dependencies = new HashSet<>();
        while (xml.next() != AndroidBinXmlParser.EVENT_END_DOCUMENT) {
            if (xml.getEventType() != AndroidBinXmlParser.EVENT_START_ELEMENT) continue;
            String element = xml.getName();
            if (xml.getDepth() == 1 && "manifest".equals(element)) {
                packageName = stringAttribute(xml, "", "package");
                split = stringAttribute(xml, "", "split");
                version = numberAttribute(xml, "versionCode");
                major = numberAttribute(xml, "versionCodeMajor");
                versionName = stringAttribute(xml, ANDROID_NS, "versionName");
                addTypes(provides, stringAttribute(xml, ANDROID_NS, "splitTypes"));
                addTypes(requires, stringAttribute(xml, ANDROID_NS, "requiredSplitTypes"));
                addTypes(dependencies, stringAttribute(xml, "", "configForSplit"));
            } else if (xml.getDepth() == 2 && "uses-split".equals(element)) {
                addTypes(dependencies, stringAttribute(xml, ANDROID_NS, "name"));
            } else if (xml.getDepth() == 2 && "application".equals(element)) {
                int index = attribute(xml, ANDROID_NS, "isSplitRequired");
                splitRequired = index >= 0 && xml.getAttributeBooleanValue(index);
            }
        }
        if (packageName == null || packageName.isEmpty() || !split.matches("[A-Za-z0-9_.-]{0,128}")) {
            throw new IOException("APK package name or split is invalid");
        }
        return new Part(file, packageName, split, (major << 32) | version, splitRequired,
            provides, requires, dependencies, versionName);
    }

    private static void addTypes(Set<String> names, String attribute) {
        for (String item : attribute.split(",")) {
            if (!item.trim().isEmpty()) names.add(item.trim());
        }
    }

    private static int attribute(AndroidBinXmlParser xml, String namespace, String name)
            throws AndroidBinXmlParser.XmlParserException {
        for (int i = 0; i < xml.getAttributeCount(); ++i) {
            if (name.equals(xml.getAttributeName(i)) && namespace.equals(xml.getAttributeNamespace(i))) return i;
        }
        return -1;
    }

    private static String stringAttribute(AndroidBinXmlParser xml, String namespace, String name)
            throws AndroidBinXmlParser.XmlParserException {
        int index = attribute(xml, namespace, name);
        return index < 0 ? "" : xml.getAttributeStringValue(index);
    }

    private static long numberAttribute(AndroidBinXmlParser xml, String name)
            throws AndroidBinXmlParser.XmlParserException {
        int index = attribute(xml, ANDROID_NS, name);
        return index < 0 ? 0 : Integer.toUnsignedLong(xml.getAttributeIntValue(index));
    }

    static boolean hasSigner(PackageInfo info, String hash) throws IOException {
        if (info.signingInfo == null || info.signingInfo.getApkContentsSigners().length != 1) return false;
        try {
            return hexDigest(info.signingInfo.getApkContentsSigners()[0].toByteArray()).equalsIgnoreCase(hash);
        } catch (GeneralSecurityException error) {
            throw new IOException("Cannot read installed signing certificate", error);
        }
    }

    static String hexDigest(byte[] cert) throws GeneralSecurityException {
        StringBuilder hex = new StringBuilder(64);
        for (byte value : MessageDigest.getInstance("SHA-256").digest(cert)) {
            hex.append(String.format(Locale.ROOT, "%02x", value & 255));
        }
        return hex.toString();
    }

    static boolean abandon(Context context, int id) {
        if (id < 0) return true;
        try {
            PackageInstaller installer = context.getPackageManager().getPackageInstaller();
            if (installer.getSessionInfo(id) != null) installer.abandonSession(id);
            return true;
        } catch (RuntimeException error) {
            LogDetail.event("install", "game session " + id + " could not be abandoned: " + LogDetail.brief(error));
            return false;
        } finally {
            AppUpdater.releaseGameSession(id);
        }
    }

    static void commit(Context context, int id, String packageName) throws IOException {
        PackageInstaller installer = context.getPackageManager().getPackageInstaller();
        PackageInstaller.SessionInfo info = installer.getSessionInfo(id);
        if (info == null || !packageName.equals(info.getAppPackageName()) || info.isSealed()) {
            throw new IOException("Prepared installation is unavailable");
        }
        PendingIntent callback = PendingIntent.getBroadcast(context, id, new Intent(context, InstallResultReceiver.class),
            PendingIntent.FLAG_UPDATE_CURRENT | PendingIntent.FLAG_MUTABLE);
        try (PackageInstaller.Session session = installer.openSession(id)) {
            if (!InstallResultReceiver.recordSession(context, id)) throw new IOException("Cannot save installation state");
            session.commit(callback.getIntentSender());
            AppUpdater.releaseGameSession(id);
        } catch (IOException | RuntimeException error) {
            InstallResultReceiver.clearSession(context, id);
            abandon(context, id);
            throw error;
        }
    }
}
