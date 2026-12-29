package jp.cradle.link;

import android.content.Context;
import android.security.keystore.KeyGenParameterSpec;
import android.security.keystore.KeyProperties;
import com.android.apksig.ApkSigner;
import com.android.apksig.apk.ApkFormatException;
import java.io.ByteArrayOutputStream;
import java.io.File;
import java.io.IOException;
import java.io.InputStream;
import java.io.InterruptedIOException;
import java.net.URI;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.security.GeneralSecurityException;
import java.security.KeyPairGenerator;
import java.security.KeyStore;
import java.security.cert.X509Certificate;
import java.util.ArrayList;
import java.util.List;
import java.util.zip.CRC32;
import java.util.zip.ZipEntry;
import java.util.zip.ZipFile;
import java.util.zip.ZipOutputStream;
import javax.security.auth.x500.X500Principal;
import org.json.JSONException;
import org.json.JSONObject;

final class LocalSdkApk {
    static final String SDK_CONFIG = "assets/kr_sdk_config.json";
    static final String NATIVE_MAIN = "lib/arm64-v8a/libmain.so";
    static final String ORIGINAL_MAIN = "lib/arm64-v8a/libmain_orig.so";
    private static final String NATIVE_ASSET = "local-router/arm64-v8a/libred_tide.so";
    private static final String SHIELD_ASSET = "local-router/arm64-v8a/libred_tide_shield.so";
    static final String GADGET_LIBRARY = "lib/arm64-v8a/libfrida-gadget.so";
    static final String GADGET_CONFIG = "lib/arm64-v8a/libfrida-gadget.config.so";
    static final String WRAP_SCRIPT = "lib/arm64-v8a/wrap.sh";
    static final String ASAN_LIBRARY = "lib/arm64-v8a/libclang_rt.asan-aarch64-android.so";
    private static final String GADGET_SHA256 = "4b7d3eaf5d5a3dc605bd460a6b4d38bae5db7aeb1b09a216e22ed5886782f4b2";
    private static volatile byte[] sWrapScript;
    private static volatile byte[] sAsanLibrary;
    private static final String KEY_ALIAS = "cradle-local-game-apk";
    private static final String LOCAL_ORIGIN = "http://127.0.0.1:8080";

    private LocalSdkApk() { }

    static synchronized KeyStore.PrivateKeyEntry key() throws IOException, GeneralSecurityException {
        KeyStore store = KeyStore.getInstance("AndroidKeyStore");
        store.load(null);
        if (!store.containsAlias(KEY_ALIAS)) {
            KeyPairGenerator generator = KeyPairGenerator.getInstance(KeyProperties.KEY_ALGORITHM_RSA, "AndroidKeyStore");
            generator.initialize(new KeyGenParameterSpec.Builder(KEY_ALIAS,
                    KeyProperties.PURPOSE_SIGN | KeyProperties.PURPOSE_VERIFY)
                .setKeySize(2048)
                .setCertificateSubject(new X500Principal("CN=Cradle local game"))
                .setDigests(KeyProperties.DIGEST_SHA256, KeyProperties.DIGEST_SHA512)
                .setSignaturePaddings(KeyProperties.SIGNATURE_PADDING_RSA_PKCS1, KeyProperties.SIGNATURE_PADDING_RSA_PSS)
                .build());
            generator.generateKeyPair();
        }
        var entry = store.getEntry(KEY_ALIAS, null);
        if (!(entry instanceof KeyStore.PrivateKeyEntry)) throw new GeneralSecurityException("Local APK signing key is unavailable");
        return (KeyStore.PrivateKeyEntry) entry;
    }

    static synchronized void resetKey() throws IOException, GeneralSecurityException {
        KeyStore store = KeyStore.getInstance("AndroidKeyStore");
        store.load(null);
        if (store.containsAlias(KEY_ALIAS)) {
            store.deleteEntry(KEY_ALIAS);
        }
        key();
    }

    static byte[] router(Context context) throws IOException {
        return asset(context, NATIVE_ASSET, "Local ARM64 router");
    }

