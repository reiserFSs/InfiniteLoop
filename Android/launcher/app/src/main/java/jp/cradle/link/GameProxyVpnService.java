package jp.cradle.link;

import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.content.Intent;
import android.content.pm.ServiceInfo;
import android.net.ProxyInfo;
import android.net.VpnService;
import java.util.concurrent.atomic.AtomicReference;
import android.os.Handler;
import android.os.IBinder;
import android.os.Looper;
import android.os.ParcelFileDescriptor;
import java.net.InetSocketAddress;
import java.net.Socket;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

public final class GameProxyVpnService extends VpnService {
    /** Set while the server is gone under a running game; read (and cleared) by the launcher when it is opened. */
    static final String DROP_PREFS = "server-drop";
    static final String DROPPED_KEY = "serverDropped";
    private static final String CHANNEL_ID = "cradle-link";
    private static final String ALERT_CHANNEL_ID = "cradle-link-alert";
    /** Sent by the "Stop" action of the ongoing notification: closes the game connection cleanly. */
    static final String ACTION_STOP = "jp.cradle.link.STOP_RELAY";
    private static volatile GameProxyVpnService active;
    private static final AtomicReference<String> lastError = new AtomicReference<>();
    private ParcelFileDescriptor tunnel;
    private String appliedPackage;
    // While the game is in front the launcher checks nothing: this does, so a server that stopped (Termux closed, the
    // phone ran out of memory) is reported in a notification instead of as endless loading in the game.
    private final Handler handler = new Handler(Looper.getMainLooper());
    private final ExecutorService checker = Executors.newSingleThreadExecutor();
    private final RelayWatch watch = new RelayWatch();
    /** Set by the checker thread before it posts the result; read on the main thread. */
    private volatile String lastProbeFailure;
    private volatile long lastProbeMillis;
    private long checks, answeredChecks, probeMillisTotal, probeMillisMax, statsSince, firstMissAt, downAt, tunnelAt;
    /** The last summary written (see RelayWatch.summaryDue), when, and how many like it were left out since. */
    private String summaryKind;
    private long summaryAt;
    private int summariesLeftOut;
    private static final long STATS_INTERVAL_MS = 5 * 60_000L;
    private static final String TUNNEL_ADDRESS = "10.18.0.2";
    private static final String PROXY_HOST = "127.0.0.1";
    private static final int PROXY_PORT = 18084;
    private final Runnable check = new Runnable() {
        @Override public void run() {
            if (tunnel == null) return;
            try {
                checker.execute(() -> {
                    long started = LogDetail.now();
                    String[] failure = {null};
                    boolean answered = relayAnswers(failure);
                    lastProbeMillis = LogDetail.now() - started;
                    lastProbeFailure = failure[0];
                    handler.post(() -> onRelayCheck(answered));
                });
            } catch (java.util.concurrent.RejectedExecutionException ignored) {
                LogDetail.event("relay", "relay checks stopped: the checker is shut down");
                return;
            }
            handler.postDelayed(this, RelayWatch.nextCheckMs(watch.down(), downAt == 0 ? 0 : LogDetail.now() - downAt));
        }
    };

    static boolean isConnected() { return active != null; }
    static String connectedPackage() {
        GameProxyVpnService service = active;
        return service == null || service.appliedPackage == null ? "" : service.appliedPackage;
    }
    static boolean isConnectedFor(String gamePackage) {
        GameProxyVpnService service = active;
        return service != null && gamePackage.equals(service.appliedPackage);
    }
    static String takeError() {
        return lastError.getAndSet(null);
    }

    static void disconnect() {
        GameProxyVpnService service = active;
        if (service == null) {
            LogDetail.event("vpn", "disconnect requested: no tunnel is active");
            return;
        }
        LogDetail.event("vpn", "disconnect requested for " + service.appliedPackage);
        service.closeTunnel();
        service.stopForeground(STOP_FOREGROUND_REMOVE);
        service.stopSelf();
    }

