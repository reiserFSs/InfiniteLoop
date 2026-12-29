package jp.cradle.link;

import java.io.ByteArrayOutputStream;
import java.io.File;
import java.io.IOException;
import java.io.InputStream;
import java.nio.charset.StandardCharsets;
import java.util.HashMap;
import java.util.List;
import java.util.Map;
import java.util.zip.ZipEntry;
import java.util.zip.ZipFile;

final class RedTideOfflinePatch {
    static final String XURL_ASSET = "assets/bin/Data/7ab052c03f02aa3468e7e180f204d524";
    static final String SDK_CONFIG = "assets/kr_sdk_config.json";
    private static final byte TAG_UNCHANGED = 0;
    private static final byte TAG_MODIFIED = 1;
    private static final byte TAG_ERROR = 2;

    private static volatile boolean libraryLoaded;
    private static volatile Throwable libraryError;

    interface Engine {
        byte[] patchXUrlConfig(byte[] input, String origin) throws IOException;
        byte[] patchSdkConfig(byte[] input, String origin) throws IOException;
        byte[] patchDexOfflineChecks(byte[] dexBytes, String dexName) throws IOException;
    }

    static final class Report {
        final boolean modified;
        final boolean patchedXUrl;
        final boolean patchedSdk;
        final int patchedDexCount;

        Report(boolean modified, boolean patchedXUrl, boolean patchedSdk, int patchedDexCount) {
            this.modified = modified;
            this.patchedXUrl = patchedXUrl;
            this.patchedSdk = patchedSdk;
            this.patchedDexCount = patchedDexCount;
        }
    }

    private static final Engine NATIVE_ENGINE = new Engine() {
        @Override
        public byte[] patchXUrlConfig(byte[] input, String origin) throws IOException {
            ensureLoaded();
            return decodeRequired(nativePatchXUrlConfig(input, origin), "XUrlPerfixConfig");
        }

        @Override
        public byte[] patchSdkConfig(byte[] input, String origin) throws IOException {
            ensureLoaded();
            return decodeRequired(nativePatchSdkConfig(input, origin), "kr_sdk_config.json");
        }

        @Override
        public byte[] patchDexOfflineChecks(byte[] dexBytes, String dexName) throws IOException {
            ensureLoaded();
            return decodeOptional(nativePatchDexOfflineChecks(dexBytes, dexName), dexName);
        }
    };

    private RedTideOfflinePatch() { }

    private static native byte[] nativePatchXUrlConfig(byte[] input, String origin);
    private static native byte[] nativePatchSdkConfig(byte[] input, String origin);
    private static native byte[] nativePatchDexOfflineChecks(byte[] dexBytes, String dexName);

    private static void ensureLoaded() throws IOException {
        if (libraryLoaded) return;
        synchronized (RedTideOfflinePatch.class) {
            if (libraryLoaded) return;
            if (libraryError != null) {
                throw new IOException("libred_tide_patch.so is unavailable", libraryError);
            }
            try {
                System.loadLibrary("red_tide_patch");
                libraryLoaded = true;
            } catch (UnsatisfiedLinkError error) {
                libraryError = error;
                throw new IOException("libred_tide_patch.so failed to load", error);
            }
        }
    }

    static byte[] decodeRequired(byte[] tagged, String label) throws IOException {
        byte[] out = decodeOptional(tagged, label);
        if (out == null) {
            throw new IOException(label + " produced no output");
        }
        return out;
    }

    static byte[] decodeOptional(byte[] tagged, String label) throws IOException {
        if (tagged == null || tagged.length == 0) {
            throw new IOException("RedTide patch returned empty response for " + label);
        }
        byte tag = tagged[0];
        if (tag == TAG_UNCHANGED) return null;
        if (tag == TAG_ERROR) {
            String message = new String(tagged, 1, tagged.length - 1, StandardCharsets.UTF_8);
            throw new IOException(label + ": " + message);
        }
        if (tag != TAG_MODIFIED) {
            throw new IOException("Unknown RedTide patch status for " + label);
        }
        byte[] payload = new byte[tagged.length - 1];
        System.arraycopy(tagged, 1, payload, 0, payload.length);
        return payload;
    }

    static boolean isDexEntry(String name) {
        if (!name.startsWith("classes") || !name.endsWith(".dex") || name.indexOf('/') >= 0) {
            return false;
        }
        String middle = name.substring("classes".length(), name.length() - ".dex".length());
        if (middle.isEmpty()) return true;
        for (int i = 0; i < middle.length(); i++) {
            char ch = middle.charAt(i);
            if (ch < '0' || ch > '9') return false;
        }
        return true;
    }

    static boolean hasPatchableEntries(File apk) throws IOException {
        try (ZipFile zip = new ZipFile(apk)) {
            if (zip.getEntry(XURL_ASSET) != null || zip.getEntry(SDK_CONFIG) != null) {
                return true;
            }
            var entries = zip.entries();
            while (entries.hasMoreElements()) {
                if (isDexEntry(entries.nextElement().getName())) return true;
            }
            return false;
        }
    }

    static Report patchApk(File source, File target, String origin) throws IOException {
        return patchApk(source, target, origin, NATIVE_ENGINE);
    }

    static Report patchApk(File source, File target, String origin, Engine engine) throws IOException {
        String normalizedOrigin = LauncherDebug.normalizeOrigin(origin);
        if (normalizedOrigin == null) {
            throw new IOException("Invalid patch origin");
        }
        Map<String, byte[]> replacements = new HashMap<>();
        boolean patchedXUrl = false;
        boolean patchedSdk = false;
        int patchedDexCount = 0;

        try (ZipFile zip = new ZipFile(source)) {
            ZipEntry xurl = zip.getEntry(XURL_ASSET);
            if (xurl != null) {
                byte[] updated = engine.patchXUrlConfig(readEntry(zip, xurl), normalizedOrigin);
                replacements.put(XURL_ASSET, updated);
                patchedXUrl = true;
            }
            ZipEntry sdk = zip.getEntry(SDK_CONFIG);
            if (sdk != null) {
                byte[] updated = engine.patchSdkConfig(readEntry(zip, sdk), normalizedOrigin);
                replacements.put(SDK_CONFIG, updated);
                patchedSdk = true;
            }
            var entries = zip.entries();
            while (entries.hasMoreElements()) {
                ZipEntry entry = entries.nextElement();
                String name = entry.getName();
                if (!isDexEntry(name)) continue;
                byte[] updated = engine.patchDexOfflineChecks(readEntry(zip, entry), name);
                if (updated != null) {
                    replacements.put(name, updated);
                    patchedDexCount++;
                }
            }
        }

        if (replacements.isEmpty()) {
            return new Report(false, false, false, 0);
        }
        boolean rewritten = ZipCopy.rewrite(source, target, name -> {
            byte[] replaced = replacements.get(name);
            if (replaced != null) {
                return List.of(new ZipCopy.Out(name, replaced, false));
            }
            return List.of(new ZipCopy.Out(name, null, LocalSdkApk.rawResource(name)));
        });
        if (!rewritten) {
            throw new IOException("APK rewrite is unsupported");
        }
        return new Report(true, patchedXUrl, patchedSdk, patchedDexCount);
    }

    private static byte[] readEntry(ZipFile zip, ZipEntry entry) throws IOException {
        try (InputStream in = zip.getInputStream(entry)) {
            ByteArrayOutputStream out = new ByteArrayOutputStream();
            byte[] buf = new byte[16384];
            for (int n; (n = in.read(buf)) != -1; ) {
                out.write(buf, 0, n);
            }
            return out.toByteArray();
        }
    }
}
