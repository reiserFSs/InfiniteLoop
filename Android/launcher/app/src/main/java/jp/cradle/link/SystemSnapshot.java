package jp.cradle.link;

import android.app.ActivityManager;
import android.app.NotificationManager;
import android.app.usage.UsageStatsManager;
import android.content.Context;
import android.content.Intent;
import android.content.IntentFilter;
import android.content.pm.ApplicationInfo;
import android.content.pm.InstallSourceInfo;
import android.content.pm.PackageInfo;
import android.content.pm.PackageManager;
import android.content.pm.PermissionInfo;
import android.content.pm.Signature;
import android.content.res.Configuration;
import android.hardware.display.DisplayManager;
import android.net.ConnectivityManager;
import android.net.Network;
import android.net.NetworkCapabilities;
import android.os.BatteryManager;
import android.os.Build;
import android.os.Environment;
import android.os.PowerManager;
import android.os.StatFs;
import android.os.SystemClock;
import android.os.storage.StorageManager;
import android.provider.Settings;
import android.util.DisplayMetrics;
import android.view.Display;

import java.io.File;
import java.io.FileInputStream;
import java.io.InputStream;
import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.text.SimpleDateFormat;
import java.util.ArrayList;
import java.util.Date;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.TimeZone;

/**
 * The state of the phone that decides whether the launcher, Termux and the game can work: versions, installers, memory,
 * storage, battery and power limits, network kind, display and locale. Logged at every process start and added to Export
 * Logs. Every query is guarded: a vendor that throws or a missing permission shows up as one "unavailable" entry.
 *
 * <p>Nothing here identifies the phone or its owner: no build fingerprint, serial, IMEI, phone number, account, network name
 * or address.
 */
final class SystemSnapshot {
    static final String TERMUX_RUN_COMMAND = "com.termux.permission.RUN_COMMAND";

    private SystemSnapshot() { }

    /** Every package the launcher deals with: itself, Termux, Shizuku and the known game builds. */
    static List<String> watchedPackages(Context context) {
        List<String> packages = new ArrayList<>();
        packages.add(context.getPackageName());
        packages.add(TermuxCommands.PACKAGE);
        packages.add(Dependencies.Kind.SHIZUKU.packageName);
        for (String build : ClientPackages.KNOWN_BUILDS) packages.add(build);
        return packages;
    }

    /** The whole snapshot as text, one "section: facts" line each. Safe to call on any thread; takes some milliseconds. */
    static String text(Context context) {
        Context app = context.getApplicationContext() == null ? context : context.getApplicationContext();
        StringBuilder text = new StringBuilder("=== system snapshot ").append(time(System.currentTimeMillis())).append(" ===\n");
        section(text, "process", () -> process(app));
        section(text, "device", SystemSnapshot::device);
        section(text, "android", () -> android(app));
        section(text, "locale", () -> locale(app));
        section(text, "display", () -> display(app));
        section(text, "memory", () -> memory(app));
        section(text, "cpu", SystemSnapshot::cpu);
        section(text, "storage", () -> storage(app));
        section(text, "battery", () -> battery(app));
        section(text, "power", () -> power(app));
        section(text, "network", () -> network(app));
        section(text, "settings", () -> settings(app));
        section(text, "permissions", () -> permissions(app));
        for (String name : watchedPackages(app)) {
            String line = packageLine(app, name);
            if (line != null) text.append("package ").append(name).append(": ").append(line).append('\n');
        }
        text.append("packages not installed: ").append(missing(app)).append('\n');
        return text.toString();
    }

    interface Part {
        String get() throws Exception;
    }

    private static void section(StringBuilder text, String name, Part part) {
        String value;
        try {
            value = part.get();
        } catch (Throwable error) {
            value = "unavailable (" + error.getClass().getSimpleName() + ": " + error.getMessage() + ")";
        }
        text.append(name).append(": ").append(value).append('\n');
    }

    /** Runs one query; its failure becomes text instead of an exception. */
    static String safe(Part part) {
        try {
            String value = part.get();
            return value == null ? "null" : value;
        } catch (Throwable error) {
            return "unavailable (" + error.getClass().getSimpleName() + ")";
        }
    }

