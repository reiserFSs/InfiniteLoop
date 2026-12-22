package jp.cradle.link;

/**
 * Asks before an action that would close a running game. Changing the region, the server or its address, updating the
 * launcher or the server, applying or restoring MODs and stopping the server all end the game's connection (or the game
 * itself); while the game is connected each of them first asks once, and only goes ahead on "Continue".
 *
 * <p>An action asks from the place where it would start its work, and on "Continue" is run again through
 * {@link #runConfirmed}, which lets that one run through without asking a second time.
 */
final class GameGuard {
    /** What would close the game; named in the log. */
    enum Action { APP_UPDATE, SERVER_UPDATE, REGION, CUSTOM_SERVER, ADDRESS, MODS, STOP_SERVER }

    enum Decision {
        /** Nothing to protect, or the user already said yes: go ahead. */
        PROCEED,
        /** The game is connected: show the question and wait for the answer. */
        ASK,
        /** The same question is already on screen (a second tap): do nothing, the open question answers both. */
        WAIT
    }

    private boolean confirmed;

    Decision check(boolean gameConnected, boolean questionOpen) {
        if (confirmed || !gameConnected) return Decision.PROCEED;
        return questionOpen ? Decision.WAIT : Decision.ASK;
    }

    /** Runs the action the user confirmed; checks made while it runs go ahead. Later checks ask again. */
    void runConfirmed(Runnable action) {
        boolean outer = confirmed;
        confirmed = true;
        try {
            action.run();
        } finally {
            confirmed = outer;
        }
    }
}
