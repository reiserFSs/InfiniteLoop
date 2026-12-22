package jp.cradle.link;

/**
 * What the user reads, and the one thing they can do, when Android's installer refuses an APK the launcher handed it
 * (Termux, Shizuku, the launcher's own update or the game). The installer's own message is English and technical: it
 * goes to the log and the copied report, never on screen.
 */
final class InstallFailure {
    private InstallFailure() { }

    // PackageInstaller.STATUS_* values, which are part of the platform API.
    static final int PENDING_USER_ACTION = -1;
    static final int SUCCESS = 0;
    static final int FAILURE = 1;
    static final int BLOCKED = 2;
    static final int ABORTED = 3;
    static final int INVALID = 4;
    static final int CONFLICT = 5;
    static final int STORAGE = 6;
    static final int INCOMPATIBLE = 7;
    static final int TIMEOUT = 8;

    /**
     * Whether a final status is a failure to tell the user about. A cancel (the user pressed Cancel, or closed the
     * installer) is their own answer and says nothing.
     */
    static boolean worthShowing(int status) {
        return status != SUCCESS && status != PENDING_USER_ACTION && status != ABORTED;
    }

    /** The detail reported with the INSTALL_FAILED code, kept in prefs until the launcher shows it. */
    static String detail(int status, String packageName, String message) {
        StringBuilder text = new StringBuilder("status=").append(status);
        if (packageName != null && !packageName.isEmpty()) text.append(" package=").append(packageName);
        if (message != null && !message.isEmpty()) text.append(" message=").append(message.replace('\n', ' '));
        return text.toString();
    }

    private static final java.util.regex.Pattern STATUS = java.util.regex.Pattern.compile("(?:^|\\s)status=(-?\\d{1,4})(?:\\s|$)");
    private static final java.util.regex.Pattern PACKAGE = java.util.regex.Pattern.compile("(?:^|\\s)package=([A-Za-z0-9_.]+)");

    /** The installer status in a {@link #detail}, or {@link #FAILURE} when it cannot be read. */
    static int status(String detail) {
        if (detail == null) return FAILURE;
        java.util.regex.Matcher match = STATUS.matcher(detail);
        return match.find() ? Integer.parseInt(match.group(1)) : FAILURE;
    }

    /** The package named in a {@link #detail}, or null. */
    static String packageName(String detail) {
        if (detail == null) return null;
        java.util.regex.Matcher match = PACKAGE.matcher(detail);
        return match.find() ? match.group(1) : null;
    }

    static int messageFor(int status) {
        switch (status) {
            case STORAGE: return R.string.install_failed_storage;
            case CONFLICT: return R.string.install_conflict;
            case INCOMPATIBLE: return R.string.install_incompatible;
            case BLOCKED: return R.string.install_blocked;
            default: return R.string.install_failed_retry;
        }
    }

    /**
     * The one button beside the message. A conflict with Termux or Shizuku is an old copy from another store, signed
     * with another key: Android asks before removing it, and the setup then installs the right one. The launcher never
     * offers to remove itself or the game; those messages say what to do instead.
     */
    static ErrorHints.Fix fixFor(String detail) {
        int status = status(detail);
        String target = packageName(detail);
        Dependencies.Kind kind = null;
        for (Dependencies.Kind candidate : Dependencies.Kind.values()) {
            if (candidate.packageName.equals(target)) kind = candidate;
        }
        switch (status) {
            case STORAGE: return ErrorHints.Fix.STORAGE;
            case CONFLICT:
                if (kind == Dependencies.Kind.TERMUX) return ErrorHints.Fix.REPLACE_TERMUX;
                if (kind == Dependencies.Kind.SHIZUKU) return ErrorHints.Fix.REPLACE_SHIZUKU;
                return ErrorHints.Fix.NONE;
            case INCOMPATIBLE: return ErrorHints.Fix.NONE;
            default:
                // Only a download the launcher started itself can be started again from one button.
                return kind != null ? ErrorHints.Fix.INSTALL_AGAIN : ErrorHints.Fix.NONE;
        }
    }
}