    static String time(long millis) {
        if (millis <= 0) return "unknown";
        return new SimpleDateFormat("yyyy-MM-dd HH:mm:ss.SSSZ", Locale.ROOT).format(new Date(millis));
    }

    private static String process(Context app) {
        long started = android.os.Process.getStartElapsedRealtime();
        StringBuilder text = new StringBuilder();
        text.append("name=").append(safe(android.app.Application::getProcessName))
            .append(" pid=").append(android.os.Process.myPid())
            .append(" appUid=").append(android.os.Process.myUid())
            .append(" profile=").append(android.os.Process.myUserHandle())
            .append(" 64bit=").append(android.os.Process.is64Bit())
            .append(" age=").append(SystemClock.elapsedRealtime() - started).append("ms")
            .append(" cpu=").append(android.os.Process.getElapsedCpuTime()).append("ms")
            .append(" threads=").append(Thread.activeCount());
        text.append(" state=").append(safe(() -> {
            ActivityManager.RunningAppProcessInfo info = new ActivityManager.RunningAppProcessInfo();
            ActivityManager.getMyMemoryState(info);
            return SystemNames.importance(info.importance) + " lru=" + info.lru + " lastTrim=" + info.lastTrimLevel
                + " reasonCode=" + info.importanceReasonCode;
        }));
        return text.toString();
    }

    private static String device() {
        StringBuilder text = new StringBuilder();
        text.append(Build.MANUFACTURER).append(" / ").append(Build.BRAND).append(" ").append(Build.MODEL)
            .append(" device=").append(Build.DEVICE).append(" product=").append(Build.PRODUCT)
            .append(" board=").append(Build.BOARD).append(" hardware=").append(Build.HARDWARE);
        if (Build.VERSION.SDK_INT >= 31) {
            text.append(" soc=").append(Build.SOC_MANUFACTURER).append(" ").append(Build.SOC_MODEL);
        }
        text.append(" abis=").append(String.join(",", Build.SUPPORTED_ABIS))
            .append(" kernel=").append(System.getProperty("os.version"))
            .append(" vm=").append(System.getProperty("java.vm.version"));
        return text.toString();
    }

    private static String android(Context app) {
        StringBuilder text = new StringBuilder();
        text.append(Build.VERSION.RELEASE).append(" (API ").append(Build.VERSION.SDK_INT);
        if (Build.VERSION.PREVIEW_SDK_INT != 0) text.append(" preview ").append(Build.VERSION.PREVIEW_SDK_INT);
        text.append(") patch=").append(Build.VERSION.SECURITY_PATCH)
            .append(" build=").append(Build.ID).append(" ").append(Build.TYPE)
            .append(" uptime=").append(SystemClock.elapsedRealtime() / 1000).append("s");
        text.append(" incremental=").append(Build.VERSION.INCREMENTAL);
        text.append(" userUnlocked=").append(safe(() -> String.valueOf(
            app.getSystemService(android.os.UserManager.class).isUserUnlocked())));
        if (Build.VERSION.SDK_INT >= 30) {
            text.append(" workProfile=").append(safe(() -> String.valueOf(
                app.getSystemService(android.os.UserManager.class).isManagedProfile())));
        }
        text.append(" webview=").append(safe(() -> {
            PackageInfo webview = android.webkit.WebView.getCurrentWebViewPackage();
            return webview == null ? "none" : webview.packageName + " " + webview.versionName;
        }));
        return text.toString();
    }

