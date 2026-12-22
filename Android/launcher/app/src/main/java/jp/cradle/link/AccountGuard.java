package jp.cradle.link;

/**
 * Whether an account can be deleted now. Deleting runs on a stopped database, so with the server up it stops the
 * server first; while the game is connected that would cut the game off without a word, so it is not offered then.
 */
final class AccountGuard {
    enum Delete { ALLOWED, NO_SERVER, BUSY, IN_GAME }

    private AccountGuard() { }

    static Delete delete(boolean runtimeInstalled, boolean accountWork, boolean relayConnected, boolean playing) {
        if (!runtimeInstalled) return Delete.NO_SERVER;
        if (relayConnected || playing) return Delete.IN_GAME;
        if (accountWork) return Delete.BUSY;
        return Delete.ALLOWED;
    }
}
