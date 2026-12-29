package jp.cradle.link;

import android.app.Activity;
import android.content.BroadcastReceiver;
import android.content.Context;
import android.content.Intent;
import android.content.SharedPreferences;
import android.content.pm.PackageInfo;
import android.util.Log;
import java.io.File;
import org.json.JSONArray;
import org.json.JSONException;
import org.json.JSONObject;

public final class LauncherDebugReceiver extends BroadcastReceiver {
    private static final String TAG = "CradleDebug";

    @Override
    public void onReceive(Context context, Intent intent) {
        if (context == null || intent == null || !LauncherDebugCommand.ACTION.equals(intent.getAction())) {
            return;
        }
        if (!LauncherDebug.isEnabled(context)) {
            setResultCode(Activity.RESULT_CANCELED);
            setResultData("{\"ok\":false,\"error\":\"debug_disabled\"}");
            return;
        }
        String cmd = LauncherDebugCommand.normalizeCommand(intent.getStringExtra(LauncherDebugCommand.EXTRA_CMD));
        if (cmd == null) {
            respond(false, "unknown_command", null);
            return;
        }
        switch (cmd) {
            case LauncherDebugCommand.CMD_STATUS:
                respond(true, null, buildStatus(context));
                return;
            case LauncherDebugCommand.CMD_HEALTH:
                handleHealth(context);
                return;
            case LauncherDebugCommand.CMD_LOCAL_SIGNER:
                respond(true, null, single("sha256", DeveloperTools.localSignerSha256()));
                return;
            case LauncherDebugCommand.CMD_SET_ORIGIN: {
                String origin = intent.getStringExtra(LauncherDebugCommand.EXTRA_ORIGIN);
                if (!LauncherDebug.setPatchOrigin(context, origin)) {
                    respond(false, "invalid_origin", null);
                    return;
                }
                respond(true, null, single("origin", LauncherDebug.patchOrigin(context)));
                return;
            }
            case LauncherDebugCommand.CMD_SET_PATCH_MODE: {
                String mode = intent.getStringExtra(LauncherDebugCommand.EXTRA_MODE);
                if (!LauncherDebug.setPatchMode(context, mode)) {
                    respond(false, "invalid_patch_mode", null);
                    return;
                }
                respond(true, null, single("patchMode", LauncherDebug.patchMode(context)));
                return;
            }
            case LauncherDebugCommand.CMD_SET_DEBUGGABLE: {
                boolean enabled = intent.getBooleanExtra(LauncherDebugCommand.EXTRA_ENABLED, false);
                context.getSharedPreferences("setup", Context.MODE_PRIVATE).edit()
                    .putBoolean("localDebugMode", enabled).apply();
                respond(true, null, single("debuggable", enabled));
                return;
            }
            case LauncherDebugCommand.CMD_SET_RELAY_TRACE: {
                boolean enabled = intent.getBooleanExtra(LauncherDebugCommand.EXTRA_ENABLED, false);
                LauncherDebug.setRelayTrace(context, enabled);
                respond(true, null, single("relayTrace", enabled));
                return;
            }
            case LauncherDebugCommand.CMD_SET_RELAY_HTTPS: {
                boolean enabled = intent.getBooleanExtra(LauncherDebugCommand.EXTRA_ENABLED, false);
                LauncherDebug.setRelayHttps(context, enabled);
                respond(true, null, single("relayHttps", enabled));
                return;
            }
            case LauncherDebugCommand.CMD_SET_UPDATE_REPO: {
                String repo = intent.getStringExtra(LauncherDebugCommand.EXTRA_REPO);
                if (!LauncherDebug.setUpdateRepoOverride(context, repo)) {
                    respond(false, "invalid_repo", null);
                    return;
                }
                respond(true, null, single("updateRepoOverride", LauncherDebug.updateRepoOverride(context)));
                return;
            }
            case LauncherDebugCommand.CMD_DUMP_PREFS:
                respond(true, null, DeveloperTools.dumpPreferences(context));
                return;
            case LauncherDebugCommand.CMD_RESET_FLAGS:
                LauncherDebug.resetLauncherFlags(context);
                respond(true, null, single("reset", true));
                return;
            case LauncherDebugCommand.CMD_TAIL_LOG: {
                String logName = intent.getStringExtra(LauncherDebugCommand.EXTRA_NAME);
                int lines = intent.getIntExtra(LauncherDebugCommand.EXTRA_LINES, 80);
                try {
                    String content = DeveloperTools.tailLog(context, logName, lines);
                    respond(true, null, single("content", content));
                } catch (Exception error) {
                    respond(false, ErrorHints.describe(error), null);
                }
                return;
            }
            case LauncherDebugCommand.CMD_INSPECT_APK:
                handleInspectApk(intent);
                return;
            case LauncherDebugCommand.CMD_EXPORT_GAME_APK:
                handleExportGameApk(context, intent);
                return;
            case LauncherDebugCommand.CMD_CLEAR_CACHE: {
                int removed = clearLauncherCache(context);
                respond(true, null, single("removed", removed));
                return;
            }
            case LauncherDebugCommand.CMD_ABANDON_INSTALL: {
                SharedPreferences prefs = context.getSharedPreferences("official-apk", Context.MODE_PRIVATE);
                int session = prefs.getInt("session", -1);
                if (session >= 0) {
                    OfficialApkInstaller.abandon(context, session);
                }
                prefs.edit().remove("session").remove("staged").apply();
                respond(true, null, single("abandonedSession", session));
                return;
            }
            case LauncherDebugCommand.CMD_DISABLE_DEBUG:
                LauncherDebug.setEnabled(context, false);
                respond(true, null, single("debugEnabled", false));
                return;
            case LauncherDebugCommand.CMD_PATCH_APK:
                handleHeadlessPatch(context, intent);
                return;
            default:
                forwardToActivity(context, cmd, intent);
                respond(true, null, single("forwarded", cmd));
        }
    }

