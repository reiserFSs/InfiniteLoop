package jp.cradle.link;

/**
 * What happens when Android refuses to start the relay's VPN service, without Android types (see RelayStartTest).
 *
 * <p>Android 12 and later refuse a foreground-service start while the app is in the background
 * ({@code ForegroundServiceStartNotAllowedException}, an {@link IllegalStateException}). The relay's one quiet retry runs a
 * second after a failed start, so a user who left the launcher meanwhile would get that refusal and the relay error's
 * "restart the server" fix, which fixes nothing: the server is fine, the launcher was just not in front. Such a refusal
 * is kept as pending instead, and the start is tried once more when the launcher is in front again.
 */
final class RelayStart {
    private static final String REFUSAL_CLASS = "ForegroundServiceStartNotAllowedException";

    private RelayStart() { }

    /**
     * Whether {@code error} (or one of its causes) is Android refusing the start because the app is in the background,
     * rather than the service being missing or broken.
     */
    static boolean refusedInBackground(Throwable error) {
        for (int depth = 0; error != null && depth < 8; depth++, error = error.getCause()) {
            for (Class<?> type = error.getClass(); type != null; type = type.getSuperclass()) {
                if (type.getName().endsWith(REFUSAL_CLASS)) return true;
            }
            if (error instanceof IllegalStateException && backgroundMessage(error.getMessage())) return true;
        }
        return false;
    }

    /** The wording Android uses for a start refused in the background (API 26+ service limits, API 31+ FGS limits). */
    static boolean backgroundMessage(String message) {
        if (message == null) return false;
        String text = message.toLowerCase(java.util.Locale.ROOT);
        return text.contains("mallowstartforeground false") || text.contains("app is in background")
            || text.contains("not allowed to start service");
    }

    /**
     * Whether a refused start waits for the launcher to come back: only a background refusal, and only while PLAY still
     * waits for the relay (step 2). Anything else is a real failure and is reported as before.
     */
    static boolean waitForReturn(Throwable error, int playStep) {
        return playStep == 2 && refusedInBackground(error);
    }

    /**
     * Whether a pending start runs now that the launcher is in front again: PLAY must still wait for the relay (the user
     * may have stopped the server or the services may have gone down meanwhile) and the relay must not be up already.
     */
    static boolean retryOnReturn(boolean pending, int playStep, boolean relayConnected, boolean destroyed) {
        return pending && playStep == 2 && !relayConnected && !destroyed;
    }
}