    @Override
    public int onStartCommand(Intent intent, int flags, int startId) {
        LauncherLog.init(this);
        LogDetail.event("vpn", "service start: intent " + (intent == null ? "null (restarted by Android)" : "action " + intent.getAction()
            + ", game " + intent.getStringExtra("gamePackage")) + ", flags " + flags + ", startId " + startId + ", tunnel "
            + (tunnel == null ? "none" : "open for " + appliedPackage));
        if (intent != null && ACTION_STOP.equals(intent.getAction())) {
            // The player is done (the game is closed, or they want the connection off): without this the VPN stayed
            // up for hours and later reported the server as stopped.
            LogDetail.event("vpn", "stop requested from the notification" + (tunnel == null ? " (no tunnel open)" : " for " + appliedPackage));
            closeTunnel();
            stopForeground(STOP_FOREGROUND_REMOVE);
            stopSelf();
            return START_NOT_STICKY;
        }
        if (intent != null && RelayStart.startedBySystem(intent.getAction(), intent.getStringExtra("gamePackage"))) {
            // Set as the always-on VPN: Android starts the service with no game, at boot too. Nothing to route, and nothing
            // the player did wrong, so no error is left for the launcher.
            LogDetail.event("vpn", "started by Android as the always-on VPN with no game to route: "
                + (tunnel == null ? "stopping" : "the tunnel for " + appliedPackage + " stays open"));
            if (tunnel == null) stopSelf(startId);
            return START_NOT_STICKY;
        }
        try {
            String gamePackage = intent == null ? "" : intent.getStringExtra("gamePackage");
            if (gamePackage == null || gamePackage.isBlank()) throw new IllegalArgumentException("Game package missing");
            if (tunnel != null && !gamePackage.equals(appliedPackage)) {
                LogDetail.event("vpn", "game changed from " + appliedPackage + " to " + gamePackage + ": closing the old tunnel");
                closeTunnel();
            }
            if (tunnel == null) {
                startForeground(NotificationIds.RELAY_ACTIVE, notification(), ServiceInfo.FOREGROUND_SERVICE_TYPE_SPECIAL_USE);
                LogDetail.event("vpn", "foreground started (special use); building tunnel: session \"Infinite Loop\", "
                    + "address " + LogDetail.address(TUNNEL_ADDRESS) + "/32, no routes, no DNS, allowed application " + gamePackage
                    + ", HTTP proxy " + LogDetail.address(PROXY_HOST + ":" + PROXY_PORT));
                long started = LogDetail.now();
                tunnel = new Builder()
                    .setSession("Infinite Loop")
                    .addAddress(TUNNEL_ADDRESS, 32)
                    .addAllowedApplication(gamePackage)
                    .setHttpProxy(ProxyInfo.buildDirectProxy(PROXY_HOST, PROXY_PORT, java.util.List.of("127.0.0.1", "localhost")))
                    .establish();
                if (tunnel != null) {
                    // A new connection makes an earlier "connection turned off" notice untrue.
                    getSystemService(NotificationManager.class).cancel(NotificationIds.RELAY_REVOKED);
                    appliedPackage = gamePackage;
                    active = this;
                    tunnelAt = LogDetail.now();
                    resetStats();
                    LogDetail.event("vpn", "tunnel established in " + (tunnelAt - started) + " ms, fd " + tunnel.getFd() + "; relay checks every "
                        + RelayWatch.INTERVAL_MS + " ms, down after " + RelayWatch.MISSES + " misses");
                    handler.removeCallbacks(check);
                    handler.postDelayed(check, RelayWatch.INTERVAL_MS);
                }
                else {
                    LogDetail.event("vpn", "establish() returned no tunnel after " + (LogDetail.now() - started)
                        + " ms (VPN consent missing or revoked, or another VPN took over); stopping");
                    lastError.set("RELAY_ESTABLISH: No tunnel returned");
                    stopSelf();
                }
            } else {
                LogDetail.event("vpn", "tunnel already open for " + appliedPackage + "; nothing to do");
                if (watch.down()) {
                    // PLAY again after the server came back: look now rather than at the slowed check's next turn.
                    handler.removeCallbacks(check);
                    handler.post(check);
                }
            }
        } catch (RuntimeException | android.content.pm.PackageManager.NameNotFoundException exception) {
            LogDetail.event("vpn", "service start failed: " + LogDetail.throwable(exception));
            lastError.set("RELAY_START: " + ErrorHints.describe(exception));
            closeTunnel();
            stopSelf();
        }
        return START_NOT_STICKY;
    }

    private Notification notification() {
        NotificationManager manager = getSystemService(NotificationManager.class);
        manager.createNotificationChannel(new NotificationChannel(CHANNEL_ID, getString(R.string.notify_channel_relay), NotificationManager.IMPORTANCE_LOW));
        Notification.Builder builder = new Notification.Builder(this, CHANNEL_ID)
            .setContentTitle("Infinite Loop")
            .setContentText(getString(R.string.notify_relay_active))
            .setSmallIcon(R.drawable.ic_notify_link)
            .setOngoing(true);
        // Tapping the notification brings the launcher back, where the relay can be stopped.
        Intent open = getPackageManager().getLaunchIntentForPackage(getPackageName());
        if (open != null) builder.setContentIntent(android.app.PendingIntent.getActivity(this, 0, open, android.app.PendingIntent.FLAG_IMMUTABLE));
        Intent stop = new Intent(this, GameProxyVpnService.class).setAction(ACTION_STOP);
        builder.addAction(new Notification.Action.Builder((android.graphics.drawable.Icon) null, getString(R.string.notify_relay_stop),
            android.app.PendingIntent.getService(this, 0, stop, android.app.PendingIntent.FLAG_IMMUTABLE)).build());
        return builder.build();
    }

