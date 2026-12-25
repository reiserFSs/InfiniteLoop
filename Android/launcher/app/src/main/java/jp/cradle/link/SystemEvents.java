package jp.cradle.link;

import android.app.Activity;
import android.app.ActivityManager;
import android.app.Application;
import android.app.NotificationManager;
import android.content.BroadcastReceiver;
import android.content.ComponentCallbacks2;
import android.content.Context;
import android.content.Intent;
import android.content.IntentFilter;
import android.content.res.Configuration;
import android.net.ConnectivityManager;
import android.net.Network;
import android.net.NetworkCapabilities;
import android.os.BatteryManager;
import android.os.Build;
import android.os.Bundle;
import android.os.Handler;
import android.os.Parcel;
import android.os.PowerManager;
import android.os.SystemClock;

import java.util.HashSet;
import java.util.Map;
import java.util.Set;

/**
 * What happens to the launcher and the phone while it runs: activity lifecycle, memory pressure, configuration changes,
 * network, heat, power limits, battery, time and locale changes, screen on/off and changes to Termux, Shizuku and the game.
 * Registered once from {@link CradleApp}; system callbacks run on the given background handler. Repeats are dropped and the
 * battery is logged in steps, so a day in the background costs only a few kilobytes of log.
 */
final class SystemEvents implements Application.ActivityLifecycleCallbacks, ComponentCallbacks2 {
    private static volatile String lastActivity = "none";
    private static volatile int startedActivities;
    private static volatile int lastTrim = -1;
    private static volatile int lastThermal = -1;
    private static volatile String lastNetwork = "unknown";
    private static Context summaryContext;
    private static Handler summaryHandler;

    private final Application app;
    private final Handler handler;
    private final Set<String> watched;
    private final MainThreadWatch watch = new MainThreadWatch();
    private Map<String, String> configuration;
    private String batteryKey;
    private int temperatureBand = SystemNames.NO_BAND;
    private volatile long clockOffset;

    private SystemEvents(Application app, Handler handler) {
        this.app = app;
        this.handler = handler;
        this.watched = new HashSet<>(SystemSnapshot.watchedPackages(app));
    }

    static void register(Application app, Handler handler) {
        SystemEvents events = new SystemEvents(app, handler);
        summaryContext = app;
        summaryHandler = handler;
        events.configuration = SystemSnapshot.configuration(app.getResources().getConfiguration());
        events.clockOffset = System.currentTimeMillis() - SystemClock.elapsedRealtime();
        app.registerActivityLifecycleCallbacks(events);
        app.registerComponentCallbacks(events);
        events.registerNetwork();
        events.registerThermal();
        events.registerReceivers();
    }

    /** One line for crash and freeze reports: the visible activity, foreground state, memory and heat. */
    static String describeState() {
        return "activity " + lastActivity + ", " + (startedActivities > 0 ? "foreground" : "background")
            + ", last trim " + (lastTrim < 0 ? "none" : SystemNames.trimLevel(lastTrim))
            + ", thermal " + (lastThermal < 0 ? "unknown" : SystemNames.thermalStatus(lastThermal))
            + ", network " + lastNetwork;
    }

    /**
     * Keeps a short note of the current state with Android (Android 11+), which hands it back in the exit record if the
     * process is killed: {@link ExitHistory} logs it as "last state".
     */
    static void summary(String event) {
        Context context = summaryContext;
        if (context == null || Build.VERSION.SDK_INT < 30) return;
        String text = SystemSnapshot.time(System.currentTimeMillis()) + " " + event + "; " + describeState();
        Runnable save = () -> {
            try {
                context.getSystemService(ActivityManager.class).setProcessStateSummary(SystemNames.utf8Within(text, 128));
            } catch (RuntimeException ignored) {
                // Only a note for the next start.
            }
        };
        Handler handler = summaryHandler;
        if (event.startsWith("crash") || handler == null) save.run();
        else handler.post(save);
    }

    // Activities -----------------------------------------------------------------------------------------------------

    private static String name(Activity activity) {
        return activity.getClass().getSimpleName() + "@" + Integer.toHexString(System.identityHashCode(activity));
    }

    private void lifecycle(Activity activity, String what) {
        lastActivity = name(activity) + " " + what;
        LauncherLog.event("lifecycle", name(activity) + " " + what);
        summary(what);
    }

    @Override
    public void onActivityCreated(Activity activity, Bundle saved) {
        Intent intent = activity.getIntent();
        lifecycle(activity, "created (" + (saved == null ? "fresh" : "restored, " + saved.size() + " saved keys")
            + ", task " + activity.getTaskId()
            + (intent == null ? "" : ", action " + intent.getAction() + ", flags 0x" + Integer.toHexString(intent.getFlags()))
            + ")");
    }