    static byte[] shield(Context context) throws IOException {
        File directory = context.getExternalFilesDir(null);
        File override = directory == null ? null : new File(directory, "libred_tide_shield.so");
        if (override == null || !override.exists()) return asset(context, SHIELD_ASSET, "Local ARM64 shield");
        if (!override.isFile() || override.length() > 4L * 1024 * 1024) {
            throw new IOException("Local ARM64 shield override is invalid");
        }
        try (InputStream input = Files.newInputStream(override.toPath())) {
            return readArm64(input, "Local ARM64 shield override");
        }
    }

    static void loadOptionalWrap(Context context) throws IOException {
        File directory = context.getExternalFilesDir(null);
        if (directory == null) {
            sWrapScript = null;
            sAsanLibrary = null;
            return;
        }
        File wrapFile = new File(directory, "wrap.sh");
        if (wrapFile.isFile()) {
            if (wrapFile.length() <= 0 || wrapFile.length() > 64 * 1024) {
                throw new IOException("Diagnostic wrap.sh is invalid");
            }
            sWrapScript = Files.readAllBytes(wrapFile.toPath());
        } else {
            sWrapScript = null;
        }
        File asanFile = new File(directory, "libclang_rt.asan-aarch64-android.so");
        if (asanFile.isFile()) {
            if (asanFile.length() < 64 || asanFile.length() > 16L * 1024 * 1024) {
                throw new IOException("Diagnostic ASan library is invalid");
            }
            byte[] data = Files.readAllBytes(asanFile.toPath());
            if (data[0] != 0x7f || data[1] != 'E' || data[2] != 'L' || data[3] != 'F' ||
                data[4] != 2 || data[5] != 1 || (data[18] & 0xff) != 183 || data[19] != 0) {
                throw new IOException("Diagnostic ASan library is not ARM64 ELF");
            }
            sAsanLibrary = data;
        } else {
            sAsanLibrary = null;
        }
    }

    static byte[] gadget(Context context) throws IOException, GeneralSecurityException {
        File directory = context.getExternalFilesDir(null);
        File file = directory == null ? null : new File(directory, "libfrida-gadget.so");
        if (file == null || file.length() < 64 || file.length() > 64L * 1024 * 1024) {
            throw new IOException("Diagnostic Frida Gadget is missing or too large");
        }
        byte[] data = Files.readAllBytes(file.toPath());
        if (!GADGET_SHA256.equals(OfficialApkInstaller.hexDigest(data)) ||
            data[0] != 0x7f || data[1] != 'E' || data[2] != 'L' || data[3] != 'F' ||
            data[4] != 2 || data[5] != 1 || (data[18] & 0xff) != 183 || data[19] != 0) {
            throw new IOException("Diagnostic Frida Gadget failed verification");
        }
        return data;
    }

    // "resume" so the app isn't blocked waiting for a Frida client to connect and send resume.
    private static byte[] gadgetConfig() {
        return ("{\"interaction\":{\"type\":\"listen\",\"address\":\"127.0.0.1\","
            + "\"port\":27042,\"on_port_conflict\":\"fail\",\"on_load\":\"resume\"}}")
            .getBytes(StandardCharsets.UTF_8);
    }

    private static byte[] asset(Context context, String name, String label) throws IOException {
        try (InputStream input = context.getAssets().open(name)) {
            return readArm64(input, label);
        }
    }

    static byte[] readArm64(InputStream input, String label) throws IOException {
        ByteArrayOutputStream content = new ByteArrayOutputStream();
        byte[] buffer = new byte[8192];
        for (int count; (count = input.read(buffer)) != -1; ) {
            if (content.size() + count > 4 * 1024 * 1024) throw new IOException(label + " is too large");
            content.write(buffer, 0, count);
        }
        byte[] data = content.toByteArray();
        if (data.length < 64 || data[0] != 0x7f ||
                data[1] != 'E' || data[2] != 'L' || data[3] != 'F' || data[4] != 2 ||
                data[5] != 1 || (data[18] & 0xff) != 183 || data[19] != 0) {
            throw new IOException(label + " is invalid");
        }
        return data;
    }

