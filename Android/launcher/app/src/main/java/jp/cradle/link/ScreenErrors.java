package jp.cradle.link;

import java.util.Set;

/**
 * Where a sub-screen shows the current error, so that every screen shows it exactly once. Most sub-screens get it in
 * one shared place right under their top bar, with its fix button. A few draw it themselves next to the action it is
 * about; the home screen and the setup wizard have their own layout.
 */
final class ScreenErrors {
    /** Sub-screens that draw the error themselves, next to their own button. */
    static final Set<String> OWN = Set.of("MOD", "UNINSTALL");

    private ScreenErrors() { }

    /**
     * Whether {@code screen} (a MainActivity.Screen name) shows the error in the shared place under its top bar.
     * On the connection screen an invalid address is shown under the address field instead, so only other errors go
     * there.
     */
    static boolean shared(String screen, boolean addressError) {
        if (screen == null || "MAIN".equals(screen) || OWN.contains(screen)) return false;
        return !("REGION".equals(screen) && addressError);
    }
}