    @Override
    public void onActivityStarted(Activity activity) {
        startedActivities++;
        lifecycle(activity, "started");
        if (startedActivities == 1) {
            LauncherLog.event("lifecycle", "app moved to the foreground");
            watch.start();
        }
    }

    @Override
    public void onActivityResumed(Activity activity) {
        lifecycle(activity, "resumed" + (activity.isInMultiWindowMode() ? " (split screen)" : "")
            + (activity.isInPictureInPictureMode() ? " (picture in picture)" : ""));
    }

    @Override
    public void onActivityPaused(Activity activity) {
        lifecycle(activity, "paused" + (activity.isFinishing() ? " (finishing)" : ""));
    }

    @Override
    public void onActivityStopped(Activity activity) {
        startedActivities = Math.max(0, startedActivities - 1);
        lifecycle(activity, "stopped" + (activity.isChangingConfigurations() ? " (configuration change)" : "")
            + (activity.isFinishing() ? " (finishing)" : ""));
        if (startedActivities == 0) {
            LauncherLog.event("lifecycle", "app moved to the background");
            watch.stop();
        }
    }

    @Override
    public void onActivitySaveInstanceState(Activity activity, Bundle state) {
        // The saved state goes through a binder transaction; past about 500 KB Android ends the app (TransactionTooLarge).
        String size;
        Parcel parcel = Parcel.obtain();
        try {
            parcel.writeBundle(state);
            size = SystemNames.bytes(parcel.dataSize());
        } catch (RuntimeException error) {
            size = "unknown (" + error.getClass().getSimpleName() + ")";
        } finally {
            parcel.recycle();
        }
        LauncherLog.event("lifecycle", name(activity) + " saved state: " + state.size() + " keys, " + size);
    }

    @Override
    public void onActivityDestroyed(Activity activity) {
        lifecycle(activity, "destroyed" + (activity.isChangingConfigurations() ? " (configuration change)" : "")
            + (activity.isFinishing() ? " (finishing)" : " (by the system)"));
    }

    // Memory and configuration ----------------------------------------------------------------------------------------

    @Override
    public void onTrimMemory(int level) {
        lastTrim = level;
        handler.post(() -> LauncherLog.event("memory", "trim " + SystemNames.trimLevel(level) + "; " + memory()));
        summary("trim " + SystemNames.trimLevel(level));
    }

    @Override
    public void onLowMemory() {
        handler.post(() -> LauncherLog.event("memory", "low memory; " + memory()));
    }

    private String memory() {
        return SystemSnapshot.safe(() -> {
            ActivityManager.MemoryInfo info = new ActivityManager.MemoryInfo();
            app.getSystemService(ActivityManager.class).getMemoryInfo(info);
            Runtime runtime = Runtime.getRuntime();
            return "ram available " + SystemNames.bytes(info.availMem) + " of " + SystemNames.bytes(info.totalMem)
                + (info.lowMemory ? " (LOW)" : "") + ", heap " + SystemNames.bytes(runtime.totalMemory() - runtime.freeMemory())
                + "/" + SystemNames.bytes(runtime.maxMemory());
        });
    }

    @Override
    public void onConfigurationChanged(Configuration changed) {
        Map<String, String> now = SystemSnapshot.configuration(changed);
        String diff = SystemNames.diff(configuration, now);
        configuration = now;
        if (!diff.isEmpty()) LauncherLog.event("config", diff);
    }

    // Network and heat -------------------------------------------------------------------------------------------------

    private void registerNetwork() {
        try {
            ConnectivityManager connectivity = app.getSystemService(ConnectivityManager.class);
            connectivity.registerDefaultNetworkCallback(new ConnectivityManager.NetworkCallback() {
                @Override
                public void onAvailable(Network network) {
                    LauncherLog.event("net", "default network " + network + " available");
                }

                @Override
                public void onLost(Network network) {
                    lastNetwork = "none";
                    LauncherLog.event("net", "default network " + network + " lost; no network now");
                }

                @Override
                public void onCapabilitiesChanged(Network network, NetworkCapabilities capabilities) {
                    String described = SystemSnapshot.describe(capabilities);
                    if (described.equals(lastNetwork)) return;
                    lastNetwork = described;
                    LauncherLog.event("net", "default network " + network + ": " + described);
                }

                @Override
                public void onBlockedStatusChanged(Network network, boolean blocked) {
                    LauncherLog.event("net", "default network " + network + (blocked
                        ? " BLOCKED for this app (Data Saver, background limits or firewall)" : " not blocked"));
                }
            }, handler);
        } catch (RuntimeException error) {
            LauncherLog.event("net", "network events unavailable: " + error);
        }
    }

