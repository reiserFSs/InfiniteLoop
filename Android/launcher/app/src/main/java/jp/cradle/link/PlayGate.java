package jp.cradle.link;

/**
 * The system questions PLAY needs, asked at the tap instead of minutes later: the notification permission (once, never
 * blocking PLAY) and the VPN consent. Starting the server waits for both answers; a refused VPN consent stops PLAY.
 */
final class PlayGate {
    enum Step {
        /** Android 13+: ask once whether the launcher may post its notifications; any answer goes on. */
        ASK_NOTIFICATIONS,
        /** Android has no VPN consent for the launcher yet: ask for it before starting anything. */
        ASK_VPN,
        /** A question is already on screen: this tap does nothing. */
        WAIT,
        /** Nothing left to ask: start the server and the game. */
        START
    }

    private PlayGate() { }

    /**
     * @param notificationsNeeded the phone asks for the notification permission and it is not granted
     * @param notificationsAsked  it was asked before (a refusal is never asked again)
     * @param clientInstalled     the game is installed; without it the usual "game not found" path speaks first
     * @param vpnConsentNeeded    {@code VpnService.prepare} returned a consent screen
     * @param questionOpen        a notification or VPN question from an earlier tap is still waiting for its answer
     */
    static Step next(boolean notificationsNeeded, boolean notificationsAsked, boolean clientInstalled,
                     boolean vpnConsentNeeded, boolean questionOpen) {
        if (questionOpen) return Step.WAIT;
        if (notificationsNeeded && !notificationsAsked) return Step.ASK_NOTIFICATIONS;
        if (clientInstalled && vpnConsentNeeded) return Step.ASK_VPN;
        return Step.START;
    }
}
