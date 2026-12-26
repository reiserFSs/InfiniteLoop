package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

import java.io.File;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.Path;
import jp.cradle.link.UninstallState.Restore;
import org.junit.Assume;
import org.junit.Rule;
import org.junit.Test;
import org.junit.rules.TemporaryFolder;

public final class UninstallStateTest {
    @Rule public final TemporaryFolder temporary = new TemporaryFolder();

    /**
     * The database tool's file picker opens where the launcher last picked a folder, Download/InfiniteLoop: a saved copy
     * of the database or of a player made there is the player's, not a log, and must outlive "Delete logs".
     */
    @Test
    public void deletingLogsKeepsSavedDataInTheSameFolder() throws Exception {
        Assume.assumeTrue(File.separatorChar == '/');
        Path home = temporary.newFolder("home").toPath();
        Path shared = temporary.newFolder("shared", "InfiniteLoop").toPath();
        Path staging = Files.createDirectories(shared.resolve("mod-staging/Lua/Matrix"));
        for (Path log : new Path[] {shared.resolve("start-cradle.log"), shared.resolve("mongodb.log.1"), shared.resolve("InfiniteLoop-logs-20261224-1200.zip"),
                staging.resolve("x.lua"), shared.resolve("cdn-stage/classic-lobby-1/a.bin"), shared.resolve(".write.abc12345")}) {
            Files.createDirectories(log.getParent());
            Files.write(log, "log".getBytes(StandardCharsets.UTF_8));
        }
        Path database = shared.resolve("cradle-android-20261224-120000.ildb");
        Path player = shared.resolve("backups/cradle-player-10001-20261224-120000 (1).ilplayer");
        Files.createDirectories(player.getParent());
        Files.write(database, "db".getBytes(StandardCharsets.UTF_8));
        Files.write(player, "player".getBytes(StandardCharsets.UTF_8));

        run(home, UninstallState.sharedFilesScript(shared.toString()));

        assertTrue(Files.isRegularFile(database));
        assertTrue(Files.isRegularFile(player));
        assertFalse(Files.exists(shared.resolve("start-cradle.log")));
        assertFalse(Files.exists(shared.resolve("mongodb.log.1")));
        assertFalse(Files.exists(shared.resolve("InfiniteLoop-logs-20261224-1200.zip")));
        assertFalse(Files.exists(shared.resolve("mod-staging")));
        assertFalse(Files.exists(shared.resolve("cdn-stage")));
        assertFalse(Files.exists(shared.resolve(".write.abc12345")));
    }

    @Test
    public void deletingLogsRemovesTheFolderWhenNothingOfThePlayersIsInIt() throws Exception {
        Assume.assumeTrue(File.separatorChar == '/');
        Path home = temporary.newFolder("home").toPath();
        Path shared = temporary.newFolder("shared", "InfiniteLoop").toPath();
        Files.createDirectories(shared.resolve("mod-staging/bundles"));
        Files.write(shared.resolve("relay.log"), "log".getBytes(StandardCharsets.UTF_8));
        run(home, UninstallState.sharedFilesScript(shared.toString()));
        assertFalse(Files.exists(shared));
        run(home, UninstallState.sharedFilesScript(shared.toString()));
        assertFalse("a second run on a folder already gone succeeds", Files.exists(shared));
    }

    private static void run(Path home, String script) throws Exception {
        ProcessBuilder command = new ProcessBuilder("bash", "-c", script).redirectErrorStream(true);
        command.environment().put("HOME", home.toString());
        Process process = command.start();
        String output = new String(process.getInputStream().readAllBytes(), StandardCharsets.UTF_8).trim();
        assertEquals(output, 0, process.waitFor());
    }

    @Test
    public void aRestoreThatRanStaysDoneWhenTheScreenIsOpenedAgain() {
        assertEquals(Restore.DONE, UninstallState.restore(true, "off|", "", true, false));
        assertEquals("even after the server data is gone", Restore.DONE, UninstallState.restore(true, "off|", "", false, false));
    }

    @Test
    public void restoreIsOfferedOnlyWhenItCanRun() {
        assertEquals(Restore.AVAILABLE, UninstallState.restore(true, "off|", "gm", true, true));
        assertEquals(Restore.AVAILABLE, UninstallState.restore(true, "local|http://127.0.0.1:8080", "", true, true));
        assertEquals(Restore.NEEDS_SHIZUKU, UninstallState.restore(true, "off|", "gm", true, false));
        assertEquals(Restore.NO_SERVER, UninstallState.restore(true, "off|", "gm", false, true));
        assertEquals(Restore.NO_GAME, UninstallState.restore(false, "off|", "gm", true, true));
        assertEquals(Restore.NOTHING_APPLIED, UninstallState.restore(true, null, null, true, true));
    }

    @Test
    public void anUnfinishedOrUnknownApplyCanStillBeRestored() {
        assertEquals(Restore.AVAILABLE, UninstallState.restore(true, ModSelection.PENDING, "", true, true));
        assertEquals(Restore.AVAILABLE, UninstallState.restore(true, ModSelection.PENDING, null, true, true));
        // An older version saved the state only: MODs may be applied.
        assertEquals(Restore.AVAILABLE, UninstallState.restore(true, "off|", null, true, true));
    }

    /**
     * "Restore MODs" runs in the server's files. Deleting them first (Shizuku was off, the player skipped a step) left the
     * game modded with only a reinstall to fix it, so the delete step asks first whenever the restore is still to be done.
     */
    @Test
    public void deletingServerDataWarnsWhileTheModRestoreIsStillToBeDone() {
        assertTrue(UninstallState.restoreFirst(Restore.AVAILABLE));
        assertTrue("Shizuku off is not a reason to lose the restore", UninstallState.restoreFirst(Restore.NEEDS_SHIZUKU));
        assertTrue(UninstallState.restoreFirst(UninstallState.restore(true, ModSelection.PENDING, null, true, false)));
        assertFalse(UninstallState.restoreFirst(Restore.DONE));
        assertFalse(UninstallState.restoreFirst(Restore.NOTHING_APPLIED));
        assertFalse(UninstallState.restoreFirst(Restore.NO_GAME));
        assertFalse("already too late: nothing to warn about", UninstallState.restoreFirst(Restore.NO_SERVER));
        assertFalse(UninstallState.restoreFirst(null));
    }

    @Test
    public void serverDataIsGoneOnlyWhenTermuxSaidSo() {
        assertTrue(UninstallState.serverDataGone(true, false));
        assertFalse(UninstallState.serverDataGone(true, true));
        assertFalse("not installed is not proof the data is gone", UninstallState.serverDataGone(false, false));
    }
}
