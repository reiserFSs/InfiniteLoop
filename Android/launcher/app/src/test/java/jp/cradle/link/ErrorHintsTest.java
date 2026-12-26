package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertNull;

import org.junit.Test;

public class ErrorHintsTest {
    @Test
    public void thePhaseIsTakenFromTheLastFailureLineOfSeveralLines() {
        String detail = "Building selected MODs\nsome output\nphase=Building selected MODs status=failed exit=1 line=300 command=proot-distro";
        assertEquals("Building selected MODs", ErrorHints.phase(detail));
        assertEquals(R.string.err_mod_phase, ErrorHints.messageFor("MOD_APPLY", detail));
    }

    @Test
    public void theReasonAboveTheFailureTrailerDecidesTheMessage() {
        String trailer = "phase=Detecting client Lua bundle status=failed exit=1 line=1004 command=return 1";
        String running = "{\"ok\": false, \"error\": \"Close PGR before changing MODs.\"}\n" + trailer;
        assertEquals(R.string.err_mod_running, ErrorHints.messageFor("MOD_APPLY", running));
        assertEquals("Close PGR before changing MODs. (Detecting client Lua bundle)", ErrorHints.display("MOD_APPLY", running));
        assertEquals(R.string.err_run_install, ErrorHints.messageFor("MOD_APPLY", "Run install first.\n" + trailer));
        assertEquals("Run install first. (Detecting client Lua bundle)", ErrorHints.display("MOD_APPLY", "Run install first.\n" + trailer));
        assertEquals(R.string.err_mod_phase, ErrorHints.messageFor("MOD_APPLY", trailer));
        assertEquals(trailer, ErrorHints.display("MOD_APPLY", trailer));
        assertEquals("exit 1", ErrorHints.display("MOD_APPLY", "exit 1"));
        assertEquals(trailer, ErrorHints.display("UPDATE_FAILED", trailer));
    }

    @Test
    public void aRunningGameIsToldToClose() {
        assertEquals(R.string.err_mod_running, ErrorHints.messageFor("MOD_APPLY", "Close PGR before changing MODs."));
        assertEquals(R.string.err_mod_resources_missing, ErrorHints.messageFor("MOD_APPLY", "DETECTOR_ERROR: game resource index is missing; finish the game download"));
    }

    @Test
    public void anEarlierStepStillRunningOnThePhoneSaysToWait() {
        // modctl.py DEVICE_BUSY, as a refused install reports it.
        String busy = "{\"ok\": false, \"error\": \"An earlier MOD step is still running on the phone; wait a minute, then try again."
            + " (rish command failed with exit 75)\"}\nphase=Installing selected MODs status=failed exit=1 line=2166 command=python3";
        assertEquals(R.string.err_mod_busy, ErrorHints.messageFor("MOD_APPLY", busy));
    }

    @Test
    public void eachLuaBundleDetectionFailureGetsTheMatchingHint() {
        String trailer = "\nphase=Detecting client Lua bundle status=failed exit=1 line=1897 command=return 1";
        String json = "{\"ok\": false, \"error\": \"DETECTOR_ERROR: detector failed (exit 1)\\nmoddetect: ";
        String inPackage = json + "the Lua bundle is only inside the game app (in-package, no copy in its data folder); open the game once and try again, and export the logs if this stays "
            + "(84873 game files are only in the app)\"}" + trailer;
        assertEquals(R.string.err_mod_lua_in_package, ErrorHints.messageFor("MOD_APPLY", inPackage));
        assertEquals(ErrorHints.Fix.EXPORT_LOGS, ErrorHints.fixFor("MOD_APPLY", inPackage));
        String download = json + "no Lua bundle in the game folder (12 needed game files are not in it: still to download); "
            + "open the game once, finish its data download, then try again\"}" + trailer;
        assertEquals(R.string.err_mod_resources_missing, ErrorHints.messageFor("MOD_APPLY", download));
        String unknown = json + "no Lua bundle in the game folder (12 needed game files are not in it: still to download, or inside "
            + "the game app); open the game once, finish its data download, then try again\"}" + trailer;
        assertEquals(R.string.err_mod_resources_missing, ErrorHints.messageFor("MOD_APPLY", unknown));
        // Only InPkgIndex in the game folder (no downloaded index yet): the detector no longer calls this "only in the app".
        String noIndex = json + "no Lua bundle in the game folder (84873 needed game files are not in it: still to download: the "
            + "game has not downloaded its file index yet); open the game once, finish its data download, then try again\"}" + trailer;
        assertEquals(R.string.err_mod_resources_missing, ErrorHints.messageFor("MOD_APPLY", noIndex));
        assertEquals(ErrorHints.Fix.NONE, ErrorHints.fixFor("MOD_APPLY", noIndex));
        String unlisted = json + "the Lua bundle 0123456789abcdef.uab is not in the game index yet; open the game once, finish its "
            + "data download, then try again\"}" + trailer;
        assertEquals(R.string.err_mod_resources_missing, ErrorHints.messageFor("MOD_APPLY", unlisted));
        String mismatch = json + "the game Lua bundle does not match the game index and no saved original matches it: "
            + "0123456789abcdef.uab: bundle and backup do not match index\"}" + trailer;
        assertEquals(R.string.err_mod_generic, ErrorHints.messageFor("MOD_APPLY", mismatch));
        assertEquals(ErrorHints.Fix.EXPORT_LOGS, ErrorHints.fixFor("MOD_APPLY", mismatch));
        String ambiguous = json + "more than one game file is the Lua bundle and none of them can be ruled out: "
            + "0123456789abcdef.uab, 00112233445566ff.uab\"}" + trailer;
        assertEquals(R.string.err_mod_generic, ErrorHints.messageFor("MOD_APPLY", ambiguous));
    }

