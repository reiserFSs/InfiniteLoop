package jp.cradle.link;

import android.app.Activity;
import android.content.ActivityNotFoundException;
import android.content.Intent;
import android.net.Uri;
import android.os.Bundle;
import android.widget.Toast;
import com.android.apksig.ApkVerifier;
import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.InterruptedIOException;
import java.io.OutputStream;
import java.security.KeyStore;
import java.util.Arrays;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

public final class DiagnosticSignerActivity extends Activity {
    private static final int PICK_APK = 1;
    private static final int SAVE_APK = 2;
    private static final String PREFIX = "cradle-sign-";

    private final ExecutorService worker = Executors.newSingleThreadExecutor();
    private volatile File inputFile;
    private volatile File signedFile;

    @Override protected void onCreate(Bundle state) {
        super.onCreate(state);
        File[] stale = getCacheDir().listFiles((dir, name) -> name.startsWith(PREFIX));
        if (stale != null) for (File file : stale) file.delete();
        if (state != null) {
            finish();
            return;
        }
        try {
            startActivityForResult(new Intent(Intent.ACTION_OPEN_DOCUMENT)
                .addCategory(Intent.CATEGORY_OPENABLE).setType("*/*"), PICK_APK);
        } catch (ActivityNotFoundException error) {
            fail();
        }
    }

    @Override protected void onActivityResult(int requestCode, int resultCode, Intent data) {
        super.onActivityResult(requestCode, resultCode, data);
        Uri uri = resultCode == RESULT_OK && data != null ? data.getData() : null;
        if (uri == null) {
            finish();
            return;
        }
        if (requestCode == PICK_APK) {
            worker.execute(() -> prepare(uri));
        } else if (requestCode == SAVE_APK) {
            worker.execute(() -> save(uri));
        }
    }

    private void prepare(Uri uri) {
        try {
            long length = OfficialApkInstaller.declaredLength(this, uri);
            FreeSpace.require(Math.min(length, Long.MAX_VALUE / 4) * 2, getCacheDir().getUsableSpace());
            inputFile = File.createTempFile(PREFIX + "input-", ".apk", getCacheDir());
            try (InputStream input = getContentResolver().openInputStream(uri);
                 OutputStream output = new FileOutputStream(inputFile)) {
                if (input == null) throw new IOException("Cannot open APK");
                copy(input, output);
            }
            FreeSpace.require(inputFile.length(), getCacheDir().getUsableSpace());
            KeyStore.PrivateKeyEntry key = LocalSdkApk.key();
            signedFile = File.createTempFile(PREFIX + "output-", ".apk", getCacheDir());
            LocalSdkApk.sign(inputFile, signedFile, key);
            ApkVerifier.Result verified = new ApkVerifier.Builder(signedFile)
                .setMinCheckedPlatformVersion(android.os.Build.VERSION.SDK_INT)
                .setMaxCheckedPlatformVersion(android.os.Build.VERSION.SDK_INT)
                .build().verify();
            if (!verified.isVerified() || verified.getSignerCertificates().size() != 1 ||
                !Arrays.equals(verified.getSignerCertificates().get(0).getEncoded(),
                    LocalSdkApk.certificate(key).getEncoded())) {
                throw new IOException("Signed APK verification failed");
            }
            inputFile.delete();
            inputFile = null;
            runOnUiThread(() -> {
                if (isFinishing() || isDestroyed()) return;
                try {
                    startActivityForResult(new Intent(Intent.ACTION_CREATE_DOCUMENT)
                        .addCategory(Intent.CATEGORY_OPENABLE)
                        .setType("application/vnd.android.package-archive")
                        .putExtra(Intent.EXTRA_TITLE, "Cradle-signed.apk"), SAVE_APK);
                } catch (ActivityNotFoundException error) {
                    fail();
                }
            });
        } catch (Exception error) {
            runOnUiThread(this::fail);
        }
    }

    private void save(Uri uri) {
        boolean saved = false;
        try (InputStream input = new FileInputStream(signedFile);
             OutputStream output = getContentResolver().openOutputStream(uri, "w")) {
            if (output == null) throw new IOException("Cannot save APK");
            copy(input, output);
            saved = true;
        } catch (Exception error) {
            saved = false;
            try { getContentResolver().delete(uri, null, null); }
            catch (RuntimeException cleanupError) {
                android.util.Log.w("DiagnosticSigner", "Cannot remove incomplete APK", cleanupError);
            }
        }
        boolean complete = saved;
        runOnUiThread(() -> {
            if (complete) Toast.makeText(this, R.string.diagnostic_sign_saved, Toast.LENGTH_LONG).show();
            else Toast.makeText(this, R.string.diagnostic_sign_failed, Toast.LENGTH_LONG).show();
            finish();
        });
    }

    private static void copy(InputStream input, OutputStream output) throws IOException {
        byte[] buffer = new byte[64 * 1024];
        for (int count; (count = input.read(buffer)) != -1; ) {
            if (Thread.currentThread().isInterrupted()) throw new InterruptedIOException();
            output.write(buffer, 0, count);
        }
    }

    private void fail() {
        if (!isFinishing() && !isDestroyed()) {
            Toast.makeText(this, R.string.diagnostic_sign_failed, Toast.LENGTH_LONG).show();
            finish();
        }
    }

    @Override protected void onDestroy() {
        worker.shutdownNow();
        if (inputFile != null) inputFile.delete();
        if (signedFile != null) signedFile.delete();
        super.onDestroy();
    }
}