    private static String locale(Context app) {
        Configuration configuration = app.getResources().getConfiguration();
        StringBuilder text = new StringBuilder();
        text.append("system=").append(android.os.LocaleList.getDefault().toLanguageTags())
            .append(" app=").append(configuration.getLocales().toLanguageTags());
        if (Build.VERSION.SDK_INT >= 33) {
            text.append(" perApp=").append(safe(() -> app.getSystemService(android.app.LocaleManager.class)
                .getApplicationLocales().toLanguageTags()));
        }
        TimeZone zone = TimeZone.getDefault();
        int offset = zone.getOffset(System.currentTimeMillis()) / 60000;
        text.append(" zone=").append(zone.getID()).append(" (UTC").append(offset < 0 ? "-" : "+")
            .append(String.format(Locale.ROOT, "%02d:%02d", Math.abs(offset) / 60, Math.abs(offset) % 60)).append(")")
            .append(" 24h=").append(safe(() -> String.valueOf(android.text.format.DateFormat.is24HourFormat(app))));
        return text.toString();
    }

    private static String display(Context app) {
        Configuration configuration = app.getResources().getConfiguration();
        DisplayMetrics metrics = app.getResources().getDisplayMetrics();
        StringBuilder text = new StringBuilder();
        text.append(metrics.widthPixels).append("x").append(metrics.heightPixels).append("px")
            .append(" dpi=").append(metrics.densityDpi).append(" stableDpi=").append(DisplayMetrics.DENSITY_DEVICE_STABLE)
            .append(" dp=").append(configuration.screenWidthDp).append("x").append(configuration.screenHeightDp)
            .append(" sw=").append(configuration.smallestScreenWidthDp)
            .append(" fontScale=").append(configuration.fontScale)
            .append(" night=").append(SystemNames.nightMode(configuration.uiMode))
            .append(" orientation=").append(SystemNames.orientation(configuration.orientation));
        text.append(" refresh=").append(safe(() -> {
            Display display = app.getSystemService(DisplayManager.class).getDisplay(Display.DEFAULT_DISPLAY);
            if (display == null) return "no display";
            Display.Mode mode = display.getMode();
            return String.format(Locale.ROOT, "%.1fHz panel=%dx%d modes=%d", display.getRefreshRate(),
                mode.getPhysicalWidth(), mode.getPhysicalHeight(), display.getSupportedModes().length);
        }));
        return text.toString();
    }

    private static String memory(Context app) {
        ActivityManager activities = app.getSystemService(ActivityManager.class);
        ActivityManager.MemoryInfo info = new ActivityManager.MemoryInfo();
        activities.getMemoryInfo(info);
        Runtime runtime = Runtime.getRuntime();
        StringBuilder text = new StringBuilder();
        text.append("ram=").append(SystemNames.bytes(info.totalMem))
            .append(" available=").append(SystemNames.bytes(info.availMem))
            .append(" lowThreshold=").append(SystemNames.bytes(info.threshold))
            .append(" low=").append(info.lowMemory)
            .append(" class=").append(activities.getMemoryClass()).append("MB")
            .append(" largeClass=").append(activities.getLargeMemoryClass()).append("MB")
            .append(" lowRamDevice=").append(activities.isLowRamDevice())
            .append(" heap=").append(SystemNames.bytes(runtime.totalMemory() - runtime.freeMemory()))
            .append("/").append(SystemNames.bytes(runtime.maxMemory()))
            .append(" native=").append(SystemNames.bytes(android.os.Debug.getNativeHeapAllocatedSize()))
            .append(" glEs=").append(safe(() -> activities.getDeviceConfigurationInfo().getGlEsVersion()));
        text.append(" ").append(safe(() -> SystemNames.meminfo(readSmall(new File("/proc/meminfo"), 16384),
            "MemAvailable", "Cached", "SwapTotal", "SwapFree")));
        return text.toString();
    }

    private static String cpu() {
        StringBuilder text = new StringBuilder();
        int cores = Runtime.getRuntime().availableProcessors();
        text.append("cores=").append(cores).append(" maxMHz=");
        StringBuilder frequencies = new StringBuilder();
        for (int index = 0; index < Math.min(cores, 16); index++) {
            int core = index;
            String value = safe(() -> {
                String khz = readSmall(new File("/sys/devices/system/cpu/cpu" + core + "/cpufreq/cpuinfo_max_freq"), 64).trim();
                return String.valueOf(Long.parseLong(khz) / 1000);
            });
            if (frequencies.length() > 0) frequencies.append(",");
            frequencies.append(value.startsWith("unavailable") ? "?" : value);
        }
        return text.append(frequencies).toString();
    }

