package jp.cradle.link;

/**
 * The custom-server address typed on the connection screen is saved only when usable (or empty while the custom server
 * is off). This says when leaving the screen drops what was typed, so the user is told it was not saved instead of
 * finding the old address there later.
 */
final class AddressDraft {
    private AddressDraft() { }

    /**
     * @param draft   what is in the field, or null when nothing was typed
     * @param saved   the saved address
     * @param usable  whether the trimmed draft is a usable address
     * @param enabled whether the custom server is on
     */
    static boolean dropped(String draft, String saved, boolean usable, boolean enabled) {
        if (draft == null) return false;
        String text = draft.trim();
        if (usable || (text.isEmpty() && !enabled)) return false;
        return !text.equals(saved == null ? "" : saved.trim());
    }
}