    private void registerThermal() {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.Q) return;
        try {
            PowerManager power = app.getSystemService(PowerManager.class);
            power.addThermalStatusListener(handler::post, status -> {
                int before = lastThermal;
                lastThermal = status;
                if (before == status) return;
                LauncherLog.event("power", "thermal status " + SystemNames.thermalStatus(status)
                    + (before < 0 ? "" : " (was " + SystemNames.thermalStatus(before) + ")"));
            });
        } catch (RuntimeException | LinkageError error) {
            LauncherLog.event("power", "thermal events unavailable: " + error);
        }
    }

    // Broadcasts --------------------------------------------------------------------------------------------------------

    private void registerReceivers() {
        IntentFilter system = new IntentFilter();
        for (String action : new String[] {
            Intent.ACTION_BATTERY_CHANGED, Intent.ACTION_BATTERY_LOW, Intent.ACTION_BATTERY_OKAY,
            PowerManager.ACTION_POWER_SAVE_MODE_CHANGED, PowerManager.ACTION_DEVICE_IDLE_MODE_CHANGED,
            ConnectivityManager.ACTION_RESTRICT_BACKGROUND_CHANGED,
            Intent.ACTION_TIME_CHANGED, Intent.ACTION_TIMEZONE_CHANGED, Intent.ACTION_LOCALE_CHANGED,
            Intent.ACTION_SCREEN_ON, Intent.ACTION_SCREEN_OFF, Intent.ACTION_USER_PRESENT,
            Intent.ACTION_AIRPLANE_MODE_CHANGED, Intent.ACTION_SHUTDOWN,
            Intent.ACTION_MY_PACKAGE_SUSPENDED, Intent.ACTION_MY_PACKAGE_UNSUSPENDED,
            Intent.ACTION_PACKAGES_SUSPENDED, Intent.ACTION_PACKAGES_UNSUSPENDED,
            NotificationManager.ACTION_APP_BLOCK_STATE_CHANGED,
        }) system.addAction(action);
        register(new BroadcastReceiver() {
            @Override
            public void onReceive(Context context, Intent intent) {
                try {
                    onSystem(intent);
                } catch (RuntimeException error) {
                    LauncherLog.event("system", "could not log " + intent.getAction() + ": " + error);
                }
            }
        }, system);

        IntentFilter packages = new IntentFilter();
        for (String action : new String[] {
            Intent.ACTION_PACKAGE_ADDED, Intent.ACTION_PACKAGE_REMOVED, Intent.ACTION_PACKAGE_REPLACED,
            Intent.ACTION_PACKAGE_CHANGED, Intent.ACTION_PACKAGE_FULLY_REMOVED, Intent.ACTION_PACKAGE_DATA_CLEARED,
            Intent.ACTION_PACKAGE_RESTARTED,
        }) packages.addAction(action);
        packages.addDataScheme("package");
        register(new BroadcastReceiver() {
            @Override
            public void onReceive(Context context, Intent intent) {
                try {
                    onPackage(intent);
                } catch (RuntimeException error) {
                    LauncherLog.event("package", "could not log " + intent.getAction() + ": " + error);
                }
            }
        }, packages);
    }

    private void register(BroadcastReceiver receiver, IntentFilter filter) {
        try {
            if (Build.VERSION.SDK_INT >= 33) app.registerReceiver(receiver, filter, null, handler, Context.RECEIVER_NOT_EXPORTED);
            else app.registerReceiver(receiver, filter, null, handler);
        } catch (RuntimeException error) {
            LauncherLog.event("system", "system events unavailable: " + error);
        }
    }

    private void onSystem(Intent intent) {
        String action = String.valueOf(intent.getAction());
        switch (action) {
            case Intent.ACTION_BATTERY_CHANGED: {
                int percent = SystemNames.percent(intent.getIntExtra(BatteryManager.EXTRA_LEVEL, -1),
                    intent.getIntExtra(BatteryManager.EXTRA_SCALE, -1));
                temperatureBand = SystemNames.temperatureBand(temperatureBand, intent.getIntExtra(BatteryManager.EXTRA_TEMPERATURE, 0));
                String key = SystemNames.batteryKeyInBand(percent, intent.getIntExtra(BatteryManager.EXTRA_PLUGGED, 0),
                    intent.getIntExtra(BatteryManager.EXTRA_STATUS, 1), intent.getIntExtra(BatteryManager.EXTRA_HEALTH, 1),
                    temperatureBand);
                if (key.equals(batteryKey)) return;
                batteryKey = key;
                LauncherLog.event("battery", SystemSnapshot.describeBattery(intent));
                return;
            }
            case Intent.ACTION_BATTERY_LOW: LauncherLog.event("battery", "battery low"); return;
            case Intent.ACTION_BATTERY_OKAY: LauncherLog.event("battery", "battery okay again"); return;
            case PowerManager.ACTION_POWER_SAVE_MODE_CHANGED:
            case PowerManager.ACTION_DEVICE_IDLE_MODE_CHANGED: {
                PowerManager power = app.getSystemService(PowerManager.class);
                LauncherLog.event("power", "battery saver " + (power.isPowerSaveMode() ? "on" : "off")
                    + ", doze " + (power.isDeviceIdleMode() ? "on" : "off"));
                return;
            }
            case ConnectivityManager.ACTION_RESTRICT_BACKGROUND_CHANGED:
                LauncherLog.event("net", "Data Saver " + SystemNames.dataSaver(
                    app.getSystemService(ConnectivityManager.class).getRestrictBackgroundStatus()));
                return;
            case Intent.ACTION_TIME_CHANGED: {
                long offset = System.currentTimeMillis() - SystemClock.elapsedRealtime();
                long jump = offset - clockOffset;
                clockOffset = offset;
                LauncherLog.event("time", "clock set, moved by " + (jump >= 0 ? "+" : "") + jump + "ms");
                return;
            }
            case Intent.ACTION_TIMEZONE_CHANGED:
                LauncherLog.event("time", "time zone now " + intent.getStringExtra(Intent.EXTRA_TIMEZONE));
                return;
            case Intent.ACTION_LOCALE_CHANGED:
                LauncherLog.event("locale", "system languages now " + android.os.LocaleList.getDefault().toLanguageTags());
                return;
            case Intent.ACTION_SCREEN_ON: LauncherLog.event("screen", "screen on"); return;
            case Intent.ACTION_SCREEN_OFF: LauncherLog.event("screen", "screen off"); return;
            case Intent.ACTION_USER_PRESENT: LauncherLog.event("screen", "unlocked"); return;
            case Intent.ACTION_AIRPLANE_MODE_CHANGED:
                LauncherLog.event("net", "airplane mode " + (intent.getBooleanExtra("state", false) ? "on" : "off"));
                return;
            case Intent.ACTION_SHUTDOWN:
                LauncherLog.event("power", "phone shutting down");
                LauncherLog.flush(500);
                return;
            case Intent.ACTION_MY_PACKAGE_SUSPENDED: LauncherLog.event("package", "the launcher was paused by the system or an app timer"); return;
            case Intent.ACTION_MY_PACKAGE_UNSUSPENDED: LauncherLog.event("package", "the launcher is no longer paused"); return;
            case Intent.ACTION_PACKAGES_SUSPENDED:
            case Intent.ACTION_PACKAGES_UNSUSPENDED: {
                String[] changed = intent.getStringArrayExtra(Intent.EXTRA_CHANGED_PACKAGE_LIST);
                if (changed == null) return;
                for (String name : changed) {
                    if (!watched.contains(name)) continue;
                    LauncherLog.event("package", name + (action.equals(Intent.ACTION_PACKAGES_SUSPENDED)
                        ? " paused (suspended) by the system or an app timer" : " no longer paused"));
                }
                return;
            }
            case NotificationManager.ACTION_APP_BLOCK_STATE_CHANGED:
                LauncherLog.event("permission", "notifications for the launcher "
                    + (intent.getBooleanExtra(NotificationManager.EXTRA_BLOCKED_STATE, false) ? "blocked" : "allowed"));
                return;
            default:
                LauncherLog.event("system", action);
        }
    }

    private void onPackage(Intent intent) {
        String name = intent.getData() == null ? null : intent.getData().getSchemeSpecificPart();
        if (name == null || !watched.contains(name)) return;
        String action = String.valueOf(intent.getAction());
        String what = action.startsWith("android.intent.action.PACKAGE_")
            ? action.substring("android.intent.action.PACKAGE_".length()).toLowerCase(java.util.Locale.ROOT) : action;
        StringBuilder text = new StringBuilder(name).append(' ').append(what);
        if (intent.getBooleanExtra(Intent.EXTRA_REPLACING, false)) text.append(" (as part of an update)");
        String[] components = intent.getStringArrayExtra(Intent.EXTRA_CHANGED_COMPONENT_NAME_LIST);
        if (components != null) text.append(" (").append(components.length).append(" component(s))");
        if (action.equals(Intent.ACTION_PACKAGE_RESTARTED)) text.append(": force-stopped, all its processes were killed");
        if (action.equals(Intent.ACTION_PACKAGE_DATA_CLEARED)) text.append(": its data was cleared");
        String now = SystemSnapshot.packageLine(app, name);
        text.append("; now ").append(now == null ? "not installed" : now);
        LauncherLog.event("package", text.toString());
    }
}