    @Test
    public void detectionFailuresFromOtherAnglesNameTheirOwnNextStep() {
        String trailer = "\nphase=Detecting client Lua bundle status=failed exit=1 line=1897 command=return 1";
        String json = "{\"ok\": false, \"error\": \"DETECTOR_ERROR: detector failed (exit 1)\\nmoddetect: ";
        String denied = json + "the game folder cannot be read by Shizuku (permission denied): 85000 game files could not be opened\"}" + trailer;
        assertEquals(R.string.err_mod_no_access, ErrorHints.messageFor("MOD_APPLY", denied));
        assertEquals(ErrorHints.Fix.OPEN_SHIZUKU, ErrorHints.fixFor("MOD_APPLY", denied));
        String deniedIndex = "{\"ok\": false, \"error\": \"DETECTOR_ERROR: the game folder cannot be read by Shizuku (permission denied)\"}" + trailer;
        assertEquals(R.string.err_mod_no_access, ErrorHints.messageFor("MOD_APPLY", deniedIndex));
        String budget = json + "checking the game files takes long on this phone (41000 of 85000 checked, progress saved); "
            + "apply MODs again to continue where it stopped\"}" + trailer;
        assertEquals(R.string.err_mod_scan_continue, ErrorHints.messageFor("MOD_APPLY", budget));
        assertEquals(ErrorHints.Fix.MODS, ErrorHints.fixFor("MOD_APPLY", budget));
        // Outlasting rish is a slow scan, never "Shizuku is not running".
        String timeout = "{\"ok\": false, \"error\": \"Checking the game files took longer than 15 minutes on this phone; apply MODs "
            + "again to continue checking.\"}" + trailer;
        assertEquals(R.string.err_mod_scan_continue, ErrorHints.messageFor("MOD_APPLY", timeout));
        assertEquals(ModFlow.Shizuku.UNCHANGED, ModFlow.shizukuAfterFailure(timeout));
        String incomplete = json + "the game index index is incomplete (the file is cut short (4000 of 9000 bytes)): the game is still "
            + "downloading or updating; open the game once, finish its data download, then try again\"}" + trailer;
        assertEquals(R.string.err_mod_resources_missing, ErrorHints.messageFor("MOD_APPLY", incomplete));
        String unknown = json + "the game index is in a format this MOD checker does not know: index: not a UnityFS file (starts with 504b0304)\"}" + trailer;
        assertEquals(R.string.err_mod_index_unknown, ErrorHints.messageFor("MOD_APPLY", unknown));
        assertEquals(ErrorHints.Fix.EXPORT_LOGS, ErrorHints.fixFor("MOD_APPLY", unknown));
        String copy = "{\"ok\": false, \"error\": \"DETECTOR_ERROR: game resource index is missing; another copy of the game for this "
            + "region has its game data: com.herogame.gplay.punishing.grayraven.jp\"}" + trailer;
        assertEquals(R.string.err_mod_other_copy, ErrorHints.messageFor("MOD_APPLY", copy));
        String clone = "{\"ok\": false, \"error\": \"DETECTOR_ERROR: game resource index is missing; the game is also installed in "
            + "another user or app clone (user 999)\"}" + trailer;
        assertEquals(R.string.err_mod_other_copy, ErrorHints.messageFor("MOD_APPLY", clone));
        String region = "{\"ok\": false, \"error\": \"DETECTOR_ERROR: game resource index is missing; the game of another region has "
            + "its game data: com.kurogame.punishing.grayraven.en\"}" + trailer;
        assertEquals(R.string.err_mod_other_region, ErrorHints.messageFor("MOD_APPLY", region));
        String profile = "MODs can only be changed when Termux runs in the phone's main user (not a work profile, second space or dual app).\n"
            + "phase=initializing status=failed exit=1 line=1857 command=die";
        assertEquals(R.string.err_mod_main_user, ErrorHints.messageFor("MOD_APPLY", profile));
        // None of them changed the game's files.
        for (String detail : new String[] {denied, deniedIndex, budget, timeout, incomplete, unknown, copy, clone, region, profile}) {
            assertEquals(detail, true, ModFlow.failedBeforeChange(detail, true));
        }
    }

    @Test
    public void modChecksBeforeTheGameStopsHaveTheirOwnHints() {
        String trailer = "\nphase=initializing status=failed exit=1 line=1790 command=die";
        String space = "No space left on device: 120 MB free in /sdcard/Download/InfiniteLoop/mod-staging, 256 MB needed to change MODs." + trailer;
        assertEquals(R.string.err_no_space, ErrorHints.messageFor("MOD_APPLY", space));
        assertEquals(ErrorHints.Fix.STORAGE, ErrorHints.fixFor("MOD_APPLY", space));
        // A copy that still runs out of room half-way, as modctl reports it.
        String copy = "{\"ok\": false, \"error\": \"[Errno 28] No space left on device\"}\nphase=Installing selected MODs status=failed exit=1 line=1900 command=python3";
        assertEquals(R.string.err_no_space, ErrorHints.messageFor("MOD_APPLY", copy));
        String incomplete = "Server runtime is incomplete." + trailer;
        assertEquals(R.string.err_server_files, ErrorHints.messageFor("MOD_APPLY", incomplete));
        assertEquals(ErrorHints.Fix.UPDATE_SERVER, ErrorHints.fixFor("MOD_APPLY", incomplete));
        String deleted = "bash: /data/data/com.termux/files/home/.local/share/infinite-loop/setup.sh: No such file or directory";
        assertEquals(R.string.err_run_install, ErrorHints.messageFor("MOD_APPLY", deleted));
        assertEquals(ErrorHints.Fix.SETUP, ErrorHints.fixFor("MOD_APPLY", deleted));
        // A run stopped by a signal names the step it stopped at.
        String interrupted = "The MOD change was interrupted (exit 143 (killed by SIGTERM)).\n"
            + "phase=Building selected MODs status=failed exit=143 line=0 command=interrupted";
        assertEquals(R.string.err_mod_phase, ErrorHints.messageFor("MOD_APPLY", interrupted));
        assertEquals("The MOD change was interrupted (exit 143 (killed by SIGTERM)). (Building selected MODs)",
            ErrorHints.display("MOD_APPLY", interrupted));
    }

    @Test
    public void accountFailuresHaveTheirOwnHints() {
        assertEquals(R.string.err_account, ErrorHints.messageFor("ACCOUNT_SELECT", "timed out"));
        assertEquals(R.string.err_account_add, ErrorHints.messageFor("ACCOUNT_ADD", "timed out"));
        assertEquals(R.string.err_account_delete, ErrorHints.messageFor("ACCOUNT_DELETE", "timed out"));
        assertEquals(R.string.err_account_sync, ErrorHints.messageFor("ACCOUNT_SYNC", "Connection refused"));
    }

    @Test
    public void aDisabledTermuxIsToldToBeEnabled() {
        assertEquals(R.string.err_termux_disabled, ErrorHints.messageFor("TERMUX_DISABLED", "Termux is disabled"));
    }

    @Test
    public void shizukuNotRunningIsRecognised() {
        assertEquals(R.string.err_mod_shizuku, ErrorHints.messageFor("MOD_APPLY", "Server is not running"));
    }

    @Test
    public void shizukuWithoutTermuxPermissionIsRecognised() {
        assertEquals(R.string.err_mod_shizuku_auth, ErrorHints.messageFor("MOD_APPLY", "Termux is not allowed in Shizuku; authorize Termux in the Shizuku app"));
    }

    @Test
    public void otherFailedPhasesNameThePhase() {
        String detail = "phase=Building selected MODs status=failed exit=1 line=300 command=proot-distro";
        assertEquals(R.string.err_mod_phase, ErrorHints.messageFor("MOD_APPLY", detail));
        assertEquals("Building selected MODs", ErrorHints.phase(detail));
        assertEquals("", ErrorHints.phase("exit 1"));
    }

