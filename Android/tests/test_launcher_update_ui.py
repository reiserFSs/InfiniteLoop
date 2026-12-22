import re
import unittest
from pathlib import Path


JAVA = Path(__file__).resolve().parents[1] / "launcher/app/src/main/java/jp/cradle/link"
ACTIVITY = (JAVA / "MainActivity.java").read_text(encoding="utf-8")
RECEIVER = (JAVA / "InstallResultReceiver.java").read_text(encoding="utf-8")


def method(source, name):
    signature = re.search(r"^    (?:[\w.]+ )+\b" + name + r"\([^\n]*\) \{", source, re.M)
    start = signature.end()
    return source[start:source.index("\n    }", start)]


class UpdateScreenTests(unittest.TestCase):
    def test_home_and_update_screen_share_the_actions_and_download_progress(self):
        self.assertIn("renderUpdateActions();", method(ACTIVITY, "renderMain"))
        actions = method(ACTIVITY, "renderUpdateActions")
        for text in ("this::installAppUpdate", 'thinBar("app", appFraction)', "action.setEnabled(canInstallAppUpdate())",
                     "serverUpdateRow()"):
            self.assertIn(text, actions)
        server = method(ACTIVITY, "serverUpdateRow")
        for text in ("this::requestRuntimeUpdate", "R.string.server_revision", "canRequestRuntimeUpdate()"):
            self.assertIn(text, server)
        # The update screen offers the same actions (one of them as its main button) with the same download progress.
        updates = method(ACTIVITY, "renderUpdates")
        for text in ("this::installAppUpdate", "update.setEnabled(canInstallAppUpdate())", 'thinBar("app", appFraction)',
                     "this::requestRuntimeUpdate", "update.setEnabled(canRequestRuntimeUpdate())", "serverUpdateRow()",
                     "R.string.update_last_success", "R.string.server_revision"):
            self.assertIn(text, updates)
        self.assertIn("HomeSetting.UPDATES, updateSummary()", method(ACTIVITY, "renderSettings"))

    def test_manual_check_refreshes_both_release_sources_and_bypasses_auto_cooldown(self):
        self.assertIn("checkUpdates(true)", method(ACTIVITY, "renderUpdates"))
        self.assertIn("checkUpdates(false)", method(ACTIVITY, "onStart"))
        check = method(ACTIVITY, "checkUpdates")
        self.assertIn("boolean checkApp = manual || (!recentlyChecked && !fresh)", check)
        self.assertIn("if (updateChecking) return", check)
        server = check.index("AppUpdater.checkServer(repository)")
        apk = check.index("if (checkApp) {")
        result = check.index("cacheServerBuild(serverCheck.get())")
        # The server manifest request starts first and runs beside the launcher release list.
        self.assertLess(server, apk)
        self.assertIn('new Thread(serverCheck, "server-update-check").start()', check[server:apk])
        self.assertIn("AppUpdater.check(repository, current, includePrereleases)", check[apk:result])
        self.assertIn("\n            }\n            boolean serverFailed", check[apk:result])
        self.assertIn("boolean success = !appFailure && !serverFailed", check)
        self.assertIn("updateCheckFailed = !success;", check)

    def test_prerelease_toggle_invalidates_cached_update_and_rechecks(self):
        updates = method(ACTIVITY, "renderUpdates")
        for text in ('getBoolean("includePrereleases", false)', 'putBoolean("includePrereleases", enabled)',
                     'remove("availableTag")', 'remove("lastAppCheck")', 'lastUpdateCheckAt = 0',
                     'checkUpdates(true)', 'prereleaseRow.setEnabled(!updateChecking'):
            self.assertIn(text, updates)

    def test_server_metadata_failure_keeps_the_verified_cached_candidate(self):
        select = method(ACTIVITY, "selectRuntimeUpdate")
        fallback = select.split("catch (Exception error)", 1)[1].split("}", 1)[0]
        self.assertIn("choice = cached;", fallback)
        self.assertNotIn("installed.equals", fallback)
        self.assertIn("UpdateChecker.ServerBuild.from", method(ACTIVITY, "cachedServerBuild"))

    def test_pending_install_blocks_duplicate_actions_and_refreshes_on_completion(self):
        self.assertIn("!InstallResultReceiver.pending(this)", method(ACTIVITY, "canInstallAppUpdate"))
        self.assertIn("!canInstallAppUpdate()", method(ACTIVITY, "installAppUpdate"))
        self.assertIn("registerOnSharedPreferenceChangeListener(installStateChanged)", method(ACTIVITY, "onStart"))
        self.assertIn("unregisterOnSharedPreferenceChangeListener(installStateChanged)", method(ACTIVITY, "onStop"))
        self.assertIn("recordedId(context) >= 0", method(RECEIVER, "pending"))
        clear = method(RECEIVER, "finishSession")
        self.assertIn('remove("id")', clear)
        self.assertIn("clearNotification(context)", clear)
        resume = method(RECEIVER, "resumePending")
        self.assertIn("clearSession(context, id)", resume)
        self.assertLess(resume.index("context.startActivity(confirmation)"), resume.index("clearNotification(context)"))
        # A session nobody will finish is abandoned, so the install buttons never stay disabled.
        self.assertIn("InstallSessionCheck.decide(", resume)
        self.assertIn("abandonLater(context, id, session)", resume)
        self.assertIn("preferences.getInt(\"id\", -1) != id", resume)
        self.assertIn("InstallResultReceiver.resumePending(this, id, session, focused && hasWindowFocus())", ACTIVITY)

    def test_installer_binder_calls_are_not_made_by_render_or_lifecycle_callbacks(self):
        pending = method(RECEIVER, "pending")
        self.assertNotIn("getPackageManager", pending)
        self.assertNotIn("getSessionInfo", pending)
        self.assertNotIn("getSessionInfo", method(RECEIVER, "resumePending"))
        poll = method(ACTIVITY, "checkInstallSession")
        self.assertLess(poll.index("INSTALL_STATUS_WORK.start("), poll.index("getSessionInfo("))
        self.assertLess(poll.index("getSessionInfo("), poll.index("InstallResultReceiver.resumePending("))
        self.assertIn("postIfActive(", poll)
        self.assertIn("INSTALL_SWEEP_WORK.start(", method(ACTIVITY, "onCreate"))
        self.assertIn("InstallSessionWork.THREAD.execute(", method(RECEIVER, "abandonLater"))
        recovery = method(ACTIVITY, "resumePendingGameInstall")
        self.assertLess(recovery.index("GAME_INSTALL_WORK.start("), recovery.index("getSessionInfo("))
        self.assertNotIn("OfficialApkInstaller.commit(", method(ACTIVITY, "startOfficialInstall"))
        self.assertNotIn("getSessionInfo(", method(ACTIVITY, "chooseGameApks"))