    private void handleHealth(Context context) {
        PendingResult pending = goAsync();
        new Thread(() -> {
            try {
                var probes = DeveloperTools.checkLocalPorts();
                JSONObject data = DeveloperTools.portProbesJson(
                    probes, GameProxyVpnService.isConnected(), GameProxyVpnService.connectedPackage());
                String body = wrap(true, null, data);
                Log.i(TAG, body);
                pending.setResultCode(Activity.RESULT_OK);
                pending.setResultData(body);
            } catch (Exception error) {
                String body = wrap(false, ErrorHints.describe(error), null);
                pending.setResultCode(Activity.RESULT_CANCELED);
                pending.setResultData(body);
            } finally {
                pending.finish();
            }
        }, "cradle-adb-health").start();
    }

    private void handleInspectApk(Intent intent) {
        String inputPath = intent.getStringExtra(LauncherDebugCommand.EXTRA_INPUT);
        if (inputPath == null || inputPath.trim().isEmpty()) {
            respond(false, "missing_input", null);
            return;
        }
        File file = new File(inputPath);
        if (!file.isFile()) {
            respond(false, "input_not_found", null);
            return;
        }
        PendingResult pending = goAsync();
        new Thread(() -> {
            try {
                DeveloperTools.ApkInspection inspection = DeveloperTools.inspectApk(file);
                String body = wrap(true, null, inspection.toJson());
                Log.i(TAG, body);
                pending.setResultCode(Activity.RESULT_OK);
                pending.setResultData(body);
            } catch (Exception error) {
                String body = wrap(false, ErrorHints.describe(error), null);
                pending.setResultCode(Activity.RESULT_CANCELED);
                pending.setResultData(body);
            } finally {
                pending.finish();
            }
        }, "cradle-adb-inspect").start();
    }

