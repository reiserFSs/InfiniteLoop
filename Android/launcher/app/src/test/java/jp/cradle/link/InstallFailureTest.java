package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

import org.junit.Test;

public class InstallFailureTest {
    private static final String TERMUX = Dependencies.Kind.TERMUX.packageName;
    private static final String SHIZUKU = Dependencies.Kind.SHIZUKU.packageName;

    @Test
    public void aCancelOrSuccessSaysNothingAndEveryOtherEndIsShown() {
        assertFalse(InstallFailure.worthShowing(InstallFailure.SUCCESS));
        assertFalse(InstallFailure.worthShowing(InstallFailure.PENDING_USER_ACTION));
        assertFalse(InstallFailure.worthShowing(InstallFailure.ABORTED));
        for (int status : new int[] {InstallFailure.FAILURE, InstallFailure.BLOCKED, InstallFailure.INVALID, InstallFailure.CONFLICT,
                InstallFailure.STORAGE, InstallFailure.INCOMPATIBLE, InstallFailure.TIMEOUT, 99}) {
            assertTrue(String.valueOf(status), InstallFailure.worthShowing(status));
        }
    }

    @Test
    public void theDetailKeepsStatusPackageAndTheInstallersMessage() {
        String detail = InstallFailure.detail(InstallFailure.STORAGE, TERMUX, "INSTALL_FAILED_INSUFFICIENT_STORAGE:\nno room");
        assertEquals("status=6 package=com.termux message=INSTALL_FAILED_INSUFFICIENT_STORAGE: no room", detail);
        assertEquals(InstallFailure.STORAGE, InstallFailure.status(detail));
        assertEquals(TERMUX, InstallFailure.packageName(detail));
        String bare = InstallFailure.detail(InstallFailure.TIMEOUT, null, null);
        assertEquals("status=8", bare);
        assertNull(InstallFailure.packageName(bare));
        assertEquals(InstallFailure.FAILURE, InstallFailure.status(null));
        assertEquals(InstallFailure.FAILURE, InstallFailure.status("garbage"));
        assertNull(InstallFailure.packageName(null));
        // A message that itself says "status=" cannot change the status that was recorded first.
        assertEquals(InstallFailure.CONFLICT, InstallFailure.status(InstallFailure.detail(InstallFailure.CONFLICT, TERMUX, "status=6")));
    }

    @Test
    public void eachStatusHasPlainWords() {
        assertEquals(R.string.install_failed_storage, InstallFailure.messageFor(InstallFailure.STORAGE));
        assertEquals(R.string.install_conflict, InstallFailure.messageFor(InstallFailure.CONFLICT));
        assertEquals(R.string.install_incompatible, InstallFailure.messageFor(InstallFailure.INCOMPATIBLE));
        assertEquals(R.string.install_blocked, InstallFailure.messageFor(InstallFailure.BLOCKED));
        assertEquals(R.string.install_failed_retry, InstallFailure.messageFor(InstallFailure.FAILURE));
        assertEquals(R.string.install_failed_retry, InstallFailure.messageFor(InstallFailure.INVALID));
        assertEquals(R.string.install_failed_retry, InstallFailure.messageFor(InstallFailure.TIMEOUT));
    }

    @Test
    public void theFixDependsOnTheStatusAndWhichAppItWas() {
        assertEquals(ErrorHints.Fix.STORAGE, InstallFailure.fixFor(InstallFailure.detail(InstallFailure.STORAGE, "jp.cradle.link", null)));
        assertEquals(ErrorHints.Fix.REPLACE_TERMUX, InstallFailure.fixFor(InstallFailure.detail(InstallFailure.CONFLICT, TERMUX, null)));
        assertEquals(ErrorHints.Fix.REPLACE_SHIZUKU, InstallFailure.fixFor(InstallFailure.detail(InstallFailure.CONFLICT, SHIZUKU, null)));
        // Never offer to remove the launcher itself or the game.
        assertEquals(ErrorHints.Fix.NONE, InstallFailure.fixFor(InstallFailure.detail(InstallFailure.CONFLICT, "jp.cradle.link", null)));
        assertEquals(ErrorHints.Fix.NONE, InstallFailure.fixFor(InstallFailure.detail(InstallFailure.CONFLICT, "com.kurogame.gplay.punishing.grayraven.en", null)));
        assertEquals(ErrorHints.Fix.NONE, InstallFailure.fixFor(InstallFailure.detail(InstallFailure.INCOMPATIBLE, TERMUX, null)));
        assertEquals(ErrorHints.Fix.INSTALL_AGAIN, InstallFailure.fixFor(InstallFailure.detail(InstallFailure.FAILURE, TERMUX, null)));
        assertEquals(ErrorHints.Fix.INSTALL_AGAIN, InstallFailure.fixFor(InstallFailure.detail(InstallFailure.BLOCKED, SHIZUKU, null)));
        assertEquals(ErrorHints.Fix.NONE, InstallFailure.fixFor(InstallFailure.detail(InstallFailure.TIMEOUT, null, null)));
        assertEquals(ErrorHints.Fix.NONE, InstallFailure.fixFor(InstallFailure.detail(InstallFailure.FAILURE, "jp.cradle.link", null)));
    }
}
