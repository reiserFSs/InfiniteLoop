package jp.cradle.link;

import android.content.Context;
import android.content.SharedPreferences;
import android.content.pm.ApplicationInfo;
import android.content.pm.PackageInfo;
import android.content.pm.PackageManager;
import android.net.Uri;
import android.os.Build;
import android.os.Environment;
import com.android.apksig.ApkVerifier;
import java.io.BufferedReader;
import java.io.File;
import java.io.IOException;
import java.io.InputStream;
import java.io.InputStreamReader;
import java.io.OutputStream;
import java.net.InetSocketAddress;
import java.net.Socket;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.security.GeneralSecurityException;
import java.util.ArrayDeque;
import java.util.ArrayList;
import java.util.Collections;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.zip.ZipFile;
import org.json.JSONArray;
import org.json.JSONException;
import org.json.JSONObject;

final class DeveloperTools {
    static final int[] LOCAL_PORTS = {8080, 2335, 18084, 18085, 27017};
    static final String[] LOCAL_PORT_NAMES = {"sdk-http", "gate-tcp", "relay-http", "relay-socks", "mongodb"};
    static final String[] LOG_NAMES = {"relay.log", "start-cradle.log", "mongodb.log", "mod-apply.log", "install.log", "relay-trace.log"};
    private static final Set<String> ALLOWED_LOGS = Set.of(LOG_NAMES);
    private static final String[] PREF_FILES = {"setup", "app-update", "official-apk", "public-server", "outbound-proxy", "home-shortcuts"};

    static final class PortProbe {
        final int port;
        final String label;
        final boolean open;
        final long latencyMs;

        PortProbe(int port, String label, boolean open, long latencyMs) {
            this.port = port;
            this.label = label;
            this.open = open;
            this.latencyMs = latencyMs;
        }
    }

    static final class ApkInspection {
        final String fileName;
        final long fileSize;
        final boolean hasXUrlConfig;
        final boolean hasSdkConfig;
        final int dexCount;
        final List<String> nativeLibs;
        final String signerSha256;

        ApkInspection(String fileName, long fileSize, boolean hasXUrlConfig, boolean hasSdkConfig,
                      int dexCount, List<String> nativeLibs, String signerSha256) {
            this.fileName = fileName;
            this.fileSize = fileSize;
            this.hasXUrlConfig = hasXUrlConfig;
            this.hasSdkConfig = hasSdkConfig;
            this.dexCount = dexCount;
            this.nativeLibs = nativeLibs;
            this.signerSha256 = signerSha256;
        }

        JSONObject toJson() {
            JSONObject obj = new JSONObject();
            try {
                obj.put("fileName", fileName);
                obj.put("fileSize", fileSize);
                obj.put("hasXUrlConfig", hasXUrlConfig);
                obj.put("hasSdkConfig", hasSdkConfig);
                obj.put("dexCount", dexCount);
                obj.put("nativeLibs", new JSONArray(nativeLibs));
                obj.put("signerSha256", signerSha256);
            } catch (JSONException ignored) { }
            return obj;
        }

        String toSummary() {
            return "file=" + fileName + " (" + fileSize + " B)\n"
                + "XUrlPerfixConfig=" + hasXUrlConfig + "\n"
                + "kr_sdk_config.json=" + hasSdkConfig + "\n"
                + "rootDexCount=" + dexCount + "\n"
                + "nativeLibs=" + (nativeLibs.isEmpty() ? "none" : String.join(", ", nativeLibs)) + "\n"
                + "signerSha256=" + (signerSha256.isEmpty() ? "unverified" : signerSha256);
        }
    }

    static final class ExportResult {
        final File directory;
        final List<File> files;
        final long totalBytes;

        ExportResult(File directory, List<File> files, long totalBytes) {
            this.directory = directory;
            this.files = files;
            this.totalBytes = totalBytes;
        }
    }

    private DeveloperTools() { }

    static List<PortProbe> checkLocalPorts() {
        return checkLocalPorts(300);
    }

    static List<PortProbe> checkLocalPorts(int timeoutMs) {
        List<PortProbe> results = new ArrayList<>(LOCAL_PORTS.length);
        for (int i = 0; i < LOCAL_PORTS.length; i++) {
            int port = LOCAL_PORTS[i];
            long start = System.nanoTime();
            boolean open = probePort("127.0.0.1", port, timeoutMs);
            long elapsed = (System.nanoTime() - start) / 1_000_000L;
            results.add(new PortProbe(port, LOCAL_PORT_NAMES[i], open, elapsed));
        }
        return results;
    }