    @Test
    public void updateFailuresAreToldApartByTheirCause() {
        assertEquals(R.string.err_update_corrupt, ErrorHints.messageFor("UPDATE_FAILED", "Checksum mismatch; the update was not installed. - Export Logs"));
        assertEquals(R.string.err_update_missing, ErrorHints.messageFor("UPDATE_FAILED", "curl: (22) The requested URL returned error: 404"));
        assertEquals(R.string.err_termux_packages, ErrorHints.messageFor("UPDATE_FAILED", "CANNOT LINK EXECUTABLE \"curl\": cannot locate symbol \"SSL_set_quic_tls_early_data_enabled\""));
        assertEquals(R.string.err_update_network, ErrorHints.messageFor("UPDATE_FAILED", "curl: (6) Could not resolve host: github.com"));
        assertEquals(R.string.err_no_space, ErrorHints.messageFor("UPDATE_FAILED", "tar: write error: No space left on device"));
        assertEquals(R.string.err_update_failed, ErrorHints.messageFor("UPDATE_FAILED", "something else"));
        assertEquals(R.string.err_update_failed, ErrorHints.messageFor("UPDATE_FAILED", "Server stop timed out"));
        assertEquals(R.string.err_update_failed, ErrorHints.messageFor("UPDATE_FAILED", "Termux could not accept the command"));
    }

    @Test
    public void aFailedFirstInstallIsNotCalledAFailedUpdate() {
        assertEquals(R.string.err_install_failed, ErrorHints.messageFor("SERVER_INSTALL_FAILED", "Runtime update exit 1"));
        assertEquals(R.string.err_install_failed, ErrorHints.messageFor("SERVER_INSTALL_FAILED", null));
        assertEquals(ErrorHints.Fix.EXPORT_LOGS, ErrorHints.fixFor("SERVER_INSTALL_FAILED", "Runtime update exit 1"));
        // A known cause keeps its own message and fix, as for an update.
        assertEquals(R.string.err_no_space, ErrorHints.messageFor("SERVER_INSTALL_FAILED",
            "Runtime update exit 1: No space left on device: 900 MB free, 1536 MB needed for the update."));
        assertEquals(ErrorHints.Fix.STORAGE, ErrorHints.fixFor("SERVER_INSTALL_FAILED", "tar: write error: No space left on device"));
        assertEquals(R.string.err_device_abi, ErrorHints.messageFor("SERVER_INSTALL_FAILED", "Install requires an ARM64 device."));
        assertEquals(ErrorHints.Fix.UPGRADE_TERMUX, ErrorHints.fixFor("SERVER_INSTALL_FAILED",
            "Runtime update exit 1: curl does not work. Open Termux and run: apt update && apt full-upgrade -y"));
    }

    @Test
    public void theJournalsReasonDecidesTheMessageWhenTermuxsResultNeverCame() {
        assertEquals(R.string.err_no_space, ErrorHints.messageFor("UPDATE_FAILED",
            UpdateStatus.parse("1\nreason=No space left on device: 900 MB free, 1536 MB needed for the update.").failureDetail()));
        assertEquals(R.string.err_update_corrupt, ErrorHints.messageFor("UPDATE_FAILED",
            UpdateStatus.parse("1\nreason=Checksum mismatch; the update was not installed.").failureDetail()));
        assertEquals(R.string.err_device_abi, ErrorHints.messageFor("UPDATE_FAILED",
            UpdateStatus.parse("1\nreason=Install requires an ARM64 device. This Termux runs on armv7l.").failureDetail()));
        assertEquals(R.string.err_update_failed, ErrorHints.messageFor("UPDATE_FAILED", UpdateStatus.parse("1").failureDetail()));
    }

    @Test
    public void aLockAnotherTaskStillHoldsSaysToWaitAndRetry() {
        String[][] cases = {
            {"UPDATE_FAILED", "Another runtime update is still active."},
            {"UPDATE_FAILED", "Runtime update exit 1: Another runtime operation is active."},
            {"SERVER_INSTALL_FAILED", "Another runtime operation is active."},
            {"UPDATE_FAILED", "The server is running or being installed.\nphase=Installing status=failed exit=1"},
            {"MOD_APPLY", "Another MOD operation is active."},
            {"MOD_APPLY", "Another runtime update is still active.\nphase=initializing status=failed exit=1 line=1700 command=die"},
            {"MOD_APPLY", "Another runtime operation is active."},
            {"MOD_APPLY", "Another operation is using the runtime files."},
            {"SERVER_START_FAILED", "Stopping the server left running by a closed Termux session.\nAlready running."},
            {"SERVER_START_FAILED", "The server is running or being installed."},
        };
        for (String[] item : cases) {
            assertEquals(item[1], R.string.err_busy_retry, ErrorHints.messageFor(item[0], item[1]));
            // Waiting is the fix: no button, and never "send the logs".
            assertEquals(item[1], ErrorHints.Fix.NONE, ErrorHints.fixFor(item[0], item[1]));
        }
        // Only the scripts' own lock messages: an app download already running is not one of them.
        assertEquals(R.string.err_download, ErrorHints.messageFor("APP_UPDATE", "IOException: Download already running"));
        assertEquals(R.string.err_server_start, ErrorHints.messageFor("SERVER_START_FAILED", "MongoDB did not start."));
    }

    @Test
    public void startFailuresThatARetryCannotFixSayWhatWill() {
        assertEquals(R.string.err_server_files, ErrorHints.messageFor("SERVER_START_FAILED", "Server runtime is incomplete."));
        assertEquals(ErrorHints.Fix.UPDATE_SERVER, ErrorHints.fixFor("SERVER_START_FAILED", "Server runtime is incomplete."));
        String proxy = "Update the server before enabling the outbound proxy.";
        assertEquals(R.string.err_proxy_needs_update, ErrorHints.messageFor("SERVER_START_FAILED", proxy));
        assertEquals(ErrorHints.Fix.UPDATE_SERVER, ErrorHints.fixFor("SERVER_START_FAILED", proxy));
        assertEquals(R.string.public_address_invalid, ErrorHints.messageFor("SERVER_START_FAILED", "Invalid public server address."));
        assertEquals(ErrorHints.Fix.SERVER_ADDRESS, ErrorHints.fixFor("SERVER_START_FAILED", "Invalid public server address."));
    }

    @Test
    public void unknownCodesGetTheGenericMessageAndTheLogExport() {
        assertEquals(R.string.err_generic, ErrorHints.messageFor("SOMETHING_NEW", "x"));
        assertEquals(ErrorHints.Fix.EXPORT_LOGS, ErrorHints.fixFor("SOMETHING_NEW", "x"));
    }

