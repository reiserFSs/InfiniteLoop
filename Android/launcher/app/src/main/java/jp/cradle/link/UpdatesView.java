package jp.cradle.link;

/**
 * What the update screen shows: one status with its tone, the one main button, and whether "Check for updates" and a
 * separate server-update row show beside it (see UpdatesViewTest). The same order of states as the settings row's
 * summary, so the two never disagree.
 */
final class UpdatesView {
    enum Status {
        /** The launcher's new APK is downloading. */
        DOWNLOADING,
        /** The new APK waits for Android's installer. */
        INSTALLING,
        /** The server's files are being replaced; its step and percent show live. */
        UPDATING_SERVER,
        /** The server's state or the release lists are being read. */
        CHECKING,
        APP_AVAILABLE,
        SERVER_AVAILABLE,
        CHECK_FAILED,
        UP_TO_DATE,
        NOT_CHECKED
    }

    enum Action { APP_UPDATE, SERVER_UPDATE, CHECK }

    static final class State {
        boolean appDownloading;
        boolean installPending;
        /** The server update replaces files now (Phase.INSTALLING). */
        boolean serverInstalling;
        /** Any server update phase runs. */
        boolean serverBusy;
        /** The release lists are being read, or the server's build is being looked up. */
        boolean checking;
        boolean appAvailable;
        boolean serverOutdated;
        boolean checkFailed;
        boolean checked;
    }

    final Status status;
    final StatusTone tone;
    final Action primary;
    /** "Check for updates" as a quiet link under an update button. */
    final boolean checkLink;
    /** The server update as its own row under the launcher's update (both are out of date). */
    final boolean serverRow;

    private UpdatesView(Status status, StatusTone tone, Action primary, boolean checkLink, boolean serverRow) {
        this.status = status;
        this.tone = tone;
        this.primary = primary;
        this.checkLink = checkLink;
        this.serverRow = serverRow;
    }

    static UpdatesView of(State state) {
        Status status;
        StatusTone tone = StatusTone.WORKING;
        if (state.appDownloading) status = Status.DOWNLOADING;
        else if (state.installPending) status = Status.INSTALLING;
        else if (state.serverInstalling) status = Status.UPDATING_SERVER;
        else if (state.serverBusy || state.checking) status = Status.CHECKING;
        else if (state.appAvailable) {
            status = Status.APP_AVAILABLE;
            tone = StatusTone.ATTENTION;
        } else if (state.serverOutdated) {
            status = Status.SERVER_AVAILABLE;
            tone = StatusTone.ATTENTION;
        } else if (state.checkFailed) {
            status = Status.CHECK_FAILED;
            tone = StatusTone.BAD;
        } else if (state.checked) {
            status = Status.UP_TO_DATE;
            tone = StatusTone.GOOD;
        } else {
            status = Status.NOT_CHECKED;
            tone = StatusTone.NEUTRAL;
        }
        // The server's update button exists only while no server phase runs (it would restart that phase).
        boolean serverAction = state.serverOutdated && !state.serverBusy;
        // A downloading or waiting launcher APK keeps its button, which shows that step and stays disabled.
        Action primary = state.appAvailable ? Action.APP_UPDATE : serverAction ? Action.SERVER_UPDATE : Action.CHECK;
        return new UpdatesView(status, tone, primary, primary != Action.CHECK, primary == Action.APP_UPDATE && serverAction);
    }
}
