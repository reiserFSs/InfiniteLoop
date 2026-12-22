package jp.cradle.link;

/**
 * What the account screen shows while account work runs: one status line, a progress bar while busy, and whether the
 * account rows (switch, delete, edit, add) can be used. Every wait on this screen, including the minutes the database
 * can take to open while the server is off, says what is happening instead of showing a still, empty list.
 */
final class AccountScreen {
    enum Status {
        NONE,
        /** Reading the account list from the running server. */
        LOADING,
        /** The server is off: the database is opened on its own to list the accounts (this can take minutes). */
        OPENING,
        CREATING,
        DELETING,
        /** Switching to another account or saving login details. */
        CHANGING,
        /** The server is off: switching needs it running, so the rows are still and this says what to do. */
        START_TO_SWITCH
    }

    final Status status;
    final boolean busy;
    /** Whether a tap on an account row switches to it (and the add and edit rows respond). */
    final boolean rowsEnabled;

    private AccountScreen(Status status, boolean busy, boolean rowsEnabled) {
        this.status = status;
        this.busy = busy;
        this.rowsEnabled = rowsEnabled;
    }

    /**
     * @param maintenance the database is being opened or used without the server (a listing or a deletion)
     * @param deleting    that maintenance deletes an account
     * @param creating    an account creation waits for its answer
     * @param changing    any account change runs (creation, switch, login details, maintenance)
     * @param databaseUp  the local server runs and its database answers
     * @param starting    the server is starting or stopping
     * @param otherAccounts there is an account to switch to
     */
    static AccountScreen of(boolean syncing, boolean maintenance, boolean deleting, boolean creating, boolean changing,
                            boolean databaseUp, boolean customServer, boolean starting, boolean otherAccounts) {
        Status status;
        if (deleting) status = Status.DELETING;
        else if (maintenance) status = Status.OPENING;
        else if (creating) status = Status.CREATING;
        else if (changing) status = Status.CHANGING;
        else if (syncing) status = Status.LOADING;
        else status = Status.NONE;
        boolean busy = status != Status.NONE;
        if (!busy && !databaseUp && !customServer && !starting && otherAccounts) status = Status.START_TO_SWITCH;
        return new AccountScreen(status, busy, !busy && databaseUp && !customServer);
    }
}
