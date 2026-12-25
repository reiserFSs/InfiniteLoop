package jp.cradle.link;

import java.util.Collection;
import java.util.Locale;
import java.util.regex.Matcher;
import java.util.regex.Pattern;

/**
 * Which PGR region a package id belongs to. Store builds of one region differ only in the id (Google Play adds
 * ".gplay.", JP's uses the herogame publisher), so the region is read from the id's suffix instead of a fixed list;
 * the launcher picks whichever build is installed. Keep this pattern identical to Android/relay.py and
 * Android/runtime/modctl.py, which also gate shell commands on it.
 */
final class ClientPackages {
    private static final Pattern CLIENT = Pattern.compile(
        "com\\.(?:kurogame|herogame)\\.(?:gplay\\.)?punishing\\.grayraven\\.(en|jp|tw|kr)");

    /**
     * Builds the launcher looks for by name (Android 11+ hides apps that are not declared in the manifest's
     * queries, so each must also appear there; tests keep the two in step). com.kurogame.gplay...en is the Google
     * Play EN id; the JP herogame id comes from the existing JP support; the rest follow the same naming.
     */
    static final String[] KNOWN_BUILDS = {
        "com.kurogame.punishing.grayraven.en",
        "com.kurogame.gplay.punishing.grayraven.en",
        "com.herogame.gplay.punishing.grayraven.jp",
        "com.kurogame.punishing.grayraven.jp",
        "com.kurogame.punishing.grayraven.tw",
        "com.herogame.gplay.punishing.grayraven.tw",
        "com.kurogame.punishing.grayraven.kr",
        "com.herogame.gplay.punishing.grayraven.kr",
        // "com.kurogame.haru.kuro",
        // "com.kurogame.haru.hero",
    };

    private ClientPackages() { }

    /** Whether {@code packageName} is a build of the game (any region or store); a change to it changes the installed games. */
    static boolean isClient(String packageName) {
        return region(packageName) != null;
    }

    /** "EN", "JP", "TW" or "KR", or null when the id is not a supported client. */
    static String region(String packageName) {
        if (packageName == null) return null;
        Matcher match = CLIENT.matcher(packageName);
        if (!match.matches()) return null;
        String code = match.group(1);
        return code.toUpperCase(java.util.Locale.ROOT);
    }

    /** The installed build to use for a region: the canonical id when installed, else the first other build, else the canonical id. */
    static String choose(String region, Collection<String> installed, String canonical) {
        String chosen = pick(region, installed, canonical);
        LogDetail.changed("region", "choose:" + region, chosen + "|" + new java.util.TreeSet<>(installed), "region " + region + ": using " + chosen
            + (installed.contains(chosen) ? "" : " (not installed)") + (chosen.equals(canonical) ? "" : " instead of " + canonical)
            + "; installed clients " + new java.util.TreeSet<>(installed));
        return chosen;
    }

    private static String pick(String region, Collection<String> installed, String canonical) {
        if (installed.contains(canonical)) return canonical;
        String best = null;
        for (String candidate : installed) {
            if (region.equals(region(candidate)) && (best == null || candidate.compareTo(best) < 0)) best = candidate;
        }
        return best != null ? best : canonical;
    }

    /** Whether any build of {@code region} is installed. */
    static boolean installedFor(String region, Collection<String> installed) {
        for (String candidate : installed) {
            if (region != null && region.equals(region(candidate))) return true;
        }
        return false;
    }

    /** Index of the first region in {@code regions} that has an installed build, or -1. */
    static int detect(String[] regions, Collection<String> installed) {
        for (int index = 0; index < regions.length; index++) {
            for (String candidate : installed) {
                if (regions[index].equals(region(candidate))) return index;
            }
        }
        return -1;
    }

    /**
     * The region to use once the installed games are known: the selected one while any build of it is installed (or
     * when no game is installed at all), else the first region that has a game. A game of another region installed
     * after the choice would otherwise never satisfy "game installed".
     */
    static int reconcileRegion(String[] regions, Collection<String> installed, int selected) {
        if (selected >= 0 && selected < regions.length) {
            for (String candidate : installed) {
                if (regions[selected].equals(region(candidate))) return selected;
            }
        }
        int detected = detect(regions, installed);
        return detected >= 0 ? detected : selected;
    }

    static String localeRegion(Locale locale) {
        if (locale == null) return "EN";
        switch (locale.getLanguage()) {
            case "ja": return "JP";
            case "ko": return "KR";
            case "zh":
                String script = locale.getScript();
                if ("Hant".equalsIgnoreCase(script)) return "TW";
                if ("Hans".equalsIgnoreCase(script)) return "EN";
                String country = locale.getCountry();
                return "TW".equalsIgnoreCase(country) || "HK".equalsIgnoreCase(country)
                    || "MO".equalsIgnoreCase(country) ? "TW" : "EN";
            default: return "EN";
        }
    }

    static int startupRegion(String[] regions, Collection<String> installed, int saved, Locale locale) {
        int preferred = -1;
        String languageRegion = localeRegion(locale);
        for (int index = 0; index < regions.length; index++) {
            if (regions[index].equals(languageRegion)) { preferred = index; break; }
        }
        int detected = detect(regions, installed);
        // 対応外の地域設定は EN に戻す。
        int region = saved >= 0 && saved < regions.length ? saved
            : preferred >= 0 && installedFor(regions[preferred], installed) ? preferred
            : detected >= 0 ? detected : preferred >= 0 ? preferred : 0;
        LogDetail.event("region", "startup region: " + (region >= 0 ? regions[region] : "none") + " ("
            + (saved >= 0 && saved < regions.length ? "saved choice" : detected >= 0 ? "installed client" : "device language")
            + "; installed clients " + new java.util.TreeSet<>(installed) + ")");
        return region;
    }
}