    /** The launcher, opened from an alert, on its main screen (where the alert's error is shown) even if it was elsewhere. */
    private android.app.PendingIntent openFromAlert(int requestCode) {
        Intent open = getPackageManager().getLaunchIntentForPackage(getPackageName());
        if (open == null) return null;
        open.addFlags(Intent.FLAG_ACTIVITY_CLEAR_TOP | Intent.FLAG_ACTIVITY_SINGLE_TOP)
            .putExtra(NotificationIds.EXTRA_FROM_ALERT, true);
        return android.app.PendingIntent.getActivity(this, requestCode, open,
            android.app.PendingIntent.FLAG_IMMUTABLE | android.app.PendingIntent.FLAG_UPDATE_CURRENT);
    }

    /** A high-importance notice with one plain line; tapping it opens the launcher's main screen. */
    private void postAlert(int id, int title, int text, int requestCode) {
        NotificationManager manager = getSystemService(NotificationManager.class);
        if (manager == null) {
            LogDetail.event("vpn", "alert " + id + " not posted: no notification service");
            return;
        }
        manager.createNotificationChannel(new NotificationChannel(ALERT_CHANNEL_ID,
            getString(R.string.notify_channel_alert), NotificationManager.IMPORTANCE_HIGH));
        Notification.Builder builder = new Notification.Builder(this, ALERT_CHANNEL_ID)
            .setContentTitle(getString(title))
            .setContentText(getString(text))
            .setStyle(new Notification.BigTextStyle().bigText(getString(text)))
            .setSmallIcon(android.R.drawable.stat_sys_warning)
            .setAutoCancel(true);
        android.app.PendingIntent open = openFromAlert(requestCode);
        if (open != null) builder.setContentIntent(open);
        try {
            manager.notify(id, builder.build());
        } catch (SecurityException ignored) {
            LogDetail.event("vpn", "alert " + id + " refused: " + LogDetail.brief(ignored));
        }
    }

    private static boolean relayAnswers(String[] failure) {
        try (Socket socket = new Socket()) {
            socket.connect(new InetSocketAddress(PROXY_HOST, PROXY_PORT), 2000);
            return true;
        } catch (java.io.IOException exception) {
            failure[0] = exception.getClass().getSimpleName()
                + (exception.getMessage() == null ? "" : ": " + LogDetail.withoutAddresses(exception.getMessage()));
            return false;
        }
    }

    private void resetStats() {
        checks = answeredChecks = probeMillisTotal = probeMillisMax = 0;
        statsSince = LogDetail.now();
        firstMissAt = downAt = 0;
        summaryKind = null;
        summaryAt = 0;
        summariesLeftOut = 0;
    }

    /** Counts the check; once every {@link #STATS_INTERVAL_MS} writes how the relay answered meanwhile. */
    private void countCheck(boolean ok) {
        long probe = lastProbeMillis;
        checks++;
        if (ok) answeredChecks++;
        probeMillisTotal += probe;
        probeMillisMax = Math.max(probeMillisMax, probe);
        long now = LogDetail.now();
        if (now - statsSince < STATS_INTERVAL_MS) return;
        // A game played for hours, or a connection left on after the server stopped, says the same every five minutes.
        String kind = RelayWatch.summaryKind(checks, answeredChecks, watch.down(), probeMillisMax);
        if (RelayWatch.summaryDue(kind, summaryKind, now, summaryAt)) {
            LogDetail.event("relay", "relay checks for " + appliedPackage + " over the last " + (now - statsSince) / 1000 + " s: " + checks
                + " checks, " + answeredChecks + " answered, " + (checks - answeredChecks) + " missed, connect avg " + (checks == 0 ? 0 : probeMillisTotal / checks)
                + " ms, max " + probeMillisMax + " ms; tunnel up " + (now - tunnelAt) / 1000 + " s, relay " + (watch.down() ? "DOWN" : "up")
                + (summariesLeftOut == 0 ? "" : " (" + summariesLeftOut + " earlier summaries like the last one written were left out)"));
            summaryKind = kind;
            summaryAt = now;
            summariesLeftOut = 0;
        } else {
            summariesLeftOut++;
        }
        checks = answeredChecks = probeMillisTotal = probeMillisMax = 0;
        statsSince = now;
    }