    @Test
    public void everyCodeTheLauncherReportsHasItsOwnMessageOrTheGenericOne() {
        String[] codes = {"SERVER_START_TIMEOUT", "SERVER_STOP_TIMEOUT", "SERVER_START_FAILED", "TERMUX_MISSING", "TERMUX_DISABLED",
            "TERMUX_PERMISSION", "TERMUX_SERVICE", "TERMUX_START_BLOCKED", "MOD_SERVER", "MOD_CLIENT", "UPDATE_FAILED", "APP_UPDATE",
            "DEPENDENCY", "RELAY", "RELAY_DISPATCH", "VPN_DENIED", "ACCOUNT_SELECT", "ACCOUNT_ADD", "ACCOUNT_DELETE", "ACCOUNT_SYNC",
            "LAUNCH", "MOD_APPLY", "SERVER_DROPPED", "MOD_STALE", "PUBLIC_ADDRESS", "MOD_UNFINISHED", "MOD_LIST", "MOD_INTERRUPTED", "TERMUX_NO_ANSWER", "TERMUX_UNSUPPORTED", "INSTALL_FAILED",
            "SERVER_INSTALL_FAILED"};
        for (String code : codes) {
            assertEquals(code, true, ErrorHints.messageFor(code, null) != 0);
            assertEquals(code, true, ErrorHints.messageFor(code, null) != R.string.err_generic);
        }
    }

    @Test
    public void aGameThatNeedsItsModsAppliedAgainOffersTheModSettings() {
        assertEquals(R.string.err_mod_stale, ErrorHints.messageFor("MOD_STALE", "The game was updated or installed again while the MODs were changed"));
        assertEquals(ErrorHints.Fix.MODS, ErrorHints.fixFor("MOD_STALE", "Could not save the applied MOD state"));
        assertEquals(R.string.err_mod_client, ErrorHints.messageFor("MOD_CLIENT", "Game package not found: com.example"));
        assertEquals(R.string.public_address_invalid, ErrorHints.messageFor("PUBLIC_ADDRESS", "Custom server address is invalid"));
    }

    @Test
    public void theModListNeedsANewerServerOrAnotherTry() {
        String older = "Usage: bash setup.sh {install <server-arm64.tar.gz>|start|stop}\nphase=initializing status=failed exit=1";
        assertEquals(R.string.err_mod_needs_update, ErrorHints.messageFor("MOD_LIST", older));
        assertEquals(ErrorHints.Fix.UPDATE_SERVER, ErrorHints.fixFor("MOD_LIST", older));
        assertEquals(R.string.err_mod_list, ErrorHints.messageFor("MOD_LIST", "Termux did not answer the MOD list request"));
        assertEquals(ErrorHints.Fix.NONE, ErrorHints.fixFor("MOD_LIST", "Termux did not answer the MOD list request"));
        // Applying: a MOD deleted since the list was read, or an older server that knows only the GM and Lua switches.
        String trailer = "\nphase=initializing status=failed exit=1 line=1 command=die";
        assertEquals(R.string.err_mod_missing, ErrorHints.messageFor("MOD_APPLY", "A chosen MOD is no longer on the phone: my-mod." + trailer));
        assertEquals(R.string.err_mod_needs_update, ErrorHints.messageFor("MOD_APPLY",
            "Usage: bash setup.sh mod-apply <package> <gm:0|1> <lua:0|1>" + trailer));
        assertEquals(ErrorHints.Fix.UPDATE_SERVER, ErrorHints.fixFor("MOD_APPLY",
            "Usage: bash setup.sh mod-apply <package> <gm:0|1> <lua:0|1>" + trailer));
        assertEquals(true, ModFlow.fixLeads(ErrorHints.Fix.UPDATE_SERVER));
    }

    @Test
    public void anUnfinishedModCommandAsksToApplyOrRestoreFromTheModSettings() {
        assertEquals(R.string.err_mod_unfinished, ErrorHints.messageFor("MOD_UNFINISHED", "The last MOD apply or restore failed"));
        assertEquals(ErrorHints.Fix.MODS, ErrorHints.fixFor("MOD_UNFINISHED", null));
    }

    @Test
    public void aModChangeCutOffByAClosedTermuxOffersOnlyTryAgain() {
        // The MOD screen's own button reads "Try again": no second button (logs to send) beside the message.
        assertEquals(R.string.err_mod_interrupted, ErrorHints.messageFor("MOD_INTERRUPTED", "MOD apply interrupted: run ended"));
        assertEquals(ErrorHints.Fix.NONE, ErrorHints.fixFor("MOD_INTERRUPTED", "MOD apply interrupted: run ended"));
        assertEquals(false, ModFlow.fixLeads(ErrorHints.fixFor("MOD_INTERRUPTED", null)));
    }

    @Test
    public void aTermuxThatStoppedAnsweringOffersTheLogExport() {
        assertEquals(R.string.err_termux_no_answer, ErrorHints.messageFor("TERMUX_NO_ANSWER", "MOD command got no answer"));
        assertEquals(ErrorHints.Fix.EXPORT_LOGS, ErrorHints.fixFor("TERMUX_NO_ANSWER", null));
    }

    @Test
    public void anUnusableCustomServerAddressOffersTheServerSettings() {
        assertEquals(ErrorHints.Fix.SERVER_ADDRESS, ErrorHints.fixFor("PUBLIC_ADDRESS", "Custom server address is invalid"));
        assertEquals(ErrorHints.Fix.SERVER_ADDRESS, ErrorHints.fixFor("PUBLIC_ADDRESS", null));
    }

    @Test
    public void anUpdateWithNoPublishedBuildInformationSaysSo() {
        assertEquals(R.string.server_update_unavailable, ErrorHints.messageFor("UPDATE_FAILED", ErrorHints.UPDATE_INFO_UNAVAILABLE));
        assertEquals(ErrorHints.Fix.NONE, ErrorHints.fixFor("UPDATE_FAILED", ErrorHints.UPDATE_INFO_UNAVAILABLE));
    }

    @Test
    public void aFailedNetworkCheckIsExplainedAsAConnectionProblem() {
        assertEquals(R.string.err_update_network, ErrorHints.messageFor("UPDATE_FAILED",
            "Network check failed: could not resolve host github.com (Ubuntu image). Connect to the internet and try again."));
        assertEquals(R.string.err_update_network, ErrorHints.messageFor("UPDATE_FAILED",
            "Network check failed: timed out connecting to packages.termux.dev (Termux packages)."));
    }

    @Test
    public void aMissingOrBrokenBundledPackageSetIsAComponentsFailure() {
        assertEquals(R.string.err_update_packages, ErrorHints.messageFor("UPDATE_FAILED", "The offline package set is missing from the release."));
        assertEquals(R.string.err_update_packages, ErrorHints.messageFor("UPDATE_FAILED", "Could not install the bundled Python packages."));
    }