    private void handleExportGameApk(Context context, Intent intent) {
        String region = LauncherDebugCommand.normalizeRegion(intent.getStringExtra(LauncherDebugCommand.EXTRA_REGION));
        if (region == null) {
            region = context.getSharedPreferences("setup", Context.MODE_PRIVATE).getString("region", "JP");
        }
        String pkg = resolveInstalledRegionPackage(context, region);
        if (pkg == null) {
            respond(false, "game_not_installed", null);
            return;
        }
        PendingResult pending = goAsync();
        new Thread(() -> {
            try {
                DeveloperTools.ExportResult res = DeveloperTools.exportInstalledGameApks(context, pkg);
                JSONObject data = new JSONObject();
                data.put("package", pkg);
                data.put("directory", res.directory.getAbsolutePath());
                data.put("totalBytes", res.totalBytes);
                JSONArray files = new JSONArray();
                for (File f : res.files) files.put(f.getAbsolutePath());
                data.put("files", files);
                String body = wrap(true, null, data);
                Log.i(TAG, body);
                pending.setResultCode(Activity.RESULT_OK);
                pending.setResultData(body);
            } catch (Exception error) {
                String body = wrap(false, ErrorHints.describe(error), null);
                pending.setResultCode(Activity.RESULT_CANCELED);
                pending.setResultData(body);
            } finally {
                pending.finish();
            }
        }, "cradle-adb-export").start();
    }

    private static String resolveInstalledRegionPackage(Context context, String region) {
        for (String candidate : ClientPackages.KNOWN_BUILDS) {
            if (region.equals(ClientPackages.region(candidate))) {
                try {
                    context.getPackageManager().getPackageInfo(candidate, 0);
                    return candidate;
                } catch (Exception ignored) { }
            }
        }
        return null;
    }

    private void handleHeadlessPatch(Context context, Intent intent) {
        String inputPath = intent.getStringExtra(LauncherDebugCommand.EXTRA_INPUT);
        String outputPath = intent.getStringExtra(LauncherDebugCommand.EXTRA_OUTPUT);
        String rawOrigin = intent.getStringExtra(LauncherDebugCommand.EXTRA_ORIGIN);
        boolean sign = intent.getBooleanExtra(LauncherDebugCommand.EXTRA_SIGN, true);
        if (inputPath == null || outputPath == null || inputPath.trim().isEmpty() || outputPath.trim().isEmpty()) {
            respond(false, "missing_input_or_output", null);
            return;
        }
        String origin = rawOrigin == null || rawOrigin.trim().isEmpty()
            ? LauncherDebug.patchOrigin(context)
            : LauncherDebug.normalizeOrigin(rawOrigin);
        if (origin == null) {
            respond(false, "invalid_origin", null);
            return;
        }
        File inputFile = new File(inputPath);
        File outputFile = new File(outputPath);
        if (!inputFile.isFile()) {
            respond(false, "input_not_found", null);
            return;
        }
        PendingResult pending = goAsync();
        new Thread(() -> {
            File unsigned = null;
            try {
                File target = sign ? File.createTempFile("adb-redtide-", ".apk", context.getCacheDir()) : outputFile;
                if (sign) unsigned = target;
                RedTideOfflinePatch.Report report = RedTideOfflinePatch.patchApk(inputFile, target, origin);
                if (!report.modified) {
                    throw new java.io.IOException("No patchable RedTide entries found in APK");
                }
                if (sign) {
                    LocalSdkApk.sign(target, outputFile, LocalSdkApk.key());
                }
                JSONObject data = new JSONObject();
                data.put("output", outputFile.getAbsolutePath());
                data.put("origin", origin);
                data.put("signed", sign);
                data.put("patchedXUrl", report.patchedXUrl);
                data.put("patchedSdk", report.patchedSdk);
                data.put("patchedDexCount", report.patchedDexCount);
                String body = wrap(true, null, data);
                Log.i(TAG, body);
                pending.setResultCode(Activity.RESULT_OK);
                pending.setResultData(body);
            } catch (Exception error) {
                String body = wrap(false, ErrorHints.describe(error), null);
                Log.e(TAG, body, error);
                pending.setResultCode(Activity.RESULT_CANCELED);
                pending.setResultData(body);
            } finally {
                if (unsigned != null) unsigned.delete();
                pending.finish();
            }
        }, "cradle-adb-patch").start();
    }

