package jp.cradle.link;

/** Every notification the launcher posts, in one place: two notifications sharing an id replace and cancel each other. */
final class NotificationIds {
    /** The ongoing "game connection active" notification of the relay VPN (its foreground-service notification). */
    static final int RELAY_ACTIVE = 1;
    /** The server stopped answering while the game ran. */
    static final int SERVER_STOPPED = 2;
    /** An install waits for the user to confirm it. */
    static final int INSTALL_CONFIRM = 3;
    /** Android turned the game connection off (the user or another VPN). */
    static final int RELAY_REVOKED = 4;
    /** The launcher was updated (replaced); tapping opens it again. */
    static final int APP_UPDATED = 5;

    /**
     * Extra on the launcher intent of an alert notification: the launcher then opens on its main screen, where the
     * alert's error and its fix are shown, instead of on whatever sub-screen was open before.
     */
    static final String EXTRA_FROM_ALERT = "jp.cradle.link.FROM_ALERT";

    private NotificationIds() { }

    static int[] all() {
        return new int[] {RELAY_ACTIVE, SERVER_STOPPED, INSTALL_CONFIRM, RELAY_REVOKED, APP_UPDATED};
    }
}