    @Test
    public void eachSelfFixableErrorOffersExactlyTheActionThatFixesIt() {
        assertEquals(ErrorHints.Fix.ALLOW_TERMUX, ErrorHints.fixFor("TERMUX_PERMISSION", "Permission not granted"));
        assertEquals(ErrorHints.Fix.TERMUX_SETTINGS, ErrorHints.fixFor("TERMUX_DISABLED", null));
        assertEquals(ErrorHints.Fix.OPEN_TERMUX, ErrorHints.fixFor("TERMUX_START_BLOCKED", "IllegalStateException"));
        assertEquals(ErrorHints.Fix.UPGRADE_TERMUX, ErrorHints.fixFor("UPDATE_FAILED", "CANNOT LINK EXECUTABLE \"curl\""));
        assertEquals(ErrorHints.Fix.OPEN_SHIZUKU, ErrorHints.fixFor("MOD_APPLY", "Termux is not allowed in Shizuku."));
        assertEquals(ErrorHints.Fix.OPEN_SHIZUKU, ErrorHints.fixFor("MOD_APPLY", "Shizuku is not running."));
        assertEquals(ErrorHints.Fix.STORAGE, ErrorHints.fixFor("UPDATE_FAILED", "write: No space left on device"));
        assertEquals(ErrorHints.Fix.EXPORT_LOGS, ErrorHints.fixFor("SERVER_START_TIMEOUT", ""));
        assertEquals(ErrorHints.Fix.EXPORT_LOGS, ErrorHints.fixFor("UPDATE_FAILED", "exit 1"));
    }

    @Test
    public void errorsTheUserCannotFixThemselvesOfferNoButton() {
        assertEquals(ErrorHints.Fix.NONE, ErrorHints.fixFor("MOD_APPLY", "Close PGR before changing MODs."));
        assertEquals(ErrorHints.Fix.NONE, ErrorHints.fixFor("UPDATE_FAILED", "curl: (6) Could not resolve host"));
        assertEquals(ErrorHints.Fix.NONE, ErrorHints.fixFor(null, null));
    }

    @Test
    public void aRefusedOrRevokedVpnSaysSoAndOffersVpnSettings() {
        assertEquals(R.string.err_vpn_denied, ErrorHints.messageFor("VPN_DENIED", "VPN consent not granted"));
        assertEquals(R.string.err_vpn_revoked, ErrorHints.messageFor("RELAY", "RELAY_REVOKED"));
        assertEquals(R.string.err_relay, ErrorHints.messageFor("RELAY", "RELAY_START_TIMEOUT"));
        assertEquals(ErrorHints.Fix.VPN_SETTINGS, ErrorHints.fixFor("VPN_DENIED", ""));
        assertEquals(ErrorHints.Fix.VPN_SETTINGS, ErrorHints.fixFor("RELAY", "RELAY_REVOKED"));
        // A relay that would not start, even after the quiet retry, is brought back by restarting the server.
        assertEquals(ErrorHints.Fix.RESTART_SERVER, ErrorHints.fixFor("RELAY", "RELAY_START_TIMEOUT"));
        assertEquals(ErrorHints.Fix.RESTART_SERVER, ErrorHints.fixFor("RELAY_DISPATCH", "IllegalStateException: VPN service unavailable"));
        assertEquals(R.string.err_vpn_denied, ErrorHints.messageFor("RELAY", "RELAY_ESTABLISH: No tunnel returned"));
        assertEquals(ErrorHints.Fix.VPN_SETTINGS, ErrorHints.fixFor("RELAY", "RELAY_ESTABLISH: No tunnel returned"));
    }

    @Test
    public void aVpnThatAndroidWillNotEvenAskForPointsToTheVpnSettings() {
        // VpnService.prepare throws while another app's always-on VPN is in lockdown; the launcher reports that as
        // VPN_DENIED with the exception, and the button opens the VPN settings where the other VPN is turned off.
        String lockdown = "VPN unavailable: " + ErrorHints.describe(new IllegalStateException("Unavailable in lockdown mode"));
        assertEquals("VPN unavailable: IllegalStateException: Unavailable in lockdown mode", lockdown);
        assertEquals(R.string.err_vpn_denied, ErrorHints.messageFor("VPN_DENIED", lockdown));
        assertEquals(ErrorHints.Fix.VPN_SETTINGS, ErrorHints.fixFor("VPN_DENIED", lockdown));
        String noScreen = "VPN unavailable: " + ErrorHints.describe(new RuntimeException("No Activity found to handle Intent"));
        assertEquals(ErrorHints.Fix.VPN_SETTINGS, ErrorHints.fixFor("VPN_DENIED", noScreen));
    }

    @Test
    public void anOlderServerConnectionModPointingElsewhereSaysToApplyTheModsAgainAndOpensThem() {
        String detail = "An older server connection MOD in the game's files points at another server";
        assertEquals(R.string.err_mod_stale, ErrorHints.messageFor("MOD_STALE", detail));
        assertEquals(ErrorHints.Fix.MODS, ErrorHints.fixFor("MOD_STALE", detail));
        assertEquals(ErrorHints.Fix.MODS, ErrorHints.fixFor("MOD_STALE", "Could not save the MOD state"));
        assertEquals(ErrorHints.Fix.GET_GAME, ErrorHints.fixFor("MOD_CLIENT", "EN client not installed"));
        assertEquals(ErrorHints.Fix.GET_GAME, ErrorHints.fixFor("MOD_CLIENT", "Game package not found: com.example"));
    }

    @Test
    public void aServerThatStoppedUnderTheGameOffersToLetTermuxRun() {
        assertEquals(R.string.err_server_dropped, ErrorHints.messageFor("SERVER_DROPPED", "x"));
        assertEquals(ErrorHints.Fix.TERMUX_BATTERY, ErrorHints.fixFor("SERVER_DROPPED", "x"));
    }

    @Test
    public void theCopiedReportHasTheWholeCauseAndVersionsButNoSecrets() {
        String detail = "x".repeat(600) + " password=hunter2\nphase=Building selected MODs status=failed exit=1";
        String report = ErrorHints.report("MOD_APPLY", detail, "1.5.6", 34);
        assertEquals(true, report.startsWith("Infinite Loop 1.5.6 · Android API 34\nMOD_APPLY · phase: Building selected MODs\n"));
        assertEquals(true, report.contains("x".repeat(600)));
        assertEquals(false, report.contains("hunter2"));
        assertEquals("Infinite Loop 1.5.6 · Android API 34\nVPN_DENIED", ErrorHints.report("VPN_DENIED", null, "1.5.6", 34));
    }