    private void forwardToActivity(Context context, String cmd, Intent source) {
        Intent launch = new Intent(context, MainActivity.class);
        launch.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK | Intent.FLAG_ACTIVITY_SINGLE_TOP | Intent.FLAG_ACTIVITY_REORDER_TO_FRONT);
        launch.putExtra(LauncherDebugCommand.EXTRA_INTERNAL_CMD, cmd);
        String screen = LauncherDebugCommand.normalizeScreen(source.getStringExtra(LauncherDebugCommand.EXTRA_SCREEN));
        if (screen != null) launch.putExtra(LauncherDebugCommand.EXTRA_SCREEN, screen);
        String region = LauncherDebugCommand.normalizeRegion(source.getStringExtra(LauncherDebugCommand.EXTRA_REGION));
        if (region != null) launch.putExtra(LauncherDebugCommand.EXTRA_REGION, region);
        context.startActivity(launch);
    }

    static int clearLauncherCache(Context context) {
        File cache = context.getCacheDir();
        if (cache == null || !cache.isDirectory()) return 0;
        File[] files = cache.listFiles();
        if (files == null) return 0;
        int removed = 0;
        for (File f : files) {
            String name = f.getName();
            if (name.startsWith("official-") || name.startsWith("local-") || name.startsWith("cradle-sign-") || name.startsWith("adb-redtide-")) {
                if (f.isFile() && f.delete()) removed++;
            }
        }
        return removed;
    }

    static JSONObject buildStatus(Context context) {
        JSONObject obj = new JSONObject();
        try {
            SharedPreferences setup = context.getSharedPreferences("setup", Context.MODE_PRIVATE);
            String region = setup.getString("region", "JP");
            obj.put("debugEnabled", LauncherDebug.isEnabled(context));
            obj.put("verboseLogging", LauncherDebug.verboseLogging(context));
            obj.put("patchMode", LauncherDebug.patchMode(context));
            obj.put("patchOrigin", LauncherDebug.patchOrigin(context));
            obj.put("relayTrace", LauncherDebug.relayTrace(context));
            obj.put("relayHttps", LauncherDebug.relayHttps(context));
            obj.put("updateRepoOverride", LauncherDebug.updateRepoOverride(context));
            obj.put("apkDebuggable", LocalSdkApk.debugModeEnabled(context));
            obj.put("vpn", DeveloperTools.vpnSummary());
            obj.put("region", region);
            obj.put("runtimeVersion", setup.getString("runtimeVersion", ""));
            obj.put("serverRevision", setup.getString("serverRevision", ""));
            PackageInfo self = context.getPackageManager().getPackageInfo(context.getPackageName(), 0);
            obj.put("launcherVersion", self.versionName == null ? "" : self.versionName);
            obj.put("launcherCode", self.getLongVersionCode());
        } catch (Exception ignored) { }
        return obj;
    }

    private void respond(boolean ok, String error, JSONObject data) {
        String body = wrap(ok, error, data);
        Log.i(TAG, body);
        setResultCode(ok ? Activity.RESULT_OK : Activity.RESULT_CANCELED);
        setResultData(body);
    }

    private static JSONObject single(String key, Object value) {
        JSONObject obj = new JSONObject();
        try { obj.put(key, value); } catch (JSONException ignored) { }
        return obj;
    }

    private static String wrap(boolean ok, String error, JSONObject data) {
        JSONObject root = new JSONObject();
        try {
            root.put("ok", ok);
            if (error != null) root.put("error", error);
            if (data != null) root.put("data", data);
        } catch (JSONException ignored) { }
        return root.toString();
    }
}
