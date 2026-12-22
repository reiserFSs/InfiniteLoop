package jp.cradle.link;

import java.util.List;

/** Maps the step names that update-runtime.sh and setup.sh print to the string shown in the user's language. */
final class ProgressSteps {
    private static final String DOWNLOADING = "Downloading ";

    private ProgressSteps() { }

    /** The resource id for a step name, or 0 when the name is not one of ours (it is then shown as it is). */
    static int stringFor(String step) {
        if (step == null) return R.string.progress_working;
        switch (step) {
            case "Repairing Termux packages": return R.string.progress_repair;
            case "Checking release": return R.string.progress_check;
            case "Verifying": return R.string.progress_verify;
            case "Unpacking": return R.string.progress_unpack;
            case "Installing": return R.string.progress_install;
            case "Preparing Termux": return R.string.progress_prepare;
            case "Checking network": return R.string.progress_network;
            case "Installing Ubuntu": return R.string.progress_ubuntu;
            case "System packages already installed": return R.string.progress_pkgs_present;
            case "Installing system packages": return R.string.progress_pkgs_install;
            case "Reusing Python runtime": return R.string.progress_python_reuse;
            case "Installing Python packages": return R.string.progress_python_install;
            case "Dependencies installed": return R.string.progress_deps_done;
            case "Runtime verified": return R.string.progress_verified;
            case "Runtime rolled back": return R.string.progress_rolled_back;
            case "Setup complete": return R.string.progress_complete;
            default: return 0;
        }
    }

    /**
     * Which of the five install rows a phase that setup.sh prints belongs to (prepare, Ubuntu, system packages, Python,
     * deploy), or -1 when the phase does not move the install forward. "Checking network" is -1 on purpose: it is
     * printed again inside the Ubuntu download, and counting it as the first row would send the list backwards.
     */
    static int installPhase(String name) {
        switch (name) {
            case "Preparing Termux": return 0;
            case "Installing Ubuntu": return 1;
            case "Installing system packages": case "System packages already installed": return 2;
            case "Reusing Python runtime": case "Installing Python packages": return 3;
            case "Dependencies installed": case "Runtime verified": case "Setup complete": return 4;
            case "Runtime rolled back": return 4;
            default: return -1;
        }
    }

    /**
     * The word that says how far a step is, for screen readers (colour alone says nothing to them). {@code state} is a
     * UiKit STATE_* value: 1 done, 2 running, 3 failed, 4 the current step, anything else waiting.
     */
    static int stateWord(int state) {
        switch (state) {
            case 1: return R.string.progress_done;
            case 2: case 4: return R.string.progress_active;
            case 3: return R.string.progress_failed;
            default: return R.string.progress_waiting;
        }
    }

    /** "Installing Ubuntu: In progress": what TalkBack reads for one step. */
    static String describe(String name, String word) {
        return name + ": " + word;
    }

    static String phaseName(String line) {
        return line.substring("phase=".length()).replaceAll(" status=.*$", "");
    }

    static int furthestInstallPhase(List<String> phaseLines) {
        int furthest = -1;
        for (String line : phaseLines) furthest = Math.max(furthest, installPhase(phaseName(line)));
        return furthest;
    }

    /** The install row to show: it only ever moves forward, so a phase line that is missing or unknown keeps the last one. */
    static int advance(int shown, int seen) {
        return Math.max(shown, seen);
    }

    /** The fraction to show: it only ever rises, and a step that does not say how far along it is keeps the last one. */
    static float advance(float shown, float seen) {
        return seen < 0 ? shown : Math.max(shown, seen);
    }

    /** "42%" or "12 MB" for a "Downloading 42%" step, otherwise null. */
    static String downloadAmount(String step) {
        return step != null && step.startsWith(DOWNLOADING) ? step.substring(DOWNLOADING.length()) : null;
    }

    /** How far along the server update is, 0..1, or -1 when the step does not say. */
    static float fraction(String step, int installPhase) {
        if (step == null || step.isEmpty()) return -1f;
        String amount = downloadAmount(step);
        if (amount != null) {
            if (!amount.endsWith("%")) return -1f;
            try {
                float percent = Float.parseFloat(amount.substring(0, amount.length() - 1));
                return 0.10f + 0.50f * Math.max(0f, Math.min(100f, percent)) / 100f;
            } catch (NumberFormatException ignored) {
                return -1f;
            }
        }
        switch (step) {
            case "Repairing Termux packages": return 0.04f;
            case "Checking release": return 0.08f;
            case "Verifying": return 0.62f;
            case "Unpacking": return 0.68f;
            case "Installing": return installPhase < 0 ? 0.72f : 0.72f + 0.28f * (installPhase + 0.5f) / 5f;
            default: return -1f;
        }
    }

    /** Which of the four update stages (prepare, download, unpack, install) a step belongs to, or -1. */
    static int stage(String step) {
        if (step == null) return -1;
        if (downloadAmount(step) != null) return 1;
        switch (step) {
            case "Repairing Termux packages": case "Checking release": return 0;
            case "Verifying": case "Unpacking": return 2;
            case "Installing": return 3;
            default: return -1;
        }
    }

    /** How far through its stage a step is, 0..1, or -1 when it does not say. */
    static float inStage(String step, int installPhase) {
        if (step == null) return -1f;
        String amount = downloadAmount(step);
        if (amount != null) {
            if (!amount.endsWith("%")) return -1f;
            try {
                return Math.max(0f, Math.min(100f, Float.parseFloat(amount.substring(0, amount.length() - 1)))) / 100f;
            } catch (NumberFormatException ignored) {
                return -1f;
            }
        }
        switch (step) {
            case "Repairing Termux packages": return 0.3f;
            case "Checking release": return 0.7f;
            case "Verifying": return 0.3f;
            case "Unpacking": return 0.7f;
            case "Installing": return installPhase < 0 ? 0.05f : (installPhase + 0.5f) / 5f;
            default: return -1f;
        }
    }
}