    static boolean hasNativeMain(File source) throws IOException {
        try (ZipFile zip = new ZipFile(source)) {
            return zip.getEntry(NATIVE_MAIN) != null;
        }
    }

    static void patch(File source, File target, boolean base, byte[] router) throws IOException {
        patch(source, target, base, router, null);
    }

    static void patch(File source, File target, boolean base, byte[] router, byte[] shield) throws IOException {
        patch(source, target, base, router, shield, null);
    }

    static void patch(File source, File target, boolean base, byte[] router, byte[] shield, byte[] gadget) throws IOException {
        try (ZipFile zip = new ZipFile(source)) {
            rewrite(zip, target, base ? revisedConfig(zip) : null, router, shield, gadget);
        }
    }

    static void refresh(File source, File target, byte[] router, byte[] shield) throws IOException {
        refresh(source, target, router, shield, null);
    }

    static void refresh(File source, File target, byte[] router, byte[] shield, byte[] gadget) throws IOException {
        try (ZipFile zip = new ZipFile(source)) {
            boolean anogs = zip.getEntry(RedTidePatcher.LIB_ANOGS) != null;
            boolean tersafe = zip.getEntry(RedTidePatcher.LIB_TERSAFE) != null;
            if (router == null || router.length == 0 || shield == null || shield.length == 0
                    || zip.getEntry(NATIVE_MAIN) == null || zip.getEntry(ORIGINAL_MAIN) == null
                    || (!anogs && !tersafe)
                    || (anogs && zip.getEntry(RedTidePatcher.LIB_ANOGS_ORIG) == null)
                    || (tersafe && zip.getEntry(RedTidePatcher.LIB_TERSAFE_ORIG) == null)) {
                throw new IOException("Patched ARM64 game libraries are incomplete");
            }
            boolean hasGadget = zip.getEntry(GADGET_LIBRARY) != null;
            boolean hasGadgetConfig = zip.getEntry(GADGET_CONFIG) != null;
            boolean hasWrap = zip.getEntry(WRAP_SCRIPT) != null;
            boolean hasAsan = zip.getEntry(ASAN_LIBRARY) != null;
            if (ZipCopy.rewrite(source, target, name -> refreshedEntry(name, router, shield, gadget, hasGadget, hasGadgetConfig, hasWrap, hasAsan))) return;
            byte[] buffer = new byte[64 * 1024];
            try (ZipOutputStream output = new ZipOutputStream(Files.newOutputStream(target.toPath()))) {
                var entries = zip.entries();
                while (entries.hasMoreElements()) {
                    ZipEntry original = entries.nextElement();
                    String name = original.getName();
                    if (NATIVE_MAIN.equals(name)) {
                        writeStored(output, name, router);
                        if (gadget != null && !hasGadget) writeStored(output, GADGET_LIBRARY, gadget);
                        if (gadget != null && !hasGadgetConfig) writeStored(output, GADGET_CONFIG, gadgetConfig());
                        if (sWrapScript != null && !hasWrap) writeStored(output, WRAP_SCRIPT, sWrapScript);
                        if (sAsanLibrary != null && !hasAsan) writeStored(output, ASAN_LIBRARY, sAsanLibrary);
                    } else if (GADGET_LIBRARY.equals(name) && gadget != null) {
                        writeStored(output, name, gadget);
                    } else if (GADGET_CONFIG.equals(name) && gadget != null) {
                        writeStored(output, name, gadgetConfig());
                    } else if (WRAP_SCRIPT.equals(name)) {
                        if (sWrapScript != null) writeStored(output, name, sWrapScript);
                    } else if (ASAN_LIBRARY.equals(name)) {
                        if (sAsanLibrary != null) writeStored(output, name, sAsanLibrary);
                    } else if (RedTidePatcher.LIB_ANOGS.equals(name) || RedTidePatcher.LIB_TERSAFE.equals(name)) {
                        writeStored(output, name, shield);
                    } else {
                        ZipEntry entry = new ZipEntry(name);
                        if (original.getMethod() == ZipEntry.STORED || rawResource(name)) {
                            entry.setMethod(ZipEntry.STORED);
                            entry.setSize(original.getSize());
                            entry.setCompressedSize(original.getSize());
                            entry.setCrc(original.getCrc());
                        }
                        output.putNextEntry(entry);
                        if (!original.isDirectory()) {
                            try (InputStream input = zip.getInputStream(original)) {
                                for (int count; (count = input.read(buffer)) != -1; ) {
                                    if (Thread.currentThread().isInterrupted()) throw new InterruptedIOException();
                                    output.write(buffer, 0, count);
                                }
                            }
                        }
                        output.closeEntry();
                    }
                }
            }
        }
    }

