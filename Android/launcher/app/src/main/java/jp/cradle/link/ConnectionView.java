package jp.cradle.link;

/**
 * What the game connection screen's card says about where PLAY connects (see ConnectionViewTest): this phone's server
 * or the custom server, and whether a setting below needs fixing first. The switches and fields under the card stay the
 * place where each is changed.
 */
final class ConnectionView {
    enum Status {
        /** The selected region's login goes to the server on this phone. */
        LOCAL,
        /** The login goes to the custom server's address. */
        CUSTOM,
        /** The custom server is on, but its saved address cannot be used. */
        CUSTOM_ADDRESS,
        /** The saved outbound proxy cannot be used. */
        PROXY_INVALID
    }

    final Status status;
    final StatusTone tone;

    private ConnectionView(Status status, StatusTone tone) {
        this.status = status;
        this.tone = tone;
    }

    /**
     * @param addressUsable the saved custom server address is a usable origin
     * @param proxyValid the saved outbound proxy is empty or usable
     */
    static ConnectionView of(boolean customServer, boolean addressUsable, boolean proxyValid) {
        if (customServer && !addressUsable) return new ConnectionView(Status.CUSTOM_ADDRESS, StatusTone.ATTENTION);
        if (!proxyValid) return new ConnectionView(Status.PROXY_INVALID, StatusTone.BAD);
        return new ConnectionView(customServer ? Status.CUSTOM : Status.LOCAL, StatusTone.NEUTRAL);
    }
}