    private void onRelayCheck(boolean answered) {
        if (tunnel == null) return;
        countCheck(answered);
        NotificationManager manager = getSystemService(NotificationManager.class);
        RelayWatch.Change change = watch.onCheck(answered);
        long now = LogDetail.now();
        if (!answered && change == RelayWatch.Change.NONE && !watch.down()) {
            if (watch.misses() == 1) firstMissAt = now;
            LogDetail.event("relay", "relay " + LogDetail.address(PROXY_HOST + ":" + PROXY_PORT) + " missed check " + watch.misses() + "/" + RelayWatch.MISSES + " after "
                + lastProbeMillis + " ms: " + lastProbeFailure);
        } else if (answered && change == RelayWatch.Change.NONE && firstMissAt != 0) {
            LogDetail.event("relay", "relay answered again after " + (now - firstMissAt) + " ms of misses (not reported as down)");
            firstMissAt = 0;
        }
        switch (change) {
            case DOWN: {
                downAt = now;
                LogDetail.event("relay", "relay DOWN: " + RelayWatch.MISSES + " checks missed in a row over " + (firstMissAt == 0 ? 0 : now - firstMissAt)
                    + " ms (last: " + lastProbeFailure + "); server-drop flag set, notification posted; checks every "
                    + RelayWatch.DOWN_INTERVAL_MS / 1000 + " s once down for " + RelayWatch.DOWN_SLOWDOWN_AFTER_MS / 1000 + " s");
                // The launcher, opened again, says why and offers the one setting that keeps Termux running.
                getSharedPreferences(DROP_PREFS, MODE_PRIVATE).edit().putBoolean(DROPPED_KEY, true).apply();
                postAlert(NotificationIds.SERVER_STOPPED, R.string.notify_server_stopped_title, R.string.notify_server_stopped, 1);
                break;
            }
            case UP:
                LogDetail.event("relay", "relay UP again after " + (downAt == 0 ? 0 : now - downAt) + " ms down (connect " + lastProbeMillis
                    + " ms); server-drop flag cleared, notification removed");
                downAt = 0;
                firstMissAt = 0;
                getSharedPreferences(DROP_PREFS, MODE_PRIVATE).edit().remove(DROPPED_KEY).apply();
                manager.cancel(NotificationIds.SERVER_STOPPED);
                break;
            default:
                break;
        }
    }

    @Override
    public void onRevoke() {
        LogDetail.event("vpn", "VPN revoked by Android (the user turned it off or another VPN started) while "
            + (tunnel == null ? "no tunnel was open" : "the tunnel for " + appliedPackage + " was open for " + (LogDetail.now() - tunnelAt) / 1000 + " s"));
        lastError.set("RELAY_REVOKED");
        // Said out loud: the game simply lost its connection, and nothing told the player why or what to do.
        if (tunnel != null) postAlert(NotificationIds.RELAY_REVOKED, R.string.notify_relay_revoked_title, R.string.notify_relay_revoked, 2);
        closeTunnel();
        stopSelf();
        super.onRevoke();
    }

    @Override
    public void onDestroy() {
        LogDetail.event("vpn", "service destroyed" + (tunnel == null ? "" : " with the tunnel for " + appliedPackage + " still open"));
        closeTunnel();
        checker.shutdownNow();
        getSystemService(NotificationManager.class).cancel(NotificationIds.SERVER_STOPPED);
        super.onDestroy();
    }

    private void closeTunnel() {
        handler.removeCallbacks(check);
        if (active == this) active = null;
        String closing = appliedPackage;
        appliedPackage = null;
        if (tunnel != null) {
            try {
                tunnel.close();
                LogDetail.event("vpn", "tunnel for " + closing + " closed after " + (LogDetail.now() - tunnelAt) / 1000 + " s; relay was "
                    + (watch.down() ? "DOWN" : "up") + ", " + checks + " check(s) since the last summary");
            } catch (java.io.IOException exception) {
                LogDetail.event("vpn", "tunnel for " + closing + " could not be closed: " + LogDetail.brief(exception));
                lastError.set("RELAY_CLOSE: " + exception.getClass().getSimpleName());
            }
            tunnel = null;
        }
    }

    @Override
    public IBinder onBind(Intent intent) {
        return super.onBind(intent);
    }
}