    @Test
    public void aFailedDownloadSaysWhetherTheNetworkTheFileOrTheStorageFailed() {
        assertEquals(R.string.err_download, ErrorHints.messageFor("DEPENDENCY", "Termux: UnknownHostException: github.com"));
        assertEquals(R.string.err_download_corrupt, ErrorHints.messageFor("DEPENDENCY", "Termux: IOException: Checksum mismatch"));
        assertEquals(R.string.err_download_corrupt, ErrorHints.messageFor("APP_UPDATE", "EOFException"));
        assertEquals(R.string.err_no_space, ErrorHints.messageFor("DEPENDENCY", "Shizuku: IOException: write failed: ENOSPC (No space left on device)"));
        assertEquals(ErrorHints.Fix.STORAGE, ErrorHints.fixFor("DEPENDENCY", "IOException: No space left on device"));
        assertEquals(ErrorHints.Fix.STORAGE, ErrorHints.fixFor("APP_UPDATE", "IOException: 54 MB more free storage is required"));
    }

    @Test
    public void aStartThatEndedEarlySaysWhatToDoFromItsLastLines() {
        assertEquals(R.string.err_port_busy, ErrorHints.messageFor("SERVER_START_FAILED", "phase=start status=failed\nPort 8080 is already in use."));
        assertEquals(ErrorHints.Fix.NONE, ErrorHints.fixFor("SERVER_START_FAILED", "Port 27017 is already in use."));
        assertEquals(R.string.err_no_space, ErrorHints.messageFor("SERVER_START_FAILED", "mongod: No space left on device"));
        assertEquals(R.string.err_run_install, ErrorHints.messageFor("SERVER_START_FAILED", "Run install first."));
        assertEquals(R.string.err_server_start, ErrorHints.messageFor("SERVER_START_FAILED", "MongoDB exited with status 14."));
        assertEquals(ErrorHints.Fix.EXPORT_LOGS, ErrorHints.fixFor("SERVER_START_FAILED", "Could not start"));
    }

    @Test
    public void anExceptionIsDescribedWithItsCausesOnceAndRedacted() {
        java.io.IOException wrapped = new java.io.IOException(new java.net.UnknownHostException("github.com"));
        assertEquals("IOException ← UnknownHostException: github.com", ErrorHints.describe(wrapped));
        assertEquals("IOException: Checksum mismatch", ErrorHints.describe(new java.io.IOException("Checksum mismatch")));
        assertEquals(false, ErrorHints.describe(new java.io.IOException("https://user:pass@example.com/x")).contains("pass@"));
        RuntimeException loop = new RuntimeException("a");
        RuntimeException other = new RuntimeException("b", loop);
        loop.initCause(other);
        assertEquals("RuntimeException: a ← RuntimeException: b", ErrorHints.describe(loop));
    }

    @Test
    public void aPhoneThatCannotRunTheServerOrIsFullSaysSoBeforeAnyDownload() {
        String abi = Dependencies.deviceIssue(new String[] {"x86_64"}, 1L << 30, Dependencies.Kind.TERMUX);
        String full = Dependencies.deviceIssue(new String[] {"arm64-v8a"}, 1L << 20, Dependencies.Kind.TERMUX);
        assertEquals(R.string.err_device_abi, ErrorHints.messageFor("DEPENDENCY", abi));
        assertEquals(ErrorHints.Fix.NONE, ErrorHints.fixFor("DEPENDENCY", abi));
        assertEquals(R.string.err_no_space, ErrorHints.messageFor("DEPENDENCY", full));
        assertEquals(ErrorHints.Fix.STORAGE, ErrorHints.fixFor("DEPENDENCY", full));
        // A Termux installed by hand on such a phone: the server install says the same, whether the launcher or the
        // runtime script finds it, never "check your connection".
        assertEquals(R.string.err_device_abi, ErrorHints.messageFor("UPDATE_FAILED", Dependencies.serverIssue(new String[] {"x86_64"})));
        assertEquals(R.string.err_device_abi, ErrorHints.messageFor("UPDATE_FAILED",
            "Install requires an ARM64 device.\nphase=initializing status=failed exit=1 line=1040 command=die · Export Logs"));
        assertNull(Dependencies.serverIssue(new String[] {"arm64-v8a", "armeabi-v7a"}));
    }

    @Test
    public void aMissingTermuxOrServerLeadsBackToSetupEvenAfterSkipping() {
        assertEquals(ErrorHints.Fix.SETUP, ErrorHints.fixFor("TERMUX_MISSING", "Termux not installed"));
        assertEquals(ErrorHints.Fix.SETUP, ErrorHints.fixFor("MOD_APPLY", "Run install first."));
        assertEquals(ErrorHints.Fix.SETUP, ErrorHints.fixFor("UPDATE_FAILED", "Run install first"));
    }

    @Test
    public void aRefusedGameApkSaysWhichPartOfTheSelectionIsWrong() {
        assertEquals(R.string.official_apk_err_signer, ErrorHints.officialApk("IOException: APK does not match the official signing certificate"));
        assertEquals(R.string.err_no_space, ErrorHints.officialApk("IOException: 812 MB more free storage is required"));
        assertEquals(R.string.official_apk_err_not_apk, ErrorHints.officialApk("IOException: Not an APK or APK bundle ← ZipException: zip END header not found"));
        assertEquals(R.string.official_apk_err_incomplete, ErrorHints.officialApk("IOException: Incomplete APK set"));
        assertEquals(R.string.local_apk_already, ErrorHints.officialApk("IOException: The game is already patched for local play"));
        assertEquals(R.string.official_apk_err_incomplete, ErrorHints.officialApk("IOException: Include the APK containing the ARM64 game loader"));
        assertEquals(R.string.official_apk_err_mixed, ErrorHints.officialApk("IOException: APK versions do not match"));
        assertEquals(R.string.official_apk_err_package, ErrorHints.officialApk("IOException: Package or split mismatch"));
        assertEquals(R.string.official_apk_err_older, ErrorHints.officialApk("IOException: APK is older than the current installation"));
        assertEquals(R.string.official_apk_err_pending, ErrorHints.officialApk("IOException: Another installation is pending"));
        assertEquals(R.string.err_no_space, ErrorHints.officialApk("IOException: write failed: ENOSPC (No space left on device)"));
        assertEquals(R.string.official_apk_prepare_failed, ErrorHints.officialApk(null));
    }

