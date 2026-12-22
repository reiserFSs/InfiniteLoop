package jp.cradle.link;

/**
 * The shared-storage folder the launcher reads Termux's logs from, granted once through the system folder picker. Only
 * Download or Download/InfiniteLoop holds them: any other folder would be kept for good and read empty, so exports would
 * miss the server logs and an update would show no progress.
 */
final class LogFolder {
    static final String AUTHORITY = "com.android.externalstorage.documents";

    private LogFolder() { }

    /** Whether a picked tree (its document provider and tree document id) is one the logs can be read from. */
    static boolean accepted(String authority, String treeId) {
        if (!AUTHORITY.equals(authority) || treeId == null) return false;
        String id = treeId.endsWith("/") ? treeId.substring(0, treeId.length() - 1) : treeId;
        // Shared storage ignores case, so "primary:download" is the same folder.
        return id.equalsIgnoreCase("primary:Download") || id.equalsIgnoreCase("primary:Download/InfiniteLoop");
    }

    /**
     * Whether Termux's status answer drives the update progress: always without a usable folder, and also when the
     * folder's last read failed (grant revoked, file missing), so the progress never freezes on an unreadable folder.
     */
    static boolean progressFromStatus(boolean folderSaved, boolean folderReadable) {
        return !folderSaved || !folderReadable;
    }
}
