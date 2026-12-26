package jp.cradle.link;

import android.content.Context;
import android.content.Intent;
import android.net.Uri;
import android.os.PowerManager;
import android.provider.Settings;

/** Whether Android may close Termux in the background to save battery, and the system question that lets it run. */
final class TermuxBattery {
    private TermuxBattery() {}

    static boolean limited(Context context) {
        return limited(context, TermuxCommands.PACKAGE, "termux-battery", "Termux");
    }

    static boolean launcherLimited(Context context) {
        return limited(context, context.getPackageName(), "launcher-battery", "Launcher");
    }

    private static boolean limited(Context context, String packageName, String key, String name) {
        PowerManager power = context.getSystemService(PowerManager.class);
        boolean limited = power != null && !power.isIgnoringBatteryOptimizations(packageName);
        LogDetail.changed("state", key, String.valueOf(limited), name + " battery optimisation: "
            + (power == null ? "no power service" : limited ? "ON (Android may close " + name + " in the background)" : "off (" + name + " may run)"));
        return limited;
    }

    /** Android's own Allow/Deny question for Termux (Termux declares the permission it needs). */
    static Intent request() {
        return request(TermuxCommands.PACKAGE);
    }

    static Intent request(String packageName) {
        return new Intent(Settings.ACTION_REQUEST_IGNORE_BATTERY_OPTIMIZATIONS, Uri.parse("package:" + packageName));
    }

    /** Where a phone has no such question: its list of battery settings, where Termux can be set by hand. */
    static Intent settings() {
        return new Intent(Settings.ACTION_IGNORE_BATTERY_OPTIMIZATION_SETTINGS);
    }
}