    static void setDebugMode(File source, File target, boolean enabled) throws IOException {
        byte[] manifest;
        try (ZipFile zip = new ZipFile(source)) {
            ZipEntry entry = zip.getEntry("AndroidManifest.xml");
            if (entry == null || entry.getSize() <= 0 || entry.getSize() > 512 * 1024) {
                throw new IOException("Game manifest is missing or too large");
            }
            manifest = new byte[(int) entry.getSize()];
            try (java.io.DataInputStream input = new java.io.DataInputStream(zip.getInputStream(entry))) {
                input.readFully(manifest);
                if (input.read() != -1) throw new IOException("Game manifest size changed");
            }
        }
        byte[] changed = enabled ? GwpAsanManifest.enable(manifest) : GwpAsanManifest.disable(manifest);
        if (!ZipCopy.rewrite(source, target, name -> List.of(new ZipCopy.Out(name,
                "AndroidManifest.xml".equals(name) ? changed : null, rawResource(name))))) {
            throw new IOException("APK rewrite is unsupported");
        }
    }

    private static final String DEBUG_MODE_PREFS = "setup";
    private static final String DEBUG_MODE_KEY = "localDebugMode";

    static boolean debugModeEnabled(Context context) {
        return context.getSharedPreferences(DEBUG_MODE_PREFS, Context.MODE_PRIVATE).getBoolean(DEBUG_MODE_KEY, false);
    }

    static boolean toggleDebugMode(Context context) {
        boolean next = !debugModeEnabled(context);
        context.getSharedPreferences(DEBUG_MODE_PREFS, Context.MODE_PRIVATE).edit().putBoolean(DEBUG_MODE_KEY, next).apply();
        return next;
    }

    private static List<ZipCopy.Out> refreshedEntry(String name, byte[] router, byte[] shield,
                                                   byte[] gadget, boolean hasGadget, boolean hasGadgetConfig,
                                                   boolean hasWrap, boolean hasAsan) {
        if (NATIVE_MAIN.equals(name)) {
            List<ZipCopy.Out> list = new ArrayList<>();
            list.add(new ZipCopy.Out(name, router, true));
            if (gadget != null && !hasGadget) list.add(new ZipCopy.Out(GADGET_LIBRARY, gadget, true));
            if (gadget != null && !hasGadgetConfig) list.add(new ZipCopy.Out(GADGET_CONFIG, gadgetConfig(), true));
            if (sWrapScript != null && !hasWrap) list.add(new ZipCopy.Out(WRAP_SCRIPT, sWrapScript, true));
            if (sAsanLibrary != null && !hasAsan) list.add(new ZipCopy.Out(ASAN_LIBRARY, sAsanLibrary, true));
            return list;
        }
        if (GADGET_LIBRARY.equals(name) && gadget != null) {
            return List.of(new ZipCopy.Out(name, gadget, true));
        }
        if (GADGET_CONFIG.equals(name) && gadget != null) {
            return List.of(new ZipCopy.Out(name, gadgetConfig(), true));
        }
        if (WRAP_SCRIPT.equals(name)) {
            return sWrapScript != null ? List.of(new ZipCopy.Out(name, sWrapScript, true)) : List.of();
        }
        if (ASAN_LIBRARY.equals(name)) {
            return sAsanLibrary != null ? List.of(new ZipCopy.Out(name, sAsanLibrary, true)) : List.of();
        }
        if (RedTidePatcher.LIB_ANOGS.equals(name) || RedTidePatcher.LIB_TERSAFE.equals(name)) {
            return List.of(new ZipCopy.Out(name, shield, true));
        }
        return List.of(new ZipCopy.Out(name, null, rawResource(name)));
    }

