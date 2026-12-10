package jp.cradle.link;

import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.content.Intent;
import android.content.pm.ServiceInfo;
import android.net.ProxyInfo;
import android.net.VpnService;
import java.util.concurrent.atomic.AtomicReference;
import android.os.IBinder;
import android.os.ParcelFileDescriptor;

public final class GameProxyVpnService extends VpnService {
    private static final String CHANNEL_ID = "cradle-link";
    private static volatile GameProxyVpnService active;
    private static final AtomicReference<String> lastError = new AtomicReference<>();
    private ParcelFileDescriptor tunnel;
    private String appliedPackage;

    static boolean isConnected() { return active != null; }
    static boolean isConnectedFor(String gamePackage) {
        GameProxyVpnService service = active;
        return service != null && gamePackage.equals(service.appliedPackage);
    }
    static String takeError() {
        return lastError.getAndSet(null);
    }

    static void disconnect() {
        GameProxyVpnService service = active;
        if (service == null) return;
        service.closeTunnel();
        service.stopForeground(STOP_FOREGROUND_REMOVE);
        service.stopSelf();
    }

    @Override
    public int onStartCommand(Intent intent, int flags, int startId) {
        try {
            String gamePackage = intent == null ? "" : intent.getStringExtra("gamePackage");
            if (gamePackage == null || gamePackage.isBlank()) throw new IllegalArgumentException("Game package missing");
            if (tunnel != null && !gamePackage.equals(appliedPackage)) closeTunnel();
            if (tunnel == null) {
                startForeground(1, notification(), ServiceInfo.FOREGROUND_SERVICE_TYPE_SPECIAL_USE);
                tunnel = new Builder()
                    .setSession("Infinite Loop")
                    .addAddress("10.18.0.2", 32)
                    .addAllowedApplication(gamePackage)
                    .setHttpProxy(ProxyInfo.buildDirectProxy("127.0.0.1", 18084))
                    .establish();
                if (tunnel != null) {
                    appliedPackage = gamePackage;
                    active = this;
                }
                else {
                    lastError.set("RELAY_ESTABLISH: No tunnel returned");
                    stopSelf();
                }
            }
        } catch (RuntimeException | android.content.pm.PackageManager.NameNotFoundException exception) {
            lastError.set("RELAY_START: " + exception.getClass().getSimpleName());
            closeTunnel();
            stopSelf();
        }
        return START_NOT_STICKY;
    }

    private Notification notification() {
        NotificationManager manager = getSystemService(NotificationManager.class);
        manager.createNotificationChannel(new NotificationChannel(CHANNEL_ID, "Infinite Loop", NotificationManager.IMPORTANCE_LOW));
        return new Notification.Builder(this, CHANNEL_ID)
            .setContentTitle("Infinite Loop")
            .setContentText("Local relay active")
            .setSmallIcon(android.R.drawable.stat_sys_warning)
            .build();
    }

    @Override
    public void onRevoke() {
        lastError.set("RELAY_REVOKED");
        closeTunnel();
        stopSelf();
        super.onRevoke();
    }

    @Override
    public void onDestroy() {
        closeTunnel();
        super.onDestroy();
    }

    private void closeTunnel() {
        if (active == this) active = null;
        appliedPackage = null;
        if (tunnel != null) {
            try {
                tunnel.close();
            } catch (java.io.IOException exception) {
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