    @Test
    public void aFailedModPhaseIsNamedInTheUsersLanguageOrLeftOut() {
        String detect = "phase=Detecting client Lua bundle status=failed exit=1 line=1004 command=return 1";
        assertEquals(R.string.mod_phase_detect, ErrorHints.modPhase("Detecting client Lua bundle"));
        assertEquals(R.string.mod_phase_stage, ErrorHints.modPhase("Staging original Lua bundle"));
        assertEquals(R.string.mod_phase_build, ErrorHints.modPhase("Building selected MODs"));
        assertEquals(R.string.mod_phase_install, ErrorHints.modPhase("Installing selected MODs"));
        assertEquals(R.string.err_mod_phase, ErrorHints.messageFor("MOD_APPLY", detect));
        assertEquals(R.string.mod_phase_detect, ErrorHints.messageArgument("MOD_APPLY", detect));
        // A phase with no translation never puts setup.sh's English on screen: the message leaves it out.
        String unknown = "phase=initializing status=failed exit=1 line=40 command=die";
        assertEquals(0, ErrorHints.modPhase("initializing"));
        assertEquals(R.string.err_mod_generic, ErrorHints.messageFor("MOD_APPLY", unknown));
        assertEquals(0, ErrorHints.messageArgument("MOD_APPLY", unknown));
        assertEquals(ErrorHints.Fix.EXPORT_LOGS, ErrorHints.fixFor("MOD_APPLY", unknown));
        // Other messages have no placeholder to fill; the copied report still names the phase.
        assertEquals(0, ErrorHints.messageArgument("UPDATE_FAILED", detect));
        assertEquals(true, ErrorHints.report("MOD_APPLY", unknown, "1.6.1", 34).contains("phase: initializing"));
    }

    @Test
    public void modsWithoutTheServersPythonEnvironmentOfferToInstallTheServerAgain() {
        // The environment is made when the server is installed (setup.sh install_python_runtime), and a start checks it
        // first: starting the server cannot bring it back, installing the server again does.
        String venv = "Start the server once before applying MODs.\nphase=Building selected MODs status=failed exit=1";
        assertEquals(R.string.err_server_files, ErrorHints.messageFor("MOD_APPLY", venv));
        assertEquals(ErrorHints.Fix.UPDATE_SERVER, ErrorHints.fixFor("MOD_APPLY", venv));
        assertEquals(ErrorHints.Fix.START_SERVER, ErrorHints.fixFor("MOD_SERVER", "x"));
        assertEquals(ErrorHints.Fix.START_SERVER, ErrorHints.fixFor("MOD_APPLY", "Start Infinite Loop Server and VPN first."));
    }

    @Test
    public void accountFailuresOfferARestartOfTheServer() {
        for (String code : new String[] {"ACCOUNT_SELECT", "ACCOUNT_ADD", "ACCOUNT_DELETE", "ACCOUNT_SYNC"}) {
            assertEquals(code, ErrorHints.Fix.RESTART_SERVER, ErrorHints.fixFor(code, "Connection refused"));
        }
    }

    @Test
    public void aCommandTermuxNeverReceivedIsATermuxErrorWithItsOwnFix() {
        assertEquals("TERMUX_MISSING", ErrorHints.termuxSendFailure(false, false, false));
        assertEquals("TERMUX_DISABLED", ErrorHints.termuxSendFailure(true, true, true));
        assertEquals("TERMUX_PERMISSION", ErrorHints.termuxSendFailure(true, false, false));
        assertEquals("TERMUX_SERVICE", ErrorHints.termuxSendFailure(true, false, true));
        assertEquals(ErrorHints.Fix.OPEN_TERMUX, ErrorHints.fixFor(ErrorHints.termuxSendFailure(true, false, true),
            "Could not request account creation from Termux"));
        assertEquals(ErrorHints.Fix.ALLOW_TERMUX, ErrorHints.fixFor(ErrorHints.termuxSendFailure(true, false, false), null));
        assertEquals(ErrorHints.Fix.SETUP, ErrorHints.fixFor(ErrorHints.termuxSendFailure(false, false, false), null));
    }

    @Test
    public void anErrorIsClearedOnlyByWhatProvesItIsOver() {
        assertEquals(true, ErrorHints.clearedBy("ACCOUNT_SYNC", ErrorHints.Recovery.ACCOUNTS_LISTED));
        assertEquals(true, ErrorHints.clearedBy("MOD_APPLY", "Start Infinite Loop Server and VPN first.", ErrorHints.Recovery.SERVICES_READY));
        assertEquals(false, ErrorHints.clearedBy("MOD_APPLY", "Start Infinite Loop Server and VPN first.", ErrorHints.Recovery.ACCOUNTS_LISTED));
        // Missing server files are not fixed by a server that answers.
        assertEquals(false, ErrorHints.clearedBy("MOD_APPLY", "Start the server once before applying MODs.", ErrorHints.Recovery.SERVICES_READY));
        assertEquals(false, ErrorHints.clearedBy("MOD_APPLY", "something else", ErrorHints.Recovery.SERVICES_READY));
        assertEquals(false, ErrorHints.clearedBy("ACCOUNT_SELECT", ErrorHints.Recovery.ACCOUNTS_LISTED));
        assertEquals(false, ErrorHints.clearedBy("ACCOUNT_ADD", ErrorHints.Recovery.ACCOUNTS_LISTED));
        assertEquals(false, ErrorHints.clearedBy("ACCOUNT_SYNC", ErrorHints.Recovery.SERVICES_READY));
        assertEquals(true, ErrorHints.clearedBy("SERVER_START_TIMEOUT", ErrorHints.Recovery.SERVICES_READY));
        assertEquals(true, ErrorHints.clearedBy("SERVER_START_FAILED", ErrorHints.Recovery.SERVICES_READY));
        assertEquals(true, ErrorHints.clearedBy("MOD_SERVER", ErrorHints.Recovery.SERVICES_READY));
        assertEquals(false, ErrorHints.clearedBy("SERVER_STOP_TIMEOUT", ErrorHints.Recovery.SERVICES_READY));
        assertEquals(false, ErrorHints.clearedBy("SERVER_DROPPED", ErrorHints.Recovery.SERVICES_READY));
        assertEquals(false, ErrorHints.clearedBy("TERMUX_PERMISSION", ErrorHints.Recovery.SERVICES_READY));
        assertEquals(false, ErrorHints.clearedBy("RELAY", ErrorHints.Recovery.SERVICES_READY));
        assertEquals(false, ErrorHints.clearedBy(null, ErrorHints.Recovery.SERVICES_READY));
        assertEquals(false, ErrorHints.clearedBy("ACCOUNT_SYNC", null));
    }