    static boolean probePort(String host, int port, int timeoutMs) {
        try (Socket socket = new Socket()) {
            socket.connect(new InetSocketAddress(host, port), timeoutMs);
            return true;
        } catch (IOException unreachable) {
            return false;
        }
    }

    static String formatPortProbes(List<PortProbe> probes) {
        StringBuilder sb = new StringBuilder();
        for (int i = 0; i < probes.size(); i++) {
            PortProbe p = probes.get(i);
            if (i > 0) sb.append('\n');
            sb.append("127.0.0.1:").append(p.port).append(" (").append(p.label).append(") -> ")
                .append(p.open ? "OPEN" : "CLOSED").append(" [").append(p.latencyMs).append(" ms]");
        }
        return sb.toString();
    }

    static JSONObject portProbesJson(List<PortProbe> probes, boolean vpnConnected, String vpnPackage) {
        JSONObject root = new JSONObject();
        JSONArray arr = new JSONArray();
        try {
            for (PortProbe p : probes) {
                JSONObject item = new JSONObject();
                item.put("port", p.port);
                item.put("label", p.label);
                item.put("open", p.open);
                item.put("latencyMs", p.latencyMs);
                arr.put(item);
            }
            root.put("ports", arr);
            root.put("vpnConnected", vpnConnected);
            root.put("vpnPackage", vpnPackage == null ? "" : vpnPackage);
        } catch (JSONException ignored) { }
        return root;
    }

    static ApkInspection inspectApk(File apk) throws IOException {
        if (apk == null || !apk.isFile()) {
            throw new IOException("APK file not found");
        }
        boolean hasXUrl = false;
        boolean hasSdk = false;
        int dexCount = 0;
        List<String> libs = new ArrayList<>();
        Set<String> interesting = Set.of(
            "libmain.so", "libanogs.so", "libanort.so", "libtersafe2.so", "libtprt.so", "libil2cpp.so"
        );
        try (ZipFile zip = new ZipFile(apk)) {
            hasXUrl = zip.getEntry(RedTideOfflinePatch.XURL_ASSET) != null;
            hasSdk = zip.getEntry(RedTideOfflinePatch.SDK_CONFIG) != null;
            var entries = zip.entries();
            while (entries.hasMoreElements()) {
                String name = entries.nextElement().getName();
                if (RedTideOfflinePatch.isDexEntry(name)) {
                    dexCount++;
                } else if (name.startsWith("lib/arm64-v8a/") && name.endsWith(".so")) {
                    String leaf = name.substring("lib/arm64-v8a/".length());
                    if (interesting.contains(leaf)) libs.add(leaf);
                }
            }
        }
        Collections.sort(libs);
        String signer = "";
        try {
            int sdk = Math.max(29, Build.VERSION.SDK_INT);
            ApkVerifier.Result res = new ApkVerifier.Builder(apk)
                .setMinCheckedPlatformVersion(sdk)
                .setMaxCheckedPlatformVersion(sdk)
                .build().verify();
            if (res.isVerified() && !res.getSignerCertificates().isEmpty()) {
                signer = OfficialApkInstaller.hexDigest(res.getSignerCertificates().get(0).getEncoded());
            }
        } catch (Exception ignored) { }
        return new ApkInspection(apk.getName(), apk.length(), hasXUrl, hasSdk, dexCount, libs, signer);
    }

