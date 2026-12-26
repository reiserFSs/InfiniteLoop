package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

import java.io.EOFException;
import java.io.File;
import java.io.FileOutputStream;
import java.io.IOException;
import java.io.InterruptedIOException;
import java.net.SocketTimeoutException;
import java.net.UnknownHostException;
import java.nio.file.Files;
import org.junit.Test;

public final class DownloadResumeTest {
    private static final String URL = "https://github.com/owner/repo/releases/download/android-v1.2.3/Infinite-Loop.apk";

    @Test public void onlyAStrongEtagOrADateCanGuardARangeRequest() {
        assertEquals("\"0x8DC1\"", DownloadResume.validator(" \"0x8DC1\" ", "Tue, 01 Dec 2026 10:00:00 GMT"));
        assertEquals("Tue, 01 Dec 2026 10:00:00 GMT", DownloadResume.validator("W/\"weak\"", "Tue, 01 Dec 2026 10:00:00 GMT"));
        assertEquals("Tue, 01 Dec 2026 10:00:00 GMT", DownloadResume.validator(null, "Tue, 01 Dec 2026 10:00:00 GMT"));
        assertNull(DownloadResume.validator("W/\"weak\"", null));
        assertNull(DownloadResume.validator("", " "));
        assertNull(DownloadResume.validator("\"a\"\r\nX-Injected: 1", null));
    }

    @Test public void aPartialFileOfTheSameAssetWithAValidatorIsContinued() {
        DownloadResume.Saved saved = new DownloadResume.Saved(URL, "\"etag\"", 3_000_000);
        DownloadResume.Plan plan = DownloadResume.plan(saved, URL, 1_000_000);
        assertEquals(1_000_000, plan.from);
        assertEquals("\"etag\"", plan.validator);
        assertEquals(1_000_000, DownloadResume.plan(new DownloadResume.Saved(URL, "\"etag\"", -1), URL, 1_000_000).from);
    }

    @Test public void anythingElseStartsOver() {
        DownloadResume.Saved saved = new DownloadResume.Saved(URL, "\"etag\"", 3_000_000);
        assertEquals(0, DownloadResume.plan(saved, URL, 0).from);
        assertEquals(0, DownloadResume.plan(null, URL, 1_000_000).from);
        // A newer release has another address: its bytes must not be glued onto the old ones.
        assertEquals(0, DownloadResume.plan(saved, URL.replace("1.2.3", "1.2.4"), 1_000_000).from);
        assertEquals(0, DownloadResume.plan(new DownloadResume.Saved(URL, null, 3_000_000), URL, 1_000_000).from);
        assertEquals(0, DownloadResume.plan(saved, URL, 3_000_000).from);
        assertEquals(0, DownloadResume.plan(saved, URL, 4_000_000).from);
        assertNull(DownloadResume.plan(saved, URL, 3_000_000).validator);
    }

    @Test public void aCutOffTransferKeepsItsBytesButAFailedCheckDoesNot() {
        assertTrue(DownloadResume.keepPartial(false, new SocketTimeoutException("read timed out")));
        assertTrue(DownloadResume.keepPartial(false, new UnknownHostException("github.com")));
        assertTrue(DownloadResume.keepPartial(false, new EOFException("Download ended at 10 of 20 bytes")));
        assertTrue(DownloadResume.keepPartial(false, new InterruptedIOException("Interrupted")));
        assertTrue(DownloadResume.keepPartial(false, new IOException("120 MB more free storage is required")));
        assertTrue(DownloadResume.keepPartial(false, new Retry.HttpStatus(503)));
        assertFalse(DownloadResume.keepPartial(false, new Retry.HttpStatus(404)));
        assertFalse(DownloadResume.keepPartial(false, new DownloadResume.Unusable("Update is too large")));
        assertFalse(DownloadResume.keepPartial(false, new IllegalStateException("bug")));
        assertFalse(DownloadResume.keepPartial(true, new IOException("Checksum mismatch")));
        assertFalse(DownloadResume.keepPartial(true, new SocketTimeoutException("checksum list timed out")));
    }

