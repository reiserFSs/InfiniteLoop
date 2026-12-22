package jp.cradle.link;

/**
 * What the account screen's status card says and its one main button (see AccountViewTest). The work in progress comes
 * from AccountScreen; this adds what is true when nothing runs, so the card always says what the account list can do
 * now instead of staying empty.
 */
final class AccountView {
    enum Status {
        /** Account work runs (AccountScreen says which). */
        WORKING,
        /** The server is starting or stopping. */
        STARTING,
        /** Another server keeps its own accounts. */
        REMOTE,
        /** The server is off and there is an account to switch to: starting it lets the rows switch. */
        START_TO_SWITCH,
        /** The server is off: starting it lets an account be added. */
        SERVER_OFF,
        /** The local server's database answers: a tap on an account uses it. */
        READY
    }

    enum Primary { START_SERVER, NONE }

    final Status status;
    final StatusTone tone;
    final Primary primary;

    private AccountView(Status status, StatusTone tone, Primary primary) {
        this.status = status;
        this.tone = tone;
        this.primary = primary;
    }

    /**
     * @param screen the account work in progress
     * @param startable the local server is off and nothing stands in the way of starting it from here
     */
    static AccountView of(AccountScreen screen, boolean databaseUp, boolean customServer, boolean starting, boolean startable) {
        // Start Server is the one way forward whenever the server is off; it shows disabled while something else runs.
        Primary primary = startable ? Primary.START_SERVER : Primary.NONE;
        if (screen.busy) return new AccountView(Status.WORKING, StatusTone.WORKING, primary);
        if (customServer) return new AccountView(Status.REMOTE, StatusTone.NEUTRAL, Primary.NONE);
        if (starting) return new AccountView(Status.STARTING, StatusTone.WORKING, primary);
        if (databaseUp) return new AccountView(Status.READY, StatusTone.GOOD, primary);
        if (screen.status == AccountScreen.Status.START_TO_SWITCH) {
            return new AccountView(Status.START_TO_SWITCH, StatusTone.ATTENTION, primary);
        }
        return new AccountView(Status.SERVER_OFF, StatusTone.NEUTRAL, primary);
    }
}