    private static byte[] revisedConfig(ZipFile archive) throws IOException {
        ZipEntry entry = archive.getEntry(SDK_CONFIG);
        if (entry == null || entry.getSize() <= 0 || entry.getSize() > 256 * 1024) {
            throw new IOException("SDK configuration is missing or invalid");
        }
        try (InputStream raw = archive.getInputStream(entry);
             java.io.DataInputStream input = new java.io.DataInputStream(raw)) {
            byte[] bytes = new byte[(int) entry.getSize()];
            input.readFully(bytes);
            JSONObject config = new JSONObject(new String(bytes, StandardCharsets.UTF_8));
            for (String hostKey : List.of("KR_HOST", "KR_HOST_STANDBY")) {
                if (!config.has(hostKey) && hostKey.equals("KR_HOST_STANDBY")) continue;
                URI original = URI.create(config.getString(hostKey));
                if (!("http".equalsIgnoreCase(original.getScheme()) || "https".equalsIgnoreCase(original.getScheme()))
                    || original.getHost() == null || original.getRawUserInfo() != null) {
                    throw new IOException("Invalid original SDK URL");
                }
                config.put(hostKey, LOCAL_ORIGIN + original.getRawPath());
            }
            return config.toString().getBytes(StandardCharsets.UTF_8);
        } catch (JSONException | IllegalArgumentException invalid) {
            throw new IOException("Invalid SDK configuration", invalid);
        }
    }

    static void rewriteBase(ZipFile source, File target, byte[] config) throws IOException {
        rewrite(source, target, config, null, null);
    }

    static void rewrite(ZipFile source, File target, byte[] config, byte[] router) throws IOException {
        rewrite(source, target, config, router, null);
    }

    static void rewrite(ZipFile source, File target, byte[] config, byte[] router, byte[] shield) throws IOException {
        rewrite(source, target, config, router, shield, null);
    }

    static void rewrite(ZipFile source, File target, byte[] config, byte[] router, byte[] shield,
                        byte[] gadget) throws IOException {
        if (gadget != null && (router == null || source.getEntry(GADGET_LIBRARY) != null)) {
            throw new IOException("Diagnostic Gadget requires a clean ARM64 split");
        }
        if (config != null && source.getEntry(SDK_CONFIG) == null) throw new IOException("Base APK has no SDK configuration");
        if (router != null && (source.getEntry(NATIVE_MAIN) == null || source.getEntry(ORIGINAL_MAIN) != null)) {
            throw new IOException("Clean ARM64 game loader is required");
        }
        if (shield != null && (shield.length == 0 ||
                (source.getEntry(RedTidePatcher.LIB_ANOGS) == null && source.getEntry(RedTidePatcher.LIB_TERSAFE) == null))) {
            throw new IOException("Clean anti-tamper libraries are required");
        }
        File file = new File(source.getName());
        if (ZipCopy.rewrite(file, target, name -> edits(name, config, router, shield, gadget))) return;
        byte[] buffer = new byte[64 * 1024];
        try (ZipOutputStream output = new ZipOutputStream(Files.newOutputStream(target.toPath()))) {
            var entries = source.entries();
            while (entries.hasMoreElements()) {
                ZipEntry original = entries.nextElement();
                String name = original.getName();
                boolean nativeMain = router != null && NATIVE_MAIN.equals(name);
                boolean anogs = shield != null && RedTidePatcher.LIB_ANOGS.equals(name);
                boolean tersafe = shield != null && RedTidePatcher.LIB_TERSAFE.equals(name);
                String outputName = nativeMain ? ORIGINAL_MAIN
                    : anogs ? RedTidePatcher.LIB_ANOGS_ORIG
                    : tersafe ? RedTidePatcher.LIB_TERSAFE_ORIG : name;
                ZipEntry entry = new ZipEntry(outputName);
                if (config != null && SDK_CONFIG.equals(name)) {
                    output.putNextEntry(entry);
                    output.write(config);
                } else {
                    if (nativeMain || anogs || tersafe || original.getMethod() == ZipEntry.STORED || rawResource(name)) {
                        entry.setMethod(ZipEntry.STORED);
                        entry.setSize(original.getSize());
                        entry.setCompressedSize(original.getSize());
                        entry.setCrc(original.getCrc());
                    }
                    output.putNextEntry(entry);
                    if (!original.isDirectory()) {
                        try (InputStream input = source.getInputStream(original)) {
                            for (int count; (count = input.read(buffer)) != -1; ) {
                                if (Thread.currentThread().isInterrupted()) throw new InterruptedIOException();
                                output.write(buffer, 0, count);
                            }
                        }
                    }
                }
                output.closeEntry();
                if (nativeMain) {
                    writeStored(output, NATIVE_MAIN, router);
                    if (gadget != null) {
                        writeStored(output, GADGET_LIBRARY, gadget);
                        writeStored(output, GADGET_CONFIG, gadgetConfig());
                    }
                }
                if (anogs) {
                    writeStored(output, RedTidePatcher.LIB_ANOGS, shield);
                }
                if (tersafe) {
                    writeStored(output, RedTidePatcher.LIB_TERSAFE, shield);
                }
            }
        }
    }

