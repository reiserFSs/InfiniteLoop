package jp.cradle.link;

import android.content.Context;
import android.content.SharedPreferences;
import android.content.res.Configuration;

final class Palette {
    static final String THEME_SYSTEM = "system";
    static final String THEME_DARK = "dark";
    static final String THEME_LIGHT = "light";
    static final String THEME_ASC = "asc";

    final boolean dark;
    final boolean asc;
    final int ground;
    final int band;
    final int rule;
    final int frame;
    final int ink;
    final int sub;
    final int brand;
    final int onBrand;
    final int up;
    final int boot;
    final int bad;
    /**
     * Idle markers: phase segments not reached yet, the progress track, a switch that is off. Darker than the ground so
     * they show, yet light enough that the off switch's knob ({@code sub}) stays at 3:1 on it; the 3:1 edge against the
     * ground comes from the {@code sub} outline UiKit draws around them.
     */
    final int off;
    final int tonal;
    final int line;

    private Palette(boolean dark, boolean asc, int ground, int band, int rule, int frame, int ink, int sub, int brand,
                    int onBrand, int up, int boot, int bad, int off, int tonal, int line) {
        this.dark = dark;
        this.asc = asc;
        this.ground = ground;
        this.band = band;
        this.rule = rule;
        this.frame = frame;
        this.ink = ink;
        this.sub = sub;
        this.brand = brand;
        this.onBrand = onBrand;
        this.up = up;
        this.boot = boot;
        this.bad = bad;
        this.off = off;
        this.tonal = tonal;
        this.line = line;
    }

    static final Palette DARK = new Palette(true, false,
        0xFF1B1E22, 0xFF23272D, 0xFF30353C, 0xFF30353C, 0xFFF1F3F5, 0xFF9BA3AE, 0xFFD0183C, 0xFFFFFFFF,
        0xFF4CC38A, 0xFFF0B04A, 0xFFFF7B6E, 0xFF4A5058, 0xFF2D3239, 0xFFD0183C);

    static final Palette LIGHT = new Palette(false, false,
        0xFFF1F3F5, 0xFFE5E8EC, 0xFFD2D7DE, 0xFFD2D7DE, 0xFF1B1E22, 0xFF59616C, 0xFFC8163A, 0xFFFFFFFF,
        0xFF0E7050, 0xFF8F5200, 0xFFB3261E, 0xFFAEB5BF, 0xFFDDE1E6, 0xFFC8163A);

    static final Palette ASC = new Palette(true, true,
        0xFF0B0506, 0xFF150709, 0xFF3B141B, 0xFF6B1220, 0xFFF4ECEC, 0xFFB99CA1, 0xFFD4102F, 0xFFFFFFFF,
        0xFFF4ECEC, 0xFFFF4D6A, 0xFFFFB020, 0xFF6A3A43, 0xFF2B1015, 0xFFC8102E);

    static SharedPreferences prefs(Context context) {
        return context.getSharedPreferences("display", Context.MODE_PRIVATE);
    }

    static String theme(Context context) {
        return prefs(context).getString("theme", THEME_SYSTEM);
    }

    static Palette of(Context context) {
        String theme = theme(context);
        if (THEME_ASC.equals(theme)) return ASC;
        if (THEME_DARK.equals(theme)) return DARK;
        if (THEME_LIGHT.equals(theme)) return LIGHT;
        boolean night = (context.getResources().getConfiguration().uiMode & Configuration.UI_MODE_NIGHT_MASK)
            == Configuration.UI_MODE_NIGHT_YES;
        return night ? DARK : LIGHT;
    }
}