    @Test public void aWholeFileWhoseChecksumListDidNotArriveIsKeptForTheNextTap() {
        // The transfer finished, then SHA256SUMS timed out: the next tap must not download the whole APK again.
        assertTrue(DownloadResume.keepFinished(true, false, new SocketTimeoutException("checksum list timed out")));
        assertTrue(DownloadResume.keepFinished(true, false, new UnknownHostException("github.com")));
        assertTrue(DownloadResume.keepFinished(true, false, new Retry.HttpStatus(502)));
        // A list the release does not have, a failed comparison or a bug start over.
        assertFalse(DownloadResume.keepFinished(true, false, new Retry.HttpStatus(404)));
        assertFalse(DownloadResume.keepFinished(true, true, new IOException("Checksum mismatch")));
        assertFalse(DownloadResume.keepFinished(true, false, new IllegalStateException("bug")));
        // A transfer that did not finish goes by keepPartial instead.
        assertFalse(DownloadResume.keepFinished(false, false, new SocketTimeoutException("read timed out")));
    }

    @Test public void aFinishedFileIsOnlyCheckedOnTheNextTapWhileItIsWholeAndOfTheSameAsset() throws IOException {
        File folder = Files.createTempDirectory("resume").toFile();
        File apk = new File(folder, "Infinite-Loop.apk");
        try (FileOutputStream out = new FileOutputStream(apk)) {
            out.write(new byte[4321]);
        }
        DownloadResume.saveFinished(apk, URL, apk.length());
        DownloadResume.Saved saved = DownloadResume.load(apk);
        assertNotNull(saved);
        assertTrue(saved.finished);
        assertNull(saved.validator);
        DownloadResume.Plan plan = DownloadResume.plan(saved, URL, apk.length());
        assertTrue(plan.finished);
        assertEquals(4321, plan.from);
        // Another release, or a file whose size changed, downloads again from the start.
        assertFalse(DownloadResume.plan(saved, URL.replace("1.2.3", "1.2.4"), apk.length()).finished);
        assertEquals(0, DownloadResume.plan(saved, URL.replace("1.2.3", "1.2.4"), apk.length()).from);
        assertFalse(DownloadResume.plan(saved, URL, 4000).finished);
        assertEquals(0, DownloadResume.plan(saved, URL, 4000).from);
        // An ordinary note is never read as a finished one.
        DownloadResume.save(apk, URL, "\"etag\"", 4321);
        assertFalse(DownloadResume.load(apk).finished);
        assertFalse(DownloadResume.plan(DownloadResume.load(apk), URL, apk.length()).finished);
        assertTrue(DownloadResume.discard(apk));
        assertFalse(DownloadResume.noteFile(apk).exists());
        folder.delete();
    }

    @Test public void theNoteSurvivesAndIsRemovedWithThePartialFile() throws IOException {
        File folder = Files.createTempDirectory("resume").toFile();
        File apk = new File(folder, "Infinite-Loop.apk");
        try (FileOutputStream out = new FileOutputStream(apk)) {
            out.write(new byte[1234]);
        }
        assertNull(DownloadResume.load(apk));
        DownloadResume.save(apk, URL, "\"etag\"", 5000);
        DownloadResume.Saved saved = DownloadResume.load(apk);
        assertNotNull(saved);
        assertEquals(URL, saved.source);
        assertEquals("\"etag\"", saved.validator);
        assertEquals(5000, saved.length);
        assertEquals(1234, DownloadResume.plan(saved, URL, apk.length()).from);

        // A response without a validator cannot be continued on a later tap: no note is left for it.
        DownloadResume.save(apk, URL, null, 5000);
        assertNull(DownloadResume.load(apk));

        DownloadResume.save(apk, URL, "\"etag\"", -1);
        assertEquals(-1, DownloadResume.load(apk).length);
        assertTrue(DownloadResume.discard(apk));
        assertFalse(apk.exists());
        assertFalse(DownloadResume.noteFile(apk).exists());
        assertTrue(DownloadResume.discard(apk));
        folder.delete();
    }

    @Test public void aDamagedNoteIsIgnored() throws IOException {
        File folder = Files.createTempDirectory("resume").toFile();
        File apk = new File(folder, "termux.apk");
        Files.write(DownloadResume.noteFile(apk).toPath(), "validator=\"x\"\nlength=abc\n".getBytes("UTF-8"));
        assertNull(DownloadResume.load(apk));
        Files.write(DownloadResume.noteFile(apk).toPath(), ("source=" + URL + "\nvalidator=\"x\"\nlength=abc\n").getBytes("UTF-8"));
        assertEquals(-1, DownloadResume.load(apk).length);
        assertTrue(DownloadResume.clear(apk));
        folder.delete();
    }
}
