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
        PowerManager power = context.getSystemService(PowerManager.class);
        boolean limited = power != null && !power.isIgnoringBatteryOptimizations(TermuxCommands.PACKAGE);
        LogDetail.changed("state", "termux-battery", String.valueOf(limited), "Termux battery optimisation: "
            + (power == null ? "no power service" : limited ? "ON (Android may close Termux in the background)" : "off (Termux may run)"));
        return limited;
    }

    /** Android's own Allow/Deny question for Termux (Termux declares the permission it needs). */
    static Intent request() {
        return new Intent(Settings.ACTION_REQUEST_IGNORE_BATTERY_OPTIMIZATIONS, Uri.parse("package:" + TermuxCommands.PACKAGE));
    }

    /** Where a phone has no such question: its list of battery settings, where Termux can be set by hand. */
    static Intent settings() {
        return new Intent(Settings.ACTION_IGNORE_BATTERY_OPTIMIZATION_SETTINGS);
    }
}