    private static void writeStored(ZipOutputStream output, String name, byte[] content) throws IOException {
        CRC32 crc = new CRC32();
        crc.update(content);
        ZipEntry entry = new ZipEntry(name);
        entry.setMethod(ZipEntry.STORED);
        entry.setSize(content.length);
        entry.setCompressedSize(content.length);
        entry.setCrc(crc.getValue());
        output.putNextEntry(entry);
        output.write(content);
        output.closeEntry();
    }

    private static List<ZipCopy.Out> edits(String name, byte[] config, byte[] router, byte[] shield,
                                           byte[] gadget) {
        if (config != null && SDK_CONFIG.equals(name)) return List.of(new ZipCopy.Out(name, config, false));
        if (router != null && NATIVE_MAIN.equals(name)) {
            if (gadget != null) {
                return List.of(new ZipCopy.Out(ORIGINAL_MAIN, null, true),
                    new ZipCopy.Out(NATIVE_MAIN, router, true),
                    new ZipCopy.Out(GADGET_LIBRARY, gadget, true),
                    new ZipCopy.Out(GADGET_CONFIG, gadgetConfig(), true));
            }
            return List.of(new ZipCopy.Out(ORIGINAL_MAIN, null, true), new ZipCopy.Out(NATIVE_MAIN, router, true));
        }
        if (shield != null && RedTidePatcher.LIB_ANOGS.equals(name)) {
            return List.of(new ZipCopy.Out(RedTidePatcher.LIB_ANOGS_ORIG, null, true),
                new ZipCopy.Out(name, shield, true));
        }
        if (shield != null && RedTidePatcher.LIB_TERSAFE.equals(name)) {
            return List.of(new ZipCopy.Out(RedTidePatcher.LIB_TERSAFE_ORIG, null, true),
                new ZipCopy.Out(name, shield, true));
        }
        return List.of(new ZipCopy.Out(name, null, rawResource(name)));
    }

    static boolean rawResource(String name) {
        return name.startsWith("res/raw/") || (name.startsWith("res/raw-") && name.indexOf('/', 8) >= 0);
    }

    static X509Certificate certificate(KeyStore.PrivateKeyEntry key) {
        return (X509Certificate) key.getCertificate();
    }

    static void sign(File source, File target, KeyStore.PrivateKeyEntry key) throws IOException, GeneralSecurityException {
        var config = new ApkSigner.SignerConfig.Builder("Cradle", key.getPrivateKey(), List.of(certificate(key))).build();
        try {
            new ApkSigner.Builder(List.of(config))
                .setInputApk(source).setOutputApk(target)
                .setMinSdkVersion(29)
                .setV1SigningEnabled(false).setV2SigningEnabled(true)
                .setV3SigningEnabled(true).setV4SigningEnabled(false)
                .setAlignmentPreserved(false).setLibraryPageAlignmentBytes(16384)
                .build().sign();
        } catch (ApkFormatException error) {
            throw new IOException("Cannot sign APK", error);
        }
    }
}
