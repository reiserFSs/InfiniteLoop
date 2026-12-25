package jp.cradle.link;

import android.app.Activity;
import android.content.Intent;
import android.os.Bundle;
import android.os.SystemClock;

public final class QuickPlayActivity extends Activity {
    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        String kind = savedInstanceState == null ? LauncherShortcuts.from(getIntent()) : null;
        Intent main = new Intent(this, MainActivity.class).addFlags(LauncherShortcuts.openFlags(kind));
        if (kind != null) {
            if (QuickPlay.needsArming(kind)) QuickPlay.arm(kind, SystemClock.elapsedRealtime());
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