    private static String storage(Context app) {
        StringBuilder text = new StringBuilder();
        text.append("files ").append(space(app.getFilesDir()))
            .append("; cache ").append(space(app.getCacheDir()))
            .append("; shared ").append(safe(() -> Environment.getExternalStorageState() + " "
                + space(Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_DOWNLOADS))));
        text.append("; allocatable=").append(safe(() -> {
            StorageManager storage = app.getSystemService(StorageManager.class);
            return SystemNames.bytes(storage.getAllocatableBytes(StorageManager.UUID_DEFAULT));
        }));
        text.append(" logs=").append(SystemNames.bytes(folderSize(new File(app.getFilesDir(), "logs"))));
        return text.toString();
    }

    static String space(File folder) {
        return safe(() -> {
            if (folder == null) return "none";
            StatFs stat = new StatFs(folder.getPath());
            return SystemNames.bytes(stat.getAvailableBytes()) + " free of " + SystemNames.bytes(stat.getTotalBytes());
        });
    }

    private static long folderSize(File folder) {
        File[] files = folder.listFiles();
        if (files == null) return 0;
        long total = 0;
        for (File file : files) total += file.isFile() ? file.length() : 0;
        return total;
    }

    static String battery(Context app) {
        Intent battery = app.registerReceiver(null, new IntentFilter(Intent.ACTION_BATTERY_CHANGED));
        if (battery == null) return "no battery broadcast";
        return describeBattery(battery);
    }

    static String describeBattery(Intent battery) {
        int percent = SystemNames.percent(battery.getIntExtra(BatteryManager.EXTRA_LEVEL, -1),
            battery.getIntExtra(BatteryManager.EXTRA_SCALE, -1));
        int temperature = battery.getIntExtra(BatteryManager.EXTRA_TEMPERATURE, Integer.MIN_VALUE);
        return percent + "% " + SystemNames.batteryStatus(battery.getIntExtra(BatteryManager.EXTRA_STATUS, 1))
            + " " + SystemNames.plugged(battery.getIntExtra(BatteryManager.EXTRA_PLUGGED, 0))
            + " health=" + SystemNames.batteryHealth(battery.getIntExtra(BatteryManager.EXTRA_HEALTH, 1))
            + " temp=" + (temperature == Integer.MIN_VALUE ? "?" : String.format(Locale.ROOT, "%.1fC", temperature / 10.0))
            + " voltage=" + battery.getIntExtra(BatteryManager.EXTRA_VOLTAGE, -1) + "mV";
    }

    static String power(Context app) {
        PowerManager power = app.getSystemService(PowerManager.class);
        StringBuilder text = new StringBuilder();
        text.append("saver=").append(safe(() -> String.valueOf(power.isPowerSaveMode())))
            .append(" locationSaver=").append(safe(() -> String.valueOf(power.getLocationPowerSaveMode())))
            .append(" idle=").append(safe(() -> String.valueOf(power.isDeviceIdleMode())))
            .append(" interactive=").append(safe(() -> String.valueOf(power.isInteractive())))
            .append(" thermal=").append(safe(() -> SystemNames.thermalStatus(power.getCurrentThermalStatus())));
        if (Build.VERSION.SDK_INT >= 30) {
            text.append(" headroom10s=").append(safe(() -> String.format(Locale.ROOT, "%.2f", power.getThermalHeadroom(10))));
        }
        text.append(" unrestrictedBattery(self)=").append(safe(() -> String.valueOf(
                power.isIgnoringBatteryOptimizations(app.getPackageName()))))
            .append(" unrestrictedBattery(termux)=").append(safe(() -> String.valueOf(
                power.isIgnoringBatteryOptimizations(TermuxCommands.PACKAGE))));
        text.append(" backgroundRestricted=").append(safe(() -> String.valueOf(
            app.getSystemService(ActivityManager.class).isBackgroundRestricted())));
        text.append(" standby=").append(safe(() -> SystemNames.standbyBucket(
            app.getSystemService(UsageStatsManager.class).getAppStandbyBucket())));
        return text.toString();
    }

    static String network(Context app) {
        ConnectivityManager connectivity = app.getSystemService(ConnectivityManager.class);
        StringBuilder text = new StringBuilder();
        text.append("dataSaver=").append(safe(() -> SystemNames.dataSaver(connectivity.getRestrictBackgroundStatus())));
        text.append(" default=").append(safe(() -> {
            Network active = connectivity.getActiveNetwork();
            if (active == null) return "none";
            return describe(connectivity.getNetworkCapabilities(active));
        }));
        text.append(" vpnPresent=").append(safe(() -> {
            for (Network network : connectivity.getAllNetworks()) {
                NetworkCapabilities capabilities = connectivity.getNetworkCapabilities(network);
                if (capabilities != null && capabilities.hasTransport(NetworkCapabilities.TRANSPORT_VPN)) return "true";
            }
            return "false";
        }));
        text.append(" airplane=").append(safe(() -> String.valueOf(
            Settings.Global.getInt(app.getContentResolver(), Settings.Global.AIRPLANE_MODE_ON, 0) != 0)));
        text.append(" privateDns=").append(safe(() -> {
            String mode = Settings.Global.getString(app.getContentResolver(), "private_dns_mode");
            return mode == null ? "default" : mode;
        }));
        return text.toString();
    }

    /** Kind and quality of a network, never its name or addresses. */
    static String describe(NetworkCapabilities capabilities) {
        if (capabilities == null) return "no capabilities";
        StringBuilder text = new StringBuilder();
        StringBuilder transports = new StringBuilder();
        for (int transport = 0; transport <= 10; transport++) {
            if (!capabilities.hasTransport(transport)) continue;
            if (transports.length() > 0) transports.append("+");
            transports.append(SystemNames.transport(transport));
        }
        text.append(transports.length() == 0 ? "no-transport" : transports.toString())
            .append(capabilities.hasCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET) ? " internet" : " NO-INTERNET")
            .append(capabilities.hasCapability(NetworkCapabilities.NET_CAPABILITY_VALIDATED) ? " validated" : " NOT-VALIDATED")
            .append(capabilities.hasCapability(NetworkCapabilities.NET_CAPABILITY_CAPTIVE_PORTAL) ? " captive-portal" : "")
            .append(capabilities.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_METERED) ? " unmetered" : " metered")
            .append(capabilities.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_SUSPENDED) ? "" : " SUSPENDED")
            .append(capabilities.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_ROAMING) ? "" : " roaming")
            .append(capabilities.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN) ? "" : " via-vpn");
        if (Build.VERSION.SDK_INT >= 30
            && capabilities.hasCapability(NetworkCapabilities.NET_CAPABILITY_TEMPORARILY_NOT_METERED)) {
            text.append(" temporarily-unmetered");
        }
        return text.toString();
    }

    private static String settings(Context app) {
        android.content.ContentResolver resolver = app.getContentResolver();
        StringBuilder text = new StringBuilder();
        text.append("autoTime=").append(safe(() -> String.valueOf(Settings.Global.getInt(resolver, Settings.Global.AUTO_TIME, -1))))
            .append(" autoZone=").append(safe(() -> String.valueOf(Settings.Global.getInt(resolver, Settings.Global.AUTO_TIME_ZONE, -1))))
            .append(" dontKeepActivities=").append(safe(() -> String.valueOf(
                Settings.Global.getInt(resolver, Settings.Global.ALWAYS_FINISH_ACTIVITIES, 0))))
            .append(" animator=").append(safe(() -> String.valueOf(
                Settings.Global.getFloat(resolver, Settings.Global.ANIMATOR_DURATION_SCALE, 1f))))
            .append(" developerOptions=").append(safe(() -> String.valueOf(
                Settings.Global.getInt(resolver, Settings.Global.DEVELOPMENT_SETTINGS_ENABLED, 0))))
            .append(" usbDebugging=").append(safe(() -> String.valueOf(Settings.Global.getInt(resolver, Settings.Global.ADB_ENABLED, 0))))
            .append(" installUnknown=").append(safe(() -> String.valueOf(app.getPackageManager().canRequestPackageInstalls())));
        if (Build.VERSION.SDK_INT >= 30) {
            text.append(" allFilesAccess=").append(safe(() -> String.valueOf(Environment.isExternalStorageManager())))
                .append(" exemptFromUnusedAppReset=").append(safe(() -> String.valueOf(
                    app.getPackageManager().isAutoRevokeWhitelisted())));
        }
        return text.toString();
    }

    private static String permissions(Context app) {
        StringBuilder text = new StringBuilder();
        text.append("termuxRunCommand=").append(granted(app, TERMUX_RUN_COMMAND))
            .append(" (").append(safe(() -> {
                PermissionInfo info = app.getPackageManager().getPermissionInfo(TERMUX_RUN_COMMAND, 0);
                return "defined by " + info.packageName + " protection=" + info.getProtection();
            })).append(")");
        if (Build.VERSION.SDK_INT >= 33) text.append(" postNotifications=").append(granted(app, "android.permission.POST_NOTIFICATIONS"));
        text.append(" notificationsEnabled=").append(safe(() -> String.valueOf(
                app.getSystemService(NotificationManager.class).areNotificationsEnabled())))
            .append(" readLogs=").append(granted(app, "android.permission.READ_LOGS"))
            .append(" networkState=").append(granted(app, "android.permission.ACCESS_NETWORK_STATE"));
        return text.toString();
    }

    private static String granted(Context app, String permission) {
        return safe(() -> app.checkSelfPermission(permission) == PackageManager.PERMISSION_GRANTED ? "granted" : "denied");
    }

    /** One installed package in detail, or null when it is not installed. */
    static String packageLine(Context app, String name) {
        PackageManager packages = app.getPackageManager();
        PackageInfo info;
        try {
            info = packages.getPackageInfo(name, 0);
        } catch (PackageManager.NameNotFoundException missing) {
            return null;
        } catch (RuntimeException error) {
            return "unavailable (" + error.getClass().getSimpleName() + ")";
        }
        StringBuilder text = new StringBuilder();
        text.append(info.versionName).append(" (").append(info.getLongVersionCode()).append(")")
            .append(" installed=").append(time(info.firstInstallTime))
            .append(" updated=").append(time(info.lastUpdateTime));
        ApplicationInfo application = info.applicationInfo;
        if (application != null) {
            text.append(" targetSdk=").append(application.targetSdkVersion)
                .append(" minSdk=").append(application.minSdkVersion)
                .append(" enabled=").append(application.enabled);
            if ((application.flags & ApplicationInfo.FLAG_STOPPED) != 0) text.append(" STOPPED");
            if ((application.flags & ApplicationInfo.FLAG_SUSPENDED) != 0) text.append(" SUSPENDED");
            if ((application.flags & ApplicationInfo.FLAG_DEBUGGABLE) != 0) text.append(" debuggable");
            if ((application.flags & ApplicationInfo.FLAG_SYSTEM) != 0) text.append(" system");
            if ((application.flags & ApplicationInfo.FLAG_UPDATED_SYSTEM_APP) != 0) text.append(" updated-system");
            if ((application.flags & ApplicationInfo.FLAG_EXTERNAL_STORAGE) != 0) text.append(" on-sd-card");
            text.append(" abi=").append(application.nativeLibraryDir == null ? "none"
                : new File(application.nativeLibraryDir).getName());
            text.append(" splits=").append(application.splitSourceDirs == null ? 0 : application.splitSourceDirs.length);
        }
        text.append(" setting=").append(safe(() -> SystemNames.enabledSetting(packages.getApplicationEnabledSetting(name))));
        text.append(" installer=").append(installer(packages, name));
        if (name.equals(app.getPackageName()) || name.equals(TermuxCommands.PACKAGE)
            || name.equals(Dependencies.Kind.SHIZUKU.packageName)) {
            text.append(" signer=").append(safe(() -> signer(packages, name)));
        }
        return text.toString();
    }

    private static String installer(PackageManager packages, String name) {
        return safe(() -> {
            if (Build.VERSION.SDK_INT >= 30) {
                InstallSourceInfo source = packages.getInstallSourceInfo(name);
                String text = source.getInstallingPackageName() + " (initiated by " + source.getInitiatingPackageName() + ")";
                if (Build.VERSION.SDK_INT >= 33) text += " source=" + source.getPackageSource();
                return text;
            }
            @SuppressWarnings("deprecation")
            String installer = packages.getInstallerPackageName(name);
            return String.valueOf(installer);
        });
    }

    /** The first 8 bytes of the signing certificate's SHA-256: tells an F-Droid Termux from a GitHub or Play one. */
    private static String signer(PackageManager packages, String name) throws Exception {
        PackageInfo info = packages.getPackageInfo(name, PackageManager.GET_SIGNING_CERTIFICATES);
        if (info.signingInfo == null) return "none";
        Signature[] signers = info.signingInfo.hasMultipleSigners() ? info.signingInfo.getApkContentsSigners()
            : info.signingInfo.getSigningCertificateHistory();
        if (signers == null || signers.length == 0) return "none";
        byte[] digest = MessageDigest.getInstance("SHA-256").digest(signers[signers.length - 1].toByteArray());
        StringBuilder hex = new StringBuilder();
        for (int index = 0; index < 8; index++) hex.append(String.format(Locale.ROOT, "%02x", digest[index] & 0xff));
        return hex + (signers.length > 1 ? " (" + signers.length + " in history)" : "");
    }

    private static String missing(Context app) {
        StringBuilder text = new StringBuilder();
        for (String name : watchedPackages(app)) {
            try {
                app.getPackageManager().getPackageInfo(name, 0);
            } catch (PackageManager.NameNotFoundException absent) {
                if (text.length() > 0) text.append(", ");
                text.append(name);
            } catch (RuntimeException ignored) {
                // Reported on the package line.
            }
        }
        return text.length() == 0 ? "none" : text.toString();
    }

    static String readSmall(File file, int max) throws java.io.IOException {
        try (InputStream in = new FileInputStream(file)) {
            byte[] buffer = new byte[max];
            int total = 0;
            int read;
            while (total < max && (read = in.read(buffer, total, max - total)) > 0) total += read;
            return new String(buffer, 0, total, StandardCharsets.UTF_8);
        }
    }

    /** The configuration fields whose change matters to the launcher's screen, for {@link SystemNames#diff}. */
    static Map<String, String> configuration(Configuration configuration) {
        Map<String, String> values = new LinkedHashMap<>();
        values.put("orientation", SystemNames.orientation(configuration.orientation));
        values.put("widthDp", String.valueOf(configuration.screenWidthDp));
        values.put("heightDp", String.valueOf(configuration.screenHeightDp));
        values.put("smallestWidthDp", String.valueOf(configuration.smallestScreenWidthDp));
        values.put("densityDpi", String.valueOf(configuration.densityDpi));
        values.put("fontScale", String.valueOf(configuration.fontScale));
        values.put("night", SystemNames.nightMode(configuration.uiMode));
        values.put("uiModeType", String.valueOf(configuration.uiMode & Configuration.UI_MODE_TYPE_MASK));
        values.put("locales", configuration.getLocales().toLanguageTags());
        values.put("keyboard", configuration.keyboard + "/hidden" + configuration.keyboardHidden + "/hard" + configuration.hardKeyboardHidden);
        values.put("navigation", configuration.navigation + "/hidden" + configuration.navigationHidden);
        values.put("touchscreen", String.valueOf(configuration.touchscreen));
        values.put("screenLayout", "0x" + Integer.toHexString(configuration.screenLayout));
        values.put("layoutDirection", String.valueOf(configuration.getLayoutDirection()));
        values.put("colorMode", "0x" + Integer.toHexString(configuration.colorMode));
        if (Build.VERSION.SDK_INT >= 31) values.put("fontWeightAdjustment", String.valueOf(configuration.fontWeightAdjustment));
        return values;
    }
}
