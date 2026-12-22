package jp.cradle.link;

import android.app.Activity;
import android.content.Intent;
import android.os.Bundle;
import android.os.SystemClock;

/**
 * Opened only by this app (the PLAY shortcut and the Quick Settings tile; not exported): marks the PLAY as this app's own
 * ({@link QuickPlay#arm}) and brings the launcher's existing screen to the front with it, without a window of its own.
 * A shortcut opening the launcher directly would clear its task, and with it a PLAY or start already under way.
 */
public final class QuickPlayActivity extends Activity {
    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        String kind = savedInstanceState == null ? LauncherShortcuts.from(getIntent()) : null;
        if (!QuickPlay.needsArming(kind)) kind = null;
        Intent main = new Intent(this, MainActivity.class)
            .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK | Intent.FLAG_ACTIVITY_REORDER_TO_FRONT | Intent.FLAG_ACTIVITY_SINGLE_TOP);
        if (kind != null) {
            QuickPlay.arm(kind, SystemClock.elapsedRealtime());
            main.putExtra(LauncherShortcuts.EXTRA, kind);
        }
        LauncherLog.event("nav", "quick play entry: " + (kind == null ? "no known request, opening the launcher" : kind));
        try {
            startActivity(main);
        } catch (RuntimeException blocked) {
            LauncherLog.event("nav", "quick play entry could not open the launcher: " + blocked.getClass().getSimpleName());
        }
        finish();
        overridePendingTransition(0, 0);
    }
}
