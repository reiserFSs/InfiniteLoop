package jp.cradle.link;

import android.app.PendingIntent;
import android.content.ComponentName;
import android.content.Context;
import android.content.Intent;
import android.os.Build;
import android.os.SystemClock;
import android.service.quicksettings.Tile;
import android.service.quicksettings.TileService;

/**
 * The Quick Settings PLAY tile. Idle, a tap opens the launcher and runs its PLAY (a tile cannot ask for the VPN consent or
 * show a question, so the launcher does it, exactly as its PLAY button); while the server or the game connection runs, a
 * tap opens the launcher's home screen, where Stop is. Its state is read whenever the panel shows it ({@link QuickPlay}).
 */
public final class PlayTileService extends TileService {
    /** The app name under the tile's label while idle: the same name the app has everywhere (manifest label). */
    private static final String APP_NAME = "Infinite Loop";

    /** From the launcher whenever its state is looked at: asks the tile to look again when what it shows changed. */
    static void publish(Context context, boolean serverUp, boolean busy, boolean vpn) {
        if (!QuickPlay.publish(serverUp, busy, vpn, SystemClock.elapsedRealtime())) return;
        try {
            requestListeningState(context, new ComponentName(context, PlayTileService.class));
        } catch (RuntimeException refused) {
            // Not added, or a system that refuses the request: the tile still reads the state when the panel opens.
            LauncherLog.event("tile", "tile refresh not requested: " + refused.getClass().getSimpleName());
        }
    }

    @Override
    public void onTileAdded() {
        super.onTileAdded();
        LauncherLog.event("tile", "PLAY tile added to Quick Settings");
        show();
    }

    @Override
    public void onStartListening() {
        super.onStartListening();
        show();
    }

    @Override
    public void onClick() {
        super.onClick();
        boolean active = QuickPlay.tileActive(GameProxyVpnService.isConnected(), SystemClock.elapsedRealtime());
        String kind = QuickPlay.tileTap(active);
        LauncherLog.event("tile", "PLAY tile tapped while " + (active ? "running: opening the home screen" : "idle: PLAY")
            + (isLocked() ? " (after unlocking)" : ""));
        if (isLocked()) unlockAndRun(() -> open(kind));
        else open(kind);
    }

    private void show() {
        Tile tile = getQsTile();
        if (tile == null) return;
        boolean active = QuickPlay.tileActive(GameProxyVpnService.isConnected(), SystemClock.elapsedRealtime());
        tile.setState(active ? Tile.STATE_ACTIVE : Tile.STATE_INACTIVE);
        tile.setLabel(getString(R.string.quick_play_short));
        tile.setSubtitle(active ? getString(R.string.quick_play_running) : APP_NAME);
        tile.updateTile();
    }

    @SuppressWarnings("deprecation")
    private void open(String kind) {
        Intent intent = new Intent(this, QuickPlayActivity.class)
            .putExtra(LauncherShortcuts.EXTRA, kind)
            .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK);
        try {
            if (Build.VERSION.SDK_INT >= 34) {
                // Android 14 refuses the Intent form for apps that target it; the PendingIntent form is the one it takes.
                startActivityAndCollapse(PendingIntent.getActivity(this, 0, intent,
                    PendingIntent.FLAG_IMMUTABLE | PendingIntent.FLAG_UPDATE_CURRENT));
            } else {
                startActivityAndCollapse(intent);
            }
        } catch (RuntimeException refused) {
            LauncherLog.event("tile", "PLAY tile could not open the launcher: " + refused.getClass().getSimpleName()
                + ": " + refused.getMessage());
        }
    }
}