    @Test
    public void aTermuxThatCannotGrantThePermissionIsReplacedNotAskedAgain() {
        assertEquals(ErrorHints.PermissionStep.UNSUPPORTED_TERMUX, ErrorHints.termuxPermissionStep(true, false, false, false));
        assertEquals(ErrorHints.PermissionStep.UNSUPPORTED_TERMUX, ErrorHints.termuxPermissionStep(true, false, true, false));
        assertEquals(ErrorHints.PermissionStep.REQUEST, ErrorHints.termuxPermissionStep(true, true, false, false));
        assertEquals(ErrorHints.PermissionStep.REQUEST, ErrorHints.termuxPermissionStep(true, true, true, true));
        assertEquals(ErrorHints.PermissionStep.OPEN_SETTINGS, ErrorHints.termuxPermissionStep(true, true, true, false));
        // With no Termux at all there is no definition to look for; the wizard installs Termux first.
        assertEquals(ErrorHints.PermissionStep.REQUEST, ErrorHints.termuxPermissionStep(false, false, false, false));
        assertEquals(R.string.err_termux_unsupported, ErrorHints.messageFor("TERMUX_UNSUPPORTED", "not defined"));
        assertEquals(ErrorHints.Fix.REPLACE_TERMUX, ErrorHints.fixFor("TERMUX_UNSUPPORTED", "not defined"));
    }

    @Test
    public void aRefusedPermissionDialogSaysWhyItIsNeeded() {
        assertEquals(R.string.err_termux_permission_denied, ErrorHints.messageFor("TERMUX_PERMISSION", ErrorHints.TERMUX_PERMISSION_DENIED));
        assertEquals(ErrorHints.Fix.ALLOW_TERMUX, ErrorHints.fixFor("TERMUX_PERMISSION", ErrorHints.TERMUX_PERMISSION_DENIED));
        assertEquals(R.string.err_termux_permission, ErrorHints.messageFor("TERMUX_PERMISSION", "Permission not granted"));
    }

    @Test
    public void aRefusedInstallIsShownWithItsFix() {
        String storage = InstallFailure.detail(InstallFailure.STORAGE, "com.termux", "INSTALL_FAILED_INSUFFICIENT_STORAGE");
        assertEquals(R.string.install_failed_storage, ErrorHints.messageFor("INSTALL_FAILED", storage));
        assertEquals(ErrorHints.Fix.STORAGE, ErrorHints.fixFor("INSTALL_FAILED", storage));
        String conflict = InstallFailure.detail(InstallFailure.CONFLICT, "com.termux", "INSTALL_FAILED_UPDATE_INCOMPATIBLE");
        assertEquals(R.string.install_conflict, ErrorHints.messageFor("INSTALL_FAILED", conflict));
        assertEquals(ErrorHints.Fix.REPLACE_TERMUX, ErrorHints.fixFor("INSTALL_FAILED", conflict));
        // The installer's English never reaches the screen, only the report.
        assertEquals(true, ErrorHints.report("INSTALL_FAILED", conflict, "1.6.1", 34).contains("INSTALL_FAILED_UPDATE_INCOMPATIBLE"));
    }

    @Test
    public void modFailuresNameTheirOwnCauseAndFix() {
        String trailer = "\nphase=Installing selected MODs status=failed exit=1 line=1790 command=python3";
        // A full phone: free space first, never "send the logs".
        assertEquals(R.string.err_no_space, ErrorHints.messageFor("MOD_APPLY", "cp: write error: No space left on device" + trailer));
        assertEquals(ErrorHints.Fix.STORAGE, ErrorHints.fixFor("MOD_APPLY", "OSError: [Errno 28] ENOSPC" + trailer));
        // The server's own files: the MOD detector, rish or a Python package is missing.
        assertEquals(R.string.err_server_files, ErrorHints.messageFor("MOD_APPLY", "{\"ok\": false, \"error\": \"MOD detector missing: /x\"}" + trailer));
        assertEquals(R.string.err_server_files, ErrorHints.messageFor("MOD_APPLY",
            "{\"ok\": false, \"unavailable\": true, \"error\": \"rish cannot run: No such file or directory\"}" + trailer));
        assertEquals(R.string.err_server_files, ErrorHints.messageFor("MOD_APPLY", "ModuleNotFoundError: No module named 'UnityPy'" + trailer));
        assertEquals(ErrorHints.Fix.UPDATE_SERVER, ErrorHints.fixFor("MOD_APPLY", "Server runtime is incomplete." + trailer));
        // Termux's own packages out of step.
        assertEquals(ErrorHints.Fix.UPGRADE_TERMUX, ErrorHints.fixFor("MOD_APPLY", "CANNOT LINK EXECUTABLE \"python3\"" + trailer));
        // Shizuku that stopped answering under rish.
        assertEquals(R.string.err_mod_shizuku, ErrorHints.messageFor("MOD_APPLY", "rish timed out after 300s; stdout: ''" + trailer));
        assertEquals(R.string.err_mod_shizuku, ErrorHints.messageFor("MOD_APPLY",
            "{\"ok\": false, \"unavailable\": true, \"error\": \"Shizuku is not running; open Shizuku and start it\"}" + trailer));
        assertEquals(R.string.err_mod_shizuku_auth, ErrorHints.messageFor("MOD_APPLY",
            "{\"ok\": false, \"unavailable\": true, \"error\": \"Termux is not allowed in Shizuku; authorize Termux in the Shizuku app\"}" + trailer));
        // Another MOD or game-files job holds the lock: wait, then try again.
        assertEquals(R.string.err_busy_retry, ErrorHints.messageFor("MOD_APPLY", "Another MOD operation is active.\nphase= status=failed exit=1"));
        // Unknown output never shows: the generic message with Export Logs.
        assertEquals(R.string.err_mod_generic, ErrorHints.messageFor("MOD_APPLY", "Traceback (most recent call last):\nKeyError: 'x'"));
        assertEquals(ErrorHints.Fix.EXPORT_LOGS, ErrorHints.fixFor("MOD_APPLY", "Traceback (most recent call last):\nKeyError: 'x'"));
    }

    @Test
    public void aShizukuErrorOfAModChangeGoesOnceShizukuRuns() {
        assertEquals(true, ErrorHints.clearedBy("MOD_APPLY", "Shizuku is not running; open Shizuku and start it", ErrorHints.Recovery.SHIZUKU_RUNNING));
        assertEquals(true, ErrorHints.clearedBy("MOD_APPLY", "Termux is not allowed in Shizuku; authorize Termux", ErrorHints.Recovery.SHIZUKU_RUNNING));
        assertEquals(false, ErrorHints.clearedBy("MOD_APPLY", "Close PGR before changing MODs.", ErrorHints.Recovery.SHIZUKU_RUNNING));
        assertEquals(false, ErrorHints.clearedBy("MOD_UNFINISHED", "x", ErrorHints.Recovery.SHIZUKU_RUNNING));
        assertEquals(false, ErrorHints.clearedBy(null, "Shizuku", ErrorHints.Recovery.SHIZUKU_RUNNING));
        assertEquals(false, ErrorHints.clearedBy("MOD_APPLY", "Shizuku is not running", ErrorHints.Recovery.SERVICES_READY));
    }
}