    static ExportResult exportInstalledGameApks(Context context, String packageName) throws IOException {
        PackageInfo info;
        try {
            info = context.getPackageManager().getPackageInfo(packageName, 0);
        } catch (PackageManager.NameNotFoundException missing) {
            throw new IOException("Package not installed: " + packageName, missing);
        }
        ApplicationInfo app = info.applicationInfo;
        if (app == null || app.sourceDir == null) {
            throw new IOException("APK path unavailable for " + packageName);
        }
        List<File> sources = new ArrayList<>();
        sources.add(new File(app.sourceDir));
        if (app.splitSourceDirs != null) {
            for (String split : app.splitSourceDirs) {
                if (split != null) sources.add(new File(split));
            }
        }
        File baseDir = context.getExternalFilesDir("exported-apks");
        if (baseDir == null) {
            baseDir = new File(context.getCacheDir(), "exported-apks");
        }
        File targetDir = new File(baseDir, packageName);
        if (!targetDir.isDirectory() && !targetDir.mkdirs()) {
            throw new IOException("Cannot create export directory");
        }
        List<File> exported = new ArrayList<>();
        long total = 0L;
        byte[] buf = new byte[64 * 1024];
        for (File src : sources) {
            if (!src.isFile()) continue;
            File dst = new File(targetDir, src.getName());
            try (InputStream in = Files.newInputStream(src.toPath());
                 OutputStream out = Files.newOutputStream(dst.toPath())) {
                for (int n; (n = in.read(buf)) != -1; ) {
                    out.write(buf, 0, n);
                    total += n;
                }
            }
            exported.add(dst);
        }
        if (exported.isEmpty()) {
            throw new IOException("No APK files could be exported");
        }
        return new ExportResult(targetDir, exported, total);
    }

    static String localSignerSha256() {
        try {
            return OfficialApkInstaller.hexDigest(LocalSdkApk.certificate(LocalSdkApk.key()).getEncoded());
        } catch (IOException | GeneralSecurityException error) {
            return "";
        }
    }

    static String tailLog(Context context, String logName, int maxLines) throws IOException {
        if (logName == null || !ALLOWED_LOGS.contains(logName)) {
            throw new IOException("Unknown log name: " + logName);
        }
        int bound = Math.max(10, Math.min(maxLines, 300));
        File direct = new File(new File(Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_DOWNLOADS), "InfiniteLoop"), logName);
        if (direct.isFile() && direct.canRead()) {
            try (InputStream in = Files.newInputStream(direct.toPath())) {
                return LogRedaction.text(readTail(in, bound), logName);
            }
        }
        String tree = context.getSharedPreferences("setup", Context.MODE_PRIVATE).getString("logFolderUri", "");
        if (!tree.isEmpty()) {
            Uri treeUri = Uri.parse(tree);
            String docId = android.provider.DocumentsContract.getTreeDocumentId(treeUri);
            String childId = docId.endsWith("InfiniteLoop") ? docId + "/" + logName : docId + "/InfiniteLoop/" + logName;
            Uri docUri = android.provider.DocumentsContract.buildDocumentUriUsingTree(treeUri, childId);
            try (InputStream in = context.getContentResolver().openInputStream(docUri)) {
                if (in != null) {
                    return LogRedaction.text(readTail(in, bound), logName);
                }
            } catch (RuntimeException | IOException ignored) { }
        }
        throw new IOException("Log file not readable: " + logName);
    }

    static String readTail(InputStream input, int maxLines) throws IOException {
        ArrayDeque<String> lines = new ArrayDeque<>(maxLines);
        try (BufferedReader reader = new BufferedReader(new InputStreamReader(input, StandardCharsets.UTF_8))) {
            for (String line; (line = reader.readLine()) != null; ) {
                if (lines.size() == maxLines) lines.removeFirst();
                lines.addLast(line);
            }
        }
        return String.join("\n", lines);
    }

    static JSONObject dumpPreferences(Context context) {
        JSONObject root = new JSONObject();
        for (String name : PREF_FILES) {
            SharedPreferences prefs = context.getSharedPreferences(name, Context.MODE_PRIVATE);
            Map<String, ?> all = new LinkedHashMap<>(prefs.getAll());
            JSONObject section = new JSONObject();
            for (Map.Entry<String, ?> entry : all.entrySet()) {
                String k = entry.getKey();
                String lower = k.toLowerCase(java.util.Locale.ROOT);
                Object val = entry.getValue();
                if (lower.contains("pass") || lower.contains("token") || lower.contains("secret") || lower.contains("key")) {
                    val = "<redacted>";
                }
                try { section.put(k, val == null ? JSONObject.NULL : val); } catch (JSONException ignored) { }
            }
            try { root.put(name, section); } catch (JSONException ignored) { }
        }
        return root;
    }

    static String vpnSummary() {
        if (!GameProxyVpnService.isConnected()) return "disconnected";
        String pkg = GameProxyVpnService.connectedPackage();
        return pkg.isEmpty() ? "connected" : "connected -> " + pkg;
    }
}
